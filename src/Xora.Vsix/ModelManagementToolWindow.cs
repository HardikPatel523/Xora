using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Xora.Visualization;

namespace Xora.Vsix
{
    /// <summary>
    /// Xora Model Management: export, import, replace and delete of this machine's models (a regular, dockable Visual
    /// Studio tool window hosting the bundled <c>web/models</c> page).
    /// </summary>
    [Guid(XoraIds.ModelToolWindowString)]
    public sealed class ModelManagementToolWindow : ToolWindowPane
    {
        public ModelManagementToolWindow()
            : base(null)
        {
            Caption = "Xora Model Management";
            BitmapImageMoniker = KnownMonikers.Library;
            View = new GraphHostView("models/index.html", customProtocol: true);
            View.SetBackground(System.Windows.Media.Color.FromRgb(0xf7, 0xf8, 0xfb));
            Content = View;
        }

        public GraphHostView View { get; }
    }
}
