using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Xml;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Analysis.Performance;
using Xora.Analysis.Trace;
using Xora.Visualization;

namespace Xora.Tests
{
    /// <summary>
    /// Trace Explorer: ETW payload decoding, tree reconstruction, values (captured, inferred, masked), search and paging.
    /// Events are synthetic (built from a test manifest); no trace file or customer data is needed.
    /// </summary>
    [TestClass]
    public class TraceExplorerTests
    {
        private static readonly Guid XppGuid = new Guid("C0D248CE-634D-426B-9E31-5A50A6D83024");
        private static readonly Guid AosGuid = new Guid("70560195-BECD-45D4-AC93-97290953AD02");
        private static readonly Guid Request1 = new Guid("11111111-1111-1111-1111-111111111111");
        private static readonly Guid Request2 = new Guid("22222222-2222-2222-2222-222222222222");
        private const string Session = "5238@2784@@{F6005E2D-FAD3-49C7-86C1-807EFD18F069}";

        private const string ManifestXml = @"<?xml version='1.0'?>
<instrumentationManifest xmlns='http://schemas.microsoft.com/win/2004/08/events'>
 <instrumentation><events>
  <provider name='Microsoft-Dynamics-AX-XppExecutionTraces' guid='{C0D248CE-634D-426B-9E31-5A50A6D83024}' symbol='X'>
   <events>
    <event symbol='XppMethodEnter' value='24500' version='0' template='ExecutionTrace'/>
    <event symbol='XppMethodExit' value='24501' version='0' template='ExecutionTrace'/>
   </events>
   <templates>
    <template tid='ExecutionTrace'>
     <data name='fileName' inType='win:UnicodeString'/><data name='methodName' inType='win:UnicodeString'/><data name='lineNumber' inType='win:UInt32'/>
     <data name='userGuid' inType='win:GUID'/><data name='sessionId' inType='win:UnicodeString'/><data name='requestId' inType='win:GUID'/>
    </template>
   </templates>
  </provider>
  <provider name='Microsoft-Dynamics-AX-ExecutionTraces' guid='{70560195-BECD-45D4-AC93-97290953AD02}' symbol='A'>
   <events>
    <event symbol='AosSessionManagementInfo' value='4906' version='0' template='ExecutionTrace'/>
    <event symbol='AosSqlStatementExecutionLatency' value='4922' version='0' template='Latency'/>
    <event symbol='AosSqlStatementInputBind' value='4923' version='0' template='Bind'/>
    <event symbol='AosSqlRowFetchLatency' value='4924' version='0' template='Fetch'/>
   </events>
   <templates>
    <template tid='ExecutionTrace'>
     <data name='fileName' inType='win:UnicodeString'/><data name='userId' inType='win:UnicodeString'/><data name='sessionId' inType='win:UnicodeString'/><data name='requestId' inType='win:GUID'/>
    </template>
    <template tid='Latency'>
     <data name='sessionId' inType='win:UnicodeString'/><data name='requestId' inType='win:GUID'/><data name='buildVersion' inType='win:UnicodeString'/>
     <data name='isModelDatabase' inType='win:Boolean'/><data name='sqlServiceProcessId' inType='win:UInt64'/><data name='sqlStatement' inType='win:UnicodeString'/>
     <data name='preparationTimeSeconds' inType='win:Double'/><data name='executionTimeSeconds' inType='win:Double'/>
    </template>
    <template tid='Bind'>
     <data name='sessionId' inType='win:UnicodeString'/><data name='sqlColumnId' inType='win:Int16'/><data name='parameterLength' inType='win:Int32'/>
     <data name='parameterType' inType='win:Int16'/><data name='parameterValue' inType='win:UnicodeString'/>
    </template>
    <template tid='Fetch'>
     <data name='sessionId' inType='win:UnicodeString'/><data name='executionTimeSeconds' inType='win:Double'/>
    </template>
   </templates>
  </provider>
 </events></instrumentation>
</instrumentationManifest>";

        private static EtwManifest Manifest()
        {
            var doc = new XmlDocument();
            doc.LoadXml(ManifestXml);
            var manifest = new EtwManifest();
            manifest.Add(doc, EtwManifest.XoraProviders);
            return manifest;
        }

