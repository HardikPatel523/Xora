using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Xora.Core;
using Xora.Metadata;

namespace Xora.Navigation
{
    public sealed class NavigationResult
    {
        public bool Success { get; set; }

        /// <summary>Which strategy worked: d365-editor, vs-editor or none.</summary>
        public string Strategy { get; set; }

        public string Message { get; set; }

        /// <summary>0-based line where the caret was placed, or -1.</summary>
        public int Line { get; set; } = -1;

        /// <summary>True when the recorded xref line pointed directly at the call.</summary>
        public bool CallSiteMatched { get; set; }

        public override string ToString() => $"{(Success ? "ok" : "failed")} via {Strategy}: {Message} (line {Line + 1}, callSiteMatched={CallSiteMatched})";
    }

    /// <summary>
    /// Opens the X++ source of a method. Strategy: D365 code editor via <see cref="D365ToolsAdapter"/>, then
    /// Visual Studio's registered editor for the element XML. The method line is located in the editor text, so the
    /// result does not depend on how the D365 editor numbers lines.
    /// </summary>
    public sealed class XppNavigator
    {
        private readonly IServiceProvider serviceProvider;
        private readonly Func<ElementPath, string, string> findElementFile;

        public XppNavigator(IServiceProvider serviceProvider, Func<ElementPath, string, string> findElementFile)
        {
            this.serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
            this.findElementFile = findElementFile ?? throw new ArgumentNullException(nameof(findElementFile));
        }

        /// <param name="path">Method to open.</param>
        /// <param name="module">Package that owns the element (from xref), used to find the file quickly.</param>
        /// <param name="callSiteLine">Optional xref line of a call inside <paramref name="path"/>.</param>
        /// <param name="callTarget">Method name expected at the call site.</param>
        /// <param name="lineOffset">Optional: lines below the method declaration to place the caret on (a statement inside the method).</param>
        public async Task<NavigationResult> NavigateAsync(ElementPath path, string module, int? callSiteLine, string callTarget, CancellationToken cancellationToken, int? lineOffset = null)
        {
            var file = await Task.Run(() => findElementFile(path, module), cancellationToken).ConfigureAwait(false);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (file == null)
            {
                return new NavigationResult { Strategy = "none", Message = $"The source file of {path.OwnerDisplay} was not found in the metadata folders." };
            }

            var strategy = "d365-editor";
            if (!D365ToolsAdapter.TryOpenXppSource(serviceProvider, file, callSiteLine ?? 1, 1, out var error))
            {
                strategy = "vs-editor";
                try
                {
                    VsShellUtilities.OpenDocument(serviceProvider, file);
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    return new NavigationResult { Strategy = "none", Message = "Could not open " + file + ": " + error + " / " + ex.Message };
                }
            }

            var snapshot = await WaitForXppViewAsync(path, cancellationToken);
            if (snapshot == null)
            {
                return new NavigationResult
                {
                    Success = true,
                    Strategy = strategy,
                    Message = "Opened " + path.OwnerDisplay + (error != null ? " (D365 code editor unavailable: " + error + ")" : string.Empty) + "; the method could not be located automatically.",
                };
            }

            var methodLine = XppSourceScanner.FindMethodLine(snapshot.Lines, path.MethodName, path.InnerOwnerName);
            if (callSiteLine.HasValue && !string.IsNullOrEmpty(callTarget))
            {
                var callLine = FindCallSite(snapshot, callSiteLine.Value - 1, methodLine, callTarget, out var matched);
                if (callLine >= 0)
                {
                    EditorAccess.MoveCaretTo(snapshot.View, callLine, callTarget);
                    return new NavigationResult { Success = true, Strategy = strategy, Line = callLine, CallSiteMatched = matched, Message = "Call site of " + callTarget };
                }
            }

            if (methodLine >= 0 && lineOffset.HasValue && lineOffset.Value > 0)
            {
                var end = XppSourceScanner.FindBlockEnd(snapshot.Lines, methodLine);
                var target = methodLine + lineOffset.Value;
                if (target < snapshot.Lines.Count && (end < 0 || target <= end))
                {
                    EditorAccess.MoveCaretTo(snapshot.View, target);
                    return new NavigationResult { Success = true, Strategy = strategy, Line = target, Message = path.Display };
                }
            }

            if (methodLine >= 0)
            {
                EditorAccess.MoveCaretTo(snapshot.View, methodLine, path.MethodName);
                return new NavigationResult { Success = true, Strategy = strategy, Line = methodLine, Message = path.Display };
            }

            return new NavigationResult { Success = true, Strategy = strategy, Message = "Opened " + path.OwnerDisplay + ", but method " + path.MethodName + " was not found in the editor text." };
        }

