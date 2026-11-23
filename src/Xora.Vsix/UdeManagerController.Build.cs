using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using Xora.Ude;
using Xora.Ude.Deployment;
using Xora.Ude.Pac;
using Xora.Ude.Packaging;
using Task = System.Threading.Tasks.Task;

namespace Xora.Vsix
{
    /// <summary>
    /// UDE Manager builds an installed model before packaging it:
    /// <list type="number">
    /// <item>Microsoft's model build (DynamicsSDK <c>BuildMetadata.proj</c>: X++ compiler, labels, reports, best
    /// practices) with Visual Studio's own MSBuild. It needs no project and no earlier build.</item>
    /// <item>Fallback when that is not installed: the model's D365 projects of the open solution through DTE
    /// (<c>SolutionBuild.BuildProject</c> with the unique name from the solution contexts, because D365 projects expose
    /// no path through <c>Project</c> automation).</item>
    /// </list>
    /// </summary>
    internal sealed partial class UdeManagerController : IModelBuilder
    {
        private BuildEvents buildEvents;

        public async Task<ModelBuildResult> BuildAsync(DeploymentRequest request, Action<string> log, CancellationToken cancellationToken)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var dte = Package.GetGlobalService(typeof(DTE)) as DTE;
            if (dte?.Solution?.SolutionBuild != null && dte.Solution.SolutionBuild.BuildState == vsBuildState.vsBuildStateInProgress)
            {
                return new ModelBuildResult { Problem = "Visual Studio is building. Wait for that build to finish, then deploy again." };
            }

            var builder = new MetadataModelBuilder(new ProcessRunner(), VisualStudioMsBuild(dte));
            if (builder.Available && UdeValidation.IsModelName(request.Package) && UdeValidation.IsSafeLocalPath(request.PackagesRoot))
            {
                var work = Path.Combine(store.Folder, "builds", request.Package + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                return await Task.Run(() => builder.BuildAsync(request.PackagesRoot, request.Package, work, log, cancellationToken), cancellationToken);
            }

            if (request.ProjectFiles != null && request.ProjectFiles.Count > 0 && dte?.Solution != null && dte.Solution.IsOpen)
            {
                log("Microsoft's model build is not on this machine; building the model's projects in Visual Studio.");
                return await BuildProjectsAsync(dte, request.ProjectFiles, log, cancellationToken);
            }

            return new ModelBuildResult { Problem = "Neither Microsoft's model build (DynamicsSDK) nor a project of " + request.Model + " in the open solution is available to build it." };
        }

        /// <summary>MSBuild of the running Visual Studio (Common7\IDE → MSBuild\Current\Bin\amd64).</summary>
        private static string VisualStudioMsBuild(DTE dte)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var ide = Path.GetDirectoryName(dte?.FullName ?? string.Empty);
                if (string.IsNullOrEmpty(ide))
                {
                    return null;
                }

                foreach (var relative in new[] { @"..\..\MSBuild\Current\Bin\amd64\MSBuild.exe", @"..\..\MSBuild\Current\Bin\MSBuild.exe" })
                {
                    var candidate = Path.GetFullPath(Path.Combine(ide, relative));
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is System.Runtime.InteropServices.COMException)
            {
            }

            return null;
        }

        private async Task<ModelBuildResult> BuildProjectsAsync(DTE dte, IReadOnlyList<string> projectFiles, Action<string> log, CancellationToken cancellationToken)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var build = dte.Solution.SolutionBuild;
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
    }
}
