using System;
using System.Collections.Generic;
using System.Linq;
using Xora.Metadata;

namespace Xora.Analysis.Models
{
    /// <summary>A descriptor entry behind an edge: which model's descriptor says what.</summary>
    public sealed class EdgeEvidence
    {
        public string Model { get; set; }

        public string Package { get; set; }

        public string DescriptorFile { get; set; }

        /// <summary><c>ModuleReferences</c>, <c>ModelReferences</c> or <c>ModelModule</c>.</summary>
        public string Element { get; set; }

        public string Value { get; set; }
    }

    public sealed class DependencyNode
    {
        /// <summary><c>package:Name</c>, <c>model:Package/Model</c> or <c>missing:Name</c>.</summary>
        public string Id { get; set; }

        /// <summary><c>package</c>, <c>model</c> or <c>missing</c> (a referenced package that is not installed).</summary>
        public string Kind { get; set; }

        public string Name { get; set; }

        public string Package { get; set; }

        public string DisplayName { get; set; }

        public string Publisher { get; set; }

        public bool IsCustom { get; set; }

        public bool IsTest { get; set; }

        public int Layer { get; set; }

        /// <summary>Hops from the selected item (0 for the selection).</summary>
        public int Depth { get; set; }

        public string DescriptorFile { get; set; }

        public string Root { get; set; }

        public int ModelCount { get; set; }

        public bool InCycle { get; set; }

        public List<string> Flags { get; } = new List<string>();
    }

    public sealed class DependencyEdge
    {
        /// <summary>The dependent end (it references <see cref="Target"/>).</summary>
        public string Source { get; set; }

        public string Target { get; set; }

        /// <summary><c>references</c> (model → package, ModuleReferences), <c>references model</c> (ModelReferences),
        /// <c>depends on</c> (package → package, derived from its models' descriptors) or <c>contains</c> (package → model).</summary>
        public string Kind { get; set; }

        public bool InCycle { get; set; }

        public List<EdgeEvidence> Evidence { get; } = new List<EdgeEvidence>();
    }

    public sealed class DependencyGraphRequest
    {
        /// <summary>A node id (<c>package:X</c> or <c>model:P/M</c>).</summary>
        public string Selected { get; set; }

        /// <summary>True: what the selection depends on. False: what depends on it.</summary>
        public bool Dependencies { get; set; } = true;

        public bool Transitive { get; set; }

        public int MaxNodes { get; set; } = 120;

        public int MaxDepth { get; set; } = 30;
    }

    public sealed class DependencyGraph
    {
        public string Selected { get; set; }

        public bool Dependencies { get; set; }

        public bool Transitive { get; set; }

        public List<DependencyNode> Nodes { get; } = new List<DependencyNode>();

        public List<DependencyEdge> Edges { get; } = new List<DependencyEdge>();

        public bool Truncated { get; set; }

        /// <summary>Items reachable but not shown (bounded graph).</summary>
        public int Omitted { get; set; }

        public int DepthReached { get; set; }

        /// <summary>Transitive view: relationships between shown items that are not drawn (only the first path to each item is).</summary>
        public int HiddenEdges { get; set; }

        /// <summary>Package cycles that touch the shown nodes, as name chains.</summary>
        public List<string> Cycles { get; } = new List<string>();

        public List<string> Notices { get; } = new List<string>();
    }

    /// <summary>
    /// Model and package dependencies from the installed model descriptors (<c>Descriptor\*.xml</c>). Edges come only from
    /// descriptor evidence: a model's <c>ModuleReferences</c> (model → package), <c>ModelReferences</c> (model → model) and
    /// its package (<c>ModelModule</c> / folder). A package depends on another package when at least one of its models
    /// references it. Read-only: nothing here builds, synchronizes or deploys.
    /// </summary>
    public sealed class ModelDependencyService
    {
        private readonly ModelCatalog catalog;
        private readonly Dictionary<string, DependencyNode> nodes = new Dictionary<string, DependencyNode>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DependencyEdge> edges = new Dictionary<string, DependencyEdge>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<DependencyEdge>> outgoing = new Dictionary<string, List<DependencyEdge>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<DependencyEdge>> incoming = new Dictionary<string, List<DependencyEdge>>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> cyclicPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<List<string>> cycles = new List<List<string>>();

        public ModelDependencyService(ModelCatalog catalog)
        {
            this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            Build();
        }

        public static string PackageId(string package) => "package:" + package;

        public static string ModelId(string package, string model) => "model:" + package + "/" + model;

