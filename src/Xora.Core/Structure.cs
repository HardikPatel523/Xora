using System;
using System.Collections.Generic;
using System.Linq;

namespace Xora.Core
{
    /// <summary>X++ source of one method as stored in an element file.</summary>
    public sealed class MethodSource
    {
        /// <summary>Cross-reference style path, e.g. <c>/Classes/SalesFormLetter/Methods/run</c>.</summary>
        public string Path { get; set; }

        public string Name { get; set; }

        public string Source { get; set; }
    }

    /// <summary>The X++ code of an element: its declaration and its methods (including nested form members).</summary>
    public sealed class ElementSource
    {
        /// <summary>Class/table declaration, or the <c>classDeclaration</c> of a form. Null when the element has none.</summary>
        public string Declaration { get; set; }

        public IReadOnlyList<MethodSource> Methods { get; set; } = new MethodSource[0];

        /// <summary>The element file the source was read from.</summary>
        public string File { get; set; }
    }

    /// <summary>Reads X++ source code from element files. Used for Structure Map code previews.</summary>
    public interface IMethodSourceProvider
    {
        /// <summary>Source of the element that owns <paramref name="path"/>, or null when its file cannot be found.</summary>
        ElementSource GetElementSource(ElementPath path, string module);
    }

    /// <summary>The first lines of a method, without leading doc comments and with common indentation removed.</summary>
    public sealed class CodePreview
    {
        public const int MaxLineLength = 160;

        private CodePreview(IReadOnlyList<string> lines, int totalLines)
        {
            Lines = lines;
            TotalLines = totalLines;
        }

        /// <summary>Lines shown in the preview (at most the requested number).</summary>
        public IReadOnlyList<string> Lines { get; }

        /// <summary>Number of lines in the method after doc comments and surrounding blank lines are removed.</summary>
        public int TotalLines { get; }

        public bool Truncated => TotalLines > Lines.Count;

        public static CodePreview Create(string source, int maxLines)
        {
            var lines = (source ?? string.Empty)
                .Replace("\r\n", "\n").Replace('\r', '\n')
                .Split('\n')
                .Select(l => l.Replace("\t", "    ").TrimEnd())
                .ToList();

            var start = 0;
            while (start < lines.Count && (lines[start].Length == 0 || lines[start].TrimStart().StartsWith("///", StringComparison.Ordinal)))
            {
                start++;
            }

            var end = lines.Count;
            while (end > start && lines[end - 1].Length == 0)
            {
                end--;
            }

            var body = lines.GetRange(start, end - start);
            var indent = body.Where(l => l.Length > 0).Select(l => l.Length - l.TrimStart().Length).DefaultIfEmpty(0).Min();
            var shown = body
                .Take(Math.Max(0, maxLines))
                .Select(l => l.Length >= indent ? l.Substring(indent) : l.TrimStart())
                .Select(l => l.Length > MaxLineLength ? l.Substring(0, MaxLineLength - 1) + "…" : l)
                .ToList();
            return new CodePreview(shown, body.Count);
        }
    }

    /// <summary>
    /// The declaration of an X++ method, read from its source: access modifier, other modifiers, return type, name and
    /// parameters. Doc comments and attributes (also multi-line ones) are skipped. Lightweight text scan, not a parser.
    /// </summary>
    public sealed class MethodSignature
    {
        private static readonly HashSet<string> AccessWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "public", "private", "protected", "internal",
        };

