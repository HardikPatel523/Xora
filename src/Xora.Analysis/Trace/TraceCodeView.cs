using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Xora.Metadata;

namespace Xora.Analysis.Trace
{
    /// <summary>A parameter in the method signature with its inferred value (if any).</summary>
    public sealed class TraceCodeParameter
    {
        public int Line { get; set; }

        public string Name { get; set; }

        public string Type { get; set; }

        public TraceValue Value { get; set; }
    }

    /// <summary>What this call did on one source line: SQL it ran or methods it called (aggregated over repeats).</summary>
    public sealed class TraceCodeAnnotation
    {
        /// <summary>0-based line in <see cref="TraceCodeView.Lines"/>; -1 when it could not be placed.</summary>
        public int Line { get; set; } = -1;

        /// <summary>First line of the statement (a select spans several lines); equals <see cref="Line"/> otherwise.</summary>
        public int StartLine { get; set; } = -1;

        /// <summary><c>sql</c> or <c>call</c>.</summary>
        public string Kind { get; set; }

        /// <summary>Method name (call) or statement operation (sql).</summary>
        public string Label { get; set; }

        public string Table { get; set; }

        public int Count { get; set; }

        public double TotalMs { get; set; }

        public double MaxMs { get; set; }

        public int Fetches { get; set; }

        /// <summary>First node (in execution order) for navigation.</summary>
        public int FirstNode { get; set; }

        /// <summary>Captured values of the first execution (non-system columns).</summary>
        public List<TraceValue> Values { get; } = new List<TraceValue>();

        /// <summary>Executions with a different set of values than the first one.</summary>
        public int OtherValueSets { get; set; }
    }

    /// <summary>The selected call's local source with the trace laid over it.</summary>
    public sealed class TraceCodeView
    {
        public int Node { get; set; }

        public bool Available { get; set; }

        public string Reason { get; set; }

        public string Path { get; set; }

        public string Model { get; set; }

        public List<string> Lines { get; } = new List<string>();

        public List<TraceCodeParameter> Parameters { get; } = new List<TraceCodeParameter>();

        public List<TraceCodeAnnotation> Annotations { get; } = new List<TraceCodeAnnotation>();

        /// <summary>SQL and calls of this call that no line of the local source accounts for.</summary>
        public List<TraceCodeAnnotation> Unplaced { get; } = new List<TraceCodeAnnotation>();

        public string Note { get; set; }
    }

    public sealed partial class TraceExplorer
    {
        private const int MaxCodeChildren = 200_000;
        private const char NewLine = (char)10;

