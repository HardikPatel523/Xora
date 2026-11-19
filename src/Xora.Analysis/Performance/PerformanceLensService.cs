using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using Xora.Core;
using Xora.Metadata;

namespace Xora.Analysis.Performance
{
    /// <summary>
    /// Performance Lens: a static, read-only review of the X++ code and form metadata owned by one model (or the elements
    /// of one project). Rules: index coverage of static selects, selects and table lookups inside loops, repeated lookups,
    /// broad record fetches, and form/view/query structure (deep joins, nested views, startup queries, per-row display
    /// methods, repeated query execution). Every finding carries its evidence, a likely consequence, a next step and how
    /// to validate it. What the scanner cannot understand is reported as a coverage gap, never guessed.
    /// </summary>
    public sealed class PerformanceLensService
    {
        /// <summary>Folders with X++ code that is scanned, and their cross-reference roots.</summary>
        public static readonly IReadOnlyList<(string Folder, string Root)> CodeFolders = new[]
        {
            ("AxClass", "Classes"), ("AxTable", "Tables"), ("AxForm", "Forms"), ("AxView", "Views"), ("AxDataEntityView", "DataEntityViews"), ("AxMap", "Maps"),
        };

        /// <summary>Joined tables (form data sources plus the tables behind views) in one startup query that count as a deep join.</summary>
        public const int DeepJoinThreshold = 8;

        /// <summary>Separate queries a form can run when it opens before it is reported.</summary>
        public const int StartupQueryThreshold = 4;

        /// <summary>Most fields read from a buffer for a broad-fetch finding, and fewest fields the table must have.</summary>
        public const int BroadFetchMaxFieldsUsed = 3;

        public const int BroadFetchMinTableFields = 12;

        private static readonly HashSet<string> CachedLookups = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Found", "FoundAndEmpty", "EntireTable", "NotInTTS" };

        public PerformanceScanResult Scan(PerformanceScanRequest request, AxMetadataRepository repository, IProgress<ScanProgress> progress, CancellationToken cancellationToken)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var watch = Stopwatch.StartNew();
            var package = repository.Catalog.Find(request.Package) ?? throw new ArgumentException("Package " + request.Package + " is not installed under the metadata folders.");
            var model = package.Models.FirstOrDefault(m => string.Equals(m.Name, request.Model, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException("Model " + request.Model + " is not in package " + package.Name + ".");
            var result = new PerformanceScanResult
            {
                Package = package.Name,
                Model = model.Name,
                ProjectOnly = request.ProjectOnly,
                ProjectName = request.ProjectName,
                Scope = request.ProjectOnly
                    ? $"Project {request.ProjectName ?? "(unnamed)"}: {request.ProjectElements.Count} elements in model {model.Name}"
                    : $"Model {model.Name} (package {package.Name})",
                PerformanceRulesRun = request.PerformanceRules,
            };
            var context = new ScanContext(request, repository, result, package, model);

            var work = CollectWork(request, model, result);
            for (var i = 0; i < work.Count; i++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    result.Cancelled = true;
                    break;
                }

                var item = work[i];
                progress?.Report(new ScanProgress { Done = i, Total = work.Count, Current = item.Name });
                try
                {
                    ScanElement(context, item);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is XmlException)
                {
                    context.Gap("unreadable", item.ElementId, null, null, Path.GetFileName(item.File) + ": " + ex.Message);
                }

                result.FilesScanned++;
            }

            progress?.Report(new ScanProgress { Done = work.Count, Total = work.Count });
            result.Findings.Sort((a, b) =>
            {
                var c = a.Severity.CompareTo(b.Severity);
                if (c == 0)
                {
                    c = a.Confidence.CompareTo(b.Confidence);
                }

                return c != 0 ? c : string.Compare(a.ElementName + a.MethodId, b.ElementName + b.MethodId, StringComparison.OrdinalIgnoreCase);
            });
            result.ElapsedMilliseconds = watch.ElapsedMilliseconds;
            return result;
        }

        private sealed class WorkItem
        {
            public string Folder { get; set; }

            public string Name { get; set; }

            public string File { get; set; }

            public string ElementId { get; set; }
        }

        private static List<WorkItem> CollectWork(PerformanceScanRequest request, ModelInfo model, PerformanceScanResult result)
        {
            // Unused code alone needs the code folders (classes and tables to check, all code for call sites), not form extensions.
            var folders = request.PerformanceRules
                ? CodeFolders.Select(f => f.Folder).Concat(new[] { "AxFormExtension" }).ToList()
                : CodeFolders.Select(f => f.Folder).ToList();
            var work = new List<WorkItem>();
            if (request.ProjectOnly)
            {
                foreach (var element in request.ProjectElements ?? new ProjectElement[0])
                {
                    if (!folders.Contains(element.Folder, StringComparer.OrdinalIgnoreCase))
                    {
                        continue; // EDTs, enums, menu items, labels, … have no queries or code to review
                    }

                    var file = Path.Combine(model.Folder, element.Folder, element.Name + ".xml");
                    var item = new WorkItem { Folder = element.Folder, Name = element.Name, File = file, ElementId = ElementIdFor(element.Folder, element.Name) };
                    if (!File.Exists(file))
                    {
                        result.Gaps.Add(new CoverageGap { Kind = "unreadable", ElementId = item.ElementId, Detail = $"Listed in the project, but {element} was not found in model {model.Name} ({model.Folder})." });
                        continue;
                    }

                    work.Add(item);
                }

                if (work.Count == 0)
                {
                    result.Notes.Add("The project has no classes, tables, forms, views, entities, maps or form extensions to scan.");
                }

                return work;
            }

            foreach (var folder in folders)
            {
                foreach (var file in AxMetadataRepository.ElementFiles(model, folder).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    work.Add(new WorkItem { Folder = folder, Name = name, File = file, ElementId = ElementIdFor(folder, name) });
                }
            }

            return work;
        }

        private static string ElementIdFor(string folder, string name)
        {
            var kind = ElementKinds.All.FirstOrDefault(k => string.Equals(k.AotFolder, folder, StringComparison.OrdinalIgnoreCase));
            return kind == null ? folder + "/" + name : "/" + kind.CodeRoot + "/" + name;
        }

        private static void ScanElement(ScanContext context, WorkItem item)
        {
            var root = XDocument.Load(item.File).Root;
            if (string.Equals(item.Folder, "AxFormExtension", StringComparison.OrdinalIgnoreCase))
            {
                if (!context.Request.PerformanceRules)
                {
                    return;
                }

                var dot = item.Name.IndexOf('.');
                var baseForm = dot > 0 ? item.Name.Substring(0, dot) : item.Name;
                var form = context.Repository.GetForm(baseForm);
                if (form == null)
                {
                    context.Gap("metadata", item.ElementId, null, null, $"Form {baseForm} extended by {item.Name} was not found in the metadata folders.");
                    return;
                }

                context.Result.FormsScanned++;
                new FormRules(context, form, item.Name).Run();
                return;
            }

            var codeRoot = CodeFolders.First(f => string.Equals(f.Folder, item.Folder, StringComparison.OrdinalIgnoreCase)).Root;
            var elementPath = "/" + codeRoot + "/" + item.Name;
            var source = AxSourceReader.ReadElementSource(root, elementPath);
            source.File = item.File;
            var element = new ElementRef { Id = elementPath, Name = item.Name, Kind = ElementKinds.ByCodeRoot(codeRoot)?.Kind, File = item.File };
            if (context.Request.CollectInventory)
            {
                HarvestCallSites(context.Result, source.Methods);
                if (codeRoot == "Classes" || codeRoot == "Tables")
                {
                    var code = new CodeElement { Id = elementPath, Name = item.Name, Kind = codeRoot == "Classes" ? "Class" : "Table", File = item.File, Declaration = source.Declaration };
                    code.Methods.AddRange(source.Methods.Where(m => m.Path.StartsWith(elementPath + "/Methods/", StringComparison.OrdinalIgnoreCase)));
                    context.Result.CodeInventory.Add(code);
                }
            }

            if (!context.Request.PerformanceRules)
            {
                return;
            }

            foreach (var method in source.Methods)
            {
                new MethodRules(context, element, method, source.Declaration).Run();
            }

            if (string.Equals(item.Folder, "AxForm", StringComparison.OrdinalIgnoreCase))
            {
                var form = context.Repository.ReadForm(new ElementLocation { File = item.File, Package = context.Package.Name, Model = context.Model.Name, Folder = item.Folder, Name = item.Name }, item.Name);
                context.Result.FormsScanned++;
                new FormRules(context, form, null).Run();
            }
        }

        /// <summary>Instance calls <c>x.name(</c> in the scanned code: name → first method that makes such a call (for unused code).</summary>
        private static void HarvestCallSites(PerformanceScanResult result, IEnumerable<MethodSource> methods)
        {
            foreach (var method in methods)
            {
                var tokens = XppQueryScanner.Tokenize(method.Source ?? string.Empty);
                for (var i = 0; i + 2 < tokens.Count; i++)
                {
                    if (tokens[i].Is(".") && tokens[i + 1].Kind == XppTokenKind.Identifier && tokens[i + 2].Is("(") && !result.CallSites.ContainsKey(tokens[i + 1].Text))
                    {
                        result.CallSites[tokens[i + 1].Text] = method.Path;
                    }
                }
            }
        }

        internal sealed class ElementRef
        {
            public string Id { get; set; }

            public string Name { get; set; }

            public string Kind { get; set; }

            public string File { get; set; }
        }

        internal sealed class ScanContext
        {
            private readonly Dictionary<string, ElementSource> tableSources = new Dictionary<string, ElementSource>(StringComparer.OrdinalIgnoreCase);
            private int nextId;

            public ScanContext(PerformanceScanRequest request, AxMetadataRepository repository, PerformanceScanResult result, PackageInfo package, ModelInfo model)
            {
                Request = request;
                Repository = repository;
                Result = result;
                Package = package;
                Model = model;
            }

            public PerformanceScanRequest Request { get; }

            public AxMetadataRepository Repository { get; }

            public PerformanceScanResult Result { get; }

            public PackageInfo Package { get; }

            public ModelInfo Model { get; }

            public PerformanceFinding NewFinding(string rule, ElementRef element)
            {
                var finding = new PerformanceFinding
                {
                    Id = "F" + (++nextId).ToString("D4"),
                    Rule = rule,
                    ElementId = element.Id,
                    ElementName = element.Name,
                    ElementKind = element.Kind,
                    File = element.File,
                    Package = Package.Name,
                    Model = Model.Name,
                };
                return finding;
            }

