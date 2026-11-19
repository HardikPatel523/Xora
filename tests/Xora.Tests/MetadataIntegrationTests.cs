using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Analysis.Models;
using Xora.Analysis.Performance;
using Xora.Environment;
using Xora.Metadata;

namespace Xora.Tests
{
    /// <summary>
    /// Performance Lens and Model Dependencies against the installed metadata of the development VM (read-only, no
    /// database). Inconclusive when no metadata folders are found, so the suite also runs on build agents.
    /// </summary>
    [TestClass]
    [TestCategory("Integration")]
    public class MetadataIntegrationTests
    {
        private static ModelCatalog catalog;
        private static string unavailableReason;

        public TestContext TestContext { get; set; }

        [ClassInitialize]
        public static void Init(TestContext context)
        {
            var env = EnvironmentDetector.Detect();
            catalog = ModelCatalog.Load(env.MetadataRoots);
            if (catalog.Packages.Count == 0)
            {
                unavailableReason = "No D365 metadata folders found: " + string.Join(" ", env.Notes);
            }
        }

        [TestInitialize]
        public void RequireMetadata()
        {
            if (unavailableReason != null)
            {
                Assert.Inconclusive(unavailableReason);
            }
        }

        /// <summary>The custom model with the most classes (the most representative scan).</summary>
        private static ModelInfo LargestCustomModel() =>
            catalog.Packages.Where(p => !p.IsMicrosoft && !p.IsTest).SelectMany(p => p.Models)
                .OrderByDescending(m => Directory.Exists(Path.Combine(m.Folder, "AxClass")) ? Directory.GetFiles(Path.Combine(m.Folder, "AxClass")).Length : 0)
                .FirstOrDefault();

