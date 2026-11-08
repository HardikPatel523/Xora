using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xora.Core;

namespace Xora.Analysis
{
    /// <summary>
    /// Relations view: how a set of components (classes, tables, forms, entities, …) relate. Shows direct links between
    /// them and "in-between" elements that connect two or more of them. Built from the same element-level links as the
    /// Element Map (static references recorded at the last build).
    /// </summary>
    public sealed class RelationsService
    {
        public const int MaxComponents = 20;
        public const int DefaultMaxInBetween = 8;

        /// <summary>How a link reads from the dependent's side, per Element Map category, and how it is drawn.</summary>
        private static readonly Dictionary<string, (string Label, EdgeKind Kind)> Phrases = new Dictionary<string, (string, EdgeKind)>
        {
            // Upstream categories of A: the listed element X depends on A.
            ["derived"] = ("extends", EdgeKind.Override),
            ["implementers"] = ("implements", EdgeKind.Override),
            ["coc"] = ("CoC extension of", EdgeKind.ChainOfCommand),
            ["extensions"] = ("extension of", EdgeKind.ChainOfCommand),
            ["handlers"] = ("handles events of", EdgeKind.EventHandler),
            ["relationsFrom"] = ("relation to", EdgeKind.Call),
            ["forms"] = ("form uses", EdgeKind.Call),
            ["entities"] = ("entity uses", EdgeKind.Call),
            ["queries"] = ("query uses", EdgeKind.Call),
            ["menuItems"] = ("opens", EdgeKind.Call),
            ["code"] = ("uses", EdgeKind.Call),
            ["security"] = ("secures", EdgeKind.Call),
            ["metadata"] = ("references", EdgeKind.Call),

            // Downstream categories of A: A depends on the listed element X.
            ["base"] = ("extends", EdgeKind.Override),
            ["interfaces"] = ("implements", EdgeKind.Override),
            ["extends"] = ("extends", EdgeKind.ChainOfCommand),
            ["relationsTo"] = ("relation to", EdgeKind.Call),
            ["uses"] = ("uses", EdgeKind.Call),
            ["types"] = ("uses type", EdgeKind.Call),
            ["metadataOut"] = ("references", EdgeKind.Call),
        };

        /// <summary>Categories that can make an element an "in-between" connector (types, security and other metadata are too generic).</summary>
        private static readonly HashSet<string> InBetweenCategories = new HashSet<string>(StringComparer.Ordinal)
        {
            "derived", "implementers", "coc", "extensions", "handlers", "relationsFrom", "forms", "entities", "queries", "menuItems", "code",
            "base", "interfaces", "extends", "relationsTo", "uses",
        };

        /// <summary>Framework elements used by almost everything; as connectors they would only add noise.</summary>
        private static readonly HashSet<string> Generic = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "/Classes/Global", "/Classes/Info", "/Classes/Error", "/Classes/Box", "/Classes/Object", "/Classes/xGlobal", "/Tables/Common",
            "/Classes/FormRun", "/Classes/Args", "/Classes/Session", "/Classes/SysQuery", "/Classes/Query", "/Classes/QueryRun",
            "/Classes/QueryBuildDataSource", "/Classes/QueryBuildRange", "/Classes/DictTable", "/Classes/DictField", "/Classes/SysDictTable",
            "/Classes/SysDictField", "/Classes/List", "/Classes/ListEnumerator", "/Classes/Map", "/Classes/MapEnumerator", "/Classes/Set",
            "/Classes/SetEnumerator", "/Classes/Struct", "/Classes/Array", "/Classes/RecordInsertList", "/Classes/SysOperationController",
            "/Classes/RunBase", "/Classes/RunBaseBatch", "/Classes/FormDataSource", "/Classes/FormControl", "/Classes/SysTableLookup",
            "/Classes/Flight", "/Classes/SysCountryRegionCode",
        };

        /// <summary>Generic "uses" links; every other category is a specific relationship (relation, data source, extension, …).</summary>
        private static readonly HashSet<string> GenericCategories = new HashSet<string>(StringComparer.Ordinal) { "uses", "code" };

        private readonly ElementMapService elements;
        private readonly IXRefSource xref;
        private readonly IModuleClassifier classifier;

