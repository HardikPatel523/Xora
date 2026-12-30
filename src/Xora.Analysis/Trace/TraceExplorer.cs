using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Xora.Analysis.Performance;

namespace Xora.Analysis.Trace
{
    /// <summary>What the execution tree shows. Empty sets mean "all".</summary>
    public sealed class TraceFilter
    {
        public HashSet<int> Users { get; } = new HashSet<int>();

        public HashSet<int> Sessions { get; } = new HashSet<int>();

        public HashSet<int> Models { get; } = new HashSet<int>();

        public bool ShowSql { get; set; } = true;

        /// <summary>Hide method calls and statements shorter than this (100 ns units).</summary>
        public long MinDuration { get; set; }

        public string Key => string.Join(",", Users.OrderBy(x => x)) + "|" + string.Join(",", Sessions.OrderBy(x => x)) + "|" +
                             string.Join(",", Models.OrderBy(x => x)) + "|" + ShowSql + "|" + MinDuration;
    }

    /// <summary>A shown value: captured (SQL bind or literal) or inferred (parameter). Masked values carry no text.</summary>
    public sealed class TraceValue
    {
        /// <summary><c>bind</c>, <c>literal</c> or <c>inferred</c>.</summary>
        public string Source { get; set; }

        /// <summary>Column (captured) or parameter name (inferred).</summary>
        public string Name { get; set; }

        public string Table { get; set; }

        public string Operator { get; set; }

        /// <summary>The value, or null when masked.</summary>
        public string Text { get; set; }

        public bool Masked { get; set; }

        /// <summary>Kernel-managed column (partition, company, record version …).</summary>
        public bool System { get; set; }

        /// <summary>SQL node and slot that hold the value (slot &gt; 0: bind position; &lt; 0: literal index, 1-based).</summary>
        public int Node { get; set; }

        public int Slot { get; set; }

        public int Position { get; set; }

        public string SqlType { get; set; }

        public int Length { get; set; }

        public string Evidence { get; set; }

        public string ParameterType { get; set; }
    }

    /// <summary>One row of the tree: a node, or a run of consecutive identical calls (a group).</summary>
    public sealed class TraceRow
    {
        public int Id { get; set; }

        public TraceNodeKind Kind { get; set; }

        /// <summary>Calls in the group (1 for a single node).</summary>
        public int Count { get; set; } = 1;

        /// <summary>Method: class or element (with nested owner); SQL: operation; session/request: label.</summary>
        public string Owner { get; set; }

        /// <summary>Method name; SQL: main table.</summary>
        public string Member { get; set; }

        public string Text { get; set; }

        public string Model { get; set; }

        public double DurationMs { get; set; }

        public double ExclusiveMs { get; set; }

        public double MaxMs { get; set; }

        public double StartMs { get; set; }

        public int Children { get; set; }

        public bool NoExit { get; set; }

        public bool HasSql { get; set; }

        public int Binds { get; set; }

        public int Fetches { get; set; }

        public List<TraceValue> Values { get; } = new List<TraceValue>();

        /// <summary>Session rows: user alias (or id when revealed) and whether it is masked.</summary>
        public string User { get; set; }

        public bool UserMasked { get; set; }

        public int UserIndex { get; set; } = -1;
    }

    public sealed class TraceChildPage
    {
        public int Parent { get; set; }

        /// <summary>When listing a group: its first node.</summary>
        public int Group { get; set; }

        public int Offset { get; set; }

        public int Total { get; set; }

        public List<TraceRow> Rows { get; } = new List<TraceRow>();
    }

    public sealed class TraceSearchResult
    {
        public string Query { get; set; }

        public int Total { get; set; }

        public bool Truncated { get; set; }

        public List<(int Node, string Matched)> Matches { get; } = new List<(int, string)>();
    }

    /// <summary>One step from the root to a node: which item of the parent holds it (and the group member, if grouped).</summary>
    public sealed class TraceLocateStep
    {
        public int Parent { get; set; }

        public int Item { get; set; }

        public int Group { get; set; }

        public int Member { get; set; } = -1;

        public int Node { get; set; }
    }

    public sealed class TraceNodeDetail
    {
        public TraceRow Row { get; set; }

        public string FullText { get; set; }

        public string SourceFile { get; set; }

        public int SourceLine { get; set; }

        /// <summary>Local metadata path for navigation; null when the method is not in the local metadata.</summary>
        public string MethodPath { get; set; }

