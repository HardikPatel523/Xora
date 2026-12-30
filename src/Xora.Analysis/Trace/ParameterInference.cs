using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Xora.Metadata;

namespace Xora.Analysis.Trace
{
    /// <summary>Where a method parameter is compared to a table field in a select of that same method.</summary>
    public sealed class ParameterUse
    {
        public string Parameter { get; set; }

        public string ParameterType { get; set; }

        /// <summary>AOT table name (type of the buffer variable).</summary>
        public string Table { get; set; }

        public string Field { get; set; }

        /// <summary>0-based line of the select within the method source.</summary>
        public int Line { get; set; }

        /// <summary>The predicate as written, e.g. <c>custTable.AccountNum == _accountNum</c>.</summary>
        public string Predicate { get; set; }
    }

    /// <summary>A parameter value inferred from a captured SQL bind (or literal) of a statement the method ran itself.</summary>
    public sealed class InferredParameter
    {
        public string Parameter { get; set; }

        public string ParameterType { get; set; }

        public string Value { get; set; }

        public string Column { get; set; }

        public string Table { get; set; }

        /// <summary>The SQL node the value was read from.</summary>
        public int SqlNode { get; set; }

        /// <summary>Placeholder position of the bind (0: a literal in the statement text).</summary>
        public int Position { get; set; }

        public string Predicate { get; set; }

        public int SourceLine { get; set; }

        /// <summary>Why the value is believed (shown as evidence).</summary>
        public string Evidence { get; set; }
    }

    /// <summary>
    /// Infers X++ method parameter values — never local variables — from SQL the method issued itself. A parameter is
    /// inferred only when, in the method's local source:
    /// <list type="bullet">
    /// <item>a select compares a buffer field to the parameter with <c>==</c> (<c>where t.Field == _param</c>);</item>
    /// <item>the parameter is never assigned in the method (so the value at the select is the value passed in);</item>
    /// </list>
    /// and the method's own SQL statements on that table bind exactly one distinct value to that column. Otherwise nothing
    /// is inferred. The local source may differ from the traced build; results always carry their evidence.
    /// </summary>
    public sealed class ParameterInference
    {
        private readonly Dictionary<string, List<ParameterUse>> uses = new Dictionary<string, List<ParameterUse>>(StringComparer.Ordinal);

        /// <summary>Parameter → field comparisons in the method's selects (cached per source text).</summary>
        public List<ParameterUse> Analyze(string methodSource)
        {
            if (string.IsNullOrEmpty(methodSource))
            {
                return new List<ParameterUse>();
            }

            lock (uses)
            {
                if (uses.TryGetValue(methodSource, out var cached))
                {
                    return cached;
                }
            }

            var result = AnalyzeCore(methodSource);
            lock (uses)
            {
                uses[methodSource] = result;
            }

            return result;
        }

        public static List<(string Type, string Name)> Parameters(string methodSource)
        {
            var result = new List<(string, string)>();
            var body = methodSource.IndexOf('{');
            var header = StripComments(body < 0 ? methodSource : methodSource.Substring(0, body));
            var open = header.IndexOf('(');
            var close = header.LastIndexOf(')');
            if (open < 0 || close <= open)
            {
                return result;
            }

            foreach (var raw in SplitTopLevel(header.Substring(open + 1, close - open - 1)))
            {
                var part = raw;
                var eq = part.IndexOf('=');
                if (eq >= 0)
                {
                    part = part.Substring(0, eq);
                }

                var words = Regex.Matches(part, @"[A-Za-z_][\w.]*(?:\[\])?").Cast<Match>().Select(m => m.Value).Where(w => w != "var").ToList();
                if (words.Count >= 2)
                {
                    result.Add((words[words.Count - 2], words[words.Count - 1]));
                }
            }

            return result;
        }

