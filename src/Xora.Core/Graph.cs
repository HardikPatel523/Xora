using System.Collections.Generic;

namespace Xora.Core
{
    /// <summary>How a node relates to the node it was discovered from.</summary>
    public enum Relation
    {
        Focus,
        Caller,
        Callee,
        ChainOfCommand,
        EventHandler,
        OverriddenBy,
        Overrides,
        More,

        /// <summary>Relations view: an element that connects two or more of the entered components.</summary>
        InBetween,
    }

    /// <summary>Kind of a drawn relationship. Edges always point from the referencing method to the referenced one.</summary>
    public enum EdgeKind
    {
        Call,
        ChainOfCommand,
        EventHandler,
        Override,
    }

    /// <summary>How certain the relationship is. Xora never presents static references as guaranteed runtime behavior.</summary>
    public enum Confidence
    {
        /// <summary>Recorded by the compiler in the cross-reference database at the last build.</summary>
        Definite,

        /// <summary>Derived from recorded facts (e.g. attribute + reference on the same source line).</summary>
        Derived,

        /// <summary>A heuristic interpretation; may be wrong.</summary>
        Heuristic,
    }

    public enum Direction
    {
        Upstream,
        Downstream,
    }

    public enum NoticeLevel
    {
        Info,
        Warning,
        Error,
    }

    /// <summary>A node in an analysis graph. The contract is shared by Method Map and future modules.</summary>
    public sealed class GraphNode
    {
        public string Id { get; set; }

        /// <summary>Primary label (method name).</summary>
        public string Label { get; set; }

        /// <summary>Secondary label (owning element, e.g. class name).</summary>
        public string Owner { get; set; }

        /// <summary><c>method</c>, <c>element</c> or <c>more</c>.</summary>
        public string Kind { get; set; } = "method";

        public string ElementKind { get; set; }

        /// <summary>Package (module) that owns the element, as recorded in the cross-reference database.</summary>
        public string Module { get; set; }

        public bool IsCustom { get; set; }

        public Relation Relation { get; set; }

        /// <summary>Signed column relative to the focus: negative = upstream, positive = downstream.</summary>
        public int Column { get; set; }

        /// <summary>True for nodes stacked under the focus (CoC wrappers, handlers, overrides).</summary>
        public bool Lane { get; set; }

        /// <summary>The node this one was discovered from (null for the focus).</summary>
        public string ParentId { get; set; }

        public Direction? DiscoveredDirection { get; set; }

        public bool LoadedUpstream { get; set; }

        public bool LoadedDownstream { get; set; }

        /// <summary>For <c>more</c> nodes: paging information.</summary>
        public MorePage More { get; set; }

        /// <summary>Short human explanation, e.g. why something is a CoC wrapper.</summary>
        public string Note { get; set; }

        /// <summary>Element Map: category key of a category node or of the category an element was listed in.</summary>
        public string Category { get; set; }

        /// <summary>Number of references represented by the node (element nodes) or items in the category.</summary>
        public int Count { get; set; }

        /// <summary>True for category nodes that start collapsed.</summary>
        public bool Collapsed { get; set; }

        /// <summary>
        /// Method nodes: the access modifier written in the source (public, protected, private, internal), an empty string
        /// when the source has none (public by default), or null when the source was not found.
        /// </summary>
        public string Access { get; set; }
    }

    public sealed class MorePage
    {
        public string AnchorId { get; set; }

        public Direction Direction { get; set; }

        public int Offset { get; set; }

        public int Remaining { get; set; }
    }

    public sealed class GraphEdge
    {
        public string Id { get; set; }

        public string Source { get; set; }

        public string Target { get; set; }

        public EdgeKind Kind { get; set; }

        public Confidence Confidence { get; set; }

        /// <summary>Short edge label, e.g. <c>wraps</c>, <c>pre-handler</c>, <c>overrides</c>.</summary>
        public string Label { get; set; }

        /// <summary>Number of recorded references from source to target.</summary>
        public int References { get; set; }

        /// <summary>First source line (in the source element's X++ code) where the reference occurs.</summary>
        public int Line { get; set; }

        public static string MakeId(string source, string target, EdgeKind kind) => source + "→" + target + "#" + kind;
    }

    public sealed class Notice
    {
        public Notice(NoticeLevel level, string text)
        {
            Level = level;
            Text = text;
        }

        public NoticeLevel Level { get; }

        public string Text { get; }
    }

    /// <summary>A whole graph, or a fragment returned by an expansion.</summary>
    public sealed class AnalysisGraph
    {
        /// <summary><c>method</c> (Method Map) or <c>element</c> (Element Map).</summary>
        public string Mode { get; set; } = "method";

        public string FocusId { get; set; }

        /// <summary>Element Map: method paths of the focus element (for the details panel).</summary>
        public List<string> Members { get; } = new List<string>();

        public List<GraphNode> Nodes { get; } = new List<GraphNode>();

        public List<GraphEdge> Edges { get; } = new List<GraphEdge>();

        public List<Notice> Notices { get; } = new List<Notice>();

        public long ElapsedMilliseconds { get; set; }

        /// <summary>Free-form counters for the status line (e.g. callers, calls, hiddenTest).</summary>
        public Dictionary<string, int> Counters { get; } = new Dictionary<string, int>();
    }
}
