using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using Xora.Environment;
using Xora.Metadata;
using Xora.Ude.Deployment;
using Xora.Ude.Models;
using Xora.Ude.Pac;
using Payload = Xora.Ude.Bridge.UdePayload;
using Task = System.Threading.Tasks.Task;

namespace Xora.Vsix
{
    /// <summary>
    /// UDE Manager, Visual Studio side of two features:
    /// <list type="bullet">
    /// <item>Build first: builds a model's D365 projects through DTE (<c>SolutionBuild.BuildProject</c>, the public
    /// automation API; the same build as Build in Solution Explorer) before its installed build is packaged.</item>
    /// <item>Local model management with Microsoft's ModelUtil.exe: export, import, replace (backup, delete, import) and
    /// delete, with a backup before anything is removed.</item>
    /// </list>
    /// Visual Studio's own "Refresh models" has no public command or API, so Xora refreshes its own model lists and shows
    /// that step instead of automating the menu.
    /// </summary>
    internal sealed partial class UdeManagerController : IModelBuilder
    {
        private string modelOperation;
        private AxModelFileInfo pendingImport;
        private string lastModelFile;
        private BuildEvents buildEvents;

        private string BackupFolder => Path.Combine(store.Folder, "model-backups");

        // ---------------------------------------------------------------- build first

        public async Task<ModelBuildResult> BuildAsync(string model, IReadOnlyList<string> projectFiles, Action<string> log, CancellationToken cancellationToken)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (!(Package.GetGlobalService(typeof(DTE)) is DTE dte) || dte.Solution == null || !dte.Solution.IsOpen)
            {
                return new ModelBuildResult { Problem = "No solution is open in Visual Studio, so " + model + " cannot be built." };
            }

            var build = dte.Solution.SolutionBuild;
            if (build.BuildState == vsBuildState.vsBuildStateInProgress)
            {
                return new ModelBuildResult { Problem = "Visual Studio is already building. Wait for that build to finish, then deploy again." };
            }

            var contexts = D365BuildContexts(dte);
            var configuration = build.ActiveConfiguration?.Name;
            var built = 0;
            foreach (var file in projectFiles)
            {
                if (!contexts.TryGetValue(file, out var unique))
                {
                    return new ModelBuildResult { Problem = "The project " + Path.GetFileName(file) + " is no longer in the open solution (or not in its active configuration)." };
                }

                var name = Path.GetFileNameWithoutExtension(file);
                log("Visual Studio build: " + unique + " (" + configuration + ")");
                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _dispBuildEvents_OnBuildDoneEventHandler handler = (scope, action) => done.TrySetResult(true);
                buildEvents = dte.Events.BuildEvents; // keep the RCW alive while subscribed
                buildEvents.OnBuildDone += handler;
                try
                {
                    build.BuildProject(configuration, unique, false);
                    using (cancellationToken.Register(() => done.TrySetCanceled()))
                    {
                        await done.Task;
                    }
                }
                catch (TaskCanceledException)
                {
                    log("Canceled in Xora; the Visual Studio build may still be running.");
                    throw new OperationCanceledException(cancellationToken);
                }
                finally
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    buildEvents.OnBuildDone -= handler;
                }

                if (build.LastBuildInfo != 0)
                {
                    log("Build failed: " + name);
                    return new ModelBuildResult { Problem = "The build of " + name + " failed. See the Error List and the Output window (Build). Nothing was packaged or deployed." };
                }

                built++;
                log("Build succeeded: " + name);
            }

