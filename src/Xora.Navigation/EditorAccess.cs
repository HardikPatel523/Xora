using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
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
            $"class={Location?.RootClass} nested={Location?.NestedClass} method={Location?.Method} candidates=[{string.Join(", ", CandidatePaths)}]";
    }

    public static class EditorAccess
    {
        public static EditorSnapshot GetActiveSnapshot()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(Package.GetGlobalService(typeof(SVsTextManager)) is IVsTextManager textManager) ||
                textManager.GetActiveView(0, null, out var vsView) != 0 || vsView == null)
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
