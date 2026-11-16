using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Analysis;
using Xora.Core;
using Xora.Metadata;

namespace Xora.Tests
{
    [TestClass]
    public class CodePreviewTests
    {
        [TestMethod]
        public void SkipsDocCommentsDedentsAndCountsLines()
        {
            var source = "\r\n    /// <summary>Runs.</summary>\r\n    /// </summary>\r\n    public void run()\r\n    {\r\n        this.init();\r\n\r\n        this.post();\r\n    }\r\n\r\n";

            var preview = CodePreview.Create(source, 3);

            CollectionAssert.AreEqual(new[] { "public void run()", "{", "    this.init();" }, preview.Lines.ToArray());
            Assert.AreEqual(6, preview.TotalLines, "doc comments and surrounding blank lines are not counted");
            Assert.IsTrue(preview.Truncated);
        }

        [TestMethod]
        public void ShortMethod_IsShownCompletely()
        {
            var preview = CodePreview.Create("boolean allowDuplicate()\n{\n\treturn false;\n}", 5);

            CollectionAssert.AreEqual(new[] { "boolean allowDuplicate()", "{", "    return false;", "}" }, preview.Lines.ToArray(), "tabs become four spaces");
            Assert.AreEqual(4, preview.TotalLines);
            Assert.IsFalse(preview.Truncated);
        }

        [TestMethod]
        public void LongLines_AreCut_EmptySource_IsEmpty()
        {
            var preview = CodePreview.Create("void m() { " + new string('x', 400) + " }", 5);
            Assert.AreEqual(CodePreview.MaxLineLength, preview.Lines[0].Length);
            StringAssert.EndsWith(preview.Lines[0], "…");

            var empty = CodePreview.Create(null, 5);
            Assert.AreEqual(0, empty.Lines.Count);
            Assert.AreEqual(0, empty.TotalLines);
        }
    }

    [TestClass]
    public class MethodSignatureTests
    {
        [DataTestMethod]
        [DataRow("public void run()\n{\n}", "public", "", "void", "run", "")]
        [DataRow("/// <summary>x</summary>\n[Hookable(false)]\nprotected static SalesFormLetter construct(DocumentStatus _status, SalesTable _salesTable = null)\n{", "protected", "static", "SalesFormLetter", "construct", "DocumentStatus _status, SalesTable _salesTable = null")]
        [DataRow("boolean allowDuplicate()\n{ return false; }", null, "", "boolean", "allowDuplicate", "")]
        [DataRow("[SysObsolete('Use x()', false)] private display Name custName(CustTable _custTable) { }", "private", "display", "Name", "custName", "CustTable _custTable")]
        [DataRow("[\n    SysTestMethod,\n    SysTestRow(true)\n]\npublic void testIt(\n    boolean _flag,\n    str _s = strFmt('(%1)', 1))\n{", "public", "", "void", "testIt", "boolean _flag, str _s = strFmt('(%1)', 1)")]
        [DataRow("public void new(Args _args)\n{", "public", "", "void", "new", "Args _args")]
        [DataRow("void new()\n{", null, "", "void", "new", "")]
        [DataRow("internal final Microsoft.Dynamics.Ax.Xpp.Foo create() // comment ( x\n{", "internal", "final", "Microsoft.Dynamics.Ax.Xpp.Foo", "create", "")]
        [DataRow("public abstract boolean validate();", "public", "abstract", "boolean", "validate", "")]
        [DataRow("/**\n    Returns true if x (see y.update()).\n**/\nboolean mustDo()\n{", null, "", "boolean", "mustDo", "")]
        [DataRow("/// <returns>A value.</returns>\n/*MAN\nCall this in the dialog CloseOk method.\n*/\npublic boolean checkCloseDialog()\n{", "public", "", "boolean", "checkCloseDialog", "")]
        [DataRow("#define.FactureNumPosition(1)\npublic FactureExternalId_RU lastFacture_RU()\n{", "public", "", "FactureExternalId_RU", "lastFacture_RU", "")]
        public void Parses(string source, string access, string modifiers, string returnType, string name, string parameters)
        {
            var signature = MethodSignature.Parse(source);

            Assert.AreEqual(access, signature.Access);
            Assert.AreEqual(modifiers, string.Join(" ", signature.Modifiers));
            Assert.AreEqual(returnType, signature.ReturnType);
            Assert.AreEqual(name, signature.Name);
            Assert.AreEqual(parameters, signature.Parameters);
        }