            return new ModelBuildResult { Succeeded = true, Summary = built == 1 ? "1 project built" : built + " projects built" };
        }

        // ---------------------------------------------------------------- model management

        private ModelStore LocalModelStore()
        {
            var root = workspace?.Models.Select(m => m.Installed?.PackagesRoot).FirstOrDefault(r => !string.IsNullOrEmpty(r) && File.Exists(Path.Combine(r, "Bin", "ModelUtil.exe")));
            if (root == null)
            {
                try
                {
                    root = EnvironmentDetector.Detect(package.Options.ToOverrides()).MetadataRoots.FirstOrDefault(r => File.Exists(Path.Combine(r, "Bin", "ModelUtil.exe")));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
                {
                }
            }

            return new ModelStore(new ProcessRunner(), root);
        }

        private bool BeginModelOperation(string description)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (modelOperation != null)
            {
                Toast("warn", "Busy", modelOperation + " is still running.");
                return false;
            }

            if (orchestrator.IsRunning)
            {
                Toast("warn", "Not now", "Change models after the running deployment has finished.");
                return false;
            }

            modelOperation = description;
            return true;
        }

        private void PostModelOp(string state, string op, string model, string line, Dictionary<string, object> result = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Post(new Dictionary<string, object> { ["type"] = "modelOp", ["state"] = state, ["op"] = op, ["model"] = model, ["line"] = line, ["result"] = result });
        }

        /// <summary>Runs one model operation off the UI thread, reports its lines, and refreshes the model lists when it succeeds.</summary>
        private async Task RunModelOperationAsync(string op, string model, Func<ModelStore, Action<string>, Task<Dictionary<string, object>>> body)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            var modelStore = LocalModelStore();
            if (!modelStore.Available)
            {
                modelOperation = null;
                PostModelOp("failed", op, model, "ModelUtil.exe was not found. Model management needs a development VM with the Finance and Operations tools (PackagesLocalDirectory\\Bin).");
                return;
            }

            PostModelOp("running", op, model, "Starting…");
            void Line(string text)
            {
                XoraLog.Info("UDE models: " + text);
                _ = package.JoinableTaskFactory.RunAsync(async () =>
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    PostModelOp("running", op, model, text);
                });
            }

            Dictionary<string, object> result = null;
            string failure = null;
            try
            {
                result = await Task.Run(() => body(modelStore, Line));
            }
            catch (ModelOperationException ex)
            {
                failure = ex.Message;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                failure = ex.Message + (ex is UnauthorizedAccessException ? " Run Visual Studio as administrator to change PackagesLocalDirectory." : string.Empty);
            }
            finally
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                modelOperation = null;
            }

            XoraLog.Info("UDE models: " + op + " " + model + (failure == null ? " succeeded" : " failed: " + failure));
            if (failure != null)
            {
                PostModelOp("failed", op, model, failure, result);
                return;
            }

            PostModelOp("done", op, model, null, result);
            if (op != "export")
            {
                await ScanWorkspaceAsync(true); // Xora's own lists; Visual Studio's model cache needs its own refresh
            }
        }

        private static List<string> NextStepsAfterChange(string op, string model) =>
            op == "delete"
                ? new List<string>
                {
                    "In Visual Studio: Extensions › Dynamics 365 › Model Management › Refresh models.",
                    "If the model had tables or fields: synchronize the database (Extensions › Dynamics 365 › Synchronize database).",
                }
                : new List<string>
                {
                    "In Visual Studio: Extensions › Dynamics 365 › Model Management › Refresh models.",
                    "Build it: Extensions › Dynamics 365 › Build models, select " + model + ".",
                    "Then synchronize the database (Extensions › Dynamics 365 › Synchronize database), or deploy it to a UDE from the Deploy tab.",
                };

        private void ExportModel(string model)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export model " + model,
                Filter = "Model file (*.axmodel)|*.axmodel",
                FileName = model + "-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".axmodel",
                InitialDirectory = lastModelFile != null && Directory.Exists(Path.GetDirectoryName(lastModelFile)) ? Path.GetDirectoryName(lastModelFile) : System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyDocuments),
            };
            if (dialog.ShowDialog() != true || !BeginModelOperation("Export of " + model))
            {
                return;
            }

            var destination = dialog.FileName;
            Run(() => RunModelOperationAsync("export", model, async (modelStore, line) =>
            {
                var file = await modelStore.ExportAsync(model, destination, line, disposeCts.Token);
                lastModelFile = file;
                return new Dictionary<string, object> { ["file"] = file, ["size"] = Xora.Ude.Deployment.DeploymentOrchestrator.FormatBytes(new FileInfo(file).Length) };
            }));
        }

        private void PickModelFile()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Import a model",
                Filter = "Model file (*.axmodel)|*.axmodel",
                CheckFileExists = true,
                InitialDirectory = lastModelFile != null && Directory.Exists(Path.GetDirectoryName(lastModelFile)) ? Path.GetDirectoryName(lastModelFile) : null,
            };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            try
            {
                var info = ModelStore.ReadModelFile(dialog.FileName);
                var modelStore = LocalModelStore();
                var installedPackage = modelStore.Available ? modelStore.FindPackage(info.Name) : null;
                pendingImport = info;
                Post(new Dictionary<string, object>
                {
                    ["type"] = "modelImportPreview",
                    ["fileName"] = Path.GetFileName(info.File),
                    ["name"] = info.Name,
                    ["displayName"] = info.DisplayName,
                    ["package"] = info.Package,
                    ["publisher"] = info.Publisher,
                    ["version"] = info.Version,
                    ["layer"] = info.Layer,
                    ["exists"] = installedPackage != null,
                    ["store"] = modelStore.StorePath,
                    ["available"] = modelStore.Available,
                    ["locked"] = installedPackage == null ? new List<string>() : modelStore.LockedFiles(installedPackage),
                });
            }
            catch (ModelOperationException ex)
            {
                pendingImport = null;
                Toast("error", "Not a model file", ex.Message);
            }
        }

        private void ImportModel(bool replace, string confirm)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var info = pendingImport;
            if (info == null || !File.Exists(info.File))
            {
                Toast("warn", "Choose the file again", "The model file is no longer available.");
                return;
            }

            if (replace && !string.Equals(confirm, info.Name, StringComparison.Ordinal))
            {
                Toast("error", "Not replaced", "Type the model name exactly to confirm the replacement.");
                return;
            }

            if (!BeginModelOperation((replace ? "Replacement of " : "Import of ") + info.Name))
            {
                return;
            }

            pendingImport = null;
            Run(() => RunModelOperationAsync(replace ? "replace" : "import", info.Name, async (modelStore, line) =>
            {
                string backup = null;
                if (replace)
                {
                    var package = modelStore.FindPackage(info.Name) ?? throw new ModelOperationException("The model " + info.Name + " is no longer installed; use Import.");
                    CheckLocks(modelStore, package);
                    backup = await BackupAsync(modelStore, info.Name, line);
                    line("Deleting the installed " + info.Name + ": answer Y in ModelUtil's console window.");
                    await modelStore.DeleteAsync(info.Name, package, disposeCts.Token);
                    line("Deleted. Backup: " + backup);
                }

                line("Importing " + Path.GetFileName(info.File) + "…");
                try
                {
                    await modelStore.ImportAsync(info, line, disposeCts.Token);
                }
                catch (ModelOperationException ex) when (backup != null)
                {
                    throw new ModelOperationException(ex.Message + " The previous model was deleted; its backup is " + backup + " (import it to restore).");
                }

                return new Dictionary<string, object> { ["backup"] = backup, ["nextSteps"] = NextStepsAfterChange("import", info.Name) };
            }));
        }

        private void DeleteModel(string model, string confirm)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!string.Equals(confirm, model, StringComparison.Ordinal))
            {
                Toast("error", "Not deleted", "Type the model name exactly to confirm.");
                return;
            }

            if (!BeginModelOperation("Deletion of " + model))
            {
                return;
            }

            Run(() => RunModelOperationAsync("delete", model, async (modelStore, line) =>
            {
                var package = modelStore.FindPackage(model) ?? throw new ModelOperationException("The model " + model + " is not installed in " + modelStore.StorePath + ".");
                CheckLocks(modelStore, package);
                var backup = await BackupAsync(modelStore, model, line);
                line("Deleting " + model + ": answer Y in ModelUtil's console window.");
                await modelStore.DeleteAsync(model, package, disposeCts.Token);
                var packageFolder = Path.Combine(modelStore.StorePath, package);
                var leftover = Directory.Exists(packageFolder) && !Directory.EnumerateFiles(Path.Combine(packageFolder, "Descriptor"), "*.xml").Any()
                    ? packageFolder
                    : null;
                var steps = NextStepsAfterChange("delete", model);
                if (leftover != null)
                {
                    steps.Insert(0, "The package folder " + leftover + " still holds the package's compiled files. Delete it if the package " + package + " is no longer needed (Xora leaves it in place).");
                }

                return new Dictionary<string, object> { ["backup"] = backup, ["nextSteps"] = steps };
            }));
        }

        private static void CheckLocks(ModelStore modelStore, string package)
        {
            var locked = modelStore.LockedFiles(package);
            if (locked.Count > 0)
            {
                throw new ModelOperationException("Files of " + package + " are in use (" + string.Join(", ", locked.Take(4)) + (locked.Count > 4 ? ", …" : string.Empty) +
                                                  "), usually by the local AOS or batch service. Stop the World Wide Web Publishing service and the Microsoft Dynamics 365 Unified Operations: Batch Management Service, then try again. Nothing was changed.");
            }
        }

        private async Task<string> BackupAsync(ModelStore modelStore, string model, Action<string> line)
        {
            var file = Path.Combine(BackupFolder, model + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".axmodel");
            line("Backing up " + model + " to " + file + "…");
            return await modelStore.ExportAsync(model, file, line, disposeCts.Token);
        }

        private void RevealModelFile()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (lastModelFile != null && File.Exists(lastModelFile))
            {
                System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + lastModelFile + "\"");
            }
        }
    }
}
