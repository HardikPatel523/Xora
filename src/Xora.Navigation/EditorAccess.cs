using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using Xora.Core;
using Xora.Metadata;

namespace Xora.Navigation
{
    /// <summary>Snapshot of the active editor, taken on the UI thread.</summary>
    public sealed class EditorSnapshot
    {
        public IWpfTextView View { get; set; }

        public string DocumentPath { get; set; }

        public string ContentType { get; set; }

        public int CaretLine { get; set; }

        public IReadOnlyList<string> Lines { get; set; }

        public bool IsXpp => string.Equals(ContentType, XppContentType, StringComparison.OrdinalIgnoreCase);

        /// <summary>Where the view came from (<c>document window</c> or <c>last active text view</c>), for the log.</summary>
        public string Source { get; set; }

        /// <summary>Content type of the other view that was looked at and not used (e.g. <c>Output</c>), for the log; null if none.</summary>
        public string SkippedContentType { get; set; }

        /// <summary>MEF content type of the D365 X++ editor (verified on tools 7.0.8199.32).</summary>
        public const string XppContentType = "X++";
    }

    /// <summary>The X++ method under the caret, with candidate cross-reference paths to try in order.</summary>
    public sealed class XppEditorContext
    {
        public EditorSnapshot Snapshot { get; set; }

        public XppLocation Location { get; set; }

        public string ElementKind { get; set; }

        public List<string> CandidatePaths { get; } = new List<string>();

        /// <summary>Candidate element ids for the file (Element Map), e.g. <c>/Tables/CustTable</c>.</summary>
        public List<string> ElementCandidates { get; } = new List<string>();

        public override string ToString() =>
            $"doc={Snapshot?.DocumentPath} type={Snapshot?.ContentType} caret={Snapshot?.CaretLine + 1} kind={ElementKind} " +
            $"class={Location?.RootClass} nested={Location?.NestedClass} method={Location?.Method} candidates=[{string.Join(", ", CandidatePaths)}] " +
            $"from={Snapshot?.Source}{(Snapshot?.SkippedContentType != null ? " (skipped " + Snapshot.SkippedContentType + ")" : string.Empty)}";
    }

    public static class EditorAccess
    {
        /// <summary>
        /// The editor the user works in: the active document window's text view first (so a tool window such as Output,
        /// whose pane is also a text view, never stands in for the code editor), then the text manager's last active view.
        /// An X++ view wins; otherwise the first view found is returned.
        /// </summary>
        public static EditorSnapshot GetActiveSnapshot()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var document = CreateSnapshot(ActiveDocumentView(), "document window");
            var last = CreateSnapshot(LastActiveTextView(), "last active text view");
            var chosen = document?.IsXpp == true ? document : last?.IsXpp == true ? last : document ?? last;
            var other = ReferenceEquals(chosen, document) ? last : document;
            if (chosen != null && other != null && !ReferenceEquals(other.View, chosen.View))
            {
                chosen.SkippedContentType = other.ContentType;
            }

            return chosen;
        }