        public IReadOnlyCollection<DependencyNode> AllNodes => nodes.Values;

        /// <summary>Issues found while reading descriptors (unresolved and ambiguous references, shadowed packages, unreadable files).</summary>
        public List<string> Issues { get; } = new List<string>();

        public IReadOnlyList<List<string>> Cycles => cycles;

        public DependencyNode Node(string id) => id != null && nodes.TryGetValue(id, out var node) ? node : null;

        /// <summary>Resolves a user's choice (package or model name, or id) to a node id. Model names win over packages only when unique.</summary>
        public string Resolve(string nameOrId, out string problem)
        {
            problem = null;
            if (string.IsNullOrWhiteSpace(nameOrId))
            {
                problem = "Nothing selected.";
                return null;
            }

            if (nodes.ContainsKey(nameOrId))
            {
                return nodes[nameOrId].Id;
            }

            var models = catalog.FindModels(nameOrId);
            var package = catalog.Find(nameOrId);
            if (models.Count == 1)
            {
                return ModelId(models[0].Package, models[0].Name);
            }

            if (package != null)
            {
                return PackageId(package.Name);
            }

            if (models.Count > 1)
            {
                problem = $"Model name {nameOrId} is ambiguous: it exists in packages {string.Join(", ", models.Select(m => m.Package))}.";
                return ModelId(models[0].Package, models[0].Name);
            }

            problem = $"{nameOrId} is not an installed model or package.";
            return null;
        }

