using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Analysis;
using Xora.Core;

namespace Xora.Tests
{
    [TestClass]
    public class MethodMapServiceTests
    {
        private const string Run = "/Classes/SalesFormLetter/Methods/run";

        private static MethodMapService Service(FakeXRefSource xref, FakeSourceMethods source = null) =>
            new MethodMapService(xref, new FakeClassifier(), source);

        [TestMethod]
        public async Task Build_ReturnsDirectCallersAndCalls()
        {
            var xref = new FakeXRefSource()
                .Ref("/Classes/A/Methods/caller1", Run)
                .Ref("/Classes/B/Methods/caller2", Run)
                .Ref(Run, "/Classes/C/Methods/callee", line: 5)
                .Ref(Run, "/Labels/@SYS1", line: 6);

            var graph = await Service(xref).BuildAsync(Run, new MethodMapOptions { Depth = 1 }, CancellationToken.None);

            Assert.AreEqual(Run, graph.FocusId);
            var focus = graph.Nodes.Single(n => n.Relation == Relation.Focus);
            Assert.AreEqual("run", focus.Label);
            Assert.AreEqual("SalesFormLetter", focus.Owner);
            CollectionAssert.AreEquivalent(
                new[] { "/Classes/A/Methods/caller1", "/Classes/B/Methods/caller2" },
                graph.Nodes.Where(n => n.Relation == Relation.Caller).Select(n => n.Id).ToArray());
            Assert.AreEqual(-1, graph.Nodes.Single(n => n.Id == "/Classes/A/Methods/caller1").Column);
            var callee = graph.Nodes.Single(n => n.Relation == Relation.Callee);
            Assert.AreEqual("/Classes/C/Methods/callee", callee.Id, "non-method targets such as labels are excluded");
            Assert.AreEqual(1, callee.Column);
            Assert.IsTrue(graph.Edges.Any(e => e.Source == "/Classes/A/Methods/caller1" && e.Target == Run && e.Kind == EdgeKind.Call));
            Assert.AreEqual(2, graph.Counters["callers"]);
        }

        [TestMethod]
        public async Task Build_HandlesCyclesWithoutDuplicates()
        {
            var a = "/Classes/A/Methods/ping";
            var xref = new FakeXRefSource().Ref(a, Run).Ref(Run, a).Ref(Run, Run);

            var graph = await Service(xref).BuildAsync(Run, new MethodMapOptions { Depth = 3 }, CancellationToken.None);

            Assert.AreEqual(2, graph.Nodes.Count(n => n.Kind == "method"), "each method appears once");
            Assert.AreEqual(graph.Edges.Count, graph.Edges.Select(e => e.Id).Distinct().Count(), "edges are unique");
            Assert.IsTrue(graph.Edges.Any(e => e.Source == a && e.Target == Run));
            Assert.IsTrue(graph.Edges.Any(e => e.Source == Run && e.Target == a));
            Assert.IsTrue(graph.Edges.Any(e => e.Source == Run && e.Target == Run), "recursion is kept as a self edge");
        }

        [TestMethod]
        public async Task Build_ClassifiesChainOfCommandWrapper()
        {
            var wrapper = "/Classes/SalesFormLetterXyz_Extension/Methods/run";
            var xref = new FakeXRefSource()
                .Extension("/Classes/SalesFormLetterXyz_Extension", "/Classes/SalesFormLetter")
                .Ref(wrapper, Run, line: 12) // next run()
                .Ref("/Classes/A/Methods/caller", Run);

            var graph = await Service(xref).BuildAsync(Run, new MethodMapOptions { Depth = 1 }, CancellationToken.None);

            var node = graph.Nodes.Single(n => n.Id == wrapper);
            Assert.AreEqual(Relation.ChainOfCommand, node.Relation);
            Assert.IsTrue(node.Lane);
            Assert.AreEqual(1, graph.Edges.Count(e => e.Source == wrapper), "the next() call is not duplicated as a plain call");
            var edge = graph.Edges.Single(e => e.Source == wrapper);
            Assert.AreEqual(EdgeKind.ChainOfCommand, edge.Kind);
            Assert.AreEqual(Confidence.Derived, edge.Confidence);
            Assert.AreEqual(1, graph.Counters["coc"]);
        }

        [TestMethod]
        public async Task Build_ClassifiesEventHandlerFromCoLocatedAttribute()
        {
            var handler = "/Classes/SalesHandlers/Methods/salesFormLetter_Pre_run";
            var xref = new FakeXRefSource().Handler(handler, Run).Ref("/Classes/A/Methods/caller", Run, line: 99);

            var graph = await Service(xref).BuildAsync(Run, new MethodMapOptions { Depth = 1 }, CancellationToken.None);

            var node = graph.Nodes.Single(n => n.Id == handler);
            Assert.AreEqual(Relation.EventHandler, node.Relation);
            var edge = graph.Edges.Single(e => e.Source == handler);
            Assert.AreEqual(EdgeKind.EventHandler, edge.Kind);
            Assert.AreEqual("pre-handler", edge.Label);
            Assert.AreEqual(Relation.Caller, graph.Nodes.Single(n => n.Id == "/Classes/A/Methods/caller").Relation, "a call on a different line is not a handler");
        }