        [TestMethod]
        public void Constructor_WithoutReturnType_AndNonDeclarations()
        {
            var ctor = MethodSignature.Parse("protected new()\n{");
            Assert.AreEqual("protected", ctor.Access);
            Assert.IsNull(ctor.ReturnType);
            Assert.AreEqual("new", ctor.Name);
            Assert.IsNull(MethodSignature.Parse(""));
            Assert.IsNull(MethodSignature.Parse("/// only a comment"));
        }

        [TestMethod]
        public void DeclarationHeader_SkipsAttributesAndBody()
        {
            Assert.AreEqual("public class CustTable extends FormRun implements ILog",
                MethodSignature.DeclarationHeader("[Form]\npublic class CustTable extends FormRun\n    implements ILog\n{\n    str x;\n}"));
            Assert.AreEqual("public class A extends B", MethodSignature.DeclarationHeader("/// <summary>A</summary>\npublic class A extends B {"));
            Assert.AreEqual("public class SalesTable extends FormRun",
                MethodSignature.DeclarationHeader("using Microsoft.Dynamics.Commerce.Headquarters.Instrumentation;\n\n[Form]\npublic class SalesTable extends FormRun\n{"));
        }
    }

    [TestClass]
    public class ElementSourceReaderTests
    {
        private string folder;

