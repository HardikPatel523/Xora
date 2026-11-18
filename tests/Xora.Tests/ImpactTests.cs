using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Analysis;
using Xora.Core;

namespace Xora.Tests
{
    [TestClass]
    public class ImpactTests
    {
        [DataTestMethod]
        [DataRow("/Classes/C/Methods/m", "method")]
        [DataRow("/Tables/CustTable/Fields/AccountNum", "field")]
        [DataRow("/Enums/SalesStatus/EnumValues/Invoiced", "enumValue")]
        [DataRow("/Edts/CustAccount", "element")]
        [DataRow("/Tables/CustTable/FieldGroups/AutoReport", "part")]
        [DataRow("/Tables/CustTable/TableIndexs/AccountIdx", "part")]
        [DataRow("/Forms/CustTable/Controls/Grid", "part")]
        [DataRow("/Forms/CustTable/DataSources/CustTable", "part")]
        [DataRow("/Maps/CustVendTable/Fields/AccountNum", "field")]
        [DataRow("/Forms/CustTable/DataSources/CustTable/DataFields/AccountNum", "element")]
        public void KindOf_RecognisesTargets(string id, string kind)
        {
            Assert.AreEqual(kind, ImpactPaths.KindOf(id));
        }

        [TestMethod]
        public void NamesFor_IncludesMetadataSpellings()
        {
            var field = ImpactPaths.NamesFor("/Tables/CustTable/Fields/AccountNum");
            CollectionAssert.Contains(field.ToList(), "/Tables/CustTable/Fields/AccountNum");
            CollectionAssert.Contains(field.ToList(), "Table/CustTable/TableFieldString/AccountNum");
            CollectionAssert.Contains(field.ToList(), "Table/CustTable/TableFieldEnum/AccountNum");

            CollectionAssert.AreEqual(new[] { "/Enums/SalesStatus/EnumValues/Invoiced", "Enum/SalesStatus/EnumValue/Invoiced" },
                ImpactPaths.NamesFor("/Enums/SalesStatus/EnumValues/Invoiced").ToList());
            CollectionAssert.Contains(ImpactPaths.NamesFor("/Classes/AvailabilityService/Methods/getAvailabilty").ToList(), "Class/AvailabilityService/Method/getAvailabilty");
            CollectionAssert.Contains(ImpactPaths.NamesFor("/Edts/CustAccount").ToList(), "EdtString/CustAccount");
            Assert.AreEqual("/Tables/CustTable/TableIndexs/AccountIdx", ImpactPaths.Normalize("/Tables/CustTable/TableIndexs/AccountIdx"));
            Assert.AreEqual("/Forms/CustTable", ImpactPaths.Normalize("/Forms/CustTable/DataSources/CustTable/DataFields/AccountNum"));
            Assert.AreEqual("field group", ImpactPaths.PartType("/Tables/CustTable/FieldGroups/AutoReport"));
            Assert.AreEqual("control", ImpactPaths.PartType("/Forms/CustTable/Controls/Grid"));
            Assert.IsNull(ImpactPaths.PartType("/Tables/CustTable/Fields/AccountNum"));
        }