        /// <summary>Opens an element: classes in the X++ code editor, everything else in its D365 designer.</summary>
        public async Task<NavigationResult> OpenElementAsync(ElementPath element, string module, CancellationToken cancellationToken)
        {
            var root = ElementPath.Parse(element.ElementRootPath);
            var file = await Task.Run(() => findElementFile(root, module), cancellationToken).ConfigureAwait(false);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (file == null)
            {
                return new NavigationResult { Strategy = "none", Message = $"The file of {root.ElementName} ({root.ElementKindDisplay}) was not found in the metadata folders." };
            }

            string error;
            if (root.ElementKind == "Class")
            {
                if (D365ToolsAdapter.TryOpenXppSource(serviceProvider, file, 1, 1, out error))
                {
                    return new NavigationResult { Success = true, Strategy = "d365-editor", Line = 0, Message = root.ElementName };
                }
            }
            else if (D365ToolsAdapter.TryOpenDesigner(serviceProvider, file, out error))
            {
                return new NavigationResult { Success = true, Strategy = "d365-designer", Line = 0, Message = root.ElementName + " designer" };
            }

            try
            {
                VsShellUtilities.OpenDocument(serviceProvider, file);
                return new NavigationResult { Success = true, Strategy = "vs-editor", Line = 0, Message = root.ElementName + (error != null ? " (D365 tools: " + error + ")" : string.Empty) };
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                return new NavigationResult { Strategy = "none", Message = "Could not open " + file + ": " + ex.Message };
            }
        }

        private static int FindCallSite(EditorSnapshot snapshot, int recordedLine, int methodLine, string callTarget, out bool matched)
        {
            matched = false;
            if (recordedLine >= 0 && recordedLine < snapshot.Lines.Count && snapshot.Lines[recordedLine].IndexOf(callTarget, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                matched = true;
                return recordedLine;
            }

            if (methodLine < 0)
            {
                return -1;
            }

            var end = XppSourceScanner.FindBlockEnd(snapshot.Lines, methodLine);
            for (var i = methodLine + 1; i <= (end < 0 ? snapshot.Lines.Count - 1 : end); i++)
            {
                if (snapshot.Lines[i].IndexOf(callTarget, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return i;
                }
            }

            return -1;
        }

        private static async Task<EditorSnapshot> WaitForXppViewAsync(ElementPath path, CancellationToken cancellationToken)
        {
            // The D365 editor creates its view asynchronously; poll briefly on the UI thread.
            for (var attempt = 0; attempt < 20; attempt++)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                var snapshot = EditorAccess.GetActiveSnapshot();
                if (snapshot != null && snapshot.IsXpp &&
                    snapshot.Lines.Count > 0 && ContainsClass(snapshot, path.ElementName))
                {
                    return snapshot;
                }

                await Task.Delay(100, cancellationToken);
            }

            return null;
        }

        private static bool ContainsClass(EditorSnapshot snapshot, string elementName)
        {
            foreach (var line in snapshot.Lines)
            {
                if (string.Equals(XppSourceScanner.ClassNameAt(line), elementName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
