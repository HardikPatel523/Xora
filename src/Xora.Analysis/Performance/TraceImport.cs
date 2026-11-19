using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Xora.Core;
using Xora.Metadata;

namespace Xora.Analysis.Performance
{
    /// <summary>A trace name matched to X++ source: resolved (one method), ambiguous (several) or unresolved.</summary>
    public sealed class TraceResolution
    {
        /// <summary><c>resolved</c>, <c>ambiguous</c> or <c>unresolved</c>.</summary>
        public string Status { get; set; } = "unresolved";

        public string MethodId { get; set; }

        public List<string> Candidates { get; } = new List<string>();

        public string Reason { get; set; }
    }

    public sealed class TraceHotspot
    {
        /// <summary><c>X++</c> or <c>SQL</c>.</summary>
        public string Kind { get; set; }

        /// <summary>The name exactly as in the trace (for SQL: the statement text).</summary>
        public string Name { get; set; }

        public long Count { get; set; }

        /// <summary>Sum of inclusive durations, in milliseconds.</summary>
        public double TotalMilliseconds { get; set; }

        /// <summary>Sum of exclusive durations in milliseconds; null when the trace has no exclusive column.</summary>
        public double? ExclusiveMilliseconds { get; set; }

        public double AverageMilliseconds => Count > 0 ? TotalMilliseconds / Count : 0;

        /// <summary>Longest single event in milliseconds; null when the rows are pre-aggregated without a max column.</summary>
        public double? MaxMilliseconds { get; set; }

        /// <summary>For SQL: the X++ method that issued it, when the input establishes it (Caller column or parent event).</summary>
        public List<string> Callers { get; } = new List<string>();

        public TraceResolution Resolution { get; set; }

        /// <summary>Resolution of the first caller (SQL rows).</summary>
        public TraceResolution CallerResolution { get; set; }
    }

    public sealed class TraceCallNode
    {
        public string Name { get; set; }

        public string Kind { get; set; }

        public long Count { get; set; }

        public double InclusiveMilliseconds { get; set; }

        public double? ExclusiveMilliseconds { get; set; }

        public string MethodId { get; set; }

        public List<TraceCallNode> Children { get; } = new List<TraceCallNode>();

        /// <summary>Children not listed (limit per node).</summary>
        public int MoreChildren { get; set; }
    }

    public sealed class TraceImportResult
    {
        public string File { get; set; }

        public string Format { get; set; } = TraceCsvParser.FormatName;

        /// <summary>Data rows read (header excluded).</summary>
        public long Rows { get; set; }

        public long SkippedRows { get; set; }

        /// <summary>True when rows are pre-aggregated (a Count column); false when each row is one event.</summary>
        public bool PreAggregated { get; set; }

        /// <summary>Events the rows represent (sum of Count for pre-aggregated rows).</summary>
        public long Events { get; set; }

        public double TotalXppMilliseconds { get; set; }

        public double TotalSqlMilliseconds { get; set; }

        public List<string> Units { get; } = new List<string>();

        public List<TraceHotspot> Xpp { get; } = new List<TraceHotspot>();

        public List<TraceHotspot> Sql { get; } = new List<TraceHotspot>();

        public List<TraceCallNode> CallTree { get; } = new List<TraceCallNode>();

        /// <summary>Why no call tree is shown (null when there is one).</summary>
        public string CallTreeNote { get; set; }

        public List<string> Warnings { get; } = new List<string>();

        public bool HasExclusive { get; set; }

        public bool HasMax { get; set; }
    }