        [TestInitialize]
        public void CreateFolder()
        {
            folder = Path.Combine(Path.GetTempPath(), "XoraTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
        }

        [TestCleanup]
        public void DeleteFolder() => Directory.Delete(folder, true);

        [TestMethod]
        public void Class_ReadsDeclarationAndMethods()
        {
            var file = Write("AxClass_A.xml",
                "<AxClass xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><Name>A</Name><SourceCode>" +
                "<Declaration><![CDATA[public class A extends B\n{\n}]]></Declaration>" +
                "<Methods>" +
                "<Method><Name>run</Name><Source><![CDATA[public void run()\n{\n    this.go();\n}]]></Source></Method>" +
                "<Method><Name>go</Name><Source><![CDATA[void go() { }]]></Source></Method>" +
                "</Methods></SourceCode></AxClass>");

            var source = AxSourceReader.ReadElementSource(file, "/Classes/A");

            StringAssert.StartsWith(source.Declaration, "public class A extends B");
            CollectionAssert.AreEqual(new[] { "/Classes/A/Methods/run", "/Classes/A/Methods/go" }, source.Methods.Select(m => m.Path).ToArray());
            StringAssert.Contains(source.Methods[0].Source, "this.go();");
            Assert.AreEqual(file, source.File);
        }

        [TestMethod]
        public void Form_ReadsNestedMembersWithXRefPaths()
        {
            var file = Write("AxForm_F.xml",
                "<AxForm><Name>F</Name><SourceCode>" +
                "<Methods>" +
                "<Method><Name>classDeclaration</Name><Source><![CDATA[public class FormRun extends ObjectRun\n{\n}]]></Source></Method>" +
                "<Method><Name>init</Name><Source><![CDATA[public void init() { super(); }]]></Source></Method>" +
                "</Methods>" +
                "<DataSources><DataSource><Name>CustTable</Name>" +
                "<Methods><Method><Name>active</Name><Source><![CDATA[int active() { return super(); }]]></Source></Method></Methods>" +
                "<Fields><Field><DataField>AccountNum</DataField><Methods><Method><Name>modified</Name><Source><![CDATA[void modified() { }]]></Source></Method></Methods></Field></Fields>" +
                "</DataSource></DataSources>" +
                "<DataControls><Control><Name>OkButton</Name><Type>Button</Type>" +
                "<Methods><Method><Name>clicked</Name><Source><![CDATA[void clicked() { }]]></Source></Method></Methods>" +
                "</Control></DataControls>" +
                "</SourceCode></AxForm>");

            var source = AxSourceReader.ReadElementSource(file, "/Forms/F");

            StringAssert.StartsWith(source.Declaration, "public class FormRun", "a form's classDeclaration is its declaration, not a method");
            CollectionAssert.AreEqual(new[]
            {
                "/Forms/F/Methods/init",
                "/Forms/F/DataSources/CustTable/Methods/active",
                "/Forms/F/DataSources/CustTable/DataFields/AccountNum/Methods/modified",
                "/Forms/F/Controls/OkButton/Methods/clicked",
            }, source.Methods.Select(m => m.Path).ToArray());
        }

        [TestMethod]
        public void Provider_ReturnsNullForUnknownElementsAndCachesFiles()
        {
            var package = Path.Combine(folder, "Pkg");
            var model = Path.Combine(package, "Pkg");
            Directory.CreateDirectory(Path.Combine(package, "Descriptor"));
            Directory.CreateDirectory(Path.Combine(model, "AxClass"));
            File.WriteAllText(Path.Combine(package, "Descriptor", "Pkg.xml"),
                "<AxModelInfo><Name>Pkg</Name><DisplayName>Pkg</DisplayName><Publisher>Contoso</Publisher><ModuleReferences /></AxModelInfo>");
            File.WriteAllText(Path.Combine(model, "AxClass", "A.xml"),
                "<AxClass><Name>A</Name><SourceCode><Declaration>class A {}</Declaration><Methods><Method><Name>m</Name><Source>void m() {}</Source></Method></Methods></SourceCode></AxClass>");
            var provider = new MetadataSourceProvider(new ElementFileLocator(ModelCatalog.Load(new[] { folder })));

            var first = provider.GetElementSource(ElementPath.Parse("/Classes/A/Methods/m"), "Pkg");
            var second = provider.GetElementSource(ElementPath.Parse("/Classes/A"), "Pkg");

            Assert.IsNotNull(first, "the element file is found through the model catalog");
            Assert.AreSame(first, second, "an unchanged file is parsed once");
            Assert.AreEqual("/Classes/A/Methods/m", first.Methods.Single().Path);
            Assert.IsNull(provider.GetElementSource(ElementPath.Parse("/Classes/Missing"), "Pkg"));
            Assert.IsNull(provider.GetElementSource(ElementPath.Parse("/Edts/AccountNum"), "Pkg"), "kinds without code have no source");
        }

        private string Write(string name, string xml)
        {
            var file = Path.Combine(folder, name);
            File.WriteAllText(file, xml);
            return file;
        }
    }

    [TestClass]
    public class StructureMapServiceTests
    {
        private const string Run = "/Classes/SalesFormLetter/Methods/run";

        private static StructureMapService Service(FakeXRefSource xref, FakeMethodSources sources) =>
            new StructureMapService(xref, new FakeClassifier(), sources);

        private static FakeMethodSources SalesFormLetterSource() => new FakeMethodSources()
            .Element("/Classes/SalesFormLetter", "public class SalesFormLetter extends FormLetter\n{\n}",
                ("run", "public void run()\n{\n    this.init();\n    this.validate();\n    TaxCalc::calc();\n    this.post();\n    this.print();\n}"),
                ("init", "void init()\n{\n    this.setup();\n}"),
                ("allowDuplicate", "boolean allowDuplicate()\n{\n    return false;\n}"),
                ("validate", "boolean validate()\n{\n    return this.check();\n}"),
                ("Zeta", "void Zeta()\n{\n}"))
            .Element("/Classes/TaxCalc", null, ("calc", "static void calc()\n{\n    info('x');\n}"));