        public string SourceNote { get; set; }

        public int Thread { get; set; }

        public string Session { get; set; }

        public string Request { get; set; }

        public double PrepareMs { get; set; }

        public double FetchMs { get; set; }

        public bool ModelDatabase { get; set; }

        public List<TraceValue> Captured { get; } = new List<TraceValue>();

        public List<TraceValue> Inferred { get; } = new List<TraceValue>();

        public string InferenceNote { get; set; }

        public List<(int Node, string Label)> Path { get; } = new List<(int, string)>();

        /// <summary>All calls of this method (or runs of this statement) in the trace.</summary>
        public TraceAggregate Totals { get; set; }
    }

    /// <summary>
    /// Read side of an indexed trace: pages of the execution tree (filtered, with runs of identical calls grouped), node
    /// details with captured and inferred values (masked per policy), search and locate. Thread-safe for concurrent reads.
    /// </summary>
    public sealed partial class TraceExplorer : IDisposable
    {
        public const int GroupThreshold = 3;
        private const int MaxScanChildren = 1_000_000;
        private readonly Dictionary<string, List<Item>> itemCache = new Dictionary<string, List<Item>>();
        private readonly LinkedList<string> itemOrder = new LinkedList<string>();
        private readonly Dictionary<int, SqlShape> shapes = new Dictionary<int, SqlShape>();
        private readonly ParameterInference inference = new ParameterInference();
        private readonly ITraceSourceLookup sources;
        private readonly Dictionary<int, TraceAggregate> methodTotals;
        private readonly Dictionary<int, TraceAggregate> sqlTotals;

        private struct Item
        {
            public int First;
            public int Count;
            public long Total;
            public long Max;
        }

        public TraceExplorer(TraceIndex index, ITraceSourceLookup sources, TraceMasker masker)
        {
            Index = index ?? throw new ArgumentNullException(nameof(index));
            this.sources = sources;
            Masker = masker ?? new TraceMasker(TraceMaskingMode.PersonalData);
            methodTotals = index.MethodTotals.ToDictionary(a => a.Name);
            sqlTotals = index.SqlTotals.ToDictionary(a => a.Name);
        }

        public TraceIndex Index { get; }

        public TraceMasker Masker { get; }

        public TraceFilter Filter { get; private set; } = new TraceFilter();

        public void SetFilter(TraceFilter filter)
        {
            Filter = filter ?? new TraceFilter();
        }

        private static double Ms(long ticks) => ticks / 10_000.0;

        // ---------- visibility and grouping ----------

        private bool Visible(ref TraceNode n, TraceFilter f, ulong modelMask)
        {
            switch (n.Kind)
            {
                case TraceNodeKind.Session:
                    if (n.Session < 0)
                    {
                        return true;
                    }

                    var session = Index.Sessions[n.Session];
                    return (f.Sessions.Count == 0 || f.Sessions.Contains(n.Session)) &&
                           (f.Users.Count == 0 || f.Users.Contains(session.UserIndex)) &&
                           (modelMask == 0 || (n.ModelMask & modelMask) != 0);
                case TraceNodeKind.Request:
                    return modelMask == 0 || (n.ModelMask & modelMask) != 0;
                case TraceNodeKind.Sql:
                    return f.ShowSql && n.Duration >= f.MinDuration;
                default:
                    return n.Duration >= f.MinDuration && (modelMask == 0 || (n.ModelMask & modelMask) != 0);
            }
        }

        private static ulong MaskOf(TraceFilter f)
        {
            ulong mask = 0;
            foreach (var m in f.Models)
            {
                mask |= TraceIndex.ModelBit(m);
            }

            return mask;
        }

