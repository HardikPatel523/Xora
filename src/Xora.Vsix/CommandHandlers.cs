using System;
using System.ComponentModel.Design;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;

namespace Xora.Vsix
{
    /// <summary>
    /// Command wiring. <c>Xora.ShowMethodMap</c> and <c>Xora.Diagnostics</c> accept an argument, so they can be run
    /// from the Command Window or automation, e.g. <c>Xora.ShowMethodMap /Classes/SalesFormLetter/Methods/run</c>.
    /// </summary>
    internal static class CommandHandlers
    {
        public static void Register(XoraPackage package, OleMenuCommandService commands)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            commands.AddCommand(Create(package, XoraIds.ShowMethodMap, args =>
                string.IsNullOrWhiteSpace(args)
                    ? package.Controller.ShowFromEditorAsync()
                    : package.Controller.ShowMethodMapAsync(args.Trim())));
            commands.AddCommand(Create(package, XoraIds.ShowMethodMapFromEditor, _ => package.Controller.ShowFromEditorAsync()));
            commands.AddCommand(Create(package, XoraIds.ShowElementMap, args =>
                string.IsNullOrWhiteSpace(args)
                    ? package.Controller.ShowElementFromEditorAsync()
                    : package.Controller.ShowMethodMapAsync(args.Trim())));
            commands.AddCommand(Create(package, XoraIds.ShowElementMapFromEditor, _ => package.Controller.ShowElementFromEditorAsync()));
            commands.AddCommand(Create(package, XoraIds.ShowStructureMap, args =>
                string.IsNullOrWhiteSpace(args)
                    ? package.Controller.ShowStructureFromEditorAsync()
                    : package.Controller.ShowStructureMapAsync(args.Trim())));
            commands.AddCommand(Create(package, XoraIds.ShowStructureMapFromEditor, _ => package.Controller.ShowStructureFromEditorAsync()));
            commands.AddCommand(Create(package, XoraIds.FindMethod, _ => package.Controller.ShowFinderAsync()));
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