        [TestMethod]
        public async Task Build_ShowsOverridesBothWays()
        {
            var derived = "/Classes/SalesFormLetter_Invoice/Methods/run";
            var baseRun = "/Classes/FormLetter/Methods/run";
            var xref = new FakeXRefSource()
                .Ref(derived, Run, ReferenceKind.MethodOverride)
                .Ref(derived, Run) // super()
                .Ref(Run, baseRun, ReferenceKind.MethodOverride)
                .Ref(Run, baseRun); // super()

            var graph = await Service(xref).BuildAsync(Run, new MethodMapOptions { Depth = 1 }, CancellationToken.None);

            Assert.AreEqual(Relation.OverriddenBy, graph.Nodes.Single(n => n.Id == derived).Relation);
            Assert.AreEqual(Relation.Overrides, graph.Nodes.Single(n => n.Id == baseRun).Relation);
            Assert.IsTrue(graph.Edges.All(e => e.Kind == EdgeKind.Override), "super() calls are folded into the override relationship");
            Assert.AreEqual(2, graph.Edges.Count);
        }

        [TestMethod]
        public async Task Build_PagesWithMoreNode()
        {
            var xref = new FakeXRefSource();
            for (var i = 0; i < 12; i++)
            {
                xref.Ref($"/Classes/Caller{i:00}/Methods/m", Run);
            }

            var graph = await Service(xref).BuildAsync(Run, new MethodMapOptions { Depth = 1, MaxChildrenPerNode = 5 }, CancellationToken.None);

            Assert.AreEqual(5, graph.Nodes.Count(n => n.Relation == Relation.Caller));
            var more = graph.Nodes.Single(n => n.Kind == "more");
            Assert.AreEqual(7, more.More.Remaining);
            Assert.AreEqual(5, more.More.Offset);

            var page2 = await Service(xref).ExpandAsync(Run, Direction.Upstream, more.More.Offset, new MethodMapOptions { MaxChildrenPerNode = 5 }, CancellationToken.None);
            Assert.AreEqual(5, page2.Nodes.Count(n => n.Relation == Relation.Caller));
            Assert.AreEqual(2, page2.Nodes.Single(n => n.Kind == "more").More.Remaining);
            Assert.IsFalse(page2.Nodes.Any(n => n.Id == Run), "the anchor is not repeated in a fragment");
        }

        [TestMethod]
        public async Task Build_PrefersCustomCallersAndHidesTestModels()
        {
            var xref = new FakeXRefSource()
                .Ref("/Classes/Aaa/Methods/m", Run)
                .Ref("/Classes/Zzz/Methods/m", Run, sourceModule: "Contoso")
                .Ref("/Classes/SomeTest/Methods/m", Run, sourceModule: "ApplicationSuiteTests");

            var graph = await Service(xref).BuildAsync(Run, new MethodMapOptions { Depth = 1 }, CancellationToken.None);

            var callers = graph.Nodes.Where(n => n.Relation == Relation.Caller).ToList();
            Assert.AreEqual(2, callers.Count, "the test-model caller is hidden");
            var caller = callers[0];
            Assert.AreEqual("/Classes/Zzz/Methods/m", caller.Id, "custom code ranks first");
            Assert.IsTrue(caller.IsCustom);
            Assert.AreEqual(2, graph.Counters["callers"], "test-model callers are excluded from totals");
            Assert.IsTrue(graph.Notices.Any(n => n.Text.Contains("test models")));
        }

        [TestMethod]
        public async Task Build_ShowsCallsIntoTestModels_FromTestCode()
        {
            const string Test = "/Classes/MyTest/Methods/testIt";
            var xref = new FakeXRefSource();
            xref.Name(Test, "ContosoTests");
            xref.Name("/Classes/MyTest/Methods/helper", "ContosoTests");
            xref.Ref(Test, "/Classes/MyTest/Methods/helper", sourceModule: "ContosoTests");

            var graph = await Service(xref).BuildAsync(Test, new MethodMapOptions { Depth = 1 }, CancellationToken.None);

            Assert.IsTrue(graph.Nodes.Any(n => n.Relation == Relation.Callee && n.Id == "/Classes/MyTest/Methods/helper"),
                "test-model filtering applies to callers only");
            Assert.AreEqual(1, graph.Counters["calls"]);
        }

