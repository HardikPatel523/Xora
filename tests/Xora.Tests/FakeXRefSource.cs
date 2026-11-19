using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xora.Core;
using Xora.XRef;

namespace Xora.Tests
{
    /// <summary>In-memory cross-reference store with the same semantics as the SQL queries in XRefSql.</summary>
    internal sealed class FakeXRefSource : IXRefSource
    {
        private readonly List<XRefName> names = new List<XRefName>();
        private readonly List<(int source, int target, ReferenceKind kind, int line)> references = new List<(int, int, ReferenceKind, int)>();
        private readonly List<XRefModule> modules = new List<XRefModule>();

        public string Description => "fake";

        public int Queries { get; private set; }

        public short Module(string name)
        {
            var existing = modules.FirstOrDefault(m => m.Name == name);
            if (existing != null)
            {
                return existing.Id;
            }

            var module = new XRefModule { Id = (short)(modules.Count + 1), Name = name };
            modules.Add(module);
            return module.Id;
        }

        public int Name(string path, string module = "ApplicationSuite")
        {
            var existing = names.FirstOrDefault(n => n.Path == path);
            if (existing != null)
            {
                return existing.Id;
            }

            var moduleId = Module(module);
            var name = new XRefName { Id = names.Count + 1, Path = path, ModuleId = moduleId, Module = module };
            names.Add(name);
            return name.Id;
        }

        public FakeXRefSource Ref(string source, string target, ReferenceKind kind = ReferenceKind.MethodCall, int line = 10, string sourceModule = "ApplicationSuite")
        {
            references.Add((Name(source, sourceModule), Name(target), kind, line));
            return this;
        }

        /// <summary>[ExtensionOf(classStr(element))] on extensionClass.</summary>
        public FakeXRefSource Extension(string extensionClass, string element, string module = "ApplicationSuite")
        {
            Ref(extensionClass, SqlXRefSource.ExtensionOfPath, ReferenceKind.Attribute, 3, module);
            Ref(extensionClass, element, ReferenceKind.TypeReference, 3, module);
            return this;
        }

        /// <summary>[PreHandlerFor(classStr(..), methodStr(.., m))] on handler.</summary>
        public FakeXRefSource Handler(string handler, string target, string attribute = "/Classes/PreHandlerFor", int line = 20)
        {
            Ref(handler, attribute, ReferenceKind.Attribute, line);
            Ref(handler, target, ReferenceKind.MethodCall, line);
            return this;
        }

        public Task<XRefStatus> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new XRefStatus { Available = true, SchemaVersion = "1.0.0.10", SchemaVersionKnown = true });

        public Task<IReadOnlyList<XRefModule>> GetModulesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<XRefModule>>(modules.ToList());