        [TestMethod]
        public void PerformanceLens_ScansTheLargestCustomModel()
        {
            var model = LargestCustomModel();
            if (model == null)
            {
                Assert.Inconclusive("No custom model installed.");
            }

            var watch = Stopwatch.StartNew();
            var result = new PerformanceLensService().Scan(new PerformanceScanRequest { Package = model.Package, Model = model.Name }, new AxMetadataRepository(catalog), null, CancellationToken.None);
            var report = new StringBuilder();
            report.AppendLine($"{result.Scope}: {result.FilesScanned} files, {result.MethodsScanned} methods, {result.SelectsAnalyzed}/{result.SelectsFound} selects analysed, {result.FormsScanned} forms, {watch.ElapsedMilliseconds} ms");
            foreach (var group in result.Findings.GroupBy(f => f.Rule))
            {
                report.AppendLine($"  {group.Key}: {group.Count()} (high confidence {group.Count(f => f.Confidence == FindingConfidence.High)})");
            }

            foreach (var group in result.Gaps.GroupBy(g => g.Kind))
            {
                report.AppendLine($"  gaps {group.Key}: {group.Count()}");
            }

            foreach (var finding in result.Findings.GroupBy(f => f.Rule).SelectMany(g => g.Take(4)))
            {
                report.AppendLine($"- [{finding.Rule} {finding.Severity}/{finding.Confidence}] {finding.Title} @ {finding.MethodId ?? finding.ElementId}:{finding.Line}");
                foreach (var e in finding.Evidence)
                {
                    report.AppendLine("    " + e);
                }

                foreach (var p in finding.Path.Take(12))
                {
                    report.AppendLine("    | " + p);
                }
            }

            foreach (var gap in result.Gaps.GroupBy(g => g.Kind).SelectMany(g => g.Take(6)))
            {
                report.AppendLine($"  gap {gap.Kind} {gap.MethodId ?? gap.ElementId}:{gap.Line} {gap.Detail}");
            }

            File.WriteAllText(Path.Combine(Path.GetTempPath(), "xora-perf-scan.txt"), report.ToString());

            // The sample trace against real metadata: its standard method names resolve; payloads for a browser check of the page.
            var repository = new AxMetadataRepository(catalog);
            var sample = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "..", "docs", "samples", "xora-trace-sample.csv");
            if (File.Exists(sample))
            {
                var trace = TraceCsvParser.ParseFile(sample, new TraceNameResolver(repository).Resolve, null, CancellationToken.None);
                var matched = TraceCorrelation.Attach(result.Findings, trace);
                TestContext.WriteLine($"Sample trace: {trace.Xpp.Count(h => h.Resolution.Status == "resolved")}/{trace.Xpp.Count} X++ names resolved, {matched} findings matched");
                foreach (var h in trace.Xpp)
                {
                    TestContext.WriteLine($"  {h.Name}: {h.Resolution.Status} {h.Resolution.MethodId ?? h.Resolution.Reason}");
                }

                Assert.IsTrue(trace.Xpp.Single(h => h.Name == "CustTable::find").Resolution.Status == "resolved", "standard table method resolves");
                Assert.AreEqual("unresolved", trace.Xpp.Single(h => h.Name.Contains("xRecord")).Resolution.Status);
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "xora-trace-payload.json"), Xora.Visualization.BridgeProtocol.Serialize(Xora.Visualization.PerformancePayload.Trace(trace, true, matched)));
            }

            var scope = new ScopeResolution { Package = model.Package, Model = model.Name, Source = "explicit" };
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "xora-perf-payload.json"), Xora.Visualization.BridgeProtocol.Serialize(Xora.Visualization.PerformancePayload.Scan(result, scope)));
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "xora-perf-models.json"), Xora.Visualization.BridgeProtocol.Serialize(Xora.Visualization.PerformancePayload.Models(catalog)));
            TestContext.WriteLine(report.ToString());
            Assert.IsTrue(result.FilesScanned > 0);
            Assert.IsFalse(result.Findings.Any(f => string.IsNullOrEmpty(f.NextStep) || string.IsNullOrEmpty(f.Consequence) || f.Evidence.Count == 0), "every finding has evidence, a consequence and a next step");
        }

        [TestMethod]
        public void ModelDependencies_OfTheLargestCustomModel()
        {
            var model = LargestCustomModel();
            if (model == null)
            {
                Assert.Inconclusive("No custom model installed.");
            }

            var watch = Stopwatch.StartNew();
            var service = new ModelDependencyService(catalog);
            var id = ModelDependencyService.ModelId(model.Package, model.Name);
            var deps = service.Query(new DependencyGraphRequest { Selected = id, Dependencies = true, Transitive = true });
            var dependents = service.Query(new DependencyGraphRequest { Selected = id, Dependencies = false, Transitive = true });
            TestContext.WriteLine($"{model.Name}: {deps.Nodes.Count} nodes / {deps.Edges.Count} edges (deps, truncated={deps.Truncated}, omitted={deps.Omitted}); " +
                                  $"{dependents.Nodes.Count} dependents; {service.Cycles.Count} cycles; issues {service.Issues.Count}; {watch.ElapsedMilliseconds} ms");
            foreach (var issue in service.Issues.Take(10))
            {
                TestContext.WriteLine("  " + issue);
            }

            File.WriteAllText(Path.Combine(Path.GetTempPath(), "xora-mg-items.json"), Xora.Visualization.BridgeProtocol.Serialize(Xora.Visualization.ModelGraphPayload.Items(service)));
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "xora-mg-graph.json"), Xora.Visualization.BridgeProtocol.Serialize(Xora.Visualization.ModelGraphPayload.Graph(
                service.Query(new DependencyGraphRequest { Selected = id, Dependencies = true, Transitive = false }))));
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "xora-mg-graph-dependents.json"), Xora.Visualization.BridgeProtocol.Serialize(Xora.Visualization.ModelGraphPayload.Graph(dependents)));
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "xora-mg-graph-transitive.json"), Xora.Visualization.BridgeProtocol.Serialize(Xora.Visualization.ModelGraphPayload.Graph(deps)));
            Assert.IsTrue(deps.Edges.Count < deps.Nodes.Count + 20, "transitive view draws about one line per item (plus cycles)");
            Assert.IsTrue(deps.Nodes.Count > 1);
            Assert.IsTrue(deps.Edges.All(e => e.Evidence.Count > 0), "every edge has descriptor evidence");
        }
    }
}
