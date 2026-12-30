using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;
using Xora.Core;

namespace Xora.Visualization
{
    /// <summary>A validated message from the graph page to Visual Studio.</summary>
    public sealed class BridgeMessage
    {
        public string Type { get; set; }

        /// <summary>Node id (a cross-reference path).</summary>
        public string Id { get; set; }

        public Direction? Direction { get; set; }

        public int Offset { get; set; }

        /// <summary>For call-site navigation: xref line in the source method and the called method name.</summary>
        public int? Line { get; set; }

        public string CallTarget { get; set; }

        public string Module { get; set; }

        public string Query { get; set; }

        public int RequestId { get; set; }

        public string Text { get; set; }

        /// <summary>For <c>focus</c>: <c>structure</c> opens the Structure Map; null opens the Method or Element Map.</summary>
        public string View { get; set; }

        /// <summary>For <c>calls</c>: the page's card instance the calls are loaded for (echoed back).</summary>
        public int Instance { get; set; }

        /// <summary>For <c>relations</c>: the components (element or method paths), 1 to <see cref="BridgeProtocol.MaxComponents"/>.</summary>
        public IReadOnlyList<string> Ids { get; set; } = new string[0];

        /// <summary>For <c>relationDetail</c>: the dependency end of the link (<see cref="Id"/> is the dependent end).</summary>
        public string TargetId { get; set; }

        /// <summary>For <c>flowPath</c>: how each method is reached from the one before (Impact relations), one fewer than <see cref="Ids"/>.</summary>
        public IReadOnlyList<string> Links { get; set; } = new string[0];

        /// <summary>History: a part key (method path, <c>Fields/AccountNum</c>, <c>Declaration</c>, …).</summary>
        public string Part { get; set; }

        /// <summary>History: a commit hash (7–40 hex) or <c>WORKING</c> (uncommitted changes).</summary>
        public string Hash { get; set; }

        /// <summary>For <c>open</c>: lines below the method declaration to place the caret on (Performance Lens findings).</summary>
        public int? LineOffset { get; set; }

        /// <summary>Performance Lens: the package and model to scan (both null: the active project's model).</summary>
        public string Package { get; set; }

        public string Model { get; set; }

        /// <summary>Performance Lens: scan only the elements of the active project.</summary>
        public bool ProjectOnly { get; set; }

        /// <summary>Performance Lens: run the performance rules (default true).</summary>
        public bool PerformanceRules { get; set; } = true;

        /// <summary>Performance Lens: also look for unused code (needs the cross-reference database).</summary>
        public bool UnusedCode { get; set; }

        /// <summary>Trace import: import the bundled sample instead of asking for a file.</summary>
        public bool Sample { get; set; }

        /// <summary>Model graph: a node id (<c>package:Name</c>, <c>model:Package/Model</c>).</summary>
        public string Node { get; set; }

        /// <summary>Model graph: true for dependencies, false for dependents.</summary>
        public bool Dependencies { get; set; } = true;

        public bool Transitive { get; set; }

        /// <summary>Trace Explorer: node id in the indexed trace (0 = root).</summary>
        public int TraceNode { get; set; }

        /// <summary>Trace Explorer: first node of a group of identical calls (0 = none).</summary>
        public int TraceGroup { get; set; }

        public int Limit { get; set; }

        /// <summary>Trace Explorer: bind position (&gt; 0) or literal index (&lt; 0) of a value to reveal.</summary>
        public int Slot { get; set; }

        /// <summary>Trace Explorer: user index to reveal (-1 = none).</summary>
        public int TraceUser { get; set; } = -1;

        public IReadOnlyList<int> Users { get; set; } = new int[0];

        public IReadOnlyList<int> Sessions { get; set; } = new int[0];

        public IReadOnlyList<int> Models { get; set; } = new int[0];

        public bool ShowSql { get; set; } = true;