        [DataTestMethod]
        [DataRow("Table/CustTable/TableFieldGroup/Overview", "FieldGroups", true)]
        [DataRow("/Tables/CustTable/TableFieldGroups/Overview", "FieldGroups", true)]
        [DataRow("Table/CustTable/TableFieldString/Overview", "FieldGroups", false)]
        [DataRow("Table/CustTable/TableFieldString/AccountNum", "Fields", true)]
        [DataRow("/Tables/CustTable/Fields/AccountNum", "Fields", true)]
        [DataRow("Table/CustTable/TableFieldGroup/AccountNum", "Fields", false)]
        [DataRow("/Tables/CustTable/TableIndexs/AccountIdx", "Indexes", true)]
        [DataRow("Table/CustTable/TableIndex/AccountIdx", "Indexes", true)]
        [DataRow("/Forms/CustTable/Controls/Grid", "Controls", true)]
        [DataRow("Form/CustTable/FormDesign/FormDesign/FormGridControl/Grid", "Controls", true)]
        [DataRow("Form/CustTable/FormDataSourceRoot/CustTable", "DataSources", true)]
        [DataRow("/Forms/CustTable/DataSources/CustTable", "DataSources", true)]
        [DataRow("Form/CustTable/FormDataSourceRoot/X/FormDataSourceField/CustTable", "DataSources", false)]
        [DataRow("Table/CustTable/TableRelation/CustGroup", "Relations", true)]
        [DataRow("Table/CustTable/TableRelationForeignKey/CustGroup", "Relations", true)]
        public void MatchesPart_ChecksTheTypeBeforeTheName(string path, string category, bool expected)
        {
            Assert.AreEqual(expected, ImpactPaths.MatchesPart(path, category));
        }

        [TestMethod]
        public async Task FieldGroup_ReachesFormsAndCodeThroughEverySpelling()
        {
            var xref = new FakeXRefSource()
                .Ref("Form/CustTable/FormDesign/FormDesign/FormGroupControl/Overview?DataGroup", "Table/CustTable/TableFieldGroup/Overview", ReferenceKind.TypeReference, 0)
                .Ref("/Classes/FieldGroupHelper/Methods/show", "/Tables/CustTable/TableFieldGroups/Overview", ReferenceKind.TypeReference, 12)
                .Ref("Form/Other/FormDataSourceRoot/CustTable/FormDataSourceField/Overview?DataField", "Table/CustTable/TableFieldString/Overview", ReferenceKind.TypeReference, 0);

            var result = await Analyze(xref, "/Tables/CustTable/FieldGroups/Overview");

            Assert.IsTrue(result.Found);
            Assert.AreEqual("part", result.TargetKind);
            Assert.AreEqual("field group", result.TargetPartType);
            Assert.AreEqual(ImpactPaths.EntryForm, Item(result, "/Forms/CustTable").EntryKind);
            Assert.AreEqual(12, Item(result, "/Classes/FieldGroupHelper/Methods/show").Line);
            Assert.IsFalse(result.Items.Any(i => i.Id == "/Forms/Other"), "a field with the same name is not the field group");
        }

        [TestMethod]
        public async Task Control_ReachesCodeThatUsesIt()
        {
            var xref = new FakeXRefSource()
                .Ref("/Classes/CustTableForm_Extension/Methods/markFields", "/Forms/CustTable/Controls/Credit_CreditMax", ReferenceKind.TypeReference, 30, "Contoso");
            xref.Name("Form/CustTable/FormDesign/FormDesign/FormRealControl/Credit_CreditMax");

            var result = await Analyze(xref, "/Forms/CustTable/Controls/Credit_CreditMax");

            Assert.AreEqual("control", result.TargetPartType);
            Assert.IsTrue(Item(result, "/Classes/CustTableForm_Extension/Methods/markFields").IsCustom);
        }

        [TestMethod]
        public async Task UnreferencedPart_SaysNothingReferencesIt()
        {
            var result = await Analyze(new FakeXRefSource(), "/Tables/CustTable/FieldGroups/Unused");

            Assert.IsFalse(result.Found);
            StringAssert.Contains(result.Notices.Single().Text, "Nothing references");
        }