            public void Add(PerformanceFinding finding)
            {
                if (Result.Findings.Count >= Request.MaxFindings)
                {
                    Result.FindingsTruncated = true;
                    return;
                }

                Result.Findings.Add(finding);
            }

            public void Gap(string kind, string elementId, string methodId, int? line, string detail)
            {
                if (Result.Gaps.Count >= Request.MaxGaps)
                {
                    Result.GapsOmitted++;
                    return;
                }

                Result.Gaps.Add(new CoverageGap { Kind = kind, ElementId = elementId, MethodId = methodId, Line = line, Detail = detail });
            }

            /// <summary>Methods of a table (or view/map) from its XML, cached for the scan.</summary>
            public ElementSource TableSource(TableInfo table)
            {
                if (table?.Location == null)
                {
                    return null;
                }

                if (!tableSources.TryGetValue(table.Name, out var source))
                {
                    try
                    {
                        var root = table.Kind == "View" ? "Views" : table.Kind == "DataEntityView" ? "DataEntityViews" : table.Kind == "Map" ? "Maps" : "Tables";
                        source = AxSourceReader.ReadElementSource(table.Location.File, "/" + root + "/" + table.Name);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is XmlException)
                    {
                        source = null;
                    }

                    tableSources[table.Name] = source;
                }

                return source;
            }
        }

        /// <summary>Rules on one method's X++ code: index coverage, loops, repeated lookups, broad fetches.</summary>
        private sealed class MethodRules
        {
            private readonly ScanContext context;
            private readonly ElementRef element;
            private readonly MethodSource method;
            private readonly string declaration;
            private XppSourceAnalysis analysis;
            private int declarationLine;

            public MethodRules(ScanContext context, ElementRef element, MethodSource method, string declaration)
            {
                this.context = context;
                this.element = element;
                this.method = method;
                this.declaration = declaration;
            }

            public void Run()
            {
                var source = method.Source ?? string.Empty;
                analysis = XppQueryScanner.Analyze(source, declaration);
                var lines = source.Replace("\r\n", "\n").Split('\n');
                declarationLine = Math.Max(0, XppSourceScanner.FindMethodLine(lines, method.Name));
                context.Result.MethodsScanned++;
                context.Result.SelectsFound += analysis.Selects.Count;

                if (analysis.DynamicQueries.Count > 0)
                {
                    var first = analysis.DynamicQueries[0];
                    context.Gap("dynamic", element.Id, method.Path, first.Line + 1,
                        $"Builds a query at runtime ({string.Join(", ", analysis.DynamicQueries.Select(d => d.What).Distinct().Take(4))}); joins and ranges added in code are not analysed.");
                }

                foreach (var select in analysis.Selects)
                {
                    AnalyzeSelect(select);
                }

                AnalyzeStaticCalls();
                CheckWritesInLoops();
                CheckSetBasedOperations();
                CheckDialogsInTransaction();
            }

            private PerformanceFinding NewFinding(string rule, int line)
            {
                var finding = context.NewFinding(rule, element);
                finding.MethodId = method.Path;
                finding.Line = line + 1;
                finding.LineOffset = line - declarationLine;
                return finding;
            }

            private string MethodDisplay => ElementPath.TryParse(method.Path, out var p) ? p.Display : element.Name + "." + method.Name;

            private TableInfo ResolveBuffer(string variable, XppSelectStatement select, out string problem)
            {
                problem = null;
                if (variable == null)
                {
                    problem = "buffer not recognized";
                    return null;
                }

                string type;
                if (!analysis.VariableTypes.TryGetValue(variable, out type))
                {
                    if (string.Equals(variable, "this", StringComparison.OrdinalIgnoreCase) && element.Kind == "Table")
                    {
                        type = element.Name;
                    }
                    else
                    {
                        problem = $"the type of buffer '{variable}' is not declared in this method or the class declaration";
                        return null;
                    }
                }

                var table = context.Repository.GetTable(type);
                if (table == null)
                {
                    problem = $"'{type}' (type of '{variable}') was not found as a table, view, entity or map in the metadata folders";
                }

                return table;
            }

            private void AnalyzeSelect(XppSelectStatement select)
            {
                var root = select.Root;
                var rootTable = ResolveBuffer(root?.Variable, select, out var problem);
                if (rootTable == null)
                {
                    context.Gap(problem.StartsWith("'", StringComparison.Ordinal) ? "metadata" : "unsupported", element.Id, method.Path, select.Line + 1, "Select not analysed: " + problem + ".");
                }

                var analysed = rootTable != null && select.IsUnderstood;
                if (rootTable != null && !select.IsUnderstood)
                {
                    context.Gap("unsupported", element.Id, method.Path, select.Line + 1, "Where clause not fully understood (" + string.Join("; ", select.Unsupported.Take(3)) + "); index coverage not assessed.");
                }

                if (analysed)
                {
                    context.Result.SelectsAnalyzed++;
                    for (var t = 0; t < select.Tables.Count; t++)
                    {
                        var buffer = select.Tables[t];
                        string joinProblem = null;
                        var table = t == 0 ? rootTable : ResolveBuffer(buffer.Variable, select, out joinProblem);
                        if (table == null)
                        {
                            context.Gap("metadata", element.Id, method.Path, select.Line + 1, $"Joined buffer not analysed: {joinProblem}.");
                            continue;
                        }

                        // Join keys count for every buffer: SQL Server chooses the join order, so the other side can drive the seek.
                        var predicates = select.PredicatesOn(buffer.Variable).ToList();
                        CheckIndexCoverage(select, buffer, table, predicates);
                    }
                }

                CheckLoop(select, rootTable);
                if (analysed)
                {
                    CheckBroadFetch(select, rootTable);
                    CheckFirstOnly(select, rootTable);
                }

                if (rootTable != null)
                {
                    CheckUnusedForUpdate(select, rootTable);
                }
            }

            private void CheckIndexCoverage(XppSelectStatement select, XppSelectTable buffer, TableInfo table, List<XppPredicate> predicates)
            {
                if (table.Kind != "Table")
                {
                    context.Gap("unsupported", element.Id, method.Path, select.Line + 1,
                        $"Select on {table.Kind.ToLowerInvariant()} {table.Name}: index coverage depends on the tables behind it and is not assessed.");
                    return;
                }

                if (table.IsTemporary || predicates.Count == 0)
                {
                    return; // temporary tables and unfiltered reads are not index lookups
                }

                var unknown = predicates.Where(p => !table.HasField(p.Field)).Select(p => p.Field).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (unknown.Count > 0)
                {
                    context.Gap("metadata", element.Id, method.Path, select.Line + 1,
                        $"{string.Join(", ", unknown)} not found on {table.Name} or its extensions{(table.Extends != null ? " (it extends " + table.Extends + "; inherited fields are not resolved)" : string.Empty)}; index coverage not assessed.");
                    return;
                }

                if (table.UnreadableExtensions.Count > 0)
                {
                    context.Gap("metadata", element.Id, method.Path, select.Line + 1,
                        $"{table.UnreadableExtensions.Count} extension(s) of {table.Name} could not be read, so its index list is incomplete; index coverage not assessed.");
                    return;
                }

                var coverage = IndexCoverage.Evaluate(table, predicates);
                if (coverage.Status == CoverageStatus.Covered || coverage.Status == CoverageStatus.NoSeekablePredicate)
                {
                    return;
                }

                var rule = coverage.Status == CoverageStatus.LeadingKeyGap ? PerformanceRules.IndexLeadingKey : PerformanceRules.IndexGap;
                var finding = NewFinding(rule, select.Line);
                var fields = predicates.Where(p => p.Kind != PredicateKind.NotSargable).Select(p => p.Field).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                finding.PredicateFields.AddRange(fields);
                finding.ClosestIndexes.AddRange(coverage.Closest.Select(m => m.Index.Display + (m.Index.IsImplicit ? " — implicit" : string.Empty)));
                var closest = coverage.Closest.FirstOrDefault(m => m.Overlap > 0);
                var lookup = $"{MethodDisplay} filters {table.Name} by {Describe(predicates)}";
                var inLoop = select.Loop != null;
                var cachedWhole = string.Equals(table.CacheLookup, "EntireTable", StringComparison.OrdinalIgnoreCase);

                if (coverage.Status == CoverageStatus.LeadingKeyGap && closest != null)
                {
                    var lead = closest.Index.Fields[0];
                    finding.Title = $"{table.Name}: closest index starts with {lead}, which this lookup does not constrain";
                    finding.Evidence.Add($"{lookup}.");
                    finding.Evidence.Add($"The closest declared index is {closest.Index.Display}{(closest.Index.Extension != null ? " from extension " + closest.Index.Extension : string.Empty)}; it contains {closest.Overlap} of the predicate field(s), but its leading key {lead} is not constrained.");
                }
                else
                {
                    finding.Title = $"{table.Name}: no declared index contains {string.Join(", ", fields)}";
                    finding.Evidence.Add($"{lookup}.");
                    finding.Evidence.Add($"None of the {table.Indexes.Count(i => !i.IsImplicit)} declared index(es) of {table.Name}{(table.Extensions.Count > 0 ? " and its " + table.Extensions.Count + " extension(s)" : string.Empty)} contains {string.Join(" or ", fields)}.");
                }

                finding.Evidence.Add("Statement: " + select.Text);
                finding.Evidence.Add(table.PerCompany
                    ? (select.Options.Contains("crosscompany")
                        ? "crossCompany on a per-company table: DataAreaId (the kernel's implicit leading key column) is not constrained by this statement."
                        : "Per-company table: the kernel adds DataAreaId to this query and to every index, so company scoping is covered.")
                    : "Shared table (SaveDataPerCompany = No): no DataAreaId prefix.");
                if (buffer.IndexHint != null)
                {
                    finding.Evidence.Add($"The statement names index {buffer.IndexHint}.");
                }

                if (select.Tables.Count > 1)
                {
                    finding.Evidence.Add($"The statement joins {select.Tables.Count} buffers; join keys were counted as seekable, and SQL Server chooses the join order.");
                }

                if (select.IgnoredConditions.Count > 0)
                {
                    finding.Evidence.Add("Not used for index matching (OR group): " + string.Join("; ", select.IgnoredConditions.Take(2)) + ".");
                }

                if (inLoop)
                {
                    finding.Evidence.Add($"Runs inside a {select.Loop.Kind} loop (line {select.Loop.Line + 1}).");
                }

                if (IsLookupMethodName(method.Name))
                {
                    finding.Evidence.Add($"{method.Name} is a lookup method; such methods are typically called from many places.");
                }

                finding.Severity = cachedWhole ? FindingSeverity.Low : inLoop ? FindingSeverity.High : FindingSeverity.Medium;
                if (cachedWhole)
                {
                    finding.Evidence.Add($"{table.Name} is cached EntireTable: lookups are usually served from the cache.");
                }

                // Confidence: the lookup was fully understood and the metadata is complete; crossCompany or an index hint add uncertainty.
                finding.Confidence = select.Options.Contains("crosscompany") || buffer.IndexHint != null || select.Tables.Count > 1 || select.IgnoredConditions.Count > 0
                    ? FindingConfidence.Medium
                    : FindingConfidence.High;
                finding.Consequence = $"Without an index that leads with a constrained field, SQL Server may scan {table.Name} (or a large part of an index) for each execution; the cost grows with the table size.";
                if (coverage.CandidateKey.Count > 0 && finding.Confidence == FindingConfidence.High)
                {
                    finding.CandidateKey = string.Join(", ", coverage.CandidateKey);
                    finding.NextStep = $"If this lookup is frequent, evaluate an index on {table.Name} leading with {finding.CandidateKey} " +
                                       $"({(coverage.EqualityFields.Count > 0 ? "equality fields first" : "range field")}{(coverage.RangeFields.Count > 0 && coverage.EqualityFields.Count > 0 ? ", then the range field" : string.Empty)}). " +
                                       "An extra index adds write cost to every insert, update and delete on the table and uses storage; Xora never creates indexes.";
                }
                else
                {
                    finding.NextStep = $"Check how often {MethodDisplay} runs and how large {table.Name} is before deciding whether an index or a different lookup is needed.";
                }

                finding.Validation = "On an environment with representative data, capture the actual execution plan (and logical reads) of this statement, e.g. with Trace Parser or Query Store, " +
                                     "before and after the change. Keep the change only if the plan changes from a scan to a seek and the cost drops.";
                finding.Checks.Add(new FindingCheck { Aspect = "Declared index coverage", Status = "established", Text = coverage.Status == CoverageStatus.NoIndex ? "No declared index contains the predicate fields." : "No declared index leads with a constrained field." });
                finding.Checks.Add(new FindingCheck { Aspect = "Physical index presence", Status = "unverified", Text = "Xora reads declared metadata; the database may differ (indexes disabled, added outside metadata, not synchronized)." });
                finding.Checks.Add(new FindingCheck { Aspect = "Optimizer usage", Status = "unverified", Text = "Only an actual execution plan shows which index SQL Server uses." });
                context.Add(finding);
            }

