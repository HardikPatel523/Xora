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

            public Task<ModelBuildResult> BuildAsync(DeploymentRequest request, Action<string> log, CancellationToken cancellationToken)
            {
                Built.Add(request.Package);
                log("building " + request.Package);
                return Task.FromResult(Succeed
                    ? new ModelBuildResult { Succeeded = true, Summary = request.Package + " built" }
                    : new ModelBuildResult { Problem = "The build of Contoso failed." });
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
                Mode = DeploymentMode.Full, TargetIds = { a.Id }, ProjectFiles = { @"C:\src\Contoso.Core\Contoso.Core.rnrproj" },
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
                StringAssert.Contains(record.Error, "build of Contoso failed");
            }
        }

        [TestMethod]
        public void InstalledModels_AlwaysBuild_WhenABuildIsAvailable()
        {
            var request = new DeploymentRequest { Source = PackageSource.InstalledModel, Mode = DeploymentMode.Full };
            Assert.IsTrue(DeploymentOrchestrator.BuildsFirst(request, modelBuildAvailable: true), "Microsoft's model build needs no project");
            Assert.IsFalse(DeploymentOrchestrator.BuildsFirst(request, modelBuildAvailable: false), "nothing to build with");
            request.ProjectFiles.Add("a.rnrproj");
            Assert.IsTrue(DeploymentOrchestrator.BuildsFirst(request, modelBuildAvailable: false), "Visual Studio project fallback");
            Assert.IsFalse(DeploymentOrchestrator.BuildsFirst(new DeploymentRequest { Source = PackageSource.ExistingPackage, ProjectFiles = { "a.rnrproj" } }, true));
            Assert.IsFalse(DeploymentOrchestrator.BuildsFirst(new DeploymentRequest { Source = PackageSource.InstalledModel, Mode = DeploymentMode.SyncOnly }, true));
        }

        [TestMethod]
        public void NeverBuiltModel_CanBeDeployed_WhenItCanBeBuilt()
        {
            using (var f = new UdeFixture())
            {
                var packages = Path.Combine(f.Root, "PackagesLocalDirectory");
                Directory.CreateDirectory(Path.Combine(packages, "Fresh", "Descriptor"));
                File.WriteAllText(Path.Combine(packages, "Fresh", "Descriptor", "Fresh.xml"), "<AxModelInfo/>");
                Directory.CreateDirectory(Path.Combine(packages, "Bin"));
                foreach (var tool in InstalledModelPackager.RequiredTools)
                {
                    File.WriteAllText(Path.Combine(packages, "Bin", tool), "tool");
                }

                Assert.IsTrue(InstalledModelPackager.Inspect(packages, "Fresh", canBuild: true).CanPackage, "imported, never built, but buildable");
                StringAssert.Contains(InstalledModelPackager.Inspect(packages, "Fresh", canBuild: false).Problem, "no compiled binaries");
            }
        }

        [TestMethod]
        public void ModelBuild_UsesMicrosoftsBuildProject_WithTheMachinesFolders()
        {
            var proj = MetadataModelBuilder.OrchestratingProject(@"C:\DynamicsSDK\Metadata\BuildMetadata.proj", "Contoso", new[] { "ContosoCore", "ContosoExt" }, @"C:\AOSService\PackagesLocalDirectory", @"C:\w\output", @"C:\w\logs");
            StringAssert.Contains(proj, @"<ProjectToBuildMetadata Include=""C:\DynamicsSDK\Metadata\BuildMetadata.proj"" />");
            StringAssert.Contains(proj, "<ModuleToBuild1>Contoso</ModuleToBuild1>");
            StringAssert.Contains(proj, "<ModelsToBuild1>ContosoCore;ContosoExt</ModelsToBuild1>");
            StringAssert.Contains(proj, @"FrameworkDirectory=C:\AOSService\PackagesLocalDirectory\Bin;MetadataDirectory=C:\AOSService\PackagesLocalDirectory;OutputPath=C:\w\output;LogPath=C:\w\logs");
        }

        [TestMethod]
        public async Task ModelBuild_SucceedsOnlyWhenTheAssemblyIsWritten()
        {
            using (var f = new UdeFixture())
            {
                var packages = Path.Combine(f.Root, "PackagesLocalDirectory");
                Directory.CreateDirectory(Path.Combine(packages, "Contoso", "Descriptor"));
                File.WriteAllText(Path.Combine(packages, "Contoso", "Descriptor", "ContosoCore.xml"), "<AxModelInfo/>");
                var buildProject = Path.Combine(f.Root, "BuildMetadata.proj");
                File.WriteAllText(buildProject, "<Project/>");
                var msbuild = Path.Combine(f.Root, "MSBuild.exe");
                File.WriteAllText(msbuild, "x");

                var writes = new FakeMsBuild { WriteAssembly = true };
                var ok = await new MetadataModelBuilder(writes, msbuild, buildProject).BuildAsync(packages, "Contoso", Path.Combine(f.Root, "w1"), null, CancellationToken.None);
                Assert.IsTrue(ok.Succeeded, ok.Problem);
                StringAssert.Contains(File.ReadAllText(writes.Project), "<ModelsToBuild1>ContosoCore</ModelsToBuild1>");

                File.SetLastWriteTimeUtc(Path.Combine(packages, "Contoso", "bin", "Dynamics.AX.Contoso.dll"), DateTime.UtcNow.AddHours(-1));
                var silent = new FakeMsBuild();
                var notWritten = await new MetadataModelBuilder(silent, msbuild, buildProject).BuildAsync(packages, "Contoso", Path.Combine(f.Root, "w2"), null, CancellationToken.None);
                Assert.IsFalse(notWritten.Succeeded, "exit 0 without a fresh assembly is not a build");

                var failing = new FakeMsBuild { Exit = 1, Lines = { "Xppc: error: Table ContosoTable: field X not found." } };
                var failed = await new MetadataModelBuilder(failing, msbuild, buildProject).BuildAsync(packages, "Contoso", Path.Combine(f.Root, "w3"), null, CancellationToken.None);
                Assert.IsFalse(failed.Succeeded);
                StringAssert.Contains(failed.Problem, "field X not found");
            }
        }

        [TestMethod]
        public async Task ModelBuild_WaitsForAnotherCompileToReleaseThePackagesFiles_ThenBuilds()
        {
            using (var f = new UdeFixture())
            {
                var (packages, msbuild, buildProject) = BuildMachine(f);
                var locks = new FakeLocks { LockedFor = 2, Holder = "Visual Studio's X++ compiler (xppcAgent.17.0, 17524)" };
                var runner = new FakeMsBuild { WriteAssembly = true };
                var log = new List<string>();
                var builder = new MetadataModelBuilder(runner, msbuild, buildProject, locks) { LockWait = TimeSpan.FromSeconds(5), LockPoll = TimeSpan.FromMilliseconds(10) };

                var result = await builder.BuildAsync(packages, "Contoso", Path.Combine(f.Root, "w"), log.Add, CancellationToken.None);

                Assert.IsTrue(result.Succeeded, result.Problem);
                Assert.IsNotNull(runner.Project, "built once the files were released");
                Assert.IsTrue(log.Any(l => l.Contains("in use by Visual Studio's X++ compiler") && l.Contains("Waiting")), string.Join("\n", log));
                Assert.IsTrue(log.Any(l => l.Contains("were released")));
            }
        }

        [TestMethod]
        public async Task ModelBuild_DoesNotStart_WhileThePackagesFilesStayLocked()
        {
            using (var f = new UdeFixture())
            {
                var (packages, msbuild, buildProject) = BuildMachine(f);
                var locks = new FakeLocks { LockedFor = int.MaxValue, Holder = "Visual Studio's X++ compiler (xppcAgent.17.0, 17524)" };
                var runner = new FakeMsBuild { WriteAssembly = true };
                var builder = new MetadataModelBuilder(runner, msbuild, buildProject, locks) { LockWait = TimeSpan.FromMilliseconds(50), LockPoll = TimeSpan.FromMilliseconds(10) };

                var result = await builder.BuildAsync(packages, "Contoso", Path.Combine(f.Root, "w"), null, CancellationToken.None);

                Assert.IsFalse(result.Succeeded);
                Assert.IsNull(runner.Project, "MSBuild never ran");
                StringAssert.Contains(result.Problem, "Dynamics.AX.Contoso.1.pdb");
                StringAssert.Contains(result.Problem, "xppcAgent");
                StringAssert.Contains(result.Problem, "let it finish, then Retry");
            }
        }

        [TestMethod]
        public async Task ModelBuild_ExplainsAFileInUseDuringTheBuild()
        {
            using (var f = new UdeFixture())
            {
                var (packages, msbuild, buildProject) = BuildMachine(f);
                var pdb = Path.Combine(packages, "Contoso", "bin", "Dynamics.AX.Contoso.27.pdb");
                var runner = new FakeMsBuild
                {
                    Exit = 1,
                    Lines =
                    {
                        @"C:\DynamicsSDK\Metadata\Microsoft.Dynamics.AX.Application.Build.targets(40,5): error MSB6006: ""Xppc.exe"" exited with code 2.",
                        @"error : Fatal: " + pdb + "(0,0) - The process cannot access the file '" + pdb + "'. The error message was: 'The process cannot access the file because it is being used by another process.'.",
                    },
                };
                var locks = new FakeLocks { Holder = "Visual Studio's X++ compiler (xppcAgent.17.0, 17524)" };

                var result = await new MetadataModelBuilder(runner, msbuild, buildProject, locks).BuildAsync(packages, "Contoso", Path.Combine(f.Root, "w"), null, CancellationToken.None);

                Assert.IsFalse(result.Succeeded);
                StringAssert.Contains(result.Problem, "were in use during the build");
                StringAssert.Contains(result.Problem, "Dynamics.AX.Contoso.27.pdb");
                StringAssert.Contains(result.Problem, "Do not build the same package in Visual Studio and Xora at the same time");
                CollectionAssert.AreEqual(new[] { pdb }, MetadataModelBuilder.InUseFiles(runner.Lines));
            }
        }

        [TestMethod]
        public void FileLocks_FindsTheCompiledFilesOfThePackage_AndAnExclusiveLock()
        {
            using (var f = new UdeFixture())
            {
                var bin = Path.Combine(f.Root, "Contoso", "bin");
                Directory.CreateDirectory(bin);
                foreach (var name in new[] { "Dynamics.AX.Contoso.dll", "Dynamics.AX.Contoso.1.pdb", "Dynamics.AX.Contoso.EventHandlersModule.netmodule", "Dynamics.AX.Contoso.ClassExtends.runtime", "Dynamics.AX.Other.dll" })
                {
                    File.WriteAllText(Path.Combine(bin, name), "x");
                }

                var outputs = FileLocks.BuildOutputs(f.Root, "Contoso").Select(Path.GetFileName).OrderBy(n => n).ToList();
                CollectionAssert.AreEqual(new[] { "Dynamics.AX.Contoso.1.pdb", "Dynamics.AX.Contoso.dll", "Dynamics.AX.Contoso.EventHandlersModule.netmodule" }, outputs);

                var pdb = Path.Combine(bin, "Dynamics.AX.Contoso.1.pdb");
                Assert.AreEqual(0, FileLocks.Instance.Locked(new[] { pdb }).Count);
                using (new FileStream(pdb, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    CollectionAssert.AreEqual(new[] { pdb }, FileLocks.Instance.Locked(new[] { pdb }));
                    var holders = FileLocks.Instance.Holders(new[] { pdb });
                    Assert.IsTrue(holders.Any(h => h.Contains(System.Diagnostics.Process.GetCurrentProcess().Id.ToString())), string.Join("; ", holders));
                }

                Assert.AreEqual("Visual Studio's X++ compiler", FileLocks.Describe("xppcAgent.17.0"));
                Assert.AreEqual("the AOS (IIS)", FileLocks.Describe("w3wp"));
            }
        }

        [TestMethod]
        public void RuntimeDrop_HoldsOnlyRuntimeContent_NotTheWorkspace()
        {
            using (var f = new UdeFixture())
            {
                var package = Path.Combine(f.Root, "PackagesLocalDirectory", "I4C");
                void Write(string relative, string text = "x")
                {
                    var path = Path.Combine(package, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, text);
                }

                Write(@"bin\Dynamics.AX.I4C.dll", "dll");
                Write(@"bin\Dynamics.AX.I4C.1.netmodule");
                Write(@"Reports\CsSlsSalesInvoice.rdl");
                Write(@"Resources\en-US\I4C.resources.dll");
                Write(@"Licenses\BAHARA\license_1.txt");
                Write(@"AdditionalFiles\readme.txt");
                Write(@"Descriptor\I4C.xml", "<AxModelInfo/>");
                Write(@"I4C\AxClass\CsSlsAgentJson.xml");
                Write(@"XppMetadata\I4C\AxClass\CsSlsAgentJson.xml");
                Write(@".git\HEAD");
                Write(@".claude\agents\I4CCID.md");
                Write(@"Projects\Cs_12140_Prd\Cs_12140_Prd\Cs_12140_Prd.rnrproj");
                Write(@"VisualStudioProjects\Watcher\Watcher.csproj");
                Write(@"Cs_V8445_Drm\Cs_V8445_Drm.sln");
                Write("I4C.xref");
                Write("CLAUDE.md");
                Write("BuildModelResult.xml");

                var drop = Path.Combine(f.Root, "work", "drop", "I4C");
                var left = RuntimeDrop.Stage(package, drop);

                CollectionAssert.AreEquivalent(new[] { ".claude", ".git", "Cs_V8445_Drm", "Projects", "VisualStudioProjects" }, left);
                var staged = Directory.GetFileSystemEntries(drop).Select(Path.GetFileName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
                CollectionAssert.AreEqual(new[] { "AdditionalFiles", "bin", "Descriptor", "I4C.xref", "Licenses", "Reports", "Resources" }, staged);
                Assert.AreEqual("dll", File.ReadAllText(Path.Combine(drop, "bin", "Dynamics.AX.I4C.dll")));
                Assert.IsTrue(File.Exists(Path.Combine(drop, "Resources", "en-US", "I4C.resources.dll")));

                // Microsoft's packaging writes into the drop's AdditionalFiles: never into the package.
                File.WriteAllText(Path.Combine(drop, "AdditionalFiles", "readme.txt"), "changed");
                Assert.AreEqual("x", File.ReadAllText(Path.Combine(package, "AdditionalFiles", "readme.txt")));

                RuntimeDrop.Remove(Path.GetDirectoryName(drop));
                Assert.IsFalse(Directory.Exists(drop));
                Assert.AreEqual("dll", File.ReadAllText(Path.Combine(package, "bin", "Dynamics.AX.I4C.dll")), "removing the drop leaves the package");
                Assert.IsTrue(File.Exists(Path.Combine(package, ".git", "HEAD")));
            }
        }

        [TestMethod]
        public void Packaging_UsesTheStagedDrop_AndExplainsAPathOverTheLimit()
        {
            StringAssert.Contains(InstalledModelPackager.Script, "-packageDrop $PackageDrop");
            var path = @"C:\Users\Hardik.p\AppData\Local\Temp\MU_t\627\bO\i4c\Projects\Cs_12140_Prd_AutoGenerationOfTheLicensePlateForNonBatchControlled\Cs_12140_Prd_AutoGenerationOfTheLicensePlateForNonBatchControlled\Cs_12140_Prd_AutoGenerationOfTheLicensePlateForNonBatchControlled.rnrproj";
            Assert.AreEqual(path, InstalledModelPackager.LongPathIn(new[] { "Could not find a part of the path '" + path + "'." }));
            Assert.IsNull(InstalledModelPackager.LongPathIn(new[] { @"Could not find a part of the path 'C:\short\file.txt'." }));
        }

        [TestMethod]
        public void UnifiedPackage_IsNamedAfterTheModel_AndKeepsTheRestOfTheManifest()
        {
            using (var f = new UdeFixture())
            {
                // The shape ModelUtil -convertToUnifiedPackage writes (Microsoft's sample values).
                var manifest = Path.Combine(f.Root, "manifest.ppkg.json");
                File.WriteAllText(manifest, "{\"SchemaVersion\":\"1.0\",\"PublisherId\":\"GUID\",\"PackageDefinition\":{\"AssetFolder\":\"PackageAssets\",\"PackageName\":\"FinOpsCloudDevSamplePackage01\",\"PackageLongName\":\"FinOpsCloudDevSamplePackage01\",\"PackageDescription\":\"This is a FinOps CloudDev sample Package\"},\"EnvironmentDependencies\":{\"Platform\":\"Standard|Premium\"}}");

                var label = PackageLabel.ForDeployment("I4C", "I4C", DeploymentMode.Full, DbSyncMode.Full, "d4dd0452d59800c9c2d137a55860cba89bd94c3e", "3c5a891ab9ea4080ac8787dc03bd4546");
                Assert.AreEqual("Xora_I4C", label.Name);
                Assert.AreEqual("Xora - I4C", label.LongName);
                Assert.AreEqual("Deployed from Xora, model I4C, full model, full database sync, commit d4dd0452d5, Xora deployment 3c5a891a", label.Description);
                Assert.IsTrue(InstalledModelPackager.ApplyLabel(manifest, label));

                var json = (Dictionary<string, object>)new System.Web.Script.Serialization.JavaScriptSerializer().DeserializeObject(File.ReadAllText(manifest));
                var definition = (Dictionary<string, object>)json["PackageDefinition"];
                Assert.AreEqual("Xora_I4C", definition["PackageName"]);
                Assert.AreEqual("Xora - I4C", definition["PackageLongName"]);
                Assert.AreEqual(label.Description, definition["PackageDescription"]);
                Assert.AreEqual("PackageAssets", definition["AssetFolder"]);
                Assert.AreEqual("GUID", json["PublisherId"]);
                Assert.AreEqual("Standard|Premium", ((Dictionary<string, object>)json["EnvironmentDependencies"])["Platform"]);

                var other = PackageLabel.ForDeployment("Contoso Core", "Contoso.Core-Ext", DeploymentMode.Incremental, DbSyncMode.None, null, null);
                Assert.AreEqual("Xora_Contoso_Core_Ext", other.Name, "an identifier: letters, digits and '_'");
                Assert.AreEqual("Deployed from Xora, model Contoso Core (package Contoso.Core-Ext), incremental, no database sync", other.Description);

                File.WriteAllText(manifest, "not json");
                Assert.IsFalse(InstalledModelPackager.ApplyLabel(manifest, label), "a manifest Xora cannot read keeps Microsoft's names");
                Assert.IsFalse(InstalledModelPackager.ApplyLabel(Path.Combine(f.Root, "missing.json"), label));
            }
        }

        private static (string Packages, string MsBuild, string BuildProject) BuildMachine(UdeFixture f)
        {
            var packages = Path.Combine(f.Root, "PackagesLocalDirectory");
            Directory.CreateDirectory(Path.Combine(packages, "Contoso", "Descriptor"));
            Directory.CreateDirectory(Path.Combine(packages, "Contoso", "bin"));
            File.WriteAllText(Path.Combine(packages, "Contoso", "Descriptor", "ContosoCore.xml"), "<AxModelInfo/>");
            File.WriteAllText(Path.Combine(packages, "Contoso", "bin", "Dynamics.AX.Contoso.1.pdb"), "pdb");
            var buildProject = Path.Combine(f.Root, "BuildMetadata.proj");
            File.WriteAllText(buildProject, "<Project/>");
            var msbuild = Path.Combine(f.Root, "MSBuild.exe");
            File.WriteAllText(msbuild, "x");
            return (packages, msbuild, buildProject);
        }

        /// <summary>Reports every file locked for the first <see cref="LockedFor"/> checks.</summary>
        private sealed class FakeLocks : IFileLockProbe
        {
            private int checks;

            public int LockedFor { get; set; }

            public string Holder { get; set; }

            public List<string> Locked(IEnumerable<string> files) => checks++ < LockedFor ? files.ToList() : new List<string>();

            public List<string> Holders(IEnumerable<string> files) => new List<string> { Holder };
        }

        private sealed class FakeMsBuild : IProcessRunner
        {
            public bool WriteAssembly { get; set; }

            public int Exit { get; set; }

            public List<string> Lines { get; } = new List<string>();

            public string Project { get; private set; }

            public Task<ProcessResult> RunAsync(ProcessRequest request, Action<string> onLine, CancellationToken cancellationToken)
            {
                Project = request.Arguments[0];
                var text = File.ReadAllText(Project);
                var root = System.Text.RegularExpressions.Regex.Match(text, "MetadataDirectory=([^;]+);").Groups[1].Value;
                if (WriteAssembly)
                {
                    Directory.CreateDirectory(Path.Combine(root, "Contoso", "bin"));
                    File.WriteAllText(Path.Combine(root, "Contoso", "bin", "Dynamics.AX.Contoso.dll"), "dll");
                }

                var result = new ProcessResult { ExitCode = Exit };
                result.Lines.AddRange(Lines);
                return Task.FromResult(result);
            }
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