        [TestMethod]
        public async Task Element_ListsAllMethodsAlphabeticallyWithCodeAndCallCounts()
        {
            var xref = new FakeXRefSource()
                .Ref(Run, "/Classes/SalesFormLetter/Methods/init", line: 3)
                .Ref(Run, "/Classes/SalesFormLetter/Methods/validate", line: 4)
                .Ref("/Classes/SalesFormLetter/Methods/init", "/Classes/SalesFormLetter/Methods/setup", line: 3);
            xref.Name("/Classes/SalesFormLetter");

            var map = await Service(xref, SalesFormLetterSource()).BuildAsync("/Classes/SalesFormLetter", new StructureMapOptions(), CancellationToken.None);

            Assert.AreEqual("/Classes/SalesFormLetter", map.FocusId);
            Assert.IsNull(map.SelectedId);
            Assert.AreEqual("element", map.Root.Kind);
            Assert.AreEqual("public class SalesFormLetter extends FormLetter", map.Root.Code[0], "the root card holds the declaration");
            Assert.AreEqual("public class SalesFormLetter extends FormLetter", map.Root.Header);
            CollectionAssert.AreEqual(new[] { "allowDuplicate", "init", "run", "validate", "Zeta" }, map.Root.Children.Select(m => m.Label).ToArray(), "A–Z, ignoring case");
            var run = map.Root.Children.Single(m => m.Label == "run");
            Assert.AreEqual(8, run.Code.Count, "the whole method is sent for expanding in place");
            Assert.AreEqual(8, run.CodeLines);
            Assert.AreEqual("public", run.Signature.Access);
            Assert.AreEqual("void", run.Signature.ReturnType);
            Assert.AreEqual("run", run.Signature.Name);
            var allowDuplicate = map.Root.Children.Single(m => m.Label == "allowDuplicate").Signature;
            Assert.IsNull(allowDuplicate.Access, "no access modifier written");
            Assert.AreEqual("boolean", allowDuplicate.ReturnType);
            Assert.AreEqual(2, run.Calls);
            Assert.IsNull(run.Children, "calls load only when the method is expanded");
            Assert.AreEqual(1, map.Root.Children.Single(m => m.Label == "init").Calls);
            Assert.AreEqual(0, map.Root.Children.Single(m => m.Label == "allowDuplicate").Calls, "no cross-reference row and no call in the code: no calls");
            Assert.AreEqual(0, map.Root.Children.Single(m => m.Label == "validate").Calls, "recorded (as a call target) without calls of its own");
            Assert.AreEqual(5, map.Counters["methods"]);
        }

        [TestMethod]
        public async Task Element_MethodWithCallsButNoXRefRow_IsUnknown()
        {
            var xref = new FakeXRefSource();
            var sources = new FakeMethodSources().Element("/Classes/New", null, ("build", "void build()\n{\n    this.helper();\n}"), ("empty", "void empty()\n{\n}"));

            var map = await Service(xref, sources).BuildAsync("/Classes/New", null, CancellationToken.None);

            var build = map.Root.Children.Single(m => m.Label == "build");
            Assert.AreEqual(-1, build.Calls, "code calls something but the method was never built with cross-references");
            StringAssert.Contains(build.Note, "cross-reference");
            Assert.AreEqual(0, map.Root.Children.Single(m => m.Label == "empty").Calls);
        }