            private static string Describe(IEnumerable<XppPredicate> predicates) =>
                string.Join(" and ", predicates.Select(p => p.Field + (p.Kind == PredicateKind.Equal ? " (equality)" : p.Kind == PredicateKind.In ? " (in)" : p.Kind == PredicateKind.Range ? " (range)" : " (" + p.Operator + ", not seekable)")).Distinct());

            private static bool IsLookupMethodName(string name) =>
                name != null && (name.StartsWith("find", StringComparison.OrdinalIgnoreCase) || name.StartsWith("exist", StringComparison.OrdinalIgnoreCase));

            private void CheckLoop(XppSelectStatement select, TableInfo table)
            {
                var loop = select.Loop;
                if (loop == null)
                {
                    return;
                }

                var finding = NewFinding(PerformanceRules.SelectInLoop, select.Line);
                var outer = loop.Kind == "while select" ? string.Join(", ", loop.Variables) : null;
                var correlated = outer != null && select.Predicates.Any(p => loop.Variables.Any(v => (p.ValueText ?? string.Empty).StartsWith(v + ".", StringComparison.OrdinalIgnoreCase)));
                var target = table?.Name ?? select.Root?.Variable ?? "a table";
                finding.Title = correlated
                    ? $"Select on {target} for each row of the while select over {outer}"
                    : $"{(select.IsWhileSelect ? "Nested while select" : "Select")} on {target} inside a {loop.Kind} loop";
                finding.Evidence.Add($"{MethodDisplay}: the {loop.Kind} loop starts on line {loop.Line + 1}; this statement is on line {select.Line + 1}, inside its body.");
                finding.Evidence.Add("Statement: " + select.Text);
                if (correlated)
                {
                    finding.Evidence.Add($"Its where clause uses fields of {outer}, the buffer of the outer loop: one query per outer row.");
                }

                var cached = table != null && CachedLookups.Contains(table.CacheLookup ?? string.Empty) && select.Options.Contains("firstonly");
                if (cached)
                {
                    finding.Evidence.Add($"{table.Name} has CacheLookup {table.CacheLookup}: repeated keys may be served from the record cache.");
                }

                finding.Severity = cached ? FindingSeverity.Low : loop.Kind == "while select" ? FindingSeverity.High : FindingSeverity.Medium;
                finding.Confidence = FindingConfidence.High;
                finding.Consequence = "One database round trip per iteration: the total time grows with the number of rows the loop processes.";
                finding.NextStep = correlated
                    ? $"Check whether {target} can be joined in the outer select (join, exists join or outer join), or the work done set-based (insert_recordset, update_recordset)."
                    : "Check whether the statement can move before the loop, be replaced by a join on the loop's own select, or its results be cached in a Map when keys repeat.";
                finding.Validation = "Run the process with a trace: the number of executions of this statement should equal the number of loop iterations. Compare total time before and after the change.";
                finding.Checks.Add(new FindingCheck { Aspect = "Statement inside the loop body", Status = "established", Text = "From the source structure." });
                finding.Checks.Add(new FindingCheck { Aspect = "Number of iterations", Status = "unverified", Text = "Depends on the data; a trace shows the actual execution count." });
                context.Add(finding);
            }

            private void CheckBroadFetch(XppSelectStatement select, TableInfo table)
            {
                var root = select.Root;
                if (select.Tables.Count != 1 || root.FieldList != null || table.Kind != "Table" || table.IsTemporary ||
                    select.Options.Contains("forupdate") || select.Options.Contains("pessimisticlock") || select.Options.Contains("optimisticlock") ||
                    CachedLookups.Contains(table.CacheLookup ?? string.Empty) || table.Fields.Count < BroadFetchMinTableFields)
                {
                    return; // only plain reads; cached tables need full records to use the record cache
                }

                var usage = analysis.UsageOf(root.Variable);
                if (usage.Escapes || usage.MethodsCalled.Count > 0 || usage.SelectCount != 1 || usage.FieldsRead.Count == 0 || usage.FieldsRead.Count > BroadFetchMaxFieldsUsed ||
                    !usage.FieldsRead.All(table.HasField))
                {
                    return;
                }

                var finding = NewFinding(PerformanceRules.BroadFetch, select.Line);
                var fields = usage.FieldsRead.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
                finding.Title = $"All {table.Fields.Count}+ fields of {table.Name} fetched; {fields.Count} used";
                finding.Evidence.Add($"{MethodDisplay} selects every field of {table.Name} ({table.Fields.Count} declared fields plus system fields) into {root.Variable}.");
                finding.Evidence.Add($"Afterwards the method reads only {string.Join(", ", fields)}; {root.Variable} is not passed on, returned, assigned or used to call a method.");
                finding.Evidence.Add("Statement: " + select.Text);
                finding.Severity = select.Loop != null ? FindingSeverity.Medium : FindingSeverity.Low;
                finding.Confidence = FindingConfidence.High;
                finding.Consequence = "More data is read and transferred than needed; wide rows also make covering indexes impossible.";
                finding.NextStep = $"Select only the fields used: select {(select.Options.Contains("firstonly") ? "firstonly " : string.Empty)}{string.Join(", ", fields.Where(f => !f.Equals("RecId", StringComparison.OrdinalIgnoreCase)).DefaultIfEmpty("RecId"))} from {root.Variable} …";
                finding.Validation = "Make sure no other field is read later (including in code added after this review), then compare the statement's logical reads in a trace before and after.";
                finding.Checks.Add(new FindingCheck { Aspect = "Fields used", Status = "established", Text = "Every use of the buffer in this method is a field read." });
                context.Add(finding);
            }

            /// <summary>
            /// A single-record select without <c>firstonly</c>: the kernel opens a cursor and fetches a block of rows.
            /// Reported only when the method never iterates the buffer with <c>next</c>, the select has no aggregate, and its
            /// equality predicates do not cover a unique index (which already limits the result to one row).
            /// </summary>
            private void CheckFirstOnly(XppSelectStatement select, TableInfo table)
            {
                var root = select.Root;
                if (select.IsWhileSelect || select.HasAggregate || table.Kind != "Table" || table.IsTemporary ||
                    select.Options.Any(o => o.StartsWith("firstonly", StringComparison.OrdinalIgnoreCase) || o.Equals("firstfast", StringComparison.OrdinalIgnoreCase)) ||
                    IsIteratedWithNext(root.Variable))
                {
                    return;
                }

                var equal = new HashSet<string>(select.PredicatesOn(root.Variable).Where(p => p.Kind == PredicateKind.Equal).Select(p => p.Field), StringComparer.OrdinalIgnoreCase);
                if (table.UnreadableExtensions.Count > 0 || select.PredicatesOn(root.Variable).Any(p => !table.HasField(p.Field)))
                {
                    return; // incomplete metadata: uniqueness cannot be judged
                }

                var unique = table.Indexes.FirstOrDefault(i => i.Enabled && !i.AllowDuplicates && i.Fields.Count > 0 && i.Fields.All(equal.Contains));
                if (unique != null)
                {
                    return;
                }

                var finding = NewFinding(PerformanceRules.MissingFirstOnly, select.Line);
                finding.Title = $"Select on {table.Name} without firstonly";
                finding.Evidence.Add($"{MethodDisplay} reads one {table.Name} record into {root.Variable} with a plain select (not while select) and no firstonly.");
                finding.Evidence.Add($"The method never moves to the next row (no 'next {root.Variable}'), and the field list has no aggregate.");
                finding.Evidence.Add(equal.Count == 0
                    ? "The statement has no equality predicates, so more than one row can match."
                    : $"Its equality predicates ({string.Join(", ", equal)}) do not cover a unique index of {table.Name}, so more than one row can match.");
                finding.Evidence.Add("Statement: " + select.Text);
                finding.Severity = FindingSeverity.Low;
                finding.Confidence = FindingConfidence.High;
                finding.Consequence = "Without firstonly the kernel opens a cursor and fetches a block of rows although only the first is used; SQL Server also cannot optimise for a single row.";
                finding.NextStep = $"Add firstonly: select firstonly {(select.Options.Count > 0 ? string.Join(" ", select.Options) + " " : string.Empty)}{(root.FieldList != null ? string.Join(", ", root.FieldList) + " from " : string.Empty)}{root.Variable} …";
                finding.Validation = "Compare the statement in a trace before and after (TOP 1 in the SQL text, fewer rows fetched). The result in X++ does not change: only the first row was used.";
                finding.Checks.Add(new FindingCheck { Aspect = "Only the first row is used", Status = "established", Text = "No next on the buffer in this method." });
                finding.Checks.Add(new FindingCheck { Aspect = "More than one row can match", Status = "established", Text = "No unique index is covered by the equality predicates." });
                context.Add(finding);
            }

