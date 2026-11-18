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
    /// Impact Analysis: everything that can be affected by a change to a method, field, enum value, EDT or element. It
    /// follows the dependents upward level by level — callers of methods, code and metadata using fields, fields typed by an
    /// EDT, EDTs extending it, views and queries over it — through Chain of Command wrappers and event handlers (derived),
    /// until it reaches entry points a tester can run: menu items, forms, data entities, services, batch and SysOperation
    /// classes, reports, workflows and tests. Every item records the item it was reached from, so the page can explain why.
    /// Only references recorded in the cross-reference database at the last build are used; dynamic calls are not visible.
    /// </summary>
    public sealed class ImpactService
    {
        /// <summary>Base classes whose descendants run in batch or through the SysOperation framework (verified names, PU73).</summary>
        public static readonly IReadOnlyDictionary<string, string> BatchBases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["/Classes/RunBaseBatch"] = "batch job (RunBaseBatch)",
            ["/Classes/SysOperationServiceController"] = "SysOperation controller",
            ["/Classes/SysOperationServiceBase"] = "SysOperation service",
        };

        /// <summary>Base class of X++ unit tests (SysTest framework).</summary>
        public const string TestBase = "/Classes/SysTestCase";

        private const int RowsPerLevel = 40000;

        private readonly IXRefSource xref;
        private readonly IModuleClassifier classifier;

        public ImpactService(IXRefSource xref, IModuleClassifier classifier)
        {
            this.xref = xref ?? throw new ArgumentNullException(nameof(xref));
            this.classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
        }

        public async Task<ImpactResult> AnalyzeAsync(string targetId, ImpactOptions options, CancellationToken cancellationToken)
        {
            options = (options ?? new ImpactOptions()).Normalize();
            var watch = Stopwatch.StartNew();
            var id = ImpactPaths.Normalize(targetId) ?? throw new ArgumentException("Not a valid impact target: " + targetId, nameof(targetId));
            var (label, owner) = ImpactPaths.Describe(id);
            var result = new ImpactResult
            {
                TargetId = id, TargetKind = ImpactPaths.KindOf(id), TargetLabel = label, TargetOwner = owner, TargetPartType = ImpactPaths.PartType(id),
            };
            var modules = (await xref.GetModulesAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(m => m.Id, m => m.Name);
            var run = new Run(result, options, modules, classifier);
            await AddPartSpellingsAsync(run, id, cancellationToken).ConfigureAwait(false);

            var target = new ImpactItem { Id = id, Kind = result.TargetKind, Depth = 0 };
            run.Visited[id] = target;
            var frontier = new List<ImpactItem> { target };
            var first = true;

            // Phase 1 follows recorded references (and CoC/handlers) to the end. Calls through a base class or interface are
            // only possible, and a framework base method can have very many callers, so they are followed afterwards with
            // what the limits leave (phase 2, 3, …): they never push definite dependents out of the result.
            for (var phase = 0; phase < 4 && !result.Truncated; phase++)
            {
                if (phase > 0)
                {
                    if (run.Deferred.Count == 0)
                    {
                        break;
                    }

                    frontier = run.Deferred.ToList();
                    run.Deferred.Clear();
                }

                await WalkAsync(run, frontier, target, () => first, () => first = false, cancellationToken).ConfigureAwait(false);
                if (!result.Found)
                {
                    break;
                }
            }

            if (run.Deferred.Count > 0)
            {
                result.Notices.Add(new Notice(NoticeLevel.Info,
                    $"Callers through {run.Deferred.Count} base or interface method(s) were not followed because a limit was reached."));
            }

            if (result.Found)
            {
                run.AddingEntryPoints = true;
                await AddClassEntryPointsAsync(run, cancellationToken).ConfigureAwait(false);
                await AddFormMenuItemsAsync(run, cancellationToken).ConfigureAwait(false);
                AddNotices(run);
            }

            // Anything reached through a dispatch step is possible, not certain.
            foreach (var item in run.Visited.Values)
            {
                var hop = item;
                for (var guard = 0; hop != null && guard < 64 && !item.Possible; guard++)
                {
                    item.Possible = hop.Relation == "dispatch";
                    hop = hop.ViaId != null && run.Visited.TryGetValue(hop.ViaId, out var parent) ? parent : null;
                }
            }

            result.Items.AddRange(run.Visited.Values.Where(i => i.Depth > 0)
                .OrderBy(i => i.Depth).ThenBy(i => i.IsCustom ? 0 : 1).ThenBy(i => i.Id, StringComparer.OrdinalIgnoreCase));
            result.DepthReached = result.Items.Select(i => i.Depth).DefaultIfEmpty(0).Max();
            result.ElapsedMilliseconds = watch.ElapsedMilliseconds;
            return result;
        }

        /// <summary>Breadth-first walk from <paramref name="frontier"/> (items may sit at different levels) until nothing is left to follow.</summary>
        private async Task WalkAsync(Run run, List<ImpactItem> frontier, ImpactItem target, Func<bool> isFirst, Action firstDone, CancellationToken cancellationToken)
        {
            var result = run.Result;
            var options = run.Options;
            var id = target.Id;
            while (frontier.Count > 0 && !result.Truncated)
            {
                if (frontier.Any(f => f.Depth >= options.MaxDepth))
                {
                    result.DepthLimited = true;
                    frontier = frontier.Where(f => f.Depth < options.MaxDepth).ToList();
                    if (frontier.Count == 0)
                    {
                        break;
                    }
                }

                var names = await xref.ResolveAsync(frontier.SelectMany(f => run.NamesFor(f.Id)).ToList(), cancellationToken).ConfigureAwait(false);
                if (isFirst())
                {
                    result.Found = names.Count > 0;
                    target.Module = names.Values.Select(n => n.Module).FirstOrDefault(m => m != null);
                    target.IsCustom = target.Module != null && classifier.IsCustom(target.Module);
                    run.TargetIsTestCode = target.Module != null && classifier.IsTest(target.Module);
                    if (!result.Found)
                    {
                        result.Notices.Add(new Notice(NoticeLevel.Warning, result.TargetKind == ImpactPaths.PartKind || result.TargetKind == ImpactPaths.FieldKind || result.TargetKind == ImpactPaths.EnumValueKind
                            ? $"Nothing references {Display(id)} in the cross-reference database (no recorded use in code or metadata)."
                            : $"{Display(id)} was not found in the cross-reference database. Build its model with cross-references."));
                        return;
                    }

                    firstDone();
                }

                var byNameId = new Dictionary<int, ImpactItem>();
                foreach (var item in frontier)
                {
                    foreach (var name in run.NamesFor(item.Id))
                    {
                        if (names.TryGetValue(name, out var resolved))
                        {
                            byNameId[resolved.Id] = item;
                            if (item.Module == null && resolved.Module != null)
                            {
                                // Derived items (CoC, handlers) learn their module once resolved.
                                item.Module = resolved.Module;
                                item.IsCustom = classifier.IsCustom(resolved.Module);
                            }
                        }
                    }
                }

                var next = new List<ImpactItem>();
                await AddDerivedAsync(run, frontier, byNameId, next, cancellationToken).ConfigureAwait(false);
                await AddReferencingAsync(run, byNameId, next, cancellationToken).ConfigureAwait(false);
                frontier = next;
            }
        }

        /// <summary>
        /// Fields, enum values and parts (field groups, indexes, controls, data sources, …) are recorded under several
        /// spellings (X++ and metadata, one per type). Every recorded name under the element whose last segment is the part's
        /// name and whose type carries the part's category word stands for the target.
        /// </summary>
        private async Task AddPartSpellingsAsync(Run run, string id, CancellationToken cancellationToken)
        {
            var kind = ImpactPaths.KindOf(id);
            if (kind != ImpactPaths.PartKind && kind != ImpactPaths.FieldKind && kind != ImpactPaths.EnumValueKind)
            {
                return;
            }

            var segments = id.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var element = ElementPath.Parse(ElementPath.Parse(id).ElementRootPath);
            var found = await xref.FindNamesEndingWithAsync(ElementKinds.XRefNamesFor(element), segments[3], 500, cancellationToken).ConfigureAwait(false);
            run.TargetNames.AddRange(ImpactPaths.NamesFor(id));
            run.TargetNames.AddRange(found.Where(n => ImpactPaths.MatchesPart(n.Path, segments[2])).Select(n => n.Path));
        }

        /// <summary>
        /// Chain of Command, event handlers and calls through a base class or interface. A wrapper runs whenever the method
        /// it wraps runs, a handler whenever the method it subscribes to runs, and an override or implementation whenever its
        /// base or interface method is called on such an object — so their callers are affected too. All three are derived
        /// (attributes, recorded overrides), not recorded calls; dispatch through a base or interface is possible, not certain.
        /// </summary>
        private async Task AddDerivedAsync(Run run, List<ImpactItem> frontier, Dictionary<int, ImpactItem> byNameId, List<ImpactItem> next, CancellationToken cancellationToken)
        {
            var methods = frontier.Where(f => f.Kind == ImpactPaths.MethodKind && f.Follow).ToList();
            if (methods.Count == 0)
            {
                return;
            }

            // Overrides and interface implementations (recorded MethodOverride, one level per hop): code that calls the base
            // or interface method can reach this method at runtime — the case Find References misses on the implementation.
            var dispatchIds = byNameId.Where(p => p.Value.Kind == ImpactPaths.MethodKind && p.Value.Follow &&
                                                  !string.Equals(ElementPath.Parse(p.Value.Id).MethodName, "new", StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Key).ToList();
            if (dispatchIds.Count > 0)
            {
                var bases = await xref.GetLinksAsync(new LinkQuery { AnchorIds = dispatchIds, Direction = Direction.Downstream, Kind = ReferenceKind.MethodOverride, Limit = 5 }, cancellationToken).ConfigureAwait(false);
                foreach (var link in bases)
                {
                    if (!byNameId.TryGetValue(link.AnchorId, out var method) || !ElementPath.TryParse(link.OtherPath, out var basePath) || !basePath.IsMethod)
                    {
                        continue;
                    }

                    var own = ElementPath.Parse(method.Id);
                    var isNew = !run.Visited.ContainsKey(basePath.Value);
                    var added = run.Add(null, method, new ImpactReference { Id = basePath.Value, Kind = ImpactPaths.MethodKind, Relation = "dispatch", Follow = true },
                        run.ModuleName(link.OtherModuleId), 1, 0, Confidence.Derived,
                        own.Display + " overrides or implements " + basePath.Display + ": code that calls " + basePath.Display +
                        " on such an object runs " + own.Display + " (possible, depends on the object at runtime).");
                    if (isNew && added != null)
                    {
                        run.Deferred.Add(added); // followed after the definite dependents (see AnalyzeAsync)
                    }
                }
            }

            // CoC: E.m in an [ExtensionOf(X)] class E wraps X.m.
            var owners = methods.Select(m => ElementPath.Parse(m.Id)).Where(p => p.Root == "Classes" && p.InnerSegments.Count == 0)
                .Select(p => p.ElementRootPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (owners.Count > 0)
            {
                var extensions = await xref.GetExtensionsAsync(null, owners, cancellationToken).ConfigureAwait(false);
                foreach (var method in methods)
                {
                    var path = ElementPath.Parse(method.Id);
                    foreach (var extension in extensions.Where(e => string.Equals(e.ExtensionClassPath, path.ElementRootPath, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (!ElementPath.TryParse(extension.ExtendedElementPath, out var extended) || extended.InnerSegments.Count > 0 || extended.IsMethod)
                        {
                            continue;
                        }

                        var wrapped = extended.ElementRootPath + "/Methods/" + path.MethodName;
                        run.Add(next, method, new ImpactReference { Id = wrapped, Kind = ImpactPaths.MethodKind, Relation = "wrapped by", Follow = true },
                            null, 1, 0, Confidence.Derived, "Chain of Command: " + path.ElementName + "." + path.MethodName + " wraps this method, so its callers run the wrapper.");
                    }
                }
            }

            // Event handlers: H has [PreHandlerFor/PostHandlerFor/SubscribesTo(...)] for X → whoever runs X runs H.
            var ids = byNameId.Where(p => p.Value.Kind == ImpactPaths.MethodKind && p.Value.Follow).Select(p => p.Key).ToList();
            if (ids.Count == 0)
            {
                return;
            }

            var handlers = await xref.GetCoLocatedAttributesAsync(ids, Direction.Downstream, MethodMapService.HandlerAttributePaths, cancellationToken).ConfigureAwait(false);
            foreach (var handler in handlers)
            {
                if (!byNameId.TryGetValue(handler.SourceId, out var method))
                {
                    continue;
                }

                var subscribed = ImpactPaths.Classify(handler.TargetPath, ReferenceKind.MethodCall);
                if (subscribed == null || subscribed.Kind != ImpactPaths.MethodKind)
                {
                    continue;
                }

                subscribed.Relation = "triggers";
                var attribute = handler.AttributePath.Substring(handler.AttributePath.LastIndexOf('/') + 1);
                run.Add(next, method, subscribed, run.ModuleName(handler.TargetModuleId), 1, handler.Line, Confidence.Derived,
                    "Event handler: " + ElementPath.Parse(method.Id).Display + " is subscribed to this method ([" + attribute + "]), so it runs when this method runs.");
            }
        }

        /// <summary>One level of dependents: everything recorded as referencing the frontier's names.</summary>
        private async Task AddReferencingAsync(Run run, Dictionary<int, ImpactItem> byNameId, List<ImpactItem> next, CancellationToken cancellationToken)
        {
            if (byNameId.Count == 0)
            {
                return;
            }

            var rows = await xref.GetReferencingAsync(byNameId.Keys.ToList(), RowsPerLevel, cancellationToken).ConfigureAwait(false);
            if (rows.Count >= RowsPerLevel)
            {
                run.Result.Truncated = true;
                run.Result.Notices.Add(new Notice(NoticeLevel.Warning, $"More than {RowsPerLevel:N0} references at one level; the rest of that level is not shown."));
            }

            // Subscriptions recorded like calls (the attribute's methodStr) are handlers, not callers.
            var handlerIds = byNameId.Where(p => p.Value.Kind == ImpactPaths.MethodKind).Select(p => p.Key).ToList();
            var subscriptions = new HashSet<(int, int)>();
            if (handlerIds.Count > 0)
            {
                foreach (var h in await xref.GetCoLocatedAttributesAsync(handlerIds, Direction.Upstream, MethodMapService.HandlerAttributePaths, cancellationToken).ConfigureAwait(false))
                {
                    subscriptions.Add((h.SourceId, h.TargetId));
                }
            }

            var classified = rows
                .Select(r => (row: r, parent: byNameId[r.TargetId], reference: ImpactPaths.Classify(r.SourcePath, r.Kind), module: run.ModuleName(r.SourceModuleId)))
                .Where(x => x.reference != null && Relevant(x.row, x.parent, x.reference))
                .Select(x =>
                {
                    // Code in a test model is a test to rerun, unless the target is test code itself: then it is the
                    // dependents' own code (helpers calling helpers) and is followed like any other code.
                    if (!run.TargetIsTestCode && x.module != null && classifier.IsTest(x.module) && x.reference.EntryKind == null)
                    {
                        x.reference.EntryKind = ImpactPaths.EntryTest;
                        x.reference.Relation = "test";
                        x.reference.Follow = false;
                    }

                    return x;
                })
                // Per item: entry points, then custom code, then the rest — what a per-item cap keeps first.
                .OrderBy(x => x.reference.EntryKind != null ? 0 : 1)
                .ThenBy(x => x.module != null && classifier.IsCustom(x.module) ? 0 : 1)
                .ThenBy(x => x.row.SourcePath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var x in classified)
            {
                if (run.Result.Truncated)
                {
                    break;
                }

                if (x.reference.EntryKind == ImpactPaths.EntryTest && run.Options.ExcludeTestModels && !run.TargetIsTestCode && x.module != null && classifier.IsTest(x.module))
                {
                    run.HiddenTests.Add(x.reference.Id);
                    continue;
                }

                var subscription = subscriptions.Contains((x.row.SourceId, x.row.TargetId));
                if (subscription)
                {
                    x.reference.Relation = "handles";
                    x.reference.Follow = false; // nothing calls a handler directly; it is affected but its callers are not
                }

                run.Add(next, x.parent, x.reference, x.module, x.row.References, x.row.FirstLine, subscription ? Confidence.Derived : Confidence.Definite,
                    subscription ? "Event handler subscribed to this method; it runs when the method runs (attribute and reference on the same line)." : null);
            }
        }

        /// <summary>
        /// Overrides of the target are affected (a changed signature or contract breaks them); overrides of anything reached
        /// later are siblings, not dependents. A base or interface method reached through dispatch is followed to its callers,
        /// but not to the <c>super()</c> calls of its other overrides (same method name), which do not reach the target.
        /// </summary>
        private static bool Relevant(XRefReferencing row, ImpactItem parent, ImpactReference reference)
        {
            if (row.Kind == ReferenceKind.MethodOverride && parent.Depth > 0)
            {
                return false;
            }

            if (parent.Relation == "dispatch" && reference.Kind == ImpactPaths.MethodKind &&
                string.Equals(ElementPath.Parse(reference.Id).MethodName, ElementPath.Parse(parent.Id).MethodName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Classes reached through their methods: batch and SysOperation classes (by base class), and menu items that start
        /// a class whose <c>main</c> method or batch class is affected.
        /// </summary>
        private async Task AddClassEntryPointsAsync(Run run, CancellationToken cancellationToken)
        {
            var reached = run.Visited.Values
                .Where(i => i.Depth > 0 && (i.Kind == ImpactPaths.MethodKind || i.Kind == ImpactPaths.ElementKind))
                .Select(i => (item: i, path: ElementPath.Parse(i.Id)))
                .Where(x => x.path.Root == "Classes" && x.path.InnerSegments.Count == 0)
                .GroupBy(x => x.path.ElementRootPath, StringComparer.OrdinalIgnoreCase)
                .Take(500)
                .ToDictionary(g => g.Key, g => g.OrderBy(x => x.item.Depth).Select(x => x.item).ToList(), StringComparer.OrdinalIgnoreCase);
            if (reached.Count == 0)
            {
                return;
            }

            // Base-class chains (recorded ClassExtended), up to 12 levels.
            var baseOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var pending = reached.Keys.ToList();
            for (var level = 0; level < 12 && pending.Count > 0; level++)
            {
                var names = await xref.ResolveAsync(pending, cancellationToken).ConfigureAwait(false);
                var byId = names.Values.ToDictionary(n => n.Id, n => n.Path);
                var links = await xref.GetLinksAsync(new LinkQuery { AnchorIds = byId.Keys.ToList(), Direction = Direction.Downstream, Kind = ReferenceKind.ClassExtended, Limit = 5 }, cancellationToken).ConfigureAwait(false);
                pending = new List<string>();
                foreach (var link in links)
                {
                    if (byId.TryGetValue(link.AnchorId, out var cls) && !baseOf.ContainsKey(cls))
                    {
                        baseOf[cls] = link.OtherPath;
                        if (!baseOf.ContainsKey(link.OtherPath) && !BatchBases.ContainsKey(link.OtherPath) && !string.Equals(link.OtherPath, TestBase, StringComparison.OrdinalIgnoreCase))
                        {
                            pending.Add(link.OtherPath);
                        }
                    }
                }
            }

            var startable = new List<string>();
            foreach (var pair in reached)
            {
                var via = pair.Value[0];
                string batch = null;
                var isTest = false;
                var cls = pair.Key;
                for (var hop = 0; hop < 14 && cls != null && batch == null && !isTest; hop++)
                {
                    BatchBases.TryGetValue(cls, out batch);
                    isTest = string.Equals(cls, TestBase, StringComparison.OrdinalIgnoreCase);
                    cls = baseOf.TryGetValue(cls, out var b) ? b : null;
                }

                if (isTest)
                {
                    // SysTestCase classes outside test models: their methods are tests to rerun, not production entry points.
                    foreach (var item in pair.Value.Where(i => i.EntryKind == null))
                    {
                        item.EntryKind = ImpactPaths.EntryTest;
                        item.Relation = "test";
                    }

                    continue;
                }

                if (batch != null)
                {
                    var classItem = run.Visited.TryGetValue(pair.Key, out var existing) ? existing : null;
                    if (classItem == null)
                    {
                        classItem = run.Add(null, via, new ImpactReference { Id = pair.Key, Kind = ImpactPaths.ElementKind, Relation = "class" }, via.Module, 0, 0, Confidence.Derived,
                            "Runs through the batch / SysOperation framework (" + batch + ").");
                    }

                    if (classItem != null)
                    {
                        classItem.EntryKind = ImpactPaths.EntryBatch;
                        classItem.EntryNote = batch;
                    }
                }

                if (batch != null || pair.Value.Any(i => i.Kind == ImpactPaths.MethodKind && string.Equals(ElementPath.Parse(i.Id).MethodName, "main", StringComparison.OrdinalIgnoreCase)))
                {
                    startable.Add(pair.Key);
                }
            }

            // Menu items that start these classes (MenuItemAction/X?Object → Class/C).
            if (startable.Count == 0)
            {
                return;
            }

            var classNames = startable.SelectMany(c => ElementKinds.XRefNamesFor(ElementPath.Parse(c))).ToList();
            var resolved = await xref.ResolveAsync(classNames, cancellationToken).ConfigureAwait(false);
            var classById = resolved.Values.ToDictionary(n => n.Id, n => ElementKinds.ToElementId(n.Path));
            var rows = await xref.GetReferencingAsync(classById.Keys.ToList(), 5000, cancellationToken).ConfigureAwait(false);
            foreach (var row in rows.Where(r => r.SourcePath.StartsWith("MenuItem", StringComparison.Ordinal)))
            {
                var cls = classById[row.TargetId];
                var reference = ImpactPaths.Classify(row.SourcePath, row.Kind);
                if (reference == null || reference.EntryKind != ImpactPaths.EntryMenuItem || !reached.TryGetValue(cls, out var items))
                {
                    continue;
                }

                var via = run.Visited.TryGetValue(cls, out var classItem) ? classItem : items[0];
                reference.Relation = "starts";
                run.Add(null, via, reference, run.ModuleName(row.SourceModuleId), row.References, 0, Confidence.Definite, null);
            }
        }

        /// <summary>Forms reached (through code or metadata): the menu items that open them, as a note on the form.</summary>
        private async Task AddFormMenuItemsAsync(Run run, CancellationToken cancellationToken)
        {
            var forms = run.Visited.Values.Where(i => i.Depth > 0 && i.EntryKind == ImpactPaths.EntryForm && i.Id.StartsWith("/Forms/", StringComparison.Ordinal)).Take(200).ToList();
            if (forms.Count == 0)
            {
                return;
            }

            var resolved = await xref.ResolveAsync(forms.SelectMany(f => ElementKinds.XRefNamesFor(ElementPath.Parse(f.Id))).ToList(), cancellationToken).ConfigureAwait(false);
            var formById = resolved.Values.ToDictionary(n => n.Id, n => ElementKinds.ToElementId(n.Path));
            var rows = await xref.GetReferencingAsync(formById.Keys.ToList(), 10000, cancellationToken).ConfigureAwait(false);
            foreach (var group in rows.Where(r => r.SourcePath.StartsWith("MenuItemDisplay/", StringComparison.Ordinal) && r.SourcePath.EndsWith("?Object", StringComparison.Ordinal))
                .GroupBy(r => formById[r.TargetId], StringComparer.OrdinalIgnoreCase))
            {
                if (run.Visited.TryGetValue(group.Key, out var form))
                {
                    var menuItems = group.Select(r => ElementPath.Parse(ElementKinds.ToElementId(r.SourcePath)).ElementName).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n).ToList();
                    form.EntryNote = "Opened from " + string.Join(", ", menuItems.Take(6)) + (menuItems.Count > 6 ? " +" + (menuItems.Count - 6) + " more" : string.Empty);
                }
            }
        }

        private static void AddNotices(Run run)
        {
            var result = run.Result;
            if (result.DepthLimited)
            {
                result.Notices.Add(new Notice(NoticeLevel.Info, $"Stopped after {run.Options.MaxDepth} levels; deeper dependents are not shown."));
            }

            if (result.Truncated && result.Notices.All(n => !n.Text.StartsWith("More than", StringComparison.Ordinal)))
            {
                result.Notices.Add(new Notice(NoticeLevel.Warning, $"Stopped at {run.Options.MaxItems:N0} affected items; the list is incomplete."));
            }

            var capped = run.Visited.Values.Where(i => i.NotFollowed > 0).ToList();
            if (capped.Count > 0)
            {
                result.Notices.Add(new Notice(NoticeLevel.Info,
                    $"{capped.Count} widely used item(s) list only their first {run.Options.MaxReferencesPerItem} dependents (entry points and custom code first)."));
            }

            result.HiddenTests = run.HiddenTests.Count;
            if (run.HiddenTests.Count > 0)
            {
                result.Notices.Add(new Notice(NoticeLevel.Info, $"{run.HiddenTests.Count} test(s) in test models are hidden (Tools › Options › Xora)."));
            }
        }

        private static string Display(string id)
        {
            var (label, owner) = ImpactPaths.Describe(id);
            return ImpactPaths.KindOf(id) == ImpactPaths.ElementKind ? label + " (" + owner + ")" : owner + "." + label;
        }

        /// <summary>State of one analysis.</summary>
        private sealed class Run
        {
            private readonly Dictionary<short, string> modules;
            private readonly IModuleClassifier classifier;

            public Run(ImpactResult result, ImpactOptions options, Dictionary<short, string> modules, IModuleClassifier classifier)
            {
                Result = result;
                Options = options;
                this.modules = modules;
                this.classifier = classifier;
            }

            public ImpactResult Result { get; }

            public ImpactOptions Options { get; }

            public Dictionary<string, ImpactItem> Visited { get; } = new Dictionary<string, ImpactItem>(StringComparer.OrdinalIgnoreCase);

            public HashSet<string> HiddenTests { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            /// <summary>
            /// True when the target is in a test model: references from test models are then the target's own dependents and
            /// are neither hidden nor stopped at (tests are still found through TestCall and SysTestCase).
            /// </summary>
            public bool TargetIsTestCode { get; set; }

            /// <summary>
            /// True while the final entry points (batch classes, menu items that start classes) are added: they are what a
            /// tester needs most, so they are kept even past <see cref="ImpactOptions.MaxItems"/> (their own queries are capped).
            /// </summary>
            public bool AddingEntryPoints { get; set; }

            /// <summary>Base and interface methods reached through dispatch, waiting to be followed in a later phase.</summary>
            public List<ImpactItem> Deferred { get; } = new List<ImpactItem>();

            /// <summary>Recorded spellings of a field, enum value or part target (looked up once); empty for other targets.</summary>
            public List<string> TargetNames { get; } = new List<string>();

            public IReadOnlyList<string> NamesFor(string id) =>
                TargetNames.Count > 0 && string.Equals(id, Result.TargetId, StringComparison.OrdinalIgnoreCase) ? TargetNames : ImpactPaths.NamesFor(id);

            /// <summary>Items added per parent, for <see cref="ImpactOptions.MaxReferencesPerItem"/>.</summary>
            private readonly Dictionary<string, int> perParent = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            public string ModuleName(short id) => modules.TryGetValue(id, out var name) ? name : null;

            /// <summary>
            /// Adds (or merges into) an affected item reached from <paramref name="parent"/>. Followed items join
            /// <paramref name="next"/>. Returns the item, or null when it was not added (self reference, cap).
            /// </summary>
            public ImpactItem Add(List<ImpactItem> next, ImpactItem parent, ImpactReference reference, string module, int references, int line, Confidence confidence, string note)
            {
                if (string.Equals(reference.Id, parent.Id, StringComparison.OrdinalIgnoreCase) || !ElementPath.IsValid(reference.Id))
                {
                    return null;
                }

                if (Visited.TryGetValue(reference.Id, out var existing))
                {
                    if (existing.ViaId != null && string.Equals(existing.ViaId, parent.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        existing.References += references;
                    }

                    return existing;
                }

                perParent.TryGetValue(parent.Id, out var count);
                if (count >= Options.MaxReferencesPerItem && reference.EntryKind == null)
                {
                    parent.NotFollowed++;
                    return null;
                }

                if (Visited.Count > Options.MaxItems && !AddingEntryPoints)
                {
                    Result.Truncated = true;
                    return null;
                }

                perParent[parent.Id] = count + 1;
                var (label, owner) = ImpactPaths.Describe(reference.Id);
                var path = ElementPath.Parse(reference.Id);
                var item = new ImpactItem
                {
                    Id = reference.Id,
                    Kind = reference.Kind,
                    Label = label,
                    Owner = owner,
                    ElementKind = path.ElementKind,
                    Module = module,
                    IsCustom = module != null && classifier.IsCustom(module),
                    Depth = parent.Depth + 1,
                    ViaId = parent.Id,
                    Relation = reference.Relation,
                    Detail = reference.Detail,
                    Confidence = confidence,
                    References = references,
                    Line = line,
                    EntryKind = reference.EntryKind,
                    Note = note,
                    Follow = reference.Follow,
                };

                // Code in a form or data entity runs from that form or entity: list it as the entry point.
                if (item.Kind == ImpactPaths.MethodKind && item.EntryKind == null)
                {
                    var ownerEntry = ImpactPaths.EntryKindOf(path.ElementRootPath);
                    if (ownerEntry == ImpactPaths.EntryForm || ownerEntry == ImpactPaths.EntryEntity)
                    {
                        Visited[item.Id] = item;
                        if (item.Follow)
                        {
                            next?.Add(item);
                        }

                        Add(null, item, new ImpactReference { Id = path.ElementRootPath, Kind = ImpactPaths.ElementKind, Relation = "contains", EntryKind = ownerEntry }, module, 0, 0, Confidence.Definite, null);
                        return item;
                    }
                }

                Visited[item.Id] = item;
                if (item.Follow)
                {
                    next?.Add(item);
                }

                return item;
            }
        }
    }

    /// <summary>Limits for Impact Analysis.</summary>
    public sealed class ImpactOptions
    {
        /// <summary>Levels of dependents followed (1–12).</summary>
        public int MaxDepth { get; set; } = 8;

        /// <summary>Affected items collected before the analysis stops (50–5000).</summary>
        public int MaxItems { get; set; } = 1500;

        /// <summary>Dependents listed per item; entry points always count (20–2000).</summary>
        public int MaxReferencesPerItem { get; set; } = 250;

        /// <summary>Hide tests from test models.</summary>
        public bool ExcludeTestModels { get; set; } = true;

        public ImpactOptions Normalize() => new ImpactOptions
        {
            MaxDepth = Math.Max(1, Math.Min(12, MaxDepth)),
            MaxItems = Math.Max(50, Math.Min(5000, MaxItems)),
            MaxReferencesPerItem = Math.Max(20, Math.Min(2000, MaxReferencesPerItem)),
            ExcludeTestModels = ExcludeTestModels,
        };
    }
}