    /// <summary>A trace file that cannot be imported, with a message that says what to fix.</summary>
    public sealed class TraceFormatException : Exception
    {
        public TraceFormatException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// Imports "Xora trace CSV v1": UTF-8 (BOM optional), comma-separated, RFC 4180 quoting, one header row.
    /// <list type="bullet">
    /// <item>Required: <c>Type</c> (<c>X++</c> or <c>SQL</c>), <c>Name</c> (X++ method, e.g. <c>CustTable::find</c>, or SQL text),
    /// and one inclusive duration column: <c>InclusiveMs</c>, <c>InclusiveUs</c>, <c>DurationMs</c> or <c>DurationUs</c>.</item>
    /// <item>Optional: <c>ExclusiveMs</c>/<c>ExclusiveUs</c>, <c>MaxMs</c>/<c>MaxUs</c>, <c>Count</c> (rows are then pre-aggregated: the
    /// durations are totals over Count calls), <c>Statement</c> (SQL text when Name is a label), <c>Caller</c> (X++ method that
    /// issued a SQL row), <c>CallId</c>/<c>ParentId</c> (event hierarchy, individual events only).</item>
    /// </list>
    /// Microseconds (<c>…Us</c>) are converted to milliseconds (÷ 1000). Values use the invariant culture (dot decimal).
    /// Contents are treated as untrusted display text.
    /// </summary>
    public static class TraceCsvParser
    {
        public const string FormatName = "Xora trace CSV v1";
        public const long MaxFileBytes = 512L * 1024 * 1024;
        public const long MaxRows = 5_000_000;
        public const int MaxNameLength = 4000;
        private const int MaxWarnings = 25;

        public static TraceImportResult ParseFile(string path, Func<string, TraceResolution> resolve, IProgress<double> progress, CancellationToken cancellationToken)
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                throw new TraceFormatException("The file does not exist: " + path);
            }

            if (info.Length == 0)
            {
                throw new TraceFormatException("The file is empty.");
            }

