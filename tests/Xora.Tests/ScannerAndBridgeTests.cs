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
