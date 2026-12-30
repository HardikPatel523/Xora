using System;
using System.ComponentModel.Design;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Task = System.Threading.Tasks.Task;

namespace Xora.Vsix
{
    internal static class XoraIds
    {
        public const string PackageString = "52d29363-de4d-4121-9ff4-6d4d9f234cf6";
        public const string CommandSetString = "3c568d12-d1a9-430c-ab02-23b03ff2dc4b";
        public const string XppEditorUIContextString = "d250ce63-6c47-480f-8bea-a005a7837242";
        public const string ToolWindowString = "046b7ce7-7d5b-482a-975d-541ab11bc3af";
        public const string OutputWindowString = "34e76e81-ee4a-11d0-ae2e-00a0c90fffc3";

        public static readonly Guid CommandSet = new Guid(CommandSetString);

        public const int Show = 0x0100;
        public const int FindMethod = 0x0101;
        public const int Diagnostics = 0x0102;
        public const int ShowFromEditor = 0x0103;
        public const int ShowHistory = 0x0104;
        public const int ShowHistoryFromEditor = 0x0105;
        public const int PerformanceLens = 0x0106;
        public const int ModelDependencies = 0x0107;
        public const int FindUnusedCode = 0x0108;
        public const int UdeManager = 0x0109;
        public const int ModelManagement = 0x010A;
        public const int TraceExplorer = 0x010B;

        public const string UdeToolWindowString = "6f0b8a52-3c41-4d7e-9a9e-2b8f1c7d5e13";
        public const string ModelToolWindowString = "3d2c9e61-8a4b-4f0e-b7d1-5c6a9e2f4b87";

        public const string Version = "0.12.2-preview";
    }

    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [InstalledProductRegistration("Xora — X++ Developer Intelligence", "Visual Intelligence for X++ Developers", XoraIds.Version)]
    [ProvideMenuResource("Menus.ctmenu", 1)]
    [ProvideToolWindow(typeof(MethodMapToolWindow), Style = VsDockStyle.MDI, MultiInstances = false)]
    [ProvideToolWindow(typeof(UdeManagerToolWindow), Style = VsDockStyle.MDI, MultiInstances = false)]
    [ProvideToolWindow(typeof(ModelManagementToolWindow), Style = VsDockStyle.MDI, MultiInstances = false)]
    [ProvideOptionPage(typeof(XoraOptions), "Xora", "General", 0, 0, true)]
    [ProvideUIContextRule(XoraIds.XppEditorUIContextString,
        name: "Xora: X++ editor active",
        expression: "Xpp",
        termNames: new[] { "Xpp" },
        termValues: new[] { "ActiveEditorContentType:X++" })]
    [Guid(XoraIds.PackageString)]
    public sealed class XoraPackage : AsyncPackage
    {
        internal MethodMapController Controller { get; private set; }

        internal UdeManagerController Ude { get; private set; }

        internal ModelManagementController Models { get; private set; }

        internal XoraOptions Options => (XoraOptions)GetDialogPage(typeof(XoraOptions));

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            XoraLog.Initialize();
            XoraLog.Info("Xora " + XoraIds.Version + " loaded in " + System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileVersionInfo.ProductVersion);

            Controller = new MethodMapController(this);
            Ude = new UdeManagerController(this);
            Models = new ModelManagementController(this);
            if (await GetServiceAsync(typeof(IMenuCommandService)) is OleMenuCommandService commands)
            {
                CommandHandlers.Register(this, commands);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Controller?.Dispose();
                Ude?.Dispose();
                Models?.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
