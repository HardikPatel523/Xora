using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Xora.Core;
using Xora.Metadata;

namespace Xora.Analysis.Performance
{
    /// <summary>
    /// Unused code: methods (of classes and tables) and classes in the scanned scope that nothing references in the
    /// cross-reference database, plus methods referenced only from test models. Methods that code outside the database can
    /// reach are left out and counted, never reported: overrides and interface implementations (base types read from
    /// metadata, plus recorded MethodOverride references), Chain of Command wrappers, methods with attributes (event
    /// handlers, data members, service operations, tests), delegates and kernel/framework entry points (main, new, insert,
    /// validateWrite, …). What remains can still be called dynamically (reflection by name, SysExtension); every finding says so.
    /// </summary>
    public sealed class UnusedCodeService
    {
        /// <summary>Referencing names read per target; a target with this many is treated as used without further checks.</summary>
        public const int SourcesPerTarget = 20;

        /// <summary>Most unused-code findings returned (the most certain first); the summary keeps the full count.</summary>
        public int MaxFindings { get; set; } = 5000;

        private const int Chunk = 2000;

        /// <summary>Methods of the kernel's Common table (or table framework) that the kernel or forms call by themselves.</summary>
        private static readonly HashSet<string> KernelTableMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "insert", "update", "delete", "doInsert", "doUpdate", "doDelete", "write", "initValue", "validateWrite", "validateDelete",
            "validateField", "validateFieldValue", "modifiedField", "modifiedFieldValue", "aosValidateInsert", "aosValidateUpdate",
            "aosValidateDelete", "aosValidateRead", "postLoad", "caption", "toolTipRecord", "toolTipField", "renamePrimaryKey",
            "reread", "clear", "merge", "defaultField", "defaultRow", "getDefaultingDependencies", "helpField", "isFormDataSource",
            "data", "dataSource", "orig", "equal", "toString", "canSubmitToWorkflow", "cascadeDeleteRecord", "checkRestrictedDeleteActions",
            "initFromCommon", "xRecord", "isTmp", "setTmp", "dataAreaId", "company", "summaryFields", "titleFields", "new", "finalize",
            "classDeclaration", "TypeNew",

            // Data entity framework (called by the entity runtime and data management).
            "insertEntityDataSource", "updateEntityDataSource", "deleteEntityDataSource", "initializeEntityDataSource",
            "mapEntityToDataSource", "mapDataSourceToEntity", "persistEntity", "postTargetProcess", "preTargetProcess",
            "postGetStagingData", "copyCustomStagingToTarget", "copyCustomTargetToStaging", "defaultCTQuery", "validateEntity",
            "getFieldsToBeConsideredForBlankCheck", "skipBlankValidationForField", "initValueEntityDataSource", "findEntityDataSource",
            "getDataSourceDisplayName", "updateStagingRecordsWithTargetRecId", "postLoadEntity",
        };