        [TestMethod]
        public async Task Method_OpensItsElementWithTheMethodExpandedInSourceOrder()
        {
            var xref = new FakeXRefSource()
                .Ref(Run, "/Classes/SalesFormLetter/Methods/validate", line: 4)
                .Ref(Run, "/Classes/SalesFormLetter/Methods/init", line: 3)
                .Ref(Run, "/Classes/TaxCalc/Methods/calc", line: 5)
                .Ref(Run, "/Classes/SalesFormLetter/Methods/init", line: 9)
                .Ref(Run, "/Classes/Args/Methods/record", line: 6)
                .Ref(Run, "/Labels/@SYS1", line: 2)
                .Ref("/Classes/TaxCalc/Methods/calc", "/Classes/Global/Methods/info", line: 3);

            var map = await Service(xref, SalesFormLetterSource()).BuildAsync(Run, new StructureMapOptions(), CancellationToken.None);

            Assert.AreEqual(Run, map.SelectedId);
            Assert.AreEqual("/Classes/SalesFormLetter", map.FocusId);
            var run = map.Root.Children.Single(m => m.Id == Run);
            CollectionAssert.AreEqual(
                new[] { "/Classes/SalesFormLetter/Methods/init", "/Classes/SalesFormLetter/Methods/validate", "/Classes/TaxCalc/Methods/calc", "/Classes/Args/Methods/record" },
                run.Children.Select(c => c.Id).ToArray(),
                "ordered by first call site; labels and other non-methods are excluded");
            var init = run.Children[0];
            Assert.AreEqual(3, init.Line);
            Assert.AreEqual(2, init.References);
            Assert.AreEqual(4, init.Code.Count, "calls carry their whole code too");
            Assert.AreEqual("void", init.Signature.ReturnType);
            var calc = run.Children.Single(c => c.Label == "calc");
            Assert.AreEqual("TaxCalc", calc.Owner);
            Assert.AreEqual("static void calc()", calc.Code[0], "code of methods on other classes comes from their element");
            Assert.AreEqual(1, calc.Calls);
            var kernel = run.Children.Single(c => c.Label == "record");
            Assert.IsFalse(kernel.HasSource);
            StringAssert.Contains(kernel.Note, "No X++ source");
            Assert.AreEqual(4, run.ChildrenTotal);
        }

        [TestMethod]
        public async Task LongMethod_IsCutAtMaxCodeLines()
        {
            var body = "public void long()\n{\n" + string.Join("\n", Enumerable.Range(1, 40).Select(i => $"    this.step{i}();")) + "\n}";
            var sources = new FakeMethodSources().Element("/Classes/Big", null, ("long", body));

            var map = await Service(new FakeXRefSource(), sources).BuildAsync("/Classes/Big", new StructureMapOptions { MaxCodeLines = 20 }, CancellationToken.None);

            var method = map.Root.Children.Single();
            Assert.AreEqual(20, method.Code.Count);
            Assert.AreEqual(43, method.CodeLines);
        }

        [TestMethod]
        public async Task Expand_AppliesTheLimit_InSourceOrder()
        {
            var xref = new FakeXRefSource();
            for (var i = 0; i < 12; i++)
            {
                xref.Ref(Run, $"/Classes/C{i:00}/Methods/m", line: 100 - i);
            }

            var node = await Service(xref, new FakeMethodSources()).ExpandAsync(Run, new StructureMapOptions { MaxCalls = 10 }, CancellationToken.None);

            Assert.AreEqual(10, node.Children.Count);
            Assert.AreEqual(12, node.ChildrenTotal);
            Assert.AreEqual("/Classes/C11/Methods/m", node.Children[0].Id, "lowest line first");
        }