        private List<Item> Items(int parent, CancellationToken cancellationToken)
        {
            var f = Filter;
            var key = parent + "#" + f.Key;
            lock (itemCache)
            {
                if (itemCache.TryGetValue(key, out var hit))
                {
                    return hit;
                }
            }

            var mask = MaskOf(f);
            var items = new List<Item>();
            var scanned = 0;
            var current = new Item { First = -1 };
            var run = new List<int>(GroupThreshold);
            int currentName = -1;
            var currentKind = TraceNodeKind.Session;
            for (var c = Index.Node(parent).FirstChild; c > 0 && scanned < MaxScanChildren; c = Index.Node(c).NextSibling, scanned++)
            {
                if ((scanned & 4095) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                ref var n = ref Index.Node(c);
                if (!Visible(ref n, f, mask))
                {
                    continue;
                }

                var groupable = n.Kind == TraceNodeKind.Method || n.Kind == TraceNodeKind.Sql;
                if (current.First >= 0 && groupable && n.Kind == currentKind && n.Name == currentName)
                {
                    current.Count++;
                    current.Total += n.Duration;
                    current.Max = Math.Max(current.Max, n.Duration);
                    if (run.Count < GroupThreshold)
                    {
                        run.Add(c);
                    }

                    continue;
                }

                Flush(items, ref current, run);
                current = new Item { First = c, Count = 1, Total = n.Duration, Max = n.Duration };
                run.Add(c);
                currentName = groupable ? n.Name : -1;
                currentKind = n.Kind;
            }

            Flush(items, ref current, run);
            lock (itemCache)
            {
                itemCache[key] = items;
                itemOrder.AddLast(key);
                while (itemOrder.Count > 512)
                {
                    itemCache.Remove(itemOrder.First.Value);
                    itemOrder.RemoveFirst();
                }
            }

            return items;
        }

        private void Flush(List<Item> items, ref Item current, List<int> run)
        {
            if (current.First >= 0)
            {
                if (current.Count >= GroupThreshold)
                {
                    items.Add(current);
                }
                else
                {
                    // Short runs are listed one by one.
                    foreach (var id in run)
                    {
                        var d = Index.Node(id).Duration;
                        items.Add(new Item { First = id, Count = 1, Total = d, Max = d });
                    }
                }
            }

            current.First = -1;
            run.Clear();
        }

        private List<Item> ResolvedItems(int parent, CancellationToken cancellationToken) => Items(parent, cancellationToken);

        /// <summary>A page of the parent's children (or of a group's members when <paramref name="group"/> &gt; 0).</summary>
        public TraceChildPage Children(int parent, int group, int offset, int limit, CancellationToken cancellationToken)
        {
            var page = new TraceChildPage { Parent = parent, Group = group, Offset = Math.Max(0, offset) };
            limit = Math.Max(1, Math.Min(1000, limit));
            if (parent < 0 || parent >= Index.NodeCount)
            {
                return page;
            }

            if (group > 0)
            {
                var items = ResolvedItems(parent, cancellationToken);
                var item = items.FirstOrDefault(i => i.First == group);
                if (item.Count == 0)
                {
                    return page;
                }

                page.Total = item.Count;
                foreach (var member in Members(item).Skip(page.Offset).Take(limit))
                {
                    page.Rows.Add(Row(member, 1, 0, 0));
                }

                return page;
            }

            var list = ResolvedItems(parent, cancellationToken);
            page.Total = list.Count;
            foreach (var item in list.Skip(page.Offset).Take(limit))
            {
                page.Rows.Add(Row(item.First, item.Count, item.Total, item.Max));
            }

            return page;
        }

        private IEnumerable<int> Members(Item item)
        {
            var f = Filter;
            var mask = MaskOf(f);
            var name = Index.Node(item.First).Name;
            var taken = 0;
            for (var c = item.First; c > 0 && taken < item.Count; c = Index.Node(c).NextSibling)
            {
                ref var n = ref Index.Node(c);
                if (!Visible(ref n, f, mask))
                {
                    continue;
                }

                if (n.Name != name)
                {
                    yield break;
                }

                taken++;
                yield return c;
            }
        }

        // ---------- rows ----------

        public TraceRow Row(int id, int count, long total, long max)
        {
            ref var n = ref Index.Node(id);
            var row = new TraceRow
            {
                Id = id,
                Kind = n.Kind,
                Count = count,
                DurationMs = Ms(count > 1 ? total : n.Duration),
                ExclusiveMs = Ms(n.Exclusive),
                MaxMs = Ms(count > 1 ? max : n.Duration),
                StartMs = Ms(n.Start),
                Children = n.ChildCount,
                NoExit = (n.Flags & TraceNodeFlags.NoExit) != 0,
                HasSql = (n.Flags & TraceNodeFlags.HasSql) != 0,
            };
            var name = Index.Text(n.Name);
            switch (n.Kind)
            {
                case TraceNodeKind.Session:
                    {
                        var session = n.Session >= 0 ? Index.Sessions[n.Session] : null;
                        row.Owner = session == null ? "Trace" : "Session " + session.Label;
                        row.Text = session == null ? null : Masker.ShowText(session.Key);
                        if (session != null && session.UserIndex >= 0)
                        {
                            var user = Index.Users[session.UserIndex];
                            row.UserIndex = user.Index;
                            row.UserMasked = Masker.MasksUsers;
                            row.User = row.UserMasked ? user.Alias : user.Id;
                        }

                        break;
                    }

                case TraceNodeKind.Request:
                    row.Owner = "Request";
                    row.Text = name;
                    row.Member = Index.StartUtc.AddTicks(n.Start).ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
                    break;
                case TraceNodeKind.Method:
                    {
                        var split = MetadataTraceSourceLookup.SplitName(name);
                        row.Owner = split == null ? null : split.Value.Inner == null ? split.Value.Element : split.Value.Element + "." + split.Value.Inner;
                        row.Member = split?.Method ?? name;
                        row.Text = name;
                        row.Model = n.Model > 0 ? Index.Models[n.Model].Name : null;
                        if (count == 1 && row.HasSql)
                        {
                            row.Values.AddRange(InferredValues(id));
                        }

                        break;
                    }

                case TraceNodeKind.Sql:
                    {
                        var shape = Shape(n.Name, name);
                        row.Owner = shape.Operation;
                        row.Member = shape.Table;
                        row.Text = Masker.ShowSql(name.Length > 600 ? name.Substring(0, 600) + "…" : name);
                        row.Binds = n.Line;
                        row.Fetches = n.FetchCount;
                        if (count == 1)
                        {
                            row.Values.AddRange(CapturedValues(id, shape).Where(v => !v.System).Take(6));
                        }

                        break;
                    }
            }

            return row;
        }

        public SqlShape Shape(int nameId, string text = null)
        {
            lock (shapes)
            {
                if (shapes.TryGetValue(nameId, out var hit))
                {
                    return hit;
                }
            }

            var shape = SqlShape.Parse(text ?? Index.Text(nameId));
            lock (shapes)
            {
                if (shapes.Count > 50_000)
                {
                    shapes.Clear();
                }

                shapes[nameId] = shape;
            }

            return shape;
        }

        private string BindValue(int sqlNode, int position)
        {
            ref var n = ref Index.Node(sqlNode);
            for (var b = n.File; b < n.File + n.Line; b++)
            {
                ref var bind = ref Index.Bind(b);
                if (bind.Column == position)
                {
                    return Index.Text(bind.Value);
                }
            }

            return null;
        }

        /// <summary>Bind values and literals of a statement, in placeholder order, masked per policy.</summary>
        public List<TraceValue> CapturedValues(int sqlNode, SqlShape shape = null)
        {
            ref var n = ref Index.Node(sqlNode);
            shape = shape ?? Shape(n.Name);
            var result = new List<TraceValue>();
            for (var b = n.File; b < n.File + n.Line; b++)
            {
                ref var bind = ref Index.Bind(b);
                var slot = bind.Column >= 1 && bind.Column <= shape.Placeholders.Count ? shape.Placeholders[bind.Column - 1] : null;
                var raw = Index.Text(bind.Value);
                var masked = Masker.ShouldMask(raw, slot?.Column);
                result.Add(new TraceValue
                {
                    Source = "bind",
                    Name = slot?.Column ?? "?" + bind.Column,
                    Table = slot?.Table,
                    Operator = slot?.Operator,
                    Text = masked ? null : raw,
                    Masked = masked,
                    System = slot?.IsSystem ?? false,
                    Node = sqlNode,
                    Slot = bind.Column,
                    Position = bind.Column,
                    SqlType = SqlTypeName(bind.Type),
                    Length = bind.Length,
                });
            }

            for (var i = 0; i < shape.Literals.Count; i++)
            {
                var literal = shape.Literals[i];
                var masked = Masker.ShouldMask(literal.Literal, literal.Column);
                result.Add(new TraceValue
                {
                    Source = "literal",
                    Name = literal.Column,
                    Table = literal.Table,
                    Operator = literal.Operator,
                    Text = masked ? null : literal.Literal,
                    Masked = masked,
                    System = literal.IsSystem,
                    Node = sqlNode,
                    Slot = -(i + 1),
                });
            }

            return result;
        }

        /// <summary>Inferred parameter values of a method call (empty when the source is not local or nothing is certain).</summary>
        public List<TraceValue> InferredValues(int methodNode) => Infer(methodNode, out _);

        private List<TraceValue> Infer(int methodNode, out string note)
        {
            note = null;
            ref var n = ref Index.Node(methodNode);
            if (n.Kind != TraceNodeKind.Method)
            {
                return new List<TraceValue>();
            }

            if (sources == null)
            {
                note = "No local metadata to read the method's source from.";
                return new List<TraceValue>();
            }

            var source = sources.Find(Index.Text(n.Name), Index.Text(n.File));
            if (source?.Source == null)
            {
                note = "The method's source is not in the local metadata, so parameter values are not inferred.";
                return new List<TraceValue>();
            }

            var uses = inference.Analyze(source.Source);
            if (uses.Count == 0)
            {
                note = (n.Flags & TraceNodeFlags.HasSql) != 0
                    ? "No select in this method compares a table field directly to an unmodified parameter, so no parameter value is inferred."
                    : null;
                return new List<TraceValue>();
            }

            var statements = new List<(int, SqlShape, Func<int, string>)>();
            var scanned = 0;
            foreach (var c in Index.Children(methodNode))
            {
                if (++scanned > 2000)
                {
                    break;
                }

                ref var child = ref Index.Node(c);
                if (child.Kind == TraceNodeKind.Sql)
                {
                    var id = c;
                    statements.Add((id, Shape(child.Name), position => BindValue(id, position)));
                }
            }

            var inferred = ParameterInference.Infer(uses, statements);
            if (inferred.Count == 0)
            {
                note = "The method's SQL did not bind one consistent value to the columns its parameters are compared with.";
            }

            return inferred.Select(p =>
            {
                var masked = Masker.ShouldMask(p.Value, p.Column);
                var slot = p.Position > 0 ? p.Position : -(Shape(Index.Node(p.SqlNode).Name).Literals.FindIndex(l => l.Column == p.Column && l.Literal == p.Value) + 1);
                return new TraceValue
                {
                    Source = "inferred",
                    Name = p.Parameter,
                    ParameterType = p.ParameterType,
                    Table = p.Table,
                    Operator = "≈",
                    Text = masked ? null : p.Value,
                    Masked = masked,
                    Node = p.SqlNode,
                    Slot = slot,
                    Position = p.Position,
                    Evidence = p.Evidence,
                };
            }).ToList();
        }

        public static string SqlTypeName(short type)
        {
            switch (type)
            {
                case -9: return "nvarchar";
                case -10: return "ntext";
                case -11: return "guid";
                case -8: return "nchar";
                case -5: return "bigint";
                case -6: return "tinyint";
                case -7: return "bit";
                case -2: return "binary";
                case -3: return "varbinary";
                case -4: return "image";
                case 1: return "char";
                case 2: return "numeric";
                case 3: return "decimal";
                case 4: return "int";
                case 5: return "smallint";
                case 6: return "float";
                case 7: return "real";
                case 8: return "double";
                case 12: return "varchar";
                case 91: return "date";
                case 93: return "datetime";
                default: return "type " + type;
            }
        }

        // ---------- detail, reveal ----------

        public TraceNodeDetail Detail(int id)
        {
            if (id <= 0 || id >= Index.NodeCount)
            {
                return null;
            }

            ref var n = ref Index.Node(id);
            var detail = new TraceNodeDetail
            {
                Row = Row(id, 1, 0, 0),
                Thread = n.Thread,
                PrepareMs = Ms(n.Prepare),
                FetchMs = Ms(n.FetchTime),
                ModelDatabase = (n.Flags & TraceNodeFlags.ModelDatabase) != 0,
            };
            if (n.Session >= 0)
            {
                var session = Index.Sessions[n.Session];
                detail.Session = Masker.ShowText(session.Key);
            }

            for (var p = n.Parent; p > 0; p = Index.Node(p).Parent)
            {
                ref var pn = ref Index.Node(p);
                if (pn.Kind == TraceNodeKind.Request && detail.Request == null)
                {
                    detail.Request = Index.Text(pn.Name);
                }

                detail.Path.Insert(0, (p, Label(p)));
            }

            switch (n.Kind)
            {
                case TraceNodeKind.Method:
                    {
                        var name = Index.Text(n.Name);
                        detail.FullText = name;
                        detail.SourceFile = Index.Text(n.File);
                        detail.SourceLine = n.Line;
                        var source = sources?.Find(name, detail.SourceFile);
                        detail.MethodPath = source?.Path;
                        detail.SourceNote = source == null
                            ? "Not found in the local metadata (kernel or system method, or a model that is not installed here)."
                            : $"Local source in {source.Model}. It may differ from the traced build{(Index.BuildVersion != null ? " (" + Index.BuildVersion + ")" : string.Empty)}.";
                        detail.Inferred.AddRange(Infer(id, out var note));
                        detail.InferenceNote = note;
                        methodTotals.TryGetValue(n.Name, out var totals);
                        detail.Totals = totals;
                        break;
                    }

                case TraceNodeKind.Sql:
                    detail.FullText = Masker.ShowSql(Index.Text(n.Name));
                    detail.Captured.AddRange(CapturedValues(id));
                    sqlTotals.TryGetValue(n.Name, out var sqlTotal);
                    detail.Totals = sqlTotal;
                    break;
                default:
                    detail.FullText = Index.Text(n.Name);
                    break;
            }

            return detail;
        }

        /// <summary>Short label of a node for breadcrumbs.</summary>
        public string Label(int id)
        {
            ref var n = ref Index.Node(id);
            switch (n.Kind)
            {
                case TraceNodeKind.Session:
                    return n.Session < 0 ? "Trace" : "Session " + Index.Sessions[n.Session].Label;
                case TraceNodeKind.Request:
                    return "Request " + Index.StartUtc.AddTicks(n.Start).ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
                case TraceNodeKind.Sql:
                    var shape = Shape(n.Name);
                    return shape.Operation + (shape.Table != null ? " " + shape.Table : string.Empty);
                default:
                    return Index.Text(n.Name);
            }
        }

        /// <summary>The unmasked text of one value (slot &gt; 0: bind position; &lt; 0: literal index).</summary>
        public string Reveal(int sqlNode, int slot)
        {
            if (sqlNode <= 0 || sqlNode >= Index.NodeCount || Index.Node(sqlNode).Kind != TraceNodeKind.Sql)
            {
                return null;
            }

            if (slot > 0)
            {
                return BindValue(sqlNode, slot);
            }

            var literals = Shape(Index.Node(sqlNode).Name).Literals;
            var i = -slot - 1;
            return i >= 0 && i < literals.Count ? literals[i].Literal : null;
        }

        public string RevealUser(int user) => user >= 0 && user < Index.Users.Count ? Index.Users[user].Id : null;

        // ---------- search and locate ----------

        /// <summary>
        /// Finds calls by class or method name, statements by text and statements by bound value (case-insensitive
        /// substring). Matches are in execution order and respect the filter.
        /// </summary>
        public TraceSearchResult Search(string query, int limit, CancellationToken cancellationToken)
        {
            var result = new TraceSearchResult { Query = query };
            if (string.IsNullOrWhiteSpace(query))
            {
                return result;
            }

            query = query.Trim();
            var names = new HashSet<int>();
            var values = new HashSet<int>();
            var isBindValue = new bool[Index.Strings.Count];
            for (var b = 0; b < Index.BindCount; b++)
            {
                var v = Index.Bind(b).Value;
                if (v >= 0 && v < isBindValue.Length)
                {
                    isBindValue[v] = true;
                }
            }

            Index.Strings.ForEach((id, text) =>
            {
                if ((id & 1023) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (text != null && text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    (isBindValue[id] ? values : names).Add(id);
                }

                return true;
            });

            var matched = new SortedDictionary<int, string>();
            if (names.Count > 0)
            {
                for (var id = 1; id < Index.NodeCount; id++)
                {
                    if ((id & 65535) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    ref var n = ref Index.Node(id);
                    if ((n.Kind == TraceNodeKind.Method || n.Kind == TraceNodeKind.Sql) && names.Contains(n.Name))
                    {
                        matched[id] = n.Kind == TraceNodeKind.Method ? "name" : "statement";
                    }
                }
            }

            if (values.Count > 0)
            {
                for (var b = 0; b < Index.BindCount; b++)
                {
                    ref var bind = ref Index.Bind(b);
                    if (values.Contains(bind.Value) && !matched.ContainsKey(bind.Sql))
                    {
                        matched[bind.Sql] = "value";
                    }
                }
            }

            var f = Filter;
            var mask = MaskOf(f);
            foreach (var pair in matched)
            {
                if (!InFilter(pair.Key, f, mask))
                {
                    continue;
                }

                result.Total++;
                if (result.Matches.Count < limit)
                {
                    result.Matches.Add((pair.Key, pair.Value));
                }
            }

            result.Truncated = result.Total > result.Matches.Count;
            return result;
        }

        private bool InFilter(int id, TraceFilter f, ulong mask)
        {
            for (var p = id; p > 0; p = Index.Node(p).Parent)
            {
                if (!Visible(ref Index.Node(p), f, mask))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>The path from the root to <paramref name="id"/> as item positions, so the page can expand to it.</summary>
        public List<TraceLocateStep> Locate(int id, CancellationToken cancellationToken)
        {
            var chain = new List<int>();
            for (var p = id; p > 0; p = Index.Node(p).Parent)
            {
                chain.Insert(0, p);
            }

            var steps = new List<TraceLocateStep>();
            var parent = 0;
            foreach (var node in chain)
            {
                var items = ResolvedItems(parent, cancellationToken);
                var step = new TraceLocateStep { Parent = parent, Node = node, Item = -1 };
                for (var i = 0; i < items.Count && step.Item < 0; i++)
                {
                    var item = items[i];
                    if (item.First == node)
                    {
                        step.Item = i;
                        if (item.Count > 1)
                        {
                            step.Group = item.First;
                            step.Member = 0;
                        }
                    }
                    else if (item.Count > 1)
                    {
                        var m = 0;
                        foreach (var member in Members(item))
                        {
                            if (member == node)
                            {
                                step.Item = i;
                                step.Group = item.First;
                                step.Member = m;
                                break;
                            }

                            m++;
                        }
                    }
                }

                if (step.Item < 0)
                {
                    return null; // hidden by the filter
                }

                steps.Add(step);
                parent = node;
            }

            return steps;
        }

        // ---------- filter options and hotspots ----------

        /// <summary>The existing hotspot lists (X++ and SQL) from the indexed totals, so the hotspot views and finding correlation work for .etl imports too.</summary>
        public TraceImportResult ToImportResult(Func<string, string, TraceResolution> resolve, int maxResolved = 2000)
        {
            var result = new TraceImportResult
            {
                File = Index.SourceFile,
                Format = "D365 F&O trace (.etl)",
                Rows = Index.Events,
                Events = Index.MethodCalls + Index.SqlStatements,
                PreAggregated = false,
                HasExclusive = true,
                HasMax = true,
                CallTreeNote = "See the Execution tree for the full call hierarchy.",
            };
            result.Units.Add("Event timestamps (100 ns), shown in milliseconds");
            result.Warnings.AddRange(Index.Warnings);
            foreach (var a in Index.MethodTotals)
            {
                var hotspot = new TraceHotspot
                {
                    Kind = "X++",
                    Name = Index.Text(a.Name),
                    Count = a.Count,
                    TotalMilliseconds = Ms(a.Total),
                    ExclusiveMilliseconds = Ms(a.Exclusive),
                    MaxMilliseconds = Ms(a.Max),
                };
                hotspot.Resolution = result.Xpp.Count >= maxResolved
                    ? new TraceResolution { Reason = "Not resolved: only the " + maxResolved + " most expensive methods are matched to source." }
                    : resolve?.Invoke(hotspot.Name, a.File >= 0 ? Index.Text(a.File) : null) ?? new TraceResolution { Reason = "No metadata to resolve against." };
                result.Xpp.Add(hotspot);
                result.TotalXppMilliseconds += hotspot.ExclusiveMilliseconds ?? 0;
            }

            foreach (var a in Index.SqlTotals)
            {
                var hotspot = new TraceHotspot
                {
                    Kind = "SQL",
                    Name = Masker.ShowSql(Index.Text(a.Name)),
                    Count = a.Count,
                    TotalMilliseconds = Ms(a.Total),
                    ExclusiveMilliseconds = Ms(a.Exclusive),
                    MaxMilliseconds = Ms(a.Max),
                };
                if (a.FirstCaller >= 0)
                {
                    hotspot.Callers.Add(Index.Text(a.FirstCaller));
                    hotspot.CallerResolution = result.Sql.Count < maxResolved && methodTotals.TryGetValue(a.FirstCaller, out var caller)
                        ? resolve?.Invoke(hotspot.Callers[0], caller.File >= 0 ? Index.Text(caller.File) : null)
                        : null;
                }

                result.Sql.Add(hotspot);
                result.TotalSqlMilliseconds += hotspot.TotalMilliseconds;
            }

            return result;
        }

        public void Dispose() => Index.Dispose();
    }
}