        /// <summary>Methods of the kernel's Object class, the class declaration and the static constructor.</summary>
        private static readonly HashSet<string> KernelClassMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "new", "finalize", "toString", "equal", "classDeclaration", "getTimeOutTimerHandle", "handle", "notify", "notifyAll",
            "objectOnServer", "owner", "setTimeOut", "usageCount", "wait", "xml", "hashCode", "TypeNew",
        };

        /// <summary>
        /// Static methods the runtime or framework calls by name: main (menu items, batch), description (RunBase/SysOperation
        /// captions) and TypeNew (the X++ static constructor).
        /// </summary>
        private static readonly HashSet<string> FrameworkStaticMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "main", "description", "TypeNew" };

        public const string ReasonAttribute = "Has an attribute (event handler, data member, service operation, test, …)";
        public const string ReasonDelegate = "Delegate (an extension point for subscribers)";
        public const string ReasonKernel = "Kernel or framework method (main, new, insert, validateWrite, …)";
        public const string ReasonOverride = "Overrides or implements a base class or interface method";
        public const string ReasonUnresolvedBase = "Base class or interface not found in metadata";
        public const string ReasonWrapper = "Chain of Command wrapper";
        public const string ReasonOtherExtension = "In an extension of a form, data source, control, view or entity";
        public const string ReasonRegistered = "Static method of a class created by name (menu item, classNum stored in data, …)";
        public const string ReasonService = "Service operation (AxService)";

        /// <summary>Metadata folders whose elements name classes the runtime creates by name.</summary>
        private static readonly string[] EntryPointFolders =
        {
            "AxMenuItemAction", "AxMenuItemDisplay", "AxMenuItemOutput", "AxService", "AxWorkflowType", "AxWorkflowApproval",
            "AxWorkflowTask", "AxWorkflowAutomatedTask", "AxWorkflowHierarchyProvider", "AxWorkflowParticipantProvider",
            "AxWorkflowDueDateProvider", "AxTile",
        };

        private static readonly System.Text.RegularExpressions.Regex XmlValue =
            new System.Text.RegularExpressions.Regex(@">([A-Za-z_][A-Za-z0-9_]*)<", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        internal sealed class MetadataUse
        {
            /// <summary>For example <c>menu item CsCbiManualProcessDirect</c>.</summary>
            public string Display { get; set; }

            public bool IsService { get; set; }

            /// <summary>Every element value in the file (service operation names among them).</summary>
            public HashSet<string> Values { get; set; }
        }

        /// <summary>
        /// Classes in scope named by menu items, services, workflow elements or tiles of the custom (non-Microsoft) models:
        /// class name → the first such element. Values are matched as whole XML element values (e.g. &lt;Object&gt;, &lt;Class&gt;).
        /// </summary>
        private Dictionary<string, MetadataUse> LoadMetadataEntryPoints(CancellationToken cancellationToken)
        {
            var uses = new Dictionary<string, MetadataUse>(StringComparer.OrdinalIgnoreCase);
            var classNames = new HashSet<string>(classesInScope.Values.Where(e => e.Kind == "Class").Select(e => e.Name), StringComparer.OrdinalIgnoreCase);
            if (classNames.Count == 0)
            {
                return uses;
            }

            foreach (var model in repository.Catalog.Packages.SelectMany(p => p.Models).Where(m => !m.IsMicrosoft))
            {
                foreach (var folder in EntryPointFolders)
                {
                    foreach (var file in AxMetadataRepository.ElementFiles(model, folder))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string text;
                        try
                        {
                            text = File.ReadAllText(file);
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            continue;
                        }

                        var values = new HashSet<string>(XmlValue.Matches(text).Cast<System.Text.RegularExpressions.Match>().Select(x => x.Groups[1].Value), StringComparer.OrdinalIgnoreCase);
                        foreach (var name in values.Where(classNames.Contains))
                        {
                            if (!uses.ContainsKey(name))
                            {
                                var kind = folder.StartsWith("AxMenuItem", StringComparison.Ordinal) ? "menu item" : folder == "AxService" ? "service" : folder == "AxTile" ? "tile" : "workflow element";
                                uses[name] = new MetadataUse { Display = kind + " " + Path.GetFileNameWithoutExtension(file), IsService = folder == "AxService", Values = values };
                            }
                        }
                    }
                }
            }

            return uses;
        }

        private readonly IXRefSource xref;
        private readonly IModuleClassifier classifier;
        private readonly AxMetadataRepository repository;
        private readonly Dictionary<string, TypeShape> classes = new Dictionary<string, TypeShape>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, TypeShape> tables = new Dictionary<string, TypeShape>(StringComparer.OrdinalIgnoreCase);
        private int nextId;

        public UnusedCodeService(IXRefSource xref, IModuleClassifier classifier, AxMetadataRepository repository)
        {
            this.xref = xref ?? throw new ArgumentNullException(nameof(xref));
            this.classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
            this.repository = repository ?? throw new ArgumentNullException(nameof(repository));
        }

        /// <summary>
        /// Analyses <see cref="PerformanceScanResult.CodeInventory"/> and adds unused-code findings to the result.
        /// <see cref="PerformanceScanResult.Unused"/> says what was checked.
        /// </summary>
        public async Task AnalyzeAsync(PerformanceScanResult result, IProgress<ScanProgress> progress, CancellationToken cancellationToken)
        {
            var watch = Stopwatch.StartNew();
            var summary = new UnusedCodeSummary { Available = true, Source = xref.Description };
            result.Unused = summary;
            var inventory = result.CodeInventory;
            summary.ElementsChecked = inventory.Count;
            foreach (var element in inventory)
            {
                classesInScope[element.Id] = element;
            }

            // 1. Metadata: decide per method whether code outside the database can reach it.
            var methods = new List<MethodInfo>();
            foreach (var element in inventory)
            {
                cancellationToken.ThrowIfCancellationRequested();
                methods.AddRange(Describe(element));
            }

            summary.MethodsChecked = methods.Count;

            // Menu items, services and workflow metadata name classes that the runtime creates by name; the
            // cross-reference database does not record these links (verified: menu item → class, service → class).
            var entryPoints = LoadMetadataEntryPoints(cancellationToken);
            foreach (var m in methods.Where(m => m.Element.Kind == "Class"))
            {
                if (!entryPoints.TryGetValue(m.Element.Name, out var use))
                {
                    continue;
                }

                m.RegisteredBy = use.Display;
                if (m.Excluded == null && use.IsService && use.Values.Contains(m.Method.Name))
                {
                    m.Excluded = ReasonService;
                }
                else if (m.Excluded == null && m.IsStatic)
                {
                    m.Excluded = ReasonRegistered;
                }
            }

            // 2. Cross-references: resolve names, then read who references them.
            var paths = new List<string>();
            paths.AddRange(inventory.Select(e => e.Id));
            foreach (var m in methods.Where(m => m.Element.Kind == "Class" || m.Excluded == null))
            {
                paths.Add(m.Path);
                if (m.AlternatePath != null)
                {
                    paths.Add(m.AlternatePath);
                }
            }

            var resolved = new Dictionary<string, XRefName>(StringComparer.OrdinalIgnoreCase);
            var distinctPaths = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            for (var i = 0; i < distinctPaths.Count; i += Chunk)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new ScanProgress { Done = i, Total = distinctPaths.Count * 2, Phase = "cross-references" });
                foreach (var pair in await xref.ResolveAsync(distinctPaths.Skip(i).Take(Chunk).ToList(), cancellationToken).ConfigureAwait(false))
                {
                    resolved[pair.Key] = pair.Value;
                }
            }

            if (resolved.Count == 0 && methods.Count > 0)
            {
                summary.Available = false;
                summary.Problem = "None of the classes and tables in scope are in the cross-reference database. Build the model with cross-references " +
                                  "(Dynamics 365 › Build models, or the project's 'Build cross-references' option) and scan again.";
                summary.ElapsedMilliseconds = watch.ElapsedMilliseconds;
                return;
            }

            var usage = new XRefUsage();
            var ids = resolved.Values.Select(n => n.Id).Distinct().ToList();
            for (var i = 0; i < ids.Count; i += Chunk)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new ScanProgress { Done = distinctPaths.Count + (int)((long)i * distinctPaths.Count / Math.Max(1, ids.Count)), Total = distinctPaths.Count * 2, Phase = "cross-references" });
                var part = await xref.GetUsageAsync(ids.Skip(i).Take(Chunk).ToList(), SourcesPerTarget, cancellationToken).ConfigureAwait(false);
                foreach (var pair in part.Sources)
                {
                    usage.Sources[pair.Key] = pair.Value;
                }

                usage.Overriding.UnionWith(part.Overriding);
                usage.Attributed.UnionWith(part.Attributed);
            }

            progress?.Report(new ScanProgress { Done = distinctPaths.Count * 2, Total = distinctPaths.Count * 2, Phase = "cross-references" });

            // 3. Classify.
            foreach (var m in methods)
            {
                m.Ids.AddRange(new[] { m.Path, m.AlternatePath }.Where(p => p != null && resolved.ContainsKey(p)).Select(p => resolved[p].Id));
                foreach (var id in m.Ids)
                {
                    if (usage.Sources.TryGetValue(id, out var list))
                    {
                        m.Sources.AddRange(list.Where(s => !string.Equals(s.Path, m.Path, StringComparison.OrdinalIgnoreCase)));
                        m.Capped |= list.Count >= SourcesPerTarget;
                    }
                }

                if (m.Excluded == null && m.Ids.Any(usage.Overriding.Contains))
                {
                    m.Excluded = ReasonOverride;
                }
                else if (m.Excluded == null && m.Ids.Any(usage.Attributed.Contains))
                {
                    m.Excluded = ReasonAttribute;
                }
            }

            var elementsInXRef = new HashSet<CodeElement>(methods.Where(m => m.Ids.Count > 0).Select(m => m.Element));
            elementsInXRef.UnionWith(inventory.Where(e => resolved.ContainsKey(e.Id)));
            foreach (var m in methods)
            {
                m.ElementInXRef = elementsInXRef.Contains(m.Element);
            }

            // Classes that code outside references only by name or type (classNum, classStr, a declaration), while nothing
            // outside calls any of their methods: they are created at runtime (class ids stored in data, DictClass, factories),
            // which can run their methods without a recorded call.
            foreach (var group in methods.Where(m => m.Element.Kind == "Class").GroupBy(m => m.Element))
            {
                var element = group.Key;
                if (!resolved.TryGetValue(element.Id, out var name) || !usage.Sources.TryGetValue(name.Id, out var classSources))
                {
                    continue;
                }

                var outside = classSources.FirstOrDefault(s => IsOutside(element, s));
                if (outside == null || group.Any(m => m.Capped || m.Sources.Any(s => IsOutside(element, s))))
                {
                    continue;
                }

                foreach (var m in group)
                {
                    m.RegisteredBy = outside.Path;
                    if (m.Excluded == null && m.IsStatic)
                    {
                        m.Excluded = ReasonRegistered;
                    }
                }
            }

            foreach (var m in methods)
            {
                if (m.Excluded != null)
                {
                    summary.MethodsExcluded++;
                    summary.ExcludedBy[m.Excluded] = summary.ExcludedBy.TryGetValue(m.Excluded, out var n) ? n + 1 : 1;
                }
            }

            var candidates = methods.Where(m => m.Excluded == null).ToList();
            var unused = new Dictionary<string, MethodInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in candidates.Where(m => m.Sources.Count == 0))
            {
                unused[m.Path] = m;
            }

            // Methods called only by unused methods are unused too (until nothing changes; cycles stay "used").
            bool changed;
            do
            {
                changed = false;
                foreach (var m in candidates.Where(m => !unused.ContainsKey(m.Path) && !m.Capped && m.Sources.Count > 0))
                {
                    if (m.Sources.All(s => unused.ContainsKey(s.Path)))
                    {
                        m.Transitive = true;
                        unused[m.Path] = m;
                        changed = true;
                    }
                }
            }
            while (changed);

            var unusedClasses = FindUnusedClasses(inventory, methods, resolved, usage, entryPoints);
            var findings = new List<PerformanceFinding>();
            foreach (var c in unusedClasses)
            {
                findings.Add(ClassFinding(result, c.Element, c.Methods, c.InXRef));
            }

            var reportedClasses = new HashSet<string>(unusedClasses.Select(c => c.Element.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var m in unused.Values.Where(m => !reportedClasses.Contains(m.Element.Id)).OrderBy(m => m.Path, StringComparer.OrdinalIgnoreCase))
            {
                findings.Add(MethodFinding(result, m));
            }

            foreach (var m in candidates.Where(m => !unused.ContainsKey(m.Path) && !reportedClasses.Contains(m.Element.Id) && !m.Capped && m.Sources.Count > 0 &&
                                                    m.Sources.All(s => classifier.IsTest(s.Module))))
            {
                findings.Add(TestOnlyFinding(result, m));
            }

            // Most certain first (classes before methods within a level), so a cap drops the weakest findings.
            findings = findings.OrderBy(f => f.Confidence).ThenBy(f => f.Rule == PerformanceRules.UnusedClass ? 0 : 1).ThenBy(f => f.MethodId ?? f.ElementId, StringComparer.OrdinalIgnoreCase).ToList();
            summary.Found = findings.Count;
            if (findings.Count > MaxFindings)
            {
                result.FindingsTruncated = true;
                findings = findings.Take(MaxFindings).ToList();
            }

            result.Findings.AddRange(findings);
            summary.ElapsedMilliseconds = watch.ElapsedMilliseconds;
        }

        private readonly Dictionary<string, CodeElement> classesInScope = new Dictionary<string, CodeElement>(StringComparer.OrdinalIgnoreCase);

        internal sealed class MethodInfo
        {
            public CodeElement Element { get; set; }

            public MethodSource Method { get; set; }

            public string Path => Method.Path;

            /// <summary>For a method added by a class/table extension: the same method on the extended element (callers may be recorded there).</summary>
            public string AlternatePath { get; set; }

            public string Excluded { get; set; }

            public bool IsPrivate { get; set; }

            public bool IsStatic { get; set; }

            /// <summary>The outside name that references this method's class by name only (the class is created at runtime), or null.</summary>
            public string RegisteredBy { get; set; }

            public bool IsDisplayOrEdit { get; set; }

            public string ExtensionOf { get; set; }

            public List<int> Ids { get; } = new List<int>();

            public List<XRefName> Sources { get; } = new List<XRefName>();

            public bool Capped { get; set; }

            public bool Transitive { get; set; }

            public bool ElementInXRef { get; set; }
        }

        /// <summary>Base type, interfaces and method names of a class or table, read from metadata.</summary>
        internal sealed class TypeShape
        {
            public bool Found { get; set; }

            public HashSet<string> Methods { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public List<string> Extends { get; } = new List<string>();

            public List<string> Implements { get; } = new List<string>();
        }

        /// <summary>What a class declaration says: base, interfaces, attributes, [ExtensionOf(...)].</summary>
        public sealed class Declaration
        {
            public bool IsInterface { get; set; }

            public List<string> Extends { get; } = new List<string>();

            public List<string> Implements { get; } = new List<string>();

            /// <summary>Attributes other than ExtensionOf.</summary>
            public int Attributes { get; set; }

            /// <summary><c>classStr</c>, <c>tableStr</c>, <c>formStr</c>, … of [ExtensionOf(...)], or null.</summary>
            public string ExtensionKind { get; set; }

            public string ExtensionTarget { get; set; }
        }

        public static Declaration ParseDeclaration(string text)
        {
            var declaration = new Declaration();
            var tokens = XppQueryScanner.Tokenize(text ?? string.Empty);
            var i = 0;
            while (i < tokens.Count && !tokens[i].Is("class") && !tokens[i].Is("interface"))
            {
                if (tokens[i].Is("["))
                {
                    var close = i;
                    var depth = 0;
                    for (; close < tokens.Count; close++)
                    {
                        if (tokens[close].Is("["))
                        {
                            depth++;
                        }
                        else if (tokens[close].Is("]") && --depth == 0)
                        {
                            break;
                        }
                    }

                    // [A, B(...)]: one or more attributes, separated by commas at depth 1.
                    var start = i + 1;
                    for (var k = i + 1; k <= Math.Min(close, tokens.Count - 1); k++)
                    {
                        var parens = tokens.Skip(start).Take(k - start).Count(t => t.Is("(")) - tokens.Skip(start).Take(k - start).Count(t => t.Is(")"));
                        if (k == close || (tokens[k].Is(",") && parens == 0))
                        {
                            if (k > start && tokens[start].Is("ExtensionOf") && start + 4 < tokens.Count && tokens[start + 1].Is("(") && tokens[start + 3].Is("("))
                            {
                                declaration.ExtensionKind = tokens[start + 2].Text;
                                declaration.ExtensionTarget = tokens[start + 4].Text;
                            }
                            else if (k > start)
                            {
                                declaration.Attributes++;
                            }

                            start = k + 1;
                        }
                    }

                    i = close + 1;
                    continue;
                }

                i++;
            }

            if (i >= tokens.Count)
            {
                return declaration;
            }

            declaration.IsInterface = tokens[i].Is("interface");
            List<string> list = null;
            for (i += 2; i < tokens.Count && !tokens[i].Is("{"); i++)
            {
                if (tokens[i].Is("extends"))
                {
                    list = declaration.Extends;
                }
                else if (tokens[i].Is("implements"))
                {
                    list = declaration.Implements;
                }
                else if (list != null && tokens[i].Kind == XppTokenKind.Identifier)
                {
                    list.Add(tokens[i].Text);
                }
            }

            return declaration;
        }

        private TypeShape ClassShape(string name)
        {
            if (classes.TryGetValue(name, out var shape))
            {
                return shape;
            }

            shape = new TypeShape();
            classes[name] = shape;
            ElementSource source = null;
            if (classesInScope.TryGetValue("/Classes/" + name, out var inScope))
            {
                source = new ElementSource { Declaration = inScope.Declaration, Methods = inScope.Methods };
            }
            else
            {
                var location = repository.Find("AxClass", name);
                if (location != null)
                {
                    try
                    {
                        source = AxSourceReader.ReadElementSource(location.File, "/Classes/" + name);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is XmlException)
                    {
                        source = null;
                    }
                }
            }

            if (source != null)
            {
                shape.Found = true;
                shape.Methods.UnionWith(source.Methods.Select(m => m.Name));
                var declaration = ParseDeclaration(source.Declaration);
                shape.Extends.AddRange(declaration.Extends);
                shape.Implements.AddRange(declaration.Implements);
            }

            return shape;
        }

        private TypeShape TableShape(string name)
        {
            if (tables.TryGetValue(name, out var shape))
            {
                return shape;
            }

            shape = new TypeShape();
            tables[name] = shape;
            // Tables, and the views, data entities and maps that [ExtensionOf(tableStr(...))] can also name.
            var table = repository.GetTable(name);
            if (table?.Location != null)
            {
                try
                {
                    shape.Methods.UnionWith(AxSourceReader.GetMethodNames(table.Location.File));
                    shape.Found = true;
                    if (!string.IsNullOrEmpty(table.Extends))
                    {
                        shape.Extends.Add(table.Extends);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is XmlException)
                {
                    shape.Found = false;
                }
            }

            return shape;
        }

        /// <summary>Method names a class inherits from its base classes and interfaces (transitively), or the first type not found.</summary>
        private HashSet<string> InheritedClassMethods(IEnumerable<string> extends, IEnumerable<string> implements, out string unresolved)
        {
            unresolved = null;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Queue<string>(extends.Concat(implements));
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (pending.Count > 0)
            {
                var name = pending.Dequeue();
                if (!seen.Add(name) || string.Equals(name, "Object", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var shape = ClassShape(name);
                if (!shape.Found)
                {
                    unresolved = unresolved ?? name;
                    continue;
                }

                names.UnionWith(shape.Methods);
                foreach (var next in shape.Extends.Concat(shape.Implements))
                {
                    pending.Enqueue(next);
                }
            }

            return names;
        }

        /// <summary>Method names a table inherits (kernel Common methods and the base tables of a table hierarchy).</summary>
        private HashSet<string> InheritedTableMethods(string tableName, bool includeOwn)
        {
            var names = new HashSet<string>(KernelTableMethods, StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var current = tableName;
            var first = true;
            while (current != null && seen.Add(current))
            {
                var shape = TableShape(current);
                if (!first || includeOwn)
                {
                    names.UnionWith(shape.Methods);
                }

                first = false;
                current = shape.Extends.FirstOrDefault();
            }

            return names;
        }

        private IEnumerable<MethodInfo> Describe(CodeElement element)
        {
            var declaration = element.Kind == "Class" ? ParseDeclaration(element.Declaration) : new Declaration();
            HashSet<string> inherited;
            string unresolved = null;
            if (element.Kind == "Table")
            {
                inherited = InheritedTableMethods(element.Name, includeOwn: false);
            }
            else
            {
                inherited = InheritedClassMethods(declaration.Extends, declaration.Implements, out unresolved);
            }

            HashSet<string> wrapped = null;
            string alternateRoot = null;
            var otherExtension = false;
            if (declaration.ExtensionKind != null)
            {
                if (declaration.ExtensionKind.Equals("classStr", StringComparison.OrdinalIgnoreCase))
                {
                    var target = ClassShape(declaration.ExtensionTarget);
                    wrapped = new HashSet<string>(target.Methods, StringComparer.OrdinalIgnoreCase);
                    wrapped.UnionWith(InheritedClassMethods(target.Extends, target.Implements, out _));
                    wrapped.UnionWith(KernelClassMethods);
                    alternateRoot = "/Classes/" + declaration.ExtensionTarget;
                }
                else if (declaration.ExtensionKind.Equals("tableStr", StringComparison.OrdinalIgnoreCase))
                {
                    wrapped = InheritedTableMethods(declaration.ExtensionTarget, includeOwn: true);
                    alternateRoot = "/Tables/" + declaration.ExtensionTarget;
                }
                else
                {
                    otherExtension = true;
                }
            }

            foreach (var method in element.Methods)
            {
                var info = new MethodInfo { Element = element, Method = method, ExtensionOf = declaration.ExtensionTarget };
                var header = Header(method, out var hasAttribute);
                var isStatic = header.Contains("static");
                info.IsStatic = isStatic;
                info.IsPrivate = header.Contains("private");
                info.IsDisplayOrEdit = header.Contains("display") || header.Contains("edit");
                if (otherExtension)
                {
                    info.Excluded = ReasonOtherExtension;
                }
                else if (hasAttribute)
                {
                    info.Excluded = ReasonAttribute;
                }
                else if (header.Contains("delegate"))
                {
                    info.Excluded = ReasonDelegate;
                }
                else if ((element.Kind == "Table" && KernelTableMethods.Contains(method.Name)) ||
                         (element.Kind == "Class" && KernelClassMethods.Contains(method.Name)) ||
                         (isStatic && FrameworkStaticMethods.Contains(method.Name)))
                {
                    info.Excluded = ReasonKernel;
                }
                else if (wrapped != null && wrapped.Contains(method.Name))
                {
                    info.Excluded = ReasonWrapper;
                }
                else if (!isStatic && inherited.Contains(method.Name))
                {
                    info.Excluded = ReasonOverride;
                }
                else if (!isStatic && unresolved != null)
                {
                    info.Excluded = ReasonUnresolvedBase;
                }

                if (alternateRoot != null)
                {
                    info.AlternatePath = alternateRoot + "/Methods/" + method.Name;
                }

                yield return info;
            }
        }

        /// <summary>The modifier words before the method name (lower case), and whether an attribute precedes the declaration.</summary>
        private static HashSet<string> Header(MethodSource method, out bool hasAttribute)
        {
            var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var lines = (method.Source ?? string.Empty).Replace("\r\n", "\n").Split('\n');
            var line = XppSourceScanner.FindMethodLine(lines, method.Name);
            hasAttribute = false;
            if (line < 0)
            {
                // Declaration not recognized: look at the text before the first '(' instead.
                var text = method.Source ?? string.Empty;
                var paren = text.IndexOf('(');
                var head = paren > 0 ? text.Substring(0, paren) : text;
                hasAttribute = head.TrimStart().StartsWith("[", StringComparison.Ordinal);
                words.UnionWith(XppQueryScanner.Tokenize(head).Where(t => t.Kind == XppTokenKind.Identifier).Select(t => t.Text));
                return words;
            }

            for (var i = 0; i < line; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.StartsWith("[", StringComparison.Ordinal))
                {
                    hasAttribute = true;
                }
            }

            var declaration = lines[line];
            if (declaration.TrimStart().StartsWith("[", StringComparison.Ordinal))
            {
                hasAttribute = true;
            }

            var at = declaration.IndexOf(method.Name + "(", StringComparison.OrdinalIgnoreCase);
            if (at < 0)
            {
                at = declaration.IndexOf(method.Name, StringComparison.OrdinalIgnoreCase);
            }

            var prefix = at > 0 ? declaration.Substring(0, at) : declaration;
            words.UnionWith(XppQueryScanner.Tokenize(prefix).Where(t => t.Kind == XppTokenKind.Identifier).Select(t => t.Text));
            return words;
        }

        private sealed class UnusedClass
        {
            public CodeElement Element { get; set; }

            public List<MethodInfo> Methods { get; set; }

            public bool InXRef { get; set; }
        }

        /// <summary>
        /// Classes in scope (not extensions, no attributes on the class or its methods) that nothing outside the class
        /// references: neither the class itself (type references, derived classes, menu items, …) nor any of its methods.
        /// </summary>
        private List<UnusedClass> FindUnusedClasses(List<CodeElement> inventory, List<MethodInfo> methods, Dictionary<string, XRefName> resolved, XRefUsage usage, Dictionary<string, MetadataUse> entryPoints)
        {
            var list = new List<UnusedClass>();
            var byElement = methods.GroupBy(m => m.Element).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var element in inventory.Where(e => e.Kind == "Class"))
            {
                var declaration = ParseDeclaration(element.Declaration);
                byElement.TryGetValue(element, out var own);
                own = own ?? new List<MethodInfo>();
                if (declaration.ExtensionKind != null || declaration.Attributes > 0 || entryPoints.ContainsKey(element.Name) || own.Any(m => m.Excluded == ReasonAttribute || m.Excluded == ReasonDelegate))
                {
                    continue;
                }

                bool Outside(XRefName s) => IsOutside(element, s);
                var classId = resolved.TryGetValue(element.Id, out var name) ? name.Id : 0;
                if (classId != 0 && usage.Attributed.Contains(classId))
                {
                    continue;
                }

                var classSources = classId != 0 && usage.Sources.TryGetValue(classId, out var s1) ? s1 : new List<XRefName>();
                if (classSources.Count >= SourcesPerTarget || classSources.Any(Outside))
                {
                    continue;
                }

                if (own.Any(m => m.Capped || m.Sources.Any(Outside)))
                {
                    continue;
                }

                list.Add(new UnusedClass { Element = element, Methods = own, InXRef = classId != 0 || own.Any(m => m.Ids.Count > 0) });
            }

            return list;
        }

        private static bool IsOutside(CodeElement element, XRefName source) =>
            !string.Equals(source.Path, element.Id, StringComparison.OrdinalIgnoreCase) && !source.Path.StartsWith(element.Id + "/", StringComparison.OrdinalIgnoreCase);

        private PerformanceFinding NewFinding(PerformanceScanResult result, string rule, CodeElement element, string methodId)
        {
            return new PerformanceFinding
            {
                Id = "U" + (++nextId).ToString("D4"),
                Rule = rule,
                ElementId = element.Id,
                ElementName = element.Name,
                ElementKind = element.Kind,
                File = element.File,
                Package = result.Package,
                Model = result.Model,
                MethodId = methodId,
                LineOffset = methodId != null ? 0 : (int?)null,
                Severity = FindingSeverity.Low,
            };
        }

        private static string Display(string path) => ElementPath.TryParse(path, out var p) ? p.Display : path;

        private static void AddCommonChecks(PerformanceFinding finding)
        {
            finding.Checks.Add(new FindingCheck { Aspect = "No recorded reference", Status = "established", Text = "From the cross-reference database at the last build with cross-references." });
            finding.Checks.Add(new FindingCheck { Aspect = "Dynamic calls", Status = "unverified", Text = "Calls by name at runtime (DictClass, callStatic, SysExtension, reflection, strings in data) are not recorded." });
            finding.Checks.Add(new FindingCheck { Aspect = "Callers outside this machine", Status = "unverified", Text = "Models that are not installed here (other ISV or customer models built on this one) are not in the database." });
        }

        private PerformanceFinding MethodFinding(PerformanceScanResult result, MethodInfo m)
        {
            var finding = NewFinding(result, PerformanceRules.UnusedMethod, m.Element, m.Path);
            var display = Display(m.Path);
            finding.Title = m.Transitive ? $"{display} is called only by unused code" : $"{display} is never referenced";
            if (m.Transitive)
            {
                finding.Evidence.Add($"Its only callers are themselves unused: {string.Join(", ", m.Sources.Select(s => Display(s.Path)).Distinct().Take(6))}.");
            }
            else if (m.Ids.Count == 0)
            {
                finding.Evidence.Add($"{display} does not appear in the cross-reference database: no code or metadata references it.");
            }
            else
            {
                finding.Evidence.Add($"The cross-reference database records no call, type reference or metadata reference to {display} (recursive calls to itself are ignored).");
            }

            if (m.AlternatePath != null)
            {
                finding.Evidence.Add($"It is added by the extension of {m.ExtensionOf}; references to {Display(m.AlternatePath)} were checked as well.");
            }

            finding.Evidence.Add("It does not override or implement a base class or interface method, has no attribute, is not a delegate, and is not a kernel or framework method.");
            if (m.IsDisplayOrEdit)
            {
                finding.Evidence.Add("It is a display/edit method: forms, reports and entities bind it by name in their metadata; check them before removing it.");
            }

            if (!m.ElementInXRef)
            {
                finding.Evidence.Add($"{m.Element.Name} itself is not in the cross-reference database: it may have been added after the last build with cross-references.");
            }

            if (m.RegisteredBy != null)
            {
                finding.Evidence.Add($"{m.Element.Name} is referenced only by name ({Display(m.RegisteredBy)}) and nothing outside it calls its methods: it is probably created at runtime (for example a class id stored in data, DictClass or a factory), which can call this method without a recorded reference.");
            }

            var lateBound = !m.IsPrivate && result.CallSites.TryGetValue(m.Method.Name, out var site) && !string.Equals(site, m.Path, StringComparison.OrdinalIgnoreCase) ? site : null;
            if (lateBound != null)
            {
                finding.Evidence.Add($"A method named {m.Method.Name} is called on a variable in {Display(lateBound)} (and maybe elsewhere). If that variable is typed Common, Object or anytype the call is late-bound, is not recorded, and can reach this method.");
            }

            finding.Confidence = m.Transitive || m.IsDisplayOrEdit || !m.ElementInXRef || m.RegisteredBy != null || lateBound != null ? FindingConfidence.Medium : FindingConfidence.High;
            finding.Consequence = "Unused code still has to be compiled, reviewed, upgraded and kept compatible with every service update, and it hides what the model really does.";
            finding.NextStep = m.IsPrivate
                ? "Remove it (it is private, so only its own class could call it)."
                : "Search the code for the method name as text (dynamic calls), check integrations and batch jobs, then remove it, or mark it [SysObsolete] for one release before deleting it.";
            finding.Validation = "Rebuild the model with cross-references and run Find References on the method in Visual Studio; after removing it, build the model and run its tests.";
            AddCommonChecks(finding);
            return finding;
        }

        private PerformanceFinding TestOnlyFinding(PerformanceScanResult result, MethodInfo m)
        {
            var finding = NewFinding(result, PerformanceRules.TestOnlyMethod, m.Element, m.Path);
            var display = Display(m.Path);
            var callers = m.Sources.Select(s => Display(s.Path)).Distinct().ToList();
            finding.Title = $"{display} is used only by test code";
            finding.Evidence.Add($"Every reference to {display} comes from a test model: {string.Join(", ", callers.Take(6))}{(callers.Count > 6 ? $" and {callers.Count - 6} more" : string.Empty)}.");
            finding.Evidence.Add($"Test models: {string.Join(", ", m.Sources.Select(s => s.Module).Where(x => x != null).Distinct(StringComparer.OrdinalIgnoreCase))}.");
            finding.Confidence = FindingConfidence.Medium;
            finding.Consequence = "Production code does not use it; it may be dead code that is kept alive only by its tests, or a test helper that belongs in the test model.";
            finding.NextStep = "If production code no longer needs it, remove it together with its tests, or move it to the test model.";
            finding.Validation = "Rebuild with cross-references and run Find References: only test classes should be listed.";
            AddCommonChecks(finding);
            return finding;
        }

        private PerformanceFinding ClassFinding(PerformanceScanResult result, CodeElement element, List<MethodInfo> methods, bool inXRef)
        {
            var finding = NewFinding(result, PerformanceRules.UnusedClass, element, null);
            var declaration = ParseDeclaration(element.Declaration);
            finding.Title = $"{(declaration.IsInterface ? "Interface" : "Class")} {element.Name} is never referenced";
            finding.Evidence.Add(inXRef
                ? $"Nothing outside {element.Name} references the class or any of its {methods.Count} method(s): no type reference, call or derived class in the cross-reference database, and no menu item, service, workflow element or tile of the custom models names it."
                : $"{element.Name} does not appear in the cross-reference database at all, and no menu item, service, workflow element or tile of the custom models names it (or it was added after the last build with cross-references).");
            if (methods.Count > 0)
            {
                finding.Evidence.Add("Methods: " + string.Join(", ", methods.Select(m => m.Method.Name).Take(12)) + (methods.Count > 12 ? $" and {methods.Count - 12} more" : string.Empty) + ".");
            }

            finding.Evidence.Add("The class has no attributes, is not an extension class, and none of its methods is an event handler or delegate.");
            var hierarchy = declaration.Extends.Concat(declaration.Implements).ToList();
            if (hierarchy.Count > 0)
            {
                finding.Evidence.Add($"It extends or implements {string.Join(", ", hierarchy)}: framework code can create classes through a base class or interface (e.g. SysExtension or a class factory), which the database does not show.");
            }

            var hasMain = methods.Any(m => m.IsStatic && string.Equals(m.Method.Name, "main", StringComparison.OrdinalIgnoreCase));
            if (hasMain)
            {
                finding.Evidence.Add("It has a static main method: it can still be run from a URL (SysClassRunner), a batch job or a menu item in a model that is not installed here.");
            }

            finding.Confidence = hierarchy.Count == 0 && inXRef && !hasMain ? FindingConfidence.High : FindingConfidence.Medium;
            finding.Consequence = "An unused class still has to be compiled, reviewed and upgraded, and it makes the model harder to understand.";
            finding.NextStep = "Search the code and data for the class name as text (class factories, SysExtension, configuration), check menu items in other models, then delete the class or mark it [SysObsolete] for one release.";
            finding.Validation = "Rebuild with cross-references and run Find References on the class in Visual Studio; after deleting it, build the model and run its tests.";
            AddCommonChecks(finding);
            return finding;
        }
    }
}
