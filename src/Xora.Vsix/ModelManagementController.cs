using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Xora.Environment;
using Xora.Metadata;
using Xora.Ude;
using Xora.Ude.Bridge;
using Xora.Ude.Models;
using Xora.Ude.Pac;
using Xora.Ude.Packaging;
using Xora.Visualization;
using Task = System.Threading.Tasks.Task;

namespace Xora.Vsix
{
    /// <summary>
    /// Xora Model Management (Extensions › Xora › Model Management): export, import, replace (backup, delete, import)
    /// and delete of the custom models in this machine's metadata store with Microsoft's ModelUtil.exe. It is separate
    /// from UDE Manager (it does not touch a UDE) and from the read-only analysis windows. A backup is exported before
    /// anything is removed; delete runs in ModelUtil's own console for its Y/N confirmation; every outcome is checked
    /// against the store. Visual Studio's "Refresh models" has no public command or API, so it is listed as a next step.
    /// </summary>
    internal sealed class ModelManagementController : IDisposable
    {
        private readonly XoraPackage package;
        private readonly CancellationTokenSource disposeCts = new CancellationTokenSource();
        private GraphHostView view;
        private string operation;
        private AxModelFileInfo pendingImport;
        private string lastModelFile;
        private string storePath;
        private List<Dictionary<string, object>> models = new List<Dictionary<string, object>>();

        public ModelManagementController(XoraPackage package)
        {
            this.package = package;
        }

        private static string BackupFolder => Path.Combine(UdeStore.DefaultFolder, "model-backups");

        private static string ExtensionFolder => Path.GetDirectoryName(typeof(ModelManagementController).Assembly.Location);

        private static string UserDataFolder => Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "Xora", "WebView2");

