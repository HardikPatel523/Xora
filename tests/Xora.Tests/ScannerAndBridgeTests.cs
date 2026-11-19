using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Core;
using Xora.Metadata;
using Xora.Visualization;

namespace Xora.Tests
{
    [TestClass]
    public class XppSourceScannerTests
    {
        private static readonly string[] ClassSource =
        {
            "[ExtensionOf(classStr(SalesFormLetter))]",       // 0
            "public class SalesFormLetterX_Extension",         // 1
            "{",                                               // 2
            "    /// <summary>Runs.</summary>",                // 3
            "    public void run()",                           // 4
            "    {",                                           // 5
            "        next run();",                             // 6
            "        if (this.isInBatch())",                   // 7
            "        {",                                       // 8
            "            info(\"{ not a brace }\");",          // 9
            "        }",                                       // 10
            "    }",                                           // 11
            "",                                                // 12
            "    private static boolean isInBatch()",          // 13
            "    {",                                           // 14
            "        return x == y(1);",                       // 15
            "    }",                                           // 16
            "}",                                               // 17
        };

        [TestMethod]
        public void Locate_FindsEnclosingMethod()
        {
            var location = XppSourceScanner.Locate(ClassSource, 9);
            Assert.AreEqual("SalesFormLetterX_Extension", location.RootClass);
            Assert.AreEqual("run", location.Method);
            Assert.AreEqual(4, location.MethodLine);
            Assert.IsNull(location.NestedClass);
        }

        [TestMethod]
        public void Locate_OutsideMethods_HasNoMethod()
        {
            Assert.IsNull(XppSourceScanner.Locate(ClassSource, 1).Method);
            Assert.IsNull(XppSourceScanner.Locate(ClassSource, 12).Method, "blank line between methods");
        }

        [TestMethod]
        public void FindMethodLine_IgnoresCallsAndReturns()
        {
            Assert.AreEqual(13, XppSourceScanner.FindMethodLine(ClassSource, "isInBatch"));
            Assert.AreEqual(4, XppSourceScanner.FindMethodLine(ClassSource, "run"));
            Assert.AreEqual(-1, XppSourceScanner.FindMethodLine(ClassSource, "y"));
        }

        [TestMethod]
        public void FormSource_FindsNestedControlMethod()
        {
            var form = new[]
            {
                "[Form]",
                "public class CustTable extends FormRun",
                "{",
                "    public void init()",
                "    {",
                "    }",
                "    [Control(\"Button\")]",
                "    class CancelMandate",
                "    {",
                "        public void clicked()",
                "        {",
                "            super();",
                "        }",
                "    }",
                "}",
            };

            var location = XppSourceScanner.Locate(form, 11);
            Assert.AreEqual("CustTable", location.RootClass);
            Assert.AreEqual("CancelMandate", location.NestedClass);
            Assert.AreEqual("clicked", location.Method);
            Assert.AreEqual(9, XppSourceScanner.FindMethodLine(form, "clicked", "CancelMandate"));
        }
    }