            private bool IsIteratedWithNext(string variable)
            {
                var tokens = analysis.Tokens;
                for (var i = 0; i + 1 < tokens.Count; i++)
                {
                    if (tokens[i].Is("next") && tokens[i + 1].Is(variable))
                    {
                        return true;
                    }
                }

                return false;
            }

            /// <summary>
            /// <c>select forupdate</c> into a buffer declared in this method that is never updated, deleted or written, and never
            /// leaves the method: the update intent (and, with pessimistic concurrency, the update lock) is not needed.
            /// </summary>
            private void CheckUnusedForUpdate(XppSelectStatement select, TableInfo table)
            {
                var root = select.Root;
                if (!select.Options.Contains("forupdate") || root?.Variable == null || table.Kind != "Table" || table.IsTemporary || !IsLocalVariable(root.Variable))
                {
                    return;
                }

                // Any method call on the buffer may write it (a table method such as doDeleteLen() updates or deletes 'this').
                var usage = analysis.UsageOf(root.Variable);
                if (usage.Escapes || usage.MethodsCalled.Count > 0)
                {
                    return;
                }

                var pessimistic = select.Options.Contains("pessimisticlock");
                var finding = NewFinding(PerformanceRules.ForUpdateUnused, select.Line);
                finding.Title = $"{table.Name} selected forupdate but never written";
                finding.Evidence.Add($"{MethodDisplay} selects {root.Variable} ({table.Name}) forupdate{(pessimistic ? " with pessimisticlock" : string.Empty)}.");
                finding.Evidence.Add($"{root.Variable} is declared in this method; no method is called on it (no update, delete or write), it is not passed on, returned or assigned to anything, and no field of it is assigned.");
                finding.Evidence.Add("Statement: " + select.Text);
                finding.Severity = pessimistic ? FindingSeverity.Medium : FindingSeverity.Low;
                finding.Confidence = FindingConfidence.High;
                finding.Consequence = pessimistic
                    ? "pessimisticlock takes an update lock on every row read and holds it until the transaction ends, blocking other sessions that update or lock the same rows."
                    : "Inside a transaction the rows are read for update: with pessimistic concurrency (the table's OccEnabled = No) they stay locked until the transaction ends; with optimistic concurrency the extra cost is small.";
                finding.NextStep = "Remove forupdate (and pessimisticlock) from the statement, unless code added later is meant to write the record.";
                finding.Validation = "Run the process and confirm the same result; with a SQL trace the statement no longer carries an update lock hint (UPDLOCK) under pessimistic concurrency.";
                finding.Checks.Add(new FindingCheck { Aspect = "Record not written", Status = "established", Text = "Every use of the buffer in this method was found." });
                finding.Checks.Add(new FindingCheck { Aspect = "Locking behaviour", Status = "unverified", Text = "Depends on the table's concurrency model and the caller's transaction." });
                context.Add(finding);
            }

            /// <summary>Declared in the method body: not a parameter (written before the first brace) and not a class member.</summary>
            private bool IsLocalVariable(string variable)
            {
                var tokens = analysis.Tokens;
                var body = tokens.FindIndex(t => t.Is("{"));
                if (body < 0)
                {
                    return false;
                }

                for (var i = 0; i < body; i++)
                {
                    if (tokens[i].Is(variable))
                    {
                        return false; // parameter: the caller owns the record
                    }
                }

                for (var i = body + 1; i + 1 < tokens.Count; i++)
                {
                    var previous = tokens[i - 1];
                    if (tokens[i].Is(variable) && previous.Kind == XppTokenKind.Identifier && analysis.VariableTypes.TryGetValue(variable, out var type) && previous.Is(type) &&
                        (tokens[i + 1].Is(";") || tokens[i + 1].Is(",") || tokens[i + 1].Is("=")))
                    {
                        return true;
                    }
                }

                return false; // a class member or undeclared
            }

            private static readonly HashSet<string> RowWrites = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "insert", "update", "delete", "doInsert", "doUpdate", "doDelete", "write",
            };

