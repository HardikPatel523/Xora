using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xora.Analysis.Models;
using Xora.Analysis.Performance;
using Xora.Metadata;

namespace Xora.Visualization
{
    /// <summary>Converts Performance Lens results, traces and the model list to the JSON shapes consumed by web/app.js.</summary>
    public static class PerformancePayload
    {
        public const int MaxHotspots = 500;

        public static List<Dictionary<string, object>> Models(ModelCatalog catalog) =>
            catalog.Packages
                .SelectMany(p => p.Models.Select(m => (p, m)))
                .OrderBy(x => x.m.IsMicrosoft ? 1 : 0).ThenBy(x => x.m.Name, StringComparer.OrdinalIgnoreCase)
                .Select(x => new Dictionary<string, object>
                {
                    ["package"] = x.p.Name,
                    ["model"] = x.m.Name,
                    ["display"] = x.m.DisplayName,
                    ["publisher"] = x.m.Publisher,
                    ["custom"] = !x.m.IsMicrosoft,
                    ["test"] = x.p.IsTest,
                })
                .ToList();

        public static Dictionary<string, object> Scope(ScopeResolution scope) => new Dictionary<string, object>
        {
            ["package"] = scope.Package,
            ["model"] = scope.Model,
            ["source"] = scope.Source,
            ["projectOnly"] = scope.ProjectOnly,
            ["problem"] = scope.Problem,
        };

        public static Dictionary<string, object> Scan(PerformanceScanResult result, ScopeResolution scope) => new Dictionary<string, object>
        {
            ["type"] = "perfResult",
            ["scope"] = Scope(scope),
            ["scopeText"] = result.Scope,
            ["package"] = result.Package,
            ["model"] = result.Model,
            ["projectOnly"] = result.ProjectOnly,
            ["project"] = result.ProjectName,
            ["files"] = result.FilesScanned,
            ["methods"] = result.MethodsScanned,
            ["selects"] = result.SelectsFound,
            ["selectsAnalyzed"] = result.SelectsAnalyzed,
            ["forms"] = result.FormsScanned,
            ["cancelled"] = result.Cancelled,
            ["truncated"] = result.FindingsTruncated,
            ["gapsOmitted"] = result.GapsOmitted,
            ["elapsedMs"] = result.ElapsedMilliseconds + (result.Unused?.ElapsedMilliseconds ?? 0),
            ["notes"] = result.Notes,
            ["rules"] = result.PerformanceRulesRun,
            ["unused"] = result.Unused == null ? null : new Dictionary<string, object>
            {
                ["available"] = result.Unused.Available,
                ["problem"] = result.Unused.Problem,
                ["source"] = result.Unused.Source,
                ["elements"] = result.Unused.ElementsChecked,
                ["methods"] = result.Unused.MethodsChecked,
                ["excluded"] = result.Unused.MethodsExcluded,
                ["found"] = result.Unused.Found,
                ["excludedBy"] = result.Unused.ExcludedBy.OrderByDescending(p => p.Value).Select(p => new Dictionary<string, object> { ["reason"] = p.Key, ["count"] = p.Value }).ToList(),
                ["elapsedMs"] = result.Unused.ElapsedMilliseconds,
            },
            ["findings"] = result.Findings.Select(Finding).ToList(),
            ["gaps"] = result.Gaps.Select(g => new Dictionary<string, object> { ["kind"] = g.Kind, ["element"] = g.ElementId, ["method"] = g.MethodId, ["line"] = g.Line, ["detail"] = g.Detail }).ToList(),
        };

        public static Dictionary<string, object> Finding(PerformanceFinding f) => new Dictionary<string, object>
        {
            ["id"] = f.Id,
            ["rule"] = f.Rule,
            ["category"] = f.Category,
            ["preview"] = f.IsPreview,
            ["severity"] = f.Severity.ToString().ToLowerInvariant(),
            ["confidence"] = f.Confidence.ToString().ToLowerInvariant(),
            ["title"] = f.Title,
            ["element"] = f.ElementId,
            ["elementName"] = f.ElementName,
            ["elementKind"] = f.ElementKind,
            ["extension"] = f.Extension,
            ["package"] = f.Package,
            ["model"] = f.Model,
            ["method"] = f.MethodId,
            ["line"] = f.Line,
            ["lineOffset"] = f.LineOffset,
            ["evidence"] = f.Evidence,
            ["path"] = f.Path,
            ["consequence"] = f.Consequence,
            ["next"] = f.NextStep,
            ["validation"] = f.Validation,
            ["predicateFields"] = f.PredicateFields,
            ["closestIndexes"] = f.ClosestIndexes,
            ["candidateKey"] = f.CandidateKey,
            ["checks"] = f.Checks.Select(c => new Dictionary<string, object> { ["aspect"] = c.Aspect, ["status"] = c.Status, ["text"] = c.Text }).ToList(),
            ["observed"] = f.Observed == null ? null : Observed(f.Observed),
        };

        public static Dictionary<string, object> Observed(ObservedActivity o) => new Dictionary<string, object>
        {
            ["name"] = o.TraceName,
            ["count"] = o.Count,
            ["totalMs"] = o.TotalMilliseconds,
            ["avgMs"] = o.AverageMilliseconds,
            ["maxMs"] = o.MaxMilliseconds,
        };

        /// <summary>Observed activity per finding id, after a trace import.</summary>
        public static Dictionary<string, object> ObservedByFinding(IEnumerable<PerformanceFinding> findings) => new Dictionary<string, object>
        {
            ["type"] = "perfObserved",
            ["observed"] = findings.Where(f => f.Observed != null).ToDictionary(f => f.Id, f => (object)Observed(f.Observed)),
        };

