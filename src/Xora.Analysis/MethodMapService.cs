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
    /// Builds Method Map graphs: upstream callers, downstream calls, Chain of Command wrappers, event handlers and
    /// overrides, using only facts recorded in the cross-reference database at the last build.
    /// </summary>
    public sealed class MethodMapService
    {
        /// <summary>Attribute classes whose usage marks an event handler (verified names in DYNAMICSXREFDB, PU73).</summary>
        public static readonly IReadOnlyList<string> HandlerAttributePaths = new[]
        {
            "/Classes/PreHandlerFor",
            "/Classes/PostHandlerFor",
            "/Classes/SubscribesTo",
            "/Classes/DataEventHandlerAttribute",
            "/Classes/FormEventHandlerAttribute",
            "/Classes/FormDataSourceEventHandlerAttribute",
            "/Classes/FormDataFieldEventHandlerAttribute",
            "/Classes/FormControlEventHandlerAttribute",
        };

        private readonly IXRefSource xref;
        private readonly IModuleClassifier classifier;
        private readonly ISourceMethodProvider sourceMethods;
        private ModuleContext moduleContext;

        public MethodMapService(IXRefSource xref, IModuleClassifier classifier, ISourceMethodProvider sourceMethods = null)
        {
            this.xref = xref ?? throw new ArgumentNullException(nameof(xref));
            this.classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
            this.sourceMethods = sourceMethods;
        }

        public async Task<AnalysisGraph> BuildAsync(string focusPath, MethodMapOptions options, CancellationToken cancellationToken)
        {
            options = (options ?? new MethodMapOptions()).Normalize();
            var watch = Stopwatch.StartNew();
            var focus = ElementPath.Parse(focusPath);
            var modules = await GetModulesAsync(options, cancellationToken).ConfigureAwait(false);
            var builder = new GraphBuilder(options.MaxNodes) { Graph = { FocusId = focus.Value } };

            var resolved = await xref.ResolveAsync(new[] { focus.Value }, cancellationToken).ConfigureAwait(false);
            if (!resolved.TryGetValue(focus.Value, out var focusName))
            {
                var missing = builder.AddNode(CreateNode(focus, null, Relation.Focus, 0, null, null));
                missing.LoadedUpstream = true; // nothing to expand
                missing.LoadedDownstream = true;
                builder.Graph.Notices.Add(DescribeMissing(focus));
                builder.Graph.ElapsedMilliseconds = watch.ElapsedMilliseconds;
                return builder.Graph;
            }

            var focusNode = builder.AddNode(CreateNode(focus, focusName.Module, Relation.Focus, 0, null, null));
            focusNode.LoadedUpstream = true;
            focusNode.LoadedDownstream = true;

            await AddLaneAsync(builder, focusName, focus, modules, options, cancellationToken).ConfigureAwait(false);

            // Level 1: direct callers and calls.
            var callers = await xref.GetLinksAsync(LinkQueryFor(new[] { focusName.Id }, Direction.Upstream, 0, options.MaxChildrenPerNode, modules), cancellationToken).ConfigureAwait(false);
            var calls = await xref.GetLinksAsync(LinkQueryFor(new[] { focusName.Id }, Direction.Downstream, 0, options.MaxChildrenPerNode, modules), cancellationToken).ConfigureAwait(false);
            var anchors = new Dictionary<int, GraphNode> { [focusName.Id] = focusNode };

            var upClass = await ClassifyAsync(new[] { focusName }, Direction.Upstream, cancellationToken).ConfigureAwait(false);
            var downClass = await ClassifyAsync(new[] { focusName }, Direction.Downstream, cancellationToken).ConfigureAwait(false);
            var level1Up = AddLinks(builder, anchors, callers, Direction.Upstream, upClass, modules, options);
            var level1Down = AddLinks(builder, anchors, calls, Direction.Downstream, downClass, modules, options);

            builder.Graph.Counters["callers"] = callers.Select(l => l.Total).FirstOrDefault();
            builder.Graph.Counters["calls"] = calls.Select(l => l.Total).FirstOrDefault();

            // Deeper levels: one batched query per level and direction.
            await ExpandLevelsAsync(builder, level1Up, Direction.Upstream, modules, options, cancellationToken).ConfigureAwait(false);
            await ExpandLevelsAsync(builder, level1Down, Direction.Downstream, modules, options, cancellationToken).ConfigureAwait(false);

            await AddStaleNoticeAsync(builder.Graph, focus, focusName.Module, cancellationToken).ConfigureAwait(false);
            if (options.ExcludeTestModels && modules.Excluded.Count > 0)
            {
                builder.Graph.Notices.Add(new Notice(NoticeLevel.Info, "References from test models are hidden (Tools › Options › Xora)."));
            }

            if (builder.LimitReached)
            {
                builder.Graph.Notices.Add(new Notice(NoticeLevel.Info, $"Node limit ({options.MaxNodes}) reached. Expand individual nodes to explore further."));
            }

            builder.Graph.Counters["nodes"] = builder.Graph.Nodes.Count;
            builder.Graph.ElapsedMilliseconds = watch.ElapsedMilliseconds;
            return builder.Graph;
        }

        /// <summary>Loads one page of callers (upstream) or calls (downstream) for a node already on the map.</summary>
        public async Task<AnalysisGraph> ExpandAsync(string nodePath, Direction direction, int offset, MethodMapOptions options, CancellationToken cancellationToken)
        {
            options = (options ?? new MethodMapOptions()).Normalize();
            var watch = Stopwatch.StartNew();
            var path = ElementPath.Parse(nodePath);
            var modules = await GetModulesAsync(options, cancellationToken).ConfigureAwait(false);
            var builder = new GraphBuilder(int.MaxValue) { Graph = { FocusId = path.Value } };

            var resolved = await xref.ResolveAsync(new[] { path.Value }, cancellationToken).ConfigureAwait(false);
            if (!resolved.TryGetValue(path.Value, out var name))
            {
                builder.Graph.Notices.Add(new Notice(NoticeLevel.Warning, path.Display + " has no cross-reference data."));
                return builder.Graph;
            }

            var anchorNode = CreateNode(path, name.Module, Relation.Focus, 0, null, null);
            var anchors = new Dictionary<int, GraphNode> { [name.Id] = anchorNode };
            var links = await xref.GetLinksAsync(LinkQueryFor(new[] { name.Id }, direction, offset, options.MaxChildrenPerNode, modules), cancellationToken).ConfigureAwait(false);
            var classification = await ClassifyAsync(new[] { name }, direction, cancellationToken).ConfigureAwait(false);
            AddLinks(builder, anchors, links, direction, classification, modules, options, offset);

            // The anchor itself is not part of the fragment; the client already has it.
            builder.Graph.Nodes.RemoveAll(n => string.Equals(n.Id, path.Value, StringComparison.OrdinalIgnoreCase));
            builder.Graph.Counters["total"] = links.Select(l => l.Total).FirstOrDefault();
            builder.Graph.ElapsedMilliseconds = watch.ElapsedMilliseconds;
            return builder.Graph;
        }

        private async Task AddLaneAsync(GraphBuilder builder, XRefName focusName, ElementPath focus, ModuleContext modules, MethodMapOptions options, CancellationToken cancellationToken)
        {
            var limit = options.MaxChildrenPerNode;

            // Overrides: methods that override the focus (derived classes) and the base method the focus overrides.
            var overriddenBy = await xref.GetLinksAsync(new LinkQuery
            {
                AnchorIds = new[] { focusName.Id }, Direction = Direction.Upstream, Kind = ReferenceKind.MethodOverride, Limit = limit,
                PreferredModuleIds = modules.Preferred, ExcludedModuleIds = modules.Excluded,
            }, cancellationToken).ConfigureAwait(false);
            var overrides = await xref.GetLinksAsync(new LinkQuery
            {
                AnchorIds = new[] { focusName.Id }, Direction = Direction.Downstream, Kind = ReferenceKind.MethodOverride, Limit = limit,
                ExcludedModuleIds = modules.Excluded,
            }, cancellationToken).ConfigureAwait(false);

            foreach (var link in overrides)
            {
                AddLaneNode(builder, focus, link.OtherPath, modules.Name(link.OtherModuleId), Relation.Overrides, EdgeKind.Override, "overrides", Confidence.Definite,
                    sourceIsFocus: true, link.References, link.FirstLine,
                    "The focus method overrides this base method (recorded MethodOverride).");
            }

            // Chain of Command: [ExtensionOf] classes of the focus element with a method of the same name.
            var extensions = await xref.GetExtensionsAsync(new[] { focus.OwnerPath, focus.ElementRootPath }, null, cancellationToken).ConfigureAwait(false);
            var wrapperPaths = extensions.Select(e => e.ExtensionClassPath + "/Methods/" + focus.MethodName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var wrappers = await xref.ResolveAsync(wrapperPaths, cancellationToken).ConfigureAwait(false);
            var cocCount = 0;
            foreach (var wrapper in wrappers.Values.Where(w => !modules.Excluded.Contains(w.ModuleId)).OrderBy(w => w.Path).Take(limit))
            {
                AddLaneNode(builder, focus, wrapper.Path, wrapper.Module, Relation.ChainOfCommand, EdgeKind.ChainOfCommand, "wraps (CoC)", Confidence.Derived,
                    sourceIsFocus: false, 1, 0,
                    "Chain of Command wrapper: an [ExtensionOf] class with a method of the same name. It runs around the original and calls next.");
                cocCount++;
            }

            // Event handlers: attribute and methodStr(...) reference recorded on the same source line.
            var handlers = await xref.GetCoLocatedAttributesAsync(new[] { focusName.Id }, Direction.Upstream, HandlerAttributePaths, cancellationToken).ConfigureAwait(false);
            var handlerCount = 0;
            foreach (var handler in handlers.Where(h => !modules.Excluded.Contains(h.SourceModuleId)).GroupBy(h => h.SourceId).Select(g => g.First()).Take(limit))
            {
                AddLaneNode(builder, focus, handler.SourcePath, modules.Name(handler.SourceModuleId), Relation.EventHandler, EdgeKind.EventHandler, HandlerLabel(handler.AttributePath), Confidence.Derived,
                    sourceIsFocus: false, 1, handler.Line,
                    "Event handler: [" + ShortName(handler.AttributePath) + "] targets this method (attribute and reference recorded on the same line).");
                handlerCount++;
            }

            foreach (var link in overriddenBy)
            {
                AddLaneNode(builder, focus, link.OtherPath, modules.Name(link.OtherModuleId), Relation.OverriddenBy, EdgeKind.Override, "overrides", Confidence.Definite,
                    sourceIsFocus: false, link.References, link.FirstLine,
                    "Overrides the focus method in a derived class. Calls through the base type may dispatch here at runtime (not guaranteed).");
            }

            var overriddenTotal = overriddenBy.Select(l => l.Total).FirstOrDefault();
            if (overriddenTotal > overriddenBy.Count)
            {
                builder.Graph.Notices.Add(new Notice(NoticeLevel.Info, $"Showing {overriddenBy.Count} of {overriddenTotal} overriding methods."));
            }

            builder.Graph.Counters["coc"] = cocCount;
            builder.Graph.Counters["handlers"] = handlerCount;
            builder.Graph.Counters["overriddenBy"] = overriddenTotal;
            builder.Graph.Counters["overrides"] = overrides.Count;
        }

        private void AddLaneNode(GraphBuilder builder, ElementPath focus, string path, string module, Relation relation, EdgeKind kind, string label,
            Confidence confidence, bool sourceIsFocus, int references, int line, string note)
        {
            if (!ElementPath.TryParse(path, out var parsed))
            {
                return;
            }

            var node = builder.AddNode(CreateNode(parsed, module, relation, 0, focus.Value, relation == Relation.Overrides ? Direction.Downstream : Direction.Upstream));
            if (node == null)
            {
                return;
            }

            node.Lane = node.Relation == relation && node.Column == 0;
            node.Note = note;
            builder.AddEdge(new GraphEdge
            {
                Source = sourceIsFocus ? focus.Value : node.Id,
                Target = sourceIsFocus ? node.Id : focus.Value,
                Kind = kind,
                Confidence = confidence,
                Label = label,
                References = references,
                Line = line,
            });
        }

        private async Task ExpandLevelsAsync(GraphBuilder builder, List<GraphNode> frontier, Direction direction, ModuleContext modules, MethodMapOptions options, CancellationToken cancellationToken)
        {
            // Deeper levels stay sparse so the map remains readable on framework methods; expand nodes for more.
            var perNode = Math.Max(4, options.MaxChildrenPerNode / 4);
            for (var level = 2; level <= options.Depth && frontier.Count > 0 && !builder.LimitReached; level++)
            {
                var names = await xref.ResolveAsync(frontier.Select(n => n.Id).ToList(), cancellationToken).ConfigureAwait(false);
                var anchors = new Dictionary<int, GraphNode>();
                foreach (var node in frontier)
                {
                    if (names.TryGetValue(node.Id, out var name))
                    {
                        anchors[name.Id] = node;
                        if (direction == Direction.Upstream)
                        {
                            node.LoadedUpstream = true;
                        }
                        else
                        {
                            node.LoadedDownstream = true;
                        }
                    }
                }

                if (anchors.Count == 0)
                {
                    break;
                }

                var links = await xref.GetLinksAsync(LinkQueryFor(anchors.Keys.ToList(), direction, 0, perNode, modules), cancellationToken).ConfigureAwait(false);
                var classification = await ClassifyAsync(names.Values.ToList(), direction, cancellationToken).ConfigureAwait(false);
                frontier = AddLinks(builder, anchors, links, direction, classification, modules, options);
            }
        }

        /// <summary>Adds nodes/edges for links; returns the newly added (non-“more”) nodes.</summary>
        private List<GraphNode> AddLinks(GraphBuilder builder, IReadOnlyDictionary<int, GraphNode> anchors, IReadOnlyList<XRefLink> links, Direction direction,
            Classification classification, ModuleContext modules, MethodMapOptions options, int offset = 0)
        {
            var added = new List<GraphNode>();
            var upstream = direction == Direction.Upstream;
            foreach (var group in links.GroupBy(l => l.AnchorId))
            {
                if (!anchors.TryGetValue(group.Key, out var anchor) || !ElementPath.TryParse(anchor.Id, out var anchorPath))
                {
                    continue;
                }

                var column = anchor.Column + (upstream ? -1 : 1);
                var shown = 0;
                foreach (var link in group)
                {
                    shown++;
                    if (!ElementPath.TryParse(link.OtherPath, out var other))
                    {
                        continue;
                    }

                    var sourceId = upstream ? link.OtherId : link.AnchorId;
                    var targetId = upstream ? link.AnchorId : link.OtherId;
                    var sourcePath = upstream ? other : anchorPath;
                    var targetPath = upstream ? anchorPath : other;

                    // Lane entries of the focus already carry the relationship.
                    if (builder.HasEdge(sourcePath.Value, targetPath.Value, EdgeKind.Override))
                    {
                        continue;
                    }

                    var (kind, relation, label, confidence, note) = classification.Classify(sourceId, targetId, sourcePath, targetPath, upstream);
                    var existed = builder.Contains(other.Value);
                    var node = builder.AddNode(CreateNode(other, modules.Name(link.OtherModuleId), relation, column, anchor.Id, direction));
                    if (node == null)
                    {
                        break; // node limit
                    }

                    if (!existed)
                    {
                        node.Note = note;
                        added.Add(node);
                    }

                    builder.AddEdge(new GraphEdge
                    {
                        Source = sourcePath.Value,
                        Target = targetPath.Value,
                        Kind = kind,
                        Confidence = confidence,
                        Label = label,
                        References = link.References,
                        Line = link.FirstLine,
                    });
                }

                var total = group.First().Total;
                var remaining = total - (offset + shown);
                if (remaining > 0)
                {
                    AddMoreNode(builder, anchor, direction, offset + shown, remaining, column);
                }
            }

            return added;
        }

        private static void AddMoreNode(GraphBuilder builder, GraphNode anchor, Direction direction, int nextOffset, int remaining, int column)
        {
            var upstream = direction == Direction.Upstream;
            var id = "more:" + anchor.Id + ":" + (upstream ? "up" : "down") + ":" + nextOffset;
            var node = builder.AddNode(new GraphNode
            {
                Id = id,
                Kind = "more",
                Label = "+" + remaining + " more",
                Owner = upstream ? "callers" : "calls",
                Relation = Relation.More,
                Column = column,
                ParentId = anchor.Id,
                DiscoveredDirection = direction,
                More = new MorePage { AnchorId = anchor.Id, Direction = direction, Offset = nextOffset, Remaining = remaining },
            }, force: true);
            if (node != null)
            {
                builder.AddEdge(new GraphEdge
                {
                    Source = upstream ? id : anchor.Id,
                    Target = upstream ? anchor.Id : id,
                    Kind = EdgeKind.Call,
                    Confidence = Confidence.Definite,
                });
            }
        }

        private async Task<Classification> ClassifyAsync(IReadOnlyList<XRefName> anchors, Direction direction, CancellationToken cancellationToken)
        {
            var ids = anchors.Select(a => a.Id).ToList();
            var paths = anchors.Select(a => ElementPath.TryParse(a.Path, out var p) ? p : null).Where(p => p != null).ToList();
            var upstream = direction == Direction.Upstream;

            var handlers = await xref.GetCoLocatedAttributesAsync(ids, direction, HandlerAttributePaths, cancellationToken).ConfigureAwait(false);
            var overrideLinks = await xref.GetLinksAsync(new LinkQuery
            {
                AnchorIds = ids, Direction = direction, Kind = ReferenceKind.MethodOverride, Limit = 1000,
            }, cancellationToken).ConfigureAwait(false);
            var extensions = upstream
                ? await xref.GetExtensionsAsync(paths.SelectMany(p => new[] { p.OwnerPath, p.ElementRootPath }).Distinct().ToList(), null, cancellationToken).ConfigureAwait(false)
                : await xref.GetExtensionsAsync(null, paths.Select(p => p.OwnerPath).Distinct().ToList(), cancellationToken).ConfigureAwait(false);

            var classification = new Classification();
            foreach (var handler in handlers)
            {
                classification.Handlers[(handler.SourceId, handler.TargetId)] = handler.AttributePath;
            }

            foreach (var link in overrideLinks)
            {
                classification.Overrides.Add(upstream ? (link.OtherId, link.AnchorId) : (link.AnchorId, link.OtherId));
            }

            foreach (var extension in extensions)
            {
                classification.Extensions.Add(extension.ExtensionClassPath + "|" + extension.ExtendedElementPath);
            }

            return classification;
        }

        private LinkQuery LinkQueryFor(IReadOnlyCollection<int> anchors, Direction direction, int offset, int limit, ModuleContext modules) => new LinkQuery
        {
            AnchorIds = anchors,
            Direction = direction,
            Kind = ReferenceKind.MethodCall,
            Offset = offset,
            Limit = limit,
            PreferredModuleIds = modules.Preferred,
            ExcludedModuleIds = modules.Excluded,
            MethodsOnly = direction == Direction.Downstream,
        };

        private GraphNode CreateNode(ElementPath path, string module, Relation relation, int column, string parentId, Direction? direction) => new GraphNode
        {
            Id = path.Value,
            Kind = path.IsMethod ? "method" : "element",
            Label = path.MethodName ?? path.ElementName,
            Owner = path.IsMethod ? path.OwnerDisplay : path.ElementKind,
            ElementKind = path.ElementKind,
            Module = module,
            IsCustom = module != null && classifier.IsCustom(module),
            Relation = relation,
            Column = column,
            ParentId = parentId,
            DiscoveredDirection = direction,
        };

        private Notice DescribeMissing(ElementPath focus)
        {
            var names = sourceMethods?.GetMethodNames(focus, null);
            if (names != null && names.Contains(focus.MethodName, StringComparer.OrdinalIgnoreCase))
            {
                return new Notice(NoticeLevel.Warning,
                    $"{focus.Display} exists in source but has no cross-reference data. Build its model with cross-references to see callers and calls.");
            }

            return new Notice(NoticeLevel.Warning, $"{focus.Display} was not found in the cross-reference database.");
        }

        private async Task AddStaleNoticeAsync(AnalysisGraph graph, ElementPath focus, string module, CancellationToken cancellationToken)
        {
            if (sourceMethods == null)
            {
                return;
            }

            IReadOnlyList<string> source;
            IReadOnlyList<string> sourceWithCalls;
            try
            {
                source = sourceMethods.GetMethodNames(focus, module);
                sourceWithCalls = sourceMethods.GetMethodNamesWithCalls(focus, module);
            }
            catch (Exception)
            {
                return; // unreadable source: no staleness signal
            }

            if (source == null || sourceWithCalls == null)
            {
                return;
            }

            var recorded = (await xref.GetMethodPathsAsync(focus.OwnerPath, cancellationToken).ConfigureAwait(false))
                .Select(p => p.Substring(p.LastIndexOf('/') + 1))
                .ToList();

            // Methods without calls are never recorded, so only methods that make calls count as "missing".
            var missing = sourceWithCalls.Except(recorded, StringComparer.OrdinalIgnoreCase).ToList();
            var removed = recorded.Except(source, StringComparer.OrdinalIgnoreCase).ToList();
            if (missing.Count > 0 || removed.Count > 0)
            {
                var parts = new List<string>();
                if (missing.Count > 0)
                {
                    parts.Add($"{missing.Count} method(s) in source are missing from cross-references (e.g. {string.Join(", ", missing.Take(3))})");
                }

                if (removed.Count > 0)
                {
                    parts.Add($"{removed.Count} recorded method(s) no longer exist in source (e.g. {string.Join(", ", removed.Take(3))})");
                }

                graph.Notices.Add(new Notice(NoticeLevel.Warning,
                    $"Cross-references for {focus.OwnerDisplay} look stale: {string.Join("; ", parts)}. Rebuild the model with cross-references."));
            }
        }

        private async Task<ModuleContext> GetModulesAsync(MethodMapOptions options, CancellationToken cancellationToken)
        {
            if (moduleContext == null)
            {
                var modules = await xref.GetModulesAsync(cancellationToken).ConfigureAwait(false);
                moduleContext = new ModuleContext(modules, classifier);
            }

            return options.ExcludeTestModels ? moduleContext : moduleContext.WithoutExclusions();
        }

        internal static string HandlerLabel(string attributePath)
        {
            switch (ShortName(attributePath))
            {
                case "PreHandlerFor": return "pre-handler";
                case "PostHandlerFor": return "post-handler";
                case "SubscribesTo": return "subscriber";
                default: return "event handler";
            }
        }

        private static string ShortName(string path) => path?.Substring(path.LastIndexOf('/') + 1);

        private sealed class ModuleContext
        {
            private readonly Dictionary<short, string> names;

            public ModuleContext(IEnumerable<XRefModule> modules, IModuleClassifier classifier)
            {
                names = modules.ToDictionary(m => m.Id, m => m.Name);
                Preferred = names.Where(p => classifier.IsCustom(p.Value)).Select(p => p.Key).ToList();
                Excluded = names.Where(p => classifier.IsTest(p.Value)).Select(p => p.Key).ToList();
            }

            private ModuleContext(Dictionary<short, string> names, IReadOnlyCollection<short> preferred)
            {
                this.names = names;
                Preferred = preferred;
                Excluded = new short[0];
            }

            public IReadOnlyCollection<short> Preferred { get; }

            public IReadOnlyCollection<short> Excluded { get; }

            public string Name(short id) => names.TryGetValue(id, out var name) ? name : null;

            public ModuleContext WithoutExclusions() => new ModuleContext(names, Preferred);
        }
    }
}
