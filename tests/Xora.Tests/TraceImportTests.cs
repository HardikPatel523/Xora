using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Analysis.Performance;

namespace Xora.Tests
{
    [TestClass]
    public class TraceImportTests
    {
        private static TraceImportResult Parse(string csv, Func<string, TraceResolution> resolve = null) =>
            TraceCsvParser.Parse(new StringReader(csv), csv.Length, resolve, null, CancellationToken.None);

        private static string SamplePath()
        {
            var dir = AppDomain.CurrentDomain.BaseDirectory;
            for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir))
            {
                var candidate = Path.Combine(dir, "docs", "samples", "xora-trace-sample.csv");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            Assert.Inconclusive("docs/samples/xora-trace-sample.csv not found from " + AppDomain.CurrentDomain.BaseDirectory);
            return null;
        }

        [TestMethod]
        public void Sample_IndividualEvents_AggregatesHotspotsAndBuildsTheCallTree()
        {
            var result = TraceCsvParser.ParseFile(SamplePath(), null, null, CancellationToken.None);
            Assert.AreEqual(TraceCsvParser.FormatName, result.Format);
            Assert.IsFalse(result.PreAggregated);
            Assert.AreEqual(15, result.Rows);
            Assert.AreEqual(15, result.Events);
            Assert.AreEqual(0, result.SkippedRows);
            Assert.IsTrue(result.HasExclusive && result.HasMax);
            Assert.IsTrue(result.Units.All(u => u.Contains("milliseconds")));

            var find = result.Xpp.Single(h => h.Name == "InventTable::find");
            Assert.AreEqual(2, find.Count, "two events with the same name are one hotspot");
            Assert.AreEqual(6.0, find.TotalMilliseconds, 1e-9);
            Assert.AreEqual(3.0, find.AverageMilliseconds, 1e-9);
            Assert.AreEqual(3.1, find.MaxMilliseconds.Value, 1e-9, "max of the individual events");
            Assert.AreEqual(0.7, find.ExclusiveMilliseconds.Value, 1e-9);
            Assert.AreEqual("SalesFormLetter_Invoice.run", result.Xpp[0].Name, "sorted by total (inclusive) duration");

            var insert = result.Sql.First();
            StringAssert.StartsWith(insert.Name, "INSERT INTO SALESLINE", "SQL sorted by total duration");
            CollectionAssert.AreEqual(new[] { "SalesLine.insert" }, insert.Callers, "caller established by the parent event");
            StringAssert.StartsWith(result.Sql[1].Name, "SELECT T1.INVENTDIMID");
            var itemSelect = result.Sql.Single(h => h.Name.Contains("FROM INVENTTABLE"));
            Assert.AreEqual(2, itemSelect.Count);

            Assert.IsNull(result.CallTreeNote);
            var root = result.CallTree.Single();
            Assert.AreEqual("SalesFormLetter_Invoice.run", root.Name);
            var journal = root.Children.First();
            Assert.AreEqual("SalesInvoiceJournalCreate.createJournalLine", journal.Name, "children ordered by inclusive time");
            var findNode = journal.Children.Single(c => c.Name == "InventTable::find");
            Assert.AreEqual(2, findNode.Count, "sibling calls with the same name are merged");
        }

