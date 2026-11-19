using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Analysis.Models;
using Xora.Metadata;

namespace Xora.Tests
{
    [TestClass]
    public class ModelDependencyTests
    {
        /// <summary>
        /// Platform (Microsoft) ← Suite (Microsoft, 2 models) ← Custom ← CustomExt; Custom also references Missing;
        /// CycleA ↔ CycleB; model name "Shared" exists in two packages; Broken has an unreadable descriptor.
        /// </summary>
        private static MetadataFixture Build()
        {
            var f = new MetadataFixture();
            f.Descriptor("Platform", "Platform", publisher: "Microsoft Corporation");
            f.Descriptor("Suite", "Foundation", publisher: "Microsoft Corporation", modules: new[] { "Platform" });
            f.Descriptor("Suite", "Tax Integration", publisher: "Microsoft Corporation", modules: new[] { "Suite", "Platform" });
            f.Descriptor("Custom", "Custom", modules: new[] { "Suite", "Platform", "Missing" });
            f.Descriptor("CustomExt", "CustomExt", modules: new[] { "Custom" }, models: new[] { "Custom" });
            f.Descriptor("CycleA", "CycleA", modules: new[] { "CycleB" });
            f.Descriptor("CycleB", "CycleB", modules: new[] { "CycleA" });
            f.Descriptor("SharedOne", "Shared");
            f.Descriptor("SharedTwo", "Shared");
            f.Descriptor("Broken", "Broken");
            File.WriteAllText(Path.Combine(f.Root, "Broken", "Descriptor", "Broken.xml"), "<AxModelInfo><Name>Broken");
            return f;
        }

        [TestMethod]
        public void Descriptors_AreReadWithReferencesAndProvenance()
        {
            using (var f = Build())
            {
                var catalog = f.Catalog();
                var custom = catalog.FindModels("Custom").Single();
                CollectionAssert.AreEqual(new[] { "Suite", "Platform", "Missing" }, custom.ModuleReferences);
                Assert.AreEqual("Custom", custom.ModelModule);
                Assert.IsTrue(custom.DescriptorFile.EndsWith(Path.Combine("Custom", "Descriptor", "Custom.xml")));
                Assert.AreEqual(2, catalog.Find("Suite").Models.Count);
                Assert.IsTrue(catalog.Issues.Any(i => i.Package == "Broken" && i.Message.StartsWith("Unreadable")));

                var service = new ModelDependencyService(catalog);
                var graph = service.Query(new DependencyGraphRequest { Selected = ModelDependencyService.ModelId("Custom", "Custom"), Dependencies = true });
                var edge = graph.Edges.Single(e => e.Source == "model:Custom/Custom" && e.Target == "package:Suite");
                Assert.AreEqual("references", edge.Kind);
                var evidence = edge.Evidence.Single();
                Assert.AreEqual("ModuleReferences", evidence.Element);
                Assert.AreEqual("Suite", evidence.Value);
                Assert.AreEqual(custom.DescriptorFile, evidence.DescriptorFile);
            }
        }

        [TestMethod]
        public void Direction_DirectDependenciesAndDependents()
        {
            using (var f = Build())
            {
                var service = new ModelDependencyService(f.Catalog());
                var deps = service.Query(new DependencyGraphRequest { Selected = "model:Custom/Custom", Dependencies = true });
                CollectionAssert.AreEquivalent(new[] { "model:Custom/Custom", "package:Custom", "package:Suite", "package:Platform", "missing:Missing" }, deps.Nodes.Select(n => n.Id).ToArray());
                Assert.IsTrue(deps.Edges.All(e => e.Kind == "contains" || e.Source == "model:Custom/Custom"), "arrows point from the dependent to what it depends on");

                var dependents = service.Query(new DependencyGraphRequest { Selected = "model:Custom/Custom", Dependencies = false });
                CollectionAssert.AreEquivalent(new[] { "model:Custom/Custom", "package:Custom", "model:CustomExt/CustomExt" }, dependents.Nodes.Select(n => n.Id).ToArray());
                Assert.IsTrue(dependents.Edges.Any(e => e.Source == "model:CustomExt/CustomExt" && e.Target == "package:Custom" && e.Kind == "references"));
                Assert.IsTrue(dependents.Edges.Any(e => e.Source == "model:CustomExt/CustomExt" && e.Target == "model:Custom/Custom" && e.Kind == "references model"));
                Assert.IsTrue(dependents.Nodes.Single(n => n.Id == "model:CustomExt/CustomExt").IsCustom);
            }
        }

