using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Xora.Analysis.Models;
using Xora.Navigation;
using Xora.Visualization;
using Task = System.Threading.Tasks.Task;

namespace Xora.Vsix
{
    /// <summary>Model &amp; Package Dependencies: a read-only graph from the installed model descriptors.</summary>
    internal sealed partial class MethodMapController
    {
        /// <summary>Extensions › Xora › Model Dependencies (Command Window: <c>Xora.ModelDependencies [model or package]</c>).</summary>
        public async Task ShowModelDependenciesAsync(string arguments)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            await EnsureViewAsync();
            Post(new Dictionary<string, object> { ["type"] = "modelOpen" });
            await ModelInitAsync(reload: false, (arguments ?? string.Empty).Trim());
        }

        private void OnModelMessage(BridgeMessage message)
        {
            switch (message.Type)
            {
                case "modelInit":
                    _ = package.JoinableTaskFactory.RunAsync(() => ModelInitAsync(false, null));
                    break;
                case "modelRefresh":
                    _ = package.JoinableTaskFactory.RunAsync(() => ModelInitAsync(true, null));
                    break;
                case "modelGraph":
                    _ = package.JoinableTaskFactory.RunAsync(() => ModelGraphAsync(message.Node, message.Dependencies, message.Transitive));
                    break;
                case "openDescriptor":
                    _ = package.JoinableTaskFactory.RunAsync(() => OpenDescriptorAsync(message.Node));
                    break;
            }
        }

        private async Task<ModelDependencyService> DependenciesAsync(bool reload)
        {
            var metadata = await GetMetadataAsync(reload, package.DisposalToken);
            if (metadata.Dependencies == null)
            {
                metadata.Dependencies = await Task.Run(() => new ModelDependencyService(metadata.Catalog));
            }

            return metadata.Dependencies;
        }

        /// <summary>The searchable list of models and packages, the environment's metadata roots, and the default selection.</summary>
        private async Task ModelInitAsync(bool reload, string requested)
        {
            try
            {
                var service = await DependenciesAsync(reload);
                var metadata = await GetMetadataAsync(false, package.DisposalToken);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var active = ProjectAccess.GetActiveD365Project();
                string selected = null;
                string problem = null;
                if (!string.IsNullOrEmpty(requested))
                {
                    selected = service.Resolve(requested, out problem);
                }
                else if (active.Project?.Model != null)
                {
                    selected = service.Resolve(active.Project.Model, out problem);
                    if (selected == null)
                    {
                        problem = $"Project {active.Project.ProjectName} belongs to model {active.Project.Model}, which is not installed under the metadata folders.";
                    }
                }

                Post(new Dictionary<string, object>
                {
                    ["type"] = "modelInit",
                    ["items"] = ModelGraphPayload.Items(service),
                    ["selected"] = selected,
                    ["requested"] = !string.IsNullOrEmpty(requested) && selected != null, // a command's explicit choice wins over the default
                    ["problem"] = problem,
                    ["project"] = ProjectPayload(active),
                    ["metadata"] = MetadataPayload(metadata),
                    ["issues"] = service.Issues.Take(200).ToList(),
                    ["issueCount"] = service.Issues.Count,
                    ["catalogIssues"] = metadata.Catalog.Issues.Take(50).Select(i => i.Message).ToList(),
                    ["reloaded"] = reload,
                });
                XoraLog.Info($"Model Dependencies: {service.AllNodes.Count} nodes, {service.Cycles.Count} cycles, {service.Issues.Count} issues; selected {selected ?? "(none)"}");
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException) && !(ex is OperationCanceledException))
            {
                await ReportErrorAsync("Could not read the model descriptors", ex);
            }
        }

        private async Task ModelGraphAsync(string node, bool dependencies, bool transitive)
        {
            try
            {
                var service = await DependenciesAsync(false);
                var graph = await Task.Run(() => service.Query(new DependencyGraphRequest { Selected = node, Dependencies = dependencies, Transitive = transitive }));
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Post(ModelGraphPayload.Graph(graph));
                XoraLog.Info($"Model graph {node} ({(dependencies ? "dependencies" : "dependents")}, {(transitive ? "transitive" : "direct")}): {graph.Nodes.Count} nodes, {graph.Edges.Count} edges, truncated={graph.Truncated}");
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException) && !(ex is OperationCanceledException))
            {
                await ReportErrorAsync("Could not build the dependency graph", ex, toast: true);
            }
        }

        /// <summary>Opens a model's descriptor (or a package's first model descriptor) in the Visual Studio XML editor. Read-only use.</summary>
        private async Task OpenDescriptorAsync(string node)
        {
            try
            {
                var service = await DependenciesAsync(false);
                var info = service.Node(node);
                var file = info?.DescriptorFile;
                if (file == null && info?.Kind == "package")
                {
                    file = service.AllNodes.Where(n => n.Kind == "model" && string.Equals(n.Package, info.Package, StringComparison.OrdinalIgnoreCase))
                        .Select(n => n.DescriptorFile).FirstOrDefault(f => f != null);
                }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (file == null || !File.Exists(file))
                {
                    Post(new Dictionary<string, object> { ["type"] = "toast", ["level"] = "warning", ["text"] = "No descriptor file is installed for " + (info?.Name ?? node) + "." });
                    return;
                }

                VsShellUtilities.OpenDocument(package, file);
                Post(new Dictionary<string, object> { ["type"] = "toast", ["level"] = "info", ["text"] = "Opened " + Path.GetFileName(file) + " (read it only; build, sync and deploy stay separate)" });
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException) && !(ex is OperationCanceledException))
            {
                await ReportErrorAsync("Could not open the descriptor", ex, toast: true);
            }
        }
    }
}
