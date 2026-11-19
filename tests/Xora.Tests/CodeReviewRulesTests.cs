using System;
using System.Linq;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Analysis.Performance;
using Xora.Core;

namespace Xora.Tests
{
    /// <summary>Performance Lens rules on writes, transactions and single-record fetches.</summary>
    [TestClass]
    public class WriteAndFetchRulesTests
    {
        internal static MetadataFixture Build()
        {
            var f = new MetadataFixture();
            f.Descriptor("FixtureApp", "FixtureApp");
            f.Table("FixtureApp", "FixtureApp", "MyOrderTable", new[] { "OrderId", "CustAccount", "Status" }, new[] { ("OrderIdx", new[] { "OrderId" }) },
                new[] { ("update", "public void update()\n{\n    super();\n}") });
            f.Table("FixtureApp", "FixtureApp", "MyLogTable", new[] { "OrderId", "Text" }, new[] { ("LogIdx", new[] { "OrderId" }) });
            f.Class("FixtureApp", "FixtureApp", "OrderProcessor", null,
                ("writeLoop", @"public void writeLoop()
{
    MyOrderTable header;
    MyLogTable log;
    while select forupdate header where header.Status == 1
    {
        header.Status = 2;
        header.update();
        log.OrderId = header.OrderId;
        log.insert();
    }
}"),
                ("setBased", @"public void setBased()
{
    MyOrderTable header;
    update_recordset header setting Status = 3 where header.Status == 2;
}"),
                ("setBasedSkipped", @"public void setBasedSkipped()
{
    MyOrderTable header;
    MyLogTable log;
    header.skipDataMethods(true);
    update_recordset header setting Status = 3 where header.Status == 2;
    delete_from log where log.OrderId == 'X';
}"),
                ("noFirstOnly", @"public MyStatus noFirstOnly(MyCustAccount _account)
{
    MyOrderTable header;
    select header where header.CustAccount == _account;
    return header.Status;
}"),
                ("quietSelects", @"public void quietSelects(MyOrderId _id)
{
    MyOrderTable header;
    MyOrderTable other;
    MyLogTable log;
    select header where header.OrderId == _id;
    select count(RecId) from log where log.OrderId == _id;
    select other where other.Status == 1;
    while (other)
    {
        next other;
    }
}"),
                ("readOnly", @"public MyStatus readOnly(MyOrderId _id)
{
    MyOrderTable header;
    select firstonly forupdate header where header.OrderId == _id;
    return header.Status;
}"),
                ("forUpdateUsed", @"public void forUpdateUsed(MyOrderId _id, MyOrderTable _param)
{
    MyOrderTable header;
    ttsbegin;
    select firstonly forupdate header where header.OrderId == _id;
    header.Status = 1;
    header.update();
    select firstonly forupdate _param where _param.OrderId == _id;
    ttscommit;
}"),
                ("askInside", @"public void askInside()
{
    MyOrderTable header;
    ttsbegin;
    select firstonly forupdate header where header.OrderId == 'A';
    if (Box::yesNo('Continue?', DialogButton::No) == DialogButton::Yes)
    {
        header.Status = 4;
        header.update();
    }
    ttscommit;
}"),
                ("askOutside", @"public void askOutside()
{
    MyOrderTable header;
    if (Box::yesNo('Continue?', DialogButton::No) == DialogButton::Yes)
    {
        ttsbegin;
        select firstonly forupdate header where header.OrderId == 'A';
        header.Status = 4;
        header.update();
        ttscommit;
    }
}"),
                ("forUpdateCustomWrite", @"public void forUpdateCustomWrite(MyOrderId _id)
{
    MyOrderTable header;
    while select forupdate header where header.OrderId == _id
    {
        header.markProcessed();
    }
}"));
            return f;
        }

        private static PerformanceScanResult Scan(MetadataFixture f) =>
            new PerformanceLensService().Scan(new PerformanceScanRequest { Package = "FixtureApp", Model = "FixtureApp" }, f.Repository(), null, CancellationToken.None);

        private static PerformanceFinding[] For(PerformanceScanResult r, string method, string rule) =>
            r.Findings.Where(x => x.Rule == rule && x.MethodId != null && x.MethodId.EndsWith("/Methods/" + method, StringComparison.OrdinalIgnoreCase)).ToArray();

        [TestMethod]
        public void WriteInLoop_GroupsPerBuffer_AndNamesTheOverride()
        {
            using (var f = Build())
            {
                var findings = For(Scan(f), "writeLoop", PerformanceRules.WriteInLoop);
                Assert.AreEqual(2, findings.Length, string.Join(" | ", findings.Select(x => x.Title)));
                var update = findings.Single(x => x.Title.StartsWith("MyOrderTable", StringComparison.Ordinal));
                StringAssert.Contains(update.Title, "row by row in the while select over header");
                Assert.AreEqual(FindingSeverity.High, update.Severity);
                Assert.AreEqual(PerformanceRules.CategoryWrites, update.Category);
                Assert.IsTrue(update.Evidence.Any(e => e.Contains("overrides update()")), "the overridden update() is named");
                StringAssert.Contains(update.NextStep, "update_recordset header");
                var insert = findings.Single(x => x.Title.StartsWith("MyLogTable", StringComparison.Ordinal));
                StringAssert.Contains(insert.NextStep, "RecordInsertList");
            }
        }

        [TestMethod]
        public void SetBasedDowngrade_OnlyWhenOverriddenAndNotSkipped()
        {
            using (var f = Build())
            {
                var r = Scan(f);
                var finding = For(r, "setBased", PerformanceRules.SetBasedDowngrade).Single();
                StringAssert.Contains(finding.Title, "update_recordset on MyOrderTable runs row by row");
                Assert.AreEqual(FindingConfidence.High, finding.Confidence);
                Assert.AreEqual(0, For(r, "setBasedSkipped", PerformanceRules.SetBasedDowngrade).Length, "skipDataMethods(true), and delete_from on a table without delete()");
            }
        }

        [TestMethod]
        public void MissingFirstOnly_NotForUniqueKeysAggregatesOrNext()
        {
            using (var f = Build())
            {
                var r = Scan(f);
                var finding = For(r, "noFirstOnly", PerformanceRules.MissingFirstOnly).Single();
                Assert.AreEqual(PerformanceRules.CategoryFetch, finding.Category);
                Assert.AreEqual(FindingSeverity.Low, finding.Severity);
                StringAssert.Contains(finding.NextStep, "select firstonly header");
                Assert.AreEqual(0, For(r, "quietSelects", PerformanceRules.MissingFirstOnly).Length,
                    string.Join(" | ", For(r, "quietSelects", PerformanceRules.MissingFirstOnly).Select(x => x.Evidence.Last())));
                Assert.AreEqual(0, For(r, "writeLoop", PerformanceRules.MissingFirstOnly).Length, "while select");
            }
        }

        [TestMethod]
        public void ForUpdateUnused_OnlyForLocalBuffersNeverWritten()
        {
            using (var f = Build())
            {
                var r = Scan(f);
                var finding = For(r, "readOnly", PerformanceRules.ForUpdateUnused).Single();
                StringAssert.Contains(finding.Title, "selected forupdate but never written");
                Assert.AreEqual(0, For(r, "forUpdateUsed", PerformanceRules.ForUpdateUnused).Length, "updated buffer and a parameter buffer");
                Assert.AreEqual(0, For(r, "forUpdateCustomWrite", PerformanceRules.ForUpdateUnused).Length, "a table method called on the buffer may write it");
                Assert.AreEqual(0, For(r, "askInside", PerformanceRules.ForUpdateUnused).Length);
            }
        }

        [TestMethod]
        public void DialogInTransaction_InsideOnly()
        {
            using (var f = Build())
            {
                var r = Scan(f);
                var finding = For(r, "askInside", PerformanceRules.DialogInTransaction).Single();
                StringAssert.Contains(finding.Title, "Box::yesNo()");
                Assert.AreEqual(FindingSeverity.High, finding.Severity);
                Assert.AreEqual(0, For(r, "askOutside", PerformanceRules.DialogInTransaction).Length);
            }
        }

        [TestMethod]
        public void UnusedOnlyScan_SkipsPerformanceRules_AndCollectsInventory()
        {
            using (var f = Build())
            {
                var r = new PerformanceLensService().Scan(
                    new PerformanceScanRequest { Package = "FixtureApp", Model = "FixtureApp", PerformanceRules = false, CollectInventory = true },
                    f.Repository(), null, CancellationToken.None);
                Assert.AreEqual(0, r.Findings.Count);
                Assert.IsFalse(r.PerformanceRulesRun);
                CollectionAssert.AreEquivalent(new[] { "/Classes/OrderProcessor", "/Tables/MyOrderTable", "/Tables/MyLogTable" }, r.CodeInventory.Select(e => e.Id).ToArray());
                Assert.AreEqual(1, r.CodeInventory.Single(e => e.Name == "MyOrderTable").Methods.Count);
            }
        }
    }

    [TestClass]
    public class UnusedCodeTests
    {
        private static MetadataFixture Build()
        {
            var f = new MetadataFixture();
            f.Descriptor("FixtureBase", "FixtureBase", publisher: "Microsoft Corporation");
            f.Descriptor("FixtureApp", "FixtureApp", modules: new[] { "FixtureBase" });
            f.Class("FixtureBase", "FixtureBase", "BaseJob", null,
                ("process", "public void process()\n{\n}"),
                ("canGoBatch", "public boolean canGoBatch()\n{\n    return false;\n}"));
            f.Class("FixtureBase", "FixtureBase", "IMyStrategy", "public interface IMyStrategy\n{\n}",
                ("apply", "public void apply()\n{\n}"));

            f.Class("FixtureApp", "FixtureApp", "UsedHelper", null,
                ("run", "public void run()\n{\n    info('run');\n}"),
                ("helper", "private void helper()\n{\n    this.chain();\n}"),
                ("chain", "public void chain()\n{\n    info('chain');\n}"),
                ("forTests", "public int forTests()\n{\n    return 1;\n}"),
                ("recursive", "public void recursive(int _n)\n{\n    if (_n > 0)\n    {\n        this.recursive(_n - 1);\n    }\n}"));
            f.Class("FixtureApp", "FixtureApp", "MyJob", "class MyJob extends BaseJob implements IMyStrategy\n{\n}",
                ("canGoBatch", "public boolean canGoBatch()\n{\n    return true;\n}"),
                ("apply", "public void apply()\n{\n}"),
                ("myOwn", "public void myOwn()\n{\n}"),
                ("recordedOverride", "public void recordedOverride()\n{\n}"),
                ("construct", "public static MyJob construct()\n{\n    return new MyJob();\n}"),
                ("main", "public static void main(Args _args)\n{\n    MyJob::construct().run();\n}"));
            f.Class("FixtureApp", "FixtureApp", "MyHandlers", null,
                ("onProcessed", "[PostHandlerFor(classStr(BaseJob), methodStr(BaseJob, process))]\npublic static void onProcessed(XppPrePostArgs _args)\n{\n}"));
            f.Class("FixtureApp", "FixtureApp", "MyContract", "[DataContractAttribute]\nclass MyContract\n{\n}",
                ("parmName", "[DataMemberAttribute]\npublic str parmName(str _name = name)\n{\n    name = _name;\n    return name;\n}"));
            f.Class("FixtureApp", "FixtureApp", "BaseJob_Extension", "[ExtensionOf(classStr(BaseJob))]\nfinal class BaseJob_Extension\n{\n}",
                ("process", "public void process()\n{\n    next process();\n}"),
                ("addedMethod", "public void addedMethod()\n{\n}"),
                ("addedUnused", "public void addedUnused()\n{\n}"));
            f.Class("FixtureApp", "FixtureApp", "MyForm_Extension", "[ExtensionOf(formStr(MyForm))]\nfinal class MyForm_Extension\n{\n}",
                ("init", "public void init()\n{\n    next init();\n}"));
            f.Class("FixtureApp", "FixtureApp", "OrphanClass", null,
                ("doWork", "public void doWork()\n{\n    this.more();\n}"),
                ("more", "private void more()\n{\n}"));
            f.Class("FixtureApp", "FixtureApp", "RegisteredEntity", null,
                ("construct", "public static RegisteredEntity construct()\n{\n    return new RegisteredEntity();\n}"),
                ("doIt", "public void doIt()\n{\n}"));
            f.Class("FixtureApp", "FixtureApp", "MyFeature", null,
                ("TypeNew", "private static void TypeNew()\n{\n}"),
                ("lateCalled", "public void lateCalled()\n{\n}"));
            f.Class("FixtureApp", "FixtureApp", "LateCaller", null,
                ("callIt", "public void callIt(Common _buffer)\n{\n    _buffer.lateCalled();\n}"));
            // Named only by metadata the cross-reference database does not record: a menu item and a service.
            f.Class("FixtureApp", "FixtureApp", "MenuOnlyClass", null,
                ("main", "public static void main(Args _args)\n{\n    MenuOnlyClass::construct().run();\n}"),
                ("construct", "public static MenuOnlyClass construct()\n{\n    return new MenuOnlyClass();\n}"),
                ("run", "public void run()\n{\n}"));
            f.Class("FixtureApp", "FixtureApp", "MyService", null,
                ("process", "public str process(str _request)\n{\n    return _request;\n}"),
                ("helperNobodyCalls", "public void helperNobodyCalls()\n{\n}"));
            f.Class("FixtureApp", "FixtureApp", "UrlRunner", null,
                ("main", "public static void main(Args _args)\n{\n}"));
            WriteMetadata(f, "AxMenuItemAction", "MenuOnlyClassItem", "<AxMenuItemAction xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\">\n\t<Name>MenuOnlyClassItem</Name>\n\t<Object>MenuOnlyClass</Object>\n\t<ObjectType>Class</ObjectType>\n</AxMenuItemAction>");
            WriteMetadata(f, "AxService", "MyServiceGroup", "<AxService xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\">\n\t<Name>MyServiceGroup</Name>\n\t<Class>MyService</Class>\n\t<ServiceOperations>\n\t\t<AxServiceOperation>\n\t\t\t<Name>process</Name>\n\t\t</AxServiceOperation>\n\t</ServiceOperations>\n</AxService>");
            f.Class("FixtureApp", "FixtureApp", "KernelChild", "class KernelChild extends FormRun\n{\n}",
                ("init", "public void init()\n{\n}"));
            f.Table("FixtureApp", "FixtureApp", "MyOrderTable", new[] { "OrderId" }, new[] { ("OrderIdx", new[] { "OrderId" }) },
                new[]
                {
                    ("insert", "public void insert()\n{\n    super();\n}"),
                    ("findByX", "public static MyOrderTable findByX(str _x)\n{\n    MyOrderTable t;\n    return t;\n}"),
                    ("displayName", "display str displayName()\n{\n    return '';\n}"),
                });
            return f;
        }

        private static void WriteMetadata(MetadataFixture f, string folder, string name, string xml)
        {
            var dir = System.IO.Path.Combine(f.Root, "FixtureApp", "FixtureApp", folder);
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, name + ".xml"), "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + xml);
        }

        [TestMethod]
        public void MenuItemsServicesAndMain_AreEntryPointsTheDatabaseDoesNotRecord()
        {
            using (var f = Build())
            {
                var r = Analyze(f, XRef());
                var classes = r.Findings.Where(x => x.Rule == PerformanceRules.UnusedClass).Select(x => x.ElementName).ToArray();
                CollectionAssert.DoesNotContain(classes, "MenuOnlyClass", "named by a menu item");
                CollectionAssert.DoesNotContain(classes, "MyService", "named by a service");
                var reported = Methods(r, PerformanceRules.UnusedMethod);
                CollectionAssert.DoesNotContain(reported, "MyService.process", "a service operation");
                CollectionAssert.DoesNotContain(reported, "MenuOnlyClass.construct", "static method of a class created by name");
                var helper = r.Findings.Single(x => x.MethodId == "/Classes/MyService/Methods/helperNobodyCalls");
                Assert.AreEqual(FindingConfidence.Medium, helper.Confidence);
                Assert.IsTrue(helper.Evidence.Any(e => e.Contains("service MyServiceGroup")), string.Join(" | ", helper.Evidence));
                Assert.AreEqual(1, r.Unused.ExcludedBy[UnusedCodeService.ReasonService]);
                var url = r.Findings.Single(x => x.Rule == PerformanceRules.UnusedClass && x.ElementName == "UrlRunner");
                Assert.AreEqual(FindingConfidence.Medium, url.Confidence);
                Assert.IsTrue(url.Evidence.Any(e => e.Contains("SysClassRunner")));
            }
        }

        private static FakeXRefSource XRef()
        {
            var x = new FakeXRefSource();
            x.Ref("/Classes/Caller/Methods/main", "/Classes/UsedHelper/Methods/run")
             .Ref("/Classes/Caller/Methods/main", "/Classes/UsedHelper")
             .Ref("/Classes/UsedHelper/Methods/helper", "/Classes/UsedHelper/Methods/chain", sourceModule: "FixtureApp")
             .Ref("/Classes/UsedHelper/Methods/recursive", "/Classes/UsedHelper/Methods/recursive", sourceModule: "FixtureApp")
             .Ref("/Classes/UsedHelperTest/Methods/testIt", "/Classes/UsedHelper/Methods/forTests", sourceModule: "FixtureAppTest")
             .Ref("/Classes/MyJob", "/Classes/BaseJob", ReferenceKind.ClassExtended, sourceModule: "FixtureApp")
             .Ref("/Classes/MyJob/Methods/recordedOverride", "/Classes/SomeBase/Methods/recordedOverride", ReferenceKind.MethodOverride, sourceModule: "FixtureApp")
             .Ref("/Classes/MyJob/Methods/main", "/Classes/MyJob/Methods/construct", sourceModule: "FixtureApp")
             .Ref("MenuItemAction/MyJob", "/Classes/MyJob")
             .Ref("/Classes/Caller/Methods/main", "/Classes/BaseJob/Methods/addedMethod")
             .Ref("/Classes/Caller/Methods/main", "/Tables/MyOrderTable")
             .Ref("/Tables/EntityMapping/Methods/initializeMappings", "/Classes/RegisteredEntity")
             .Ref("/Classes/Caller/Methods/main", "/Classes/MyFeature")
             .Ref("/Classes/Caller/Methods/main", "/Classes/LateCaller/Methods/callIt");
            return x;
        }

        private static PerformanceScanResult Analyze(MetadataFixture f, FakeXRefSource x)
        {
            var repository = f.Repository();
            var result = new PerformanceLensService().Scan(
                new PerformanceScanRequest { Package = "FixtureApp", Model = "FixtureApp", PerformanceRules = false, CollectInventory = true }, repository, null, CancellationToken.None);
            new UnusedCodeService(x, new FakeClassifier(), repository).AnalyzeAsync(result, null, CancellationToken.None).GetAwaiter().GetResult();
            return result;
        }

        private static string[] Methods(PerformanceScanResult r, string rule) =>
            r.Findings.Where(x => x.Rule == rule && x.MethodId != null).Select(x => ElementPath.Parse(x.MethodId).Display).OrderBy(s => s).ToArray();

        [TestMethod]
        public void UnreferencedMethods_AreReported_DirectAndThroughUnusedCallers()
        {
            using (var f = Build())
            {
                var r = Analyze(f, XRef());
                var unused = Methods(r, PerformanceRules.UnusedMethod);
                CollectionAssert.IsSubsetOf(new[] { "UsedHelper.helper", "UsedHelper.chain", "UsedHelper.recursive", "MyJob.myOwn", "MyOrderTable.findByX", "BaseJob_Extension.addedUnused" }, unused,
                    string.Join(", ", unused));
                var chain = r.Findings.Single(x => x.MethodId == "/Classes/UsedHelper/Methods/chain");
                StringAssert.Contains(chain.Title, "called only by unused code");
                Assert.AreEqual(FindingConfidence.Medium, chain.Confidence);
                var helper = r.Findings.Single(x => x.MethodId == "/Classes/UsedHelper/Methods/helper");
                Assert.AreEqual(FindingConfidence.High, helper.Confidence);
                StringAssert.Contains(helper.NextStep, "private");
                Assert.AreEqual(PerformanceRules.CategoryUnused, helper.Category);
            }
        }

        [TestMethod]
        public void FrameworkReachableMethods_AreExcludedAndCounted()
        {
            using (var f = Build())
            {
                var r = Analyze(f, XRef());
                var reported = Methods(r, PerformanceRules.UnusedMethod).Concat(Methods(r, PerformanceRules.TestOnlyMethod)).ToArray();
                foreach (var quiet in new[]
                         {
                             "UsedHelper.run", "MyJob.canGoBatch", "MyJob.apply", "MyJob.recordedOverride", "MyJob.construct", "MyJob.main",
                             "MyHandlers.onProcessed", "MyContract.parmName", "BaseJob_Extension.process", "BaseJob_Extension.addedMethod",
                             "MyForm_Extension.init", "KernelChild.init", "MyOrderTable.insert",
                         })
                {
                    CollectionAssert.DoesNotContain(reported, quiet, quiet + " must not be reported");
                }

                var by = r.Unused.ExcludedBy;
                Assert.AreEqual(1, by[UnusedCodeService.ReasonWrapper]);
                Assert.AreEqual(1, by[UnusedCodeService.ReasonOtherExtension]);
                Assert.AreEqual(1, by[UnusedCodeService.ReasonUnresolvedBase]);
                Assert.AreEqual(2, by[UnusedCodeService.ReasonAttribute]);
                Assert.AreEqual(3, by[UnusedCodeService.ReasonOverride], "canGoBatch and apply from metadata, recordedOverride from the database");
                Assert.AreEqual(5, by[UnusedCodeService.ReasonKernel], "main of MyJob, MenuOnlyClass and UrlRunner, MyOrderTable.insert and MyFeature.TypeNew (static constructor)");
                Assert.AreEqual(3, by[UnusedCodeService.ReasonRegistered], "construct of RegisteredEntity (mapping table), MyJob (menu item in the database) and MenuOnlyClass (menu item metadata)");
                CollectionAssert.DoesNotContain(reported, "MyFeature.TypeNew");
                CollectionAssert.DoesNotContain(reported, "RegisteredEntity.construct");
            }
        }

        [TestMethod]
        public void RegisteredClassesAndLateBoundCalls_LowerConfidenceWithEvidence()
        {
            using (var f = Build())
            {
                var r = Analyze(f, XRef());
                var doIt = r.Findings.Single(x => x.MethodId == "/Classes/RegisteredEntity/Methods/doIt");
                Assert.AreEqual(FindingConfidence.Medium, doIt.Confidence);
                Assert.IsTrue(doIt.Evidence.Any(e => e.Contains("referenced only by name (EntityMapping.initializeMappings)")), string.Join(" | ", doIt.Evidence));
                var late = r.Findings.Single(x => x.MethodId == "/Classes/MyFeature/Methods/lateCalled");
                Assert.AreEqual(FindingConfidence.Medium, late.Confidence);
                Assert.IsTrue(late.Evidence.Any(e => e.Contains("LateCaller.callIt") && e.Contains("late-bound")), string.Join(" | ", late.Evidence));
            }
        }

        [TestMethod]
        public void DisplayMethods_HaveMediumConfidence_TestOnlyMethodsAreSeparate()
        {
            using (var f = Build())
            {
                var r = Analyze(f, XRef());
                var display = r.Findings.Single(x => x.MethodId == "/Tables/MyOrderTable/Methods/displayName");
                Assert.AreEqual(FindingConfidence.Medium, display.Confidence);
                CollectionAssert.AreEqual(new[] { "UsedHelper.forTests" }, Methods(r, PerformanceRules.TestOnlyMethod));
            }
        }

        [TestMethod]
        public void ClassWithNoOutsideReference_IsOneClassFinding()
        {
            using (var f = Build())
            {
                var r = Analyze(f, XRef());
                var classes = r.Findings.Where(x => x.Rule == PerformanceRules.UnusedClass).Select(x => x.ElementName).ToArray();
                CollectionAssert.AreEquivalent(new[] { "OrphanClass", "KernelChild", "UrlRunner" }, classes, "MyHandlers, MyContract and extension classes are not reported; MyJob has a menu item");
                Assert.IsFalse(r.Findings.Any(x => x.ElementName == "OrphanClass" && x.Rule == PerformanceRules.UnusedMethod), "its methods are covered by the class finding");
                Assert.AreEqual(FindingConfidence.Medium, r.Findings.Single(x => x.Rule == PerformanceRules.UnusedClass && x.ElementName == "OrphanClass").Confidence, "not in the database at all");
                Assert.IsTrue(r.Findings.Single(x => x.ElementName == "KernelChild").Evidence.Any(e => e.Contains("extends or implements FormRun")));
            }
        }

        [TestMethod]
        public void NothingInXRef_IsAProblemNotAFlood()
        {
            using (var f = Build())
            {
                var r = Analyze(f, new FakeXRefSource());
                Assert.IsFalse(r.Unused.Available);
                StringAssert.Contains(r.Unused.Problem, "None of the classes and tables in scope are in the cross-reference database");
                Assert.AreEqual(0, r.Findings.Count);
            }
        }

        [TestMethod]
        public void DeclarationParser_ReadsBaseInterfacesAttributesAndExtensionOf()
        {
            var d = UnusedCodeService.ParseDeclaration("[ExtensionOf(tableStr(CustTable)), SysObsoleteAttribute('x')]\nfinal class CustTable_Extension extends A implements I1, I2\n{\n}");
            Assert.AreEqual("tableStr", d.ExtensionKind);
            Assert.AreEqual("CustTable", d.ExtensionTarget);
            Assert.AreEqual(1, d.Attributes);
            CollectionAssert.AreEqual(new[] { "A" }, d.Extends);
            CollectionAssert.AreEqual(new[] { "I1", "I2" }, d.Implements);
            Assert.IsTrue(UnusedCodeService.ParseDeclaration("public interface IX extends IY\n{\n}").IsInterface);
        }
    }
}