        [TestMethod]
        public async Task Implementation_IsReachedThroughItsInterfaceAndBaseMethods()
        {
            // OrderContract.pack implements SysPackable.pack; callers use the interface, so Find References on OrderContract.pack finds nothing.
            var xref = new FakeXRefSource()
                .Ref("/Classes/OrderContract/Methods/pack", "/Classes/BaseContract/Methods/pack", ReferenceKind.MethodOverride, sourceModule: "Contoso")
                .Ref("/Classes/BaseContract/Methods/pack", "/Classes/SysPackable/Methods/pack", ReferenceKind.MethodOverride)
                .Ref("/Classes/Saver/Methods/save", "/Classes/SysPackable/Methods/pack", line: 8)
                .Ref("/Classes/Batch/Methods/run", "/Classes/BaseContract/Methods/pack", line: 3)
                // Siblings: another override of the base and its super() call; another implementation of the interface.
                .Ref("/Classes/OtherContract/Methods/pack", "/Classes/BaseContract/Methods/pack", ReferenceKind.MethodOverride)
                .Ref("/Classes/OtherContract/Methods/pack", "/Classes/BaseContract/Methods/pack", ReferenceKind.MethodCall, 5)
                .Ref("/Classes/FormState/Methods/pack", "/Classes/SysPackable/Methods/pack", ReferenceKind.MethodOverride);
            xref.Name("/Classes/OrderContract/Methods/pack", "Contoso");

            var result = await Analyze(xref, "/Classes/OrderContract/Methods/pack");

            var baseMethod = Item(result, "/Classes/BaseContract/Methods/pack");
            Assert.AreEqual("dispatch", baseMethod.Relation);
            Assert.AreEqual(Confidence.Derived, baseMethod.Confidence);
            StringAssert.Contains(baseMethod.Note, "possible");
            Assert.AreEqual("dispatch", Item(result, "/Classes/SysPackable/Methods/pack").Relation);
            Assert.AreEqual("/Classes/BaseContract/Methods/pack", Item(result, "/Classes/SysPackable/Methods/pack").ViaId);
            Assert.AreEqual(2, Item(result, "/Classes/Batch/Methods/run").Depth);
            Assert.AreEqual(3, Item(result, "/Classes/Saver/Methods/save").Depth);
            Assert.IsFalse(result.Items.Any(i => i.Id == "/Classes/OtherContract/Methods/pack"), "sibling overrides and their super() calls do not reach the target");
            Assert.IsFalse(result.Items.Any(i => i.Id == "/Classes/FormState/Methods/pack"), "other implementations of the interface are not dependents");
        }

        [TestMethod]
        public async Task CallersThroughABusyBaseMethod_NeverPushOutDefiniteDependents()
        {
            var xref = new FakeXRefSource()
                .Ref("/Classes/MyController/Methods/run", "/Classes/FrameworkBase/Methods/run", ReferenceKind.MethodOverride)
                .Ref("/Classes/MyStarter/Methods/start", "/Classes/MyController/Methods/run")
                .Ref("/Classes/MyStarter/Methods/main", "/Classes/MyStarter/Methods/start")
                .Ref("MenuItemAction/MyStart?Object", "Class/MyStarter", ReferenceKind.TypeReference, 0);
            for (var i = 0; i < 200; i++)
            {
                xref.Ref($"/Classes/Framework{i:000}/Methods/go", "/Classes/FrameworkBase/Methods/run");
            }

            var result = await new ImpactService(xref, new FakeClassifier()).AnalyzeAsync("/Classes/MyController/Methods/run", new ImpactOptions { MaxItems = 60 }, CancellationToken.None);

            Assert.AreEqual(1, Item(result, "/Classes/MyStarter/Methods/start").Depth);
            Assert.AreEqual(2, Item(result, "/Classes/MyStarter/Methods/main").Depth);
            Assert.AreEqual(ImpactPaths.EntryMenuItem, Item(result, "/MenuItemActions/MyStart").EntryKind, "the entry point of the definite chain is kept");
            Assert.AreEqual("dispatch", Item(result, "/Classes/FrameworkBase/Methods/run").Relation);
            Assert.IsTrue(result.Truncated, "the base method's callers fill the rest of the limit");
            Assert.IsFalse(Item(result, "/MenuItemActions/MyStart").Possible, "the definite chain is certain");
            Assert.IsTrue(Item(result, "/Classes/FrameworkBase/Methods/run").Possible);
            Assert.IsTrue(Item(result, "/Classes/Framework000/Methods/go").Possible, "callers through the base method are possible");
            Assert.IsTrue(result.DepthReached >= 2);
        }