        /// <summary>Trace Explorer: hide calls shorter than this many milliseconds.</summary>
        public double MinMilliseconds { get; set; }

        public bool On { get; set; }
    }

    /// <summary>
    /// Message contract between the WebView2 page and Visual Studio. Everything arriving from the page is treated as
    /// untrusted: unknown types, malformed ids and out-of-range values are rejected.
    /// <list type="bullet">
    /// <item>page → VS: ready, expand{id,dir,offset}, open{id,module?,line?,callTarget?}, focus{id,view?}, calls{id,instance},
    /// relations{ids}, relationDetail{id,target,requestId}, history{id,part?}, historyDiff{id,part,hash}, commitDetail{id,hash},
    /// openCommit{id,hash}, impact{id}, flowPath{ids,links?}, search{query,requestId}, findMethod, log{text},
    /// perfInit, perfScan{package?,model?,projectOnly?,rules?,unused?}, perfCancel, traceImport{sample?}, traceCancel, modelInit,
    /// modelGraph{node,dependencies?,transitive?}, modelRefresh, openDescriptor{node}; open also takes lineOffset;
    /// traceChildren{node,group?,offset,limit,requestId}, traceDetail{node,requestId}, traceSearch{query,requestId}, traceLocate{node},
    /// traceFilter{users,sessions,models,sql,minUs}, traceReveal{node,slot} or {user}, traceRevealAll{on}, traceOpenSource{node}, traceClose</item>
    /// <item>VS → page: theme, graph, fragment, structure, structureCalls, relationDetail, history, historyDiff, commitDetail,
    /// impact, searchResult, status, showFinder, perfOpen, perfContext, perfProgress, perfResult, perfObserved, traceProgress,
    /// traceResult, modelOpen, modelInit, modelGraph, traceIndex, traceChildren, traceDetail, traceSearch, traceLocate, traceRevealed, traceClosed</item>
    /// </list>
    /// </summary>
    public static class BridgeProtocol
    {
        public const int MaxMessageLength = 8 * 1024;

        /// <summary>Most components accepted by <c>relations</c>.</summary>
        public const int MaxComponents = 20;

        /// <summary>The only <c>view</c> value accepted on <c>focus</c>.</summary>
        public const string StructureView = "structure";

        private static readonly HashSet<string> Types = new HashSet<string>(StringComparer.Ordinal)
        {
            "ready", "expand", "open", "focus", "calls", "relations", "relationDetail", "history", "historyDiff", "commitDetail", "openCommit",
            "impact", "flowPath", "search", "findMethod", "log",
            "perfInit", "perfScan", "perfCancel", "traceImport", "traceCancel", 
            "traceChildren", "traceDetail", "traceCode", "traceSearch", "traceLocate", "traceFilter", "traceReveal", "traceRevealAll", "traceOpenSource", "traceClose",
            "modelInit", "modelGraph", "modelRefresh", "openDescriptor",
        };

