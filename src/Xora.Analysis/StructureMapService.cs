using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Xora.Core;

namespace Xora.Analysis
{
    /// <summary>Settings for Structure Map.</summary>
    public sealed class StructureMapOptions
    {
        public const int DefaultMaxCodeLines = 400;

        /// <summary>Most lines of a method shown when its card is expanded (20–2000); longer methods end with “+N more lines”.</summary>
        public int MaxCodeLines { get; set; } = DefaultMaxCodeLines;

        /// <summary>Calls loaded when a method is expanded (10–500).</summary>
        public int MaxCalls { get; set; } = 150;

        /// <summary>Possible implementations listed under one call to an interface or abstract method (0–50).</summary>
        public int MaxImplementations { get; set; } = 12;

        // No test-model filter: Structure Map shows calls only, and production code cannot call into test models,
        // so a filter would only hide test code's own calls.
        public StructureMapOptions Normalize() => new StructureMapOptions
        {
            MaxCodeLines = Math.Max(20, Math.Min(2000, MaxCodeLines)),
            MaxCalls = Math.Max(10, Math.Min(500, MaxCalls)),
            MaxImplementations = Math.Max(0, Math.Min(50, MaxImplementations)),
        };
    }

    /// <summary>
    /// Builds Structure Maps: every method of an element in alphabetical order with a short code preview, where each
    /// method expands into the methods it calls, in the order of their first call site. Calls come from the
    /// cross-reference database (static references at the last build); code comes from the element files.
    /// </summary>
    public sealed class StructureMapService
    {
        private static readonly Regex CallInBody = new Regex(@"\{[\s\S]*?(\w\s*\(|::)", RegexOptions.CultureInvariant);

        private readonly IXRefSource xref;
        private readonly IModuleClassifier classifier;
        private readonly IMethodSourceProvider sources;
        private ModuleContext moduleContext;

        public StructureMapService(IXRefSource xref, IModuleClassifier classifier, IMethodSourceProvider sources)
        {
            this.xref = xref ?? throw new ArgumentNullException(nameof(xref));
            this.classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
            this.sources = sources;
        }

        /// <summary>
        /// Builds the map for an element path (<c>/Classes/SalesFormLetter</c>) or a method path. For a method, the map
        /// shows its element with that method already expanded.
        /// </summary>
        public async Task<StructureMap> BuildAsync(string path, StructureMapOptions options, CancellationToken cancellationToken)
        {
            options = (options ?? new StructureMapOptions()).Normalize();
            var watch = Stopwatch.StartNew();
            var target = ElementPath.Parse(path);
            var element = ElementPath.Parse(target.ElementRootPath);
            var modules = await GetModulesAsync(options, cancellationToken).ConfigureAwait(false);

            var names = ElementKinds.XRefNamesFor(element).Concat(target.IsMethod ? new[] { target.Value } : new string[0]).ToList();
            var resolved = await xref.ResolveAsync(names, cancellationToken).ConfigureAwait(false);
            var module = names.Select(n => resolved.TryGetValue(n, out var r) ? r.Module : null).FirstOrDefault(m => m != null);

            var map = new StructureMap { FocusId = element.Value, SelectedId = target.IsMethod ? target.Value : null };
            var root = new StructureNode
            {
                Id = element.Value,
                Label = element.ElementName,
                Owner = element.ElementKindDisplay,
                Kind = "element",
                ElementKind = element.ElementKind,
                Module = module,
                IsCustom = classifier.IsCustom(module),
            };

            var source = sources?.GetElementSource(element, module);
            List<StructureNode> methods;
            if (source != null)
            {
                if (source.Declaration != null)
                {
                    ApplyCode(root, source.Declaration, options);
                }

                methods = source.Methods.Select(m => CreateMethod(ElementPath.Parse(m.Path), module, m.Source, options)).ToList();
            }
            else
            {
                var paths = await xref.GetMethodPathsAsync(element.Value, cancellationToken).ConfigureAwait(false);
                methods = paths.Where(p => ElementPath.TryParse(p, out var parsed) && parsed.IsMethod)
                    .Select(p => CreateMethod(ElementPath.Parse(p), module, null, options)).ToList();
                map.Notices.Add(new Notice(NoticeLevel.Warning,
                    $"The source file of {element.ElementName} was not found in the metadata folders. Methods are listed from the cross-reference database, without code."));
            }

            if (target.IsMethod && !methods.Any(m => SamePath(m.Id, target.Value)))
            {
                methods.Add(CreateMethod(target, module, null, options));
                map.Notices.Add(new Notice(NoticeLevel.Warning, $"{target.Display} was not found in the source of {element.ElementName}."));
            }

            // Root-level methods first, then nested form members grouped by owner; alphabetical within each.
            methods = methods
                .OrderBy(m => ElementPath.Parse(m.Id).InnerSegments.Count == 0 ? 0 : 1)
                .ThenBy(m => m.Owner, StringComparer.OrdinalIgnoreCase)
                .ThenBy(m => m.Label, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var sourceByPath = (source?.Methods ?? new MethodSource[0])
                .GroupBy(m => m.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Source, StringComparer.OrdinalIgnoreCase);
            await CountCallsAsync(methods, null, n => sourceByPath.TryGetValue(n.Id, out var code) && CallInBody.IsMatch(code), modules, cancellationToken).ConfigureAwait(false);
            root.Children = methods;
            root.ChildrenTotal = methods.Count;

            if (target.IsMethod)
            {
                await LoadCallsAsync(methods.First(m => SamePath(m.Id, target.Value)), modules, options, cancellationToken).ConfigureAwait(false);
            }

            map.Root = root;
            map.Counters["methods"] = methods.Count;
            map.Counters["withSource"] = methods.Count(m => m.HasSource);
            map.ElapsedMilliseconds = watch.ElapsedMilliseconds;
            return map;
        }

        /// <summary>Kinds of links between path steps that are not recorded calls (Impact relations), with the card label.</summary>
        public static readonly IReadOnlyDictionary<string, string> PathLinks = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["dispatch"] = "implements",
            ["wrapped by"] = "wraps",
            ["triggers"] = "handles",
        };