        public Task<IReadOnlyDictionary<string, XRefName>> ResolveAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken)
        {
            Queries++;
            var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            IReadOnlyDictionary<string, XRefName> result = names.Where(n => set.Contains(n.Path)).ToDictionary(n => n.Path, StringComparer.OrdinalIgnoreCase);
            return Task.FromResult(result);
        }

        public Task<XRefUsage> GetUsageAsync(IReadOnlyCollection<int> ids, int maxSourcesPerTarget, CancellationToken cancellationToken)
        {
            Queries++;
            var usage = new XRefUsage();
            var set = new HashSet<int>(ids);
            foreach (var group in references.Where(r => set.Contains(r.target) && r.source != r.target && r.kind != ReferenceKind.Tag)
                         .Select(r => (r.target, r.source)).Distinct().GroupBy(r => r.target))
            {
                usage.Sources[group.Key] = group.OrderBy(r => r.source).Take(maxSourcesPerTarget).Select(r => names[r.source - 1]).ToList();
            }

            foreach (var r in references.Where(r => set.Contains(r.source)))
            {
                if (r.kind == ReferenceKind.MethodOverride)
                {
                    usage.Overriding.Add(r.source);
                }
                else if (r.kind == ReferenceKind.Attribute)
                {
                    usage.Attributed.Add(r.source);
                }
            }

            return Task.FromResult(usage);
        }

        public Task<IReadOnlyList<XRefLink>> GetLinksAsync(LinkQuery query, CancellationToken cancellationToken)
        {
            Queries++;
            var upstream = query.Direction == Direction.Upstream;
            var excluded = new HashSet<short>(query.ExcludedModuleIds ?? new short[0]);
            var preferred = new HashSet<short>(query.PreferredModuleIds ?? new short[0]);
            var result = new List<XRefLink>();
            foreach (var anchor in query.AnchorIds.Distinct())
            {
                var rows = references
                    .Where(r => r.kind == query.Kind && (upstream ? r.target : r.source) == anchor)
                    .GroupBy(r => upstream ? r.source : r.target)
                    .Select(g => new { Other = names[g.Key - 1], Refs = g.Count(), FirstLine = g.Min(r => r.line) })
                    .Where(x => !excluded.Contains(x.Other.ModuleId))
                    .Where(x => !query.MethodsOnly || x.Other.Path.Contains("/Methods/"))
                    .ToList();
                var ordered = upstream
                    ? rows.OrderBy(x => preferred.Contains(x.Other.ModuleId) ? 0 : 1).ThenBy(x => x.Other.Path, StringComparer.Ordinal)
                    : rows.OrderBy(x => x.FirstLine).ThenBy(x => x.Other.Path, StringComparer.Ordinal);
                result.AddRange(ordered.Skip(query.Offset).Take(query.Limit).Select(x => new XRefLink
                {
                    AnchorId = anchor,
                    OtherId = x.Other.Id,
                    OtherPath = x.Other.Path,
                    OtherModuleId = x.Other.ModuleId,
                    References = x.Refs,
                    FirstLine = x.FirstLine,
                    Total = rows.Count,
                }));
            }

            return Task.FromResult<IReadOnlyList<XRefLink>>(result);
        }

        public Task<IReadOnlyList<XRefCoLocatedAttribute>> GetCoLocatedAttributesAsync(IReadOnlyCollection<int> ids, Direction direction, IReadOnlyCollection<string> attributePaths, CancellationToken cancellationToken)
        {
            Queries++;
            var attributes = new HashSet<int>(names.Where(n => attributePaths.Contains(n.Path)).Select(n => n.Id));
            var idSet = new HashSet<int>(ids);
            var result =
                from r7 in references
                where r7.kind == ReferenceKind.Attribute && attributes.Contains(r7.target)
                from r1 in references
                where r1.kind == ReferenceKind.MethodCall && r1.source == r7.source && r1.line == r7.line
                where idSet.Contains(direction == Direction.Upstream ? r1.target : r1.source)
                select new XRefCoLocatedAttribute
                {
                    SourceId = r1.source,
                    TargetId = r1.target,
                    AttributePath = names[r7.target - 1].Path,
                    SourcePath = names[r1.source - 1].Path,
                    TargetPath = names[r1.target - 1].Path,
                    SourceModuleId = names[r1.source - 1].ModuleId,
                    TargetModuleId = names[r1.target - 1].ModuleId,
                    Line = r1.line,
                };
            return Task.FromResult<IReadOnlyList<XRefCoLocatedAttribute>>(result.ToList());
        }

        public Task<IReadOnlyList<XRefExtension>> GetExtensionsAsync(IReadOnlyCollection<string> extendedElementPaths, IReadOnlyCollection<string> extensionClassPaths, CancellationToken cancellationToken)
        {
            Queries++;
            var extensionOf = names.FirstOrDefault(n => n.Path == SqlXRefSource.ExtensionOfPath)?.Id ?? -1;
            var elements = new HashSet<string>(extendedElementPaths ?? new string[0], StringComparer.OrdinalIgnoreCase);
            var classes = new HashSet<string>(extensionClassPaths ?? new string[0], StringComparer.OrdinalIgnoreCase);
            var result =
                from e in references
                where e.kind == ReferenceKind.Attribute && e.target == extensionOf
                from t in references
                where t.kind == ReferenceKind.TypeReference && t.source == e.source && t.line == e.line
                let cls = names[e.source - 1].Path
                let tgt = names[t.target - 1].Path
                where elements.Contains(tgt) || classes.Contains(cls)
                select new XRefExtension { ExtensionClassPath = cls, ExtendedElementPath = tgt };
            return Task.FromResult<IReadOnlyList<XRefExtension>>(result.ToList());
        }

        public Task<IReadOnlyList<string>> GetMethodPathsAsync(string ownerPath, CancellationToken cancellationToken)
        {
            var prefix = ownerPath + "/Methods/";
            return Task.FromResult<IReadOnlyList<string>>(names.Where(n => n.Path.StartsWith(prefix) && n.Path.IndexOf('/', prefix.Length) < 0).Select(n => n.Path).ToList());
        }

        public Task<IReadOnlyList<XRefName>> SearchMethodsAsync(string query, int maxResults, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<XRefName>>(names.Where(n => n.Path.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).Take(maxResults).ToList());

        public Task<IReadOnlyList<XRefElementLink>> GetElementLinksAsync(IReadOnlyCollection<string> elementNames, Direction direction, CancellationToken cancellationToken)
        {
            Queries++;
            var set = new HashSet<string>(elementNames, StringComparer.OrdinalIgnoreCase);
            bool IsElementOrMember(string path) => set.Contains(path) || set.Any(n => path.StartsWith(n + "/", StringComparison.OrdinalIgnoreCase));
            var rows = new List<(string cat, string owner, short module)>();
            foreach (var r in references)
            {
                var source = names[r.source - 1];
                var target = names[r.target - 1];
                if (direction == Direction.Upstream && set.Contains(target.Path))
                {
                    var p = source.Path;
                    var cat = r.kind == ReferenceKind.ClassExtended ? "derived"
                        : r.kind == ReferenceKind.InterfaceImplementation ? "implementers"
                        : p.StartsWith("Table/") && p.Contains("/TableRelation") ? "relationsFrom"
                        : !p.StartsWith("/") && p.Contains("Extension/") ? "extensions"
                        : p.StartsWith("Form/") ? "forms"
                        : p.StartsWith("/") ? "code" : "metadata";
                    rows.Add((cat, p, source.ModuleId));
                }
                else if (direction == Direction.Downstream && IsElementOrMember(source.Path) && r.kind != ReferenceKind.Attribute)
                {
                    var t = target.Path;
                    var cat = r.kind == ReferenceKind.ClassExtended ? "base"
                        : r.kind == ReferenceKind.InterfaceImplementation ? "interfaces"
                        : source.Path.Contains("/TableRelation") && t.StartsWith("Table/") ? "relationsTo"
                        : t.StartsWith("/Edts/") || t.StartsWith("/Enums/") || t.StartsWith("Enum/") ? "types"
                        : "uses";
                    if (!set.Contains(ElementOwner(t)))
                    {
                        rows.Add((cat, t, target.ModuleId));
                    }
                }
            }

            IReadOnlyList<XRefElementLink> result = rows
                .GroupBy(x => (x.cat, owner: ElementOwner(x.owner)))
                .Where(g => !set.Contains(g.Key.owner))
                .Select(g => new XRefElementLink { Category = g.Key.cat, OwnerPath = g.Key.owner, ModuleId = g.Min(x => x.module), References = g.Count() })
                .ToList();
            return Task.FromResult(result);
        }

        public Task<IReadOnlyList<XRefCoLocatedAttribute>> GetElementHandlersAsync(string elementCodePath, IReadOnlyCollection<string> attributePaths, CancellationToken cancellationToken)
        {
            var attributes = new HashSet<int>(names.Where(n => attributePaths.Contains(n.Path)).Select(n => n.Id));
            var result =
                from r7 in references
                where r7.kind == ReferenceKind.Attribute && attributes.Contains(r7.target)
                from r1 in references
                where (r1.kind == ReferenceKind.MethodCall || r1.kind == ReferenceKind.TypeReference) && r1.source == r7.source && r1.line == r7.line
                let t = names[r1.target - 1].Path
                where t == elementCodePath || t.StartsWith(elementCodePath + "/")
                select new XRefCoLocatedAttribute
                {
                    SourceId = r1.source,
                    TargetId = r1.target,
                    AttributePath = names[r7.target - 1].Path,
                    SourcePath = names[r1.source - 1].Path,
                    TargetPath = t,
                    SourceModuleId = names[r1.source - 1].ModuleId,
                    Line = r1.line,
                };
            return Task.FromResult<IReadOnlyList<XRefCoLocatedAttribute>>(result.ToList());
        }

        public Task<IReadOnlyList<XRefName>> GetNamesByPrefixAsync(string prefix, int maxResults, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<XRefName>>(names.Where(n => n.Path.StartsWith(prefix) && n.Path.IndexOf('/', prefix.Length) < 0).Take(maxResults).ToList());

        public Task<IReadOnlyList<XRefName>> SearchElementsAsync(string prefix, int maxResults, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<XRefName>>(names
                .Where(n => ElementOwner(n.Path) == n.Path && n.Path.Split('/').Last().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Take(maxResults).ToList());

        public Task<IReadOnlyList<XRefReference>> GetReferencesBetweenAsync(IReadOnlyCollection<string> sourceNames, IReadOnlyCollection<string> targetNames,
            int maxResults, CancellationToken cancellationToken)
        {
            bool Matches(IReadOnlyCollection<string> set, string path) => set.Any(n => path == n || path.StartsWith(n + "/", StringComparison.OrdinalIgnoreCase));
            IReadOnlyList<XRefReference> result = references
                .Where(r => Matches(sourceNames, names[r.source - 1].Path) && Matches(targetNames, names[r.target - 1].Path))
                .GroupBy(r => (s: names[r.source - 1].Path, t: names[r.target - 1].Path, r.kind))
                .Select(g => new XRefReference { SourcePath = g.Key.s, TargetPath = g.Key.t, Kind = g.Key.kind, Line = g.Min(r => r.line), References = g.Count() })
                .OrderBy(x => x.SourcePath).ThenBy(x => x.Line)
                .Take(maxResults)
                .ToList();
            return Task.FromResult(result);
        }

        public Task<IReadOnlyList<XRefReferencing>> GetReferencingAsync(IReadOnlyCollection<int> targetIds, int maxRows, CancellationToken cancellationToken)
        {
            Queries++;
            var set = new HashSet<int>(targetIds);
            IReadOnlyList<XRefReferencing> result = references
                .Where(r => set.Contains(r.target) && r.kind != ReferenceKind.Tag)
                .GroupBy(r => (r.target, r.source, r.kind))
                .Select(g => new XRefReferencing
                {
                    TargetId = g.Key.target,
                    SourceId = g.Key.source,
                    Kind = g.Key.kind,
                    References = g.Count(),
                    FirstLine = g.Min(r => r.line),
                    SourcePath = names[g.Key.source - 1].Path,
                    SourceModuleId = names[g.Key.source - 1].ModuleId,
                })
                .OrderBy(x => x.TargetId).ThenBy(x => x.SourcePath, StringComparer.Ordinal)
                .Take(maxRows)
                .ToList();
            return Task.FromResult(result);
        }

        public Task<IReadOnlyList<XRefName>> FindNamesEndingWithAsync(IReadOnlyCollection<string> elementNames, string lastSegment, int maxResults, CancellationToken cancellationToken)
        {
            Queries++;
            IReadOnlyList<XRefName> result = names
                .Where(n => n.Path.IndexOf('?') < 0 && n.Path.EndsWith("/" + lastSegment, StringComparison.OrdinalIgnoreCase) &&
                            elementNames.Any(e => n.Path.StartsWith(e + "/", StringComparison.OrdinalIgnoreCase)))
                .Take(maxResults)
                .ToList();
            return Task.FromResult(result);
        }

        private static string ElementOwner(string path)
        {
            var segments = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var owner = segments.Length < 2 ? path : (path.StartsWith("/") ? "/" : string.Empty) + segments[0] + "/" + segments[1];
            var q = owner.IndexOf('?');
            return q >= 0 ? owner.Substring(0, q) : owner;
        }
    }

    internal sealed class FakeClassifier : IModuleClassifier
    {
        public HashSet<string> Custom { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Contoso" };

        public bool IsCustom(string module) => Custom.Contains(module ?? string.Empty);

        public bool IsTest(string module) => (module ?? string.Empty).IndexOf("Test", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    internal sealed class FakeSourceMethods : ISourceMethodProvider
    {
        public Dictionary<string, string[]> Methods { get; } = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<string> GetMethodNames(ElementPath path, string module) =>
            Methods.TryGetValue(path.ElementRootPath, out var list) ? list : null;

        public IReadOnlyList<string> GetMethodNamesWithCalls(ElementPath path, string module) => GetMethodNames(path, module);
    }
}

