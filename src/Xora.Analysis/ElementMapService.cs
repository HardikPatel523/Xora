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
    /// Element Map (Class Map generalised to tables, forms, entities, queries, …): what depends on an element and what it
    /// depends on, grouped into categories. Combines X++ references and metadata references from the cross-reference database.
    /// </summary>
    public sealed class ElementMapService
    {
        public const string CategoryRoot = "/Xora/Category/";

        public static readonly IReadOnlyList<CategoryDefinition> Categories = new[]
        {
            // Upstream — what depends on the element (left side).
            new CategoryDefinition("derived", "Derived classes", Direction.Upstream, Relation.OverriddenBy, EdgeKind.Override, false, "Classes that extend this class (recorded ClassExtended)."),
            new CategoryDefinition("implementers", "Implemented by", Direction.Upstream, Relation.OverriddenBy, EdgeKind.Override, false, "Classes that implement this interface."),
            new CategoryDefinition("coc", "CoC extensions", Direction.Upstream, Relation.ChainOfCommand, EdgeKind.ChainOfCommand, false, "[ExtensionOf] classes (Chain of Command) for this element."),
            new CategoryDefinition("extensions", "Extensions", Direction.Upstream, Relation.ChainOfCommand, EdgeKind.ChainOfCommand, false, "Metadata extensions (table, form, enum, … extensions)."),
            new CategoryDefinition("handlers", "Event handlers", Direction.Upstream, Relation.EventHandler, EdgeKind.EventHandler, false, "Classes with event-handler methods subscribed to this element or its members."),
            new CategoryDefinition("relationsFrom", "Related from", Direction.Upstream, Relation.Caller, EdgeKind.Call, false, "Tables with a relation to this table."),
            new CategoryDefinition("forms", "Forms", Direction.Upstream, Relation.Caller, EdgeKind.Call, false, "Forms and form extensions that use this element in metadata (e.g. as a data source)."),
            new CategoryDefinition("entities", "Data entities", Direction.Upstream, Relation.Caller, EdgeKind.Call, false, "Data entities that use this element."),
            new CategoryDefinition("queries", "Queries & views", Direction.Upstream, Relation.Caller, EdgeKind.Call, false, "Queries and views that use this element."),
            new CategoryDefinition("menuItems", "Menu items & menus", Direction.Upstream, Relation.Caller, EdgeKind.Call, false, "Menu items and menus that point to this element."),
            new CategoryDefinition("code", "Referenced in code", Direction.Upstream, Relation.Caller, EdgeKind.Call, false, "Elements whose X++ code references this element."),
            new CategoryDefinition("security", "Security", Direction.Upstream, Relation.Caller, EdgeKind.Call, true, "Privileges, duties, roles and policies that reference this element."),
            new CategoryDefinition("metadata", "Other metadata", Direction.Upstream, Relation.Caller, EdgeKind.Call, true, "Other metadata that references this element."),

            // Downstream — what the element depends on (right side).
            new CategoryDefinition("base", "Base class", Direction.Downstream, Relation.Overrides, EdgeKind.Override, false, "The class this class extends."),
            new CategoryDefinition("interfaces", "Implements", Direction.Downstream, Relation.Overrides, EdgeKind.Override, false, "Interfaces implemented by this class."),
            new CategoryDefinition("extends", "Extends", Direction.Downstream, Relation.ChainOfCommand, EdgeKind.ChainOfCommand, false, "The element this extension or [ExtensionOf] class extends."),
            new CategoryDefinition("relationsTo", "Relations", Direction.Downstream, Relation.Callee, EdgeKind.Call, false, "Tables this table relates to."),
            new CategoryDefinition("uses", "Uses", Direction.Downstream, Relation.Callee, EdgeKind.Call, false, "Elements referenced by this element's code or metadata."),
            new CategoryDefinition("types", "Data types", Direction.Downstream, Relation.Callee, EdgeKind.Call, true, "EDTs and enums used by this element."),
            new CategoryDefinition("metadataOut", "Configuration & security", Direction.Downstream, Relation.Callee, EdgeKind.Call, true, "Configuration keys, license codes and security objects referenced by this element."),
        };

        private readonly IXRefSource xref;
        private readonly IModuleClassifier classifier;
        private readonly object cacheGate = new object();
        private string cachedFocus;
        private Dictionary<string, List<Item>> cachedItems;

        public ElementMapService(IXRefSource xref, IModuleClassifier classifier)
        {
            this.xref = xref ?? throw new ArgumentNullException(nameof(xref));
            this.classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
        }

        public static string CategoryId(string key) => CategoryRoot + key;

        public static int InitialPerCategory(MethodMapOptions options) => Math.Max(3, options.MaxChildrenPerNode / 3);

        public static bool IsCategoryId(string id) => id != null && id.StartsWith(CategoryRoot, StringComparison.Ordinal);

        public async Task<AnalysisGraph> BuildAsync(string elementPath, MethodMapOptions options, CancellationToken cancellationToken)
        {
            options = (options ?? new MethodMapOptions()).Normalize();
            var watch = Stopwatch.StartNew();
            var element = ElementPath.Parse(ElementPath.Parse(elementPath).ElementRootPath);
            var graph = new AnalysisGraph { Mode = "element", FocusId = element.Value };
            var modules = (await xref.GetModulesAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(m => m.Id, m => m.Name);

            var names = ElementKinds.XRefNamesFor(element);
            var resolved = await xref.ResolveAsync(names, cancellationToken).ConfigureAwait(false);
            var focusModule = resolved.Values.Select(n => n.Module).FirstOrDefault(m => m != null);
            graph.Nodes.Add(new GraphNode
            {
                Id = element.Value,
                Kind = "element",
                Label = element.ElementName,
                Owner = element.ElementKindDisplay,
                ElementKind = element.ElementKind,
                Module = focusModule,
                IsCustom = focusModule != null && classifier.IsCustom(focusModule),
                Relation = Relation.Focus,
                LoadedUpstream = true,
                LoadedDownstream = true,
            });

            if (resolved.Count == 0)
            {
                graph.Notices.Add(new Notice(NoticeLevel.Warning, $"{element.ElementName} ({element.ElementKindDisplay}) was not found in the cross-reference database."));
                graph.ElapsedMilliseconds = watch.ElapsedMilliseconds;
                return graph;
            }

            var items = await CollectAsync(element, resolved.Keys.ToList(), modules, options, cancellationToken).ConfigureAwait(false);
            lock (cacheGate)
            {
                cachedFocus = element.Value;
                cachedItems = items;
            }

            foreach (var definition in Categories)
            {
                if (!items.TryGetValue(definition.Key, out var list) || list.Count == 0)
                {
                    continue;
                }

                var upstream = definition.Direction == Direction.Upstream;
                var categoryId = CategoryId(definition.Key);
                graph.Nodes.Add(new GraphNode
                {
                    Id = categoryId,
                    Kind = "category",
                    Label = definition.Title,
                    Owner = list.Count.ToString(),
                    Count = list.Count,
                    Category = definition.Key,
                    Relation = definition.Relation,
                    Column = upstream ? -1 : 1,
                    ParentId = element.Value,
                    DiscoveredDirection = definition.Direction,
                    Collapsed = definition.Collapsed,
                    LoadedUpstream = true,
                    LoadedDownstream = true,
                    Note = definition.Description,
                });
                AddEdge(graph, upstream ? categoryId : element.Value, upstream ? element.Value : categoryId, definition, 0);

                // A map opens with a short list per group (custom code first); "+N more" pages in full pages.
                AddItems(graph, definition, list, 0, InitialPerCategory(options));
                graph.Counters[definition.Key] = list.Count;
            }

            if (ElementKinds.ByKind(element.ElementKind)?.HasCode == true)
            {
                graph.Members.AddRange(await xref.GetMethodPathsAsync(element.ElementRootPath, cancellationToken).ConfigureAwait(false));
                graph.Counters["methods"] = graph.Members.Count;
            }

            if (options.ExcludeTestModels)
            {
                graph.Notices.Add(new Notice(NoticeLevel.Info, "References from test models are hidden (Tools › Options › Xora)."));
            }

            graph.Counters["nodes"] = graph.Nodes.Count(n => n.Kind == "element");
            graph.ElapsedMilliseconds = watch.ElapsedMilliseconds;
            return graph;
        }

        /// <summary>
        /// Everything related to an element, by category key (the same lists the Element Map groups), without touching the
        /// Element Map's paging cache. Used by the Relations view.
        /// </summary>
        public async Task<RelatedElements> GetRelatedAsync(string elementPath, MethodMapOptions options, CancellationToken cancellationToken)
        {
            options = (options ?? new MethodMapOptions()).Normalize();
            var element = ElementPath.Parse(ElementPath.Parse(elementPath).ElementRootPath);
            var modules = (await xref.GetModulesAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(m => m.Id, m => m.Name);
            var resolved = await xref.ResolveAsync(ElementKinds.XRefNamesFor(element), cancellationToken).ConfigureAwait(false);
            var result = new RelatedElements { ElementId = element.Value, Module = resolved.Values.Select(n => n.Module).FirstOrDefault(m => m != null), Found = resolved.Count > 0 };
            if (!result.Found)
            {
                return result;
            }

            var items = await CollectAsync(element, resolved.Keys.ToList(), modules, options, cancellationToken).ConfigureAwait(false);
            result.ByCategory = items.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<RelatedElement>)pair.Value.Select(i => new RelatedElement { Id = i.Id, Module = i.Module, References = i.References, IsCustom = i.IsCustom }).ToList());
            return result;
        }

        /// <summary>Next page of a category of the current Element Map.</summary>
        public async Task<AnalysisGraph> PageAsync(string elementPath, string categoryId, int offset, MethodMapOptions options, CancellationToken cancellationToken)
        {
            options = (options ?? new MethodMapOptions()).Normalize();
            var watch = Stopwatch.StartNew();
            var element = ElementPath.Parse(ElementPath.Parse(elementPath).ElementRootPath);
            var key = categoryId.Substring(CategoryRoot.Length);
            var definition = Categories.FirstOrDefault(c => c.Key == key) ?? throw new ArgumentException("Unknown category " + key);

            Dictionary<string, List<Item>> items;
            lock (cacheGate)
            {
                items = cachedFocus == element.Value ? cachedItems : null;
            }

            if (items == null)
            {
                await BuildAsync(element.Value, options, cancellationToken).ConfigureAwait(false);
                lock (cacheGate)
                {
                    items = cachedItems;
                }
            }

            var graph = new AnalysisGraph { Mode = "element", FocusId = element.Value };
            if (items.TryGetValue(key, out var list))
            {
                AddItems(graph, definition, list, offset, options.MaxChildrenPerNode);
                graph.Counters["total"] = list.Count;
            }

            graph.ElapsedMilliseconds = watch.ElapsedMilliseconds;
            return graph;
        }

        private async Task<Dictionary<string, List<Item>>> CollectAsync(ElementPath element, IReadOnlyCollection<string> names, Dictionary<short, string> modules,
            MethodMapOptions options, CancellationToken cancellationToken)
        {
            var buckets = Categories.ToDictionary(c => c.Key, c => new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase));

            void Add(string category, string recordedPath, string module, int references)
            {
                var id = ElementKinds.ToElementId(recordedPath);
                if (id == null || string.Equals(id, element.Value, StringComparison.OrdinalIgnoreCase) || !buckets.TryGetValue(category, out var bucket))
                {
                    return;
                }

                if (options.ExcludeTestModels && module != null && classifier.IsTest(module))
                {
                    return;
                }

                if (bucket.TryGetValue(id, out var existing))
                {
                    existing.References += references;
                    existing.Module = existing.Module ?? module;
                }
                else
                {
                    bucket[id] = new Item { Id = id, Module = module, References = references };
                }
            }

            string Module(short id) => modules.TryGetValue(id, out var m) ? m : null;

            // The three heavy queries are independent; run them concurrently (separate read-only connections).
            var upstreamTask = xref.GetElementLinksAsync(names, Direction.Upstream, cancellationToken);
            var downstreamTask = xref.GetElementLinksAsync(names, Direction.Downstream, cancellationToken);
            var handlersTask = xref.GetElementHandlersAsync(element.ElementRootPath, MethodMapService.HandlerAttributePaths, cancellationToken);
            await Task.WhenAll(upstreamTask, downstreamTask, handlersTask).ConfigureAwait(false);

            foreach (var link in upstreamTask.Result)
            {
                Add(link.Category, link.OwnerPath, Module(link.ModuleId), link.References);
            }

            foreach (var link in downstreamTask.Result)
            {
                Add(link.Category, link.OwnerPath, Module(link.ModuleId), link.References);
            }

            // Chain of Command: [ExtensionOf] classes of this element, and what this [ExtensionOf] class extends.
            var cocOf = await xref.GetExtensionsAsync(new[] { element.ElementRootPath }, null, cancellationToken).ConfigureAwait(false);
            var cocResolved = await xref.ResolveAsync(cocOf.Select(e => e.ExtensionClassPath).ToList(), cancellationToken).ConfigureAwait(false);
            foreach (var extension in cocOf)
            {
                cocResolved.TryGetValue(extension.ExtensionClassPath, out var name);
                Add("coc", extension.ExtensionClassPath, name?.Module, 1);
            }

            if (element.ElementKind == "Class")
            {
                var extends = await xref.GetExtensionsAsync(null, new[] { element.ElementRootPath }, cancellationToken).ConfigureAwait(false);
                foreach (var extension in extends)
                {
                    Add("extends", extension.ExtendedElementPath, null, 1);
                }
            }

            // Metadata extensions: <MetaRoot>Extension/<Name>.<Suffix>
            var info = ElementKinds.ByCodeRoot(element.Root);
            foreach (var metaRoot in info?.MetaRoots ?? new string[0])
            {
                var found = await xref.GetNamesByPrefixAsync(metaRoot + "Extension/" + element.ElementName + ".", 200, cancellationToken).ConfigureAwait(false);
                foreach (var name in found)
                {
                    Add("extensions", name.Path, name.Module, 1);
                }
            }

            // An extension element extends its base element (CustTable.MyModel → CustTable).
            if (element.ElementKind.EndsWith("Extension", StringComparison.Ordinal) && element.ElementName.Contains("."))
            {
                var baseKind = ElementKinds.ByKind(element.ElementKind.Substring(0, element.ElementKind.Length - "Extension".Length));
                if (baseKind != null)
                {
                    Add("extends", "/" + baseKind.CodeRoot + "/" + element.ElementName.Substring(0, element.ElementName.IndexOf('.')), null, 1);
                }
            }

            // Event handlers subscribed to the element or its members.
            foreach (var handler in handlersTask.Result)
            {
                Add("handlers", handler.SourcePath, Module(handler.SourceModuleId), 1);
            }

            // An element listed with a specific relationship is not repeated as a generic reference.
            RemoveListed(buckets, "code", "derived", "implementers", "coc", "handlers");
            RemoveListed(buckets, "uses", "base", "interfaces", "extends", "relationsTo");
            RemoveListed(buckets, "metadata", "extensions", "relationsFrom");

            return buckets.ToDictionary(
                b => b.Key,
                b => b.Value.Values
                    .Select(i =>
                    {
                        i.IsCustom = i.Module != null && classifier.IsCustom(i.Module);
                        return i;
                    })
                    .OrderBy(i => i.IsCustom ? 0 : 1)
                    .ThenByDescending(i => i.References)
                    .ThenBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
                    .ToList());
        }

        private static void RemoveListed(Dictionary<string, Dictionary<string, Item>> buckets, string target, params string[] specific)
        {
            foreach (var key in specific)
            {
                foreach (var id in buckets[key].Keys)
                {
                    buckets[target].Remove(id);
                }
            }
        }

        private static void AddItems(AnalysisGraph graph, CategoryDefinition definition, List<Item> list, int offset, int pageSize)
        {
            var upstream = definition.Direction == Direction.Upstream;
            var categoryId = CategoryId(definition.Key);
            var page = list.Skip(offset).Take(pageSize).ToList();
            foreach (var item in page)
            {
                var path = ElementPath.Parse(item.Id);
                if (!graph.Nodes.Any(n => string.Equals(n.Id, item.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    graph.Nodes.Add(new GraphNode
                    {
                        Id = item.Id,
                        Kind = "element",
                        Label = path.ElementName,
                        Owner = path.ElementKindDisplay,
                        ElementKind = path.ElementKind,
                        Module = item.Module,
                        IsCustom = item.IsCustom,
                        Relation = definition.Relation,
                        Column = upstream ? -2 : 2,
                        ParentId = categoryId,
                        DiscoveredDirection = definition.Direction,
                        Category = definition.Key,
                        Count = item.References,
                        LoadedUpstream = true,
                        LoadedDownstream = true,
                    });
                }

                AddEdge(graph, upstream ? item.Id : categoryId, upstream ? categoryId : item.Id, definition, item.References);
            }

            var remaining = list.Count - (offset + page.Count);
            if (remaining > 0)
            {
                var nextOffset = offset + page.Count;
                var moreId = "more:" + categoryId + ":" + (upstream ? "up" : "down") + ":" + nextOffset;
                graph.Nodes.Add(new GraphNode
                {
                    Id = moreId,
                    Kind = "more",
                    Label = "+" + remaining + " more",
                    Owner = definition.Title,
                    Relation = Relation.More,
                    Column = upstream ? -2 : 2,
                    ParentId = categoryId,
                    DiscoveredDirection = definition.Direction,
                    Category = definition.Key,
                    More = new MorePage { AnchorId = categoryId, Direction = definition.Direction, Offset = nextOffset, Remaining = remaining },
                });
                AddEdge(graph, upstream ? moreId : categoryId, upstream ? categoryId : moreId, definition, 0);
            }
        }

        private static void AddEdge(AnalysisGraph graph, string source, string target, CategoryDefinition definition, int references)
        {
            var id = GraphEdge.MakeId(source, target, definition.EdgeKind);
            if (graph.Edges.Any(e => e.Id == id))
            {
                return;
            }

            graph.Edges.Add(new GraphEdge
            {
                Id = id,
                Source = source,
                Target = target,
                Kind = definition.EdgeKind,
                Confidence = definition.Key == "coc" || definition.Key == "handlers" ? Confidence.Derived : Confidence.Definite,
                References = references,
                Label = references > 1 ? "×" + references : null,
            });
        }

        private sealed class Item
        {
            public string Id { get; set; }

            public string Module { get; set; }

            public int References { get; set; }

            public bool IsCustom { get; set; }
        }
    }

    /// <summary>The related elements of one element, by Element Map category key.</summary>
    public sealed class RelatedElements
    {
        public string ElementId { get; set; }

        public string Module { get; set; }

        /// <summary>False when the element is not in the cross-reference database.</summary>
        public bool Found { get; set; }

        public IReadOnlyDictionary<string, IReadOnlyList<RelatedElement>> ByCategory { get; set; } = new Dictionary<string, IReadOnlyList<RelatedElement>>();
    }

    public sealed class RelatedElement
    {
        /// <summary>Element id, e.g. <c>/Tables/SalesLine</c>.</summary>
        public string Id { get; set; }

        public string Module { get; set; }

        public int References { get; set; }

        public bool IsCustom { get; set; }
    }

    public sealed class CategoryDefinition
    {
        public CategoryDefinition(string key, string title, Direction direction, Relation relation, EdgeKind edgeKind, bool collapsed, string description)
        {
            Key = key;
            Title = title;
            Direction = direction;
            Relation = relation;
            EdgeKind = edgeKind;
            Collapsed = collapsed;
            Description = description;
        }

        public string Key { get; }

        public string Title { get; }

        public Direction Direction { get; }

        public Relation Relation { get; }

        public EdgeKind EdgeKind { get; }

        public bool Collapsed { get; }

        public string Description { get; }
    }
}