        [TestMethod]
        public async Task InterfaceMethod_ReachesItsImplementationsAndTheirCallers()
        {
            var xref = new FakeXRefSource()
                .Ref("/Classes/OrderContract/Methods/pack", "/Classes/SysPackable/Methods/pack", ReferenceKind.MethodOverride)
                .Ref("/Classes/OrderService/Methods/process", "/Classes/OrderContract/Methods/pack", line: 4)
                .Ref("/Classes/Saver/Methods/save", "/Classes/SysPackable/Methods/pack", line: 8);

            var result = await Analyze(xref, "/Classes/SysPackable/Methods/pack");

            Assert.AreEqual("overrides", Item(result, "/Classes/OrderContract/Methods/pack").Relation);
            Assert.AreEqual(2, Item(result, "/Classes/OrderService/Methods/process").Depth);
            Assert.AreEqual("calls", Item(result, "/Classes/Saver/Methods/save").Relation);
        }

        [DataTestMethod]
        [DataRow("/Classes/RetailStatementPaymentJournal/Methods/postPaymentJournalForSales/postCreditLedgerJournalLine", ReferenceKind.TypeReference,
            "/Classes/RetailStatementPaymentJournal/Methods/postPaymentJournalForSales", "method", "uses", null, true)]
        [DataRow("/Forms/ProjUtil/Methods/initFromArgs", ReferenceKind.MethodCall, "/Forms/ProjUtil/Methods/initFromArgs", "method", "calls", null, true)]
        [DataRow("/Classes/D", ReferenceKind.ClassExtended, "/Classes/D", "element", "extends", null, true)]
        [DataRow("/Classes/D", ReferenceKind.TypeReference, "/Classes/D", "element", "declares", null, false)]
        [DataRow("/Classes/T/Methods/testX", ReferenceKind.TestCall, "/Classes/T/Methods/testX", "method", "test", "test", false)]
        [DataRow("Form/QMSApprovedCustomerList/FormDataSourceRoot/CustTable/FormDataSourceField/AccountNum?DataField", ReferenceKind.TypeReference,
            "/Forms/QMSApprovedCustomerList", "element", "uses", "form", false)]
        [DataRow("DataEntityView/CustTableBiEntity/DataEntityViewMappedField/AccountNum?DataField", ReferenceKind.TypeReference,
            "/DataEntityViews/CustTableBiEntity", "element", "uses", "entity", false)]
        [DataRow("MenuItemAction/SalesDelete?Object", ReferenceKind.TypeReference, "/MenuItemActions/SalesDelete", "element", "menu item", "menuItem", false)]
        [DataRow("Service/AvailabilityService/ServiceOperation/getAvailabilty?Method", ReferenceKind.TypeReference, "/Services/AvailabilityService", "element", "service operation", "service", false)]
        [DataRow("Table/CustTable/TableFieldString/AccountNum?ExtendedDataType", ReferenceKind.TypeReference, "/Tables/CustTable/Fields/AccountNum", "field", "field type", null, true)]
        [DataRow("TableExtension/CustTable.Contoso/TableFieldString/MyField?ExtendedDataType", ReferenceKind.TypeReference, "/Tables/CustTable/Fields/MyField", "field", "field type", null, true)]
        [DataRow("EdtString/CustAccountExt?Extends", ReferenceKind.TypeReference, "/Edts/CustAccountExt", "element", "extends", null, true)]
        [DataRow("EdtString/CustAccount/EdtRelation/CustTable#AccountNum?RelatedField", ReferenceKind.TypeReference, "/Edts/CustAccount", "element", "uses", null, false)]
        [DataRow("QuerySimple/CustTableListPage/DataSources/CustTable?Table", ReferenceKind.TypeReference, "/Queries/CustTableListPage", "element", "data source", null, true)]
        [DataRow("Table/CustTable/TableRelation/CustGroup?RelatedTable", ReferenceKind.TypeReference, "/Tables/CustTable", "element", "uses", null, false)]
        public void Classify_MapsReferencingPaths(string source, ReferenceKind kind, string id, string itemKind, string relation, string entry, bool follow)
        {
            var reference = ImpactPaths.Classify(source, kind);
            Assert.IsNotNull(reference, source);
            Assert.AreEqual(id, reference.Id);
            Assert.AreEqual(itemKind, reference.Kind);
            Assert.AreEqual(relation, reference.Relation);
            Assert.AreEqual(entry, reference.EntryKind);
            Assert.AreEqual(follow, reference.Follow);
        }