        private static List<ParameterUse> AnalyzeCore(string source)
        {
            var result = new List<ParameterUse>();
            var parameters = Parameters(source);
            if (parameters.Count == 0)
            {
                return result;
            }

            var body = source.IndexOf('{');
            var bodyText = StripComments(body < 0 ? string.Empty : source.Substring(body));
            XppSourceAnalysis analysis;
            try
            {
                analysis = XppQueryScanner.Analyze(source);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                return result;
            }

            foreach (var (type, name) in parameters)
            {
                // Any assignment (=, +=, -=, ++, --, out-style container unpacking) disqualifies the parameter.
                var assigned = Regex.IsMatch(bodyText, @"(?<![\w.])" + Regex.Escape(name) + @"\s*(?:[-+*/]?=(?!=)|\+\+|--)", RegexOptions.CultureInvariant) ||
                               Regex.IsMatch(bodyText, @"(?:\+\+|--)\s*" + Regex.Escape(name) + @"\b", RegexOptions.CultureInvariant) ||
                               Regex.IsMatch(bodyText, @"\[[^\]]*\b" + Regex.Escape(name) + @"\b[^\]]*\]\s*=(?!=)", RegexOptions.CultureInvariant);
                if (assigned)
                {
                    continue;
                }

                foreach (var select in analysis.Selects)
                {
                    foreach (var p in select.Predicates)
                    {
                        if (p.JoinVariable != null || p.Operator != "==" || !string.Equals(p.ValueText?.Trim(), name, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (!analysis.VariableTypes.TryGetValue(p.Variable ?? string.Empty, out var table) || string.IsNullOrEmpty(table))
                        {
                            continue;
                        }

                        result.Add(new ParameterUse
                        {
                            Parameter = name,
                            ParameterType = type,
                            Table = table,
                            Field = p.Field,
                            Line = select.Line,
                            Predicate = p.ToString(),
                        });
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Matches the uses against the method's direct SQL children. <paramref name="statements"/>: (SQL node, shape,
        /// bind value by placeholder position).
        /// </summary>
        public static List<InferredParameter> Infer(IReadOnlyList<ParameterUse> parameterUses, IEnumerable<(int Node, SqlShape Shape, Func<int, string> Bind)> statements)
        {
            var found = new Dictionary<string, List<InferredParameter>>(StringComparer.OrdinalIgnoreCase);
            if (parameterUses == null || parameterUses.Count == 0)
            {
                return new List<InferredParameter>();
            }

            foreach (var (node, shape, bind) in statements)
            {
                foreach (var use in parameterUses)
                {
                    var column = use.Field.ToUpperInvariant();
                    var table = use.Table.ToUpperInvariant();
                    foreach (var slot in shape.Placeholders.Concat(shape.Literals))
                    {
                        if (slot.Column != column || slot.Operator != "=" || !string.Equals(slot.Table ?? shape.Table, table, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var value = slot.Position > 0 ? bind(slot.Position) : slot.Literal;
                        if (value == null)
                        {
                            continue;
                        }

                        if (!found.TryGetValue(use.Parameter, out var list))
                        {
                            found[use.Parameter] = list = new List<InferredParameter>();
                        }

                        list.Add(new InferredParameter
                        {
                            Parameter = use.Parameter,
                            ParameterType = use.ParameterType,
                            Value = value,
                            Column = column,
                            Table = table,
                            SqlNode = node,
                            Position = slot.Position,
                            Predicate = use.Predicate,
                            SourceLine = use.Line,
                            Evidence = $"The method's select (line {use.Line + 1} of the local source) has `{use.Predicate}`; its SQL on {table} " +
                                       (slot.Position > 0 ? $"bound {column} (placeholder {slot.Position})" : $"has {column} as a literal") +
                                       $", and {use.Parameter} is not assigned in the method.",
                        });
                    }
                }
            }

            // One distinct value per parameter, or nothing (conflicting values mean the mapping is not reliable).
            return found.Values
                .Where(list => list.Select(i => i.Value).Distinct(StringComparer.Ordinal).Count() == 1)
                .Select(list => list[0])
                .ToList();
        }

        private static string StripComments(string text) =>
            Regex.Replace(Regex.Replace(text, @"/\*[\s\S]*?\*/", " "), @"//[^\n]*", " ");

        private static IEnumerable<string> SplitTopLevel(string text)
        {
            var depth = 0;
            var start = 0;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '(' || c == '[')
                {
                    depth++;
                }
                else if (c == ')' || c == ']')
                {
                    depth--;
                }
                else if (c == ',' && depth == 0)
                {
                    yield return text.Substring(start, i - start).Trim();
                    start = i + 1;
                }
            }

            var last = text.Substring(start).Trim();
            if (last.Length > 0)
            {
                yield return last;
            }
        }
    }
}