            if (info.Length > MaxFileBytes)
            {
                throw new TraceFormatException($"The file is {info.Length / (1024 * 1024)} MB; the limit is {MaxFileBytes / (1024 * 1024)} MB. Export a shorter time window or pre-aggregated rows (with a Count column).");
            }

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, FileOptions.SequentialScan))
            {
                var head = new byte[Math.Min(4096, (int)Math.Min(int.MaxValue, info.Length))];
                var read = stream.Read(head, 0, head.Length);
                if (head.Take(read).Contains((byte)0) && !(read >= 2 && (head[0] == 0xFF && head[1] == 0xFE || head[0] == 0xFE && head[1] == 0xFF)))
                {
                    throw new TraceFormatException("This is a binary file (for example an .etl trace or a Trace Parser database), not a CSV. Export the trace data to a UTF-8 CSV with the columns described in the Xora documentation.");
                }

                stream.Position = 0;
                using (var reader = new StreamReader(stream, new UTF8Encoding(false, false), detectEncodingFromByteOrderMarks: true))
                {
                    var result = Parse(reader, info.Length, resolve, progress, cancellationToken);
                    result.File = path;
                    return result;
                }
            }
        }

        private sealed class Column
        {
            public int Index = -1;
            public double Scale = 1;
            public string Header;
        }

        private sealed class Event
        {
            public string Kind;
            public string Name;
            public long Count;
            public double Inclusive;
            public double? Exclusive;
            public double? Max;
            public string Caller;
            public string CallId;
            public string ParentId;
        }

        public static TraceImportResult Parse(TextReader reader, long length, Func<string, TraceResolution> resolve, IProgress<double> progress, CancellationToken cancellationToken)
        {
            var result = new TraceImportResult();
            var csv = new CsvReader(reader);
            var header = csv.ReadRecord();
            if (header == null || header.All(string.IsNullOrWhiteSpace))
            {
                throw new TraceFormatException("The file is empty.");
            }

            var map = header.Select((h, i) => (key: Normalize(h), i)).GroupBy(x => x.key).ToDictionary(g => g.Key, g => g.First().i);
            Column Find(params string[] names)
            {
                foreach (var name in names)
                {
                    foreach (var (suffix, scale) in new[] { ("ms", 1.0), ("us", 0.001), (string.Empty, double.NaN) })
                    {
                        if (map.TryGetValue(Normalize(name + suffix), out var index))
                        {
                            return new Column { Index = index, Scale = scale, Header = header[index] };
                        }
                    }
                }

                return new Column();
            }

            var type = Find("Type", "Kind", "EventType");
            var name = Find("Name", "Method", "Event");
            var inclusive = Find("Inclusive", "Duration", "InclusiveDuration");
            var exclusive = Find("Exclusive", "ExclusiveDuration");
            var max = Find("Max", "MaxDuration");
            var count = Find("Count", "Calls", "Executions");
            var statement = Find("Statement", "SqlText", "Sql");
            var caller = Find("Caller", "CallerMethod");
            var callId = Find("CallId", "Id", "EventId");
            var parentId = Find("ParentId", "Parent", "ParentCallId");

            var missing = new List<string>();
            if (type.Index < 0)
            {
                missing.Add("Type");
            }

            if (name.Index < 0)
            {
                missing.Add("Name");
            }

            if (inclusive.Index < 0)
            {
                missing.Add("a duration column (InclusiveMs, InclusiveUs, DurationMs or DurationUs)");
            }

            if (missing.Count > 0)
            {
                throw new TraceFormatException($"Not a {FormatName} file: missing {string.Join(", ", missing)}. Columns found: {string.Join(", ", header.Select(h => string.IsNullOrWhiteSpace(h) ? "(empty)" : h).Take(12))}. " +
                                               "See \"Runtime trace import\" in the Xora README for the format and a sample.");
            }

            foreach (var column in new[] { inclusive, exclusive, max })
            {
                if (column.Index >= 0 && double.IsNaN(column.Scale))
                {
                    throw new TraceFormatException($"Column {column.Header} has no unit. Name duration columns with Ms (milliseconds) or Us (microseconds), e.g. InclusiveMs.");
                }

                if (column.Index >= 0)
                {
                    result.Units.Add(column.Scale == 1 ? $"{column.Header}: milliseconds" : $"{column.Header}: microseconds, converted to milliseconds (÷ 1000)");
                }
            }

            result.PreAggregated = count.Index >= 0;
            result.HasExclusive = exclusive.Index >= 0;
            result.HasMax = max.Index >= 0 || !result.PreAggregated;
            var events = new List<Event>();
            var line = 1;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var record = csv.ReadRecord();
                if (record == null)
                {
                    break;
                }

                line = csv.Line;
                if (record.Length == 1 && string.IsNullOrWhiteSpace(record[0]))
                {
                    continue;
                }

                result.Rows++;
                if (result.Rows > MaxRows)
                {
                    result.Warnings.Add($"Stopped after {MaxRows:N0} rows; the rest of the file was not read.");
                    break;
                }

                if (result.Rows % 5000 == 0 && length > 0)
                {
                    progress?.Report(Math.Min(1, csv.CharactersRead / (double)length));
                }

                string Cell(Column c) => c.Index >= 0 && c.Index < record.Length ? record[c.Index]?.Trim() : null;
                var kind = KindOf(Cell(type));
                if (kind == null)
                {
                    Skip(result, line, $"Type '{Truncate(Cell(type), 40)}' is not X++ or SQL");
                    continue;
                }

                var text = Cell(name);
                if (kind == "SQL" && !string.IsNullOrEmpty(Cell(statement)))
                {
                    text = Cell(statement);
                }

                if (string.IsNullOrWhiteSpace(text))
                {
                    Skip(result, line, "Name is empty");
                    continue;
                }

                if (!TryNumber(Cell(inclusive), inclusive.Scale, out var inc) || inc < 0)
                {
                    Skip(result, line, $"{inclusive.Header} '{Truncate(Cell(inclusive), 30)}' is not a non-negative number");
                    continue;
                }

                var e = new Event { Kind = kind, Name = Truncate(text.Trim(), MaxNameLength), Inclusive = inc, Count = 1 };
                if (exclusive.Index >= 0)
                {
                    if (TryNumber(Cell(exclusive), exclusive.Scale, out var exc) && exc >= 0)
                    {
                        e.Exclusive = exc;
                    }
                    else if (!string.IsNullOrEmpty(Cell(exclusive)))
                    {
                        Skip(result, line, $"{exclusive.Header} '{Truncate(Cell(exclusive), 30)}' is not a non-negative number");
                        continue;
                    }
                }

                if (max.Index >= 0 && TryNumber(Cell(max), max.Scale, out var mx) && mx >= 0)
                {
                    e.Max = mx;
                }

                if (result.PreAggregated)
                {
                    if (!long.TryParse(Cell(count), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n <= 0)
                    {
                        Skip(result, line, $"{count.Header} '{Truncate(Cell(count), 30)}' is not a positive whole number");
                        continue;
                    }

                    e.Count = n;
                }

                e.Caller = Cell(caller);
                e.CallId = Cell(callId);
                e.ParentId = Cell(parentId);
                events.Add(e);
            }

            if (events.Count == 0)
            {
                throw new TraceFormatException(result.Rows == 0
                    ? "The file has a header but no rows."
                    : $"None of the {result.Rows:N0} rows could be read. First problem: {result.Warnings.FirstOrDefault()}");
            }

            if (result.SkippedRows > 0 && result.SkippedRows * 2 > result.Rows)
            {
                throw new TraceFormatException($"{result.SkippedRows:N0} of {result.Rows:N0} rows could not be read, so the file is probably not in the expected format. First problem: {result.Warnings.FirstOrDefault()}");
            }

            result.Events = events.Sum(e => e.Count);
            Aggregate(result, events, resolve);
            BuildCallTree(result, events, callId.Index >= 0 && parentId.Index >= 0, resolve);
            progress?.Report(1);
            return result;
        }

        private static void Aggregate(TraceImportResult result, List<Event> events, Func<string, TraceResolution> resolve)
        {
            var byId = events.Where(e => !string.IsNullOrEmpty(e.CallId)).GroupBy(e => e.CallId).ToDictionary(g => g.Key, g => g.First());
            var groups = new Dictionary<string, TraceHotspot>(StringComparer.Ordinal);
            foreach (var e in events)
            {
                var key = e.Kind + "\u0001" + (e.Kind == "SQL" ? CollapseWhitespace(e.Name) : e.Name);
                if (!groups.TryGetValue(key, out var hotspot))
                {
                    groups[key] = hotspot = new TraceHotspot { Kind = e.Kind, Name = e.Name, ExclusiveMilliseconds = result.HasExclusive ? 0 : (double?)null };
                }

                hotspot.Count += e.Count;
                hotspot.TotalMilliseconds += e.Inclusive;
                if (result.HasExclusive)
                {
                    hotspot.ExclusiveMilliseconds += e.Exclusive ?? 0;
                }

                var eventMax = result.PreAggregated ? e.Max : e.Inclusive;
                if (eventMax.HasValue && (!hotspot.MaxMilliseconds.HasValue || eventMax.Value > hotspot.MaxMilliseconds.Value))
                {
                    hotspot.MaxMilliseconds = eventMax;
                }

                // SQL → X++ only when the input states it: a Caller column, or the parent event is an X++ method.
                var callerName = e.Caller;
                if (string.IsNullOrEmpty(callerName) && e.Kind == "SQL" && !string.IsNullOrEmpty(e.ParentId) && byId.TryGetValue(e.ParentId, out var parent) && parent.Kind == "X++")
                {
                    callerName = parent.Name;
                }

                if (e.Kind == "SQL" && !string.IsNullOrEmpty(callerName) && !hotspot.Callers.Contains(callerName) && hotspot.Callers.Count < 10)
                {
                    hotspot.Callers.Add(Truncate(callerName, 400));
                }
            }

            foreach (var hotspot in groups.Values)
            {
                if (hotspot.Kind == "X++")
                {
                    hotspot.Resolution = resolve?.Invoke(hotspot.Name) ?? new TraceResolution { Reason = "No metadata to resolve against." };
                    result.Xpp.Add(hotspot);
                    result.TotalXppMilliseconds += hotspot.ExclusiveMilliseconds ?? 0;
                }
                else
                {
                    if (hotspot.Callers.Count > 0)
                    {
                        hotspot.CallerResolution = resolve?.Invoke(hotspot.Callers[0]);
                    }

                    result.Sql.Add(hotspot);
                    result.TotalSqlMilliseconds += hotspot.TotalMilliseconds;
                }
            }

            if (!result.HasExclusive)
            {
                // Without exclusive times nested X++ inclusive times overlap; the sum is only an upper bound.
                result.TotalXppMilliseconds = result.Xpp.Count == 0 ? 0 : result.Xpp.Max(h => h.TotalMilliseconds);
            }

            result.Xpp.Sort((a, b) => b.TotalMilliseconds.CompareTo(a.TotalMilliseconds));
            result.Sql.Sort((a, b) => b.TotalMilliseconds.CompareTo(a.TotalMilliseconds));
        }

        private static void BuildCallTree(TraceImportResult result, List<Event> events, bool hasHierarchy, Func<string, TraceResolution> resolve)
        {
            if (!hasHierarchy)
            {
                result.CallTreeNote = "No call tree: the file has no CallId and ParentId columns.";
                return;
            }

            if (result.PreAggregated)
            {
                result.CallTreeNote = "No call tree: pre-aggregated rows (Count column) have no event hierarchy.";
                return;
            }

            var ids = new HashSet<string>(events.Where(e => !string.IsNullOrEmpty(e.CallId)).Select(e => e.CallId));
            if (ids.Count == 0)
            {
                result.CallTreeNote = "No call tree: CallId is empty on every row.";
                return;
            }

            var children = events.Where(e => !string.IsNullOrEmpty(e.ParentId) && ids.Contains(e.ParentId)).ToLookup(e => e.ParentId);
            var roots = events.Where(e => string.IsNullOrEmpty(e.ParentId) || !ids.Contains(e.ParentId)).ToList();
            var orphans = events.Count(e => !string.IsNullOrEmpty(e.ParentId) && !ids.Contains(e.ParentId) && e.ParentId != "0");
            if (orphans > 0)
            {
                result.Warnings.Add($"{orphans:N0} row(s) name a ParentId that is not in the file; they are shown as roots of the call tree.");
            }

            var nodes = 0;
            var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
            List<TraceCallNode> Merge(IEnumerable<Event> list, int depth, HashSet<string> path)
            {
                var merged = new List<TraceCallNode>();
                foreach (var group in list.GroupBy(e => e.Kind + "\u0001" + e.Name))
                {
                    var first = group.First();
                    var node = new TraceCallNode
                    {
                        Name = first.Name,
                        Kind = first.Kind,
                        Count = group.Count(),
                        InclusiveMilliseconds = group.Sum(e => e.Inclusive),
                        ExclusiveMilliseconds = result.HasExclusive ? group.Sum(e => e.Exclusive ?? 0) : (double?)null,
                    };
                    if (node.Kind == "X++")
                    {
                        if (!resolved.TryGetValue(node.Name, out var id))
                        {
                            var r = resolve?.Invoke(node.Name);
                            resolved[node.Name] = id = r?.Status == "resolved" ? r.MethodId : null;
                        }

                        node.MethodId = id;
                    }

                    merged.Add(node);
                    if (++nodes > 3000 || depth >= 16)
                    {
                        continue;
                    }

                    var next = group.Where(e => e.CallId != null && !path.Contains(e.CallId)).SelectMany(e => children[e.CallId]).ToList();
                    if (next.Count > 0)
                    {
                        var childPath = new HashSet<string>(path);
                        foreach (var e in group.Where(x => x.CallId != null))
                        {
                            childPath.Add(e.CallId);
                        }

                        var all = Merge(next, depth + 1, childPath).OrderByDescending(c => c.InclusiveMilliseconds).ToList();
                        node.Children.AddRange(all.Take(25));
                        node.MoreChildren = Math.Max(0, all.Count - 25);
                    }
                }

                return merged;
            }

            var top = Merge(roots, 0, new HashSet<string>()).OrderByDescending(n => n.InclusiveMilliseconds).ToList();
            result.CallTree.AddRange(top.Take(50));
            if (nodes > 3000)
            {
                result.Warnings.Add("The call tree is large; only part of it is shown.");
            }
        }

        private static void Skip(TraceImportResult result, int line, string reason)
        {
            result.SkippedRows++;
            if (result.Warnings.Count < MaxWarnings)
            {
                result.Warnings.Add($"Line {line}: {reason}; row skipped.");
            }
        }

        private static string KindOf(string value)
        {
            switch (Normalize(value))
            {
                case "x++":
                case "xpp":
                case "xppmethod":
                case "method":
                case "x++method":
                    return "X++";
                case "sql":
                case "sqlstatement":
                case "query":
                    return "SQL";
                default:
                    return null;
            }
        }

        private static bool TryNumber(string text, double scale, out double value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text) || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var raw) || double.IsNaN(raw) || double.IsInfinity(raw))
            {
                return false;
            }

            value = raw * scale;
            return true;
        }

        private static string Normalize(string header) =>
            new string((header ?? string.Empty).Where(c => !char.IsWhiteSpace(c) && c != '_' && c != '-' && c != '(' && c != ')').ToArray()).ToLowerInvariant();

        private static string CollapseWhitespace(string text) => string.Join(" ", (text ?? string.Empty).Split((char[])null, StringSplitOptions.RemoveEmptyEntries));

        private static string Truncate(string text, int max) => text == null ? null : text.Length <= max ? text : text.Substring(0, max - 1) + "…";

        /// <summary>RFC 4180 reader: quoted fields with doubled quotes and embedded line breaks.</summary>
        private sealed class CsvReader
        {
            private readonly TextReader reader;

            public CsvReader(TextReader reader)
            {
                this.reader = reader;
            }

            /// <summary>1-based line on which the last record started.</summary>
            public int Line { get; private set; }

            public long CharactersRead { get; private set; }

            private int physicalLine = 1;

            public string[] ReadRecord()
            {
                if (reader.Peek() < 0)
                {
                    return null;
                }

                Line = physicalLine;
                var fields = new List<string>();
                var field = new StringBuilder();
                var quoted = false;
                var fieldStart = true;
                while (true)
                {
                    var c = reader.Read();
                    if (c < 0)
                    {
                        fields.Add(field.ToString());
                        return fields.ToArray();
                    }

                    CharactersRead++;
                    var ch = (char)c;
                    if (quoted)
                    {
                        if (ch == '"')
                        {
                            if (reader.Peek() == '"')
                            {
                                reader.Read();
                                CharactersRead++;
                                field.Append('"');
                            }
                            else
                            {
                                quoted = false;
                            }
                        }
                        else
                        {
                            if (ch == '\n')
                            {
                                physicalLine++;
                            }

                            if (field.Length < 1_000_000)
                            {
                                field.Append(ch);
                            }
                        }

                        continue;
                    }

                    if (ch == '"' && fieldStart)
                    {
                        quoted = true;
                        fieldStart = false;
                        continue;
                    }

                    if (ch == ',')
                    {
                        fields.Add(field.ToString());
                        field.Clear();
                        fieldStart = true;
                        continue;
                    }

                    if (ch == '\r')
                    {
                        continue;
                    }

                    if (ch == '\n')
                    {
                        physicalLine++;
                        fields.Add(field.ToString());
                        return fields.ToArray();
                    }

                    fieldStart = false;
                    if (field.Length < 1_000_000)
                    {
                        field.Append(ch);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Matches trace method names to X++ source in the metadata folders. Accepted shapes: <c>Type::method</c>,
    /// <c>Type.method</c>, <c>Type\method</c>, an optional <c>Dynamics.AX.Application.</c> prefix, and cross-reference paths
    /// (<c>/Classes/Type/Methods/method</c>). A name is resolved only when exactly one class, table, form, view, entity or
    /// map has that method; otherwise it is reported as ambiguous (with the candidates) or unresolved.
    /// </summary>
    public sealed class TraceNameResolver
    {
        private static readonly (string Folder, string Root)[] Folders = PerformanceLensService.CodeFolders.ToArray();
        private readonly AxMetadataRepository repository;
        private readonly Dictionary<string, HashSet<string>> methodsByElement = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, TraceResolution> cache = new Dictionary<string, TraceResolution>(StringComparer.Ordinal);

        public TraceNameResolver(AxMetadataRepository repository)
        {
            this.repository = repository;
        }

        public TraceResolution Resolve(string traceName)
        {
            if (traceName == null)
            {
                return new TraceResolution { Reason = "No name." };
            }

            lock (cache)
            {
                if (!cache.TryGetValue(traceName, out var resolution))
                {
                    cache[traceName] = resolution = ResolveCore(traceName.Trim());
                }

                return resolution;
            }
        }

        /// <summary>Splits a trace name into element and method; null when the shape is not recognized.</summary>
        public static (string Element, string Method)? Split(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            if (name.StartsWith("/", StringComparison.Ordinal) && ElementPath.TryParse(name, out var path) && path.IsMethod && path.InnerSegments.Count == 0)
            {
                return (path.ElementName, path.MethodName);
            }

            foreach (var prefix in new[] { "Dynamics.AX.Application.", "Dynamics.Ax.Application." })
            {
                if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    name = name.Substring(prefix.Length);
                }
            }

            var paren = name.IndexOf('(');
            if (paren > 0)
            {
                name = name.Substring(0, paren);
            }

            int split;
            int width;
            if ((split = name.LastIndexOf("::", StringComparison.Ordinal)) > 0)
            {
                width = 2;
            }
            else if ((split = name.LastIndexOfAny(new[] { '.', '\\' })) > 0)
            {
                width = 1;
            }
            else
            {
                return null;
            }

            var element = name.Substring(0, split).Trim();
            var method = name.Substring(split + width).Trim();
            var lastDot = element.LastIndexOfAny(new[] { '.', '\\' });
            if (lastDot >= 0)
            {
                element = element.Substring(lastDot + 1);
            }

            bool IsIdentifier(string s) => s.Length > 0 && (char.IsLetter(s[0]) || s[0] == '_') && s.All(c => char.IsLetterOrDigit(c) || c == '_');
            return IsIdentifier(element) && IsIdentifier(method) ? (element, method) : ((string, string)?)null;
        }

        private TraceResolution ResolveCore(string name)
        {
            var parts = Split(name);
            if (parts == null)
            {
                return new TraceResolution { Reason = "Name not recognized as Type::method or Type.method." };
            }

            var (element, method) = parts.Value;
            var result = new TraceResolution();
            foreach (var (folder, root) in Folders)
            {
                var location = repository.Find(folder, element);
                if (location == null)
                {
                    continue;
                }

                var key = folder + "|" + element;
                if (!methodsByElement.TryGetValue(key, out var methods))
                {
                    methods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        foreach (var m in AxSourceReader.ReadElementSource(location.File, "/" + root + "/" + element).Methods.Where(m => !m.Path.Contains("/DataSources/") && !m.Path.Contains("/Controls/")))
                        {
                            methods.Add(m.Name);
                        }
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Xml.XmlException)
                    {
                        result.Reason = "Could not read " + location.File + ".";
                    }

                    methodsByElement[key] = methods;
                }

                if (methods.Contains(method))
                {
                    result.Candidates.Add("/" + root + "/" + element + "/Methods/" + method);
                }
            }

            if (result.Candidates.Count == 1)
            {
                result.Status = "resolved";
                result.MethodId = result.Candidates[0];
            }
            else if (result.Candidates.Count > 1)
            {
                result.Status = "ambiguous";
                result.Reason = $"{element}.{method} exists on {result.Candidates.Count} elements.";
            }
            else
            {
                result.Reason = result.Reason ?? $"No class, table, form, view, entity or map named {element} with a method {method} in the metadata folders (kernel/system methods and inherited methods are not resolved).";
            }

            return result;
        }
    }

    /// <summary>Links static findings to trace hotspots that reliably match the same method.</summary>
    public static class TraceCorrelation
    {
        /// <summary>Sets <see cref="PerformanceFinding.Observed"/> where a resolved X++ hotspot is the finding's method. Returns how many matched.</summary>
        public static int Attach(IEnumerable<PerformanceFinding> findings, TraceImportResult trace)
        {
            var byMethod = trace?.Xpp.Where(h => h.Resolution?.Status == "resolved")
                .GroupBy(h => h.Resolution.MethodId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase) ?? new Dictionary<string, TraceHotspot>();
            var matched = 0;
            foreach (var finding in findings ?? Enumerable.Empty<PerformanceFinding>())
            {
                finding.Observed = null;
                if (finding.MethodId != null && byMethod.TryGetValue(finding.MethodId, out var hotspot))
                {
                    finding.Observed = new ObservedActivity
                    {
                        TraceName = hotspot.Name,
                        Count = hotspot.Count,
                        TotalMilliseconds = hotspot.TotalMilliseconds,
                        AverageMilliseconds = hotspot.AverageMilliseconds,
                        MaxMilliseconds = hotspot.MaxMilliseconds,
                        Kind = "X++",
                    };
                    matched++;
                }
            }

            return matched;
        }
    }
}
