using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Xora.Visualization;

namespace Xora.Vsix
{
    /// <summary>
    /// Xora UDE Manager: a regular Visual Studio tool window (dock, float, tab, move between monitors; position kept by
    /// Visual Studio's window layout). Hosts the bundled <c>web/ude</c> page in WebView2 with its own message contract.
    /// </summary>
    [Guid(XoraIds.UdeToolWindowString)]
    public sealed class UdeManagerToolWindow : ToolWindowPane
    {
        public UdeManagerToolWindow()
            : base(null)
        {
            Caption = "Xora UDE Manager";
            BitmapImageMoniker = KnownMonikers.CloudServer;
            View = new GraphHostView("ude/index.html", customProtocol: true);
            View.SetBackground(System.Windows.Media.Color.FromRgb(0xf7, 0xf8, 0xfb));
            Content = View;
        }

        public GraphHostView View { get; }
    }
}
