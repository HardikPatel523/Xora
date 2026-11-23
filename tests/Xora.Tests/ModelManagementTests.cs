using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Ude;
using Xora.Ude.Bridge;
using Xora.Ude.Deployment;
using Xora.Ude.Models;
using Xora.Ude.Pac;
using Xora.Ude.Packaging;

namespace Xora.Tests
{
    [TestClass]
    public sealed class ModelStoreTests
    {
        private string root;
        private string store;

        [TestInitialize]
        public void Init()
        {
            root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "xora-models-" + Guid.NewGuid().ToString("N").Substring(0, 8))).FullName;
            store = Path.Combine(root, "PackagesLocalDirectory");
            Directory.CreateDirectory(Path.Combine(store, "Bin"));
            File.WriteAllText(Path.Combine(store, "Bin", "ModelUtil.exe"), "tool");
        }

        [TestCleanup]
        public void Cleanup() => Directory.Delete(root, true);

        /// <summary>An .axmodel with the real layout (ModelUtil 7.0 export): PackageManifest.xml + Static/Package/Descriptor/Model.xml.</summary>
        private string AxModel(string model, string package)
        {
            var file = Path.Combine(root, model + ".axmodel");
            using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
            {
                using (var w = new StreamWriter(zip.CreateEntry("PackageManifest.xml").Open()))
                {
                    w.Write("<PackageManifest/>");
                }

                using (var w = new StreamWriter(zip.CreateEntry("Static/" + package + "/Descriptor/" + model + ".xml").Open()))
                {
                    w.Write("<?xml version=\"1.0\" encoding=\"utf-8\"?><AxModelInfo xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\"><DisplayName>Contoso Core</DisplayName><Layer>14</Layer><ModelModule>" + package +
                            "</ModelModule><Name>" + model + "</Name><Publisher>Contoso</Publisher><VersionBuild>0</VersionBuild><VersionMajor>1</VersionMajor><VersionMinor>2</VersionMinor><VersionRevision>3</VersionRevision></AxModelInfo>");
                }
            }

            return file;
        }

        private void Install(string model, string package)
        {
            Directory.CreateDirectory(Path.Combine(store, package, "Descriptor"));
            File.WriteAllText(Path.Combine(store, package, "Descriptor", model + ".xml"), "<AxModelInfo/>");
        }

        [TestMethod]
        public void ReadModelFile_ReadsTheDescriptor()
        {
            var info = ModelStore.ReadModelFile(AxModel("ContosoCore", "Contoso"));
            Assert.AreEqual("ContosoCore", info.Name);
            Assert.AreEqual("Contoso", info.Package);
            Assert.AreEqual("Contoso Core", info.DisplayName);
            Assert.AreEqual("Contoso", info.Publisher);
            Assert.AreEqual("1.2.0.3", info.Version);
            Assert.AreEqual(14, info.Layer);

            var notZip = Path.Combine(root, "x.axmodel");
            File.WriteAllText(notZip, "nope");
            Assert.ThrowsException<ModelOperationException>(() => ModelStore.ReadModelFile(notZip));
        }

        [TestMethod]
        public async Task Import_VerifiesTheStore_NotTheExitCode()
        {
            var info = ModelStore.ReadModelFile(AxModel("ContosoCore", "Contoso"));

            // ModelUtil really exits 0 when it refuses an existing model; Xora reads the text and the store.
            var refusing = new FakeModelUtil { Lines = { "A Model with the same name already exists in the Metadata Store. Please delete the existing model if you want to install this model." } };
            var ex = await Assert.ThrowsExceptionAsync<ModelOperationException>(() => new ModelStore(refusing, store).ImportAsync(info, null, CancellationToken.None));
            StringAssert.Contains(ex.Message, "already exists");

            var silent = new FakeModelUtil { Lines = { "Installation Finished Successfully" } };
            ex = await Assert.ThrowsExceptionAsync<ModelOperationException>(() => new ModelStore(silent, store).ImportAsync(info, null, CancellationToken.None));
            StringAssert.Contains(ex.Message, "Import failed", "no descriptor appeared, so it is not a success");

            var working = new FakeModelUtil { Lines = { "Installation Finished Successfully" }, OnRun = r => Install("ContosoCore", "Contoso") };
            await new ModelStore(working, store).ImportAsync(info, null, CancellationToken.None);
            CollectionAssert.AreEqual(new[] { "-import", "-metadatastorepath=" + store, "-file=" + info.File }, working.Calls.Single().Arguments.ToList());

            ex = await Assert.ThrowsExceptionAsync<ModelOperationException>(() => new ModelStore(working, store).ImportAsync(info, null, CancellationToken.None));
            StringAssert.Contains(ex.Message, "already installed");
        }

        [TestMethod]
        public async Task Delete_RunsInteractively_AndNeedsTheDescriptorGone()
        {
            Install("ContosoCore", "Contoso");
            var declined = new FakeModelUtil();
            var ex = await Assert.ThrowsExceptionAsync<ModelOperationException>(() => new ModelStore(declined, store).DeleteAsync("ContosoCore", "Contoso", CancellationToken.None));
            StringAssert.Contains(ex.Message, "not deleted");
            Assert.IsTrue(declined.Calls.Single().Interactive, "the developer answers ModelUtil's own confirmation");

            var answered = new FakeModelUtil { OnRun = r => File.Delete(Path.Combine(store, "Contoso", "Descriptor", "ContosoCore.xml")) };
            await new ModelStore(answered, store).DeleteAsync("ContosoCore", "Contoso", CancellationToken.None);
            CollectionAssert.AreEqual(new[] { "-delete", "-metadatastorepath=" + store, "-modelname=ContosoCore" }, answered.Calls.Single().Arguments.ToList());
        }

        [TestMethod]
        public async Task Export_MovesTheFileWhereAsked()
        {
            var util = new FakeModelUtil { OnRun = r => File.WriteAllText(Path.Combine(r.Arguments.Single(a => a.StartsWith("-outputpath=", StringComparison.Ordinal)).Substring(12), "ContosoCore-Contoso.axmodel"), "model") };
            var target = Path.Combine(root, "out", "ContosoCore.axmodel");
            var file = await new ModelStore(util, store).ExportAsync("ContosoCore", target, null, CancellationToken.None);
            Assert.AreEqual(target, file);
            Assert.AreEqual("model", File.ReadAllText(target));
        }

        [TestMethod]
        public void LockedFiles_AndFindPackage()
        {
            Install("ContosoCore", "Contoso");
            Assert.AreEqual("Contoso", new ModelStore(new FakeModelUtil(), store).FindPackage("ContosoCore"));
            Directory.CreateDirectory(Path.Combine(store, "Contoso", "bin"));
            var dll = Path.Combine(store, "Contoso", "bin", "Dynamics.AX.Contoso.dll");
            File.WriteAllText(dll, "x");
            var modelStore = new ModelStore(new FakeModelUtil(), store);
            Assert.AreEqual(0, modelStore.LockedFiles("Contoso").Count);
            using (new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                CollectionAssert.AreEqual(new[] { "Dynamics.AX.Contoso.dll" }, modelStore.LockedFiles("Contoso"));
            }
        }

        [TestMethod]
        public void Bridge_ModelMessages()
        {
            Assert.IsTrue(UdeBridge.TryParse("{\"type\":\"modelDelete\",\"model\":\"ContosoCore\",\"confirm\":\"ContosoCore\"}", out var m, out var e), e);
            Assert.AreEqual("ContosoCore", m.Model);
            Assert.AreEqual("ContosoCore", m.Text);
            Assert.IsFalse(UdeBridge.TryParse("{\"type\":\"modelExport\",\"model\":\"..\\\\x\"}", out _, out e));
            Assert.IsTrue(UdeBridge.TryParse("{\"type\":\"modelImport\",\"replace\":true,\"confirm\":\"ContosoCore\"}", out m, out e), e);
            Assert.IsTrue(m.Replace);
            Assert.IsTrue(UdeBridge.TryParse("{\"type\":\"modelImportPick\"}", out _, out e), e);
        }

        private sealed class FakeModelUtil : IProcessRunner
        {
            public List<string> Lines { get; } = new List<string>();

            public Action<ProcessRequest> OnRun { get; set; }

            public List<ProcessRequest> Calls { get; } = new List<ProcessRequest>();

            public Task<ProcessResult> RunAsync(ProcessRequest request, Action<string> onLine, CancellationToken cancellationToken)
            {
                Calls.Add(request);
                OnRun?.Invoke(request);
                var result = new ProcessResult();
                foreach (var line in Lines)
                {
                    result.Lines.Add(line);
                    onLine?.Invoke(line);
                }

                return Task.FromResult(result);
            }
        }
    }

    [TestClass]
    public sealed class BuildFirstTests
    {
        private const string Tenant = "11111111-aaaa-bbbb-cccc-000000000001";

        private sealed class FakeBuilder : IModelBuilder
        {
            public bool Succeed { get; set; } = true;

            public List<string> Built { get; } = new List<string>();

            public Task<ModelBuildResult> BuildAsync(string model, IReadOnlyList<string> projectFiles, Action<string> log, CancellationToken cancellationToken)
            {
                Built.AddRange(projectFiles);
                log("building " + model);
                return Task.FromResult(Succeed
                    ? new ModelBuildResult { Succeeded = true, Summary = projectFiles.Count + " projects built" }
                    : new ModelBuildResult { Problem = "The build of Contoso.Core failed." });
            }
        }

        private static string Packages(string root)
        {
            var packages = Path.Combine(root, "PackagesLocalDirectory");
            Directory.CreateDirectory(Path.Combine(packages, "Contoso", "bin"));
            File.WriteAllText(Path.Combine(packages, "Contoso", "bin", "Dynamics.AX.Contoso.dll"), "bin");
            Directory.CreateDirectory(Path.Combine(packages, "Bin"));
            foreach (var tool in InstalledModelPackager.RequiredTools)
            {
                File.WriteAllText(Path.Combine(packages, "Bin", tool), "tool");
            }

            return packages;
        }

        private static DeploymentRecord Run(UdeFixture f, FakeBuilder builder, IProcessRunner tools, out FakePac pac)
        {
            File.WriteAllText(f.PacPath + ".config", "<configuration/>");
            pac = new FakePac { UnifiedMode = true };
            var tenants = new FakeTenants();
            var a = f.AddEnvironment(pac, tenants, "A", "https://a.crm.dynamics.com/", Tenant, "dev@a.com");
            var cli = new PacCli(pac, () => f.PacPath, f.Store.Folder);
            var orchestrator = new DeploymentOrchestrator(f.Store, cli, new IUdeDeploymentProvider[] { new PacDeploymentProvider(cli, tenants) }, new InstalledModelPackager(tools)) { Builder = builder };
            orchestrator.Start(new DeploymentRequest
            {
                Model = "Contoso", Package = "Contoso", PackagesRoot = Packages(f.Root), Source = PackageSource.InstalledModel,
                Mode = DeploymentMode.Full, TargetIds = { a.Id }, BuildFirst = true, ProjectFiles = { @"C:\src\Contoso.Core\Contoso.Core.rnrproj" },
            });
            var until = DateTime.UtcNow.AddSeconds(20);
            while (orchestrator.IsRunning && DateTime.UtcNow < until)
            {
                Thread.Sleep(20);
            }

            cli.Dispose();
            return orchestrator.Current;
        }

        [TestMethod]
        public void BuildSucceeds_ThenPackagesAndDeploys()
        {
            using (var f = new UdeFixture())
            {
                var builder = new FakeBuilder();
                var tools = new PackagingTools();
                var record = Run(f, builder, tools, out var pac);
                Assert.AreEqual(DeploymentState.Succeeded, record.State, record.Error);
                CollectionAssert.AreEqual(new[] { "build", "package" }, record.Stages.Select(s => s.Key).ToList());
                Assert.IsTrue(record.Stages.All(s => s.State == StageState.Done));
                Assert.AreEqual(1, builder.Built.Count);
                Assert.AreEqual(2, tools.Calls, "packaged after the build");
                StringAssert.Contains(File.ReadAllText(record.LogFile), "Build succeeded");
            }
        }

        [TestMethod]
        public void BuildFails_NothingIsPackagedOrDeployed()
        {
            using (var f = new UdeFixture())
            {
                var tools = new PackagingTools();
                var record = Run(f, new FakeBuilder { Succeed = false }, tools, out var pac);
                Assert.AreEqual(DeploymentState.Failed, record.State);
                Assert.AreEqual(StageState.Failed, record.Stages[0].State);
                Assert.AreEqual(StageState.Skipped, record.Stages[1].State);
                Assert.AreEqual(0, tools.Calls);
                Assert.IsFalse(pac.Calls.Any(c => c.StartsWith("package deploy", StringComparison.Ordinal)));
                Assert.AreEqual(DeploymentState.Skipped, record.Targets[0].State);
                StringAssert.Contains(record.Error, "build of Contoso.Core failed");
            }
        }

        [TestMethod]
        public void BuildsFirst_OnlyForInstalledModelsWithProjects()
        {
            var request = new DeploymentRequest { Source = PackageSource.InstalledModel, BuildFirst = true, Mode = DeploymentMode.Full };
            Assert.IsFalse(DeploymentOrchestrator.BuildsFirst(request), "no project in the open solution");
            request.ProjectFiles.Add("a.rnrproj");
            Assert.IsTrue(DeploymentOrchestrator.BuildsFirst(request));
            request.BuildFirst = false;
            Assert.IsFalse(DeploymentOrchestrator.BuildsFirst(request));
            Assert.IsFalse(DeploymentOrchestrator.BuildsFirst(new DeploymentRequest { Source = PackageSource.ExistingPackage, BuildFirst = true, ProjectFiles = { "a.rnrproj" } }));
        }

        /// <summary>Scripted packaging tools that count their runs.</summary>
        private sealed class PackagingTools : IProcessRunner
        {
            public int Calls;

            public Task<ProcessResult> RunAsync(ProcessRequest request, Action<string> onLine, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Calls);
                var args = request.Arguments.ToList();
                if (request.FileName.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllText(args[args.IndexOf("-Output") + 1], "lcs");
                }
                else
                {
                    var output = args.Single(a => a.StartsWith("-outputpath=", StringComparison.Ordinal)).Substring("-outputpath=".Length);
                    Directory.CreateDirectory(Path.Combine(output, "PackageAssets"));
                    File.WriteAllText(Path.Combine(output, "TemplatePackage.dll"), "pd");
                    File.WriteAllText(Path.Combine(output, "PackageAssets", "contoso_managed.zip"), "s");
                }

                return Task.FromResult(new ProcessResult());
            }
        }
    }
}
