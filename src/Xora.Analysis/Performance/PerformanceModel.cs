using System.Collections.Generic;
using Xora.Core;
using Xora.Metadata;

namespace Xora.Analysis.Performance
{
    /// <summary>How much a finding may cost if it is real. Independent of <see cref="FindingConfidence"/>.</summary>
    public enum FindingSeverity
    {
        High,
        Medium,
        Low,
    }

    /// <summary>How sure the scanner is that the pattern it reports is really there (not that it is slow).</summary>
    public enum FindingConfidence
    {
        High,
        Medium,
        Low,
    }

    /// <summary>Rule identifiers and their categories (also used by the page's filters and the docs).</summary>
    public static class PerformanceRules
    {
        public const string IndexGap = "index-gap";
        public const string IndexLeadingKey = "index-leading-key";
        public const string SelectInLoop = "select-in-loop";
        public const string LookupInLoop = "lookup-in-loop";
        public const string RepeatedLookup = "repeated-lookup";
        public const string BroadFetch = "broad-fetch";
        public const string FormDeepJoin = "form-deep-join";
        public const string FormNestedView = "form-nested-view";
        public const string FormStartupQueries = "form-startup-queries";
        public const string FormUnconstrainedRoot = "form-unconstrained-root";
        public const string FormDisplayMethod = "form-display-method";
        public const string FormRepeatedQuery = "form-repeated-query";
        public const string MissingFirstOnly = "missing-firstonly";
        public const string ForUpdateUnused = "forupdate-unused";
        public const string WriteInLoop = "write-in-loop";
        public const string SetBasedDowngrade = "setbased-downgrade";
        public const string DialogInTransaction = "dialog-in-transaction";
        public const string UnusedMethod = "unused-method";
        public const string UnusedClass = "unused-class";
        public const string TestOnlyMethod = "test-only-method";

        public const string CategoryIndex = "Index coverage";
        public const string CategoryLoops = "Loops and repeated lookups";
        public const string CategoryFetch = "Record fetch";
        public const string CategoryWrites = "Writes and transactions";
        public const string CategoryForms = "Forms, views and queries";
        public const string CategoryUnused = "Unused code";

        /// <summary>
        /// Preview rules: heuristics whose evidence is weaker (code can change what runs at form startup; callers can add
        /// dynamic links). They are reported, badged Preview, and can be hidden.
        /// </summary>
        public static bool IsPreview(string rule) =>
            rule == FormStartupQueries || rule == FormRepeatedQuery || rule == FormUnconstrainedRoot;

        public static string CategoryOf(string rule)
        {
            switch (rule)
            {
                case IndexGap:
                case IndexLeadingKey: return CategoryIndex;
                case SelectInLoop:
                case LookupInLoop:
                case RepeatedLookup: return CategoryLoops;
                case BroadFetch:
                case MissingFirstOnly:
                case ForUpdateUnused: return CategoryFetch;
                case WriteInLoop:
                case SetBasedDowngrade:
                case DialogInTransaction: return CategoryWrites;
                case UnusedMethod:
                case UnusedClass:
                case TestOnlyMethod: return CategoryUnused;
                default: return CategoryForms;
            }
        }
    }

    /// <summary>One verification aspect of a finding and whether the available evidence establishes it.</summary>
    public sealed class FindingCheck
    {
        public string Aspect { get; set; }

        /// <summary><c>established</c>, <c>unverified</c> or <c>observed</c>.</summary>
        public string Status { get; set; }

        public string Text { get; set; }
    }

    /// <summary>Observed activity from an imported trace that reliably matches a finding's method.</summary>
    public sealed class ObservedActivity
    {
        public string TraceName { get; set; }

        public long Count { get; set; }

        public double TotalMilliseconds { get; set; }

        public double AverageMilliseconds { get; set; }

        public double? MaxMilliseconds { get; set; }

        public string Kind { get; set; }
    }

    public sealed class PerformanceFinding
    {
        public string Id { get; set; }

        public string Rule { get; set; }

        public string Category => PerformanceRules.CategoryOf(Rule);

        public bool IsPreview => PerformanceRules.IsPreview(Rule);

        public FindingSeverity Severity { get; set; }

        public FindingConfidence Confidence { get; set; }

        public string Title { get; set; }

        /// <summary>The element that owns the finding (<c>/Tables/MyTable</c>, <c>/Forms/MyForm</c>).</summary>
        public string ElementId { get; set; }

        public string ElementName { get; set; }

        public string ElementKind { get; set; }

        /// <summary>For a form extension: the extension that contributes what the finding is about.</summary>
        public string Extension { get; set; }

        public string Package { get; set; }

        public string Model { get; set; }

        public string File { get; set; }

        /// <summary>Method path (<c>/Tables/T/Methods/find</c>), or null for metadata-only findings.</summary>
        public string MethodId { get; set; }

        /// <summary>1-based line within the method's source block, or null.</summary>
        public int? Line { get; set; }

        /// <summary>Lines from the method declaration to the reported line (for navigation in the code editor).</summary>
        public int? LineOffset { get; set; }

        public List<string> Evidence { get; } = new List<string>();

        /// <summary>For form findings: form → data source → view/query → tables.</summary>
        public List<string> Path { get; } = new List<string>();

        public string Consequence { get; set; }

        public string NextStep { get; set; }