        /// <summary>Drives the indexer with synthetic events (time in milliseconds from the start).</summary>
        private sealed class Feed
        {
            private readonly EtwManifest manifest = Manifest();
            private readonly EtlTraceIndexer indexer;
            private readonly long t0 = new DateTime(2026, 11, 23, 10, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();

            public Feed(string root)
            {
                indexer = new EtlTraceIndexer(manifest);
                indexer.Start(root);
            }

            public int Thread { get; set; } = 7;

            public Feed Enter(double ms, string method, string file = @"xppSource://Source/ApplicationSuite\AxClass_Demo.xpp", Guid? request = null, string session = Session) =>
                Send(XppGuid, 24500, ms, new Dictionary<string, object> { ["fileName"] = file, ["methodName"] = "Dynamics.AX.Application." + method, ["lineNumber"] = 12u, ["userGuid"] = Guid.Empty, ["sessionId"] = session, ["requestId"] = request ?? Request1 });

            public Feed Exit(double ms, string method) =>
                Send(XppGuid, 24501, ms, new Dictionary<string, object> { ["fileName"] = "", ["methodName"] = "Dynamics.AX.Application." + method, ["lineNumber"] = 0u, ["userGuid"] = Guid.Empty, ["sessionId"] = Session, ["requestId"] = Request1 });

            public Feed Bind(double ms, short column, string value, short type = -9) =>
                Send(AosGuid, 4923, ms, new Dictionary<string, object> { ["sessionId"] = Session, ["sqlColumnId"] = column, ["parameterLength"] = 42, ["parameterType"] = type, ["parameterValue"] = value });

            public Feed Sql(double ms, string text, double execSeconds, double prepSeconds = 0) =>
                Send(AosGuid, 4922, ms, new Dictionary<string, object> { ["sessionId"] = Session, ["requestId"] = Request1, ["buildVersion"] = "10.0.1", ["isModelDatabase"] = false, ["sqlServiceProcessId"] = 51UL, ["sqlStatement"] = text, ["preparationTimeSeconds"] = prepSeconds, ["executionTimeSeconds"] = execSeconds });

            public Feed Fetch(double ms, double seconds) =>
                Send(AosGuid, 4924, ms, new Dictionary<string, object> { ["sessionId"] = Session, ["executionTimeSeconds"] = seconds });

            public Feed User(double ms, string session, string user) =>
                Send(AosGuid, 4906, ms, new Dictionary<string, object> { ["fileName"] = "", ["userId"] = user, ["sessionId"] = session, ["requestId"] = Guid.Empty });

            public TraceIndex Complete() => indexer.Complete();

            private unsafe Feed Send(Guid provider, ushort id, double ms, Dictionary<string, object> values)
            {
                var layout = manifest.Find(provider, id, 0);
                var bytes = Payload(layout, values);
                fixed (byte* p = bytes)
                {
                    var record = new EtwRecord { Provider = provider, Id = id, ProcessId = 2784, ThreadId = Thread, Timestamp = t0 + (long)(ms * 10_000), UserData = p, UserDataLength = bytes.Length };
                    indexer.OnEvent(ref record);
                }

                return this;
            }
        }

        private static byte[] Payload(EtwEventLayout layout, Dictionary<string, object> values)
        {
            var stream = new MemoryStream();
            var w = new BinaryWriter(stream);
            foreach (var f in layout.Fields)
            {
                values.TryGetValue(f.Name, out var v);
                switch (f.Type)
                {
                    case EtwFieldType.UnicodeString: w.Write(Encoding.Unicode.GetBytes((string)v ?? string.Empty)); w.Write((short)0); break;
                    case EtwFieldType.UInt32: w.Write(v == null ? 0u : (uint)v); break;
                    case EtwFieldType.Int16: w.Write(v == null ? (short)0 : (short)v); break;
                    case EtwFieldType.Int32: w.Write(v == null ? 0 : (int)v); break;
                    case EtwFieldType.UInt64: w.Write(v == null ? 0UL : (ulong)v); break;
                    case EtwFieldType.Double: w.Write(v == null ? 0d : (double)v); break;
                    case EtwFieldType.Boolean: w.Write(v != null && (bool)v ? 1 : 0); break;
                    case EtwFieldType.Guid: w.Write(((Guid)(v ?? Guid.Empty)).ToByteArray()); break;
                    default: throw new NotSupportedException(f.Type.ToString());
                }
            }

            return stream.ToArray();
        }

        private string root;

        [TestInitialize]
        public void Init() => root = Path.Combine(Path.GetTempPath(), "xora-tests-" + Guid.NewGuid().ToString("N"));

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }

        /// <summary>A sales order posting: run → find (one select with binds) → three identical loop calls → open call.</summary>
        private TraceIndex Scenario()
        {
            var feed = new Feed(root);
            feed.User(0, Session, "anna.demo@contoso.com")
                .Enter(1, "SalesFormLetter::run")
                .Enter(2, "CustTable::find", @"xppSource://Source/ApplicationSuite\AxTable_CustTable.xpp")
                .Bind(2.1, 2, "usmf").Bind(2.2, 1, "5637144576").Bind(2.3, 3, "US-004")
                .Sql(3, "SELECT TOP 1 T1.ACCOUNTNUM FROM CUSTTABLE T1 WHERE (((PARTITION=?) AND (DATAAREAID=?)) AND (ACCOUNTNUM=?))", 0.0008, 0.0001)
                .Fetch(3.2, 0.0002)
                .Exit(4, "CustTable::find");
            for (var i = 0; i < 3; i++)
            {
                feed.Enter(5 + i, "InventTable::find", @"xppSource://Source/ApplicationSuite\AxTable_InventTable.xpp").Exit(5.5 + i, "InventTable::find");
            }

            feed.Enter(9, "LedgerVoucher::end", @"xppSource://Source/GeneralLedger\AxClass_LedgerVoucher.xpp")
                .Exit(20, "SalesFormLetter::run") // LedgerVoucher::end never exits: closed with SalesFormLetter::run
                .Exit(21, "Unrelated::method");   // exit without an entry
            return feed.Complete();
        }

        [TestMethod]
        public void Indexer_RebuildsTheCallTreeInExecutionOrder()
        {
            using (var index = Scenario())
            {
                Assert.AreEqual(1, index.Roots.Count, "one session");
                var session = index.Node(index.Roots[0]);
                Assert.AreEqual(TraceNodeKind.Session, session.Kind);
                var request = index.Children(index.Roots[0]).Single();
                Assert.AreEqual(TraceNodeKind.Request, index.Node(request).Kind);
                var run = index.Children(request).Single();
                Assert.AreEqual("SalesFormLetter::run", index.Text(index.Node(run).Name));
                var calls = index.Children(run).Select(c => index.Text(index.Node(c).Name)).ToList();
                CollectionAssert.AreEqual(new[] { "CustTable::find", "InventTable::find", "InventTable::find", "InventTable::find", "LedgerVoucher::end" }, calls);
                Assert.AreEqual(19 * 10_000, index.Node(run).Duration, "run: 1 ms → 20 ms");

                var find = index.Children(run).First();
                Assert.AreEqual(2 * 10_000, index.Node(find).Duration);
                Assert.IsTrue((index.Node(find).Flags & TraceNodeFlags.HasSql) != 0);
                Assert.AreEqual("ApplicationSuite", index.Models[index.Node(find).Model].Name);

                var sql = index.Children(find).Single();
                ref var s = ref index.Node(sql);
                Assert.AreEqual(TraceNodeKind.Sql, s.Kind);
                Assert.AreEqual(9_000, s.Duration, "prepare + execute = 0.9 ms");
                Assert.AreEqual(3, s.Line, "three binds");
                Assert.AreEqual(1, s.FetchCount);
                CollectionAssert.AreEqual(new[] { "5637144576", "usmf", "US-004" }, Enumerable.Range(s.File, s.Line).Select(b => index.Text(index.Bind(b).Value)).ToList(), "binds in placeholder order");
                Assert.AreEqual(9_000, index.Node(find).ChildTime);

                var ledger = index.Children(run).Last();
                Assert.IsTrue((index.Node(ledger).Flags & TraceNodeFlags.NoExit) != 0, "closed without an exit");
                Assert.AreEqual(1, index.UnmatchedExits);
                Assert.AreEqual("anna.demo@contoso.com", index.Sessions[0].User);
                Assert.AreEqual("User 1", index.Users[0].Alias);
                Assert.AreEqual("5238", index.Sessions[0].Label);
                Assert.AreEqual("10.0.1", index.BuildVersion);
                Assert.AreEqual(3, index.MethodTotals.Single(a => index.Text(a.Name) == "InventTable::find").Count);
            }
        }

        [TestMethod]
        public void Indexer_NewRequestOnTheSameThreadClosesStaleCalls()
        {
            var feed = new Feed(root);
            feed.Enter(1, "A::run").Enter(2, "B::run", request: Request2).Exit(3, "B::run");
            using (var index = feed.Complete())
            {
                var session = index.Roots.Single();
                Assert.AreEqual(2, index.Children(session).Count(), "two requests");
                var a = index.Children(index.Children(session).First()).Single();
                Assert.IsTrue((index.Node(a).Flags & TraceNodeFlags.NoExit) != 0);
                Assert.AreEqual(10_000, index.Node(a).Duration, "closed when the thread moved on (2 ms)");
            }
        }