        [DataTestMethod]
        [DataRow("SecurityPrivilege/CustTableView/EntryPoints/CustTable?ObjectName")]
        [DataRow("ConfigurationKey/LedgerBasic")]
        [DataRow("Menu/AccountsReceivable/CustTable?MenuItemName")]
        [DataRow("/Labels/@SYS123")]
        public void Classify_SkipsReferencesWithoutImpact(string source)
        {
            Assert.IsNull(ImpactPaths.Classify(source, ReferenceKind.TypeReference));
        }

        [TestMethod]
        public void Classify_DescribesMetadataLocation()
        {
            var reference = ImpactPaths.Classify("Form/F/FormDataSourceRoot/CustTable/FormDataSourceField/AccountNum?DataField", ReferenceKind.TypeReference);
            Assert.AreEqual("data source root CustTable › AccountNum (DataField)", reference.Detail);
        }

        [TestMethod]
        public async Task Method_FollowsCallersToEntryPoints()
        {
            var xref = new FakeXRefSource()
                .Ref("/Classes/MyBatch/Methods/run", "/Classes/Helper/Methods/calc", line: 12, sourceModule: "Contoso")
                .Ref("/Forms/MyForm/Methods/init", "/Classes/Helper/Methods/calc", line: 7, sourceModule: "Contoso")
                .Ref("/Classes/MyBatch", "/Classes/RunBaseBatch", ReferenceKind.ClassExtended, sourceModule: "Contoso")
                .Ref("MenuItemAction/MyBatchItem?Object", "Class/MyBatch", ReferenceKind.TypeReference, 0, "Contoso")
                .Ref("MenuItemDisplay/MyFormItem?Object", "Form/MyForm", ReferenceKind.TypeReference, 0, "Contoso");
            xref.Name("/Classes/Helper/Methods/calc", "Contoso");

            var result = await Analyze(xref, "/Classes/Helper/Methods/calc");

            Assert.IsTrue(result.Found);
            var run = Item(result, "/Classes/MyBatch/Methods/run");
            Assert.AreEqual(1, run.Depth);
            Assert.AreEqual("calls", run.Relation);
            Assert.AreEqual(12, run.Line);
            Assert.IsTrue(run.IsCustom);

            var form = Item(result, "/Forms/MyForm");
            Assert.AreEqual(ImpactPaths.EntryForm, form.EntryKind);
            Assert.AreEqual("/Forms/MyForm/Methods/init", form.ViaId);
            StringAssert.Contains(form.EntryNote, "MyFormItem");

            var batch = Item(result, "/Classes/MyBatch");
            Assert.AreEqual(ImpactPaths.EntryBatch, batch.EntryKind);
            StringAssert.Contains(batch.EntryNote, "RunBaseBatch");

            var menuItem = Item(result, "/MenuItemActions/MyBatchItem");
            Assert.AreEqual(ImpactPaths.EntryMenuItem, menuItem.EntryKind);
            Assert.AreEqual("/Classes/MyBatch", menuItem.ViaId);
            Assert.AreEqual("starts", menuItem.Relation);
        }