        private void Build()
        {
            foreach (var package in catalog.Packages)
            {
                var packageNode = AddNode(new DependencyNode
                {
                    Id = PackageId(package.Name),
                    Kind = "package",
                    Name = package.Name,
                    Package = package.Name,
                    IsCustom = !package.IsMicrosoft,
                    IsTest = package.IsTest,
                    Root = package.Root,
                    ModelCount = package.Models.Count,
                    Publisher = string.Join(", ", package.Models.Select(m => m.Publisher).Where(p => !string.IsNullOrEmpty(p)).Distinct()),
                });
                if (package.Models.Count == 0)
                {
                    packageNode.Flags.Add("No readable model descriptor.");
                }

                foreach (var model in package.Models)
                {
                    var modelNode = AddNode(new DependencyNode
                    {
                        Id = ModelId(package.Name, model.Name),
                        Kind = "model",
                        Name = model.Name,
                        Package = package.Name,
                        DisplayName = model.DisplayName,
                        Publisher = model.Publisher,
                        IsCustom = !model.IsMicrosoft,
                        IsTest = package.IsTest,
                        Layer = model.Layer,
                        DescriptorFile = model.DescriptorFile,
                        Root = package.Root,
                    });
                    if (model.ModelModule != null && !string.Equals(model.ModelModule, package.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        modelNode.Flags.Add($"Descriptor says ModelModule {model.ModelModule}, but it is in package folder {package.Name}.");
                    }

                    var contains = AddEdge(packageNode.Id, modelNode.Id, "contains");
                    contains.Evidence.Add(new EdgeEvidence { Model = model.Name, Package = package.Name, DescriptorFile = model.DescriptorFile, Element = "ModelModule", Value = model.ModelModule ?? package.Name });
                }
            }

            foreach (var package in catalog.Packages)
            {
                foreach (var model in package.Models)
                {
                    var modelId = ModelId(package.Name, model.Name);
                    foreach (var reference in model.ModuleReferences.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        var target = catalog.Find(reference);
                        var targetId = target != null ? PackageId(target.Name) : MissingNode(reference, modelId).Id;
                        var evidence = new EdgeEvidence { Model = model.Name, Package = package.Name, DescriptorFile = model.DescriptorFile, Element = "ModuleReferences", Value = reference };
                        AddEdge(modelId, targetId, "references").Evidence.Add(evidence);
                        if (target != null && !string.Equals(target.Name, package.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            AddEdge(PackageId(package.Name), targetId, "depends on").Evidence.Add(evidence);
                        }
                    }

                    foreach (var reference in model.ModelReferences.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        var candidates = catalog.FindModels(reference);
                        var evidence = new EdgeEvidence { Model = model.Name, Package = package.Name, DescriptorFile = model.DescriptorFile, Element = "ModelReferences", Value = reference };
                        if (candidates.Count == 0)
                        {
                            AddEdge(modelId, MissingNode(reference, modelId, model: true).Id, "references model").Evidence.Add(evidence);
                            continue;
                        }

                        if (candidates.Count > 1)
                        {
                            Issues.Add($"{model.Name}: ModelReferences {reference} is ambiguous ({string.Join(", ", candidates.Select(c => c.Package + "/" + c.Name))}); every candidate is shown.");
                            Node(modelId)?.Flags.Add($"Ambiguous model reference {reference}.");
                        }

                        foreach (var candidate in candidates)
                        {
                            AddEdge(modelId, ModelId(candidate.Package, candidate.Name), "references model").Evidence.Add(evidence);
                        }
                    }
                }
            }

            foreach (var group in catalog.Models.GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            {
                Issues.Add($"Model name {group.Key} exists in {group.Count()} packages ({string.Join(", ", group.Select(m => m.Package))}).");
                foreach (var model in group)
                {
                    Node(ModelId(model.Package, model.Name))?.Flags.Add($"Ambiguous name: model {group.Key} also exists in {string.Join(", ", group.Where(m => m != model).Select(m => m.Package))}.");
                }
            }

            foreach (var shadowed in catalog.Shadowed)
            {
                Node(PackageId(shadowed.Name))?.Flags.Add($"Also installed in {shadowed.Root}; that copy is ignored.");
            }

            foreach (var issue in catalog.Issues.Where(i => i.Message.StartsWith("Unreadable", StringComparison.Ordinal)))
            {
                Issues.Add(issue.Message + " (" + issue.File + ")");
                if (issue.Package != null)
                {
                    Node(PackageId(issue.Package))?.Flags.Add("A model descriptor could not be read: " + System.IO.Path.GetFileName(issue.File));
                }
            }

            FindCycles();
        }

        private DependencyNode MissingNode(string name, string referencedBy, bool model = false)
        {
            var id = "missing:" + name;
            if (!nodes.TryGetValue(id, out var node))
            {
                node = AddNode(new DependencyNode { Id = id, Kind = "missing", Name = name, Package = model ? null : name });
                node.Flags.Add(model ? $"Referenced model {name} is not installed under the metadata folders." : $"Referenced package {name} is not installed under the metadata folders.");
                Issues.Add($"Unresolved reference: {name} (from {referencedBy.Substring(referencedBy.IndexOf(':') + 1)}).");
            }

            return node;
        }

        private DependencyNode AddNode(DependencyNode node)
        {
            nodes[node.Id] = node;
            return node;
        }

        private DependencyEdge AddEdge(string source, string target, string kind)
        {
            var key = source + "|" + target + "|" + kind;
            if (!edges.TryGetValue(key, out var edge))
            {
                edges[key] = edge = new DependencyEdge { Source = source, Target = target, Kind = kind };
                (outgoing.TryGetValue(source, out var o) ? o : outgoing[source] = new List<DependencyEdge>()).Add(edge);
                (incoming.TryGetValue(target, out var i) ? i : incoming[target] = new List<DependencyEdge>()).Add(edge);
            }

            return edge;
        }

        /// <summary>Strongly connected components of the package graph (Tarjan); components with more than one package are cycles.</summary>
        private void FindCycles()
        {
            var index = 0;
            var indexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var low = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<string>();
            var onStack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var packages = nodes.Values.Where(n => n.Kind == "package").Select(n => n.Id).ToList();

            IEnumerable<string> Next(string id) =>
                outgoing.TryGetValue(id, out var list) ? list.Where(e => e.Kind == "depends on").Select(e => e.Target) : Enumerable.Empty<string>();

            foreach (var start in packages)
            {
                if (indexes.ContainsKey(start))
                {
                    continue;
                }

                // Iterative Tarjan (the package graph can be deep).
                var work = new Stack<(string node, IEnumerator<string> next)>();
                indexes[start] = low[start] = index++;
                stack.Push(start);
                onStack.Add(start);
                work.Push((start, Next(start).GetEnumerator()));
                while (work.Count > 0)
                {
                    var (node, next) = work.Peek();
                    if (next.MoveNext())
                    {
                        var w = next.Current;
                        if (!indexes.ContainsKey(w))
                        {
                            indexes[w] = low[w] = index++;
                            stack.Push(w);
                            onStack.Add(w);
                            work.Push((w, Next(w).GetEnumerator()));
                        }
                        else if (onStack.Contains(w))
                        {
                            low[node] = Math.Min(low[node], indexes[w]);
                        }

                        continue;
                    }

                    work.Pop();
                    if (work.Count > 0)
                    {
                        var parent = work.Peek().node;
                        low[parent] = Math.Min(low[parent], low[node]);
                    }

                    if (low[node] == indexes[node])
                    {
                        var component = new List<string>();
                        string w;
                        do
                        {
                            w = stack.Pop();
                            onStack.Remove(w);
                            component.Add(w);
                        }
                        while (!string.Equals(w, node, StringComparison.OrdinalIgnoreCase));

                        if (component.Count > 1)
                        {
                            component.Reverse();
                            cycles.Add(component);
                            foreach (var id in component)
                            {
                                cyclicPackages.Add(id);
                                nodes[id].InCycle = true;
                            }
                        }
                    }
                }
            }

            foreach (var edge in edges.Values.Where(e => e.Kind == "depends on" && cyclicPackages.Contains(e.Source) && cyclicPackages.Contains(e.Target)))
            {
                edge.InCycle = SameComponent(edge.Source, edge.Target);
            }

            foreach (var cycle in cycles)
            {
                Issues.Add("Package cycle: " + string.Join(" → ", cycle.Select(c => c.Substring("package:".Length))) + " → " + cycle[0].Substring("package:".Length));
            }
        }

        private bool SameComponent(string a, string b) => cycles.Any(c => c.Contains(a, StringComparer.OrdinalIgnoreCase) && c.Contains(b, StringComparer.OrdinalIgnoreCase));

        /// <summary>
        /// The bounded graph around a model or package. Dependencies follow references (model → package → its models'
        /// references, transitively at package level); dependents follow them backwards (models referencing the package,
        /// then packages depending on those models' packages). Direct shows one hop.
        /// </summary>
        public DependencyGraph Query(DependencyGraphRequest request)
        {
            var graph = new DependencyGraph { Selected = request.Selected, Dependencies = request.Dependencies, Transitive = request.Transitive };
            var start = Node(request.Selected);
            if (start == null)
            {
                graph.Notices.Add("The selected model or package is not installed under the metadata folders.");
                return graph;
            }

            var shown = new Dictionary<string, DependencyNode>(StringComparer.OrdinalIgnoreCase);
            var shownEdges = new HashSet<DependencyEdge>();
            var maxDepth = request.Transitive ? Math.Max(1, request.MaxDepth) : 1;
            var frontier = new Queue<(string id, int depth)>();
            var reachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            bool Show(string id, int depth)
            {
                if (shown.ContainsKey(id))
                {
                    return true;
                }

                reachable.Add(id);
                if (shown.Count >= request.MaxNodes)
                {
                    graph.Truncated = true;
                    return false;
                }

                var node = Clone(nodes[id]);
                node.Depth = depth;
                shown[id] = node;
                graph.DepthReached = Math.Max(graph.DepthReached, depth);
                return true;
            }

            Show(start.Id, 0);

            // The selection's context: a model shows its package; a package shows its models (they carry the references).
            if (start.Kind == "model")
            {
                var package = PackageId(start.Package);
                if (Show(package, 0))
                {
                    shownEdges.UnionWith(Edges(package, outgoingSide: true).Where(e => e.Kind == "contains" && e.Target.Equals(start.Id, StringComparison.OrdinalIgnoreCase)));
                }
            }

            frontier.Enqueue((start.Id, 0));
            var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (frontier.Count > 0)
            {
                var (id, depth) = frontier.Dequeue();
                if (!expanded.Add(id) || depth >= maxDepth)
                {
                    continue;
                }

                foreach (var (edge, other, viaContainment) in Step(id, request.Dependencies, isStart: depth == 0))
                {
                    var nextDepth = viaContainment ? depth : depth + 1;
                    var isNew = !shown.ContainsKey(other);
                    if (!Show(other, nextDepth))
                    {
                        continue;
                    }

                    // Transitive: draw the first path to each item (and every cycle edge) so a large graph stays readable.
                    if (!isNew && request.Transitive && !edge.InCycle)
                    {
                        if (!shownEdges.Contains(edge))
                        {
                            graph.HiddenEdges++;
                        }

                        continue;
                    }

                    shownEdges.Add(edge);
                    if (viaContainment || request.Transitive)
                    {
                        frontier.Enqueue((other, nextDepth));
                    }
                }
            }

            graph.Omitted = reachable.Count(r => !shown.ContainsKey(r));
            graph.Nodes.AddRange(shown.Values.OrderBy(n => n.Depth).ThenBy(n => n.Kind == "package" ? 0 : 1).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase));
            foreach (var edge in edges.Values)
            {
                // Cycle edges between shown packages are always drawn, also when the traversal did not walk them.
                if ((shownEdges.Contains(edge) || (edge.InCycle && edge.Kind == "depends on")) && shown.ContainsKey(edge.Source) && shown.ContainsKey(edge.Target))
                {
                    graph.Edges.Add(edge);
                }
            }

            if (graph.HiddenEdges > 0)
            {
                graph.Notices.Add($"Transitive view: only the first path to each item is drawn; {graph.HiddenEdges} more dependency line(s) between these items are hidden. Use Center on this for an item's own relationships.");
            }

            foreach (var cycle in cycles.Where(c => c.Any(shown.ContainsKey)))
            {
                graph.Cycles.Add(string.Join(" → ", cycle.Select(c => c.Substring("package:".Length))) + " → " + cycle[0].Substring("package:".Length));
            }

            if (graph.Truncated)
            {
                graph.Notices.Add($"Showing {shown.Count} items; {graph.Omitted} more are reachable. Use Direct, or select a narrower item.");
            }

            var missing = graph.Nodes.Count(n => n.Kind == "missing");
            if (missing > 0)
            {
                graph.Notices.Add($"{missing} referenced package(s)/model(s) are not installed under the metadata folders.");
            }

            return graph;
        }

        private IEnumerable<DependencyEdge> Edges(string id, bool outgoingSide) =>
            (outgoingSide ? outgoing : incoming).TryGetValue(id, out var list) ? list : Enumerable.Empty<DependencyEdge>();

        /// <summary>One traversal step from a node: (edge, other end, true when the step only moves between a package and its models).</summary>
        private IEnumerable<(DependencyEdge edge, string other, bool containment)> Step(string id, bool dependencies, bool isStart)
        {
            var node = nodes[id];
            if (dependencies)
            {
                if (node.Kind == "model")
                {
                    foreach (var e in Edges(id, true).Where(e => e.Kind == "references" || e.Kind == "references model"))
                    {
                        yield return (e, e.Target, false);
                    }
                }
                else if (node.Kind == "package")
                {
                    if (isStart)
                    {
                        // The selected package: show its models and what each references.
                        foreach (var e in Edges(id, true).Where(e => e.Kind == "contains"))
                        {
                            yield return (e, e.Target, true);
                        }
                    }
                    else
                    {
                        foreach (var e in Edges(id, true).Where(e => e.Kind == "depends on"))
                        {
                            yield return (e, e.Target, false);
                        }
                    }
                }
            }
            else
            {
                if (node.Kind == "model")
                {
                    if (isStart)
                    {
                        // Dependents of a model are the models that reference its package (or the model itself).
                        foreach (var e in Edges(id, false).Where(e => e.Kind == "references model"))
                        {
                            yield return (e, e.Source, false);
                        }

                        foreach (var e in Edges(PackageId(node.Package), false).Where(e => e.Kind == "references" && !e.Source.StartsWith("model:" + node.Package + "/", StringComparison.OrdinalIgnoreCase)))
                        {
                            yield return (e, e.Source, false);
                        }
                    }
                    else
                    {
                        // A dependent model brings its package into the picture; dependents continue at package level.
                        foreach (var e in Edges(PackageId(node.Package), true).Where(e => e.Kind == "contains" && e.Target.Equals(id, StringComparison.OrdinalIgnoreCase)))
                        {
                            yield return (e, e.Source, true);
                        }
                    }
                }
                else if (node.Kind == "package")
                {
                    if (isStart)
                    {
                        foreach (var e in Edges(id, false).Where(e => e.Kind == "references" && !e.Source.StartsWith("model:" + node.Name + "/", StringComparison.OrdinalIgnoreCase)))
                        {
                            yield return (e, e.Source, false);
                        }
                    }
                    else
                    {
                        foreach (var e in Edges(id, false).Where(e => e.Kind == "depends on"))
                        {
                            yield return (e, e.Source, false);
                        }
                    }
                }
            }
        }

        private static DependencyNode Clone(DependencyNode node)
        {
            var copy = new DependencyNode
            {
                Id = node.Id,
                Kind = node.Kind,
                Name = node.Name,
                Package = node.Package,
                DisplayName = node.DisplayName,
                Publisher = node.Publisher,
                IsCustom = node.IsCustom,
                IsTest = node.IsTest,
                Layer = node.Layer,
                DescriptorFile = node.DescriptorFile,
                Root = node.Root,
                ModelCount = node.ModelCount,
                InCycle = node.InCycle,
            };
            copy.Flags.AddRange(node.Flags);
            return copy;
        }
    }
}