        [TestMethod]
        public void PreAggregatedRows_UseCountAndMicroseconds()
        {
            var result = Parse("Type,Name,Count,InclusiveUs,MaxUs,Caller\n" +
                               "X++,CustTable::find,40,8000,900,\n" +
                               "X++,CustTable::find,10,2000,1200,\n" +
                               "SQL,\"SELECT A, B FROM CUSTTABLE WHERE X=?\",50,9000,,CustTable::find\n");
            Assert.IsTrue(result.PreAggregated);
            Assert.AreEqual(3, result.Rows);
            Assert.AreEqual(100, result.Events);
            var find = result.Xpp.Single();
            Assert.AreEqual(50, find.Count);
            Assert.AreEqual(10.0, find.TotalMilliseconds, 1e-9, "µs ÷ 1000");
            Assert.AreEqual(0.2, find.AverageMilliseconds, 1e-9);
            Assert.AreEqual(1.2, find.MaxMilliseconds.Value, 1e-9);
            Assert.IsNull(find.ExclusiveMilliseconds);
            var sql = result.Sql.Single();
            Assert.IsNull(sql.MaxMilliseconds, "no max for a pre-aggregated row without one");
            Assert.AreEqual("SELECT A, B FROM CUSTTABLE WHERE X=?", sql.Name, "quoted commas");
            CollectionAssert.AreEqual(new[] { "CustTable::find" }, sql.Callers);
            StringAssert.Contains(result.Units.First(), "microseconds, converted to milliseconds");
            StringAssert.Contains(result.CallTreeNote, "No call tree");
        }

        [TestMethod]
        public void SqlWithoutCallerOrHierarchy_IsNotLinked()
        {
            var result = Parse("Type,Name,DurationMs\nSQL,SELECT 1,5\nX++,CustTable::find,6\n");
            Assert.AreEqual(0, result.Sql.Single().Callers.Count);
            StringAssert.Contains(result.CallTreeNote, "CallId and ParentId");
        }

        [TestMethod]
        public void MalformedFiles_GiveActionableErrors()
        {
            var missing = Assert.ThrowsException<TraceFormatException>(() => Parse("Event,Time\nfoo,1\n"));
            StringAssert.Contains(missing.Message, "missing Type");
            StringAssert.Contains(missing.Message, "Columns found: Event, Time");

            var noUnit = Assert.ThrowsException<TraceFormatException>(() => Parse("Type,Name,Inclusive\nX++,A.b,1\n"));
            StringAssert.Contains(noUnit.Message, "Ms (milliseconds) or Us");

            Assert.ThrowsException<TraceFormatException>(() => Parse(""));
            Assert.ThrowsException<TraceFormatException>(() => Parse("Type,Name,InclusiveMs\n"));
            var garbage = Assert.ThrowsException<TraceFormatException>(() => Parse("Type,Name,InclusiveMs\nX++,A.b,abc\nX++,A.c,-1\nRPC,A.d,1\n"));
            StringAssert.Contains(garbage.Message, "Line 2");

            var partly = Parse("Type,Name,InclusiveMs\nX++,A.b,1\nX++,A.c,2\nX++,A.d,x\n");
            Assert.AreEqual(1, partly.SkippedRows);
            StringAssert.Contains(partly.Warnings.Single(), "Line 4");

            var file = Path.Combine(Path.GetTempPath(), "xora-binary-" + Guid.NewGuid().ToString("N") + ".etl");
            File.WriteAllBytes(file, new byte[] { 0x01, 0x00, 0x02, 0x00, 0x41 });
            try
            {
                var binary = Assert.ThrowsException<TraceFormatException>(() => TraceCsvParser.ParseFile(file, null, null, CancellationToken.None));
                StringAssert.Contains(binary.Message, "binary file");
            }
            finally
            {
                File.Delete(file);
            }
        }

        [TestMethod]
        public void LargeImport_IsCancellable()
        {
            var csv = new StringBuilder("Type,Name,InclusiveMs\n");
            for (var i = 0; i < 20000; i++)
            {
                csv.Append("X++,A.m").Append(i % 50).Append(",1\n");
            }

            var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.ThrowsException<OperationCanceledException>(() => TraceCsvParser.Parse(new StringReader(csv.ToString()), csv.Length, null, null, cts.Token));
            var progress = 0.0;
            var full = TraceCsvParser.Parse(new StringReader(csv.ToString()), csv.Length, null, new Progress(p => progress = p), CancellationToken.None);
            Assert.AreEqual(50, full.Xpp.Count);
            Assert.AreEqual(1.0, progress);
        }