        public string Validation { get; set; }

        /// <summary>Index findings: the predicate fields of the lookup.</summary>
        public List<string> PredicateFields { get; } = new List<string>();

        /// <summary>Index findings: the declared indexes closest to the lookup.</summary>
        public List<string> ClosestIndexes { get; } = new List<string>();

        /// <summary>Index findings: a key order justified by the code and metadata, or null.</summary>
        public string CandidateKey { get; set; }

        public List<FindingCheck> Checks { get; } = new List<FindingCheck>();

        /// <summary>Set after a trace import when a hotspot reliably matches <see cref="MethodId"/>.</summary>
        public ObservedActivity Observed { get; set; }
    }

    /// <summary>Where the scan could not see everything: unreadable files, unsupported code, unresolved metadata.</summary>
    public sealed class CoverageGap
    {
        /// <summary><c>unreadable</c>, <c>unsupported</c>, <c>metadata</c> or <c>dynamic</c>.</summary>
        public string Kind { get; set; }

        public string ElementId { get; set; }

        public string MethodId { get; set; }

        public int? Line { get; set; }

        public string Detail { get; set; }
    }

    public sealed class PerformanceScanRequest
    {
        public string Package { get; set; }

        public string Model { get; set; }

        /// <summary>Restrict the scan to the elements of <see cref="ProjectElements"/>.</summary>
        public bool ProjectOnly { get; set; }

        public string ProjectName { get; set; }

        public IReadOnlyList<ProjectElement> ProjectElements { get; set; } = new ProjectElement[0];

        /// <summary>Run the performance rules (index coverage, loops, fetches, writes, forms).</summary>
        public bool PerformanceRules { get; set; } = true;

        /// <summary>
        /// Collect the classes and tables in scope (<see cref="PerformanceScanResult.CodeInventory"/>) for the unused-code
        /// analysis, which runs afterwards against the cross-reference database.
        /// </summary>
        public bool CollectInventory { get; set; }

        public int MaxFindings { get; set; } = 2000;

        public int MaxGaps { get; set; } = 5000;
    }

    public sealed class ScanProgress
    {
        public int Done { get; set; }

        public int Total { get; set; }

        public string Current { get; set; }

        /// <summary>What Done/Total count: null for files, <c>cross-references</c> for the unused-code lookup.</summary>
        public string Phase { get; set; }
    }

    public sealed class PerformanceScanResult
    {
        public string Package { get; set; }

        public string Model { get; set; }

        public bool ProjectOnly { get; set; }

        public string ProjectName { get; set; }

        /// <summary>Human-readable scope, e.g. "Model I4C (package I4C)" or "Project MyProject in model I4C".</summary>
        public string Scope { get; set; }

        public int FilesScanned { get; set; }

        public int MethodsScanned { get; set; }

        public int SelectsFound { get; set; }

        public int SelectsAnalyzed { get; set; }

        public int FormsScanned { get; set; }

        public bool Cancelled { get; set; }

        public bool FindingsTruncated { get; set; }

        public int GapsOmitted { get; set; }

        public long ElapsedMilliseconds { get; set; }

        public List<PerformanceFinding> Findings { get; } = new List<PerformanceFinding>();

        public List<CoverageGap> Gaps { get; } = new List<CoverageGap>();

        public List<string> Notes { get; } = new List<string>();

        /// <summary>Whether the performance rules ran (false for an unused-code-only scan).</summary>
        public bool PerformanceRulesRun { get; set; } = true;

        /// <summary>Classes and tables in scope with their methods, when <see cref="PerformanceScanRequest.CollectInventory"/> is set.</summary>
        public List<CodeElement> CodeInventory { get; } = new List<CodeElement>();

        /// <summary>Instance calls <c>x.name(</c> found in the scanned code: method name → first method making such a call.</summary>
        public Dictionary<string, string> CallSites { get; } = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);

        /// <summary>Unused code: null when it was not requested; otherwise what was checked.</summary>
        public UnusedCodeSummary Unused { get; set; }
    }

    /// <summary>A class or table in scope: its declaration and root methods (from the element XML).</summary>
    public sealed class CodeElement
    {
        /// <summary><c>/Classes/C</c> or <c>/Tables/T</c>.</summary>
        public string Id { get; set; }

        public string Name { get; set; }

        /// <summary><c>Class</c> or <c>Table</c>.</summary>
        public string Kind { get; set; }

        public string File { get; set; }

        public string Declaration { get; set; }

        public List<MethodSource> Methods { get; } = new List<MethodSource>();
    }

    /// <summary>What the unused-code analysis checked (for the Coverage panel and the report).</summary>
    public sealed class UnusedCodeSummary
    {
        public bool Available { get; set; }

        /// <summary>Why the analysis did not run (no cross-reference database, …).</summary>
        public string Problem { get; set; }

        public string Source { get; set; }

        public int ElementsChecked { get; set; }

        public int MethodsChecked { get; set; }

        /// <summary>Methods left out because something outside the code may call them (overrides, attributes, kernel methods, CoC, …).</summary>
        public int MethodsExcluded { get; set; }

        /// <summary>Unused-code findings found (before any cap on what is returned).</summary>
        public int Found { get; set; }

        public Dictionary<string, int> ExcludedBy { get; } = new Dictionary<string, int>();

        public long ElapsedMilliseconds { get; set; }
    }
}