        private static readonly System.Text.RegularExpressions.Regex ModelName =
            new System.Text.RegularExpressions.Regex(@"^[A-Za-z0-9_][A-Za-z0-9 _.\-]{0,127}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        private static readonly System.Text.RegularExpressions.Regex NodeId =
            new System.Text.RegularExpressions.Regex(@"^(package|model|missing):[A-Za-z0-9_][A-Za-z0-9 _.\-]{0,127}(/[A-Za-z0-9_][A-Za-z0-9 _.\-]{0,127})?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>Most methods accepted on a <c>flowPath</c> (Impact follows at most 12 levels, plus derived steps).</summary>
        public const int MaxPathLength = 40;

        private static readonly System.Text.RegularExpressions.Regex LinkName =
            new System.Text.RegularExpressions.Regex("^[a-z][a-z ]{0,23}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        private static readonly System.Text.RegularExpressions.Regex PartKey =
            new System.Text.RegularExpressions.Regex(@"^[A-Za-z]{1,40}(/[A-Za-z0-9_@.\-]{1,128})?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        private static readonly System.Text.RegularExpressions.Regex CommitHash =
            new System.Text.RegularExpressions.Regex("^([0-9a-f]{7,40}|WORKING)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        public static bool TryParse(string json, out BridgeMessage message, out string error)
        {
            message = null;
            error = null;
            if (string.IsNullOrEmpty(json) || json.Length > MaxMessageLength)
            {
                error = "empty or oversized message";
                return false;
            }

            Dictionary<string, object> data;
            try
            {
                data = new JavaScriptSerializer { MaxJsonLength = MaxMessageLength, RecursionLimit = 4 }.DeserializeObject(json) as Dictionary<string, object>;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
            {
                error = "invalid JSON";
                return false;
            }

            if (data == null || !(data.TryGetValue("type", out var typeValue) && typeValue is string type) || !Types.Contains(type))
            {
                error = "unknown message type";
                return false;
            }

            message = new BridgeMessage { Type = type };
            switch (type)
            {
                case "expand":
                    if (!ReadId(data, message, ref error) || !ReadDirection(data, message, ref error))
                    {
                        return false;
                    }

                    message.Offset = ReadInt(data, "offset", 0, 1_000_000) ?? 0;
                    break;

                case "open":
                    if (!ReadId(data, message, ref error))
                    {
                        return false;
                    }

                    message.Line = ReadInt(data, "line", 1, short.MaxValue);
                    message.CallTarget = ReadName(data, "callTarget");
                    message.Module = ReadName(data, "module");
                    message.LineOffset = ReadInt(data, "lineOffset", 0, short.MaxValue);
                    break;

                case "perfScan":
                    // Both null: the active project's model. Otherwise an installed model (and its package).
                    message.Package = ReadModelName(data, "package");
                    message.Model = ReadModelName(data, "model");
                    if ((data.TryGetValue("model", out var rawModel) && rawModel != null && message.Model == null) ||
                        (data.TryGetValue("package", out var rawPackage) && rawPackage != null && message.Package == null))
                    {
                        error = "invalid model";
                        return false;
                    }

                    message.ProjectOnly = data.TryGetValue("projectOnly", out var projectOnly) && projectOnly is bool p && p;
                    message.PerformanceRules = !(data.TryGetValue("rules", out var rules) && rules is bool r && !r);
                    message.UnusedCode = data.TryGetValue("unused", out var unused) && unused is bool u && u;
                    if (!message.PerformanceRules && !message.UnusedCode)
                    {
                        error = "nothing to scan";
                        return false;
                    }

                    break;

                case "traceImport":
                    message.Sample = data.TryGetValue("sample", out var sample) && sample is bool s && s;
                    break;

                case "modelGraph":
                case "openDescriptor":
                    if (!(data.TryGetValue("node", out var node) && node is string nodeId && NodeId.IsMatch(nodeId)))
                    {
                        error = "invalid node";
                        return false;
                    }

                    message.Node = nodeId;
                    message.Dependencies = !(data.TryGetValue("dependencies", out var deps) && deps is bool d && !d);
                    message.Transitive = data.TryGetValue("transitive", out var transitive) && transitive is bool isTransitive && isTransitive;
                    break;

                case "focus":
                    if (!ReadId(data, message, ref error))
                    {
                        return false;
                    }

                    if (data.TryGetValue("view", out var view) && view != null)
                    {
                        if (!(view is string v) || v != StructureView)
                        {
                            error = "invalid view";
                            return false;
                        }

                        message.View = StructureView;
                    }

                    break;

                case "calls":
                    if (!ReadId(data, message, ref error))
                    {
                        return false;
                    }

                    if (!ElementPath.TryParse(message.Id, out var method) || !method.IsMethod)
                    {
                        error = "invalid id";
                        return false;
                    }

                    var instance = ReadInt(data, "instance", 1, int.MaxValue);
                    if (instance == null)
                    {
                        error = "invalid instance";
                        return false;
                    }

                    message.Instance = instance.Value;
                    break;

                case "relations":
                    if (!(data.TryGetValue("ids", out var rawIds) && rawIds is object[] list) || list.Length == 0 || list.Length > MaxComponents ||
                        !list.All(x => x is string s && ElementPath.IsValid(s)))
                    {
                        error = "invalid ids";
                        return false;
                    }

                    message.Ids = list.Cast<string>().ToList();
                    break;

                case "relationDetail":
                    if (!ReadId(data, message, ref error))
                    {
                        return false;
                    }

                    if (!(data.TryGetValue("target", out var target) && target is string targetId && ElementPath.IsValid(targetId)))
                    {
                        error = "invalid target";
                        return false;
                    }

                    message.TargetId = targetId;
                    message.RequestId = ReadInt(data, "requestId", 0, int.MaxValue) ?? 0;
                    break;

                case "history":
                case "historyDiff":
                case "commitDetail":
                case "openCommit":
                    if (!ReadId(data, message, ref error))
                    {
                        return false;
                    }

                    var partRequired = type == "historyDiff";
                    if (data.TryGetValue("part", out var part) && part != null)
                    {
                        if (!(part is string key) || key.Length > ElementPath.MaxLength || !(PartKey.IsMatch(key) || ElementPath.IsValid(key)))
                        {
                            error = "invalid part";
                            return false;
                        }

                        message.Part = key;
                    }
                    else if (partRequired)
                    {
                        error = "invalid part";
                        return false;
                    }

                    if (type != "history")
                    {
                        if (!(data.TryGetValue("hash", out var hash) && hash is string h && CommitHash.IsMatch(h)))
                        {
                            error = "invalid hash";
                            return false;
                        }

                        message.Hash = h;
                        if (type == "openCommit" && h == "WORKING")
                        {
                            error = "invalid hash";
                            return false;
                        }
                    }

                    break;

                case "flowPath":
                    // A chain of methods from Impact (top caller first) and how each is reached from the one before.
                    if (!(data.TryGetValue("ids", out var rawPath) && rawPath is object[] pathList) || pathList.Length == 0 || pathList.Length > MaxPathLength ||
                        !pathList.All(x => x is string s && ElementPath.TryParse(s, out var p) && p.IsMethod))
                    {
                        error = "invalid ids";
                        return false;
                    }

                    message.Ids = pathList.Cast<string>().ToList();
                    if (data.TryGetValue("links", out var rawLinks) && rawLinks != null)
                    {
                        if (!(rawLinks is object[] linkList) || linkList.Length > pathList.Length - 1 || !linkList.All(x => x is string s && LinkName.IsMatch(s)))
                        {
                            error = "invalid links";
                            return false;
                        }

                        message.Links = linkList.Cast<string>().ToList();
                    }

                    break;

                case "impact":
                    // Target: a method, a field (/Tables/T/Fields/F), an enum value (/Enums/E/EnumValues/V) or an element.
                    if (!ReadId(data, message, ref error))
                    {
                        return false;
                    }

                    break;

                case "search":
                    message.Query = data.TryGetValue("query", out var q) && q is string query && query.Length <= 200 ? query : null;
                    message.RequestId = ReadInt(data, "requestId", 0, int.MaxValue) ?? 0;
                    if (message.Query == null)
                    {
                        error = "invalid query";
                        return false;
                    }

                    break;

                case "log":
                    message.Text = data.TryGetValue("text", out var t) && t is string text ? new string(text.Take(500).ToArray()) : string.Empty;
                    break;

                case "traceChildren":
                case "traceDetail":
                case "traceCode":
                case "traceLocate":
                case "traceOpenSource":
                    {
                        var traceNode = ReadInt(data, "node", 0, int.MaxValue);
                        if (traceNode == null)
                        {
                            error = "invalid node";
                            return false;
                        }

                        message.TraceNode = traceNode.Value;
                        message.TraceGroup = ReadInt(data, "group", 0, int.MaxValue) ?? 0;
                        message.Offset = ReadInt(data, "offset", 0, int.MaxValue) ?? 0;
                        message.Limit = ReadInt(data, "limit", 1, 1000) ?? 200;
                        message.RequestId = ReadInt(data, "requestId", 0, int.MaxValue) ?? 0;
                        break;
                    }

                case "traceSearch":
                    message.Query = data.TryGetValue("query", out var traceQuery) && traceQuery is string tq && tq.Length <= 200 ? tq : null;
                    message.RequestId = ReadInt(data, "requestId", 0, int.MaxValue) ?? 0;
                    if (message.Query == null)
                    {
                        error = "invalid query";
                        return false;
                    }

                    break;

                case "traceFilter":
                    {
                        if (!ReadIntList(data, "users", out var users) || !ReadIntList(data, "sessions", out var sessions) || !ReadIntList(data, "models", out var models))
                        {
                            error = "invalid filter";
                            return false;
                        }

                        message.Users = users;
                        message.Sessions = sessions;
                        message.Models = models;
                        message.ShowSql = !(data.TryGetValue("sql", out var sql) && sql is bool showSql && !showSql);
                        message.MinMilliseconds = (ReadInt(data, "minUs", 0, 600_000_000) ?? 0) / 1000.0;
                        break;
                    }

                case "traceReveal":
                    {
                        var user = ReadInt(data, "user", 0, 100_000);
                        if (user != null)
                        {
                            message.TraceUser = user.Value;
                            break;
                        }

                        var revealNode = ReadInt(data, "node", 1, int.MaxValue);
                        var slot = ReadInt(data, "slot", -10_000, 10_000);
                        if (revealNode == null || slot == null || slot == 0)
                        {
                            error = "invalid value";
                            return false;
                        }

                        message.TraceNode = revealNode.Value;
                        message.Slot = slot.Value;
                        break;
                    }

                case "traceRevealAll":
                    message.On = data.TryGetValue("on", out var on) && on is bool isOn && isOn;
                    break;
            }

            return true;
        }

        public static string Serialize(object payload) => new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 }.Serialize(payload);

        private static bool ReadId(Dictionary<string, object> data, BridgeMessage message, ref string error)
        {
            if (data.TryGetValue("id", out var value) && value is string id && ElementPath.IsValid(id))
            {
                message.Id = id;
                return true;
            }

            error = "invalid id";
            return false;
        }

        private static bool ReadDirection(Dictionary<string, object> data, BridgeMessage message, ref string error)
        {
            var dir = data.TryGetValue("dir", out var value) ? value as string : null;
            if (dir == "up" || dir == "down")
            {
                message.Direction = dir == "up" ? Core.Direction.Upstream : Core.Direction.Downstream;
                return true;
            }

            error = "invalid direction";
            return false;
        }

        private static int? ReadInt(Dictionary<string, object> data, string key, int min, int max)
        {
            if (!data.TryGetValue(key, out var value) || value == null)
            {
                return null;
            }

            try
            {
                var number = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
                if (double.IsNaN(number) || number < min || number > max)
                {
                    return null;
                }

                return (int)number;
            }
            catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is OverflowException)
            {
                return null;
            }
        }

        /// <summary>An optional list of at most 500 non-negative integers.</summary>
        private static bool ReadIntList(Dictionary<string, object> data, string key, out IReadOnlyList<int> list)
        {
            list = new int[0];
            if (!data.TryGetValue(key, out var value) || value == null)
            {
                return true;
            }

            if (!(value is object[] items) || items.Length > 500)
            {
                return false;
            }

            var result = new List<int>();
            foreach (var item in items)
            {
                if (!(item is int i) || i < 0)
                {
                    return false;
                }

                result.Add(i);
            }

            list = result;
            return true;
        }

        private static string ReadModelName(Dictionary<string, object> data, string key) =>
            data.TryGetValue(key, out var value) && value is string text && ModelName.IsMatch(text) ? text : null;

        private static string ReadName(Dictionary<string, object> data, string key) =>
            data.TryGetValue(key, out var value) && value is string text && text.Length <= 128 && text.All(c => char.IsLetterOrDigit(c) || c == '_' || c == ' ' || c == '.')
                ? text
                : null;
    }

    /// <summary>Converts analysis graphs to the JSON shape consumed by web/app.js.</summary>
    public static class GraphPayload
    {
        public static Dictionary<string, object> Create(string type, AnalysisGraph graph, string anchorId = null, string direction = null, string source = null)
        {
            return new Dictionary<string, object>
            {
                ["type"] = type,
                ["mode"] = graph.Mode,
                ["members"] = graph.Members,
                ["focus"] = graph.FocusId,
                ["anchor"] = anchorId,
                ["dir"] = direction,
                ["elapsedMs"] = graph.ElapsedMilliseconds,
                ["source"] = source,
                ["counters"] = graph.Counters,
                ["notices"] = graph.Notices.Select(n => new Dictionary<string, object> { ["level"] = n.Level.ToString().ToLowerInvariant(), ["text"] = n.Text }).ToList(),
                ["nodes"] = graph.Nodes.Select(Node).ToList(),
                ["edges"] = graph.Edges.Select(Edge).ToList(),
            };
        }

        public static string RelationName(Relation relation)
        {
            switch (relation)
            {
                case Relation.ChainOfCommand: return "coc";
                case Relation.EventHandler: return "handler";
                case Relation.OverriddenBy: return "overriddenBy";
                default: return char.ToLowerInvariant(relation.ToString()[0]) + relation.ToString().Substring(1);
            }
        }

        public static string EdgeKindName(EdgeKind kind)
        {
            switch (kind)
            {
                case EdgeKind.ChainOfCommand: return "coc";
                case EdgeKind.EventHandler: return "handler";
                case EdgeKind.Override: return "override";
                default: return "call";
            }
        }

        private static Dictionary<string, object> Node(GraphNode node)
        {
            var result = new Dictionary<string, object>
            {
                ["id"] = node.Id,
                ["label"] = node.Label,
                ["owner"] = node.Owner,
                ["kind"] = node.Kind,
                ["elementKind"] = node.ElementKind,
                ["module"] = node.Module,
                ["custom"] = node.IsCustom,
                ["rel"] = RelationName(node.Relation),
                ["col"] = node.Column,
                ["lane"] = node.Lane,
                ["parent"] = node.ParentId,
                ["dir"] = node.DiscoveredDirection == null ? null : (node.DiscoveredDirection == Direction.Upstream ? "up" : "down"),
                ["loadedUp"] = node.LoadedUpstream,
                ["loadedDown"] = node.LoadedDownstream,
                ["note"] = node.Note,
                ["category"] = node.Category,
                ["count"] = node.Count,
                ["collapsed"] = node.Collapsed,
                ["access"] = node.Access,
            };
            if (node.More != null)
            {
                result["more"] = new Dictionary<string, object>
                {
                    ["anchor"] = node.More.AnchorId,
                    ["dir"] = node.More.Direction == Direction.Upstream ? "up" : "down",
                    ["offset"] = node.More.Offset,
                    ["remaining"] = node.More.Remaining,
                };
            }

            return result;
        }

        private static Dictionary<string, object> Edge(GraphEdge edge) => new Dictionary<string, object>
        {
            ["id"] = edge.Id,
            ["source"] = edge.Source,
            ["target"] = edge.Target,
            ["kind"] = EdgeKindName(edge.Kind),
            ["conf"] = edge.Confidence.ToString().ToLowerInvariant(),
            ["label"] = edge.Label,
            ["refs"] = edge.References,
            ["line"] = edge.Line,
        };
    }
}
