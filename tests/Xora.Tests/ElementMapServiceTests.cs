using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Analysis;
using Xora.Core;

namespace Xora.Tests
{
    [TestClass]
    public class ElementKindsTests
    {
        [DataTestMethod]
        [DataRow("/Classes/SalesFormLetter/Methods/run", "/Classes/SalesFormLetter")]
        [DataRow("Form/CustTable/FormDataSourceRoot/CustTable?Table", "/Forms/CustTable")]
        [DataRow("Table/CustInvoiceTable/TableRelationForeignKey/CustTable?RelatedTable", "/Tables/CustInvoiceTable")]
        [DataRow("QuerySimple/CustBasedata/Metadata", "/Queries/CustBasedata")]
        [DataRow("TableExtension/CustTable.AdvancedQualityManagement/TableFieldEnum/X", "/TableExtensions/CustTable.AdvancedQualityManagement")]
        [DataRow("MenuItemAction/SalesFormLetter_Confirm?Object", "/MenuItemActions/SalesFormLetter_Confirm")]
        [DataRow("EdtString/CustAccount", "/Edts/CustAccount")]
        [DataRow("/Labels/@SYS1", null)]
        public void ToElementId_MergesCodeAndMetadataPaths(string path, string expected)
        {
            Assert.AreEqual(expected, ElementKinds.ToElementId(path));
        }

        [TestMethod]
        public void XRefNamesFor_IncludesMetadataSpellings()
        {
            CollectionAssert.AreEqual(new[] { "/Tables/CustTable", "Table/CustTable" }, ElementKinds.XRefNamesFor(ElementPath.Parse("/Tables/CustTable")).ToList());
            Assert.IsTrue(ElementKinds.XRefNamesFor(ElementPath.Parse("/Edts/CustAccount")).Contains("EdtString/CustAccount"));
        }

        [TestMethod]
        public void ElementPath_KnowsNewKinds()
        {
            Assert.AreEqual("DataEntityView", ElementPath.Parse("/DataEntityViews/CustCustomerV3Entity").ElementKind);
            Assert.AreEqual("Table extension", ElementPath.Parse("/TableExtensions/CustTable.Model").ElementKindDisplay);
        }
    }

    [TestClass]
    public class ElementMapServiceTests
    {
        private static FakeXRefSource TableFixture()
        {
            var xref = new FakeXRefSource();
            xref.Name("/Tables/CustTable");
            xref.Name("Table/CustTable");
            xref.Ref("/Classes/CustHelper/Methods/find", "/Tables/CustTable", ReferenceKind.TypeReference)
                .Ref("/Classes/CustHelper/Methods/update", "/Tables/CustTable", ReferenceKind.TypeReference)
                .Ref("Form/CustTable/FormDataSourceRoot/CustTable?Table", "Table/CustTable", ReferenceKind.TypeReference)
                .Ref("Table/CustInvoiceTable/TableRelationForeignKey/CustTable?RelatedTable", "Table/CustTable", ReferenceKind.TypeReference)
                .Ref("Table/CustTable/TableRelation/CustGroup?RelatedTable", "Table/CustGroup", ReferenceKind.TypeReference)
                .Ref("/Tables/CustTable/Methods/insert", "/Tables/CustTrans", ReferenceKind.TypeReference)
                .Ref("/Tables/CustTable/Fields/AccountNum", "/Edts/CustAccount", ReferenceKind.TypeReference)
                .Extension("/Classes/CustTable_Extension", "/Tables/CustTable")
                .Ref("/Classes/CustTable_Extension/Methods/insert", "/Tables/CustTable/Methods/insert")
                .Handler("/Classes/CustEvents/Methods/onInserted", "/Tables/CustTable", "/Classes/DataEventHandlerAttribute");
            xref.Name("TableExtension/CustTable.Contoso", "Contoso");
            return xref;
        }

