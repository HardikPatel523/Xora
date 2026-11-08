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

        // No test-model filter: Structure Map shows calls only, and production code cannot call into test models,
        // so a filter would only hide test code's own calls.
        public StructureMapOptions Normalize() => new StructureMapOptions
        {
            MaxCodeLines = Math.Max(20, Math.Min(2000, MaxCodeLines)),
            MaxCalls = Math.Max(10, Math.Min(500, MaxCalls)),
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

            await CountCallsAsync(node.Children, known, null, modules, cancellationToken).ConfigureAwait(false);
            node.ChildrenTotal = links.Select(l => l.Total).FirstOrDefault();
            node.Calls = node.ChildrenTotal;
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
