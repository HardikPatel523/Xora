using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Xora.Metadata
{
    /// <summary>Where the caret is in X++ source: root class, optional nested class (form control/data source) and method.</summary>
    public sealed class XppLocation
    {
        public string RootClass { get; set; }

        public string NestedClass { get; set; }

        public string Method { get; set; }

        public int MethodLine { get; set; } = -1;
    }

    /// <summary>
    /// Lightweight, line-based X++ scanning used for editor context and navigation. It recognizes class and method
    /// declarations; it is not a parser and does not resolve types.
    /// </summary>
    public static class XppSourceScanner
    {
        private static readonly Regex ClassDeclaration = new Regex(
            @"^\s*(?:\[[^\]]*\]\s*)*(?:(?:public|private|protected|internal|final|abstract|static)\s+)*(?:class|interface)\s+(\w+)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex MethodDeclaration = new Regex(
            @"^\s*(?:\[[^\]]*\]\s*)*(?:(?:public|private|protected|internal|static|final|abstract|client|server|display|edit|delegate|extern|override)\s+)*([\w\.]+(?:\[\])?)\s+(\w+)\s*\(",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly HashSet<string> NotATypeKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "return", "new", "if", "while", "else", "case", "throw", "select", "next", "print", "using", "switch",
            "for", "do", "try", "catch", "finally", "ttsbegin", "ttscommit", "await", "var", "in", "is", "as", "not",
        };

        /// <summary>Returns the method name declared on <paramref name="line"/>, or null.</summary>
        public static string MethodNameAt(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return null;
            }

            var match = MethodDeclaration.Match(line);
            if (!match.Success || NotATypeKeywords.Contains(match.Groups[1].Value) || NotATypeKeywords.Contains(match.Groups[2].Value))
            {
                return null;
            }

            // Assignments and calls such as "x = foo(" or "this.foo(" are not declarations.
            var head = line.Substring(0, match.Groups[2].Index);
            if (head.Contains("=") || head.TrimEnd().EndsWith(".", StringComparison.Ordinal) || line.TrimEnd().EndsWith(";", StringComparison.Ordinal))
            {
                return null;
            }

            return match.Groups[2].Value;
        }

        public static string ClassNameAt(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return null;
            }

            var match = ClassDeclaration.Match(line);
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>Finds the 0-based line declaring <paramref name="methodName"/>; within <paramref name="nestedClass"/> when given.</summary>
        public static int FindMethodLine(IReadOnlyList<string> lines, string methodName, string nestedClass = null)
        {
            var start = 0;
            if (!string.IsNullOrEmpty(nestedClass))
            {
                for (var i = 0; i < lines.Count; i++)
                {
                    if (string.Equals(ClassNameAt(lines[i]), nestedClass, StringComparison.OrdinalIgnoreCase) && Indent(lines[i]) > 0)
                    {
                        start = i;
                        break;
                    }
                }
            }

            for (var i = start; i < lines.Count; i++)
            {
                if (string.Equals(MethodNameAt(lines[i]), methodName, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            // Fall back to the whole text when the nested class was not found.
            return start > 0 ? FindMethodLine(lines, methodName) : -1;
        }

        /// <summary>Determines the class and method enclosing a 0-based caret line.</summary>
        public static XppLocation Locate(IReadOnlyList<string> lines, int caretLine)
        {
            var location = new XppLocation();
            for (var i = 0; i < lines.Count; i++)
            {
                var name = ClassNameAt(lines[i]);
                if (name != null)
                {
                    location.RootClass = name;
                    break;
                }
            }

            caretLine = Math.Max(0, Math.Min(lines.Count - 1, caretLine));
            for (var i = caretLine; i >= 0; i--)
            {
                var method = MethodNameAt(lines[i]);
                if (method != null)
                {
                    var end = FindBlockEnd(lines, i);
                    if (end < 0 || caretLine <= end)
                    {
                        location.Method = method;
                        location.MethodLine = i;
                    }

                    break;
                }

                if (ClassNameAt(lines[i]) != null)
                {
                    break; // caret is in a class declaration, not in a method
                }
            }

            if (location.MethodLine > 0)
            {
                var methodIndent = Indent(lines[location.MethodLine]);
                for (var i = location.MethodLine - 1; i >= 0; i--)
                {
                    var name = ClassNameAt(lines[i]);
                    if (name != null)
                    {
                        if (Indent(lines[i]) < methodIndent && Indent(lines[i]) > 0)
                        {
                            location.NestedClass = name;
                        }

                        break;
                    }
                }
            }

            return location;
        }

        /// <summary>Line of the closing brace of the block opened at or after <paramref name="declarationLine"/>; -1 if unknown.</summary>
        public static int FindBlockEnd(IReadOnlyList<string> lines, int declarationLine)
        {
            var depth = 0;
            var opened = false;
            var inBlockComment = false;
            for (var i = declarationLine; i < lines.Count; i++)
            {
                var line = lines[i];
                for (var c = 0; c < line.Length; c++)
                {
                    var ch = line[c];
                    if (inBlockComment)
                    {
                        if (ch == '*' && c + 1 < line.Length && line[c + 1] == '/')
                        {
                            inBlockComment = false;
                            c++;
                        }

                        continue;
                    }

                    if (ch == '/' && c + 1 < line.Length)
                    {
                        if (line[c + 1] == '/')
                        {
                            break;
                        }

                        if (line[c + 1] == '*')
                        {
                            inBlockComment = true;
                            c++;
                            continue;
                        }
                    }

                    if (ch == '"' || ch == '\'')
                    {
                        var close = line.IndexOf(ch, c + 1);
                        c = close < 0 ? line.Length : close;
                        continue;
                    }

                    if (ch == '{')
                    {
                        depth++;
                        opened = true;
                    }
                    else if (ch == '}')
                    {
                        depth--;
                        if (opened && depth == 0)
                        {
                            return i;
                        }
                    }
                }
            }

            return -1;
        }

        private static int Indent(string line)
        {
            var count = 0;
            foreach (var ch in line)
            {
                if (ch == ' ')
                {
                    count++;
                }
                else if (ch == '\t')
                {
                    count += 4;
                }
                else
                {
                    break;
                }
            }

            return count;
        }
    }
}