        private sealed class Progress : IProgress<double>
        {
            private readonly Action<double> report;

            public Progress(Action<double> report) => this.report = report;

            public void Report(double value) => report(value);
        }

        [TestMethod]
        public void NameShapes_SplitIntoElementAndMethod()
        {
            Assert.AreEqual(("CustTable", "find"), TraceNameResolver.Split("CustTable::find").Value);
            Assert.AreEqual(("SalesFormLetter", "run"), TraceNameResolver.Split("Dynamics.AX.Application.SalesFormLetter.run").Value);
            Assert.AreEqual(("SalesFormLetter", "run"), TraceNameResolver.Split("Dynamics.AX.Application.SalesFormLetter::run(Args)").Value);
            Assert.AreEqual(("CustTable", "insert"), TraceNameResolver.Split("/Tables/CustTable/Methods/insert").Value);
            Assert.IsNull(TraceNameResolver.Split("SELECT 1"));
            Assert.IsNull(TraceNameResolver.Split("justaname"));
        }

        [TestMethod]
        public void Resolution_ResolvedAmbiguousAndUnresolved_AndCorrelationWithFindings()
        {
            using (var f = PerformanceLensTests.Build())
            {
                // An element name that is both a class and a form with the same method: ambiguous.
                f.Form("FixtureApp", "FixtureApp", "ShipmentAmbiguous", new[] { new MetadataFixture.FormDs { Name = "MyShipmentTable", Table = "MyShipmentTable" } },
                    formMethods: new[] { ("init", "public void init()\n{\n    super();\n}") });
                f.Class("FixtureApp", "FixtureApp", "ShipmentAmbiguous", null, ("init", "public void init()\n{\n}"));
                var repository = f.Repository();
                var resolver = new TraceNameResolver(repository);
                var result = Parse("Type,Name,Count,InclusiveMs,MaxMs\n" +
                                   "X++,MyShipmentTable::findByExternalId,1200,5400,40\n" +
                                   "X++,ShipmentAmbiguous.init,1,3,3\n" +
                                   "X++,Dynamics.AX.Application.xRecord.doInsert,10,9,2\n", resolver.Resolve);

                var resolved = result.Xpp.Single(h => h.Name.Contains("findByExternalId"));
                Assert.AreEqual("resolved", resolved.Resolution.Status);
                Assert.AreEqual("/Tables/MyShipmentTable/Methods/findByExternalId", resolved.Resolution.MethodId);
                Assert.AreEqual("MyShipmentTable::findByExternalId", resolved.Name, "the original trace name is kept");

                var ambiguous = result.Xpp.Single(h => h.Name == "ShipmentAmbiguous.init").Resolution;
                Assert.AreEqual("ambiguous", ambiguous.Status);
                Assert.AreEqual(2, ambiguous.Candidates.Count);
                Assert.IsNull(ambiguous.MethodId);

                var unresolved = result.Xpp.Single(h => h.Name.Contains("doInsert")).Resolution;
                Assert.AreEqual("unresolved", unresolved.Status);
                StringAssert.Contains(unresolved.Reason, "xRecord");

                var scan = new PerformanceLensService().Scan(new PerformanceScanRequest { Package = "FixtureApp", Model = "FixtureApp" }, repository, null, CancellationToken.None);
                Assert.AreEqual(1, TraceCorrelation.Attach(scan.Findings, result));
                var observed = scan.Findings.Single(x => x.Observed != null);
                Assert.AreEqual(PerformanceRules.IndexLeadingKey, observed.Rule);
                Assert.AreEqual(1200, observed.Observed.Count);
                Assert.AreEqual(4.5, observed.Observed.AverageMilliseconds, 1e-9);
                Assert.AreEqual(40, observed.Observed.MaxMilliseconds.Value, 1e-9);
            }
        }
    }
}
