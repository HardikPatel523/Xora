using System;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Analysis.Performance;
using Xora.Metadata;

namespace Xora.Tests
{
    [TestClass]
    public class XppQueryScannerTests
    {
        [TestMethod]
        public void Select_ParsesOptionsFieldListBufferPredicatesAndOrder()
        {
            var a = XppQueryScanner.Analyze(@"
public static MyShipmentTable findByExternalId(MyExternalId _id, boolean _forUpdate = false)
{
    MyShipmentTable shipment;
    select firstonly forupdate ShipmentId, Status from shipment
        order by ShipmentId desc
        where shipment.ExternalId == _id
           && shipment.Created >= _from
           && !shipment.Blocked;
    return shipment;
}");
            var s = a.Selects.Single();
            Assert.IsTrue(s.IsUnderstood, string.Join("; ", s.Unsupported));
            CollectionAssert.AreEquivalent(new[] { "firstonly", "forupdate" }, s.Options.ToArray());
            CollectionAssert.AreEqual(new[] { "ShipmentId", "Status" }, s.Root.FieldList);
            Assert.AreEqual("shipment", s.Root.Variable);
            Assert.AreEqual("MyShipmentTable", a.VariableTypes["shipment"]);
            Assert.AreEqual("MyExternalId", a.VariableTypes["_id"]);
            CollectionAssert.AreEqual(new[] { "ShipmentId" }, s.Root.OrderBy);
            var byField = s.Predicates.ToDictionary(p => p.Field);
            Assert.AreEqual(PredicateKind.Equal, byField["ExternalId"].Kind);
            Assert.AreEqual(PredicateKind.Range, byField["Created"].Kind);
            Assert.AreEqual(PredicateKind.Equal, byField["Blocked"].Kind);
            Assert.AreEqual("false", byField["Blocked"].ValueText);
            Assert.AreEqual(4, s.Line, "0-based line of the select keyword");
            Assert.IsNull(s.Loop);
        }

        [TestMethod]
        public void Select_JoinsAndMirroredOperators()
        {
            var a = XppQueryScanner.Analyze(@"
    SalesTable header; SalesLine line;
    while select header
        where _date <= header.ShippingDate
        join line
        where line.SalesId == header.SalesId
           && line.ItemId like 'A*'
    {
    }");
            var s = a.Selects.Single();
            Assert.IsTrue(s.IsWhileSelect);
            Assert.AreEqual(2, s.Tables.Count);
            Assert.AreEqual("join", s.Tables[1].Join);
            var shipping = s.PredicatesOn("header").Single(p => p.Field == "ShippingDate");
            Assert.AreEqual(">=", shipping.Operator, "_date <= header.ShippingDate is header.ShippingDate >= _date");
            var join = s.PredicatesOn("line").Single(p => p.Field == "SalesId");
            Assert.AreEqual("header", join.JoinVariable);
            Assert.AreEqual(PredicateKind.Range, s.PredicatesOn("line").Single(p => p.Field == "ItemId").Kind, "like without a leading wildcard is a range");
            Assert.AreEqual(1, a.Loops.Count);
        }

        [TestMethod]
        public void OrAndFunctionsAreReportedNotGuessed()
        {
            var a = XppQueryScanner.Analyze(@"
    CustTable c;
    select firstonly c where c.AccountNum == _a || c.Name == _n;
    select firstonly c where strLen(c.Name) > 3;
    select firstonly c where c.Name like '*x';");
            Assert.IsFalse(a.Selects[0].IsUnderstood);
            StringAssert.Contains(a.Selects[0].Unsupported[0], "||");
            Assert.IsFalse(a.Selects[1].IsUnderstood);
            Assert.IsTrue(a.Selects[2].IsUnderstood);
            Assert.AreEqual(PredicateKind.NotSargable, a.Selects[2].Predicates.Single().Kind, "leading wildcard");
        }

        [TestMethod]
        public void Loops_SelectInsideAndOutside_CommentsAndStringsIgnored()
        {
            var a = XppQueryScanner.Analyze(@"
    // while select fake { select x; }
    str s = ""while (true) { select"";
    CustTable c; CustTrans t; int i;
    select firstonly c where c.AccountNum == _a;
    for (i = 1; i <= 10; i++)
    {
        if (i > 2)
        {
            select firstonly t where t.AccountNum == c.AccountNum;
        }
    }
    while (i > 0)
        i--;
    select firstonly t where t.Voucher == _v;");
            Assert.AreEqual(3, a.Selects.Count);
            Assert.IsNull(a.Selects[0].Loop);
            Assert.AreEqual("for", a.Selects[1].Loop?.Kind);
            Assert.IsNull(a.Selects[2].Loop, "after the loops");
        }

        [TestMethod]
        public void BufferUsage_TracksFieldReadsAndEscapes()
        {
            var a = XppQueryScanner.Analyze(@"
    CustTable c; CustTable d;
    select firstonly c where c.AccountNum == _a;
    if (c)
    {
        info(c.Name);
        x = c.CustGroup;
    }
    select firstonly d where d.AccountNum == _a;
    this.process(d);");
            var c = a.UsageOf("c");
            Assert.IsFalse(c.Escapes);
            CollectionAssert.AreEquivalent(new[] { "RecId", "Name", "CustGroup" }, c.FieldsRead.ToArray());
            Assert.AreEqual(1, c.SelectCount);
            Assert.IsTrue(a.UsageOf("d").Escapes, "passed to a method");
        }
    }

    [TestClass]
    public class PerformanceLensTests
    {
        private static readonly string[] ShipmentFields =
        {
            "ShipmentId", "ExternalId", "WarehouseId", "CarrierCode", "Status", "ShipDate", "Weight", "Volume", "CustAccount", "Address",
            "Notes", "Priority", "Region",
        };

        /// <summary>Package FixtureApp (model FixtureApp) with tables, a view chain, forms and a class; FixtureExt extends the table.</summary>
        internal static MetadataFixture Build()
        {
            var f = new MetadataFixture();
            f.Descriptor("FixtureBase", "FixtureBase", publisher: "Microsoft Corporation");
            f.Descriptor("FixtureApp", "FixtureApp", modules: new[] { "FixtureBase" });
            f.Descriptor("FixtureExt", "FixtureExt", modules: new[] { "FixtureApp", "FixtureBase" });

            f.Table("FixtureApp", "FixtureApp", "MyShipmentTable", ShipmentFields,
                new[] { ("ShipmentIdx", new[] { "ShipmentId" }), ("WarehouseIdx", new[] { "WarehouseId", "ExternalId" }) },
                new[]
                {
                    ("find", @"public static MyShipmentTable find(MyShipmentId _shipmentId, boolean _forUpdate = false)
{
    MyShipmentTable shipment;
    if (_shipmentId)
    {
        shipment.selectForUpdate(_forUpdate);
        select firstonly shipment
            where shipment.ShipmentId == _shipmentId;
    }
    return shipment;
}"),
                    ("findByExternalId", @"public static MyShipmentTable findByExternalId(MyExternalId _externalId)
{
    MyShipmentTable shipment;
    select firstonly shipment where shipment.ExternalId == _externalId;
    return shipment;
}"),
                    ("findByCarrier", @"public static MyShipmentTable findByCarrier(MyCarrierCode _carrier)
{
    MyShipmentTable shipment;
    select firstonly shipment where shipment.CarrierCode == _carrier;
    return shipment;
}"),
                    ("findByTracking", @"public static MyShipmentTable findByTracking(MyTrackingNum _tracking)
{
    MyShipmentTable shipment;
    select firstonly shipment where shipment.TrackingNum == _tracking;
    return shipment;
}"),
                    ("findByUnknownField", @"public static MyShipmentTable findByUnknownField(str _value)
{
    MyShipmentTable shipment;
    select firstonly shipment where shipment.NoSuchField == _value;
    return shipment;
}"),
                    ("findEither", @"public static MyShipmentTable findEither(str _a, str _b)
{
    MyShipmentTable shipment;
    select firstonly shipment where shipment.CarrierCode == _a || shipment.Region == _b;
    return shipment;
}"),
                });
            f.TableExtension("FixtureExt", "FixtureExt", "MyShipmentTable", new[] { "TrackingNum" }, new[] { ("TrackingIdx", new[] { "TrackingNum" }) });
            f.Table("FixtureApp", "FixtureApp", "MyShipmentLine", new[] { "ShipmentId", "LineNum", "ItemId", "Qty" }, new[] { ("ShipmentLineIdx", new[] { "ShipmentId", "LineNum" }) });
            f.Table("FixtureApp", "FixtureApp", "MyCarrierTable", new[] { "CarrierCode", "Name" }, new[] { ("CarrierIdx", new[] { "CarrierCode" }) }, cacheLookup: "Found",
                methods: new[] { ("find", "public static MyCarrierTable find(MyCarrierCode _code)\n{\n    MyCarrierTable carrier;\n    select firstonly carrier where carrier.CarrierCode == _code;\n    return carrier;\n}") });
            f.Table("FixtureApp", "FixtureApp", "MyRegionTable", new[] { "Region", "Name" }, new[] { ("RegionIdx", new[] { "Region" }) });
            f.Table("FixtureApp", "FixtureApp", "MyWarehouseTable", new[] { "WarehouseId", "Name" }, new[] { ("WarehouseIdx", new[] { "WarehouseId" }) });

            // ShipmentOuterView nests ShipmentInnerView: 2 + 3 tables behind one form data source.
            f.View("FixtureApp", "FixtureApp", "ShipmentInnerView", ("MyShipmentTable", null), ("MyShipmentLine", "InnerJoin"));
            f.View("FixtureApp", "FixtureApp", "ShipmentOuterView", ("ShipmentInnerView", null), ("MyCarrierTable", "OuterJoin"), ("MyRegionTable", "OuterJoin"));

            f.Class("FixtureApp", "FixtureApp", "ShipmentProcessor", null,
                ("processLines", @"public void processLines(MyShipmentId _shipmentId)
{
    MyShipmentLine line;
    MyShipmentTable shipment;
    select firstonly shipment where shipment.ShipmentId == _shipmentId;
    while select line
        where line.ShipmentId == _shipmentId
    {
        select firstonly shipment
            where shipment.ShipmentId == line.ShipmentId;
        info(shipment.Status);
    }
}"),
                ("statusOf", @"public MyStatus statusOf(MyShipmentId _id)
{
    MyShipmentTable shipment;
    select firstonly shipment where shipment.ShipmentId == _id;
    return shipment.Status;
}"),
                ("unknownType", @"public void unknownType()
{
    UnknownBuffer x;
    select firstonly x where x.Foo == 1;
}"),
                ("twice", @"public void twice(MyCarrierCode _code)
{
    info(MyShipmentTable::find(_code).Status);
    info(MyShipmentTable::find(_code).Region);
}"));

            // A form with a nested view joined into its startup query.
            f.Form("FixtureApp", "FixtureApp", "ShipmentWorkspace", new[]
            {
                new MetadataFixture.FormDs { Name = "MyShipmentTable", Table = "MyShipmentTable" },
                new MetadataFixture.FormDs { Name = "Overview", Table = "ShipmentOuterView", JoinSource = "MyShipmentTable", LinkType = "InnerJoin" },
            });

            // A form with many tabs and grids but a simple query: counts alone must not produce a finding.
            f.Form("FixtureApp", "FixtureApp", "ShipmentTabs", new[]
            {
                new MetadataFixture.FormDs { Name = "MyShipmentTable", Table = "MyShipmentTable" },
                new MetadataFixture.FormDs { Name = "MyShipmentLine", Table = "MyShipmentLine", JoinSource = "MyShipmentTable", LinkType = "Passive" },
                new MetadataFixture.FormDs { Name = "MyCarrierTable", Table = "MyCarrierTable", JoinSource = "MyShipmentTable", LinkType = "Passive" },
            }, tabPages: 9);
            return f;
        }

        private static PerformanceScanResult Scan(MetadataFixture f, PerformanceScanRequest request = null)
        {
            request = request ?? new PerformanceScanRequest { Package = "FixtureApp", Model = "FixtureApp" };
            return new PerformanceLensService().Scan(request, f.Repository(), null, CancellationToken.None);
        }

        private static PerformanceFinding[] For(PerformanceScanResult r, string method) =>
            r.Findings.Where(x => x.MethodId != null && x.MethodId.EndsWith("/Methods/" + method, StringComparison.OrdinalIgnoreCase)).ToArray();

        [TestMethod]
        public void Index_CoveredLookup_HasNoFinding()
        {
            using (var f = Build())
            {
                var r = Scan(f);
                Assert.AreEqual(0, For(r, "find").Count(x => x.ElementName == "MyShipmentTable"), "ShipmentIdx leads with ShipmentId");
            }
        }

        [TestMethod]
        public void Index_MissingLeadingKey_NamesTheClosestIndexAndCandidateKey()
        {
            using (var f = Build())
            {
                var finding = For(Scan(f), "findByExternalId").Single();
                Assert.AreEqual(PerformanceRules.IndexLeadingKey, finding.Rule);
                Assert.AreEqual(FindingConfidence.High, finding.Confidence);
                StringAssert.Contains(finding.Title, "starts with WarehouseId");
                StringAssert.StartsWith(finding.ClosestIndexes[0], "WarehouseIdx (WarehouseId, ExternalId)");
                CollectionAssert.AreEqual(new[] { "ExternalId" }, finding.PredicateFields);
                Assert.AreEqual("ExternalId", finding.CandidateKey);
                StringAssert.Contains(finding.NextStep, "write cost");
                Assert.AreEqual("/Tables/MyShipmentTable/Methods/findByExternalId", finding.MethodId);
                Assert.AreEqual(5, finding.Line, "1-based line in the method's source block (it starts with an empty line)");
                Assert.AreEqual(3, finding.LineOffset, "lines below the declaration");
                Assert.AreEqual("unverified", finding.Checks.Single(c => c.Aspect == "Physical index presence").Status);
                Assert.AreEqual("unverified", finding.Checks.Single(c => c.Aspect == "Optimizer usage").Status);
                Assert.AreEqual("established", finding.Checks.Single(c => c.Aspect == "Declared index coverage").Status);
            }
        }

        [TestMethod]
        public void Index_UncoveredLookup_IsAnIndexGap()
        {
            using (var f = Build())
            {
                var finding = For(Scan(f), "findByCarrier").Single();
                Assert.AreEqual(PerformanceRules.IndexGap, finding.Rule);
                StringAssert.Contains(finding.Title, "no declared index contains CarrierCode");
                Assert.AreEqual(FindingSeverity.Medium, finding.Severity);
            }
        }

        [TestMethod]
        public void Index_CoveringTableExtensionIndex_HasNoFinding()
        {
            using (var f = Build())
            {
                var repository = f.Repository();
                var table = repository.GetTable("MyShipmentTable");
                Assert.AreEqual("MyShipmentTable.FixtureExt", table.Indexes.Single(i => i.Name == "TrackingIdx").Extension);
                Assert.AreEqual(0, For(Scan(f), "findByTracking").Length, "TrackingIdx from the extension covers TrackingNum");
            }
        }

        [TestMethod]
        public void Index_UnresolvedCases_AreGapsNotRecommendations()
        {
            using (var f = Build())
            {
                var r = Scan(f);
                Assert.AreEqual(0, For(r, "findByUnknownField").Length);
                Assert.AreEqual(0, For(r, "findEither").Length, "|| is not guessed");
                Assert.AreEqual(0, For(r, "unknownType").Length);
                Assert.IsTrue(r.Gaps.Any(g => g.Kind == "metadata" && g.MethodId.EndsWith("findByUnknownField") && g.Detail.Contains("NoSuchField")));
                Assert.IsTrue(r.Gaps.Any(g => g.Kind == "unsupported" && g.MethodId.EndsWith("findEither")));
                Assert.IsTrue(r.Gaps.Any(g => g.MethodId != null && g.MethodId.EndsWith("unknownType") && g.Detail.Contains("UnknownBuffer")));
                Assert.IsFalse(r.Findings.Any(x => x.Rule.StartsWith("index") && x.Confidence == FindingConfidence.High && x.PredicateFields.Contains("NoSuchField")));
            }
        }

        [TestMethod]
        public void Index_EvaluateDistinguishesEqualityAndRange()
        {
            var table = new TableInfo { Name = "T" };
            table.Indexes.Add(new TableIndexInfo { Name = "DateIdx", Fields = { "TransDate", "AccountNum" } });
            var predicates = new[]
            {
                new XppPredicate { Field = "AccountNum", Kind = PredicateKind.Equal },
                new XppPredicate { Field = "TransDate", Kind = PredicateKind.Range },
            };
            var result = IndexCoverage.Evaluate(table, predicates);
            Assert.AreEqual(CoverageStatus.Covered, result.Status);
            Assert.AreEqual(1, result.Best.LeadingFields, "a range on the first key ends the usable prefix");
            CollectionAssert.AreEqual(new[] { "AccountNum", "TransDate" }, result.CandidateKey, "equality first, then the range");
        }

        [TestMethod]
        public void SelectInsideLoop_IsReported_SelectOutsideIsNot()
        {
            using (var f = Build())
            {
                var loop = For(Scan(f), "processLines").Where(x => x.Rule == PerformanceRules.SelectInLoop).ToList();
                Assert.AreEqual(1, loop.Count, "only the select inside the while select body");
                Assert.AreEqual(10, loop[0].Line);
                StringAssert.Contains(loop[0].Title, "for each row of the while select over line");
                Assert.AreEqual(FindingSeverity.High, loop[0].Severity);
                Assert.AreEqual(FindingConfidence.High, loop[0].Confidence);
            }
        }

        [TestMethod]
        public void BroadFetch_And_RepeatedLookup()
        {
            using (var f = Build())
            {
                var r = Scan(f);
                var broad = For(r, "statusOf").Single(x => x.Rule == PerformanceRules.BroadFetch);
                StringAssert.Contains(broad.NextStep, "select firstonly Status from shipment");
                Assert.AreEqual(0, For(r, "find").Count(x => x.Rule == PerformanceRules.BroadFetch), "find returns the buffer");
                var repeated = For(r, "twice").Single(x => x.Rule == PerformanceRules.RepeatedLookup);
                StringAssert.Contains(repeated.Title, "2 times");
            }
        }

        [TestMethod]
        public void Form_NestedViewInStartupQuery_ShowsThePath()
        {
            using (var f = Build())
            {
                var r = Scan(f);
                var nested = r.Findings.Single(x => x.Rule == PerformanceRules.FormNestedView && x.ElementName == "ShipmentWorkspace");
                Assert.AreEqual(FindingConfidence.High, nested.Confidence);
                StringAssert.Contains(nested.Evidence[0], "ShipmentOuterView → ShipmentInnerView");
                var path = string.Join("\n", nested.Path);
                StringAssert.Contains(path, "data source Overview (InnerJoin to MyShipmentTable) → ShipmentOuterView");
                StringAssert.Contains(path, "from view ShipmentInnerView");
                StringAssert.Contains(path, "outer join MyCarrierTable");
                StringAssert.Contains(nested.Evidence[1], "at startup");
            }
        }

        [TestMethod]
        public void Form_TabsAndPassiveDataSourcesAlone_ProduceNoFinding()
        {
            using (var f = Build())
            {
                var r = Scan(f);
                Assert.AreEqual(0, r.Findings.Count(x => x.ElementName == "ShipmentTabs"), string.Join("; ", r.Findings.Where(x => x.ElementName == "ShipmentTabs").Select(x => x.Title)));
                var form = f.Repository().GetForm("ShipmentTabs");
                Assert.AreEqual(9, form.TabPages);
            }
        }

        [TestMethod]
        public void Form_DisplayMethodInGrid_QueryingPerRow()
        {
            using (var f = new MetadataFixture())
            {
                f.Descriptor("FixtureApp", "FixtureApp");
                f.Table("FixtureApp", "FixtureApp", "MyShipmentTable", ShipmentFields, new[] { ("ShipmentIdx", new[] { "ShipmentId" }) },
                    new[] { ("carrierName", "display Name carrierName()\n{\n    MyCarrierTable carrier;\n    select firstonly Name from carrier where carrier.CarrierCode == this.CarrierCode;\n    return carrier.Name;\n}") });
                f.Table("FixtureApp", "FixtureApp", "MyCarrierTable", new[] { "CarrierCode", "Name" }, new[] { ("CarrierIdx", new[] { "CarrierCode" }) });
                f.Form("FixtureApp", "FixtureApp", "ShipmentList", new[] { new MetadataFixture.FormDs { Name = "MyShipmentTable", Table = "MyShipmentTable" } },
                    gridMethods: new[] { ("Grid", "MyShipmentTable", "Grid_Carrier", "carrierName") });
                var r = Scan(f);
                var finding = r.Findings.Single(x => x.Rule == PerformanceRules.FormDisplayMethod);
                Assert.AreEqual("/Tables/MyShipmentTable/Methods/carrierName", finding.MethodId);
                Assert.AreEqual(FindingSeverity.Medium, finding.Severity);
                StringAssert.Contains(finding.Evidence[0], "evaluated for each visible row");
            }
        }

        [TestMethod]
        public void Scan_IsCancellable_AndCountsCoverage()
        {
            using (var f = Build())
            {
                var cts = new CancellationTokenSource();
                cts.Cancel();
                var cancelled = new PerformanceLensService().Scan(new PerformanceScanRequest { Package = "FixtureApp", Model = "FixtureApp" }, f.Repository(), null, cts.Token);
                Assert.IsTrue(cancelled.Cancelled);
                Assert.AreEqual(0, cancelled.FilesScanned);

                var r = Scan(f);
                Assert.IsFalse(r.Cancelled);
                Assert.AreEqual(10, r.FilesScanned, "5 tables + 2 views + 1 class + 2 forms; FixtureExt's table extension is another model");
                Assert.IsTrue(r.SelectsFound >= 10);
                Assert.IsTrue(r.SelectsAnalyzed < r.SelectsFound, "unresolved selects are not counted as analysed");
            }
        }

        [TestMethod]
        public void Payload_HasTheFieldsThePageReads()
        {
            using (var f = Build())
            {
                var r = Scan(f);
                var scope = new ScopeResolution { Package = "FixtureApp", Model = "FixtureApp", Source = "explicit" };
                var json = Xora.Visualization.BridgeProtocol.Serialize(Xora.Visualization.PerformancePayload.Scan(r, scope));
                Assert.IsTrue(PerformanceRules.IsPreview(PerformanceRules.FormStartupQueries) && PerformanceRules.IsPreview(PerformanceRules.FormUnconstrainedRoot) &&
                              PerformanceRules.IsPreview(PerformanceRules.FormRepeatedQuery));
                Assert.IsFalse(PerformanceRules.IsPreview(PerformanceRules.IndexGap) || PerformanceRules.IsPreview(PerformanceRules.SelectInLoop) || PerformanceRules.IsPreview(PerformanceRules.FormNestedView));
                foreach (var key in new[] { "\"type\":\"perfResult\"", "\"preview\":false", "\"scopeText\"", "\"findings\"", "\"gaps\"", "\"severity\":\"medium\"", "\"confidence\":\"high\"", "\"lineOffset\"", "\"checks\"", "\"category\":\"Index coverage\"" })
                {
                    StringAssert.Contains(json, key);
                }

                var models = Xora.Visualization.PerformancePayload.Models(f.Catalog());
                Assert.AreEqual("FixtureApp", models.First()["model"], "custom models first");
                Assert.AreEqual(false, models.Last()["custom"]);
            }
        }

        [TestMethod]
        public void Scope_ActiveProjectExplicitProjectOnlyAndUnresolved()
        {
            using (var f = Build())
            {
                var catalog = f.Catalog();
                var projectFile = f.Project(Path.Combine(f.Root, "_projects", "Shipments", "Shipments.rnrproj"), "FixtureApp", "AxClass\\ShipmentProcessor", "AxForm\\ShipmentTabs", "AxEnum\\MyStatus", "AxClass\\Missing");
                var project = D365ProjectFile.Load(projectFile);
                Assert.IsTrue(D365ProjectFile.IsD365Project(projectFile));
                Assert.AreEqual("FixtureApp", project.Model);
                Assert.AreEqual(4, project.Elements.Count);

                var active = PerformanceScope.Resolve(catalog, project, null, null, projectOnly: false);
                Assert.IsTrue(active.Resolved);
                Assert.AreEqual("active project", active.Source);
                Assert.AreEqual("FixtureApp", active.Package);

                var explicitScope = PerformanceScope.Resolve(catalog, project, null, "FixtureExt", projectOnly: false);
                Assert.AreEqual("explicit", explicitScope.Source);
                Assert.AreEqual("FixtureExt", explicitScope.Model);

                var projectOnly = PerformanceScope.Resolve(catalog, project, null, null, projectOnly: true);
                Assert.IsTrue(projectOnly.Resolved);
                var r = new PerformanceLensService().Scan(PerformanceScope.ToRequest(projectOnly, project), f.Repository(), null, CancellationToken.None);
                Assert.AreEqual(2, r.FilesScanned, "the class and the form; the enum has no code");
                Assert.IsTrue(r.Gaps.Any(g => g.Detail.Contains("Missing")), "listed but missing file is reported");
                Assert.IsFalse(r.Findings.Any(x => x.ElementName == "MyShipmentTable"), "tables outside the project are not reported");
                Assert.IsTrue(r.Findings.Any(x => x.ElementName == "ShipmentProcessor"));
                StringAssert.StartsWith(r.Scope, "Project Shipments");

                var mismatch = PerformanceScope.Resolve(catalog, project, null, "FixtureExt", projectOnly: true);
                Assert.IsFalse(mismatch.Resolved);
                StringAssert.Contains(mismatch.Problem, "project-only scope applies to the project's own model");

                var unknownModel = PerformanceScope.Resolve(catalog, D365ProjectFile.Load(f.Project(Path.Combine(f.Root, "_projects", "Other", "Other.rnrproj"), "NotInstalled")), null, null, false);
                Assert.IsFalse(unknownModel.Resolved);
                StringAssert.Contains(unknownModel.Problem, "not installed");

                var noModel = PerformanceScope.Resolve(catalog, D365ProjectFile.Load(f.Project(Path.Combine(f.Root, "_projects", "NoModel", "NoModel.rnrproj"), null)), null, null, false);
                StringAssert.Contains(noModel.Problem, "does not name a model");

                var none = PerformanceScope.Resolve(catalog, null, null, null, false);
                StringAssert.Contains(none.Problem, "Select a model");
            }
        }
    }
}