        public static Dictionary<string, object> Trace(TraceImportResult r, bool sample, int matched) => new Dictionary<string, object>
        {
            ["type"] = "traceResult",
            ["file"] = Path.GetFileName(r.File ?? string.Empty),
            ["sample"] = sample,
            ["format"] = r.Format,
            ["rows"] = r.Rows,
            ["skipped"] = r.SkippedRows,
            ["events"] = r.Events,
            ["preAggregated"] = r.PreAggregated,
            ["units"] = r.Units,
            ["hasExclusive"] = r.HasExclusive,
            ["hasMax"] = r.HasMax,
            ["totalXppMs"] = r.TotalXppMilliseconds,
            ["totalSqlMs"] = r.TotalSqlMilliseconds,
            ["warnings"] = r.Warnings,
            ["matched"] = matched,
            ["xppTotal"] = r.Xpp.Count,
            ["sqlTotal"] = r.Sql.Count,
            ["xpp"] = r.Xpp.Take(MaxHotspots).Select(Hotspot).ToList(),
            ["sql"] = r.Sql.Take(MaxHotspots).Select(Hotspot).ToList(),
            ["callTree"] = r.CallTree.Select(CallNode).ToList(),
            ["callTreeNote"] = r.CallTreeNote,
        };

        private static Dictionary<string, object> Hotspot(TraceHotspot h) => new Dictionary<string, object>
        {
            ["kind"] = h.Kind,
            ["name"] = h.Name,
            ["count"] = h.Count,
            ["totalMs"] = h.TotalMilliseconds,
            ["exclusiveMs"] = h.ExclusiveMilliseconds,
            ["avgMs"] = h.AverageMilliseconds,
            ["maxMs"] = h.MaxMilliseconds,
            ["callers"] = h.Callers,
            ["resolution"] = Resolution(h.Resolution),
            ["callerResolution"] = Resolution(h.CallerResolution),
        };

        private static Dictionary<string, object> Resolution(TraceResolution r) => r == null ? null : new Dictionary<string, object>
        {
            ["status"] = r.Status,
            ["method"] = r.MethodId,
            ["candidates"] = r.Candidates,
            ["reason"] = r.Reason,
        };

        private static Dictionary<string, object> CallNode(TraceCallNode n) => new Dictionary<string, object>
        {
            ["name"] = n.Name,
            ["kind"] = n.Kind,
            ["count"] = n.Count,
            ["inclusiveMs"] = n.InclusiveMilliseconds,
            ["exclusiveMs"] = n.ExclusiveMilliseconds,
            ["method"] = n.MethodId,
            ["more"] = n.MoreChildren,
            ["children"] = n.Children.Select(CallNode).ToList(),
        };
    }

    /// <summary>Converts model dependency results to the JSON shapes consumed by web/app.js.</summary>
    public static class ModelGraphPayload
    {
        public static List<Dictionary<string, object>> Items(ModelDependencyService service) =>
            service.AllNodes.Where(n => n.Kind != "missing")
                .OrderBy(n => n.IsCustom ? 0 : 1).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
                .Select(n => new Dictionary<string, object>
                {
                    ["id"] = n.Id,
                    ["kind"] = n.Kind,
                    ["name"] = n.Name,
                    ["package"] = n.Package,
                    ["custom"] = n.IsCustom,
                    ["test"] = n.IsTest,
                    ["display"] = n.DisplayName,
                }).ToList();

        public static Dictionary<string, object> Graph(DependencyGraph graph) => new Dictionary<string, object>
        {
            ["type"] = "modelGraph",
            ["selected"] = graph.Selected,
            ["dependencies"] = graph.Dependencies,
            ["transitive"] = graph.Transitive,
            ["truncated"] = graph.Truncated,
            ["omitted"] = graph.Omitted,
            ["depth"] = graph.DepthReached,
            ["cycles"] = graph.Cycles,
            ["notices"] = graph.Notices,
            ["nodes"] = graph.Nodes.Select(n => new Dictionary<string, object>
            {
                ["id"] = n.Id,
                ["kind"] = n.Kind,
                ["name"] = n.Name,
                ["package"] = n.Package,
                ["display"] = n.DisplayName,
                ["publisher"] = n.Publisher,
                ["custom"] = n.IsCustom,
                ["test"] = n.IsTest,
                ["layer"] = n.Layer,
                ["depth"] = n.Depth,
                ["descriptor"] = n.DescriptorFile != null,
                ["root"] = n.Root,
                ["models"] = n.ModelCount,
                ["cycle"] = n.InCycle,
                ["flags"] = n.Flags,
            }).ToList(),
            ["edges"] = graph.Edges.Select(e => new Dictionary<string, object>
            {
                ["source"] = e.Source,
                ["target"] = e.Target,
                ["kind"] = e.Kind,
                ["cycle"] = e.InCycle,
                ["evidence"] = e.Evidence.Take(50).Select(v => new Dictionary<string, object>
                {
                    ["model"] = v.Model,
                    ["package"] = v.Package,
                    ["element"] = v.Element,
                    ["value"] = v.Value,
                    ["descriptor"] = v.DescriptorFile == null ? null : Path.GetFileName(v.DescriptorFile),
                    ["node"] = v.Package != null && v.Model != null ? ModelDependencyService.ModelId(v.Package, v.Model) : null,
                }).ToList(),
                ["evidenceCount"] = e.Evidence.Count,
            }).ToList(),
        };
    }
}
