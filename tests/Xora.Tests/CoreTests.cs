using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Core;
using Xora.Environment;
using Xora.XRef;

namespace Xora.Tests
{
    [TestClass]
    public class ElementPathTests
    {
        [TestMethod]
        public void Parse_ClassMethod()
        {
            var path = ElementPath.Parse("/Classes/SalesFormLetter/Methods/run");
            Assert.AreEqual("Class", path.ElementKind);
            Assert.AreEqual("SalesFormLetter", path.ElementName);
            Assert.AreEqual("run", path.MethodName);
            Assert.AreEqual("/Classes/SalesFormLetter", path.OwnerPath);
            Assert.AreEqual("SalesFormLetter.run", path.Display);
        }

        [TestMethod]
        public void Parse_FormControlMethod()
        {
            var path = ElementPath.Parse("/Forms/CustTable/Controls/AddressBooks/Methods/jumpRef");
            Assert.AreEqual("Form", path.ElementKind);
            Assert.AreEqual("AddressBooks", path.InnerOwnerName);
            Assert.AreEqual("/Forms/CustTable/Controls/AddressBooks", path.OwnerPath);
            Assert.AreEqual("/Forms/CustTable", path.ElementRootPath);
            Assert.AreEqual("CustTable › AddressBooks.jumpRef", path.Display);
        }

        [TestMethod]
        public void Parse_ElementWithoutMethod()
        {
            var path = ElementPath.Parse("/Classes/SalesFormLetter");
            Assert.IsFalse(path.IsMethod);
            Assert.AreEqual("SalesFormLetter", path.Display);
        }

        [DataTestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("Classes/X/Methods/m")]
        [DataRow("/Classes/X'; DROP TABLE Names;--/Methods/m")]
        [DataRow("/Classes/X/Methods/m<script>")]
        [DataRow("/Classes")]
        public void IsValid_RejectsMalformedPaths(string value)
        {
            Assert.IsFalse(ElementPath.IsValid(value));
        }

        [TestMethod]
        public void IsValid_RejectsOverlongPaths()
        {
            Assert.IsFalse(ElementPath.IsValid("/Classes/" + new string('a', 460)));
        }

        [TestMethod]
        public void ForMethod_BuildsPaths()
        {
            Assert.AreEqual("/Tables/CustTable/Methods/insert", ElementPath.ForMethod("Table", "CustTable", "insert"));
            Assert.AreEqual("/Forms/F/Controls/C/Methods/clicked", ElementPath.ForMethod("Form", "F", "clicked", "Controls", "C"));
        }
    }

    [TestClass]
    public class XRefSqlTests
    {
        private static readonly Regex Forbidden = new Regex(
            @"\b(INSERT|UPDATE|DELETE|MERGE|EXEC|EXECUTE|DROP|ALTER|CREATE|TRUNCATE|GRANT|REVOKE|DENY|BACKUP|RESTORE|DBCC|INTO)\b",
            RegexOptions.IgnoreCase);

        [TestMethod]
        public void AllStatements_AreReadOnlySelects()
        {
            var statements = typeof(XRefSql).GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => f.FieldType == typeof(string)).Select(f => (string)f.GetValue(null))
                .Concat(new[]
                {
                    XRefSql.Resolve(3),
                    XRefSql.Links(true, 2, 2, 2, false),
                    XRefSql.Links(false, 2, 0, 0, true),
                    XRefSql.CoLocatedAttributes(true, 2, 3),
                    XRefSql.CoLocatedAttributes(false, 2, 3),
                    XRefSql.Extensions(2, 2),
                    XRefSql.Extensions(1, 0),
                    XRefSql.ElementLinks(true, 2),
                    XRefSql.ElementLinks(false, 2),
                    XRefSql.HandlerIndex(8),
                    XRefSql.SearchElements(3),
                    XRefSql.ReferencesBetween(2, 3),
                    XRefSql.Referencing(3),
                    XRefSql.NamesEndingWith(4),
                })
                .Where(s => s != XRefSql.Preamble)
                .ToList();

            Assert.IsTrue(statements.Count >= 17);
            foreach (var sql in statements)
            {
                StringAssert.StartsWith(sql, XRefSql.Preamble);
                var body = sql.Substring(XRefSql.Preamble.Length);
                Assert.IsTrue(body.StartsWith("SELECT") || body.StartsWith("WITH"), body);
                Assert.IsFalse(Forbidden.IsMatch(body), "Write or DDL keyword in: " + body);
                Assert.IsFalse(body.Contains("'") && body.Replace("N'", string.Empty).Contains("';"), "no literal concatenation");
            }
        }

