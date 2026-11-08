using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Analysis;
using Xora.Core;

namespace Xora.Tests
{
    [TestClass]
    public class RelationsServiceTests
    {
        private const string Letter = "/Classes/SalesFormLetter";
        private const string Line = "/Tables/SalesLine";
        private const string Header = "/Tables/SalesTable";
        private const string Calc = "/Classes/TaxCalc";
        private const string Price = "/Tables/PriceDiscTable";

        private static RelationsService Service(FakeXRefSource xref) =>
            new RelationsService(new ElementMapService(xref, new FakeClassifier()), xref, new FakeClassifier());

        private static FakeXRefSource Sample()
        {
            // Elements have their own name rows in DYNAMICSXREFDB; the fake only creates names used in references.
            var xref = new FakeXRefSource();
            foreach (var element in new[] { Letter, Line, Header, Calc, Price })
            {
                xref.Name(element);
            }

            return AddReferences(xref);
        }

        private static FakeXRefSource AddReferences(FakeXRefSource xref) => xref
            .Ref(Letter + "/Methods/run", Line + "/Methods/find", line: 12)
            .Ref(Letter + "/Methods/run", Line, ReferenceKind.TypeReference, line: 12)
            .Ref(Letter + "/Methods/post", Line, ReferenceKind.TypeReference, line: 40)
            .Ref(Letter + "/Methods/run", Calc + "/Methods/calc", line: 20)
            .Ref(Header + "/Methods/update", Calc + "/Methods/calc", line: 8)
            .Ref(Letter + "/Methods/run", Price, ReferenceKind.TypeReference, line: 30)
            .Ref(Header + "/Methods/update", Price, ReferenceKind.TypeReference, line: 9)
            .Ref(Letter + "/Methods/run", "/Classes/Global/Methods/info", line: 50)
            .Ref(Header + "/Methods/update", "/Classes/Global/Methods/info", line: 10);

        [TestMethod]
        public async Task DirectLink_BetweenComponents_HasKindAndCount()
        {
            var graph = await Service(Sample()).BuildAsync(new[] { Letter, Line }, null, CancellationToken.None);

            Assert.AreEqual("relations", graph.Mode);
            CollectionAssert.AreEquivalent(new[] { Letter, Line }, graph.Nodes.Where(n => n.Category == "component").Select(n => n.Id).ToArray());
            Assert.IsTrue(graph.Nodes.Where(n => n.Category == "component").All(n => n.Relation == Relation.Focus));
            var edge = graph.Edges.Single(e => e.Source == Letter && e.Target == Line);
            Assert.AreEqual(EdgeKind.Call, edge.Kind);
            StringAssert.StartsWith(edge.Label, "uses");
            Assert.IsTrue(edge.References >= 2, "references are aggregated per element");
            Assert.AreEqual(1, graph.Counters["direct"]);
        }

        [TestMethod]
        public async Task InBetween_ConnectsTwoComponents_GenericFrameworkClassesAreIgnored()
        {
            var graph = await Service(Sample()).BuildAsync(new[] { Letter, Header }, null, CancellationToken.None);

            var connectors = graph.Nodes.Where(n => n.Relation == Relation.InBetween).ToList();
            CollectionAssert.AreEquivalent(new[] { Calc, Price }, connectors.Select(n => n.Id).ToArray(), "TaxCalc and PriceDiscTable are used by both; Global is ignored");
            Assert.IsTrue(connectors.All(n => n.Count == 2));
            Assert.IsTrue(graph.Edges.Any(e => e.Source == Letter && e.Target == Calc));
            Assert.IsTrue(graph.Edges.Any(e => e.Source == Header && e.Target == Calc));
            Assert.AreEqual(0, graph.Counters["direct"]);
            Assert.AreEqual(2, graph.Counters["inBetween"]);
        }

        [TestMethod]
        public async Task InBetween_IsCapped_WithANotice()
        {
            var graph = await Service(Sample()).BuildAsync(new[] { Letter, Header }, null, CancellationToken.None, maxInBetween: 1);

            Assert.AreEqual(1, graph.Nodes.Count(n => n.Relation == Relation.InBetween));
            Assert.AreEqual(2, graph.Counters["inBetweenTotal"]);
            Assert.IsTrue(graph.Notices.Any(n => n.Text.Contains("1 strongest of 2")));
        }

        [TestMethod]
        public async Task InBetween_SpecificRelationshipsRankAbovePlainUses()
        {
            var xref = Sample();
            xref.Name("/Classes/Helper");
            xref.Name("/Classes/LetterSub");
            for (var i = 0; i < 10; i++)
            {
                xref.Ref(Letter + "/Methods/run", "/Classes/Helper/Methods/go", line: 100 + i)
                    .Ref(Header + "/Methods/update", "/Classes/Helper/Methods/go", line: 100 + i);
            }

            xref.Ref("/Classes/LetterSub", Letter, ReferenceKind.ClassExtended, line: 1, sourceModule: "ApplicationSuite")
                .Ref(Header + "/Methods/update", "/Classes/LetterSub/Methods/x", line: 60);

            var graph = await Service(xref).BuildAsync(new[] { Letter, Header }, null, CancellationToken.None, maxInBetween: 1);

            Assert.AreEqual("/Classes/LetterSub", graph.Nodes.Single(n => n.Relation == Relation.InBetween).Id,
                "a class that extends one component outranks a helper both merely use, despite fewer references");
            var edge = graph.Edges.Single(e => e.Source == "/Classes/LetterSub" && e.Target == Letter);
            Assert.AreEqual(EdgeKind.Override, edge.Kind);
            StringAssert.StartsWith(edge.Label, "extends");
        }

        [TestMethod]
        public async Task MethodPaths_CountAsTheirElement_DuplicatesAndInvalidPathsAreIgnored()
        {
            var graph = await Service(Sample()).BuildAsync(new[] { Letter + "/Methods/run", Letter, "not a path", Line }, null, CancellationToken.None);

            CollectionAssert.AreEquivalent(new[] { Letter, Line }, graph.Nodes.Where(n => n.Category == "component").Select(n => n.Id).ToArray());
        }

        [TestMethod]
        public async Task UnknownComponent_IsShownWithANotice_AndUnrelatedComponentsSaySo()
        {
            var graph = await Service(Sample()).BuildAsync(new[] { Line, "/Classes/DoesNotExist" }, null, CancellationToken.None);

            Assert.IsTrue(graph.Nodes.Any(n => n.Id == "/Classes/DoesNotExist"));
            Assert.IsTrue(graph.Notices.Any(n => n.Level == NoticeLevel.Warning && n.Text.Contains("DoesNotExist")));
            Assert.IsTrue(graph.Notices.Any(n => n.Text.Contains("No direct or one-step relations")));
        }

        [TestMethod]
        public async Task References_ListWhatTheDependentUsesOfTheOther()
        {
            var references = await Service(Sample()).GetReferencesAsync(Letter, Line, 50, CancellationToken.None);

            Assert.IsTrue(references.Any(r => r.SourcePath == Letter + "/Methods/run" && r.TargetPath == Line + "/Methods/find" && r.Kind == ReferenceKind.MethodCall && r.Line == 12));
            Assert.IsTrue(references.Any(r => r.SourcePath == Letter + "/Methods/post" && r.TargetPath == Line && r.Line == 40));
            Assert.IsFalse(references.Any(r => r.TargetPath.StartsWith(Calc)), "only references to the other element");
        }
    }
}