        [TestMethod]
        public async Task Table_GroupsReferencesIntoCategories()
        {
            var service = new ElementMapService(TableFixture(), new FakeClassifier());

            var graph = await service.BuildAsync("/Tables/CustTable", new MethodMapOptions(), CancellationToken.None);

            Assert.AreEqual("element", graph.Mode);
            string[] Items(string category) => graph.Nodes.Where(n => n.Kind == "element" && n.Category == category).Select(n => n.Id).OrderBy(x => x).ToArray();
            CollectionAssert.AreEqual(new[] { "/Classes/CustHelper" }, Items("code"));
            CollectionAssert.AreEqual(new[] { "/Forms/CustTable" }, Items("forms"));
            CollectionAssert.AreEqual(new[] { "/Tables/CustInvoiceTable" }, Items("relationsFrom"));
            CollectionAssert.AreEqual(new[] { "/Tables/CustGroup" }, Items("relationsTo"));
            CollectionAssert.AreEqual(new[] { "/Tables/CustTrans" }, Items("uses"));
            CollectionAssert.AreEqual(new[] { "/Edts/CustAccount" }, Items("types"));
            CollectionAssert.AreEqual(new[] { "/Classes/CustTable_Extension" }, Items("coc"));
            CollectionAssert.AreEqual(new[] { "/TableExtensions/CustTable.Contoso" }, Items("extensions"));
            CollectionAssert.AreEqual(new[] { "/Classes/CustEvents" }, Items("handlers"));
            Assert.AreEqual(2, graph.Nodes.Single(n => n.Id == "/Classes/CustHelper").Count, "references are summed per element");
            Assert.IsTrue(graph.Nodes.Single(n => n.Id == ElementMapService.CategoryId("types")).Collapsed);
            Assert.AreEqual(-1, graph.Nodes.Single(n => n.Id == ElementMapService.CategoryId("code")).Column);
            Assert.AreEqual(2, graph.Nodes.Single(n => n.Id == "/Tables/CustTrans").Column);
            Assert.IsTrue(graph.Nodes.Single(n => n.Id == "/TableExtensions/CustTable.Contoso").IsCustom);
        }

        [TestMethod]
        public async Task Class_ShowsHierarchyAndExtends()
        {
            var xref = new FakeXRefSource()
                .Ref("/Classes/SalesFormLetter", "/Classes/FormLetterServiceController", ReferenceKind.ClassExtended)
                .Ref("/Classes/SalesFormLetter_Invoice", "/Classes/SalesFormLetter", ReferenceKind.ClassExtended)
                .Ref("/Classes/SalesFormLetter", "/Classes/SysIBatch", ReferenceKind.InterfaceImplementation);
            var graph = await new ElementMapService(xref, new FakeClassifier()).BuildAsync("/Classes/SalesFormLetter/Methods/run", null, CancellationToken.None);

            Assert.AreEqual("/Classes/SalesFormLetter", graph.FocusId, "a method path maps to its element");
            Assert.AreEqual("base", graph.Nodes.Single(n => n.Id == "/Classes/FormLetterServiceController").Category);
            Assert.AreEqual("derived", graph.Nodes.Single(n => n.Id == "/Classes/SalesFormLetter_Invoice").Category);
            Assert.AreEqual("interfaces", graph.Nodes.Single(n => n.Id == "/Classes/SysIBatch").Category);
        }

        [TestMethod]
        public async Task Categories_ArePaged()
        {
            var xref = new FakeXRefSource();
            xref.Name("/Tables/Big");
            for (var i = 0; i < 30; i++)
            {
                xref.Ref($"/Classes/User{i:00}/Methods/m", "/Tables/Big", ReferenceKind.TypeReference);
            }

            var service = new ElementMapService(xref, new FakeClassifier());
            var graph = await service.BuildAsync("/Tables/Big", new MethodMapOptions { MaxChildrenPerNode = 10 }, CancellationToken.None);
            Assert.AreEqual(3, graph.Nodes.Count(n => n.Kind == "element" && n.Category == "code"), "a map opens with a third of a page per group");
            var more = graph.Nodes.Single(n => n.Kind == "more");
            Assert.AreEqual(27, more.More.Remaining);

            var page = await service.PageAsync("/Tables/Big", more.More.AnchorId, more.More.Offset, new MethodMapOptions { MaxChildrenPerNode = 10 }, CancellationToken.None);
            Assert.AreEqual(10, page.Nodes.Count(n => n.Kind == "element"), "\"+N more\" loads a full page");
            Assert.AreEqual(17, page.Nodes.Single(n => n.Kind == "more").More.Remaining);
        }

        [TestMethod]
        public async Task UnknownElement_ReturnsNotice()
        {
            var graph = await new ElementMapService(new FakeXRefSource(), new FakeClassifier()).BuildAsync("/Tables/Nope", null, CancellationToken.None);
            Assert.AreEqual(1, graph.Nodes.Count);
            StringAssert.Contains(graph.Notices.Single().Text, "not found");
        }
    }
}