        /// <summary>
        /// Flow of a path from Impact: the element of the first method, with each method on the path expanded into its calls
        /// down to the last one. <paramref name="links"/>[i] says how method i+1 is reached from method i (an Impact relation:
        /// <c>calls</c>, <c>dispatch</c>, <c>wrapped by</c>, <c>triggers</c>, …). A step that is not among the recorded calls
        /// (a base/interface call, a CoC wrapper, an event handler) is inserted under its parent and labelled as such.
        /// </summary>
        public async Task<StructureMap> BuildPathAsync(IReadOnlyList<string> methodIds, IReadOnlyList<string> links, StructureMapOptions options, CancellationToken cancellationToken)
        {
            options = (options ?? new StructureMapOptions()).Normalize();
            var watch = Stopwatch.StartNew();
            var ids = (methodIds ?? new string[0]).Where(id => ElementPath.TryParse(id, out var p) && p.IsMethod).ToList();
            if (ids.Count == 0)
            {
                throw new ArgumentException("A path needs at least one method.", nameof(methodIds));
            }

            var map = await BuildAsync(ids[0], options, cancellationToken).ConfigureAwait(false);
            var node = map.Root.Children?.FirstOrDefault(m => SamePath(m.Id, ids[0]));
            if (node == null)
            {
                return map;
            }

            map.PathIds.Add(node.Id);
            var modules = await GetModulesAsync(options, cancellationToken).ConfigureAwait(false);
            for (var i = 1; i < ids.Count; i++)
            {
                if (node.Children == null)
                {
                    await LoadCallsAsync(node, modules, options, cancellationToken).ConfigureAwait(false);
                }

                var next = node.Children.FirstOrDefault(c => SamePath(c.Id, ids[i]));
                if (next == null)
                {
                    var link = links != null && i - 1 < links.Count ? links[i - 1] : null;
                    var path = ElementPath.Parse(ids[i]);
                    var parent = ElementPath.Parse(node.Id);
                    next = CreateMethod(path, null, FindSource(path, null), options);
                    next.PathLink = link != null && PathLinks.TryGetValue(link, out var label) ? label : null;
                    if (next.PathLink == "implements")
                    {
                        next.ImplementsId = node.Id;
                    }

                    next.Note = next.PathLink == "implements" ? $"Runs when {parent.Display} is called on a {path.OwnerDisplay} object (base-class or interface call; possible, not certain)."
                        : next.PathLink == "wraps" ? $"Chain of Command wrapper of {parent.Display}: it runs around it and calls next."
                        : next.PathLink == "handles" ? $"Event handler subscribed to {parent.Display}: it runs when {parent.Display} runs."
                        : $"Reached from {parent.Display} in Impact, but not a recorded call of it.";
                    node.Children.Insert(0, next);
                }

                map.PathIds.Add(next.Id);
                node = next;
            }

            // The last card shows its own call count like any other card.
            await CountCallsAsync(new[] { node }, null, null, modules, cancellationToken).ConfigureAwait(false);
            map.ElapsedMilliseconds = watch.ElapsedMilliseconds;
            return map;
        }