        private static readonly HashSet<string> ModifierWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "static", "final", "abstract", "client", "server", "display", "edit", "delegate", "extern", "override", "virtual",
        };

        private MethodSignature(string access, IReadOnlyList<string> modifiers, string returnType, string name, string parameters)
        {
            Access = access;
            Modifiers = modifiers;
            ReturnType = returnType;
            Name = name;
            Parameters = parameters;
        }

        /// <summary>The written access modifier (public, private, protected, internal), or null when none is written.</summary>
        public string Access { get; }

        /// <summary>Other modifiers in source order, e.g. static, final, display.</summary>
        public IReadOnlyList<string> Modifiers { get; }

        /// <summary>Return type, or null for constructors (<c>new</c>).</summary>
        public string ReturnType { get; }

        public string Name { get; }

        /// <summary>Parameter list without parentheses, whitespace collapsed (empty when there are none).</summary>
        public string Parameters { get; }

        /// <summary>Reads the declaration from a method's source; null when no declaration is found.</summary>
        public static MethodSignature Parse(string source)
        {
            var header = Header(source);
            if (header == null)
            {
                return null;
            }

            var open = header.IndexOf('(');
            if (open < 0)
            {
                return null;
            }

            var close = MatchingClose(header, open, '(', ')');
            var parameters = Collapse(close > open ? header.Substring(open + 1, close - open - 1) : header.Substring(open + 1));
            var words = header.Substring(0, open).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                return null;
            }

            string access = null;
            var modifiers = new List<string>();
            var index = 0;
            for (; index < words.Length - 1; index++)
            {
                if (AccessWords.Contains(words[index]))
                {
                    access = access ?? words[index].ToLowerInvariant();
                }
                else if (ModifierWords.Contains(words[index]))
                {
                    modifiers.Add(words[index].ToLowerInvariant());
                }
                else
                {
                    break;
                }
            }

            var returnType = index < words.Length - 1 ? string.Join(" ", words, index, words.Length - 1 - index) : null;
            return new MethodSignature(access, modifiers, returnType, words[words.Length - 1], parameters);
        }

        /// <summary>One-line class/table/form declaration, e.g. <c>public class SalesFormLetter extends FormLetter</c>.</summary>
        public static string DeclarationHeader(string declaration)
        {
            var header = Header(declaration);
            return string.IsNullOrEmpty(header) ? null : header;
        }

        /// <summary>
        /// Text from the first code line up to the body (<c>{</c>) or <c>;</c>. Skips comments (line and block), attributes,
        /// macro lines (<c>#define…</c>) and leading <c>using …;</c> statements.
        /// </summary>
        private static string Header(string source)
        {
            var text = new System.Text.StringBuilder();
            var withoutBlocks = System.Text.RegularExpressions.Regex.Replace(source ?? string.Empty, @"/\*[\s\S]*?\*/", " ");
            var lines = withoutBlocks.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            foreach (var raw in lines.Take(80))
            {
                var line = raw.Trim();
                var comment = line.IndexOf("//", StringComparison.Ordinal);
                if (comment >= 0)
                {
                    line = line.Substring(0, comment).Trim();
                }

                var leading = text.Length == 0;
                if (line.Length == 0 || (leading && line.StartsWith("#", StringComparison.Ordinal)) ||
                    (leading && line.StartsWith("using ", StringComparison.Ordinal) && line.EndsWith(";", StringComparison.Ordinal)))
                {
                    continue;
                }

                text.Append(line).Append(' ');
                if (line.IndexOf('{') >= 0)
                {
                    break;
                }
            }

            var s = StripAttributes(text.ToString().Trim());
            var end = s.IndexOfAny(new[] { '{', ';' });
            return Collapse(end >= 0 ? s.Substring(0, end) : s);
        }

        private static string StripAttributes(string s)
        {
            while (s.StartsWith("[", StringComparison.Ordinal))
            {
                var close = MatchingClose(s, 0, '[', ']');
                if (close < 0)
                {
                    return string.Empty;
                }

                s = s.Substring(close + 1).TrimStart();
            }

            return s;
        }

        private static int MatchingClose(string s, int open, char openChar, char closeChar)
        {
            var depth = 0;
            for (var i = open; i < s.Length; i++)
            {
                if (s[i] == '"' || s[i] == '\'')
                {
                    var end = s.IndexOf(s[i], i + 1);
                    i = end < 0 ? s.Length : end;
                    continue;
                }

                if (s[i] == openChar)
                {
                    depth++;
                }
                else if (s[i] == closeChar && --depth == 0)
                {
                    return i;
                }
            }

            return -1;
        }

        private static string Collapse(string s) =>
            System.Text.RegularExpressions.Regex.Replace(s ?? string.Empty, @"\s+", " ").Replace("( ", "(").Replace(" )", ")").Trim();
    }

    /// <summary>A card in a Structure Map: an element (the root) or a method with its code.</summary>
    public sealed class StructureNode
    {
        /// <summary>Cross-reference path of the element or method.</summary>
        public string Id { get; set; }

        /// <summary>Method name, or the element name for the root.</summary>
        public string Label { get; set; }

        /// <summary>Owner display (e.g. <c>CustTable › AddressBooks</c>), or the element kind for the root.</summary>
        public string Owner { get; set; }

        /// <summary><c>element</c> or <c>method</c>.</summary>
        public string Kind { get; set; } = "method";

        public string ElementKind { get; set; }

        public string Module { get; set; }

        public bool IsCustom { get; set; }

        /// <summary>The method's code (or the root's declaration), up to the configured line limit; empty when no source was found.</summary>
        public IReadOnlyList<string> Code { get; set; } = new string[0];

        /// <summary>Total lines of the method (or declaration).</summary>
        public int CodeLines { get; set; }

        /// <summary>Declaration of a method card; null when its source was not found or not understood.</summary>
        public MethodSignature Signature { get; set; }

        /// <summary>One-line declaration of the root element, e.g. <c>public class A extends B</c>.</summary>
        public string Header { get; set; }

        public bool HasSource { get; set; }

        /// <summary>Recorded method calls made by this method; -1 when the method is not in the cross-reference database.</summary>
        public int Calls { get; set; }

        /// <summary>First line in the parent method where this method is called (0 for members of the root).</summary>
        public int Line { get; set; }

        /// <summary>Number of recorded calls from the parent method to this one.</summary>
        public int References { get; set; }

        /// <summary>Short explanation, e.g. why the code or the calls are missing.</summary>
        public string Note { get; set; }

        /// <summary>
        /// For a possible implementation listed under a call to an interface or abstract method: that method's path. Which
        /// implementation runs depends on the object at runtime.
        /// </summary>
        public string ImplementsId { get; set; }

        /// <summary>
        /// On a path opened from Impact, how this card is reached from its parent when it is not a recorded call:
        /// <c>implements</c> (base or interface call), <c>wraps</c> (Chain of Command) or <c>handles</c> (event handler).
        /// </summary>
        public string PathLink { get; set; }

        /// <summary>Children: members of the root, or calls of a method. Null when not loaded yet.</summary>
        public List<StructureNode> Children { get; set; }

        /// <summary>Total children before the limit was applied.</summary>
        public int ChildrenTotal { get; set; }
    }

    /// <summary>
    /// A Structure Map: the methods of one element with code previews, expandable into the methods each one calls.
    /// Calls are static references recorded at the last build, not guaranteed runtime behavior.
    /// </summary>
    public sealed class StructureMap
    {
        /// <summary>Path of the element, e.g. <c>/Classes/SalesFormLetter</c>.</summary>
        public string FocusId { get; set; }

        /// <summary>Method the map was opened for (already expanded), or null.</summary>
        public string SelectedId { get; set; }

        public StructureNode Root { get; set; }

        /// <summary>A path opened from Impact (method ids, top caller first), expanded card by card; empty otherwise.</summary>
        public List<string> PathIds { get; } = new List<string>();

        public List<Notice> Notices { get; } = new List<Notice>();

        public Dictionary<string, int> Counters { get; } = new Dictionary<string, int>();

        public long ElapsedMilliseconds { get; set; }
    }
}