        [TestMethod]
        public async Task Edt_ReachesFieldsAndThroughThemFormsEntitiesAndCode()
        {
            var xref = new FakeXRefSource()
                .Ref("Table/MyTable/TableFieldReal/Amount?ExtendedDataType", "EdtReal/MyAmount", ReferenceKind.TypeReference, 0, "Contoso")
                .Ref("EdtReal/MyAmountExt?Extends", "EdtReal/MyAmount", ReferenceKind.TypeReference, 0, "Contoso")
                .Ref("/Classes/Calc/Methods/total", "/Tables/MyTable/Fields/Amount", ReferenceKind.TypeReference, 30, "Contoso")
                .Ref("Form/MyForm/FormDataSourceRoot/MyTable/FormDataSourceField/Amount?DataField", "Table/MyTable/TableFieldReal/Amount", ReferenceKind.TypeReference, 0, "Contoso")
                .Ref("DataEntityView/MyEntity/DataEntityViewMappedField/Amount?DataField", "Table/MyTable/TableFieldReal/Amount", ReferenceKind.TypeReference, 0, "Contoso")
                .Ref("SecurityPrivilege/MyPriv/EntryPoints/X?ObjectName", "EdtReal/MyAmount", ReferenceKind.TypeReference, 0, "Contoso");

            var result = await Analyze(xref, "/Edts/MyAmount");

            var field = Item(result, "/Tables/MyTable/Fields/Amount");
            Assert.AreEqual(1, field.Depth);
            Assert.AreEqual("field type", field.Relation);
            Assert.AreEqual("extends", Item(result, "/Edts/MyAmountExt").Relation);
            Assert.AreEqual(2, Item(result, "/Classes/Calc/Methods/total").Depth);

            var form = Item(result, "/Forms/MyForm");
            Assert.AreEqual(ImpactPaths.EntryForm, form.EntryKind);
            Assert.AreEqual("/Tables/MyTable/Fields/Amount", form.ViaId);
            StringAssert.Contains(form.Detail, "Amount");
            Assert.AreEqual(ImpactPaths.EntryEntity, Item(result, "/DataEntityViews/MyEntity").EntryKind);
            Assert.IsFalse(result.Items.Any(i => i.Id.Contains("Security")), "security does not carry impact");
        }

        [TestMethod]
        public async Task ChainOfCommandAndHandlers_AreFollowedAsDerived()
        {
            var xref = new FakeXRefSource()
                .Ref("/Classes/Base_Extension/Methods/process", "/Classes/Helper/Methods/calc", line: 15)
                .Extension("/Classes/Base_Extension", "/Classes/Base")
                .Ref("/Classes/Caller/Methods/go", "/Classes/Base/Methods/process", line: 4)
                .Handler("/Classes/H/Methods/onPost", "/Classes/Sales/Methods/post", "/Classes/PostHandlerFor", 20)
                .Ref("/Classes/H/Methods/onPost", "/Classes/Helper/Methods/calc", line: 25)
                .Ref("/Classes/Client/Methods/doIt", "/Classes/Sales/Methods/post", line: 9);

            var result = await Analyze(xref, "/Classes/Helper/Methods/calc");

            var wrapped = Item(result, "/Classes/Base/Methods/process");
            Assert.AreEqual(2, wrapped.Depth);
            Assert.AreEqual("wrapped by", wrapped.Relation);
            Assert.AreEqual(Confidence.Derived, wrapped.Confidence);
            Assert.AreEqual(3, Item(result, "/Classes/Caller/Methods/go").Depth);

            var subscribed = Item(result, "/Classes/Sales/Methods/post");
            Assert.AreEqual("triggers", subscribed.Relation);
            Assert.AreEqual(Confidence.Derived, subscribed.Confidence);
            Assert.AreEqual("/Classes/H/Methods/onPost", subscribed.ViaId);
            Assert.AreEqual(3, Item(result, "/Classes/Client/Methods/doIt").Depth);
        }

        [TestMethod]
        public async Task HandlerOfTarget_IsAffectedButNotFollowed()
        {
            var xref = new FakeXRefSource()
                .Handler("/Classes/H/Methods/onPost", "/Classes/Sales/Methods/post", "/Classes/PostHandlerFor", 20)
                .Ref("/Classes/Other/Methods/x", "/Classes/H/Methods/onPost");

            var result = await Analyze(xref, "/Classes/Sales/Methods/post");

            var handler = Item(result, "/Classes/H/Methods/onPost");
            Assert.AreEqual("handles", handler.Relation);
            Assert.AreEqual(Confidence.Derived, handler.Confidence);
            Assert.IsFalse(result.Items.Any(i => i.Id == "/Classes/Other/Methods/x"), "callers of a handler are not callers of the method it handles");
        }