            /// <summary>insert/update/delete on a table buffer inside a loop: one round trip per iteration, a set-based candidate.</summary>
            private void CheckWritesInLoops()
            {
                var tokens = analysis.Tokens;
                var groups = new Dictionary<string, (XppLoop Loop, string Variable, TableInfo Table, List<(string Op, int Line)> Ops)>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i + 4 < tokens.Count; i++)
                {
                    var t = tokens[i];
                    if (t.Kind != XppTokenKind.Identifier || (i > 0 && (tokens[i - 1].Is(".") || tokens[i - 1].Is("::"))) || !tokens[i + 1].Is(".") ||
                        !RowWrites.Contains(tokens[i + 2].Text) || !tokens[i + 3].Is("(") || !tokens[i + 4].Is(")"))
                    {
                        continue;
                    }

                    var loop = analysis.LoopAt(t.Offset);
                    if (loop == null || !analysis.VariableTypes.TryGetValue(t.Text, out var type))
                    {
                        continue;
                    }

                    var table = context.Repository.GetTable(type);
                    if (table == null || table.Kind != "Table" || string.Equals(table.TableType, "InMemory", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var key = loop.BodyStart + "|" + t.Text;
                    if (!groups.TryGetValue(key, out var group))
                    {
                        groups[key] = group = (loop, t.Text, table, new List<(string, int)>());
                    }

                    group.Ops.Add((tokens[i + 2].Text, t.Line));
                }

                foreach (var group in groups.Values)
                {
                    var (loop, variable, table, ops) = group;
                    var first = ops[0];
                    var kinds = ops.Select(o => o.Op.ToLowerInvariant().Replace("do", string.Empty)).Distinct().ToList();
                    var ownRow = loop.Kind == "while select" && loop.Variables.Contains(variable, StringComparer.OrdinalIgnoreCase);
                    var finding = NewFinding(PerformanceRules.WriteInLoop, first.Line);
                    finding.Title = ownRow
                        ? $"{table.Name} {string.Join("/", kinds)} row by row in the while select over {variable}"
                        : $"{table.Name}.{first.Op}() inside a {loop.Kind} loop";
                    finding.Evidence.Add($"{MethodDisplay}: {string.Join(", ", ops.Select(o => $"{variable}.{o.Op}() on line {o.Line + 1}"))}, inside the {loop.Kind} loop that starts on line {loop.Line + 1}.");
                    if (ownRow)
                    {
                        finding.Evidence.Add($"{variable} is the buffer the loop iterates: each row is read and then written back one at a time.");
                    }

                    var overridden = OverriddenDataMethods(table, kinds);
                    if (overridden.Count > 0)
                    {
                        finding.Evidence.Add($"{table.Name} overrides {string.Join(", ", overridden.Select(m => m + "()"))}: a set-based statement or RecordInsertList on it also runs row by row unless skipDataMethods(true) is used, which skips that logic.");
                    }

                    if (table.IsTemporary)
                    {
                        finding.Evidence.Add($"{table.Name} is a {table.TableType} temporary table.");
                    }

                    finding.Severity = loop.Kind == "while select" ? FindingSeverity.High : FindingSeverity.Medium;
                    finding.Confidence = FindingConfidence.High;
                    finding.Consequence = "One database round trip per iteration (plus the table's insert/update/delete logic and its events): the cost grows linearly with the number of rows.";
                    var advice = new List<string>();
                    if (kinds.Contains("insert") || kinds.Contains("write"))
                    {
                        advice.Add("Collect new records in a RecordInsertList and call insertDatabase() once after the loop, or use insert_recordset when the values come from a select.");
                    }

                    if (kinds.Contains("update") || kinds.Contains("write"))
                    {
                        advice.Add(ownRow
                            ? $"Check whether update_recordset {variable} setting … where … can replace the loop (the same where clause, values computed in SQL)."
                            : "Check whether update_recordset can do the update set-based.");
                    }

                    if (kinds.Contains("delete"))
                    {
                        advice.Add($"Check whether delete_from {variable} where … can replace the loop.");
                    }

                    finding.NextStep = string.Join(" ", advice);
                    if (overridden.Count > 0)
                    {
                        finding.NextStep += $" Because {table.Name} overrides {string.Join("/", overridden)}, first decide whether that logic must run for these rows.";
                    }

                    finding.Validation = "Trace the process with representative data: the statement count should drop from one per row to one (or a few) after the change, with the same data result.";
                    finding.Checks.Add(new FindingCheck { Aspect = "Write inside the loop body", Status = "established", Text = "From the source structure." });
                    finding.Checks.Add(new FindingCheck { Aspect = "Number of iterations", Status = "unverified", Text = "Depends on the data; a trace shows the actual execution count." });
                    context.Add(finding);
                }
            }

            /// <summary>Which of insert/update/delete the table's own code overrides (the platform then runs set-based statements row by row).</summary>
            private List<string> OverriddenDataMethods(TableInfo table, IEnumerable<string> kinds)
            {
                var methods = context.TableSource(table)?.Methods;
                if (methods == null)
                {
                    return new List<string>();
                }

                return kinds.Where(k => methods.Any(m => string.Equals(m.Name, k, StringComparison.OrdinalIgnoreCase) && !m.Path.Contains("/DataSources/"))).ToList();
            }

            /// <summary>
            /// insert_recordset / update_recordset / delete_from on a table that overrides insert/update/delete, with no
            /// skipDataMethods(true) on the buffer before it: the platform silently converts the statement to a row-by-row loop.
            /// </summary>
            private void CheckSetBasedOperations()
            {
                var tokens = analysis.Tokens;
                for (var i = 0; i + 1 < tokens.Count; i++)
                {
                    var t = tokens[i];
                    var op = t.Is("insert_recordset") ? "insert" : t.Is("update_recordset") ? "update" : t.Is("delete_from") ? "delete" : null;
                    if (op == null || (i > 0 && tokens[i - 1].Is(".")))
                    {
                        continue;
                    }

                    var k = i + 1;
                    while (k < tokens.Count && (tokens[k].Is("crosscompany") || tokens[k].Is("forupdate")))
                    {
                        k++;
                    }

                    if (k >= tokens.Count || tokens[k].Kind != XppTokenKind.Identifier || !analysis.VariableTypes.TryGetValue(tokens[k].Text, out var type))
                    {
                        continue;
                    }

                    var variable = tokens[k].Text;
                    var table = context.Repository.GetTable(type);
                    if (table == null || table.Kind != "Table")
                    {
                        continue;
                    }

                    var overridden = OverriddenDataMethods(table, new[] { op });
                    if (overridden.Count == 0)
                    {
                        continue;
                    }

                    var skip = SkipDataMethodsBefore(variable, t.Offset);
                    if (skip != false)
                    {
                        continue; // skipDataMethods(true), or an argument the scanner cannot evaluate
                    }

                    var loop = analysis.LoopAt(t.Offset);
                    var finding = NewFinding(PerformanceRules.SetBasedDowngrade, t.Line);
                    finding.Title = $"{t.Text} on {table.Name} runs row by row: {table.Name}.{op}() is overridden";
                    finding.Evidence.Add($"{MethodDisplay} runs {t.Text} {variable} ({table.Name}) on line {t.Line + 1}.");
                    finding.Evidence.Add($"{table.Name} overrides {op}(); the platform then executes the statement one record at a time so that the method runs for each row.");
                    finding.Evidence.Add($"{variable}.skipDataMethods(true) is not called before the statement in this method.");
                    if (loop != null)
                    {
                        finding.Evidence.Add($"The statement is inside a {loop.Kind} loop (line {loop.Line + 1}).");
                    }

                    finding.Severity = loop != null ? FindingSeverity.High : FindingSeverity.Medium;
                    finding.Confidence = FindingConfidence.High;
                    finding.Consequence = $"The statement looks set-based but costs one round trip (and one {op}() call) per affected row.";
                    finding.NextStep = $"Read {table.Name}.{op}(). If its logic is not needed for these rows, call {variable}.skipDataMethods(true) before the statement (the logic is then skipped). If it is needed, the statement already runs row by row; keep it, or move the logic into the statement.";
                    finding.Validation = "Trace the process: before the change the trace shows one statement per row; after it, a single set-based statement.";
                    finding.Checks.Add(new FindingCheck { Aspect = $"{op}() overridden on {table.Name}", Status = "established", Text = "From the table's own code." });
                    finding.Checks.Add(new FindingCheck { Aspect = "Other downgrade causes", Status = "unverified", Text = "Database log, alerts, delete actions, event handlers or Chain of Command in other models also force row-by-row execution." });
                    context.Add(finding);
                }
            }

            /// <summary>True: skipDataMethods(true) before the offset; null: called with a value the scanner cannot read; false: not called.</summary>
            private bool? SkipDataMethodsBefore(string variable, int offset)
            {
                var tokens = analysis.Tokens;
                bool? result = false;
                for (var i = 0; i + 4 < tokens.Count && tokens[i].Offset < offset; i++)
                {
                    if (tokens[i].Is(variable) && tokens[i + 1].Is(".") && tokens[i + 2].Is("skipDataMethods") && tokens[i + 3].Is("("))
                    {
                        result = tokens[i + 4].Is("true") ? true : tokens[i + 4].Is("false") ? (bool?)false : null;
                    }
                }

                return result;
            }

            /// <summary>
            /// A dialog or prompt between ttsbegin and ttscommit: the transaction (and every lock it holds) stays open while
            /// the user decides.
            /// </summary>
            private void CheckDialogsInTransaction()
            {
                var tokens = analysis.Tokens;
                var depth = 0;
                var ttsLine = -1;
                var hits = new List<(string What, int Line)>();
                for (var i = 0; i < tokens.Count; i++)
                {
                    var t = tokens[i];
                    var member = i > 0 && (tokens[i - 1].Is(".") || tokens[i - 1].Is("::"));
                    if (!member && t.Is("ttsbegin"))
                    {
                        if (depth++ == 0)
                        {
                            ttsLine = t.Line;
                        }

                        continue;
                    }

                    if (!member && (t.Is("ttscommit") || t.Is("ttsabort")))
                    {
                        depth = Math.Max(0, depth - 1);
                        continue;
                    }

                    if (depth == 0 || i + 3 >= tokens.Count)
                    {
                        continue;
                    }

                    if (t.Is("Box") && tokens[i + 1].Is("::") && tokens[i + 3].Is("("))
                    {
                        hits.Add(("Box::" + tokens[i + 2].Text + "()", t.Line));
                    }
                    else if (t.Kind == XppTokenKind.Identifier && tokens[i + 1].Is(".") && tokens[i + 3].Is("(") && !member)
                    {
                        var call = tokens[i + 2].Text;
                        analysis.VariableTypes.TryGetValue(t.Text, out var type);
                        var isDialog = type != null && (type.StartsWith("Dialog", StringComparison.OrdinalIgnoreCase) || type.Equals("FormRun", StringComparison.OrdinalIgnoreCase));
                        if ((isDialog && (call.Equals("run", StringComparison.OrdinalIgnoreCase) || call.Equals("wait", StringComparison.OrdinalIgnoreCase))) ||
                            call.Equals("prompt", StringComparison.OrdinalIgnoreCase))
                        {
                            hits.Add((t.Text + "." + call + "()", t.Line));
                        }
                    }
                }

                if (hits.Count == 0)
                {
                    return;
                }

                var finding = NewFinding(PerformanceRules.DialogInTransaction, hits[0].Line);
                finding.Title = $"User interaction inside a transaction: {hits[0].What}";
                finding.Evidence.Add($"{MethodDisplay} opens a transaction with ttsbegin on line {ttsLine + 1}.");
                finding.Evidence.Add($"Before the matching ttscommit it waits for the user: {string.Join(", ", hits.Select(h => $"{h.What} on line {h.Line + 1}"))}.");
                finding.Severity = FindingSeverity.High;
                finding.Confidence = FindingConfidence.High;
                finding.Consequence = "Every lock taken in the transaction is held while the dialog is open (seconds to minutes), blocking other users and batch jobs that touch the same rows.";
                finding.NextStep = "Ask the user before ttsbegin (or after ttscommit), and keep the transaction to the database work only.";
                finding.Validation = "Open the dialog and, from another session, update a record the transaction has written: it waits until the dialog is closed. After the change it does not.";
                finding.Checks.Add(new FindingCheck { Aspect = "Dialog between ttsbegin and ttscommit", Status = "established", Text = "From the source structure of this method." });
                finding.Checks.Add(new FindingCheck { Aspect = "Locks held at that point", Status = "unverified", Text = "Depends on what the transaction wrote or locked before the dialog." });
                context.Add(finding);
            }

            private void AnalyzeStaticCalls()
            {
                var lookups = analysis.StaticCalls.Where(c => IsLookupMethodName(c.Method)).ToList();
                foreach (var call in lookups.Where(c => c.Loop != null))
                {
                    var table = context.Repository.GetTable(call.Type);
                    if (table == null || table.Kind != "Table" || table.IsTemporary || CachedLookups.Contains(table.CacheLookup ?? string.Empty))
                    {
                        continue; // only uncached table lookups: the record cache absorbs repeated keys of cached tables
                    }

                    // Report only what the source establishes: arguments taken from the loop's own rows (one lookup per
                    // row), or arguments that nothing in the loop body changes (the same lookup on every iteration).
                    var argumentNames = new HashSet<string>(XppQueryScanner.Tokenize(call.Arguments).Where(t => t.Kind == XppTokenKind.Identifier).Select(t => t.Text), StringComparer.OrdinalIgnoreCase);
                    var perRow = call.Loop.Variables.Where(argumentNames.Contains).ToList();
                    var invariant = perRow.Count == 0 && argumentNames.Count > 0 && !AssignedInside(argumentNames, call.Loop);
                    if (perRow.Count == 0 && !invariant)
                    {
                        continue;
                    }

                    var finding = NewFinding(PerformanceRules.LookupInLoop, call.Line);
                    var implementation = context.TableSource(table)?.Methods.FirstOrDefault(m => string.Equals(m.Name, call.Method, StringComparison.OrdinalIgnoreCase));
                    var selects = implementation == null ? 0 : XppQueryScanner.Analyze(implementation.Source).Selects.Count;
                    finding.Title = perRow.Count > 0
                        ? $"{call.Type}::{call.Method} for each row of the while select over {string.Join(", ", perRow)}"
                        : $"{call.Type}::{call.Method}({call.Arguments}) repeated on every iteration of a {call.Loop.Kind} loop";
                    finding.Evidence.Add($"{MethodDisplay} calls {call.Type}::{call.Method}({call.Arguments}) on line {call.Line + 1}, inside the {call.Loop.Kind} loop that starts on line {call.Loop.Line + 1}.");
                    finding.Evidence.Add(perRow.Count > 0
                        ? $"Its arguments come from {string.Join(", ", perRow)}, the buffer the loop iterates: one lookup per row."
                        : "No argument is assigned inside the loop body: every iteration looks up the same key.");
                    if (implementation != null)
                    {
                        finding.Evidence.Add(selects > 0 ? $"{call.Type}::{call.Method} runs {selects} select statement(s)." : $"{call.Type}::{call.Method} contains no select statement of its own.");
                    }

                    finding.Evidence.Add($"{table.Name} has no record cache (CacheLookup {table.CacheLookup ?? "not set"}).");
                    finding.Severity = FindingSeverity.Medium;
                    finding.Confidence = perRow.Count > 0 && selects > 0 ? FindingConfidence.High : FindingConfidence.Medium;
                    finding.Consequence = perRow.Count > 0 ? "One database round trip per row of the loop." : "The same record is read again on every iteration.";
                    finding.NextStep = perRow.Count > 0
                        ? $"Check whether {table.Name} can be joined in the loop's select (join or outer join on the same key), so it is read with the rows."
                        : "Look the record up once before the loop and reuse it.";
                    finding.Validation = "Trace the process and compare the number of executions of the lookup's statement with the number of iterations.";
                    finding.Checks.Add(new FindingCheck { Aspect = "Call inside the loop body", Status = "established", Text = "From the source structure." });
                    finding.Checks.Add(new FindingCheck { Aspect = "Number of iterations", Status = "unverified", Text = "Depends on the data; a trace shows the actual execution count." });
                    context.Add(finding);
                }

                foreach (var group in lookups.Where(c => c.Loop == null)
                             .GroupBy(c => c.Type + "::" + c.Method + "(" + c.Arguments + ")", StringComparer.OrdinalIgnoreCase)
                             .Where(g => g.Count() > 1))
                {
                    var calls = group.OrderBy(c => c.Offset).ToList();
                    var first = calls[0];
                    var table = context.Repository.GetTable(first.Type);
                    if (table == null || table.Kind != "Table" || string.IsNullOrWhiteSpace(first.Arguments) || ArgumentsChangeBetween(first, calls[calls.Count - 1]))
                    {
                        continue;
                    }

                    var finding = NewFinding(PerformanceRules.RepeatedLookup, calls[1].Line);
                    var cached = CachedLookups.Contains(table.CacheLookup ?? string.Empty);
                    finding.Title = $"{first.Type}::{first.Method}({first.Arguments}) called {calls.Count} times with the same arguments";
                    finding.Evidence.Add($"{MethodDisplay} calls {group.Key} on lines {string.Join(", ", calls.Select(c => c.Line + 1))}.");
                    finding.Evidence.Add("No argument is assigned between the calls.");
                    finding.Evidence.Add(cached ? $"{table.Name} has CacheLookup {table.CacheLookup}: the repeated calls may be served from the record cache." : $"{table.Name} has no record cache.");
                    finding.Severity = cached ? FindingSeverity.Low : FindingSeverity.Medium;
                    finding.Confidence = FindingConfidence.High;
                    finding.Consequence = "The same record is read more than once.";
                    finding.NextStep = "Read the record once into a local variable and reuse it.";
                    finding.Validation = "A trace of this method should show the statement once after the change.";
                    context.Add(finding);
                }
            }

            /// <summary>True when one of the names is assigned (or re-read as a buffer) inside the loop body, or the loop has a header that may change it.</summary>
            private bool AssignedInside(HashSet<string> names, XppLoop loop)
            {
                var tokens = analysis.Tokens;
                for (var i = 0; i + 1 < tokens.Count; i++)
                {
                    var t = tokens[i];
                    var inLoop = t.Offset >= loop.BodyStart && t.Offset < loop.BodyEnd || (t.Line == loop.Line && loop.Kind == "for");
                    if (!inLoop || t.Kind != XppTokenKind.Identifier || !names.Contains(t.Text))
                    {
                        continue;
                    }

                    var next = tokens[i + 1];
                    if (next.Is("=") || next.Is("+=") || next.Is("-=") || next.Is("++") || next.Is("--") || (next.Is(".") && i + 3 < tokens.Count && tokens[i + 3].Is("=")) ||
                        (i > 0 && (tokens[i - 1].Is("select") || tokens[i - 1].Is("from") || tokens[i - 1].Is("next") || tokens[i - 1].Is("++") || tokens[i - 1].Is("--"))))
                    {
                        return true; // assigned or re-selected
                    }
                }

                // A for loop changes its own counter; a while loop changes something to terminate.
                return loop.Kind == "while" || loop.Kind == "do";
            }

            /// <summary>True when an identifier used in the arguments is assigned between the two calls.</summary>
            private bool ArgumentsChangeBetween(XppStaticCall first, XppStaticCall last)
            {
                var names = new HashSet<string>(XppQueryScanner.Tokenize(first.Arguments).Where(t => t.Kind == XppTokenKind.Identifier).Select(t => t.Text), StringComparer.OrdinalIgnoreCase);
                var tokens = analysis.Tokens;
                for (var i = 0; i + 1 < tokens.Count; i++)
                {
                    var t = tokens[i];
                    if (t.Offset <= first.Offset || t.Offset >= last.Offset)
                    {
                        continue;
                    }

                    if (t.Kind == XppTokenKind.Identifier && names.Contains(t.Text) &&
                        (tokens[i + 1].Is("=") || tokens[i + 1].Is("+=") || tokens[i + 1].Is("-=") || tokens[i + 1].Is("++") || tokens[i + 1].Is("--") ||
                         (tokens[i + 1].Is(".") && i + 3 < tokens.Count && tokens[i + 3].Is("="))))
                    {
                        return true;
                    }

                    if (t.Kind == XppTokenKind.Identifier && names.Contains(t.Text) && i > 0 && (tokens[i - 1].Is("select") || tokens[i - 1].Is("from") || tokens[i - 1].Is("next")))
                    {
                        return true; // the buffer is re-read
                    }
                }

                return false;
            }
        }