        [TestMethod]
        public async Task TestModelClass_ShowsCallsBetweenItsOwnMethods()
        {
            // A test class (model name contains "Test") whose methods call each other: these calls must not be hidden.
            const string Cut = "/Classes/I4CTLengthItemSalesOrderTestBase/Methods/reserveAndCutLengths";
            const string Reserve = "/Classes/I4CTLengthItemSalesOrderTestBase/Methods/reserveLengths";
            const string CutLengths = "/Classes/I4CTLengthItemSalesOrderTestBase/Methods/cutLengths";
            var xref = new FakeXRefSource();
            foreach (var path in new[] { Cut, Reserve, CutLengths })
            {
                xref.Name(path, "I4CTestSuite");
            }

            xref.Ref(Cut, Reserve, line: 9, sourceModule: "I4CTestSuite")
                .Ref(Cut, CutLengths, line: 10, sourceModule: "I4CTestSuite")
                .Ref(Reserve, "/Classes/List/Methods/getEnumerator", line: 20, sourceModule: "I4CTestSuite");
            var sources = new FakeMethodSources().Element("/Classes/I4CTLengthItemSalesOrderTestBase", null,
                ("reserveAndCutLengths", "protected void reserveAndCutLengths()\n{\n    this.reserveLengths();\n    this.cutLengths();\n}"),
                ("reserveLengths", "protected void reserveLengths()\n{\n    list.getEnumerator();\n}"),
                ("cutLengths", "protected void cutLengths()\n{\n}"));

            var map = await Service(xref, sources).BuildAsync("/Classes/I4CTLengthItemSalesOrderTestBase", null, CancellationToken.None);
            var node = await Service(xref, sources).ExpandAsync(Cut, null, CancellationToken.None);

            Assert.AreEqual(2, map.Root.Children.Single(m => m.Id == Cut).Calls, "calls into the same test model are counted");
            CollectionAssert.AreEqual(new[] { Reserve, CutLengths }, node.Children.Select(c => c.Id).ToArray());
            Assert.IsFalse(map.Notices.Any(n => n.Text.Contains("test models")), "no test-model notice in Structure Map");
        }

        [TestMethod]
        public async Task CallToInterfaceOrAbstractMethod_ListsPossibleImplementationsAfterIt()
        {
            const string Caller = "/Classes/Saver/Methods/save";
            var xref = new FakeXRefSource()
                .Ref(Caller, "/Classes/SysPackable/Methods/pack", line: 5)
                .Ref(Caller, "/Classes/Shape/Methods/area", line: 7)
                .Ref(Caller, "/Classes/Helper/Methods/log", line: 9)
                .Ref("/Classes/OrderContract/Methods/pack", "/Classes/SysPackable/Methods/pack", ReferenceKind.MethodOverride, sourceModule: "Contoso")
                .Ref("/Forms/OrderForm/Methods/pack", "/Classes/SysPackable/Methods/pack", ReferenceKind.MethodOverride)
                .Ref("/Classes/Circle/Methods/area", "/Classes/Shape/Methods/area", ReferenceKind.MethodOverride)
                .Ref("/Classes/LogV2/Methods/log", "/Classes/Helper/Methods/log", ReferenceKind.MethodOverride)
                .Ref("/Classes/OrderContract/Methods/pack", "/Classes/Global/Methods/con2Str", line: 3, sourceModule: "Contoso");
            var sources = new FakeMethodSources()
                .Element("/Classes/SysPackable", "public interface SysPackable\n{\n}", ("pack", "public container pack()\n{\n}"))
                .Element("/Classes/Shape", "abstract class Shape\n{\n}", ("area", "public abstract real area()\n{\n}"))
                .Element("/Classes/Helper", "class Helper\n{\n}", ("log", "public void log()\n{\n    info('x');\n}"))
                .Element("/Classes/OrderContract", "class OrderContract implements SysPackable\n{\n}", ("pack", "public container pack()\n{\n    return con2Str(x);\n}"));

            var node = await Service(xref, sources).ExpandAsync(Caller, null, CancellationToken.None);

            CollectionAssert.AreEqual(
                new[] { "/Classes/SysPackable/Methods/pack", "/Classes/OrderContract/Methods/pack", "/Forms/OrderForm/Methods/pack", "/Classes/Shape/Methods/area", "/Classes/Circle/Methods/area", "/Classes/Helper/Methods/log" },
                node.Children.Select(c => c.Id).ToArray(),
                "implementations follow their interface/abstract call (custom code first); a concrete method's overrides are not listed");
            var implementation = node.Children[1];
            Assert.AreEqual("/Classes/SysPackable/Methods/pack", implementation.ImplementsId);
            Assert.AreEqual(5, implementation.Line);
            Assert.AreEqual(1, implementation.Calls, "implementations show their own calls");
            Assert.IsTrue(implementation.HasSource);
            StringAssert.Contains(implementation.Note, "Possible implementation");
            StringAssert.Contains(node.Children[0].Note, "2 implementations");
            Assert.AreEqual("/Classes/Shape/Methods/area", node.Children[4].ImplementsId);
            Assert.AreEqual(3, node.ChildrenTotal, "the call count is still the recorded calls");
        }

