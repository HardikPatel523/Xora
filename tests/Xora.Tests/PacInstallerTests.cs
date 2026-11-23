using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Ude;
using Xora.Ude.Deployment;
using Xora.Ude.Packaging;
using Xora.Ude.Pac;

namespace Xora.Tests
{
    [TestClass]
    public sealed class PacInstallerTests
    {
        private string root;

        [TestInitialize]
        public void Init() => root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "xora-pacinstall-" + Guid.NewGuid().ToString("N").Substring(0, 8))).FullName;

        [TestCleanup]
        public void Cleanup() => Directory.Delete(root, true);

        private string InstallRoot => Path.Combine(root, "Microsoft", "PowerAppsCLI");

        private static byte[] Nupkg(params string[] entries)
        {
            using (var memory = new MemoryStream())
            {
                using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
                {
                    foreach (var name in entries)
                    {
                        using (var writer = new StreamWriter(zip.CreateEntry(name).Open()))
                        {
                            writer.Write("x");
                        }
                    }
                }

                return memory.ToArray();
            }
        }

        [TestMethod]
        public void LatestStable_SkipsPrereleases()
        {
            Assert.AreEqual("2.15.1", PacInstaller.LatestStable("{\"versions\":[\"1.9.0\",\"2.15.1\",\"2.16.0-preview\",\"2.2.0\"]}"));
            Assert.IsNull(PacInstaller.LatestStable("{\"versions\":[\"3.0.0-beta\"]}"));
        }

        [TestMethod]
        public async Task Install_UnpacksWindowsBuild_WhereLocateFindsIt()
        {
            var feed = new Feed { Package = Nupkg("tools/pac.exe", "tools/pac.exe.config", "tools/loc/en-US/strings.json") };
            var lines = new List<string>();
            var result = await new PacInstaller(feed, InstallRoot, _ => null).InstallAsync(lines.Add, CancellationToken.None);

            Assert.IsTrue(result.Succeeded, result.Problem);
            Assert.AreEqual("2.15.1", result.Version);
            Assert.AreEqual(Path.Combine(InstallRoot, "Microsoft.PowerApps.CLI.2.15.1", "tools", "pac.exe"), result.PacPath);
            Assert.IsFalse(Directory.EnumerateFiles(InstallRoot, "*.nupkg").Any(), "the download is removed");
            StringAssert.EndsWith(feed.Urls.Last(), "/2.15.1/microsoft.powerapps.cli.2.15.1.nupkg");

            var found = PacCli.Locate(null, root);
            Assert.AreEqual(result.PacPath, found.Path);
            Assert.AreEqual("msi", found.Source);
            Assert.IsTrue(found.IsWindowsBuild);
        }

        [TestMethod]
        public async Task Install_RefusesUnsignedPac_AndLeavesNothing()
        {
            var feed = new Feed { Package = Nupkg("tools/pac.exe", "tools/pac.exe.config") };
            var result = await new PacInstaller(feed, InstallRoot, _ => "Windows reports the signature as not valid.").InstallAsync(null, CancellationToken.None);

            Assert.IsFalse(result.Succeeded);
            StringAssert.Contains(result.Problem, "signature");
            Assert.IsFalse(Directory.Exists(Path.Combine(InstallRoot, "Microsoft.PowerApps.CLI.2.15.1")));
            Assert.AreEqual(0, Directory.GetFileSystemEntries(InstallRoot).Length);
        }

        [TestMethod]
        public async Task Install_RefusesCrossPlatformBuild()
        {
            var feed = new Feed { Package = Nupkg("tools/pac.exe", "tools/pac.dll") };
            var result = await new PacInstaller(feed, InstallRoot, _ => null).InstallAsync(null, CancellationToken.None);
            Assert.IsFalse(result.Succeeded);
            StringAssert.Contains(result.Problem, "Windows build");
        }

        [TestMethod]
        public async Task Install_ReportsUnreachableFeed()
        {
            var feed = new Feed { Fail = true };
            var result = await new PacInstaller(feed, InstallRoot, _ => null).InstallAsync(null, CancellationToken.None);
            Assert.IsFalse(result.Succeeded);
            StringAssert.Contains(result.Problem, "nuget.org could not be reached");
        }

        [TestMethod]
        public void Extract_RefusesEntriesOutsideTheFolder()
        {
            var archive = Path.Combine(root, "evil.zip");
            File.WriteAllBytes(archive, Nupkg("tools/pac.exe", "../../evil.txt"));
            Assert.ThrowsException<InvalidDataException>(() => PacInstaller.Extract(archive, Path.Combine(root, "out")));
            Assert.IsFalse(File.Exists(Path.Combine(root, "..", "evil.txt")));
        }

        [TestMethod]
        public void Bridge_InstallPac_NeedsLicenseAcceptance()
        {
            Assert.IsFalse(Xora.Ude.Bridge.UdeBridge.TryParse("{\"type\":\"installPac\"}", out _, out var error));
            Assert.AreEqual("license not accepted", error);
            Assert.IsTrue(Xora.Ude.Bridge.UdeBridge.TryParse("{\"type\":\"installPac\",\"acceptLicense\":true}", out var message, out error), error);
            Assert.IsTrue(message.AcceptLicense);
        }

        [TestMethod]
        public void Locate_TellsWindowsBuildFromCrossPlatform()
        {
            var exe = Path.Combine(root, "pac.exe");
            File.WriteAllText(exe, "x");
            Assert.IsFalse(PacCli.Locate(exe).IsWindowsBuild);
            File.WriteAllText(exe + ".config", "<configuration/>");
            Assert.IsTrue(PacCli.Locate(exe).IsWindowsBuild);
        }

        private sealed class Feed : HttpMessageHandler
        {
            public byte[] Package { get; set; }

            public bool Fail { get; set; }

            public List<string> Urls { get; } = new List<string>();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var url = request.RequestUri.ToString();
                Urls.Add(url);
                if (Fail)
                {
                    throw new HttpRequestException("No such host is known.");
                }

                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Content = url.EndsWith("index.json", StringComparison.Ordinal)
                    ? (HttpContent)new StringContent("{\"versions\":[\"2.14.0\",\"2.15.1\",\"2.16.0-beta\"]}")
                    : new ByteArrayContent(Package ?? new byte[0]);
                return Task.FromResult(response);
            }
        }
    }

    [TestClass]
    public sealed class InstalledModelDeploymentTests
    {
        private const string Tenant = "11111111-aaaa-bbbb-cccc-000000000001";

        /// <summary>A PackagesLocalDirectory with Microsoft's packaging tools and one built package.</summary>
        private static string Packages(string root, string package, bool built = true, bool tools = true)
        {
            var packages = Path.Combine(root, "PackagesLocalDirectory");
            Directory.CreateDirectory(Path.Combine(packages, package, package, "AxClass"));
            File.WriteAllText(Path.Combine(packages, package, package, "AxClass", "ContosoClass.xml"), "<AxClass/>");
            File.SetLastWriteTimeUtc(Path.Combine(packages, package, package, "AxClass", "ContosoClass.xml"), DateTime.UtcNow.AddHours(-2));
            if (built)
            {
                Directory.CreateDirectory(Path.Combine(packages, package, "bin"));
                File.WriteAllText(Path.Combine(packages, package, "bin", "Dynamics.AX." + package + ".dll"), "bin");
                File.SetLastWriteTimeUtc(Path.Combine(packages, package, "bin", "Dynamics.AX." + package + ".dll"), DateTime.UtcNow.AddHours(-1));
            }

            Directory.CreateDirectory(Path.Combine(packages, "Bin"));
            if (tools)
            {
                foreach (var tool in InstalledModelPackager.RequiredTools)
                {
                    File.WriteAllText(Path.Combine(packages, "Bin", tool), "tool");
                }
            }

            return packages;
        }

        [TestMethod]
        public void Inspect_ReportsBuildState()
        {
            using (var f = new UdeFixture())
            {
                var packages = Packages(f.Root, "Contoso");
                var info = InstalledModelPackager.Inspect(packages, "Contoso");
                Assert.IsTrue(info.CanPackage, info.Problem);
                Assert.IsFalse(info.Stale);

                File.SetLastWriteTimeUtc(Path.Combine(packages, "Contoso", "Contoso", "AxClass", "ContosoClass.xml"), DateTime.UtcNow);
                Assert.IsTrue(InstalledModelPackager.Inspect(packages, "Contoso", canBuild: false).Stale, "saved after the last build");

                var unbuilt = Packages(Path.Combine(f.Root, "b"), "Fabrikam", built: false);
                StringAssert.Contains(InstalledModelPackager.Inspect(unbuilt, "Fabrikam", canBuild: false).Problem, "no compiled binaries");
                Assert.IsTrue(InstalledModelPackager.Inspect(unbuilt, "Fabrikam", canBuild: true).CanPackage, "Xora builds it first");

                var noTools = Packages(Path.Combine(f.Root, "c"), "Contoso", tools: false);
                StringAssert.Contains(InstalledModelPackager.Inspect(noTools, "Contoso").Problem, "packaging tools");
            }
        }

        [TestMethod]
        public async Task Build_RunsMicrosoftToolsInOrder_AndReturnsTemplatePackage()
        {
            using (var f = new UdeFixture())
            {
                var packages = Packages(f.Root, "Contoso");
                var tools = new FakeTools();
                var output = Path.Combine(f.Root, "out");
                var template = await new InstalledModelPackager(tools).BuildAsync(packages, "Contoso", output, null, null, CancellationToken.None);

                Assert.AreEqual(Path.Combine(output, "unified", "TemplatePackage.dll"), template);
                Assert.AreEqual(2, tools.Calls.Count);
                StringAssert.EndsWith(tools.Calls[0].FileName, @"WindowsPowerShell\v1.0\powershell.exe");
                CollectionAssert.Contains(tools.Calls[0].Arguments.ToList(), "Contoso");
                StringAssert.Contains(File.ReadAllText(tools.Calls[0].Arguments[tools.Calls[0].Arguments.ToList().IndexOf("-File") + 1]), "New-XppRuntimePackage");
                Assert.AreEqual(Path.Combine(packages, "Bin", "ModelUtil.exe"), tools.Calls[1].FileName);
                Assert.AreEqual("-convertToUnifiedPackage", tools.Calls[1].Arguments[0]);
            }
        }

        [TestMethod]
        public async Task Build_ConversionFailure_ExplainsDuplicateModels()
        {
            using (var f = new UdeFixture())
            {
                var packages = Packages(f.Root, "Contoso");
                var tools = new FakeTools { ConvertLines = new[] { "The file 'C:\\temp\\Contoso\\bin\\x.dll' already exists." }, ConvertExit = 1 };
                var ex = await Assert.ThrowsExceptionAsync<PackagingException>(() =>
                    new InstalledModelPackager(tools).BuildAsync(packages, "Contoso", Path.Combine(f.Root, "out"), null, null, CancellationToken.None));
                StringAssert.Contains(ex.Message, "more than one version of a model");
            }
        }

        [TestMethod]
        public void HashFolder_ChangesWithContent()
        {
            using (var f = new UdeFixture())
            {
                var dir = Directory.CreateDirectory(Path.Combine(f.Root, "u", "PackageAssets")).Parent.FullName;
                File.WriteAllText(Path.Combine(dir, "TemplatePackage.dll"), "a");
                File.WriteAllText(Path.Combine(dir, "PackageAssets", "s.zip"), "b");
                var first = InstalledModelPackager.HashFolder(dir);
                Assert.AreEqual(first, InstalledModelPackager.HashFolder(dir));
                File.WriteAllText(Path.Combine(dir, "PackageAssets", "s.zip"), "c");
                Assert.AreNotEqual(first, InstalledModelPackager.HashFolder(dir));
                Assert.IsNull(InstalledModelPackager.CheckUnifiedPackage(Path.Combine(dir, "TemplatePackage.dll")));
            }
        }

        [TestMethod]
        public void Arguments_UnifiedPackage_UsePackageDeployer()
        {
            var request = new DeploymentRequest { Mode = DeploymentMode.Full, DbSync = DbSyncMode.Module, Modules = { "Contoso" }, Source = PackageSource.InstalledModel };
            var args = PacDeploymentProvider.BuildArguments(request, "https://a.crm.dynamics.com/", @"C:\p\unified\TemplatePackage.dll", @"C:\l\pac.log");
            CollectionAssert.AreEqual(new[] { "package", "deploy", "--package", @"C:\p\unified\TemplatePackage.dll", "--environment", "https://a.crm.dynamics.com/", "--logFile", @"C:\l\pac.log" }, args);
            CollectionAssert.AreEqual(
                new[] { "package", "db-sync", "--environment", "https://a.crm.dynamics.com/", "--db-sync", "Module", "--modules", "Contoso" },
                PacDeploymentProvider.BuildSyncArguments(request, "https://a.crm.dynamics.com/"));
        }

        private static DeploymentOrchestrator Orchestrator(UdeFixture f, FakePac pac, FakeTenants tenants, PacCli cli, FakeTools tools) =>
            new DeploymentOrchestrator(f.Store, cli, new IUdeDeploymentProvider[] { new PacDeploymentProvider(cli, tenants) }, new InstalledModelPackager(tools));

        private static DeploymentRecord Wait(DeploymentOrchestrator orchestrator)
        {
            var until = DateTime.UtcNow.AddSeconds(20);
            while (orchestrator.IsRunning && DateTime.UtcNow < until)
            {
                Thread.Sleep(20);
            }

            Assert.IsFalse(orchestrator.IsRunning, "deployment did not finish");
            return orchestrator.Current;
        }

        [TestMethod]
        public void InstalledModel_PackagesOnce_DeploysToEachTarget_ThenSyncs()
        {
            using (var f = new UdeFixture())
            {
                File.WriteAllText(f.PacPath + ".config", "<configuration/>");
                var packages = Packages(f.Root, "Contoso");
                var pac = new FakePac { UnifiedMode = true };
                var tenants = new FakeTenants();
                var a = f.AddEnvironment(pac, tenants, "A", "https://a.crm.dynamics.com/", Tenant, "dev@a.com");
                var b = f.AddEnvironment(pac, tenants, "B", "https://b.crm.dynamics.com/", Tenant, "dev@a.com");
                var tools = new FakeTools();
                using (var cli = new PacCli(pac, () => f.PacPath, f.Store.Folder))
                {
                    var orchestrator = Orchestrator(f, pac, tenants, cli, tools);
                    orchestrator.Start(new DeploymentRequest
                    {
                        Model = "Contoso",
                        Package = "Contoso",
                        PackagesRoot = packages,
                        Source = PackageSource.InstalledModel,
                        Mode = DeploymentMode.Full,
                        DbSync = DbSyncMode.Module,
                        Modules = { "Contoso" },
                        TargetIds = { a.Id, b.Id },
                    });
                    var record = Wait(orchestrator);

                    Assert.AreEqual(DeploymentState.Succeeded, record.State, record.Error);
                    Assert.AreEqual(2, tools.Calls.Count, "packaged once for both targets");
                    StringAssert.EndsWith(record.PackagePath, "TemplatePackage.dll");
                    Assert.AreEqual(InstalledModelPackager.HashFolder(Path.GetDirectoryName(record.PackagePath)), record.PackageHash);
                    var deploys = pac.Calls.Where(c => c.StartsWith("package deploy", StringComparison.Ordinal)).ToList();
                    Assert.AreEqual(2, deploys.Count);
                    Assert.IsTrue(deploys.All(c => !c.Contains("--package-type")), "Package Deployer, not --package-type erp");
                    Assert.AreEqual(2, pac.Calls.Count(c => c.StartsWith("package db-sync --environment", StringComparison.Ordinal) && c.Contains("--modules Contoso")));
                    Assert.IsTrue(record.Targets.All(t => t.Verified && t.Stages.All(s => s.State == StageState.Done)));
                }
            }
        }

        [TestMethod]
        public void InstalledModel_WithoutSuccessLine_IsUnknown_AndSyncFailure_IsFailed()
        {
            using (var f = new UdeFixture())
            {
                File.WriteAllText(f.PacPath + ".config", "<configuration/>");
                var packages = Packages(f.Root, "Contoso");
                var pac = new FakePac { UnifiedMode = true };
                var tenants = new FakeTenants();
                var a = f.AddEnvironment(pac, tenants, "A", "https://a.crm.dynamics.com/", Tenant, "dev@a.com");
                var b = f.AddEnvironment(pac, tenants, "B", "https://b.crm.dynamics.com/", Tenant, "dev@a.com");
                pac.DeployByUrl[a.Url] = (0, new[] { "Importing package..." });
                pac.SyncByUrl[b.Url] = (1, new[] { "Database synchronization failed: table XYZ" });
                using (var cli = new PacCli(pac, () => f.PacPath, f.Store.Folder))
                {
                    var orchestrator = Orchestrator(f, pac, tenants, cli, new FakeTools());
                    orchestrator.Start(new DeploymentRequest
                    {
                        Model = "Contoso", Package = "Contoso", PackagesRoot = packages, Source = PackageSource.InstalledModel,
                        Mode = DeploymentMode.Full, DbSync = DbSyncMode.Full, TargetIds = { a.Id, b.Id }, StopOnFirstFailure = false,
                    });
                    var record = Wait(orchestrator);

                    Assert.AreEqual(DeploymentState.Unknown, record.Targets[0].State);
                    Assert.IsFalse(record.Targets[0].Verified);
                    Assert.AreEqual(DeploymentState.Failed, record.Targets[1].State);
                    StringAssert.Contains(record.Targets[1].Error, "The package was deployed, but the database synchronization failed: table XYZ");
                    Assert.AreNotEqual(DeploymentState.Succeeded, record.State);
                }
            }
        }

        [TestMethod]
        public void InstalledModel_CrossPlatformPac_IsRefusedBeforeDeploying()
        {
            using (var f = new UdeFixture())
            {
                var packages = Packages(f.Root, "Contoso");
                var pac = new FakePac { UnifiedMode = true };
                var tenants = new FakeTenants();
                var a = f.AddEnvironment(pac, tenants, "A", "https://a.crm.dynamics.com/", Tenant, "dev@a.com");
                using (var cli = new PacCli(pac, () => f.PacPath, f.Store.Folder))
                {
                    var orchestrator = Orchestrator(f, pac, tenants, cli, new FakeTools());
                    orchestrator.Start(new DeploymentRequest
                    {
                        Model = "Contoso", Package = "Contoso", PackagesRoot = packages, Source = PackageSource.InstalledModel,
                        Mode = DeploymentMode.Full, TargetIds = { a.Id },
                    });
                    var record = Wait(orchestrator);

                    Assert.AreEqual(DeploymentState.Failed, record.State);
                    StringAssert.Contains(record.Targets[0].Error, "cannot run Package Deployer");
                    Assert.IsFalse(pac.Calls.Any(c => c.StartsWith("package deploy", StringComparison.Ordinal)));
                }
            }
        }

        [TestMethod]
        public void InstalledModel_IncrementalIsRejected()
        {
            using (var f = new UdeFixture())
            {
                var packages = Packages(f.Root, "Contoso");
                var pac = new FakePac();
                var tenants = new FakeTenants();
                var a = f.AddEnvironment(pac, tenants, "A", "https://a.crm.dynamics.com/", Tenant, "dev@a.com");
                using (var cli = new PacCli(pac, () => f.PacPath, f.Store.Folder))
                {
                    var orchestrator = Orchestrator(f, pac, tenants, cli, new FakeTools());
                    var ex = Assert.ThrowsException<DeploymentRejectedException>(() => orchestrator.Start(new DeploymentRequest
                    {
                        Model = "Contoso", Package = "Contoso", PackagesRoot = packages, Source = PackageSource.InstalledModel,
                        Mode = DeploymentMode.Incremental, TargetIds = { a.Id },
                    }));
                    StringAssert.Contains(ex.Message, "Choose Full");
                }
            }
        }

        /// <summary>Scripted packaging tools: the PowerShell step writes the deployable ZIP, ModelUtil the unified folder.</summary>
        private sealed class FakeTools : IProcessRunner
        {
            public List<ProcessRequest> Calls { get; } = new List<ProcessRequest>();

            public string[] ConvertLines { get; set; } = { "Package conversion completed" };

            public int ConvertExit { get; set; }

            public Task<ProcessResult> RunAsync(ProcessRequest request, Action<string> onLine, CancellationToken cancellationToken)
            {
                Calls.Add(request);
                var args = request.Arguments.ToList();
                var result = new ProcessResult();
                if (request.FileName.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllText(args[args.IndexOf("-Output") + 1], "lcs");
                    result.Lines.Add("Xora: deployable package");
                }
                else
                {
                    result.Lines.AddRange(ConvertLines);
                    result.ExitCode = ConvertExit;
                    if (ConvertExit == 0)
                    {
                        var output = args.Single(a => a.StartsWith("-outputpath=", StringComparison.Ordinal)).Substring("-outputpath=".Length);
                        Directory.CreateDirectory(Path.Combine(output, "PackageAssets"));
                        File.WriteAllText(Path.Combine(output, "TemplatePackage.dll"), "pd");
                        File.WriteAllText(Path.Combine(output, "PackageAssets", "contoso_1_0_0_1_managed.zip"), "solution");
                    }
                }

                foreach (var line in result.Lines)
                {
                    onLine?.Invoke(line);
                }

                return Task.FromResult(result);
            }
        }
    }
}