        /// <summary>Rules on a form's data sources, the views/queries behind them, grid display methods and lifecycle code.</summary>
        private sealed class FormRules
        {
            private readonly ScanContext context;
            private readonly FormInfo form;
            private readonly string scopeExtension;
            private readonly ElementRef element;

            public FormRules(ScanContext context, FormInfo form, string scopeExtension)
            {
                this.context = context;
                this.form = form;
                this.scopeExtension = scopeExtension;
                element = new ElementRef
                {
                    Id = "/Forms/" + form.Name,
                    Name = scopeExtension ?? form.Name,
                    Kind = scopeExtension != null ? "FormExtension" : "Form",
                    File = scopeExtension != null ? form.Extensions.FirstOrDefault(e => e.Name == scopeExtension)?.File ?? form.Location.File : form.Location.File,
                };
            }

            /// <summary>The data sources this scan may report on: all of an own form's, or the ones the extension adds.</summary>
            private bool Owns(FormDataSourceInfo ds) =>
                scopeExtension == null ? ds.Extension == null || IsScopeExtension(ds.Extension) : string.Equals(ds.Extension, scopeExtension, StringComparison.OrdinalIgnoreCase);

            private bool IsScopeExtension(string extension) =>
                form.Extensions.Any(e => string.Equals(e.Name, extension, StringComparison.OrdinalIgnoreCase) && string.Equals(e.Package, context.Package.Name, StringComparison.OrdinalIgnoreCase));

            public void Run()
            {
                foreach (var file in form.UnreadableExtensions)
                {
                    context.Gap("unreadable", element.Id, null, null, "Form extension could not be read: " + Path.GetFileName(file));
                }

                var queries = StartupQueries();
                CheckStructure(queries);
                CheckStartupQueryCount(queries);
                CheckDisplayMethods();
                if (scopeExtension == null)
                {
                    CheckLifecycle();
                    CheckUnconstrainedRoots(queries);
                    foreach (var method in form.Source?.Methods ?? new List<MethodSource>())
                    {
                        var dynamic = XppQueryScanner.Analyze(method.Source).DynamicQueries;
                        if (dynamic.Count > 0 && method.Path.Contains("/DataSources/"))
                        {
                            context.Gap("dynamic", element.Id, method.Path, dynamic[0].Line + 1,
                                "Changes the data source query at runtime (" + string.Join(", ", dynamic.Select(d => d.What).Distinct().Take(4)) + "); which joins and ranges execute is not resolved.");
                        }
                    }
                }
            }

            private sealed class StartupQuery
            {
                public FormDataSourceInfo Root { get; set; }

                /// <summary>Data sources in this query (the root and data sources joined into it).</summary>
                public List<FormDataSourceInfo> Members { get; } = new List<FormDataSourceInfo>();

                /// <summary>How the query is started: root, or the Active/Delayed link from its parent.</summary>
                public string Trigger { get; set; }
            }

            private IEnumerable<FormDataSourceInfo> ChildrenOf(FormDataSourceInfo ds) =>
                form.DataSources.Where(c => string.Equals(c.JoinSource, ds.Name, StringComparison.OrdinalIgnoreCase));

            /// <summary>
            /// The queries that run when the form opens: one per root data source (with every data source joined into it),
            /// plus one per Active/Delayed data source linked to them (each runs for the first active record). Passive data
            /// sources are left out.
            /// </summary>
            private List<StartupQuery> StartupQueries()
            {
                var queries = new List<StartupQuery>();
                var pending = new Queue<(FormDataSourceInfo ds, string trigger)>(form.DataSources.Where(d => d.IsRoot).Select(d => (d, "root")));
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (pending.Count > 0)
                {
                    var (start, trigger) = pending.Dequeue();
                    if (!seen.Add(start.Name ?? string.Empty))
                    {
                        continue;
                    }

                    var query = new StartupQuery { Root = start, Trigger = trigger };
                    var stack = new Stack<FormDataSourceInfo>();
                    stack.Push(start);
                    while (stack.Count > 0)
                    {
                        var ds = stack.Pop();
                        query.Members.Add(ds);
                        foreach (var child in ChildrenOf(ds))
                        {
                            if (child.JoinedIntoParentQuery)
                            {
                                if (seen.Add(child.Name ?? string.Empty))
                                {
                                    stack.Push(child);
                                }
                            }
                            else if (child.EffectiveLinkType == "Active" || child.EffectiveLinkType == "Delayed")
                            {
                                pending.Enqueue((child, child.EffectiveLinkType + " link from " + ds.Name));
                            }
                        }
                    }

                    queries.Add(query);
                }

                return queries;
            }

            /// <summary>Tables behind a data source's table: 1 for a table; the tables of a view's/entity's query (nested views expanded).</summary>
            private int Expand(string tableName, int indent, List<string> path, List<string> nestedViews, HashSet<string> visiting, int depth)
            {
                var table = context.Repository.GetTable(tableName);
                if (table == null)
                {
                    path.Add(new string(' ', indent * 2) + tableName + " — not found in the metadata folders");
                    context.Gap("metadata", element.Id, null, null, $"Data source table {tableName} was not found; the form's query path is incomplete.");
                    return 1;
                }

                if (table.Kind == "Table" || table.Kind == "Map" || table.Query == null)
                {
                    return 1;
                }

                if (!visiting.Add(table.Name) || depth > 4)
                {
                    path.Add(new string(' ', indent * 2) + table.Name + " — nesting not expanded further");
                    return 1;
                }

                if (table.Query.Gap != null)
                {
                    context.Gap("metadata", element.Id, null, null, $"{table.Kind} {table.Name}: {table.Query.Gap}");
                }

                var count = 0;
                foreach (var ds in table.Query.Roots.SelectMany(r => new[] { r }.Concat(r.Descendants())))
                {
                    var inner = context.Repository.GetTable(ds.Table);
                    var isView = inner != null && inner.Kind != "Table" && inner.Kind != "Map";
                    path.Add(new string(' ', indent * 2) + (table.Query.Roots.Contains(ds) ? "from " : JoinText(ds.JoinMode) + " ") +
                             (isView ? inner.Kind.Replace("DataEntityView", "entity").ToLowerInvariant() + " " : string.Empty) + ds.Table +
                             (ds.Ranges.Count > 0 ? "  [ranges: " + string.Join(", ", ds.Ranges.Select(r => r.Field + " = " + r.Value)) + "]" : string.Empty));
                    if (isView)
                    {
                        nestedViews.Add($"{table.Name} → {inner.Name}");
                        count += Expand(ds.Table, indent + 1, path, nestedViews, visiting, depth + 1);
                    }
                    else
                    {
                        count++;
                    }
                }

                visiting.Remove(table.Name);
                return Math.Max(1, count);
            }

