using System;
using System.Collections.Generic;
using Xora.Core;

namespace Xora.Analysis
{
    /// <summary>
    /// D365-specific interpretation of a MethodCall reference: event handler, Chain of Command or override.
    /// Built from three batched queries per expansion (see <see cref="MethodMapService"/>).
    /// </summary>
    internal sealed class Classification
    {
        /// <summary>(sourceId, targetId) → handler attribute path.</summary>
        public Dictionary<(int, int), string> Handlers { get; } = new Dictionary<(int, int), string>();

        /// <summary>(overridingId, overriddenId).</summary>
        public HashSet<(int, int)> Overrides { get; } = new HashSet<(int, int)>();

        /// <summary>"extensionClassPath|extendedElementPath".</summary>
        public HashSet<string> Extensions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public (EdgeKind kind, Relation relation, string label, Confidence confidence, string note) Classify(
            int sourceId, int targetId, ElementPath source, ElementPath target, bool upstream)
        {
            if (Overrides.Contains((sourceId, targetId)))
            {
                return (EdgeKind.Override, upstream ? Relation.OverriddenBy : Relation.Overrides, "overrides", Confidence.Definite,
                    upstream ? "Overrides this method in a derived class (recorded MethodOverride)." : "Base method overridden here (recorded MethodOverride).");
            }

            if (Handlers.TryGetValue((sourceId, targetId), out var attribute))
            {
                return (EdgeKind.EventHandler, upstream ? Relation.EventHandler : Relation.Callee, MethodMapService.HandlerLabel(attribute), Confidence.Derived,
                    "Event handler relationship derived from an attribute and a reference on the same source line.");
            }

            if (IsChainOfCommand(source, target))
            {
                return (EdgeKind.ChainOfCommand, upstream ? Relation.ChainOfCommand : Relation.Callee, "wraps (CoC)", Confidence.Derived,
                    "Chain of Command: [ExtensionOf] class method with the same name; calls next.");
            }

            return (EdgeKind.Call, upstream ? Relation.Caller : Relation.Callee, null, Confidence.Definite, null);
        }

        private bool IsChainOfCommand(ElementPath source, ElementPath target)
        {
            if (!source.IsMethod || !target.IsMethod || !string.Equals(source.MethodName, target.MethodName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return Extensions.Contains(source.OwnerPath + "|" + target.OwnerPath) ||
                   Extensions.Contains(source.OwnerPath + "|" + target.ElementRootPath);
        }
    }

    /// <summary>De-duplicates nodes and edges (cycles, repeated references) and enforces the node limit.</summary>
    internal sealed class GraphBuilder
    {
        private readonly int maxNodes;
        private readonly Dictionary<string, GraphNode> nodes = new Dictionary<string, GraphNode>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> edges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public GraphBuilder(int maxNodes)
        {
            this.maxNodes = maxNodes;
        }

        public AnalysisGraph Graph { get; } = new AnalysisGraph();

        public bool LimitReached { get; private set; }

        public bool Contains(string id) => nodes.ContainsKey(id);

        public bool HasEdge(string source, string target, EdgeKind kind) => edges.Contains(GraphEdge.MakeId(source, target, kind));

        /// <summary>Adds a node or returns the existing one. Returns null when the node limit is reached.</summary>
        public GraphNode AddNode(GraphNode node, bool force = false)
        {
            if (nodes.TryGetValue(node.Id, out var existing))
            {
                return existing;
            }

            if (!force && nodes.Count >= maxNodes)
            {
                LimitReached = true;
                return null;
            }

            nodes[node.Id] = node;
            Graph.Nodes.Add(node);
            return node;
        }

        public void AddEdge(GraphEdge edge)
        {
            edge.Id = GraphEdge.MakeId(edge.Source, edge.Target, edge.Kind);
            if (edges.Add(edge.Id))
            {
                Graph.Edges.Add(edge);
            }
        }
    }
}