        [TestMethod]
        public async Task Build_FillsAccessModifiersFromSource()
        {
            var xref = new FakeXRefSource()
                .Ref("/Classes/A/Methods/caller", Run)
                .Ref(Run, "/Classes/B/Methods/helper")
                .Ref(Run, "/Classes/Args/Methods/record");
            var sources = new FakeMethodSources()
                .Element("/Classes/SalesFormLetter", null, ("run", "public void run()\n{\n}"))
                .Element("/Classes/A", null, ("caller", "protected void caller()\n{\n}"))
                .Element("/Classes/B", null, ("helper", "static boolean helper()\n{\n}"));

            var graph = await new MethodMapService(xref, new FakeClassifier(), null, sources).BuildAsync(Run, new MethodMapOptions { Depth = 1 }, CancellationToken.None);
            var expanded = await new MethodMapService(xref, new FakeClassifier(), null, sources).ExpandAsync(Run, Direction.Upstream, 0, null, CancellationToken.None);

            Assert.AreEqual("public", graph.Nodes.Single(n => n.Id == Run).Access);
            Assert.AreEqual("protected", graph.Nodes.Single(n => n.Id == "/Classes/A/Methods/caller").Access);
            Assert.AreEqual(string.Empty, graph.Nodes.Single(n => n.Id == "/Classes/B/Methods/helper").Access, "no modifier written: public by default");
            Assert.IsNull(graph.Nodes.Single(n => n.Id == "/Classes/Args/Methods/record").Access, "no source found");
            Assert.AreEqual("protected", expanded.Nodes.Single(n => n.Id == "/Classes/A/Methods/caller").Access, "expansions are filled too");
        }

        [TestMethod]
        public async Task Build_LoadsSecondLevelAndRespectsNodeLimit()
        {
            var xref = new FakeXRefSource();
            for (var i = 0; i < 10; i++)
            {
                var caller = $"/Classes/C{i}/Methods/m";
                xref.Ref(caller, Run);
                for (var j = 0; j < 10; j++)
                {
                    xref.Ref($"/Classes/C{i}Up{j}/Methods/m", caller);
                }
            }

            var graph = await Service(xref).BuildAsync(Run, new MethodMapOptions { Depth = 2, MaxChildrenPerNode = 10, MaxNodes = 30 }, CancellationToken.None);

            Assert.IsTrue(graph.Nodes.Any(n => n.Column == -2), "second level loaded");
            Assert.IsTrue(graph.Nodes.Count(n => n.Kind == "method") <= 30);
            Assert.IsTrue(graph.Notices.Any(n => n.Text.Contains("Node limit")));
        }

        [TestMethod]
        public async Task Build_MissingFocus_ReturnsNoticeNotException()
        {
            var source = new FakeSourceMethods();
            source.Methods["/Classes/NewClass"] = new[] { "brandNew" };

            var graph = await Service(new FakeXRefSource(), source).BuildAsync("/Classes/NewClass/Methods/brandNew", null, CancellationToken.None);

            Assert.AreEqual(1, graph.Nodes.Count);
            Assert.IsTrue(graph.Notices.Single().Text.Contains("no cross-reference data"));
        }

        [TestMethod]
        public async Task Build_DetectsStaleCrossReferences()
        {
            var source = new FakeSourceMethods();
            source.Methods["/Classes/SalesFormLetter"] = new[] { "run", "newMethodNotBuilt" };
            var xref = new FakeXRefSource().Ref("/Classes/A/Methods/m", Run).Ref(Run, "/Classes/SalesFormLetter/Methods/removedMethod");

            var graph = await Service(xref, source).BuildAsync(Run, new MethodMapOptions { Depth = 1 }, CancellationToken.None);

            var notice = graph.Notices.Single(n => n.Level == NoticeLevel.Warning);
            StringAssert.Contains(notice.Text, "newMethodNotBuilt");
            StringAssert.Contains(notice.Text, "removedMethod");
        }

        [TestMethod]
        public async Task Expand_ClassifiesCocInDeeperLevels()
        {
            var target = "/Classes/Other/Methods/doWork";
            var wrapper = "/Classes/Other_Extension/Methods/doWork";
            var xref = new FakeXRefSource()
                .Extension("/Classes/Other_Extension", "/Classes/Other")
                .Ref(wrapper, target)
                .Ref(Run, target);

            var fragment = await Service(xref).ExpandAsync(target, Direction.Upstream, 0, null, CancellationToken.None);

            Assert.AreEqual(EdgeKind.ChainOfCommand, fragment.Edges.Single(e => e.Source == wrapper).Kind);
            Assert.AreEqual(EdgeKind.Call, fragment.Edges.Single(e => e.Source == Run).Kind);
        }
    }
}