        /// <summary>Loads the methods called by <paramref name="methodPath"/>, ordered by their first call site.</summary>
        public async Task<StructureNode> ExpandAsync(string methodPath, StructureMapOptions options, CancellationToken cancellationToken)
        {
            options = (options ?? new StructureMapOptions()).Normalize();
            var path = ElementPath.Parse(methodPath);
            var modules = await GetModulesAsync(options, cancellationToken).ConfigureAwait(false);
            var node = CreateMethod(path, null, null, options);
            await LoadCallsAsync(node, modules, options, cancellationToken).ConfigureAwait(false);
            return node;
        }

        private async Task LoadCallsAsync(StructureNode node, ModuleContext modules, StructureMapOptions options, CancellationToken cancellationToken)
        {
            node.Children = new List<StructureNode>();
            var resolved = await xref.ResolveAsync(new[] { node.Id }, cancellationToken).ConfigureAwait(false);
            if (!resolved.TryGetValue(node.Id, out var name))
            {
                node.Calls = -1;
                node.Note = "Not in the cross-reference database. Build the model with cross-references to see its calls.";
                return;
            }

            var links = await xref.GetLinksAsync(new LinkQuery
            {
                AnchorIds = new[] { name.Id },
                Direction = Direction.Downstream,
                Kind = ReferenceKind.MethodCall,
                MethodsOnly = true,
                Limit = options.MaxCalls,
                PreferredModuleIds = modules.Preferred,
            }, cancellationToken).ConfigureAwait(false);

            var known = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var link in links.OrderBy(l => l.FirstLine).ThenBy(l => l.OtherPath, StringComparer.OrdinalIgnoreCase))
            {
                if (!ElementPath.TryParse(link.OtherPath, out var callee) || !callee.IsMethod || known.ContainsKey(callee.Value))
                {
                    continue;
                }

                var module = modules.Name(link.OtherModuleId);
                var child = CreateMethod(callee, module, FindSource(callee, module), options);
                child.Line = link.FirstLine;
                child.References = link.References;
                if (!child.HasSource)
                {
                    child.Note = "No X++ source found: a kernel or system method, or its element file is not in the metadata folders.";
                }

                node.Children.Add(child);
                known[callee.Value] = link.OtherId;
            }

            await AddImplementationsAsync(node, known, modules, options, cancellationToken).ConfigureAwait(false);
            await CountCallsAsync(node.Children, known, null, modules, cancellationToken).ConfigureAwait(false);
            node.ChildrenTotal = links.Select(l => l.Total).FirstOrDefault();
            node.Calls = node.ChildrenTotal;
        }

        /// <summary>
        /// A call to an interface method or an abstract method has no code of its own: the code that runs is one of its
        /// implementations (recorded MethodOverride). They are listed right after the call, marked as possible — which one
        /// runs depends on the object at runtime. Custom code first.
        /// </summary>
        private async Task AddImplementationsAsync(StructureNode node, Dictionary<string, int> known, ModuleContext modules, StructureMapOptions options,
            CancellationToken cancellationToken)
        {
            if (options.MaxImplementations == 0)
            {
                return;
            }

            var abstractCalls = node.Children.Where(c => c.ImplementsId == null && known.ContainsKey(c.Id) && IsInterfaceOrAbstract(c)).ToList();
            if (abstractCalls.Count == 0)
            {
                return;
            }

            var links = await xref.GetLinksAsync(new LinkQuery
            {
                AnchorIds = abstractCalls.Select(c => known[c.Id]).Distinct().ToList(),
                Direction = Direction.Upstream,
                Kind = ReferenceKind.MethodOverride,
                Limit = options.MaxImplementations,
                PreferredModuleIds = modules.Preferred,
            }, cancellationToken).ConfigureAwait(false);

            foreach (var call in abstractCalls)
            {
                var id = known[call.Id];
                var implementations = links.Where(l => l.AnchorId == id).ToList();
                if (implementations.Count == 0)
                {
                    continue;
                }

                var total = implementations[0].Total;
                var callPath = ElementPath.Parse(call.Id);
                call.Note = $"{callPath.Display} has no code of its own: one of its {total} implementation{(total == 1 ? string.Empty : "s")} runs, depending on the object at runtime" +
                            (total > implementations.Count ? $" (the first {implementations.Count} are listed, custom code first)." : ".");
                var at = node.Children.IndexOf(call) + 1;
                foreach (var link in implementations)
                {
                    if (!ElementPath.TryParse(link.OtherPath, out var impl) || !impl.IsMethod || node.Children.Any(c => SamePath(c.Id, impl.Value)))
                    {
                        continue;
                    }

                    var module = modules.Name(link.OtherModuleId);
                    var child = CreateMethod(impl, module, FindSource(impl, module), options);
                    child.Line = call.Line;
                    child.ImplementsId = call.Id;
                    child.Note = $"Possible implementation of {callPath.Display}: it runs when the object is a {impl.OwnerDisplay} (not certain).";
                    node.Children.Insert(at++, child);
                }
            }
        }