        [TestMethod]
        public void EscapeLike_EscapesWildcards()
        {
            Assert.AreEqual(@"Sales\_Form\%x\[y", XRefSql.EscapeLike("Sales_Form%x[y"));
        }

        [DataTestMethod]
        [DataRow("SalesFormLetter.run", "SalesFormLetter", "run")]
        [DataRow("SalesFormLetter::run()", "SalesFormLetter", "run")]
        [DataRow("SalesFormLetter", "SalesFormLetter", null)]
        [DataRow(".postInvoice", null, "postInvoice")]
        public void MethodSearchQuery_Parses(string input, string element, string method)
        {
            var query = MethodSearchQuery.Parse(input);
            Assert.AreEqual(element, query.ElementPrefix);
            Assert.AreEqual(method, query.MethodPrefix);
        }

        [DataTestMethod]
        [DataRow("")]
        [DataRow("a'b")]
        [DataRow(".ab")]
        [DataRow("x;drop")]
        public void MethodSearchQuery_RejectsUnsafeOrShortInput(string input)
        {
            Assert.IsNull(MethodSearchQuery.Parse(input));
        }
    }

    [TestClass]
    public class EnvironmentDetectorTests
    {
        [TestMethod]
        public void ReadLegacyConfig_ReadsXRefSettings()
        {
            var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "XoraTest_" + Guid.NewGuid().ToString("N")));
            try
            {
                var config = Path.Combine(dir.FullName, "DynamicsDevConfig.xml");
                File.WriteAllText(config,
                    "<?xml version=\"1.0\"?><DynamicsDevConfig xmlns=\"http://schemas.microsoft.com/dynamics/2012/03/development/configuration\">" +
                    "<CrossReferencesDatabaseName>DYNAMICSXREFDB</CrossReferencesDatabaseName><CrossReferencesDbServerName>localhost</CrossReferencesDbServerName></DynamicsDevConfig>");
                var packages = Directory.CreateDirectory(Path.Combine(dir.FullName, "PackagesLocalDirectory")).FullName;

                var env = new DevelopmentEnvironment();
                EnvironmentDetector.ReadLegacyConfig(env, config, new string[0], new[] { packages });

                Assert.AreEqual(EnvironmentKind.Legacy, env.Kind);
                Assert.AreEqual("DYNAMICSXREFDB", env.XRefDatabase);
                Assert.AreEqual("localhost", env.XRefServer);
                CollectionAssert.AreEqual(new[] { packages }, env.MetadataRoots);
            }
            finally
            {
                dir.Delete(true);
            }
        }

        [TestMethod]
        public void ReadUdeConfig_ReadsLenientJson()
        {
            var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "XoraTest_" + Guid.NewGuid().ToString("N")));
            try
            {
                var custom = Directory.CreateDirectory(Path.Combine(dir.FullName, "Custom")).FullName;
                var system = Directory.CreateDirectory(Path.Combine(dir.FullName, "PackagesLocalDirectory")).FullName;
                var json = Path.Combine(dir.FullName, "MyConfig_10.0.2015.json");
                File.WriteAllText(json,
                    "{\"ModelStoreFolder\":\"" + custom.Replace("\\", "\\\\") + "\",\"ReferencePackagesPaths\":[\"" + system.Replace("\\", "\\\\") + "\"]," +
                    "\"CrossReferencesDatabaseName\":\"XRef_MyConfig\",\"CrossReferencesDbServerName\":\"(localdb)\\\\.\"}");

                var env = new DevelopmentEnvironment();
                EnvironmentDetector.ReadUdeConfig(env, json);

                Assert.AreEqual(EnvironmentKind.UnifiedDeveloperExperience, env.Kind);
                Assert.AreEqual("MyConfig", env.ConfigurationName);
                Assert.AreEqual("XRef_MyConfig", env.XRefDatabase);
                Assert.AreEqual(@"(localdb)\.", env.XRefServer);
                CollectionAssert.AreEqual(new[] { custom, system }, env.MetadataRoots);
            }
            finally
            {
                dir.Delete(true);
            }
        }

        [TestMethod]
        public void Overrides_ReplaceDetectedValues()
        {
            var env = new DevelopmentEnvironment { XRefServer = "a", XRefDatabase = "b" };
            EnvironmentDetector.ApplyOverrides(env, new EnvironmentOverrides { XRefServer = "srv", XRefDatabase = "db" });
            Assert.AreEqual("srv", env.XRefServer);
            Assert.AreEqual("db", env.XRefDatabase);
        }
    }
}