        [TestMethod]
        public void StringStore_IsEncryptedOnDisk()
        {
            using (var index = Scenario())
            {
                Assert.AreEqual("US-004", index.Text(index.Bind(2).Value));
                string text;
                using (var stream = new FileStream(Path.Combine(index.Folder, "strings.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    text = reader.ReadToEnd();
                }

                Assert.IsFalse(text.Contains("US-004") || text.Contains("CustTable") || text.Contains("anna.demo"), "no plain text on disk");
            }
        }

        [TestMethod]
        public void Index_DisposeDeletesItsFolder_AndStaleFoldersAreRemoved()
        {
            var index = Scenario();
            var folder = index.Folder;
            Assert.IsTrue(Directory.Exists(folder));
            index.Dispose();
            Assert.IsFalse(Directory.Exists(folder));

            var stale = Path.Combine(root, "stale");
            Directory.CreateDirectory(stale);
            File.WriteAllText(Path.Combine(stale, "nodes.bin"), "x");
            Assert.AreEqual(1, TraceIndex.DeleteStale(root, null));
            Assert.IsFalse(Directory.Exists(stale));
        }

        [TestMethod]
        public void TraceNode_IsPacked()
        {
            Assert.AreEqual(TraceNode.Size, Marshal.SizeOf(typeof(TraceNode)));
            Assert.AreEqual(TraceBind.Size, Marshal.SizeOf(typeof(TraceBind)));
        }

        private sealed class FakeSources : ITraceSourceLookup
        {
            public TraceMethodSource Find(string traceMethodName, string traceSourcePath) =>
                traceMethodName == "CustTable::find"
                    ? new TraceMethodSource
                    {
                        Path = "/Tables/CustTable/Methods/find",
                        Model = "ApplicationSuite",
                        Source = "public static CustTable find(CustAccount _custAccount, boolean _forUpdate = false)\n{\n    CustTable custTable;\n    if (_custAccount)\n    {\n        custTable.selectForUpdate(_forUpdate);\n        select firstonly custTable\n            where custTable.AccountNum == _custAccount;\n    }\n    return custTable;\n}",
                    }
                    : traceMethodName == "SalesFormLetter::run"
                        ? new TraceMethodSource
                        {
                            Path = "/Classes/SalesFormLetter/Methods/run",
                            Model = "ApplicationSuite",
                            Source = "public void run()\n{\n    CustTable cust = CustTable::find(this.account());\n    for (int i = 1; i <= 3; i++)\n    {\n        InventTable item = InventTable::find(this.item(i));\n    }\n}",
                        }
                        : null;
        }

        [TestMethod]
        public void Explorer_PagesGroupsAndInfers()
        {
            using (var explorer = new TraceExplorer(Scenario(), new FakeSources(), new TraceMasker(TraceMaskingMode.PersonalData)))
            {
                var sessions = explorer.Children(0, 0, 0, 50, CancellationToken.None);
                Assert.AreEqual(1, sessions.Total);
                Assert.AreEqual("User 1", sessions.Rows[0].User, "user id masked by default");
                Assert.IsTrue(sessions.Rows[0].UserMasked);
                Assert.AreEqual("anna.demo@contoso.com", explorer.RevealUser(sessions.Rows[0].UserIndex));

                var request = explorer.Children(sessions.Rows[0].Id, 0, 0, 50, CancellationToken.None).Rows.Single();
                var run = explorer.Children(request.Id, 0, 0, 50, CancellationToken.None).Rows.Single();
                var calls = explorer.Children(run.Id, 0, 0, 50, CancellationToken.None);
                Assert.AreEqual(3, calls.Total, "find, a group of 3 identical calls, LedgerVoucher::end");
                var group = calls.Rows[1];
                Assert.AreEqual(3, group.Count);
                Assert.AreEqual("InventTable", group.Owner);
                Assert.AreEqual(1.5, group.DurationMs, 1e-9, "3 × 0.5 ms");
                var members = explorer.Children(run.Id, group.Id, 0, 50, CancellationToken.None);
                Assert.AreEqual(3, members.Total);

                var find = calls.Rows[0];
                Assert.AreEqual("CustTable", find.Owner);
                Assert.AreEqual("find", find.Member);
                var inferred = find.Values.Single();
                Assert.AreEqual("inferred", inferred.Source);
                Assert.AreEqual("_custAccount", inferred.Name);
                Assert.AreEqual("US-004", inferred.Text);
                StringAssert.Contains(inferred.Evidence, "not assigned");

                var detail = explorer.Detail(find.Id);
                Assert.AreEqual("/Tables/CustTable/Methods/find", detail.MethodPath);
                Assert.AreEqual(1, detail.Inferred.Count, "_forUpdate is not compared in a where clause");

                var sql = explorer.Children(find.Id, 0, 0, 10, CancellationToken.None).Rows.Single();
                Assert.AreEqual("SELECT", sql.Owner);
                Assert.AreEqual("CUSTTABLE", sql.Member);
                var captured = explorer.Detail(sql.Id).Captured;
                var account = captured.Single(v => v.Name == "ACCOUNTNUM");
                Assert.AreEqual("bind", account.Source);
                Assert.AreEqual("US-004", account.Text);
                Assert.IsTrue(captured.Single(v => v.Name == "PARTITION").System);
            }
        }

        [TestMethod]
        public void Code_PlacesValuesStatementsAndCallsOnTheSource()
        {
            using (var explorer = new TraceExplorer(Scenario(), new FakeSources(), new TraceMasker(TraceMaskingMode.PersonalData)))
            {
                var index = explorer.Index;
                var run = index.Children(index.Children(index.Roots[0]).Single()).Single();
                var find = index.Children(run).First();

                var code = explorer.Code(find);
                Assert.IsTrue(code.Available);
                Assert.AreEqual("/Tables/CustTable/Methods/find", code.Path);
                var parameter = code.Parameters.Single(p => p.Name == "_custAccount");
                Assert.AreEqual(0, parameter.Line);
                Assert.AreEqual("US-004", parameter.Value.Text);
                Assert.IsNull(code.Parameters.Single(p => p.Name == "_forUpdate").Value, "nothing inferred for _forUpdate");
                var sql = code.Annotations.Single();
                Assert.AreEqual("sql", sql.Kind);
                Assert.AreEqual(6, sql.StartLine, "select firstonly custTable");
                Assert.AreEqual(7, sql.Line, "the note goes after the where clause");
                Assert.AreEqual("US-004", sql.Values.Single(v => v.Name == "ACCOUNTNUM").Text);
                Assert.AreEqual(0, code.Unplaced.Count);

                var runCode = explorer.Code(run);
                var calls = runCode.Annotations.Where(a => a.Kind == "call").ToDictionary(a => a.Label);
                Assert.AreEqual(2, calls["CustTable::find"].Line);
                Assert.AreEqual(5, calls["InventTable::find"].Line);
                Assert.AreEqual(3, calls["InventTable::find"].Count, "repeated calls are aggregated on their line");
                Assert.AreEqual("LedgerVoucher::end", runCode.Unplaced.Single().Label, "not in the local source");
                StringAssert.Contains(runCode.Note, "could not be placed");

                Assert.IsFalse(explorer.Code(index.Children(find).Single()).Available, "statements have no code view");
                var payload = TracePayload.Code(code, 1);
                Assert.AreEqual(true, payload["available"]);
            }
        }

        [TestMethod]
        public void Explorer_FiltersSearchesAndLocates()
        {
            using (var explorer = new TraceExplorer(Scenario(), new FakeSources(), new TraceMasker(TraceMaskingMode.PersonalData)))
            {
                var byValue = explorer.Search("us-004", 10, CancellationToken.None);
                Assert.AreEqual(1, byValue.Total);
                Assert.AreEqual("value", byValue.Matches[0].Matched);
                var byName = explorer.Search("inventtable", 10, CancellationToken.None);
                Assert.AreEqual(3, byName.Total);

                var steps = explorer.Locate(byName.Matches[1].Node, CancellationToken.None);
                Assert.IsNotNull(steps);
                var last = steps.Last();
                Assert.IsTrue(last.Group > 0, "the second call is inside the group");
                Assert.AreEqual(1, last.Member);

                var filter = new TraceFilter { ShowSql = false, MinDuration = 10_000 };
                explorer.SetFilter(filter);
                Assert.AreEqual(0, explorer.Search("us-004", 10, CancellationToken.None).Total, "statements hidden");
                var session = explorer.Children(0, 0, 0, 10, CancellationToken.None).Rows.Single();
                var request = explorer.Children(session.Id, 0, 0, 10, CancellationToken.None).Rows.Single();
                var run = explorer.Children(request.Id, 0, 0, 10, CancellationToken.None).Rows.Single();
                var calls = explorer.Children(run.Id, 0, 0, 10, CancellationToken.None).Rows;
                CollectionAssert.AreEqual(new[] { "find", "end" }, calls.Select(r => r.Member).ToList(), "calls under 1 ms hidden");

                var models = new TraceFilter();
                models.Models.Add(explorer.Index.Models.First(m => m.Name == "GeneralLedger").Index);
                explorer.SetFilter(models);
                run = explorer.Children(explorer.Children(explorer.Children(0, 0, 0, 1, CancellationToken.None).Rows[0].Id, 0, 0, 1, CancellationToken.None).Rows[0].Id, 0, 0, 1, CancellationToken.None).Rows[0];
                CollectionAssert.AreEqual(new[] { "end" }, explorer.Children(run.Id, 0, 0, 10, CancellationToken.None).Rows.Select(r => r.Member).ToList(), "only the path into GeneralLedger");
            }
        }

        [TestMethod]
        public void Explorer_HotspotsFeedTheExistingTraceViews()
        {
            using (var explorer = new TraceExplorer(Scenario(), new FakeSources(), new TraceMasker(TraceMaskingMode.PersonalData)))
            {
                var result = explorer.ToImportResult((name, file) => name == "CustTable::find" ? new TraceResolution { Status = "resolved", MethodId = "/Tables/CustTable/Methods/find" } : new TraceResolution());
                Assert.AreEqual("InventTable::find", result.Xpp.Single(h => h.Count == 3).Name);
                Assert.AreEqual("resolved", result.Xpp.Single(h => h.Name == "CustTable::find").Resolution.Status);
                Assert.AreEqual("CustTable::find", result.Sql.Single().Callers.Single());
                var payload = PerformancePayload.Trace(result, false, 0);
                Assert.AreEqual(4, ((System.Collections.IList)payload["xpp"]).Count);
            }
        }

        [TestMethod]
        public void Masker_ColumnsAndPatterns()
        {
            Assert.IsTrue(TraceMasker.IsSensitiveColumn("NAME"));
            Assert.IsTrue(TraceMasker.IsSensitiveColumn("EMAIL"));
            Assert.IsTrue(TraceMasker.IsSensitiveColumn("CITY"));
            Assert.IsFalse(TraceMasker.IsSensitiveColumn("SALESID"), "contains SID but is not personal");
            Assert.IsFalse(TraceMasker.IsSensitiveColumn("CAPACITY"));
            Assert.IsFalse(TraceMasker.IsSensitiveColumn("TABLENAME"));
            Assert.IsFalse(TraceMasker.IsSensitiveColumn("ACCOUNTNUM"));
            Assert.IsTrue(TraceMasker.LooksPersonal("anna.demo@contoso.com"));
            Assert.IsTrue(TraceMasker.LooksPersonal("S-1-5-21-3623811015-3361044348-30300820-1013"));
            Assert.IsTrue(TraceMasker.LooksPersonal("DE89370400440532013000"), "IBAN");
            Assert.IsTrue(TraceMasker.LooksPersonal("4111 1111 1111 1111"), "card number (Luhn)");
            Assert.IsTrue(TraceMasker.LooksPersonal("+1 425 555 0100"));
            Assert.IsFalse(TraceMasker.LooksPersonal("5637144576"), "a RecId is not personal");
            Assert.IsFalse(TraceMasker.LooksPersonal("SO-001234"));

            var personal = new TraceMasker(TraceMaskingMode.PersonalData);
            Assert.IsTrue(personal.ShouldMask("Contoso Retail", "NAME"));
            Assert.IsFalse(personal.ShouldMask("US-004", "ACCOUNTNUM"));
            Assert.AreEqual("SELECT 1 WHERE X='" + TraceMasker.Mask + "' AND Y='usmf'", personal.ShowSql("SELECT 1 WHERE X='anna@contoso.com' AND Y='usmf'"));
            personal.RevealAll = true;
            Assert.IsFalse(personal.ShouldMask("Contoso Retail", "NAME"));

            var all = new TraceMasker(TraceMaskingMode.AllValues);
            Assert.IsTrue(all.ShouldMask("US-004", "ACCOUNTNUM"));
            Assert.IsFalse(new TraceMasker(TraceMaskingMode.Off).ShouldMask("anna@contoso.com", "EMAIL"));
        }

        [TestMethod]
        public void Explorer_MasksPersonalBindValuesUntilRevealed()
        {
            var feed = new Feed(root);
            feed.Enter(1, "DirPartyTable::findRec").Bind(1.1, 1, "Anna Demo").Bind(1.2, 2, "5637145329", -5)
                .Sql(2, "SELECT T1.NAME FROM DIRPARTYTABLE T1 WHERE ((NAME=?) AND (RECID=?))", 0.001).Exit(3, "DirPartyTable::findRec");
            using (var explorer = new TraceExplorer(feed.Complete(), null, new TraceMasker(TraceMaskingMode.PersonalData)))
            {
                var sql = explorer.Index.Children(explorer.Index.Children(explorer.Index.Children(explorer.Index.Children(0).Single()).Single()).Single()).Single();
                var values = explorer.CapturedValues(sql);
                var name = values.Single(v => v.Name == "NAME");
                Assert.IsTrue(name.Masked);
                Assert.IsNull(name.Text, "masked text never leaves the explorer");
                Assert.AreEqual("Anna Demo", explorer.Reveal(sql, name.Slot));
                Assert.AreEqual("5637145329", values.Single(v => v.Name == "RECID").Text);
                Assert.IsFalse(TracePayload.Value(name).ContainsKey("text"));
            }
        }

        [TestMethod]
        public void SqlShape_MapsPlaceholdersToColumns()
        {
            var select = SqlShape.Parse("SELECT TOP 1 T1.ITEMID FROM INVENTTABLE T1 CROSS JOIN INVENTDIM T2 WHERE (((T1.PARTITION=?) AND (T1.DATAAREAID=?)) AND (T1.ITEMID=?)) AND (T2.INVENTDIMID=T1.X) AND (T2.INVENTSITEID IN (?,?))");
            Assert.AreEqual("SELECT", select.Operation);
            Assert.AreEqual("INVENTTABLE", select.Table);
            Assert.AreEqual(5, select.Placeholders.Count);
            Assert.AreEqual("ITEMID", select.Placeholders[2].Column);
            Assert.AreEqual("INVENTTABLE", select.Placeholders[2].Table);
            Assert.IsTrue(select.Placeholders[0].IsSystem);
            Assert.AreEqual("INVENTDIM", select.Placeholders[3].Table);
            Assert.AreEqual("IN", select.Placeholders[4].Operator);

            var insert = SqlShape.Parse("INSERT INTO CUSTINVOICEJOUR (INVOICEID,INVOICEACCOUNT,RECID) VALUES (?,?,?)");
            Assert.AreEqual("INSERT", insert.Operation);
            CollectionAssert.AreEqual(new[] { "INVOICEID", "INVOICEACCOUNT", "RECID" }, insert.Placeholders.Select(p => p.Column).ToList());

            var update = SqlShape.Parse("UPDATE CUSTTABLE SET CREDITMAX=?,RECVERSION=? WHERE ((PARTITION=?) AND (RECID=?))");
            Assert.AreEqual("SET", update.Placeholders[0].Operator);
            Assert.AreEqual("=", update.Placeholders[3].Operator);
            Assert.AreEqual("CUSTTABLE", update.Placeholders[3].Table);

            var literal = SqlShape.Parse("SELECT T1.A FROM SALESTABLE T1 WHERE ((T1.PARTITION=5637144576) AND (T1.DATAAREAID=N'usmf')) AND (T1.SALESID=?) AND (T1.NOTE='a ? b')");
            Assert.AreEqual(1, literal.Placeholders.Count, "? inside a string literal is not a placeholder");
            Assert.AreEqual("usmf", literal.Literals.Single(l => l.Column == "DATAAREAID").Literal);
            Assert.AreEqual("5637144576", literal.Literals.Single(l => l.Column == "PARTITION").Literal);

            Assert.AreEqual("CALL", SqlShape.Parse("{call SysSetConnectionContextInfo (?,?,?,?)}").Operation);
        }

        [TestMethod]
        public void Inference_OnlyUnmodifiedParametersComparedDirectly()
        {
            Assert.AreEqual(2, ParameterInference.Parameters("public static CustTable find(CustAccount _custAccount, boolean _forUpdate = false)\n{\n}").Count);
            var inference = new ParameterInference();
            var assigned = inference.Analyze("public static CustTable find(CustAccount _account)\n{\n    CustTable c;\n    _account = strUpr(_account);\n    select c where c.AccountNum == _account;\n    return c;\n}");
            Assert.AreEqual(0, assigned.Count, "the parameter is changed before the select");

            var uses = inference.Analyze("public static InventTable find(ItemId _itemId)\n{\n    InventTable t;\n    select firstonly t where t.ItemId == _itemId;\n    return t;\n}");
            Assert.AreEqual("InventTable", uses.Single().Table);
            var shape = SqlShape.Parse("SELECT TOP 1 T1.ITEMID FROM INVENTTABLE T1 WHERE ((PARTITION=?) AND (ITEMID=?))");
            var one = ParameterInference.Infer(uses, new[] { (1, shape, (Func<int, string>)(p => p == 2 ? "T0001" : "5637144576")) });
            Assert.AreEqual("T0001", one.Single().Value);
            var conflict = ParameterInference.Infer(uses, new[]
            {
                (1, shape, (Func<int, string>)(p => p == 2 ? "T0001" : "1")),
                (2, shape, (Func<int, string>)(p => p == 2 ? "T0002" : "1")),
            });
            Assert.AreEqual(0, conflict.Count, "two different values: nothing is inferred");
        }

        [TestMethod]
        public void Names_SplitAndSourcePaths()
        {
            Assert.AreEqual(("PwcFanPacking", "MotorBarcode", "modified"), MetadataTraceSourceLookup.SplitName("Dynamics.AX.Application.Forms.PwcFanPacking+MotorBarcode::modified").Value);
            Assert.AreEqual(("CustTable", (string)null, "find"), MetadataTraceSourceLookup.SplitName("CustTable::find").Value);
            Assert.AreEqual("ApplicationFoundation", EtlTraceIndexer.ModelFromSourcePath(@"xppSource://Source/ApplicationFoundation\AxClass_Global.xpp"));
            Assert.IsNull(EtlTraceIndexer.ModelFromSourcePath("xppSource://Source/AxClass_DictField.xpp"));
            Assert.AreEqual(("Form", "CustTable"), EtlTraceIndexer.ElementFromSourcePath(@"xppSource://Source/ApplicationSuite\AxForm_CustTable.xpp").Value);
            Assert.AreEqual("initial", EtlTraceIndexer.SessionLabel("initial@{EB6A5129-211D-4679-909B-95224024846C}"));
            Assert.AreEqual("eb6a5129-211d-4679-909b-95224024846c", EtlTraceIndexer.SessionUserGuid("@{EB6A5129-211D-4679-909B-95224024846C}"));
        }

        [TestMethod]
        public void Bridge_ValidatesTraceMessages()
        {
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"traceChildren\",\"node\":12,\"group\":40,\"offset\":200,\"limit\":200,\"requestId\":3}", out var children, out _));
            Assert.AreEqual(12, children.TraceNode);
            Assert.AreEqual(40, children.TraceGroup);
            Assert.AreEqual(200, children.Offset);
            Assert.IsFalse(BridgeProtocol.TryParse("{\"type\":\"traceChildren\",\"node\":-1}", out _, out _));
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"traceFilter\",\"users\":[0,2],\"models\":[1],\"sql\":false,\"minUs\":1000}", out var filter, out _));
            CollectionAssert.AreEqual(new[] { 0, 2 }, filter.Users.ToList());
            Assert.IsFalse(filter.ShowSql);
            Assert.AreEqual(1.0, filter.MinMilliseconds);
            Assert.IsFalse(BridgeProtocol.TryParse("{\"type\":\"traceFilter\",\"users\":[\"x\"]}", out _, out _));
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"traceReveal\",\"node\":5,\"slot\":-2}", out var reveal, out _));
            Assert.AreEqual(-2, reveal.Slot);
            Assert.IsFalse(BridgeProtocol.TryParse("{\"type\":\"traceReveal\",\"node\":5,\"slot\":0}", out _, out _));
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"traceReveal\",\"user\":1}", out var user, out _));
            Assert.AreEqual(1, user.TraceUser);
        }

        /// <summary>Optional: set XORA_TEST_ETL to a local .etl (and have the AOS manifests) to index a real trace.</summary>
        [TestMethod]
        public void RealTrace_IndexesWhenAvailable()
        {
            var file = System.Environment.GetEnvironmentVariable("XORA_TEST_ETL");
            var folder = EtwManifest.FindDefaultFolder(null);
            if (string.IsNullOrEmpty(file) || !File.Exists(file) || folder == null)
            {
                Assert.Inconclusive("Set XORA_TEST_ETL to a local .etl trace (and install the AOS manifests) to run this test.");
            }

            var manifest = EtwManifest.Load(folder, EtwManifest.XoraProviders);
            using (var index = new EtlTraceIndexer(manifest).Build(file, root, null, CancellationToken.None))
            {
                Assert.IsTrue(index.MethodCalls > 0);
                Assert.AreEqual(0, index.Undecoded);
                foreach (var session in index.Roots)
                {
                    Assert.AreEqual(TraceNodeKind.Session, index.Node(session).Kind);
                }
            }
        }
    }
}