        private static readonly Regex WriteCall = new Regex(@"\b([A-Za-z_]\w*)\s*\.\s*(insert|update|delete|write|doInsert|doUpdate|doDelete)\s*\(", RegexOptions.CultureInvariant);
        private static readonly Regex SetBased = new Regex(@"\b(insert_recordset|update_recordset|delete_from)\s+([A-Za-z_]\w*)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>
        /// The method's local source with, on each line, the SQL this call ran and the methods it called there (aggregated),
        /// and inferred parameter values on the signature. Only direct children of the call are placed; what no line accounts
        /// for is listed separately (the local source may differ from the traced build).
        /// </summary>
        public TraceCodeView Code(int id)
        {
            var view = new TraceCodeView { Node = id };
            if (id <= 0 || id >= Index.NodeCount || Index.Node(id).Kind != TraceNodeKind.Method)
            {
                view.Reason = "Code is shown for X++ method calls.";
                return view;
            }

            ref var n = ref Index.Node(id);
            var source = sources?.Find(Index.Text(n.Name), Index.Text(n.File));
            if (source?.Source == null)
            {
                view.Reason = "The method's source is not in the local metadata (kernel or system method, or a model that is not installed here).";
                return view;
            }

            view.Available = true;
            view.Path = source.Path;
            view.Model = source.Model;
            view.Lines.AddRange(source.Source.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'));
            var code = view.Lines.Select(StripLineComment).ToList();

            XppSourceAnalysis analysis = null;
            try
            {
                analysis = XppQueryScanner.Analyze(source.Source);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                analysis = null;
            }

            var types = analysis?.VariableTypes ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var bodyStart = code.FindIndex(l => l.Contains("{"));
            if (bodyStart < 0)
            {
                bodyStart = 0;
            }

            // Parameters on the signature, with inferred values.
            var inferred = Infer(id, out _).ToDictionary(v => v.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var (type, name) in ParameterInference.Parameters(source.Source))
            {
                var line = FindWord(code, name, 0, bodyStart);
                view.Parameters.Add(new TraceCodeParameter { Line = line, Name = name, Type = type, Value = inferred.TryGetValue(name, out var v) ? v : null });
            }

            // Direct children, aggregated per method name or statement text, in order of first execution.
            var calls = new Dictionary<int, TraceCodeAnnotation>();
            var statements = new Dictionary<int, TraceCodeAnnotation>();
            var firstValues = new Dictionary<int, string>();
            var order = new List<(bool Sql, int Name)>();
            var scanned = 0;
            foreach (var c in Index.Children(id))
            {
                if (++scanned > MaxCodeChildren)
                {
                    view.Note = $"Only the first {MaxCodeChildren:N0} calls and statements of this call are placed.";
                    break;
                }

                ref var child = ref Index.Node(c);
                var sql = child.Kind == TraceNodeKind.Sql;
                var map = sql ? statements : calls;
                if (!map.TryGetValue(child.Name, out var a))
                {
                    map[child.Name] = a = new TraceCodeAnnotation { Kind = sql ? "sql" : "call", FirstNode = c };
                    order.Add((sql, child.Name));
                    if (sql)
                    {
                        var shape = Shape(child.Name);
                        a.Label = shape.Operation;
                        a.Table = shape.Table;
                        var values = CapturedValues(c, shape).Where(v => !v.System).ToList();
                        a.Values.AddRange(values.Take(8));
                        firstValues[child.Name] = ValueKey(values);
                    }
                    else
                    {
                        a.Label = Index.Text(child.Name);
                    }
                }
                else if (sql && a.Count < 2000 && ValueKey(CapturedValues(c).Where(v => !v.System)) != firstValues[child.Name])
                {
                    a.OtherValueSets++;
                }

                a.Count++;
                var ms = Ms(child.Duration);
                a.TotalMs += ms;
                a.MaxMs = Math.Max(a.MaxMs, ms);
                a.Fetches += child.FetchCount;
            }

            var selectLines = SelectLines(analysis, types, source.Source);
            var usedSelect = new Dictionary<int, int>();
            var usedUsing = new HashSet<int>();

            // Implicit Dispose calls (end of using blocks) go last, those whose class is named on a using line first,
            // so that the remaining ones can take the using lines left over.
            bool IsDispose((bool Sql, int Name) o) => !o.Sql && calls[o.Name].Label.EndsWith("::Dispose", StringComparison.OrdinalIgnoreCase);
            bool NamedOnUsing((bool Sql, int Name) o)
            {
                var element = MetadataTraceSourceLookup.SplitName(calls[o.Name].Label)?.Element;
                return element != null && code.Any(l => l.IndexOf(element, StringComparison.OrdinalIgnoreCase) >= 0 && Regex.IsMatch(l, @"\busing\s*\("));
            }

            var placementOrder = order.Where(o => !IsDispose(o)).Concat(order.Where(IsDispose).OrderBy(o => NamedOnUsing(o) ? 0 : 1)).ToList();
            foreach (var (isSql, name) in placementOrder)
            {
                var a = isSql ? statements[name] : calls[name];
                a.Line = isSql ? PlaceStatement(a, code, selectLines, usedSelect, types, bodyStart) : PlaceCall(a.Label, code, types, bodyStart, usedUsing);
                a.StartLine = a.Line;
                if (isSql && a.Label == "SELECT" && a.Line >= 0)
                {
                    a.Line = selectLines.First(s => s.Line == a.StartLine).EndLine;
                }
                (a.Line >= 0 ? view.Annotations : view.Unplaced).Add(a);
            }

            if (view.Unplaced.Count > 0)
            {
                view.Note = (view.Note == null ? string.Empty : view.Note + " ") +
                            $"{view.Unplaced.Count} of {order.Count} calls and statements could not be placed on a line: they come from code Xora does not see here (kernel, inherited or framework calls) or the local source differs from the traced build.";
            }

            return view;
        }

        private static string ValueKey(IEnumerable<TraceValue> values) => string.Join("\u0001", values.Select(v => v.Name + "=" + (v.Masked ? "\u0002" + v.Slot : v.Text)));

        private static string StripLineComment(string line)
        {
            var i = line.IndexOf("//", StringComparison.Ordinal);
            return i >= 0 ? line.Substring(0, i) : line;
        }

        private static int FindWord(List<string> code, string word, int from, int to)
        {
            var pattern = new Regex(@"(?<![\w.])" + Regex.Escape(word) + @"\b", RegexOptions.CultureInvariant);
            for (var i = from; i <= Math.Min(to, code.Count - 1); i++)
            {
                if (pattern.IsMatch(code[i]))
                {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>Select statements of the source: line and the (upper-case) tables they read.</summary>
        private static List<(int Line, int EndLine, HashSet<string> Tables)> SelectLines(XppSourceAnalysis analysis, Dictionary<string, string> types, string source)
        {
            var result = new List<(int, int, HashSet<string>)>();
            var text = source; // offsets refer to the source as scanned; lines are counted by line feeds
            if (analysis == null)
            {
                return result;
            }

            foreach (var select in analysis.Selects.OrderBy(s => s.Line))
            {
                var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in select.Tables)
                {
                    if (t.Variable != null && types.TryGetValue(t.Variable, out var type))
                    {
                        tables.Add(type.ToUpperInvariant());
                    }
                }

                var end = select.EndOffset > 0 && select.EndOffset <= text.Length ? text.Substring(0, select.EndOffset).Count(ch => ch == NewLine) : select.Line;
                result.Add((select.Line, Math.Max(select.Line, end), tables));
            }

            return result;
        }

        private static int PlaceStatement(TraceCodeAnnotation a, List<string> code, List<(int Line, int EndLine, HashSet<string> Tables)> selects, Dictionary<int, int> used, Dictionary<string, string> types, int bodyStart)
        {
            var table = a.Table?.ToUpperInvariant();
            if (table == null)
            {
                return -1;
            }

            if (a.Label == "SELECT")
            {
                // Statements of the same table go to that table's selects in order; the least used one first.
                var candidates = selects.Where(s => s.Tables.Contains(table)).Select(s => s.Line).ToList();
                if (candidates.Count == 0)
                {
                    return -1;
                }

                var line = candidates.OrderBy(l => used.TryGetValue(l, out var u) ? u : 0).ThenBy(l => l).First();
                used[line] = (used.TryGetValue(line, out var count) ? count : 0) + 1;
                return line;
            }

            bool IsTable(string variable) => types.TryGetValue(variable, out var type) && string.Equals(type, table, StringComparison.OrdinalIgnoreCase);
            for (var i = bodyStart; i < code.Count; i++)
            {
                foreach (Match m in SetBased.Matches(code[i]))
                {
                    var op = m.Groups[1].Value.ToLowerInvariant();
                    var fits = op == "insert_recordset" ? a.Label == "INSERT" : op == "update_recordset" ? a.Label == "UPDATE" : a.Label == "DELETE";
                    if (fits && IsTable(m.Groups[2].Value))
                    {
                        return i;
                    }
                }

                foreach (Match m in WriteCall.Matches(code[i]))
                {
                    var op = m.Groups[2].Value.ToLowerInvariant();
                    var fits = op.Contains("insert") ? a.Label == "INSERT" : op.Contains("update") ? a.Label == "UPDATE" : op.Contains("delete") ? a.Label == "DELETE" : a.Label == "INSERT" || a.Label == "UPDATE";
                    if (fits && IsTable(m.Groups[1].Value))
                    {
                        return i;
                    }
                }
            }

            return -1;
        }

        private static int PlaceCall(string traceName, List<string> code, Dictionary<string, string> types, int bodyStart, HashSet<int> usedUsing)
        {
            var parts = MetadataTraceSourceLookup.SplitName(traceName);
            if (parts == null)
            {
                return -1;
            }

            var (element, _, method) = parts.Value;
            if (string.Equals(method, "Dispose", StringComparison.OrdinalIgnoreCase))
            {
                // Implicit at the end of a using block: the using line that names the class, else the only one left.
                var usings = Enumerable.Range(bodyStart, Math.Max(0, code.Count - bodyStart)).Where(i => Regex.IsMatch(code[i], @"\busing\s*\(")).ToList();
                var named = usings.Where(i => !usedUsing.Contains(i) && code[i].IndexOf(element, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                var free = usings.Where(i => !usedUsing.Contains(i) && !named.Contains(i)).ToList();
                var pick = named.Count > 0 ? named[0] : free.Count == 1 ? free[0] : -1;
                if (pick >= 0)
                {
                    usedUsing.Add(pick);
                    return pick;
                }
            }
            var pattern = string.Equals(method, "new", StringComparison.OrdinalIgnoreCase)
                ? new Regex(@"\bnew\s+" + Regex.Escape(element) + @"\s*\(", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)
                : new Regex(@"(?<![\w])" + Regex.Escape(method) + @"\s*\(", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
            var first = -1;
            for (var i = bodyStart; i < code.Count; i++)
            {
                if (!pattern.IsMatch(code[i]))
                {
                    continue;
                }

                if (first < 0)
                {
                    first = i;
                }

                // Prefer a line that names the class (static call) or a variable of that type.
                if (code[i].IndexOf(element, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    types.Any(t => string.Equals(t.Value, element, StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(code[i], @"\b" + Regex.Escape(t.Key) + @"\s*\.\s*" + Regex.Escape(method) + @"\s*\(", RegexOptions.IgnoreCase)))
                {
                    return i;
                }
            }

            return first;
        }
    }
}