            private static string JoinText(string mode)
            {
                switch ((mode ?? "InnerJoin").ToLowerInvariant())
                {
                    case "outerjoin": return "outer join";
                    case "existsjoin": return "exists join";
                    case "noexistsjoin": return "not exists join";
                    default: return "join";
                }
            }

            private void CheckStructure(List<StartupQuery> queries)
            {
                foreach (var query in queries)
                {
                    var path = new List<string> { "Form " + form.Name + (query.Trigger == "root" ? string.Empty : " — query started by the " + query.Trigger) };
                    var nestedViews = new List<string>();
                    var tables = 0;
                    var viewDataSources = new List<(FormDataSourceInfo ds, int tables, List<string> nested, List<string> path)>();
                    foreach (var ds in query.Members)
                    {
                        var table = context.Repository.GetTable(ds.Table);
                        var kind = table == null ? "table" : table.Kind == "DataEntityView" ? "entity" : table.Kind.ToLowerInvariant();
                        path.Add("  data source " + ds.Name + (ds.IsRoot ? " (root)" : " (" + ds.EffectiveLinkType + " to " + ds.JoinSource + ")") + " → " + kind + " " + ds.Table +
                                 (ds.Extension != null ? "  [extension " + ds.Extension + "]" : string.Empty));
                        var dsPath = new List<string>();
                        var dsNested = new List<string>();
                        var count = Expand(ds.Table, 2, dsPath, dsNested, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0);
                        path.AddRange(dsPath);
                        tables += count;
                        nestedViews.AddRange(dsNested);
                        if (table != null && table.Kind != "Table" && table.Kind != "Map")
                        {
                            viewDataSources.Add((ds, count, dsNested, dsPath));
                        }
                    }

                    var owned = query.Members.Any(Owns);
                    if (!owned)
                    {
                        continue;
                    }

                    if (tables >= DeepJoinThreshold)
                    {
                        var finding = NewFinding(PerformanceRules.FormDeepJoin);
                        finding.Title = $"{form.Name}: {(query.Trigger == "root" ? "startup" : "linked")} query over {query.Root.Name} joins {tables} tables";
                        finding.Path.AddRange(path);
                        finding.Evidence.Add($"Data source {query.Root.Name} {(query.Trigger == "root" ? "is a root data source: its query runs when the form opens" : "runs its own query by its " + query.Trigger)}.");
                        finding.Evidence.Add($"{query.Members.Count} form data source(s) are joined into this query; with the tables behind views and entities that is {tables} tables in one statement.");
                        if (nestedViews.Count > 0)
                        {
                            finding.Evidence.Add("Nested views: " + string.Join("; ", nestedViews.Distinct()) + ".");
                        }

                        AddOwnershipEvidence(finding, query.Members);
                        finding.Severity = tables >= DeepJoinThreshold * 2 ? FindingSeverity.High : FindingSeverity.Medium;
                        finding.Confidence = FindingConfidence.High;
                        finding.Consequence = "Every refresh of this data source executes one wide join; plan quality and cost depend on all joined tables and their statistics.";
                        finding.NextStep = "Check which joined data sources the grid and the first visible tab really need at startup; move the others to Delayed/Passive links or load them on tab activation, and narrow views to the fields used.";
                        finding.Validation = "Trace the form opening with representative data and inspect the statement for this data source: its duration, logical reads and plan.";
                        finding.Checks.Add(new FindingCheck { Aspect = "Join structure", Status = "established", Text = "From form, view and query metadata (including extensions)." });
                        finding.Checks.Add(new FindingCheck { Aspect = "Runtime cost", Status = "unverified", Text = "Structure is a candidate for investigation, not proof of slowness." });
                        context.Add(finding);
                    }

                    foreach (var view in viewDataSources.Where(v => v.nested.Count > 0 && Owns(v.ds)))
                    {
                        var finding = NewFinding(PerformanceRules.FormNestedView);
                        var table = context.Repository.GetTable(view.ds.Table);
                        finding.Title = $"{form.Name}: data source {view.ds.Name} reads {table?.Kind.Replace("DataEntityView", "entity").ToLowerInvariant() ?? "view"} {view.ds.Table}, which nests other views ({view.tables} tables)";
                        finding.Path.Add("Form " + form.Name);
                        finding.Path.Add("  data source " + view.ds.Name + (view.ds.IsRoot ? " (root)" : " (" + view.ds.EffectiveLinkType + " to " + view.ds.JoinSource + ")") + " → " + view.ds.Table);
                        finding.Path.AddRange(view.path);
                        finding.Evidence.Add($"{view.ds.Table} is built on: {string.Join("; ", view.nested.Distinct())}.");
                        finding.Evidence.Add($"Reading it joins {view.tables} tables; the data source is part of the query started by {query.Root.Name} ({(query.Trigger == "root" ? "at startup" : query.Trigger)}).");
                        AddOwnershipEvidence(finding, new[] { view.ds });
                        finding.Severity = view.tables >= DeepJoinThreshold ? FindingSeverity.Medium : FindingSeverity.Low;
                        finding.Confidence = FindingConfidence.High;
                        finding.Consequence = "Each nested view adds its joins to the form's statement, often including tables the form never shows.";
                        finding.NextStep = $"Check whether the form uses fields from every table in {view.ds.Table}; if not, consider a narrower view or joining only the needed tables, or loading this data source on demand.";
                        finding.Validation = "Compare the statement's plan and logical reads in a trace with and without the nested view (e.g. on a copy of the form).";
                        finding.Checks.Add(new FindingCheck { Aspect = "View nesting", Status = "established", Text = "From view and query metadata." });
                        context.Add(finding);
                    }
                }
            }

            private void AddOwnershipEvidence(PerformanceFinding finding, IEnumerable<FormDataSourceInfo> members)
            {
                var extensions = members.Where(m => m.Extension != null).Select(m => m.Extension).Distinct().ToList();
                if (extensions.Count > 0)
                {
                    finding.Evidence.Add("Includes data sources added by extension(s): " + string.Join(", ", extensions) + ".");
                }

                if (scopeExtension != null)
                {
                    finding.Extension = scopeExtension;
                }
            }

            private PerformanceFinding NewFinding(string rule)
            {
                var finding = context.NewFinding(rule, element);
                finding.ElementName = form.Name;
                finding.Extension = scopeExtension;
                return finding;
            }

            private void CheckStartupQueryCount(List<StartupQuery> queries)
            {
                if (queries.Count < StartupQueryThreshold || !queries.Any(q => q.Members.Any(Owns)))
                {
                    return;
                }

                var finding = NewFinding(PerformanceRules.FormStartupQueries);
                finding.Title = $"{form.Name}: {queries.Count} separate queries can run when the form opens";
                finding.Path.Add("Form " + form.Name);
                foreach (var q in queries)
                {
                    finding.Path.Add("  " + q.Root.Name + " → " + q.Root.Table + " — " + (q.Trigger == "root" ? "root data source" : q.Trigger) +
                                     (q.Members.Count > 1 ? " (+" + (q.Members.Count - 1) + " joined)" : string.Empty) + (q.Root.Extension != null ? "  [extension " + q.Root.Extension + "]" : string.Empty));
                }

                finding.Evidence.Add($"{queries.Count(q => q.Trigger == "root")} root data source(s) each run a query at startup; {queries.Count(q => q.Trigger != "root")} Active/Delayed data source(s) run their own query for the first active record.");
                finding.Evidence.Add($"For context only: the form has {form.TabPages} tab page(s) and {form.Grids} grid(s); these counts are not the reason for this finding.");
                finding.Severity = FindingSeverity.Low;
                finding.Confidence = FindingConfidence.Medium;
                finding.Consequence = "Opening the form costs one round trip per query before the user sees data.";
                finding.NextStep = "Check whether data sources shown only on secondary tabs can load on demand (Passive link and execute on tab activation, or Delayed).";
                finding.Validation = "Trace the form opening and count the statements; compare with the list above. Code can also start or skip queries, which this rule does not see.";
                finding.Checks.Add(new FindingCheck { Aspect = "Queries by metadata", Status = "established", Text = "Root data sources and Active/Delayed links." });
                finding.Checks.Add(new FindingCheck { Aspect = "Queries at runtime", Status = "unverified", Text = "Code in init/run may change what executes." });
                context.Add(finding);
            }

