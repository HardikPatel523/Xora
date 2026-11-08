using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Analysis;
using Xora.Core;
using Xora.Environment;
using Xora.Metadata;
using Xora.XRef;

namespace Xora.Tests
{
    /// <summary>
    /// Runs against the real cross-reference database of the development VM (read-only).
    /// Marked Inconclusive when no database is reachable, so the suite also runs on build agents.
    /// </summary>
    [TestClass]
    [TestCategory("Integration")]
    public class IntegrationTests
    {
        private const string SalesFormLetterRun = "/Classes/SalesFormLetter/Methods/run";
        private static SqlXRefSource xref;
        private static ModelCatalog catalog;
        private static MethodMapService service;
        private static string unavailableReason;

        [ClassInitialize]
        public static void Init(TestContext context)
        {
            var env = EnvironmentDetector.Detect();
            if (!env.HasXRef)
            {
                unavailableReason = "No cross-reference database configured: " + string.Join(" ", env.Notes);
                return;
            }

            xref = new SqlXRefSource(env.XRefServer, env.XRefDatabase);
            var status = xref.GetStatusAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (!status.Available)
            {
                unavailableReason = "Cross-reference database unavailable: " + status.Error;
                return;
            }

            catalog = ModelCatalog.Load(env.MetadataRoots);
            service = new MethodMapService(xref, catalog, new MetadataMethodProvider(new ElementFileLocator(catalog)));
            context.WriteLine($"Environment: {env}; schema {status.SchemaVersion} (known={status.SchemaVersionKnown}); packages {catalog.Packages.Count}");
        }

        [TestInitialize]
        public void RequireDatabase()
        {
            if (unavailableReason != null)
            {
                Assert.Inconclusive(unavailableReason);
            }
        }

        public TestContext TestContext { get; set; }