        public RelationsService(ElementMapService elements, IXRefSource xref, IModuleClassifier classifier)
        {
            this.elements = elements ?? throw new ArgumentNullException(nameof(elements));
            this.xref = xref ?? throw new ArgumentNullException(nameof(xref));
            this.classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
        }

        /// <summary>Builds the Relations graph for the given element or method paths (methods count as their element).</summary>
        public async Task<AnalysisGraph> BuildAsync(IReadOnlyCollection<string> paths, MethodMapOptions options, CancellationToken cancellationToken,
            int maxInBetween = DefaultMaxInBetween)
        {
            options = (options ?? new MethodMapOptions()).Normalize();
            var watch = Stopwatch.StartNew();
            var ids = (paths ?? new string[0])
                .Where(p => ElementPath.TryParse(p, out _))
                .Select(p => ElementPath.Parse(p).ElementRootPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxComponents)
                .ToList();
            var graph = new AnalysisGraph { Mode = "relations", FocusId = ids.FirstOrDefault() };
            if (ids.Count == 0)
            {
                return graph;
            }

            var related = new RelatedElements[ids.Count];
            using (var gate = new SemaphoreSlim(3))
            {
                await Task.WhenAll(ids.Select(async (id, i) =>
                {
                    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        related[i] = await elements.GetRelatedAsync(id, options, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        gate.Release();
                    }
                })).ConfigureAwait(false);
            }

            var components = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < ids.Count; i++)
            {
                var element = ElementPath.Parse(ids[i]);
                graph.Nodes.Add(new GraphNode
                {
                    Id = element.Value,
                    Kind = "element",
                    Label = element.ElementName,
                    Owner = element.ElementKindDisplay,
                    ElementKind = element.ElementKind,
                    Module = related[i].Module,
                    IsCustom = related[i].Module != null && classifier.IsCustom(related[i].Module),
                    Relation = Relation.Focus,
                    Category = "component",
                    LoadedUpstream = true,
                    LoadedDownstream = true,
                });
                if (!related[i].Found)
                {
                    graph.Notices.Add(new Notice(NoticeLevel.Warning, $"{element.ElementName} ({element.ElementKindDisplay}) was not found in the cross-reference database."));
                }
            }