            private void CheckDisplayMethods()
            {
                foreach (var column in form.GridDataMethods)
                {
                    var ownedColumn = scopeExtension == null ? column.Extension == null || IsScopeExtension(column.Extension) : string.Equals(column.Extension, scopeExtension, StringComparison.OrdinalIgnoreCase);
                    if (!ownedColumn)
                    {
                        continue;
                    }

                    var ds = form.DataSources.FirstOrDefault(d => string.Equals(d.Name, column.DataSource, StringComparison.OrdinalIgnoreCase));
                    var methods = form.Source?.Methods ?? new List<MethodSource>();
                    var method = methods.FirstOrDefault(m => string.Equals(m.Path, "/Forms/" + form.Name + "/DataSources/" + column.DataSource + "/Methods/" + column.Method, StringComparison.OrdinalIgnoreCase))
                                 ?? methods.FirstOrDefault(m => string.Equals(m.Path, "/Forms/" + form.Name + "/Methods/" + column.Method, StringComparison.OrdinalIgnoreCase));
                    var owner = method != null ? "form " + form.Name : null;
                    if (method == null && ds != null)
                    {
                        var table = context.Repository.GetTable(ds.Table);
                        method = context.TableSource(table)?.Methods.FirstOrDefault(m => string.Equals(m.Name, column.Method, StringComparison.OrdinalIgnoreCase) && !m.Path.Contains("/DataSources/"));
                        owner = table == null ? null : table.Kind.ToLowerInvariant() + " " + table.Name;
                    }

                    if (method == null)
                    {
                        if (ds != null && context.Repository.GetTable(ds.Table) == null)
                        {
                            context.Gap("metadata", element.Id, null, null, $"Display method {column.Method} of grid {column.Grid}: table {ds.Table} not found.");
                        }

                        continue;
                    }

                    var analysis = XppQueryScanner.Analyze(method.Source);
                    var lookups = analysis.StaticCalls.Where(c => c.Method.StartsWith("find", StringComparison.OrdinalIgnoreCase) || c.Method.StartsWith("exist", StringComparison.OrdinalIgnoreCase))
                        .Where(c => context.Repository.GetTable(c.Type)?.Kind == "Table").ToList();
                    if (analysis.Selects.Count == 0 && lookups.Count == 0)
                    {
                        continue;
                    }

                    var isDisplay = (method.Source ?? string.Empty).IndexOf("display", StringComparison.OrdinalIgnoreCase) >= 0;
                    var formText = string.Join("\n", methods.Select(m => m.Source));
                    var cached = formText.IndexOf("cacheAddMethod", StringComparison.OrdinalIgnoreCase) >= 0 && formText.IndexOf(column.Method, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 (method.Source ?? string.Empty).IndexOf("SysClientCacheDataMethod", StringComparison.OrdinalIgnoreCase) >= 0;
                    var finding = NewFinding(PerformanceRules.FormDisplayMethod);
                    finding.MethodId = method.Path;
                    var firstLine = analysis.Selects.Select(s => s.Line).Concat(lookups.Select(l => l.Line)).Min();
                    var lines = (method.Source ?? string.Empty).Replace("\r\n", "\n").Split('\n');
                    var declarationLine = Math.Max(0, XppSourceScanner.FindMethodLine(lines, method.Name));
                    finding.Line = firstLine + 1;
                    finding.LineOffset = firstLine - declarationLine;
                    finding.Title = $"{form.Name}: grid column {column.Control} calls {column.Method}, which queries the database";
                    finding.Path.Add("Form " + form.Name);
                    finding.Path.Add("  grid " + column.Grid + " → column " + column.Control + (column.Extension != null ? "  [extension " + column.Extension + "]" : string.Empty));
                    finding.Path.Add("    data method " + column.Method + " on " + (owner ?? "?"));
                    finding.Evidence.Add($"Column {column.Control} of grid {column.Grid} is bound to {(isDisplay ? "display" : "data")} method {column.Method} ({owner}); grid columns are evaluated for each visible row.");
                    finding.Evidence.AddRange(analysis.Selects.Take(3).Select(s => $"Line {s.Line + 1}: {s.Text}"));
                    finding.Evidence.AddRange(lookups.Take(3).Select(l => $"Line {l.Line + 1}: {l.Type}::{l.Method}({l.Arguments})"));
                    if (cached)
                    {
                        finding.Evidence.Add("The method is cached on the client (cacheAddMethod or SysClientCacheDataMethodAttribute): values are computed once per record and refreshed less often.");
                    }

                    finding.Severity = cached ? FindingSeverity.Low : FindingSeverity.Medium;
                    finding.Confidence = FindingConfidence.High;
                    finding.Consequence = "One or more queries per visible row, repeated when the grid scrolls or refreshes.";
                    finding.NextStep = cached
                        ? "Trace scrolling through the grid to confirm the cache absorbs the queries."
                        : $"Trace scrolling through the grid to confirm repeated queries; then consider joining the data into the form's query, a view field, or caching the method (cacheAddMethod / [SysClientCacheDataMethodAttribute]).";
                    finding.Validation = "With a trace, the statement from this method should appear about once per displayed row; after a fix it should not.";
                    finding.Checks.Add(new FindingCheck { Aspect = "Bound to a grid column", Status = "established", Text = "From the form design." });
                    finding.Checks.Add(new FindingCheck { Aspect = "Queries per row at runtime", Status = "unverified", Text = "Depends on rows shown and caching." });
                    context.Add(finding);
                }
            }

            private void CheckLifecycle()
            {
                var methods = form.Source?.Methods ?? new List<MethodSource>();
                var lifecycle = new[] { "init", "run", "activate" };
                var counts = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var method in methods)
                {
                    var analysis = XppQueryScanner.Analyze(method.Source);
                    var tokens = analysis.Tokens;
                    var startup = lifecycle.Contains(method.Name, StringComparer.OrdinalIgnoreCase);
                    for (var i = 0; i + 3 < tokens.Count; i++)
                    {
                        if (!(tokens[i + 1].Is(".") && (tokens[i + 2].Is("executeQuery") || tokens[i + 2].Is("research")) && tokens[i + 3].Is("(")))
                        {
                            continue;
                        }

                        var target = tokens[i].Text.EndsWith("_ds", StringComparison.OrdinalIgnoreCase) ? tokens[i].Text.Substring(0, tokens[i].Text.Length - 3)
                            : tokens[i].Is("this") && method.Path.Contains("/DataSources/") ? ElementPath.Parse(method.Path).InnerOwnerName : null;
                        if (target == null)
                        {
                            continue;
                        }

                        var loop = analysis.LoopAt(tokens[i].Offset);
                        var line = tokens[i].Line;
                        if (loop != null)
                        {
                            AddLifecycleFinding(method, line, $"{target}_ds.{tokens[i + 2].Text}() inside a {loop.Kind} loop",
                                $"{ElementPath.Parse(method.Path).Display} calls {tokens[i + 2].Text} on data source {target} on line {line + 1}, inside the {loop.Kind} loop starting on line {loop.Line + 1}.",
                                FindingSeverity.Medium, FindingConfidence.High);
                        }
                        else if (startup)
                        {
                            if (!counts.TryGetValue(target, out var list))
                            {
                                counts[target] = list = new List<string>();
                            }

                            list.Add($"{ElementPath.Parse(method.Path).Display} line {line + 1}");
                        }
                        else if (string.Equals(method.Name, "active", StringComparison.OrdinalIgnoreCase) && method.Path.Contains("/DataSources/") &&
                                 !string.Equals(target, ElementPath.Parse(method.Path).InnerOwnerName, StringComparison.OrdinalIgnoreCase))
                        {
                            AddLifecycleFinding(method, line, $"{target}_ds.{tokens[i + 2].Text}() on every record change of {ElementPath.Parse(method.Path).InnerOwnerName}",
                                $"{ElementPath.Parse(method.Path).Display} (runs whenever the active record changes) executes the query of data source {target} on line {line + 1}.",
                                FindingSeverity.Low, FindingConfidence.Medium);
                        }
                    }
                }

                foreach (var pair in counts.Where(p => p.Value.Count > 1))
                {
                    var finding = NewFinding(PerformanceRules.FormRepeatedQuery);
                    finding.Title = $"{form.Name}: data source {pair.Key} is queried {pair.Value.Count} times while the form starts";
                    finding.Evidence.Add($"executeQuery/research on {pair.Key} in: {string.Join("; ", pair.Value)}.");
                    finding.Evidence.Add("The kernel also runs the data source's query once by itself unless AutoQuery is off.");
                    finding.Severity = FindingSeverity.Low;
                    finding.Confidence = FindingConfidence.Medium;
                    finding.Consequence = "The same query can execute more than once before the form is usable.";
                    finding.NextStep = "Check whether the explicit calls are needed (e.g. set ranges before the first execution instead of re-executing).";
                    finding.Validation = "Trace the form opening: count how often the data source's statement runs.";
                    context.Add(finding);
                }
            }

            private void AddLifecycleFinding(MethodSource method, int line, string title, string evidence, FindingSeverity severity, FindingConfidence confidence)
            {
                var finding = NewFinding(PerformanceRules.FormRepeatedQuery);
                var lines = (method.Source ?? string.Empty).Replace("\r\n", "\n").Split('\n');
                var declarationLine = Math.Max(0, XppSourceScanner.FindMethodLine(lines, method.Name));
                finding.MethodId = method.Path;
                finding.Line = line + 1;
                finding.LineOffset = line - declarationLine;
                finding.Title = form.Name + ": " + title;
                finding.Evidence.Add(evidence);
                finding.Severity = severity;
                finding.Confidence = confidence;
                finding.Consequence = "The data source's query runs repeatedly.";
                finding.NextStep = "Check whether a LinkType (Active/Delayed) or setting ranges once can replace the explicit re-execution.";
                finding.Validation = "Trace the interaction and count the statement's executions.";
                context.Add(finding);
            }

            private void CheckUnconstrainedRoots(List<StartupQuery> queries)
            {
                var text = string.Join("\n", (form.Source?.Methods ?? new List<MethodSource>()).Select(m => m.Source));
                foreach (var query in queries.Where(q => q.Trigger == "root" && Owns(q.Root)))
                {
                    var table = context.Repository.GetTable(query.Root.Table);
                    if (table == null || table.IsTemporary || table.Kind != "Table" || query.Members.Count < 4)
                    {
                        continue;
                    }

                    var name = query.Root.Name;
                    var ranged = text.IndexOf(name + "_ds", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                 (text.IndexOf("addRange", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("findOrCreateRange", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  text.IndexOf("queryBuildRange", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("filterValue", StringComparison.OrdinalIgnoreCase) >= 0);
                    if (ranged)
                    {
                        continue;
                    }

                    var finding = NewFinding(PerformanceRules.FormUnconstrainedRoot);
                    finding.Title = $"{form.Name}: root data source {name} has no range in metadata or form code";
                    finding.Path.Add("Form " + form.Name);
                    finding.Path.Add("  data source " + name + " (root) → table " + query.Root.Table + " (+" + (query.Members.Count - 1) + " joined)");
                    finding.Evidence.Add($"No addRange/findOrCreateRange/filter on {name}_ds was found in the form's methods, and form data sources declare no ranges.");
                    finding.Evidence.Add($"The query joins {query.Members.Count} data sources, so an unconstrained read is also a wide join.");
                    finding.Evidence.Add("When the form is opened from another form or a menu item with a caller record, the kernel adds a dynamic link; the scanner cannot see that.");
                    finding.Severity = FindingSeverity.Low;
                    finding.Confidence = FindingConfidence.Low;
                    finding.Consequence = $"Opened without a caller record, the form reads all of {query.Root.Table} (paged), joined to the other data sources.";
                    finding.NextStep = "Check how users open the form. If often without a caller, consider a default range (e.g. open records, current period) or a filter users must set first.";
                    finding.Validation = "Trace opening the form from its menu item with representative data and inspect the root statement's rows and reads.";
                    context.Add(finding);
                }
            }
        }
    }
}