        [TestMethod]
        public async Task Path_FromImpact_ExpandsEveryStepDownToTheTarget()
        {
            // importLength → doImport → Base.doImportData ⇒ (dispatch) Quote.doImportData → Helper.insert ⇒ (CoC) Helper_Extension.insert → Line.sync
            var xref = new FakeXRefSource()
                .Ref("/Classes/Importer/Methods/importLength", "/Classes/Importer/Methods/doImport", line: 129)
                .Ref("/Classes/Importer/Methods/importLength", "/Classes/Log/Methods/write", line: 130)
                .Ref("/Classes/Importer/Methods/doImport", "/Classes/Importer/Methods/doImportData", line: 73)
                .Ref("/Classes/QuoteImporter/Methods/doImportData", "/Classes/Importer/Methods/doImportData", ReferenceKind.MethodOverride)
                .Ref("/Classes/QuoteImporter/Methods/doImportData", "/Classes/Helper/Methods/insert", line: 18)
                .Ref("/Classes/Helper_Extension/Methods/insert", "/Tables/Line/Methods/sync", line: 46);
            var sources = new FakeMethodSources()
                .Element("/Classes/Importer", "class Importer\n{\n}",
                    ("importLength", "void importLength()\n{\n    this.doImport();\n}"),
                    ("doImport", "void doImport()\n{\n    this.doImportData();\n}"),
                    ("doImportData", "void doImportData()\n{\n}"))
                .Element("/Classes/QuoteImporter", "class QuoteImporter extends Importer\n{\n}", ("doImportData", "void doImportData()\n{\n    Helper::insert();\n}"))
                .Element("/Classes/Helper_Extension", "[ExtensionOf(classStr(Helper))]\nfinal class Helper_Extension\n{\n}", ("insert", "void insert()\n{\n    next insert();\n    Line::sync();\n}"));
            var ids = new[]
            {
                "/Classes/Importer/Methods/importLength", "/Classes/Importer/Methods/doImport", "/Classes/Importer/Methods/doImportData",
                "/Classes/QuoteImporter/Methods/doImportData", "/Classes/Helper/Methods/insert", "/Classes/Helper_Extension/Methods/insert", "/Tables/Line/Methods/sync",
            };
            var links = new[] { "calls", "calls", "dispatch", "calls", "wrapped by", "calls" };

            var map = await Service(xref, sources).BuildPathAsync(ids, links, null, CancellationToken.None);

            CollectionAssert.AreEqual(ids, map.PathIds.ToArray(), "every step was found or inserted");
            Assert.AreEqual("/Classes/Importer", map.FocusId);
            Assert.AreEqual(2, map.Root.Children.Single(c => c.Id == ids[0]).Children.Count, "the first method shows all of its calls");
            var path = new List<StructureNode> { map.Root.Children.Single(c => c.Id == ids[0]) };
            for (var k = 1; k < ids.Length; k++)
            {
                path.Add(path[k - 1].Children.Single(c => c.Id == ids[k]));
            }

            Assert.AreEqual(73, path[2].Line, "recorded calls keep their call line");
            Assert.AreEqual("implements", path[3].PathLink, "an implementation is inserted under the base method it is called through");
            Assert.AreEqual(ids[2], path[3].ImplementsId);
            StringAssert.Contains(path[3].Note, "base-class or interface call");
            Assert.AreEqual("wraps", path[5].PathLink, "a CoC wrapper is inserted under the method it wraps");
            Assert.IsNull(path[6].PathLink, "the target is a recorded call of the wrapper");
            Assert.AreEqual(46, path[6].Line);
            Assert.IsNull(path[6].Children, "the last card is not expanded");
        }

