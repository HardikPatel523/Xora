using System;
using System.ComponentModel.Design;
using System.Linq;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;

namespace Xora.Vsix
{
    /// <summary>
    /// Command wiring. <c>Xora.Show</c> and <c>Xora.Diagnostics</c> accept an argument, so they can be run from the
    /// Command Window or automation, e.g. <c>Xora.Show /Classes/SalesFormLetter/Methods/run</c> (Impact),
    /// <c>Xora.Show /Tables/CustTable/FieldGroups/AutoReport</c> or <c>Xora.Show /Classes/SalesFormLetter flow</c>.
    /// </summary>
    internal static class CommandHandlers
    {
        public static void Register(XoraPackage package, OleMenuCommandService commands)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            // Xora.Show [path ...] [flow]: no argument uses the X++ editor (method under the caret, otherwise the element);
            // one path (method, element, field, field group, control, …) opens Impact (or Flow with "flow"); two or more paths open Relations.
            commands.AddCommand(Create(package, XoraIds.Show, args =>
            {
                var parts = (args ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var flow = parts.Any(p => string.Equals(p, "flow", StringComparison.OrdinalIgnoreCase));
                var paths = parts.Where(p => !string.Equals(p, "flow", StringComparison.OrdinalIgnoreCase)).ToList();
                if (paths.Count == 0)
                {
                    return package.Controller.ShowFromEditorAsync();
                }

                if (paths.Count > 1)
                {
                    return package.Controller.ShowRelationsAsync(paths);
                }

                return flow ? package.Controller.ShowStructureMapAsync(paths[0]) : package.Controller.ShowImpactAsync(paths[0]);
            }));
            commands.AddCommand(Create(package, XoraIds.ShowFromEditor, _ => package.Controller.ShowFromEditorAsync()));

            // Xora.ShowHistory [path] [part]: no argument uses the X++ editor (method under the caret, otherwise the element).
            commands.AddCommand(Create(package, XoraIds.ShowHistory, args =>
            {
                var parts = (args ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                return parts.Length == 0
                    ? package.Controller.ShowHistoryFromEditorAsync()
                    : package.Controller.ShowHistoryAsync(parts[0], parts.Skip(1).ToArray());
            }));
            commands.AddCommand(Create(package, XoraIds.ShowHistoryFromEditor, _ => package.Controller.ShowHistoryFromEditorAsync()));
            commands.AddCommand(Create(package, XoraIds.FindMethod, _ => package.Controller.ShowFinderAsync()));

            // Xora.PerformanceLens [project | model]: opens Performance Lens; "project" scans the active project's elements,
            // a model name scans that model. Without an argument it shows the scope and waits for Scan.
            commands.AddCommand(Create(package, XoraIds.PerformanceLens, args => package.Controller.ShowPerformanceLensAsync(args)));

            // Xora.FindUnusedCode [project | model]: Performance Lens set to unused code only (needs the cross-reference database).
            commands.AddCommand(Create(package, XoraIds.FindUnusedCode, args => package.Controller.ShowUnusedCodeAsync(args)));

            // Xora.TraceExplorer [path to .etl]: Performance Lens › Trace with the execution tree; with a path, imports that trace.
            commands.AddCommand(Create(package, XoraIds.TraceExplorer, args => package.Controller.ShowTraceExplorerAsync(args)));

            // Xora.ModelDependencies [model or package]: the dependency graph of that item (default: the active project's model).
            commands.AddCommand(Create(package, XoraIds.ModelDependencies, args => package.Controller.ShowModelDependenciesAsync(args)));

            // Xora.UdeManager [workspace | deploy | activity]: the UDE Manager tool window, optionally on a view.
            commands.AddCommand(Create(package, XoraIds.UdeManager, args => package.Ude.ShowAsync(args)));

            // Xora.ModelManagement: export, import, replace and delete of this machine's models (ModelUtil.exe).
            commands.AddCommand(Create(package, XoraIds.ModelManagement, args => package.Models.ShowAsync()));
            commands.AddCommand(Create(package, XoraIds.Diagnostics, async args =>
            {
                await package.Controller.RunDiagnosticsAsync(args);
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (Package.GetGlobalService(typeof(Microsoft.VisualStudio.Shell.Interop.SVsOutputWindow)) is Microsoft.VisualStudio.Shell.Interop.IVsOutputWindow output)
                {
                    var pane = new Guid("fdc76ee7-7940-4440-95f5-6240872b3e49");
                    if (output.GetPane(ref pane, out var window) == 0)
                    {
                        window.Activate();
                    }
                }
            }));
        }

        private static OleMenuCommand Create(XoraPackage package, int id, Func<string, System.Threading.Tasks.Task> handler)
        {
            var command = new OleMenuCommand((sender, e) =>
            {
                var args = (e as OleMenuCmdEventArgs)?.InValue as string;
                package.JoinableTaskFactory.RunAsync(async () =>
                {
                    try
                    {
                        await handler(args);
                    }
                    catch (Exception ex) when (!(ex is OutOfMemoryException))
                    {
                        XoraLog.Error("Command 0x" + id.ToString("x4") + " failed", ex);
                    }
                }).Task.Forget(); // exceptions are handled above; nothing is reported to telemetry
            }, new CommandID(XoraIds.CommandSet, id));
            command.ParametersDescription = "$";
            return command;
        }
    }
}