        /// <summary>Text view of the active document window (the last document the user worked in), or null.</summary>
        private static IVsTextView ActiveDocumentView()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Package.GetGlobalService(typeof(SVsShellMonitorSelection)) is IVsMonitorSelection selection &&
                selection.GetCurrentElementValue((uint)VSConstants.VSSELELEMID.SEID_DocumentFrame, out var value) == VSConstants.S_OK &&
                value is IVsWindowFrame frame)
            {
                return VsShellUtilities.GetTextView(frame);
            }

            return null;
        }

        /// <summary>The text manager's last active text view; this can be a tool window pane (Output, Immediate).</summary>
        private static IVsTextView LastActiveTextView()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return Package.GetGlobalService(typeof(SVsTextManager)) is IVsTextManager textManager &&
                   textManager.GetActiveView(0, null, out var vsView) == VSConstants.S_OK
                ? vsView
                : null;
        }

        private static EditorSnapshot CreateSnapshot(IVsTextView vsView, string source)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (vsView == null)
            {
                return null;
            }

            var componentModel = Package.GetGlobalService(typeof(SComponentModel)) as IComponentModel;
            var adapters = componentModel?.GetService<IVsEditorAdaptersFactoryService>();
            var view = adapters?.GetWpfTextView(vsView);
            if (view == null)
            {
                return null;
            }

            var snapshot = view.TextBuffer.CurrentSnapshot;
            view.TextBuffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document);
            return new EditorSnapshot
            {
                View = view,
                Source = source,
                DocumentPath = document?.FilePath,
                ContentType = view.TextBuffer.ContentType.TypeName,
                CaretLine = snapshot.GetLineNumberFromPosition(view.Caret.Position.BufferPosition.Position),
                Lines = snapshot.Lines.Select(l => l.GetText()).ToList(),
            };
        }

        /// <summary>Resolves the X++ class/method under the caret. Returns null when the active editor is not X++.</summary>
        public static XppEditorContext GetXppContext(EditorSnapshot snapshot)
        {
            if (snapshot == null || !snapshot.IsXpp)
            {
                return null;
            }

            var location = XppSourceScanner.Locate(snapshot.Lines, snapshot.CaretLine);
            var context = new XppEditorContext { Snapshot = snapshot, Location = location, ElementKind = InferElementKind(snapshot) };
            if (location.RootClass == null)
            {
                return context;
            }

            var kinds = context.ElementKind != null ? new[] { context.ElementKind } : new[] { "Class", "Table", "Form" };
            foreach (var kind in kinds)
            {
                var root = ElementKinds.ByKind(kind)?.CodeRoot;
                if (root != null)
                {
                    context.ElementCandidates.Add("/" + root + "/" + location.RootClass);
                }
            }

            if (location.Method == null)
            {
                return context;
            }

            foreach (var kind in kinds)
            {
                if (kind == "Form" && location.NestedClass != null)
                {
                    context.CandidatePaths.Add(ElementPath.ForMethod(kind, location.RootClass, location.Method, "Controls", location.NestedClass));
                    context.CandidatePaths.Add(ElementPath.ForMethod(kind, location.RootClass, location.Method, "DataSources", location.NestedClass));
                }
                else
                {
                    context.CandidatePaths.Add(ElementPath.ForMethod(kind, location.RootClass, location.Method));
                }
            }

            return context;
        }

        /// <summary>Moves the caret to a 0-based line and centers it.</summary>
        public static void MoveCaretTo(IWpfTextView view, int line, string highlight = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var snapshot = view.TextBuffer.CurrentSnapshot;
            line = Math.Max(0, Math.Min(snapshot.LineCount - 1, line));
            var textLine = snapshot.GetLineFromLineNumber(line);
            var text = textLine.GetText();
            var column = highlight == null ? -1 : text.IndexOf(highlight, StringComparison.OrdinalIgnoreCase);
            if (column < 0)
            {
                column = text.Length - text.TrimStart().Length;
            }

            var point = new SnapshotPoint(snapshot, textLine.Start.Position + column);
            view.Caret.MoveTo(point);
            view.Selection.Select(new SnapshotSpan(point, highlight != null && column >= 0 && column + highlight.Length <= text.Length ? highlight.Length : 0), false);
            view.ViewScroller.EnsureSpanVisible(new SnapshotSpan(point, 0), EnsureSpanVisibleOptions.AlwaysCenter);
            view.VisualElement.Focus();
        }

        private static string InferElementKind(EditorSnapshot snapshot)
        {
            // The D365 code editor (tools 7.0.8199) edits ...\bin\XppSource\<Model>\AxClass_<Name>.xpp;
            // element XML files live in ...\<Model>\AxClass\<Name>.xml.
            var path = snapshot.DocumentPath ?? string.Empty;
            var fileName = Path.GetFileName(path) ?? string.Empty;
            var underscore = fileName.IndexOf('_');
            var folder = fileName.EndsWith(".xpp", StringComparison.OrdinalIgnoreCase) && fileName.StartsWith("Ax", StringComparison.Ordinal) && underscore > 2
                ? fileName.Substring(0, underscore)
                : Path.GetFileName(Path.GetDirectoryName(path) ?? string.Empty) ?? string.Empty;
            var byFolder = ElementKinds.All.FirstOrDefault(k => string.Equals(k.AotFolder, folder, StringComparison.OrdinalIgnoreCase));
            if (byFolder != null)
            {
                return byFolder.Kind;
            }

            var first = snapshot.Lines.FirstOrDefault(l => XppSourceScanner.ClassNameAt(l) != null) ?? string.Empty;
            if (first.IndexOf("extends FormRun", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "Form";
            }

            if (first.IndexOf("extends common", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "Table";
            }

            return null;
        }
    }
}