        [TestMethod]
        public void Transitive_ReverseTraversal_AndPackageLevelEdges()
        {
            using (var f = Build())
            {
                var service = new ModelDependencyService(f.Catalog());
                var platformDependents = service.Query(new DependencyGraphRequest { Selected = "package:Platform", Dependencies = false, Transitive = true });
                var ids = platformDependents.Nodes.Select(n => n.Id).ToList();
                CollectionAssert.IsSubsetOf(new[] { "model:Suite/Foundation", "model:Suite/Tax Integration", "model:Custom/Custom", "package:Suite", "package:Custom", "package:CustomExt" }, ids);
                Assert.AreEqual(2, platformDependents.Nodes.Single(n => n.Id == "package:CustomExt").Depth, "Platform ← Custom (model, 1) ← CustomExt (package, 2)");
                Assert.IsFalse(ids.Contains("package:CycleA"));

                var suiteDeps = service.Query(new DependencyGraphRequest { Selected = "package:Suite", Dependencies = true });
                Assert.IsTrue(suiteDeps.Nodes.Any(n => n.Id == "model:Suite/Tax Integration" && n.Depth == 0), "a package shows its models");
                Assert.IsFalse(suiteDeps.Edges.Any(e => e.Source == "package:Suite" && e.Target == "package:Suite"), "a model referencing its own package is no package dependency");
                var derived = new ModelDependencyService(f.Catalog()).Query(new DependencyGraphRequest { Selected = "package:CustomExt", Dependencies = true, Transitive = true });
                var packageEdge = derived.Edges.Single(e => e.Source == "package:Custom" && e.Target == "package:Suite");
                Assert.AreEqual("depends on", packageEdge.Kind);
                Assert.AreEqual("Custom", packageEdge.Evidence.Single().Model, "package edge derived from the model descriptor");
                Assert.AreEqual(3, derived.HiddenEdges, "model Custom → Suite and → Platform, package Suite → Platform: already reached; only the first path is drawn");
                Assert.IsFalse(derived.Edges.Any(e => e.Source == "model:Custom/Custom" && e.Target == "package:Suite"));
                Assert.IsTrue(derived.Notices.Any(n => n.Contains("only the first path to each item is drawn")));
                Assert.IsTrue(derived.Notices.Any(n => n.Contains("not installed")), "Missing is referenced by Custom");
            }
        }

        [TestMethod]
        public void Cycles_MissingAndAmbiguousReferences_AreFlagged()
        {
            using (var f = Build())
            {
                var service = new ModelDependencyService(f.Catalog());
                var cycle = service.Query(new DependencyGraphRequest { Selected = "package:CycleA", Dependencies = true, Transitive = true });
                Assert.AreEqual(1, cycle.Cycles.Count);
                StringAssert.Contains(cycle.Cycles[0], "CycleA → CycleB → CycleA");
                Assert.IsTrue(cycle.Edges.Where(e => e.Kind == "depends on").All(e => e.InCycle));
                Assert.IsTrue(cycle.Nodes.Where(n => n.Kind == "package").All(n => n.InCycle));

                var missing = service.Node("missing:Missing");
                Assert.AreEqual("missing", missing.Kind);
                StringAssert.Contains(missing.Flags.Single(), "not installed");
                Assert.IsTrue(service.Issues.Any(i => i.StartsWith("Unresolved reference: Missing")));

                Assert.IsTrue(service.Issues.Any(i => i.Contains("Model name Shared exists in 2 packages")));
                Assert.IsNull(service.Resolve("Nope", out var nope));
                StringAssert.Contains(nope, "not an installed model or package");
                service.Resolve("Shared", out var ambiguous);
                StringAssert.Contains(ambiguous, "ambiguous");
                Assert.AreEqual("model:Custom/Custom", service.Resolve("Custom", out _), "a unique model name wins");
            }
        }

        [TestMethod]
        public void LargeGraphs_AreBoundedAndSayTheyWereTruncated()
        {
            using (var f = new MetadataFixture())
            {
                f.Descriptor("Core", "Core", publisher: "Microsoft Corporation");
                for (var i = 0; i < 30; i++)
                {
                    f.Descriptor("Leaf" + i, "Leaf" + i, modules: new[] { "Core" });
                }

                var graph = new ModelDependencyService(f.Catalog()).Query(new DependencyGraphRequest { Selected = "package:Core", Dependencies = false, MaxNodes = 10 });
                Assert.IsTrue(graph.Truncated);
                Assert.AreEqual(10, graph.Nodes.Count);
                Assert.AreEqual(21, graph.Omitted);
                StringAssert.Contains(graph.Notices.Single(), "more are reachable");
            }
        }

        [TestMethod]
        public void MissingRoots_AreReported()
        {
            var catalog = ModelCatalog.Load(new[] { Path.Combine(Path.GetTempPath(), "xora-no-such-root-" + Guid.NewGuid().ToString("N")) });
            Assert.AreEqual(1, catalog.MissingRoots.Count);
            Assert.AreEqual(0, catalog.Packages.Count);
        }
    }
}