        [TestMethod]
        public async Task EnumValue_ReachesCodeAndMenuItems()
        {
            var xref = new FakeXRefSource()
                .Ref("/Classes/A/Methods/m", "/Enums/MyStatus/EnumValues/Open", ReferenceKind.TypeReference)
                .Ref("MenuItemDisplay/OpenOrders?EnumParameter", "Enum/MyStatus/EnumValue/Open", ReferenceKind.TypeReference, 0);

            var result = await Analyze(xref, "/Enums/MyStatus/EnumValues/Open");

            Assert.AreEqual("enumValue", result.TargetKind);
            Assert.AreEqual(1, Item(result, "/Classes/A/Methods/m").Depth);
            Assert.AreEqual(ImpactPaths.EntryMenuItem, Item(result, "/MenuItemDisplays/OpenOrders").EntryKind);
        }

        [TestMethod]
        public async Task TestsInTestModels_AreHiddenByDefault_AndShownOnRequest()
        {
            var xref = new FakeXRefSource()
                .Ref("/Classes/HelperTest/Methods/testCalc", "/Classes/Helper/Methods/calc", ReferenceKind.MethodCall, 5, "ApplicationSuiteTests");
            xref.Name("/Classes/Helper/Methods/calc");

            var hidden = await Analyze(xref, "/Classes/Helper/Methods/calc");
            Assert.AreEqual(0, hidden.Items.Count);
            Assert.IsTrue(hidden.Notices.Any(n => n.Text.Contains("test")));
            Assert.AreEqual(1, hidden.HiddenTests, "the page can say how many tests are hidden");

            var shown = await new ImpactService(xref, new FakeClassifier()).AnalyzeAsync("/Classes/Helper/Methods/calc", new ImpactOptions { ExcludeTestModels = false }, CancellationToken.None);
            var test = Item(shown, "/Classes/HelperTest/Methods/testCalc");
            Assert.AreEqual(ImpactPaths.EntryTest, test.EntryKind);
            Assert.IsFalse(test.Follow);
        }

        [TestMethod]
        public async Task TargetInATestModel_ShowsAndFollowsItsTestModelCallers()
        {
            // Test helpers called by other test code (all in a test model): hiding test models must not hide the target's own dependents.
            var xref = new FakeXRefSource();
            xref.Name("/Classes/TestLengths/Methods/addToSalesLine", "I4CTestSuite");
            xref.Ref("/Classes/LengthTestBase/Methods/salesOrderWithLengths", "/Classes/TestLengths/Methods/addToSalesLine", sourceModule: "I4CTestSuite")
                .Ref("/Classes/QuoteTest/Methods/quotationWithLengths_splitsIntoLengths", "/Classes/LengthTestBase/Methods/salesOrderWithLengths", ReferenceKind.MethodCall, 12, "I4CTestSuite")
                .Ref("/Classes/QuoteTest", "/Classes/SysTestCase", ReferenceKind.ClassExtended, sourceModule: "I4CTestSuite");

            var result = await Analyze(xref, "/Classes/TestLengths/Methods/addToSalesLine");

            var helper = Item(result, "/Classes/LengthTestBase/Methods/salesOrderWithLengths");
            Assert.AreEqual("calls", helper.Relation, "a helper in the test model is followed like normal code");
            Assert.IsNull(helper.EntryKind);
            var test = Item(result, "/Classes/QuoteTest/Methods/quotationWithLengths_splitsIntoLengths");
            Assert.AreEqual(2, test.Depth);
            Assert.AreEqual(ImpactPaths.EntryTest, test.EntryKind, "the SysTestCase method is still a test to rerun");
            Assert.AreEqual(0, result.HiddenTests);
        }