        public async Task ShowAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var window = await package.ShowToolWindowAsync(typeof(ModelManagementToolWindow), 0, true, package.DisposalToken) as ModelManagementToolWindow
                         ?? throw new InvalidOperationException("Cannot create the Model Management window.");
            if (view == null)
            {
                view = window.View;
                view.RawMessageReceived += (s, json) => OnRawMessage(json);
                view.Diagnostic += (s, text) => XoraLog.Warn("Model Management page: " + text);
#if DEBUG
                const bool devTools = true;
#else
                const bool devTools = false;
#endif
                await view.InitializeAsync(Path.Combine(ExtensionFolder, "web"), UserDataFolder, devTools);
                XoraLog.Info("Model Management opened");
            }
        }

        private void OnRawMessage(string json)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!UdeBridge.TryParse(json, out var message, out var error))
            {
                XoraLog.Warn("Model Management page message rejected: " + error);
                return;
            }

            switch (message.Type)
            {
                case "ready":
                case "rescan":
                    Run(ScanAsync);
                    break;
                case "modelExport":
                    ExportModel(message.Model);
                    break;
                case "modelImportPick":
                    PickModelFile();
                    break;
                case "modelImport":
                    ImportModel(message.Replace, message.Text);
                    break;
                case "modelDelete":
                    DeleteModel(message.Model, message.Text);
                    break;
                case "modelReveal":
                    if (lastModelFile != null && File.Exists(lastModelFile))
                    {
                        System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + lastModelFile + "\"");
                    }

                    break;
                case "log":
                    XoraLog.Warn("Model Management page: " + message.Text);
                    break;
            }
        }

        // ---------------------------------------------------------------- the model list

        private async Task ScanAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            Post(new Dictionary<string, object> { ["type"] = "models", ["scanning"] = true, ["models"] = models, ["store"] = storePath });
            var overrides = package.Options.ToOverrides();
            var (root, list) = await Task.Run(() =>
            {
                var environment = EnvironmentDetector.Detect(overrides);
                var store = environment.MetadataRoots.FirstOrDefault(r => File.Exists(Path.Combine(r, "Bin", "ModelUtil.exe")));
                var catalog = environment.MetadataRoots.Count > 0 ? ModelCatalog.Load(environment.MetadataRoots) : null;
                var rows = new List<Dictionary<string, object>>();
                if (catalog != null)
                {
                    var modelStore = new ModelStore(new ProcessRunner(), store);
                    foreach (var model in catalog.Models.Where(m => !m.IsMicrosoft && UdeValidation.IsModelName(m.Name)).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        var packageName = model.ModelModule ?? model.Package;
                        var owner = catalog.Find(packageName);
                        var installed = owner == null ? null : InstalledModelPackager.Inspect(owner.Root, owner.Name, owner.Models.Select(x => x.Folder).Where(f => !string.IsNullOrEmpty(f)).ToList(), canBuild: false);
                        rows.Add(new Dictionary<string, object>
                        {
                            ["name"] = model.Name,
                            ["displayName"] = string.IsNullOrEmpty(model.DisplayName) ? model.Name : model.DisplayName,
                            ["package"] = packageName,
                            ["publisher"] = model.Publisher,
                            ["built"] = UdePayload.Iso(installed?.BuiltUtc),
                            ["stale"] = installed?.Stale ?? false,
                            ["locked"] = store != null && owner != null && string.Equals(owner.Root, store, StringComparison.OrdinalIgnoreCase) ? modelStore.LockedFiles(owner.Name) : new List<string>(),
                        });
                    }
                }

                return (store, rows);
            });

            storePath = root;
            models = list;
            Post(new Dictionary<string, object>
            {
                ["type"] = "models",
                ["scanning"] = false,
                ["models"] = models,
                ["store"] = root,
                ["available"] = root != null,
                ["problem"] = root == null ? "ModelUtil.exe was not found in a metadata folder (PackagesLocalDirectory\\Bin). Model management needs a development VM with the Finance and Operations tools." : null,
            });
        }

        // ---------------------------------------------------------------- operations

        private ModelStore LocalModelStore() => new ModelStore(new ProcessRunner(), storePath);

        private bool Begin(string description)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (operation != null)
            {
                Toast("warn", "Busy", operation + " is still running.");
                return false;
            }

            if (package.Ude?.IsDeploying == true)
            {
                Toast("warn", "Not now", "Change models after the running UDE deployment has finished.");
                return false;
            }

            operation = description;
            return true;
        }

        private void PostOp(string state, string op, string model, string line, Dictionary<string, object> result = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Post(new Dictionary<string, object> { ["type"] = "modelOp", ["state"] = state, ["op"] = op, ["model"] = model, ["line"] = line, ["result"] = result });
        }

        private async Task RunOperationAsync(string op, string model, Func<ModelStore, Action<string>, Task<Dictionary<string, object>>> body)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var modelStore = LocalModelStore();
            if (!modelStore.Available)
            {
                operation = null;
                PostOp("failed", op, model, "ModelUtil.exe was not found. Model management needs a development VM with the Finance and Operations tools (PackagesLocalDirectory\\Bin).");
                return;
            }

            PostOp("running", op, model, "Starting…");
            void Line(string text)
            {
                XoraLog.Info("Models: " + text);
                _ = package.JoinableTaskFactory.RunAsync(async () =>
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    PostOp("running", op, model, text);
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
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                operation = null;
            }

            XoraLog.Info("Models: " + op + " " + model + (failure == null ? " succeeded" : " failed: " + failure));
            PostOp(failure == null ? "done" : "failed", op, model, failure, result);
            if (failure == null && op != "export")
            {
                await ScanAsync();
            }
        }

        private static List<string> NextSteps(string op, string model) =>
            op == "delete"
                ? new List<string>
                {
                    "In Visual Studio: Extensions › Dynamics 365 › Model Management › Refresh models.",
                    "If the model had tables or fields: synchronize the database (Extensions › Dynamics 365 › Synchronize database).",
                }
                : new List<string>
                {
                    "In Visual Studio: Extensions › Dynamics 365 › Model Management › Refresh models.",
                    "Build it (Extensions › Dynamics 365 › Build models, select " + model + ") and synchronize the database, or deploy it with UDE Manager, which builds it first.",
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
            if (dialog.ShowDialog() != true || !Begin("Export of " + model))
            {
                return;
            }

            var destination = dialog.FileName;
            Run(() => RunOperationAsync("export", model, async (modelStore, line) =>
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

            if (!Begin((replace ? "Replacement of " : "Import of ") + info.Name))
            {
                return;
            }

            pendingImport = null;
            Run(() => RunOperationAsync(replace ? "replace" : "import", info.Name, async (modelStore, line) =>
            {
                string backup = null;
                if (replace)
                {
                    var packageName = modelStore.FindPackage(info.Name) ?? throw new ModelOperationException("The model " + info.Name + " is no longer installed; use Import.");
                    CheckLocks(modelStore, packageName);
                    backup = await BackupAsync(modelStore, info.Name, line);
                    line("Deleting the installed " + info.Name + ": answer Y in ModelUtil's console window.");
                    await modelStore.DeleteAsync(info.Name, packageName, disposeCts.Token);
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

                return new Dictionary<string, object> { ["backup"] = backup, ["nextSteps"] = NextSteps("import", info.Name) };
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

            if (!Begin("Deletion of " + model))
            {
                return;
            }

            Run(() => RunOperationAsync("delete", model, async (modelStore, line) =>
            {
                var packageName = modelStore.FindPackage(model) ?? throw new ModelOperationException("The model " + model + " is not installed in " + modelStore.StorePath + ".");
                CheckLocks(modelStore, packageName);
                var backup = await BackupAsync(modelStore, model, line);
                line("Deleting " + model + ": answer Y in ModelUtil's console window.");
                await modelStore.DeleteAsync(model, packageName, disposeCts.Token);
                var packageFolder = Path.Combine(modelStore.StorePath, packageName);
                var descriptors = Path.Combine(packageFolder, "Descriptor");
                var steps = NextSteps("delete", model);
                if (Directory.Exists(packageFolder) && (!Directory.Exists(descriptors) || !Directory.EnumerateFiles(descriptors, "*.xml").Any()))
                {
                    steps.Insert(0, "The package folder " + packageFolder + " still holds the package's compiled files. Delete it if the package " + packageName + " is no longer needed (Xora leaves it in place).");
                }

                return new Dictionary<string, object> { ["backup"] = backup, ["nextSteps"] = steps };
            }));
        }

        private static void CheckLocks(ModelStore modelStore, string packageName)
        {
            var locked = modelStore.LockedFiles(packageName);
            if (locked.Count > 0)
            {
                throw new ModelOperationException("Files of " + packageName + " are in use (" + string.Join(", ", locked.Take(4)) + (locked.Count > 4 ? ", …" : string.Empty) +
                                                  "), usually by the local AOS or batch service. Stop the World Wide Web Publishing service and the Microsoft Dynamics 365 Unified Operations: Batch Management Service, then try again. Nothing was changed.");
            }
        }

        private async Task<string> BackupAsync(ModelStore modelStore, string model, Action<string> line)
        {
            var file = Path.Combine(BackupFolder, model + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".axmodel");
            line("Backing up " + model + " to " + file + "…");
            return await modelStore.ExportAsync(model, file, line, disposeCts.Token);
        }

        // ---------------------------------------------------------------- plumbing

        private void Toast(string kind, string title, string detail) =>
            Post(new Dictionary<string, object> { ["type"] = "toast", ["kind"] = kind, ["title"] = title, ["detail"] = detail });

        private void Post(object payload)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            view?.PostJson(BridgeProtocol.Serialize(payload));
        }

        private void Run(Func<Task> work)
        {
            _ = package.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await work();
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    XoraLog.Error("Model Management action failed", ex);
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    operation = null;
                    Toast("error", "Something went wrong", ex.Message);
                }
            });
        }

        public void Dispose()
        {
            disposeCts.Cancel();
            disposeCts.Dispose();
        }
    }
}