        [TestMethod]
        public async Task SalesFormLetterRun_HasRealCallersCallsCocHandlersAndOverrides()
        {
            var watch = Stopwatch.StartNew();
            var graph = await service.BuildAsync(SalesFormLetterRun, new MethodMapOptions(), CancellationToken.None);
            TestContext.WriteLine($"SalesFormLetter.run depth 2: {graph.Nodes.Count} nodes, {graph.Edges.Count} edges in {watch.ElapsedMilliseconds} ms");
            foreach (var counter in graph.Counters)
            {
                TestContext.WriteLine($"  {counter.Key} = {counter.Value}");
            }

            foreach (var lane in graph.Nodes.Where(n => n.Lane))
            {
                TestContext.WriteLine($"  lane {lane.Relation}: {lane.Id}");
            }

            Assert.IsTrue(graph.Counters["callers"] > 20, "SalesFormLetter.run has many callers");
            Assert.IsTrue(graph.Nodes.Any(n => n.Relation == Relation.Callee && n.Id == "/Classes/SalesFormLetter/Methods/lateSelection"));
            Assert.IsTrue(graph.Nodes.Any(n => n.Relation == Relation.ChainOfCommand && n.Id == "/Classes/SalesFormLetterLTM_Extension/Methods/run"), "CoC wrapper");
            Assert.IsTrue(graph.Nodes.Any(n => n.Relation == Relation.EventHandler && n.Id == "/Classes/SalesFormLetterLTMEventHandler/Methods/salesFormLetter_Pre_run"), "pre-event handler");
            Assert.IsTrue(graph.Nodes.Any(n => n.Relation == Relation.OverriddenBy && n.Id == "/Classes/SalesFormLetter_Invoice/Methods/run"), "override");
            Assert.IsTrue(graph.Nodes.Any(n => n.Column == -2), "second upstream level");
            Assert.IsTrue(graph.Nodes.Any(n => n.Column == 2), "second downstream level");
            Assert.AreEqual(graph.Nodes.Count, graph.Nodes.Select(n => n.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }

        [TestMethod]
        public async Task CustomMethod_ShowsCustomCallers()
        {
            var graph = await service.BuildAsync("/Classes/HPRecordMapRelationIndex/Methods/ensureBuilt", new MethodMapOptions { Depth = 1 }, CancellationToken.None);
            if (graph.Nodes.Count == 1 && graph.Notices.Any())
            {
                Assert.Inconclusive("Custom model HPRecordMap is not present: " + graph.Notices[0].Text);
            }

            var callers = graph.Nodes.Where(n => n.Relation == Relation.Caller).ToList();
            TestContext.WriteLine("Callers: " + string.Join(", ", callers.Select(c => c.Id)));
            Assert.IsTrue(callers.Any(c => c.Id == "/Classes/HPRecordMapService/Methods/relationsFor"));
            Assert.IsTrue(graph.Nodes.Single(n => n.Relation == Relation.Focus).IsCustom, "HPRecordMap is published by HPP, not Microsoft");
        }

        [TestMethod]
        public async Task MethodWithManyCallers_IsPagedQuickly()
        {
            var watch = Stopwatch.StartNew();
            var graph = await service.BuildAsync("/Classes/Global/Methods/error", new MethodMapOptions { Depth = 1 }, CancellationToken.None);
            TestContext.WriteLine($"Global::error: {graph.Counters["callers"]} callers total, {graph.Nodes.Count} nodes, {watch.ElapsedMilliseconds} ms");
            Assert.IsTrue(graph.Counters["callers"] > 1000);
            Assert.IsTrue(graph.Nodes.Any(n => n.Kind == "more"));
            Assert.IsTrue(graph.Nodes.Count <= 40);
        }

        [TestMethod]
        public async Task MethodWithNoCallers_ShowsOnlyCalls()
        {
            // A batch entry point that nothing calls directly.
            var candidate = await FindMethodWithoutCallersAsync();
            var graph = await service.BuildAsync(candidate, new MethodMapOptions { Depth = 1 }, CancellationToken.None);
            TestContext.WriteLine($"{candidate}: callers={graph.Counters["callers"]} calls={graph.Counters["calls"]}");
            Assert.AreEqual(0, graph.Counters["callers"]);
            Assert.IsFalse(graph.Nodes.Any(n => n.Relation == Relation.Caller));
        }

        [TestMethod]
        public async Task UnknownMethod_ReportsMissingCrossReference()
        {
            var graph = await service.BuildAsync("/Classes/SalesFormLetter/Methods/xoraDoesNotExist", null, CancellationToken.None);
            Assert.AreEqual(1, graph.Nodes.Count);
            StringAssert.Contains(graph.Notices.Single().Text, "not found");
        }

        [TestMethod]
        public async Task Expansion_IsFast()
        {
            await service.BuildAsync(SalesFormLetterRun, new MethodMapOptions { Depth = 1 }, CancellationToken.None);
            var watch = Stopwatch.StartNew();
            var fragment = await service.ExpandAsync("/Classes/SalesFormLetter/Methods/promptAndRun", Direction.Upstream, 0, null, CancellationToken.None);
            TestContext.WriteLine($"Expand SalesFormLetter.promptAndRun upstream: {fragment.Nodes.Count} nodes in {watch.ElapsedMilliseconds} ms");
            Assert.IsTrue(fragment.Nodes.Count > 0);
            Assert.IsTrue(watch.ElapsedMilliseconds < 5000);
        }

        [TestMethod]
        public async Task Search_FindsMethodsByClassPrefix()
        {
            var watch = Stopwatch.StartNew();
            var results = await xref.SearchMethodsAsync("SalesFormLetter.ru", 20, CancellationToken.None);
            TestContext.WriteLine($"Search: {results.Count} results in {watch.ElapsedMilliseconds} ms; first {results.FirstOrDefault()?.Path}");
            Assert.IsTrue(results.Any(r => r.Path == SalesFormLetterRun));
        }

        [TestMethod]
        public async Task UnavailableDatabase_FailsGracefully()
        {
            var bogus = new SqlXRefSource(@"localhost", "XORA_DOES_NOT_EXIST_DB", 5);
            var status = await bogus.GetStatusAsync(CancellationToken.None);
            Assert.IsFalse(status.Available);
            Assert.IsFalse(string.IsNullOrEmpty(status.Error));
            TestContext.WriteLine("Error surfaced: " + status.Error);
        }

        [TestMethod]
        public async Task Cancellation_StopsQueries()
        {
            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                try
                {
                    await service.BuildAsync("/Classes/Global/Methods/error", null, cts.Token);
                    Assert.Fail("Expected cancellation.");
                }
                catch (OperationCanceledException)
                {
                    // expected
                }
            }
        }

        [DataTestMethod]
        [DataRow("/Tables/CustTable", "forms,relationsFrom,relationsTo,entities,queries,extensions,coc,code,uses,types")]
        [DataRow("/Classes/SalesFormLetter", "base,derived,interfaces,coc,menuItems,code,uses")]
        [DataRow("/Forms/CustTable", "base,uses,menuItems")]
        [DataRow("/DataEntityViews/CustCustomerV3Entity", "uses")]
        [DataRow("/Edts/CustAccount", "code")]
        [DataRow("/Classes/HPRecordMapRelationIndex", "code,uses")]
        public async Task ElementMap_HasExpectedCategories(string element, string expectedCategories)
        {
            var elements = new ElementMapService(xref, catalog);
            var watch = Stopwatch.StartNew();
            var graph = await elements.BuildAsync(element, new MethodMapOptions(), CancellationToken.None);
            var categories = graph.Nodes.Where(n => n.Kind == "category").ToDictionary(n => n.Category, n => n.Count);
            TestContext.WriteLine($"{element}: {watch.ElapsedMilliseconds} ms; " + string.Join(", ", categories.Select(c => c.Key + "=" + c.Value)));
            foreach (var expected in expectedCategories.Split(','))
            {
                Assert.IsTrue(categories.ContainsKey(expected), $"{element} should have category '{expected}'");
            }

            Assert.AreEqual(graph.Nodes.Count, graph.Nodes.Select(n => n.Id).Distinct().Count());
            Assert.IsTrue(watch.ElapsedMilliseconds < 15000);
        }

        [TestMethod]
        public async Task ElementMap_CustTable_KnownRelationships()
        {
            var graph = await new ElementMapService(xref, catalog).BuildAsync("/Tables/CustTable", new MethodMapOptions { MaxChildrenPerNode = 200 }, CancellationToken.None);
            string CategoryOf(string id) => graph.Nodes.FirstOrDefault(n => n.Id == id)?.Category;
            Assert.AreEqual("coc", CategoryOf("/Classes/CustTableCredMan_Extension"), "CoC class of the table");
            Assert.AreEqual("forms", CategoryOf("/Forms/CustCollections"));
            Assert.AreEqual("relationsFrom", CategoryOf("/Tables/InventPosting"));
            Assert.IsTrue(graph.Nodes.Any(n => n.Category == "extensions" && n.Id.StartsWith("/TableExtensions/CustTable.")), "table extensions");
            Assert.IsTrue(graph.Members.Contains("/Tables/CustTable/Methods/insert"));
        }

        [TestMethod]
        public async Task ElementMap_QueryProfile()
        {
            var names = ElementKinds.XRefNamesFor(ElementPath.Parse("/Tables/CustTable"));
            async Task Time(string label, Func<Task> action)
            {
                var w = Stopwatch.StartNew();
                await action();
                TestContext.WriteLine($"{label}: {w.ElapsedMilliseconds} ms");
            }

            await Time("links up", () => xref.GetElementLinksAsync(names, Direction.Upstream, CancellationToken.None));
            await Time("links down", () => xref.GetElementLinksAsync(names, Direction.Downstream, CancellationToken.None));
            await Time("handlers", () => xref.GetElementHandlersAsync("/Tables/CustTable", MethodMapService.HandlerAttributePaths, CancellationToken.None));
            await Time("coc", () => xref.GetExtensionsAsync(new[] { "/Tables/CustTable" }, null, CancellationToken.None));
            await Time("ext names", () => xref.GetNamesByPrefixAsync("TableExtension/CustTable.", 200, CancellationToken.None));
            await Time("members", () => xref.GetMethodPathsAsync("/Tables/CustTable", CancellationToken.None));
        }

        [TestMethod]
        public async Task ElementMap_SearchFindsElements()
        {
            var results = await xref.SearchElementsAsync("CustTabl", 10, CancellationToken.None);
            var ids = results.Select(r => ElementKinds.ToElementId(r.Path)).ToList();
            TestContext.WriteLine(string.Join(", ", ids.Take(15)));
            Assert.IsTrue(ids.Contains("/Tables/CustTable"));
            Assert.IsTrue(ids.Contains("/Forms/CustTable"));
        }

        [TestMethod]
        public async Task StructureMap_SalesFormLetterRun_ListsMethodsWithCodeAndExpandsRunInSourceOrder()
        {
            var structure = new StructureMapService(xref, catalog, new MetadataSourceProvider(new ElementFileLocator(catalog)));
            var watch = Stopwatch.StartNew();
            var map = await structure.BuildAsync(SalesFormLetterRun, new StructureMapOptions(), CancellationToken.None);
            var run = map.Root.Children.Single(m => m.Id == SalesFormLetterRun);
            TestContext.WriteLine($"SalesFormLetter: {map.Root.Children.Count} methods ({map.Counters["withSource"]} with code); run: {run.CodeLines} lines, {run.Children.Count}/{run.ChildrenTotal} calls; {watch.ElapsedMilliseconds} ms");
            foreach (var call in run.Children.Take(12))
            {
                TestContext.WriteLine($"  line {call.Line}: {call.Owner}.{call.Label} calls={call.Calls} source={call.HasSource}");
            }

            Assert.IsTrue(map.Root.Children.Count > 100, "SalesFormLetter has many methods");
            var labels = map.Root.Children.Select(m => m.Label).ToList();
            CollectionAssert.AreEqual(labels.OrderBy(l => l, StringComparer.OrdinalIgnoreCase).ToList(), labels, "methods are listed A–Z");
            Assert.IsTrue(map.Root.HasSource, "the class declaration is previewed");
            Assert.AreEqual(run.CodeLines, run.Code.Count, "the whole method is available for expanding in place");
            Assert.AreEqual("run", run.Signature?.Name);
            Assert.AreEqual("void", run.Signature?.ReturnType);
            Assert.IsTrue(map.Root.Children.Count(m => m.Signature != null) > map.Root.Children.Count * 0.95, "nearly all signatures are understood");
            Assert.IsTrue(run.Children.Count > 10);
            CollectionAssert.AreEqual(run.Children.Select(c => c.Line).OrderBy(l => l).ToList(), run.Children.Select(c => c.Line).ToList(), "calls are in source order");
            Assert.IsTrue(run.Children.Any(c => c.Id == "/Classes/SalesFormLetter/Methods/lateSelection"));
            Assert.IsTrue(run.Children.Count(c => c.HasSource) > run.Children.Count / 2, "most called methods have code");
        }

        [TestMethod]
        public async Task StructureMap_CustTableForm_IncludesNestedMembersRecordedInXRef()
        {
            var structure = new StructureMapService(xref, catalog, new MetadataSourceProvider(new ElementFileLocator(catalog)));
            var map = await structure.BuildAsync("/Forms/CustTable", new StructureMapOptions(), CancellationToken.None);
            var nested = map.Root.Children.Where(m => ElementPath.Parse(m.Id).InnerSegments.Count > 0).ToList();
            TestContext.WriteLine($"CustTable form: {map.Root.Children.Count} methods, {nested.Count} nested; unknown calls: {nested.Count(m => m.Calls < 0)}");
            foreach (var group in nested.GroupBy(m => string.Join("/", ElementPath.Parse(m.Id).InnerSegments.Where((s, i) => i % 2 == 0))))
            {
                TestContext.WriteLine($"  {group.Key}: {group.Count()} methods, {group.Count(m => m.Calls >= 0)} with known calls, e.g. {group.First().Id}");
            }

            Assert.IsTrue(nested.Any(m => m.Id.StartsWith("/Forms/CustTable/DataSources/CustTable/Methods/", StringComparison.OrdinalIgnoreCase)));
            Assert.IsTrue(nested.Any(m => m.Calls > 0), "nested member paths match cross-reference paths");
            var fieldMethods = nested.Where(m => m.Id.Contains("/DataFields/")).ToList();
            Assert.IsTrue(fieldMethods.Count > 0, "data source field methods are listed");
            Assert.IsTrue(fieldMethods.Count(m => m.Calls >= 0) > fieldMethods.Count / 2, "field method paths match cross-reference paths");
        }

        private static async Task<string> FindMethodWithoutCallersAsync()
        {
            foreach (var path in new[] { "/Classes/SalesFormLetter/Methods/main", "/Classes/CustVendTransReorg/Methods/main", "/Classes/HPRecordMapTimingProbe/Methods/main" })
            {
                var links = await xref.ResolveAsync(new[] { path }, CancellationToken.None);
                if (links.TryGetValue(path, out var name))
                {
                    var callers = await xref.GetLinksAsync(new LinkQuery { AnchorIds = new[] { name.Id }, Direction = Direction.Upstream, Limit = 1 }, CancellationToken.None);
                    if (callers.Count == 0)
                    {
                        return path;
                    }
                }
            }

            Assert.Inconclusive("No candidate method without callers found.");
            return null;
        }
    }
}