    [TestClass]
    public class BridgeProtocolTests
    {
        [TestMethod]
        public void Parses_ValidExpand()
        {
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"expand\",\"id\":\"/Classes/A/Methods/b\",\"dir\":\"up\",\"offset\":20}", out var m, out _));
            Assert.AreEqual(Direction.Upstream, m.Direction);
            Assert.AreEqual(20, m.Offset);
        }

        [TestMethod]
        public void Parses_OpenWithCallSite()
        {
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"open\",\"id\":\"/Classes/A/Methods/b\",\"line\":1789,\"callTarget\":\"isEnabled\",\"module\":\"ApplicationSuite\"}", out var m, out _));
            Assert.AreEqual(1789, m.Line);
            Assert.AreEqual("isEnabled", m.CallTarget);
        }

        [DataTestMethod]
        [DataRow("not json")]
        [DataRow("{\"type\":\"eval\",\"code\":\"x\"}")]
        [DataRow("{\"type\":\"expand\",\"id\":\"/Classes/A/Methods/b\",\"dir\":\"sideways\"}")]
        [DataRow("{\"type\":\"open\",\"id\":\"C:\\\\Windows\\\\notepad.exe\"}")]
        [DataRow("{\"type\":\"focus\",\"id\":\"/Classes/A'; DROP TABLE Names--/Methods/b\"}")]
        [DataRow("{\"type\":\"search\"}")]
        [DataRow("[1,2,3]")]
        public void Rejects_InvalidMessages(string json)
        {
            Assert.IsFalse(BridgeProtocol.TryParse(json, out _, out var error));
            Assert.IsNotNull(error);
        }

        [TestMethod]
        public void Parses_FocusWithStructureView()
        {
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"focus\",\"id\":\"/Classes/A\",\"view\":\"structure\"}", out var m, out _));
            Assert.AreEqual(BridgeProtocol.StructureView, m.View);
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"focus\",\"id\":\"/Classes/A/Methods/b\"}", out var plain, out _));
            Assert.IsNull(plain.View, "no view opens the Method or Element Map");
        }

        [TestMethod]
        public void Parses_Calls()
        {
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"calls\",\"id\":\"/Forms/F/DataSources/D/Methods/active\",\"instance\":42}", out var m, out _));
            Assert.AreEqual("calls", m.Type);
            Assert.AreEqual("/Forms/F/DataSources/D/Methods/active", m.Id);
            Assert.AreEqual(42, m.Instance);
        }

        [DataTestMethod]
        [DataRow("{\"type\":\"focus\",\"id\":\"/Classes/A\",\"view\":\"graph\"}")]
        [DataRow("{\"type\":\"focus\",\"id\":\"/Classes/A\",\"view\":5}")]
        [DataRow("{\"type\":\"focus\",\"id\":\"/Classes/A\",\"view\":\"<script>\"}")]
        [DataRow("{\"type\":\"calls\",\"id\":\"/Classes/A\",\"instance\":1}")]
        [DataRow("{\"type\":\"calls\",\"id\":\"/Classes/A/Methods/b\"}")]
        [DataRow("{\"type\":\"calls\",\"id\":\"/Classes/A/Methods/b\",\"instance\":0}")]
        [DataRow("{\"type\":\"calls\",\"id\":\"/Classes/A/Methods/b\",\"instance\":-3}")]
        [DataRow("{\"type\":\"calls\",\"id\":\"/Classes/A/Methods/b\",\"instance\":\"1; drop\"}")]
        [DataRow("{\"type\":\"calls\",\"id\":\"../../Windows/Methods/b\",\"instance\":1}")]
        public void Rejects_InvalidStructureMessages(string json)
        {
            Assert.IsFalse(BridgeProtocol.TryParse(json, out _, out var error));
            Assert.IsNotNull(error);
        }

        [TestMethod]
        public void Parses_RelationsAndRelationDetail()
        {
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"relations\",\"ids\":[\"/Tables/CustTable\",\"/Classes/SalesFormLetter/Methods/run\"]}", out var m, out _));
            CollectionAssert.AreEqual(new[] { "/Tables/CustTable", "/Classes/SalesFormLetter/Methods/run" }, m.Ids.ToArray());

            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"relationDetail\",\"id\":\"/Classes/A\",\"target\":\"/Tables/B\",\"requestId\":7}", out var d, out _));
            Assert.AreEqual("/Classes/A", d.Id);
            Assert.AreEqual("/Tables/B", d.TargetId);
            Assert.AreEqual(7, d.RequestId);
        }

        [DataTestMethod]
        [DataRow("{\"type\":\"relations\"}")]
        [DataRow("{\"type\":\"relations\",\"ids\":[]}")]
        [DataRow("{\"type\":\"relations\",\"ids\":\"/Tables/A\"}")]
        [DataRow("{\"type\":\"relations\",\"ids\":[\"/Tables/A\",5]}")]
        [DataRow("{\"type\":\"relations\",\"ids\":[\"/Tables/A\",\"C:\\\\Windows\"]}")]
        [DataRow("{\"type\":\"relations\",\"ids\":[[\"/Tables/A\"]]}")]
        [DataRow("{\"type\":\"relationDetail\",\"id\":\"/Classes/A\"}")]
        [DataRow("{\"type\":\"relationDetail\",\"id\":\"/Classes/A\",\"target\":\"'; DROP TABLE Names--\"}")]
        public void Rejects_InvalidRelationsMessages(string json)
        {
            Assert.IsFalse(BridgeProtocol.TryParse(json, out _, out var error));
            Assert.IsNotNull(error);
        }

        [TestMethod]
        public void Parses_HistoryMessages()
        {
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"history\",\"id\":\"/Classes/A\"}", out var h, out _));
            Assert.AreEqual("/Classes/A", h.Id);
            Assert.IsNull(h.Part);

            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"history\",\"id\":\"/Classes/A\",\"part\":\"/Classes/A/Methods/run\"}", out var hm, out _));
            Assert.AreEqual("/Classes/A/Methods/run", hm.Part);

            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"historyDiff\",\"id\":\"/Tables/T\",\"part\":\"FieldGroups/AutoReport\",\"hash\":\"0123456789abcdef0123456789abcdef01234567\"}", out var d, out _));
            Assert.AreEqual("FieldGroups/AutoReport", d.Part);
            Assert.AreEqual("0123456789abcdef0123456789abcdef01234567", d.Hash);

            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"historyDiff\",\"id\":\"/Forms/F\",\"part\":\"Controls/Grid_1.Name-x@2\",\"hash\":\"WORKING\"}", out var w, out _));
            Assert.AreEqual("WORKING", w.Hash);

            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"commitDetail\",\"id\":\"/Classes/A\",\"hash\":\"abc1234\"}", out var c, out _));
            Assert.AreEqual("abc1234", c.Hash);
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"openCommit\",\"id\":\"/Classes/A\",\"hash\":\"abc1234\"}", out var o, out _));
            Assert.AreEqual("openCommit", o.Type);
        }

        [DataTestMethod]
        [DataRow("{\"type\":\"history\"}")]
        [DataRow("{\"type\":\"history\",\"id\":\"C:\\\\repo\\\\x.xml\"}")]
        [DataRow("{\"type\":\"history\",\"id\":\"/Classes/A\",\"part\":5}")]
        [DataRow("{\"type\":\"history\",\"id\":\"/Classes/A\",\"part\":\"../../etc\"}")]
        [DataRow("{\"type\":\"historyDiff\",\"id\":\"/Classes/A\",\"hash\":\"abc1234\"}")]
        [DataRow("{\"type\":\"historyDiff\",\"id\":\"/Classes/A\",\"part\":\"Declaration\"}")]
        [DataRow("{\"type\":\"historyDiff\",\"id\":\"/Classes/A\",\"part\":\"Declaration\",\"hash\":\"HEAD\"}")]
        [DataRow("{\"type\":\"historyDiff\",\"id\":\"/Classes/A\",\"part\":\"Declaration\",\"hash\":\"--output=x\"}")]
        [DataRow("{\"type\":\"historyDiff\",\"id\":\"/Classes/A\",\"part\":\"Fields/A B\",\"hash\":\"abc1234\"}")]
        [DataRow("{\"type\":\"commitDetail\",\"id\":\"/Classes/A\",\"hash\":\"abc\"}")]
        [DataRow("{\"type\":\"commitDetail\",\"id\":\"/Classes/A\",\"hash\":\"ABC1234\"}")]
        [DataRow("{\"type\":\"openCommit\",\"id\":\"/Classes/A\",\"hash\":\"WORKING\"}")]
        [DataRow("{\"type\":\"openCommit\",\"id\":\"/Classes/A\",\"hash\":\"abc1234; calc.exe\"}")]
        public void Rejects_InvalidHistoryMessages(string json)
        {
            Assert.IsFalse(BridgeProtocol.TryParse(json, out _, out var error));
            Assert.IsNotNull(error);
        }

        [DataTestMethod]
        [DataRow("/Classes/SalesFormLetter/Methods/run")]
        [DataRow("/Tables/CustTable/Fields/AccountNum")]
        [DataRow("/Enums/SalesStatus/EnumValues/Invoiced")]
        [DataRow("/Edts/CustAccount")]
        public void Parses_ImpactMessage(string id)
        {
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"impact\",\"id\":\"" + id + "\"}", out var message, out var error), error);
            Assert.AreEqual("impact", message.Type);
            Assert.AreEqual(id, message.Id);
        }

        [DataTestMethod]
        [DataRow("{\"type\":\"impact\"}")]
        [DataRow("{\"type\":\"impact\",\"id\":5}")]
        [DataRow("{\"type\":\"impact\",\"id\":\"Table/CustTable/TableFieldString/AccountNum\"}")]
        [DataRow("{\"type\":\"impact\",\"id\":\"/Tables/CustTable/Fields/Account Num\"}")]
        [DataRow("{\"type\":\"impact\",\"id\":\"/Tables/CustTable'; DROP TABLE Names--\"}")]
        [DataRow("{\"type\":\"impact\",\"id\":\"C:\\\\Windows\\\\x.xml\"}")]
        public void Rejects_InvalidImpactMessages(string json)
        {
            Assert.IsFalse(BridgeProtocol.TryParse(json, out _, out var error));
            Assert.IsNotNull(error);
        }

        [TestMethod]
        public void Parses_FlowPath()
        {
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"flowPath\",\"ids\":[\"/Classes/A/Methods/go\",\"/Classes/B/Methods/run\",\"/Classes/C/Methods/run\"],\"links\":[\"calls\",\"dispatch\"]}", out var m, out var error), error);
            CollectionAssert.AreEqual(new[] { "/Classes/A/Methods/go", "/Classes/B/Methods/run", "/Classes/C/Methods/run" }, m.Ids.ToList());
            CollectionAssert.AreEqual(new[] { "calls", "dispatch" }, m.Links.ToList());

            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"flowPath\",\"ids\":[\"/Forms/F/Methods/init\"]}", out var single, out _));
            Assert.AreEqual(0, single.Links.Count);
        }

        [DataTestMethod]
        [DataRow("{\"type\":\"flowPath\"}")]
        [DataRow("{\"type\":\"flowPath\",\"ids\":[]}")]
        [DataRow("{\"type\":\"flowPath\",\"ids\":[\"/Tables/CustTable\"]}")]
        [DataRow("{\"type\":\"flowPath\",\"ids\":[\"/Classes/A/Methods/go\",5]}")]
        [DataRow("{\"type\":\"flowPath\",\"ids\":[\"C:\\\\x.xml\"]}")]
        [DataRow("{\"type\":\"flowPath\",\"ids\":[\"/Classes/A/Methods/go\"],\"links\":\"calls\"}")]
        [DataRow("{\"type\":\"flowPath\",\"ids\":[\"/Classes/A/Methods/go\"],\"links\":[\"<script>\"]}")]
        [DataRow("{\"type\":\"flowPath\",\"ids\":[\"/Classes/A/Methods/go\"],\"links\":[\"calls\"]}")]
        public void Rejects_InvalidFlowPaths(string json)
        {
            Assert.IsFalse(BridgeProtocol.TryParse(json, out _, out var error));
            Assert.IsNotNull(error);
        }

        [TestMethod]
        public void Parses_PerformanceLensAndModelGraphMessages()
        {
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"perfScan\"}", out var active, out _));
            Assert.IsNull(active.Model, "no model: the active project's model");
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"perfScan\",\"package\":\"ApplicationSuite\",\"model\":\"Tax Books Application Suite Integration\",\"projectOnly\":true}", out var scan, out var error), error);
            Assert.AreEqual("Tax Books Application Suite Integration", scan.Model);
            Assert.IsTrue(scan.ProjectOnly);
            Assert.IsTrue(scan.PerformanceRules, "default: performance rules on");
            Assert.IsFalse(scan.UnusedCode, "default: unused code off");
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"perfScan\",\"rules\":false,\"unused\":true}", out var unusedOnly, out error), error);
            Assert.IsFalse(unusedOnly.PerformanceRules);
            Assert.IsTrue(unusedOnly.UnusedCode);
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"traceImport\",\"sample\":true}", out var trace, out _));
            Assert.IsTrue(trace.Sample);
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"modelGraph\",\"node\":\"model:Suite/Tax Integration\",\"dependencies\":false,\"transitive\":true}", out var graph, out error), error);
            Assert.AreEqual("model:Suite/Tax Integration", graph.Node);
            Assert.IsFalse(graph.Dependencies);
            Assert.IsTrue(graph.Transitive);
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"openDescriptor\",\"node\":\"package:I4C\"}", out var descriptor, out _));
            Assert.IsTrue(descriptor.Dependencies, "default: dependencies");
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"open\",\"id\":\"/Tables/T/Methods/find\",\"lineOffset\":7}", out var open, out _));
            Assert.AreEqual(7, open.LineOffset);
            foreach (var type in new[] { "perfInit", "perfCancel", "traceCancel", "modelInit", "modelRefresh" })
            {
                Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"" + type + "\"}", out _, out error), type + ": " + error);
            }
        }

        [DataTestMethod]
        [DataRow("{\"type\":\"perfScan\",\"model\":\"..\\\\..\\\\Windows\"}")]
        [DataRow("{\"type\":\"perfScan\",\"model\":\"<script>\"}")]
        [DataRow("{\"type\":\"perfScan\",\"package\":5}")]
        [DataRow("{\"type\":\"perfScan\",\"rules\":false}")]
        [DataRow("{\"type\":\"modelGraph\"}")]
        [DataRow("{\"type\":\"modelGraph\",\"node\":\"C:\\\\AOSService\\\\x.xml\"}")]
        [DataRow("{\"type\":\"modelGraph\",\"node\":\"file:Suite\"}")]
        [DataRow("{\"type\":\"openDescriptor\",\"node\":\"model:A/B/C\"}")]
        public void Rejects_InvalidPerformanceAndModelMessages(string json)
        {
            Assert.IsFalse(BridgeProtocol.TryParse(json, out _, out var error));
            Assert.IsNotNull(error);
        }

        [TestMethod]
        public void Rejects_TooLongFlowPath()
        {
            var ids = string.Join(",", Enumerable.Range(0, BridgeProtocol.MaxPathLength + 1).Select(i => "\"/Classes/C" + i + "/Methods/m\""));
            Assert.IsFalse(BridgeProtocol.TryParse("{\"type\":\"flowPath\",\"ids\":[" + ids + "]}", out _, out _));
        }

        [TestMethod]
        public void Rejects_MoreThanTwentyComponents()
        {
            var ids = string.Join(",", Enumerable.Range(0, BridgeProtocol.MaxComponents + 1).Select(i => "\"/Tables/T" + i + "\""));
            Assert.IsFalse(BridgeProtocol.TryParse("{\"type\":\"relations\",\"ids\":[" + ids + "]}", out _, out _));
        }

        [TestMethod]
        public void GraphPayload_IncludesAccess()
        {
            var graph = new AnalysisGraph { FocusId = "/Classes/A/Methods/b" };
            graph.Nodes.Add(new GraphNode { Id = "/Classes/A/Methods/b", Label = "b", Access = "protected" });
            graph.Nodes.Add(new GraphNode { Id = "/Classes/A/Methods/c", Label = "c", Access = string.Empty });

            var nodes = (List<Dictionary<string, object>>)GraphPayload.Create("graph", graph)["nodes"];

            Assert.AreEqual("protected", nodes[0]["access"]);
            Assert.AreEqual(string.Empty, nodes[1]["access"]);
        }

        [TestMethod]
        public void StructurePayload_UsesClientNames()
        {
            var map = new StructureMap { FocusId = "/Classes/A", SelectedId = "/Classes/A/Methods/run" };
            map.Root = new StructureNode
            {
                Id = "/Classes/A", Label = "A", Kind = "element",
                Children = new List<StructureNode>
                {
                    new StructureNode { Id = "/Classes/A/Methods/run", Label = "run", Code = new[] { "void run()", "{" }, CodeLines = 9, HasSource = true, Calls = 2 },
                },
            };
            var payload = StructurePayload.Create(map, "db");
            Assert.AreEqual("structure", payload["type"]);
            Assert.AreEqual("/Classes/A/Methods/run", payload["selected"]);
            var root = (Dictionary<string, object>)payload["root"];
            var child = ((List<Dictionary<string, object>>)root["children"])[0];
            Assert.AreEqual(9, child["codeLines"]);
            Assert.AreEqual(2, child["calls"]);
            Assert.IsNull(child["children"], "children that are not loaded serialize as null");

            var calls = StructurePayload.Calls(7, null, "boom");
            Assert.AreEqual(7, calls["instance"]);
            Assert.AreEqual("boom", calls["error"]);
            Assert.AreEqual(0, ((System.Collections.IList)calls["items"]).Count);
        }

        [TestMethod]
        public void Rejects_OversizedMessages()
        {
            var json = "{\"type\":\"search\",\"query\":\"" + new string('a', BridgeProtocol.MaxMessageLength) + "\"}";
            Assert.IsFalse(BridgeProtocol.TryParse(json, out _, out _));
        }

        [TestMethod]
        public void Open_DropsUnsafeOptionalFields()
        {
            Assert.IsTrue(BridgeProtocol.TryParse("{\"type\":\"open\",\"id\":\"/Classes/A/Methods/b\",\"line\":-5,\"callTarget\":\"<script>\"}", out var m, out _));
            Assert.IsNull(m.Line);
            Assert.IsNull(m.CallTarget);
        }

        [TestMethod]
        public void GraphPayload_UsesClientNames()
        {
            var graph = new AnalysisGraph { FocusId = "/Classes/A/Methods/b" };
            graph.Nodes.Add(new GraphNode { Id = "/Classes/A/Methods/b", Label = "b", Relation = Relation.ChainOfCommand });
            graph.Edges.Add(new GraphEdge { Id = "e", Source = "x", Target = "y", Kind = EdgeKind.EventHandler, Confidence = Confidence.Derived });
            var payload = GraphPayload.Create("graph", graph);
            var json = BridgeProtocol.Serialize(payload);
            StringAssert.Contains(json, "\"rel\":\"coc\"");
            StringAssert.Contains(json, "\"kind\":\"handler\"");
            StringAssert.Contains(json, "\"conf\":\"derived\"");
            Assert.IsTrue(((System.Collections.IList)payload["nodes"]).Cast<object>().Any());
        }
    }
}