        /// <summary>True for a method declared abstract, or a method of an interface (from its source).</summary>
        private bool IsInterfaceOrAbstract(StructureNode call)
        {
            if (call.Signature?.Modifiers?.Contains("abstract") == true)
            {
                return true;
            }

            if (!ElementPath.TryParse(call.Id, out var path) || path.Root != "Classes")
            {
                return false;
            }

            var element = sources?.GetElementSource(ElementPath.Parse(path.ElementRootPath), call.Module);
            var header = element?.Declaration == null ? null : MethodSignature.DeclarationHeader(element.Declaration);
            return header != null && Regex.IsMatch(header, @"\binterface\b", RegexOptions.CultureInvariant);
        }

        /// <summary>
        /// Sets <see cref="StructureNode.Calls"/> for many methods with one batched query. Methods without a
        /// cross-reference row get 0 calls, or -1 (unknown) when <paramref name="mayCall"/> says their code calls something.
        /// </summary>
        private async Task CountCallsAsync(IReadOnlyList<StructureNode> nodes, IDictionary<string, int> knownIds, Func<StructureNode, bool> mayCall,
            ModuleContext modules, CancellationToken cancellationToken)
        {
            if (nodes.Count == 0)
            {
                return;
            }

            var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (knownIds != null)
            {
                foreach (var pair in knownIds)
                {
                    ids[pair.Key] = pair.Value;
                }
            }

            var unknown = nodes.Select(n => n.Id).Where(id => !ids.ContainsKey(id)).ToList();
            if (unknown.Count > 0)
            {
                foreach (var name in (await xref.ResolveAsync(unknown, cancellationToken).ConfigureAwait(false)).Values)
                {
                    ids[name.Path] = name.Id;
                }
            }

            var totals = new Dictionary<int, int>();
            if (ids.Count > 0)
            {
                var links = await xref.GetLinksAsync(new LinkQuery
                {
                    AnchorIds = ids.Values.Distinct().ToList(),
                    Direction = Direction.Downstream,
                    Kind = ReferenceKind.MethodCall,
                    MethodsOnly = true,
                    Limit = 1,
                }, cancellationToken).ConfigureAwait(false);
                foreach (var link in links)
                {
                    totals[link.AnchorId] = link.Total;
                }
            }

            foreach (var node in nodes)
            {
                if (ids.TryGetValue(node.Id, out var id))
                {
                    node.Calls = totals.TryGetValue(id, out var total) ? total : 0;
                }
                else
                {
                    // Methods without any reference have no cross-reference row at all; only flag those that seem to call something.
                    node.Calls = mayCall == null || mayCall(node) ? -1 : 0;
                    if (node.Calls < 0 && node.Note == null)
                    {
                        node.Note = "Not in the cross-reference database. Build the model with cross-references to see its calls.";
                    }
                }
            }
        }

        private string FindSource(ElementPath method, string module)
        {
            var element = sources?.GetElementSource(ElementPath.Parse(method.ElementRootPath), module);
            return element?.Methods.FirstOrDefault(m => SamePath(m.Path, method.Value))?.Source;
        }

        private StructureNode CreateMethod(ElementPath path, string module, string source, StructureMapOptions options)
        {
            var node = new StructureNode
            {
                Id = path.Value,
                Label = path.MethodName,
                Owner = path.OwnerDisplay,
                Kind = "method",
                ElementKind = path.ElementKind,
                Module = module,
                IsCustom = classifier.IsCustom(module),
            };

            if (source != null)
            {
                ApplyCode(node, source, options);
            }

            return node;
        }

        private static void ApplyCode(StructureNode node, string source, StructureMapOptions options)
        {
            var code = CodePreview.Create(source, options.MaxCodeLines);
            node.Code = code.Lines;
            node.CodeLines = code.TotalLines;
            node.HasSource = true;
            if (node.Kind == "element")
            {
                node.Header = MethodSignature.DeclarationHeader(source);
            }
            else
            {
                node.Signature = MethodSignature.Parse(source);
            }
        }

        private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private async Task<ModuleContext> GetModulesAsync(StructureMapOptions options, CancellationToken cancellationToken)
        {
            if (moduleContext == null)
            {
                var modules = await xref.GetModulesAsync(cancellationToken).ConfigureAwait(false);
                moduleContext = new ModuleContext(modules, classifier);
            }

            return moduleContext;
        }
    }
}