            var links = new Dictionary<(string Dependent, string Dependency), Link>();
            var connectors = new Dictionary<string, Connector>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < ids.Count; i++)
            {
                foreach (var category in related[i].ByCategory)
                {
                    var definition = ElementMapService.Categories.FirstOrDefault(c => c.Key == category.Key);
                    if (definition == null || !Phrases.ContainsKey(category.Key))
                    {
                        continue;
                    }

                    var upstream = definition.Direction == Direction.Upstream;
                    foreach (var item in category.Value)
                    {
                        if (components.Contains(item.Id))
                        {
                            AddLink(links, upstream ? item.Id : ids[i], upstream ? ids[i] : item.Id, category.Key, item.References);
                        }
                        else if (InBetweenCategories.Contains(category.Key) && !Generic.Contains(item.Id))
                        {
                            if (!connectors.TryGetValue(item.Id, out var connector))
                            {
                                connectors[item.Id] = connector = new Connector { Id = item.Id, Module = item.Module, IsCustom = item.IsCustom };
                            }

                            connector.Links.Add((ids[i], upstream, category.Key, item.References));
                        }
                    }
                }
            }

            var direct = links.Count;
            // Strongest connectors first: more components, then more specific links (relations, data sources, extensions,
            // CoC, handlers, inheritance) rather than plain "uses", then more references; custom code only breaks ties.
            var candidates = connectors.Values
                .Select(c => new
                {
                    Connector = c,
                    Components = c.Links.Select(l => l.Component).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                    Specific = c.Links.Where(l => !GenericCategories.Contains(l.Category)).Select(l => l.Component).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                })
                .Where(x => x.Components >= 2)
                .OrderByDescending(x => x.Components)
                .ThenByDescending(x => x.Specific)
                .ThenByDescending(x => x.Connector.Links.Sum(l => l.References))
                .ThenBy(x => x.Connector.IsCustom ? 0 : 1)
                .ThenBy(x => x.Connector.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var candidate in candidates.Take(Math.Max(0, maxInBetween)))
            {
                var path = ElementPath.Parse(candidate.Connector.Id);
                graph.Nodes.Add(new GraphNode
                {
                    Id = path.Value,
                    Kind = "element",
                    Label = path.ElementName,
                    Owner = path.ElementKindDisplay,
                    ElementKind = path.ElementKind,
                    Module = candidate.Connector.Module,
                    IsCustom = candidate.Connector.IsCustom,
                    Relation = Relation.InBetween,
                    Category = "inBetween",
                    Count = candidate.Components,
                    Note = $"Connects {candidate.Components} of the entered components.",
                    LoadedUpstream = true,
                    LoadedDownstream = true,
                });
                foreach (var link in candidate.Connector.Links)
                {
                    AddLink(links, link.Upstream ? path.Value : link.Component, link.Upstream ? link.Component : path.Value, link.Category, link.References);
                }
            }

            foreach (var pair in links)
            {
                var link = pair.Value;
                if (link.Labels.Count > 1)
                {
                    link.Labels.Remove("uses"); // a specific label (form uses, relation to, extends, …) says more
                }

                graph.Edges.Add(new GraphEdge
                {
                    Id = GraphEdge.MakeId(pair.Key.Dependent, pair.Key.Dependency, link.Kind),
                    Source = pair.Key.Dependent,
                    Target = pair.Key.Dependency,
                    Kind = link.Kind,
                    Confidence = link.Derived ? Confidence.Derived : Confidence.Definite,
                    References = link.References,
                    Label = string.Join(" · ", link.Labels) + (link.References > 1 ? " ×" + link.References : string.Empty),
                });
            }

            graph.Counters["components"] = ids.Count;
            graph.Counters["direct"] = direct;
            graph.Counters["inBetween"] = Math.Min(candidates.Count, Math.Max(0, maxInBetween));
            graph.Counters["inBetweenTotal"] = candidates.Count;
            if (candidates.Count > maxInBetween)
            {
                graph.Notices.Add(new Notice(NoticeLevel.Info, $"Showing the {maxInBetween} strongest of {candidates.Count} in-between components."));
            }

            if (ids.Count > 1 && direct == 0 && candidates.Count == 0)
            {
                graph.Notices.Add(new Notice(NoticeLevel.Info, "No direct or one-step relations are recorded between these components."));
            }

            graph.ElapsedMilliseconds = watch.ElapsedMilliseconds;
            return graph;
        }

        /// <summary>The individual references behind a link: from the dependent element (or its members) to the other element.</summary>
        public Task<IReadOnlyList<XRefReference>> GetReferencesAsync(string dependentPath, string dependencyPath, int maxResults, CancellationToken cancellationToken)
        {
            var dependent = ElementPath.Parse(ElementPath.Parse(dependentPath).ElementRootPath);
            var dependency = ElementPath.Parse(ElementPath.Parse(dependencyPath).ElementRootPath);
            return xref.GetReferencesBetweenAsync(ElementKinds.XRefNamesFor(dependent), ElementKinds.XRefNamesFor(dependency), maxResults, cancellationToken);
        }

        private static void AddLink(Dictionary<(string, string), Link> links, string dependent, string dependency, string category, int references)
        {
            if (string.Equals(dependent, dependency, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var phrase = Phrases[category];
            var key = (dependent, dependency);
            if (!links.TryGetValue(key, out var link))
            {
                links[key] = link = new Link { Kind = phrase.Kind };
            }

            // A specific relationship (extends, CoC, handler, relation) wins over a generic "uses" for colour and order.
            if (link.Kind == EdgeKind.Call && phrase.Kind != EdgeKind.Call)
            {
                link.Kind = phrase.Kind;
            }

            if (!link.Labels.Contains(phrase.Label))
            {
                if (phrase.Kind != EdgeKind.Call || phrase.Label == "relation to")
                {
                    link.Labels.Insert(0, phrase.Label);
                }
                else
                {
                    link.Labels.Add(phrase.Label);
                }
            }

            link.References = Math.Max(link.References, references);
            link.Derived |= category == "coc" || category == "handlers";
        }

        private sealed class Link
        {
            public EdgeKind Kind { get; set; }

            public List<string> Labels { get; } = new List<string>();

            public int References { get; set; }

            public bool Derived { get; set; }
        }

        private sealed class Connector
        {
            public string Id { get; set; }

            public string Module { get; set; }

            public bool IsCustom { get; set; }

            public List<(string Component, bool Upstream, string Category, int References)> Links { get; } = new List<(string, bool, string, int)>();
        }
    }
}