        [TestMethod]
        public async Task Expand_MethodNotInXRef_ExplainsWhy()
        {
            var node = await Service(new FakeXRefSource(), new FakeMethodSources()).ExpandAsync("/Classes/New/Methods/build", null, CancellationToken.None);

            Assert.AreEqual(0, node.Children.Count);
            Assert.AreEqual(-1, node.Calls);
            StringAssert.Contains(node.Note, "cross-reference");
        }

        [TestMethod]
        public async Task MissingSourceFile_ListsMethodsFromXRefWithANotice()
        {
            var xref = new FakeXRefSource().Ref("/Classes/Gone/Methods/b", "/Classes/X/Methods/y").Ref("/Classes/Gone/Methods/a", "/Classes/X/Methods/y");

            var map = await Service(xref, new FakeMethodSources()).BuildAsync("/Classes/Gone", null, CancellationToken.None);

            CollectionAssert.AreEqual(new[] { "a", "b" }, map.Root.Children.Select(m => m.Label).ToArray());
            Assert.IsTrue(map.Root.Children.All(m => !m.HasSource && m.Calls == 1));
            Assert.IsTrue(map.Notices.Any(n => n.Level == NoticeLevel.Warning && n.Text.Contains("source file")));
        }

        [TestMethod]
        public async Task Form_ListsRootMethodsBeforeNestedMembers()
        {
            var sources = new FakeMethodSources().Element("/Forms/F", null,
                ("/Forms/F/Controls/Ok/Methods/clicked", "void clicked() { }"),
                ("init", "void init() { }"),
                ("/Forms/F/DataSources/Cust/Methods/active", "int active() { return 1; }"),
                ("close", "void close() { }"));

            var map = await Service(new FakeXRefSource(), sources).BuildAsync("/Forms/F/Controls/Ok/Methods/clicked", null, CancellationToken.None);

            CollectionAssert.AreEqual(new[] { "close", "init", "active", "clicked" }, map.Root.Children.Select(m => m.Label).ToArray());
            Assert.AreEqual("F › Ok", map.Root.Children.Last().Owner);
            Assert.AreEqual("/Forms/F/Controls/Ok/Methods/clicked", map.SelectedId);
            Assert.IsNotNull(map.Root.Children.Last().Children, "the selected nested method is expanded");
        }
    }

    /// <summary>In-memory element sources keyed by element root path.</summary>
    internal sealed class FakeMethodSources : IMethodSourceProvider
    {
        private readonly Dictionary<string, ElementSource> elements = new Dictionary<string, ElementSource>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Adds an element; a method given as a full path is a nested member, otherwise a root method.</summary>
        public FakeMethodSources Element(string elementPath, string declaration, params (string name, string source)[] methods)
        {
            elements[elementPath] = new ElementSource
            {
                Declaration = declaration,
                Methods = methods.Select(m => new MethodSource
                {
                    Path = m.name.StartsWith("/", StringComparison.Ordinal) ? m.name : elementPath + "/Methods/" + m.name,
                    Name = m.name.Substring(m.name.LastIndexOf('/') + 1),
                    Source = m.source,
                }).ToList(),
            };
            return this;
        }

        public ElementSource GetElementSource(ElementPath path, string module) =>
            elements.TryGetValue(path.ElementRootPath, out var source) ? source : null;
    }
}
