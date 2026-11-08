using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Xora.Visualization;

namespace Xora.Vsix
{
    [Guid(XoraIds.ToolWindowString)]
    public sealed class MethodMapToolWindow : ToolWindowPane
    {
        public MethodMapToolWindow()
            : base(null)
        {
            Caption = "Xora";
            BitmapImageMoniker = KnownMonikers.CallHierarchy;
            View = new GraphHostView();
            Content = View;
        }

        public GraphHostView View { get; }
    }
}