        [TestMethod]
        public async Task SysTestCaseClassesOutsideTestModels_AreTests()
        {
            var xref = new FakeXRefSource()
                .Ref("/Classes/HelperTests/Methods/testCalc", "/Classes/Helper/Methods/calc")
                .Ref("/Classes/HelperTests", "/Classes/XoraTestBase", ReferenceKind.ClassExtended)
                .Ref("/Classes/XoraTestBase", "/Classes/SysTestCase", ReferenceKind.ClassExtended);

            var result = await Analyze(xref, "/Classes/Helper/Methods/calc");

            var test = Item(result, "/Classes/HelperTests/Methods/testCalc");
            Assert.AreEqual(ImpactPaths.EntryTest, test.EntryKind);
            Assert.AreEqual("test", test.Relation);
        }

        [TestMethod]
        public async Task WidelyUsedItems_ListTheirFirstDependents()
        {
            var xref = new FakeXRefSource();
            for (var i = 0; i < 30; i++)
            {
                xref.Ref("/Classes/C" + i.ToString("00") + "/Methods/m", "/Classes/Hub/Methods/find");
            }

            var result = await new ImpactService(xref, new FakeClassifier()).AnalyzeAsync("/Classes/Hub/Methods/find", new ImpactOptions { MaxReferencesPerItem = 20 }, CancellationToken.None);

            Assert.AreEqual(20, result.Items.Count);
            Assert.IsTrue(result.Notices.Any(n => n.Text.Contains("first 20 dependents")));
        }

        [TestMethod]
        public async Task DepthLimit_StopsAndSaysSo()
        {
            var xref = new FakeXRefSource()
                .Ref("/Classes/A/Methods/m", "/Classes/T/Methods/m")
                .Ref("/Classes/B/Methods/m", "/Classes/A/Methods/m")
                .Ref("/Classes/C/Methods/m", "/Classes/B/Methods/m");

            var result = await new ImpactService(xref, new FakeClassifier()).AnalyzeAsync("/Classes/T/Methods/m", new ImpactOptions { MaxDepth = 2 }, CancellationToken.None);

            CollectionAssert.AreEquivalent(new[] { "/Classes/A/Methods/m", "/Classes/B/Methods/m" }, result.Items.Select(i => i.Id).ToList());
            Assert.IsTrue(result.DepthLimited);
            Assert.IsTrue(result.Notices.Any(n => n.Text.Contains("2 levels")));
        }

        [TestMethod]
        public async Task Recursion_DoesNotLoop()
        {
            var xref = new FakeXRefSource()
                .Ref("/Classes/A/Methods/m", "/Classes/B/Methods/m")
                .Ref("/Classes/B/Methods/m", "/Classes/A/Methods/m")
                .Ref("/Classes/A/Methods/m", "/Classes/A/Methods/m");

            var result = await Analyze(xref, "/Classes/A/Methods/m");

            CollectionAssert.AreEqual(new[] { "/Classes/B/Methods/m" }, result.Items.Select(i => i.Id).ToList());
        }

        [TestMethod]
        public async Task UnknownTarget_IsReported()
        {
            var result = await Analyze(new FakeXRefSource(), "/Classes/Nope/Methods/m");

            Assert.IsFalse(result.Found);
            Assert.AreEqual(0, result.Items.Count);
            Assert.AreEqual(NoticeLevel.Warning, result.Notices.Single().Level);
        }

        private static Task<ImpactResult> Analyze(FakeXRefSource xref, string id) =>
            new ImpactService(xref, new FakeClassifier()).AnalyzeAsync(id, new ImpactOptions(), CancellationToken.None);

        private static ImpactItem Item(ImpactResult result, string id)
        {
            var item = result.Items.FirstOrDefault(i => i.Id == id);
            Assert.IsNotNull(item, id + " not in " + string.Join(", ", result.Items.Select(i => i.Id)));
            return item;
        }
    }
}
