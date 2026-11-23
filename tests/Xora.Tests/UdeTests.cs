using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Ude;
using Xora.Ude.Auth;
using Xora.Ude.Bridge;
using Xora.Ude.Deployment;
using Xora.Ude.Pac;
using Xora.Ude.Workspace;

namespace Xora.Tests
{
    [TestClass]
    public class UdeValidationTests
    {
        [DataTestMethod]
        [DataRow("contoso-dev.crm.dynamics.com", "https://contoso-dev.crm.dynamics.com/")]
        [DataRow("https://Contoso-Dev.CRM4.dynamics.com/main.aspx?x=1", "https://contoso-dev.crm4.dynamics.com/")]
        [DataRow("https://gov-dev.crm9.dynamics.com", "https://gov-dev.crm9.dynamics.com/")]
        [DataRow("https://env.crm.microsoftdynamics.us/", "https://env.crm.microsoftdynamics.us/")]
        public void EnvironmentUrls_AreNormalized(string input, string expected)
        {
            Assert.IsTrue(UdeValidation.TryNormalizeEnvironmentUrl(input, out var url, out var error), error);
            Assert.AreEqual(expected, url);
        }

        [DataTestMethod]
        [DataRow("")]
        [DataRow("http://contoso.crm.dynamics.com")]
        [DataRow("https://contoso.example.com")]
        [DataRow("https://user:pw@contoso.crm.dynamics.com")]
        [DataRow("https://contoso.crm.dynamics.com:8443")]
        [DataRow("https://contoso.operations.dynamics.com")]
        [DataRow("https://evil.com/contoso.crm.dynamics.com")]
        [DataRow("https://contoso.crm.dynamics.com.evil.com")]
        public void BadEnvironmentUrls_AreRejected(string input)
        {
            Assert.IsFalse(UdeValidation.TryNormalizeEnvironmentUrl(input, out _, out var error));
            Assert.IsFalse(string.IsNullOrEmpty(error));
        }

        [TestMethod]
        public void Arguments_AreQuotedForCreateProcess()
        {
            Assert.AreEqual("plain", UdeValidation.QuoteArgument("plain"));
            Assert.AreEqual("\"C:\\My Packages\\a.zip\"", UdeValidation.QuoteArgument("C:\\My Packages\\a.zip"));
            Assert.AreEqual("\"C:\\dir with space\\\\\"", UdeValidation.QuoteArgument("C:\\dir with space\\"));
            Assert.AreEqual("\"a\\\"b\"", UdeValidation.QuoteArgument("a\"b"));
            Assert.AreEqual("\"\"", UdeValidation.QuoteArgument(string.Empty));
        }

        [TestMethod]
        public void ProfileNames_AreXoraOwnedAndShort()
        {
            var id = UdeValidation.NewId();
            var name = UdeValidation.ProfileNameFor(id);
            Assert.IsTrue(UdeValidation.IsProfileName(name));
            Assert.IsTrue(name.Length <= 30, "PAC CLI allows 30 characters");
            Assert.IsFalse(UdeValidation.IsProfileName("MyOwnProfile"));
            Assert.IsFalse(UdeValidation.IsProfileName("xora-abc; rm"));
        }

        [TestMethod]
        public void SafePaths_RejectQuotesAndRelativePaths()
        {
            Assert.IsTrue(UdeValidation.IsSafeLocalPath(@"C:\packages\a.zip"));
            Assert.IsFalse(UdeValidation.IsSafeLocalPath(@"packages\a.zip"));
            Assert.IsFalse(UdeValidation.IsSafeLocalPath("C:\\a\" --environment https://x"));
            Assert.IsFalse(UdeValidation.IsSafeLocalPath("C:\\a\nb"));
        }
    }

    [TestClass]
    public class PacOutputTests
    {
        [TestMethod]
        public void EnvWho_TextOutputIsParsed()
        {
            var who = PacOutput.ParseWho(new[]
            {
                "Connected as dev@contoso.com",
                "Org ID: 11111111-2222-3333-4444-555555555555",
                "Unique Name: unq1",
                "Friendly Name: POS Development",
                "Org URL: https://pos-dev.crm.dynamics.com/",
                "User Email: dev@contoso.com",
                "User ID: 99999999-2222-3333-4444-555555555555",
                "Environment ID: aaaaaaaa-2222-3333-4444-555555555555",
                "ERP URL: https://pos-dev.operations.dynamics.com/",
                "ERP Version: 10.0.2345.10",
            });
            Assert.AreEqual("dev@contoso.com", who.Account);
            Assert.AreEqual("POS Development", who.FriendlyName);
            Assert.AreEqual("https://pos-dev.crm.dynamics.com/", who.OrgUrl);
            Assert.AreEqual("https://pos-dev.operations.dynamics.com/", who.ErpUrl);
            Assert.AreEqual("10.0.2345.10", who.ErpVersion);
            Assert.AreEqual("aaaaaaaa-2222-3333-4444-555555555555", who.EnvironmentId);
            Assert.IsNull(PacOutput.ParseWho(new[] { "Error: something" }));
        }

        [TestMethod]
        public void AuthList_ActiveProfileAndNamesAreRead()
        {
            var pac = new FakePac { Active = "xora-0123456789ab" };
            pac.Profiles.Add(("xora-0123456789ab", "a@contoso.com", "https://a.crm.dynamics.com/"));
            pac.Profiles.Add(("xora-ba9876543210", "b@fabrikam.com", "https://b.crm.dynamics.com/"));
            var lines = pac.RunAsync(new ProcessRequest { Arguments = new[] { "auth", "list" } }, null, CancellationToken.None).Result.Lines;
            var profiles = PacOutput.ParseAuthList(lines);
            Assert.AreEqual(2, profiles.Count);
            Assert.AreEqual("xora-0123456789ab", profiles[0].Name);
            Assert.IsTrue(profiles[0].Active);
            Assert.IsFalse(profiles[1].Active);
            Assert.AreEqual(2, profiles[1].Index);
            Assert.AreEqual("b@fabrikam.com", profiles[1].User);
            Assert.AreEqual("https://b.crm.dynamics.com/", profiles[1].EnvironmentUrl);
        }

        [TestMethod]
        public void AuthList_ProfilesOfOtherToolsWithSpacesDoNotBreakParsing()
        {
            var lines = new[]
            {
                "Index Active Kind      Name              User                 Cloud  Type Environment       Environment Url",
                "[1]          UNIVERSAL                   me@contoso.com       Public User My Env           https://x.crm.dynamics.com/",
                "[2]   *      UNIVERSAL xora-0123456789ab dev@contoso.com      Public User Dev               https://d.crm.dynamics.com/",
            };
            var profiles = PacOutput.ParseAuthList(lines);
            Assert.AreEqual(2, profiles.Count);
            Assert.AreEqual(string.Empty, profiles[0].Name);
            Assert.AreEqual("xora-0123456789ab", profiles[1].Name);
            Assert.IsTrue(profiles[1].Active);
        }

        [TestMethod]
        public void DeployLines_AreClassifiedFromPacMessages()
        {
            Assert.AreEqual(PacEventKind.UploadStarted, PacOutput.Classify("Uploading package 'C:\\p.zip' (1234 bytes) to Dataverse...").Kind);
            var started = PacOutput.Classify("Deploy started. AsyncOperationId: 0b0b0b0b-1111-2222-3333-444444444444");
            Assert.AreEqual(PacEventKind.DeployStarted, started.Kind);
            Assert.AreEqual("0b0b0b0b-1111-2222-3333-444444444444", started.Value);
            Assert.AreEqual(PacEventKind.DeploySucceeded, PacOutput.Classify("Deploy completed successfully.").Kind);
            var failed = PacOutput.Classify("Deploy failed: EnvironmentNotInReadyState");
            Assert.AreEqual(PacEventKind.DeployFailed, failed.Kind);
            Assert.AreEqual("EnvironmentNotInReadyState", failed.Value);
            Assert.AreEqual(PacEventKind.SyncStarted, PacOutput.Classify("Database synchronization started. AsyncOperationId: 0b0b0b0b-1111-2222-3333-444444444445").Kind);
            Assert.AreEqual(PacEventKind.SyncSucceeded, PacOutput.Classify("Database synchronization completed successfully.").Kind);
            Assert.AreEqual(PacEventKind.SyncFailed, PacOutput.Classify("Database synchronization failed: table X").Kind);
            var packaged = PacOutput.Classify("Packaged 'Contoso' \u2192 C:\\repo\\bin\\Contoso.zip");
            Assert.AreEqual(PacEventKind.Packaged, packaged.Kind);
            Assert.AreEqual("Contoso", packaged.Value);
            Assert.AreEqual("C:\\repo\\bin\\Contoso.zip", packaged.Extra);
            Assert.AreEqual(PacEventKind.CompileFailed, PacOutput.Classify("Model 'Contoso' compilation failed with 3 error(s). See log at 'x'.").Kind);
            Assert.AreEqual(PacEventKind.None, PacOutput.Classify("Deploy completed successfully?").Kind, "near-misses are not success");
        }

        [TestMethod]
        public void DeviceCode_IsExtracted()
        {
            var e = PacOutput.Classify("To sign in, use a web browser to open the page https://microsoft.com/devicelogin and enter the code ABCD1234 to authenticate.");
            Assert.AreEqual(PacEventKind.DeviceCode, e.Kind);
            Assert.AreEqual("ABCD1234", e.Value);
            Assert.AreEqual("https://microsoft.com/devicelogin", e.Extra);
        }

        [TestMethod]
        public void SignInErrors_AreRecognized()
        {
            Assert.IsTrue(PacOutput.NeedsSignIn(new[] { "Error: AADSTS50076: Due to a configuration change made by your administrator ... multi-factor" }));
            Assert.IsFalse(PacOutput.NeedsSignIn(new[] { "Error: The environment was not found." }));
        }

        [TestMethod]
        public void TenantIsReadFromTheBearerChallenge()
        {
            var header = "Bearer authorization_uri=https://login.microsoftonline.com/72F988BF-86F1-41AF-91AB-2D7CD011DB47/oauth2/authorize, resource_id=https://contoso.crm.dynamics.com/";
            Assert.AreEqual("72f988bf-86f1-41af-91ab-2d7cd011db47", TenantDiscovery.ParseTenant(header));
            Assert.IsNull(TenantDiscovery.ParseTenant("Bearer realm=\"x\""));
        }

        [TestMethod]
        public void Suggestions_FollowTheMicrosoftFaq()
        {
            StringAssert.Contains(PacDeploymentProvider.Suggest(new[] { "Deploy failed: EnvironmentNotInReadyState" }, null), "Retry after a few minutes");
            StringAssert.Contains(PacDeploymentProvider.Suggest(new string[0], "missing prvCreatemsprov_fnopackage"), "System Administrator");
        }
    }

    [TestClass]
    public class PacArgumentTests
    {
        [TestMethod]
        public void Deploy_IncrementalWithModuleSync()
        {
            var args = PacDeploymentProvider.BuildArguments(
                new DeploymentRequest { Mode = DeploymentMode.Incremental, DbSync = DbSyncMode.Module, Modules = new List<string> { "ContosoPkg" } },
                "https://a.crm.dynamics.com/", @"C:\p\a.zip", @"C:\logs\a.pac.log");
            CollectionAssert.AreEqual(
                new[] { "package", "deploy", "--package-type", "erp", "--package", @"C:\p\a.zip", "--environment", "https://a.crm.dynamics.com/", "--build-type", "Incremental", "--db-sync", "Module", "--modules", "ContosoPkg", "--logFile", @"C:\logs\a.pac.log" },
                args);
        }

        [TestMethod]
        public void SyncOnly_UsesDbSyncCommandAndDefaultsToFull()
        {
            var args = PacDeploymentProvider.BuildArguments(new DeploymentRequest { Mode = DeploymentMode.SyncOnly, DbSync = DbSyncMode.None }, "https://a.crm.dynamics.com/", null, @"C:\l.log");
            CollectionAssert.AreEqual(new[] { "package", "db-sync", "--environment", "https://a.crm.dynamics.com/", "--db-sync", "Full" }, args);
        }
    }

    [TestClass]
    public class UdeBridgeTests
    {
        private static UdeMessage Parse(string json)
        {
            Assert.IsTrue(UdeBridge.TryParse(json, out var message, out var error), error);
            return message;
        }

        private static void Reject(string json) => Assert.IsFalse(UdeBridge.TryParse(json, out _, out _), json);

        [TestMethod]
        public void DeployDraft_IsValidated()
        {
            var id = UdeValidation.NewId();
            var m = Parse("{\"type\":\"deploy\",\"draft\":{\"model\":\"Contoso\",\"source\":\"package\",\"packagePath\":\"C:\\\\p\\\\a.zip\",\"mode\":\"Full\",\"dbSync\":\"Module\",\"targets\":[\"" + id + "\"]},\"confirmedTenants\":[\"72F988BF-86F1-41AF-91AB-2D7CD011DB47\",\"junk\"]}");
            Assert.AreEqual(DeploymentMode.Full, m.Draft.Mode);
            Assert.AreEqual(DbSyncMode.Module, m.Draft.DbSync);
            Assert.AreEqual(id, m.Draft.TargetIds.Single());
            CollectionAssert.AreEqual(new[] { "72f988bf-86f1-41af-91ab-2d7cd011db47" }, m.ConfirmedTenants);
        }

        [TestMethod]
        public void UntrustedMessages_AreRejected()
        {
            Reject("{\"type\":\"exec\"}");
            Reject("{\"type\":\"validate\",\"id\":\"../../x\"}");
            Reject("{\"type\":\"deploy\",\"draft\":{\"mode\":\"Everything\",\"targets\":[]}}");
            Reject("{\"type\":\"deploy\",\"draft\":{\"mode\":\"Full\",\"targets\":[\"not-an-id\"]}}");
            Reject("{\"type\":\"deploy\",\"draft\":{\"mode\":\"Full\",\"packagePath\":\"relative.zip\"}}");
            Reject("{\"type\":\"openUrl\",\"url\":\"file:///C:/Windows/notepad.exe\"}");
            Reject("{\"type\":\"openUrl\",\"url\":\"https://evil.example.com/\"}");
            Reject("{\"type\":\"saveEnvironment\",\"environment\":{\"url\":\"x\",\"group\":\"Admins\"}}");
            Reject("{\"type\":\"saveEnvironment\",\"environment\":{\"url\":\"x\",\"pipelineTarget\":\"a;b|c\"}}");
            Reject("{\"type\":\"saveSettings\",\"settings\":{\"adoToken\":\"has space\"}}");
            Reject(new string('x', UdeBridge.MaxMessageLength + 1));
        }

        [TestMethod]
        public void ExternalUrls_AreLimitedToEnvironmentsAndAzureDevOps()
        {
            Assert.IsTrue(UdeBridge.IsAllowedExternalUrl("https://pos-dev.operations.dynamics.com/"));
            Assert.IsTrue(UdeBridge.IsAllowedExternalUrl("https://dev.azure.com/org/project/_build/results?buildId=1"));
            Assert.IsFalse(UdeBridge.IsAllowedExternalUrl("http://pos-dev.operations.dynamics.com/"));
            Assert.IsFalse(UdeBridge.IsAllowedExternalUrl("https://dynamics.com.evil.net/"));
        }
    }

    [TestClass]
    public class UdeStoreTests
    {
        [TestMethod]
        public void Environments_RoundTripAndRemoveClearsPreferences()
        {
            using (var f = new UdeFixture())
            {
                var env = new UdeEnvironment { Id = UdeValidation.NewId(), DisplayName = "POS — Dev", Url = "https://pos.crm.dynamics.com/", Status = ConnectionStatus.Connected, LastValidatedUtc = new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc) };
                f.Store.Upsert(env);
                f.Store.SavePreference(new DeploymentPreference { Scope = "project:c:\\a.rnrproj", Model = "Contoso", TargetIds = new List<string> { env.Id }, Mode = DeploymentMode.Full });
                var loaded = f.Store.LoadEnvironments().Single();
                Assert.AreEqual("POS — Dev", loaded.DisplayName);
                Assert.AreEqual(ConnectionStatus.Connected, loaded.Status);
                Assert.AreEqual(env.LastValidatedUtc, loaded.LastValidatedUtc?.ToUniversalTime());
                Assert.AreEqual(DeploymentMode.Full, f.Store.LoadPreference("PROJECT:C:\\A.RNRPROJ").Mode, "scopes compare case-insensitively");
                Assert.IsNull(f.Store.LoadPreference("project:c:\\other.rnrproj"), "preferences never leak to another project");

                Assert.IsTrue(f.Store.RemoveEnvironment(env.Id));
                Assert.AreEqual(0, f.Store.LoadEnvironments().Count);
                Assert.AreEqual(0, f.Store.LoadPreference("project:c:\\a.rnrproj").TargetIds.Count);
            }
        }

        [TestMethod]
        public void InterruptedDeployments_BecomeUnknownNotSuccess()
        {
            using (var f = new UdeFixture())
            {
                var record = new DeploymentRecord
                {
                    Id = UdeValidation.NewId(),
                    StartedUtc = DateTime.UtcNow,
                    State = DeploymentState.Running,
                    OwnerProcessId = 0,
                    Targets = new List<TargetResult> { new TargetResult { State = DeploymentState.Running }, new TargetResult { State = DeploymentState.Pending } },
                };
                f.Store.SaveRecord(record);
                Assert.AreEqual(1, f.Store.MarkInterrupted(null));
                var loaded = f.Store.LoadHistory().Single();
                Assert.AreEqual(DeploymentState.Unknown, loaded.State);
                Assert.AreEqual(DeploymentState.Unknown, loaded.Targets[0].State);
                Assert.AreEqual(DeploymentState.Skipped, loaded.Targets[1].State);
            }
        }

        [TestMethod]
        public void CorruptFiles_AreKeptAside()
        {
            using (var f = new UdeFixture())
            {
                File.WriteAllText(Path.Combine(f.Store.Folder, "environments.json"), "{ not json");
                Assert.AreEqual(0, f.Store.LoadEnvironments().Count);
                Assert.IsTrue(Directory.GetFiles(f.Store.Folder, "environments.json.corrupt-*").Length == 1);
            }
        }

        [TestMethod]
        public void Secrets_AreEncryptedAtRest()
        {
            using (var f = new UdeFixture())
            {
                var secrets = new SecretStore(Path.Combine(f.Root, "secrets"));
                secrets.Set("ado-pat", "s3cr3t-token-value");
                Assert.AreEqual("s3cr3t-token-value", secrets.Get("ado-pat"));
                var raw = File.ReadAllBytes(Path.Combine(f.Root, "secrets", "ado-pat.bin"));
                Assert.IsFalse(System.Text.Encoding.UTF8.GetString(raw).Contains("s3cr3t"));
                secrets.Remove("ado-pat");
                Assert.IsFalse(secrets.Has("ado-pat"));
            }
        }
    }

    [TestClass]
    public class DeploymentOrchestratorTests
    {
        private const string TenantA = "11111111-aaaa-bbbb-cccc-000000000001";
        private const string TenantB = "22222222-aaaa-bbbb-cccc-000000000002";

        private static (DeploymentOrchestrator orchestrator, PacCli cli) Create(UdeFixture f, FakePac pac, FakeTenants tenants)
        {
            var cli = new PacCli(pac, () => f.PacPath, f.Store.Folder);
            var orchestrator = new DeploymentOrchestrator(f.Store, cli, new IUdeDeploymentProvider[]
            {
                new PacDeploymentProvider(cli, tenants),
                new AzureDevOpsDeploymentProvider(new SecretStore(Path.Combine(f.Root, "secrets"))),
            });
            return (orchestrator, cli);
        }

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

        private static DeploymentRequest Request(UdeFixture f, params UdeEnvironment[] targets) => new DeploymentRequest
        {
            Model = "Contoso",
            Source = PackageSource.ExistingPackage,
            PackagePath = f.Package,
            Mode = DeploymentMode.Incremental,
            DbSync = DbSyncMode.Full,
            TargetIds = targets.Select(t => t.Id).ToList(),
        };

        [TestMethod]
        public void TwoTargets_SameImmutablePackage_EachWithItsOwnProfile()
        {
            using (var f = new UdeFixture())
            {
                var pac = new FakePac { Active = "my-own-profile" };
                pac.Profiles.Add(("my-own-profile", "me@home.com", "https://home.crm.dynamics.com/"));
                var tenants = new FakeTenants();
                var a = f.AddEnvironment(pac, tenants, "POS Dev", "https://pos.crm.dynamics.com/", TenantA, "dev@a.com");
                var b = f.AddEnvironment(pac, tenants, "Customer Dev", "https://cust.crm4.dynamics.com/", TenantB, "dev@b.com");
                var (orchestrator, cli) = Create(f, pac, tenants);
                using (cli)
                {
                    orchestrator.Start(Request(f, a, b));
                    var record = Wait(orchestrator);

                    Assert.AreEqual(DeploymentState.Succeeded, record.State);
                    Assert.IsTrue(record.Targets.All(t => t.State == DeploymentState.Succeeded && t.Verified));
                    Assert.AreEqual(UdeValidation.Sha256(f.Package), record.PackageHash);
                    CollectionAssert.AreEqual(new[] { a.ProfileName, b.ProfileName }, pac.ActiveAtDeploy, "each target deploys under its own profile");
                    Assert.AreEqual("my-own-profile", pac.Active, "the developer's active PAC profile is restored");
                    Assert.AreEqual("dev@b.com", record.Targets[1].Account);
                    Assert.AreEqual("0b0b0b0b-1111-2222-3333-444444444444", record.Targets[0].OperationId);
                    Assert.IsTrue(record.Targets[0].Stages.All(s => s.State == StageState.Done), string.Join(",", record.Targets[0].Stages.Select(s => s.Key + "=" + s.State)));
                    Assert.IsTrue(File.ReadAllText(record.Targets[0].LogFile).Contains("Deploy completed successfully."));
                    Assert.IsNotNull(f.Store.LoadEnvironments().Single(e => e.Id == a.Id).LastDeploymentUtc);
                    Assert.AreEqual(DeploymentState.Succeeded, f.Store.LoadHistory().Single().State);
                }
            }
        }

        [TestMethod]
        public void FirstFailure_StopsTheRest_AndNothingIsCalledSuccess()
        {
            using (var f = new UdeFixture())
            {
                var pac = new FakePac();
                var tenants = new FakeTenants();
                var a = f.AddEnvironment(pac, tenants, "A", "https://a.crm.dynamics.com/", TenantA, "dev@a.com");
                var b = f.AddEnvironment(pac, tenants, "B", "https://b.crm.dynamics.com/", TenantA, "dev@a.com");
                pac.DeployByUrl[a.Url] = (1, new[] { "Uploading package 'p.zip' (10 bytes) to Dataverse...", "Deploy started. AsyncOperationId: 0b0b0b0b-1111-2222-3333-444444444444", "Deploy failed: EnvironmentNotInReadyState" });
                var (orchestrator, cli) = Create(f, pac, tenants);
                using (cli)
                {
                    orchestrator.Start(Request(f, a, b));
                    var record = Wait(orchestrator);
                    Assert.AreEqual(DeploymentState.Failed, record.State);
                    Assert.AreEqual(DeploymentState.Failed, record.Targets[0].State);
                    Assert.AreEqual("EnvironmentNotInReadyState", record.Targets[0].Error);
                    StringAssert.Contains(record.Targets[0].SuggestedAction, "Retry after a few minutes");
                    Assert.AreEqual(StageState.Failed, record.Targets[0].Stages.Single(s => s.Key == "deploy").State);
                    Assert.AreEqual(DeploymentState.Skipped, record.Targets[1].State);
                    Assert.AreEqual(1, pac.ActiveAtDeploy.Count, "B was never deployed");
                }
            }
        }

        [TestMethod]
        public void TenantChange_BlocksBeforeAnythingIsDeployed()
        {
            using (var f = new UdeFixture())
            {
                var pac = new FakePac();
                var tenants = new FakeTenants();
                var a = f.AddEnvironment(pac, tenants, "A", "https://a.crm.dynamics.com/", TenantA, "dev@a.com");
                tenants.TenantByUrl[a.Url] = TenantB;
                var (orchestrator, cli) = Create(f, pac, tenants);
                using (cli)
                {
                    orchestrator.Start(Request(f, a));
                    var record = Wait(orchestrator);
                    Assert.AreEqual(DeploymentState.Failed, record.State);
                    StringAssert.Contains(record.Targets[0].Error, "Tenant mismatch");
                    Assert.AreEqual(0, pac.ActiveAtDeploy.Count);
                    Assert.IsFalse(pac.Calls.Any(c => c.StartsWith("package", StringComparison.Ordinal)));
                }
            }
        }

        [TestMethod]
        public void AccountChange_BlocksDeployment()
        {
            using (var f = new UdeFixture())
            {
                var pac = new FakePac();
                var tenants = new FakeTenants();
                var a = f.AddEnvironment(pac, tenants, "A", "https://a.crm.dynamics.com/", TenantA, "dev@a.com");
                pac.AccountByUrl[a.Url] = "someone.else@a.com";
                var (orchestrator, cli) = Create(f, pac, tenants);
                using (cli)
                {
                    orchestrator.Start(Request(f, a));
                    var record = Wait(orchestrator);
                    Assert.AreEqual(DeploymentState.Failed, record.State);
                    StringAssert.Contains(record.Targets[0].Error, "someone.else@a.com");
                    Assert.AreEqual(0, pac.ActiveAtDeploy.Count);
                }
            }
        }

        [TestMethod]
        public void ExpiredSignIn_IsReportedAsSignInRequired()
        {
            using (var f = new UdeFixture())
            {
                var pac = new FakePac();
                var tenants = new FakeTenants();
                var a = f.AddEnvironment(pac, tenants, "A", "https://a.crm.dynamics.com/", TenantA, "dev@a.com");
                pac.AccountByUrl.Remove(a.Url);
                var (orchestrator, cli) = Create(f, pac, tenants);
                using (cli)
                {
                    orchestrator.Start(Request(f, a));
                    var record = Wait(orchestrator);
                    Assert.AreEqual(DeploymentState.Failed, record.State);
                    StringAssert.Contains(record.Targets[0].SuggestedAction, "Sign in");
                }
            }
        }

        [TestMethod]
        public void SilentExit_IsUnknownNeverSuccess()
        {
            using (var f = new UdeFixture())
            {
                var pac = new FakePac();
                var tenants = new FakeTenants();
                var a = f.AddEnvironment(pac, tenants, "A", "https://a.crm.dynamics.com/", TenantA, "dev@a.com");
                pac.DeployByUrl[a.Url] = (0, new[] { "Uploading package 'p.zip' (10 bytes) to Dataverse..." });
                var (orchestrator, cli) = Create(f, pac, tenants);
                using (cli)
                {
                    orchestrator.Start(Request(f, a));
                    var record = Wait(orchestrator);
                    Assert.AreEqual(DeploymentState.Unknown, record.State);
                    Assert.IsFalse(record.Targets[0].Verified);
                }
            }
        }

        [TestMethod]
        public void SecondDeployment_IsRejectedWhileOneRuns()
        {
            using (var f = new UdeFixture())
            {
                var pac = new FakePac { DeployDelay = TimeSpan.FromMilliseconds(600) };
                var tenants = new FakeTenants();
                var a = f.AddEnvironment(pac, tenants, "A", "https://a.crm.dynamics.com/", TenantA, "dev@a.com");
                var (orchestrator, cli) = Create(f, pac, tenants);
                using (cli)
                {
                    orchestrator.Start(Request(f, a));
                    Assert.ThrowsException<DeploymentRejectedException>(() => orchestrator.Start(Request(f, a)));
                    Wait(orchestrator);
                }
            }
        }

        [TestMethod]
        public void Cancel_AfterSubmission_IsUnknown()
        {
            using (var f = new UdeFixture())
            {
                var pac = new FakePac { DeployDelay = TimeSpan.FromSeconds(10) };
                var tenants = new FakeTenants();
                var a = f.AddEnvironment(pac, tenants, "A", "https://a.crm.dynamics.com/", TenantA, "dev@a.com");
                var (orchestrator, cli) = Create(f, pac, tenants);
                using (cli)
                {
                    orchestrator.Start(Request(f, a));
                    var until = DateTime.UtcNow.AddSeconds(5);
                    while (pac.ActiveAtDeploy.Count == 0 && DateTime.UtcNow < until)
                    {
                        Thread.Sleep(10);
                    }

                    orchestrator.Cancel();
                    var record = Wait(orchestrator);
                    Assert.AreNotEqual(DeploymentState.Succeeded, record.State);
                    Assert.IsFalse(record.Targets[0].Verified);
                }
            }
        }

        [TestMethod]
        public void InvalidRequests_AreRejectedBeforeStarting()
        {
            using (var f = new UdeFixture())
            {
                var pac = new FakePac();
                var tenants = new FakeTenants();
                var a = f.AddEnvironment(pac, tenants, "A", "https://a.crm.dynamics.com/", TenantA, "dev@a.com");
                var (orchestrator, cli) = Create(f, pac, tenants);
                using (cli)
                {
                    var noTargets = Request(f);
                    Assert.ThrowsException<DeploymentRejectedException>(() => orchestrator.Start(noTargets));
                    var noPackage = Request(f, a);
                    noPackage.PackagePath = Path.Combine(f.Root, "missing.zip");
                    Assert.ThrowsException<DeploymentRejectedException>(() => orchestrator.Start(noPackage));
                    var twice = Request(f, a);
                    twice.TargetIds.Add(a.Id);
                    Assert.ThrowsException<DeploymentRejectedException>(() => orchestrator.Start(twice));
                    var compileWithoutSolution = Request(f, a);
                    compileWithoutSolution.Source = PackageSource.CompileSolution;
                    Assert.ThrowsException<DeploymentRejectedException>(() => orchestrator.Start(compileWithoutSolution));
                    Assert.IsFalse(orchestrator.IsRunning);
                }
            }
        }

        [TestMethod]
        public void Aggregate_RequiresVerifiedSuccessEverywhere()
        {
            var record = new DeploymentRecord
            {
                Targets = new List<TargetResult>
                {
                    new TargetResult { State = DeploymentState.Succeeded, Verified = true },
                    new TargetResult { State = DeploymentState.Succeeded, Verified = false },
                },
            };
            Assert.AreEqual(DeploymentState.Unknown, DeploymentOrchestrator.Aggregate(record));
            record.Targets[1].State = DeploymentState.Failed;
            Assert.AreEqual(DeploymentState.Failed, DeploymentOrchestrator.Aggregate(record));
        }

        [TestMethod]
        public void NotAZip_IsRejected()
        {
            using (var f = new UdeFixture())
            {
                var file = Path.Combine(f.Root, "fake.zip");
                File.WriteAllText(file, "not a zip");
                StringAssert.Contains(DeploymentOrchestrator.CheckPackage(file), "not a valid ZIP");
                Assert.IsNull(DeploymentOrchestrator.CheckPackage(f.Package));
            }
        }
    }

    [TestClass]
    public class AzureDevOpsProviderTests
    {
        private static UdeSettings Settings() => new UdeSettings
        {
            AdoOrganizationUrl = "https://dev.azure.com/contoso",
            AdoProject = "ERP Platform",
            AdoPipelineId = 42,
            AdoTargetParameter = "environment",
            AdoBranch = "main",
        };

        [TestMethod]
        public void RunBody_CarriesOnlyTheConfiguredParameterAndBranch()
        {
            var body = AzureDevOpsDeploymentProvider.BuildRunBody(Settings(), new UdeEnvironment { PipelineTarget = "pos-dev" });
            Assert.AreEqual("{\"templateParameters\":{\"environment\":\"pos-dev\"},\"resources\":{\"repositories\":{\"self\":{\"refName\":\"refs/heads/main\"}}}}", body);
            Assert.AreEqual("https://dev.azure.com/contoso/ERP%20Platform/_apis/pipelines/42/runs", AzureDevOpsDeploymentProvider.RunsUrl(Settings()));
        }

        [TestMethod]
        public void MissingSettings_AreExplained()
        {
            StringAssert.Contains(AzureDevOpsDeploymentProvider.CheckSettings(new UdeSettings(), true), "organization URL");
            StringAssert.Contains(AzureDevOpsDeploymentProvider.CheckSettings(Settings(), false), "personal access token");
            Assert.IsNull(AzureDevOpsDeploymentProvider.CheckSettings(Settings(), true));
            var bad = Settings();
            bad.AdoOrganizationUrl = "https://evil.example.com/contoso";
            Assert.IsNotNull(AzureDevOpsDeploymentProvider.CheckSettings(bad, true));
        }

        [TestMethod]
        public async Task Run_IsQueuedPolledAndVerified()
        {
            using (var f = new UdeFixture())
            {
                var secrets = new SecretStore(Path.Combine(f.Root, "secrets"));
                secrets.Set(AzureDevOpsDeploymentProvider.SecretName, "pat123");
                var http = new FakeHttp();
                http.Responses.Enqueue((HttpStatusCode.OK, "{\"id\":77,\"state\":\"inProgress\",\"_links\":{\"web\":{\"href\":\"https://dev.azure.com/contoso/x/_build/results?buildId=77\"}}}"));
                http.Responses.Enqueue((HttpStatusCode.OK, "{\"id\":77,\"state\":\"inProgress\"}"));
                http.Responses.Enqueue((HttpStatusCode.OK, "{\"id\":77,\"state\":\"completed\",\"result\":\"succeeded\"}"));
                var provider = new AzureDevOpsDeploymentProvider(secrets, http, TimeSpan.FromMilliseconds(5));
                var env = new UdeEnvironment { Id = UdeValidation.NewId(), DisplayName = "POS", PipelineTarget = "pos-dev", DeploymentMethod = DeploymentMethods.AzureDevOps };
                var target = new TargetResult { Stages = provider.PlanStages(new DeploymentRequest()).ToList() };
                using (var log = new StringWriter())
                {
                    await provider.DeployAsync(new TargetContext { Environment = env, Target = target, Settings = Settings(), Log = log, Request = new DeploymentRequest() }, CancellationToken.None);
                    Assert.IsFalse(log.ToString().Contains("pat123"), "the token never reaches the log");
                }

                Assert.AreEqual(DeploymentState.Succeeded, target.State);
                Assert.IsTrue(target.Verified);
                Assert.AreEqual("77", target.OperationId);
                Assert.AreEqual("https://dev.azure.com/contoso/x/_build/results?buildId=77", target.RunUrl);
                Assert.AreEqual(HttpMethod.Post, http.Requests[0].method);
                StringAssert.Contains(http.Requests[0].body, "pos-dev");
                Assert.AreEqual("Basic " + Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes(":pat123")), http.Requests[0].auth);
            }
        }

        [TestMethod]
        public async Task RejectedToken_FailsWithAReadableMessage()
        {
            using (var f = new UdeFixture())
            {
                var secrets = new SecretStore(Path.Combine(f.Root, "secrets"));
                secrets.Set(AzureDevOpsDeploymentProvider.SecretName, "expired");
                var http = new FakeHttp();
                http.Responses.Enqueue((HttpStatusCode.Unauthorized, string.Empty));
                var provider = new AzureDevOpsDeploymentProvider(secrets, http, TimeSpan.FromMilliseconds(5));
                var env = new UdeEnvironment { PipelineTarget = "pos-dev" };
                var target = new TargetResult { Stages = provider.PlanStages(new DeploymentRequest()).ToList() };
                await provider.DeployAsync(new TargetContext { Environment = env, Target = target, Settings = Settings(), Log = new StringWriter(), Request = new DeploymentRequest() }, CancellationToken.None);
                Assert.AreEqual(DeploymentState.Failed, target.State);
                StringAssert.Contains(target.Error, "personal access token");
            }
        }
    }

    [TestClass]
    public class UdeReadinessAndDiscoveryTests
    {
        private static ProviderCapabilities Pac(UdeEnvironment e) => new ProviderCapabilities { Available = true, Full = true, Incremental = e.DeploymentMethod != DeploymentMethods.AzureDevOps, SyncOnly = e.DeploymentMethod != DeploymentMethods.AzureDevOps, ChoosesDbSync = true, UsesLocalPackage = true };

        [TestMethod]
        public void Readiness_ReportsRealBlockersAndWarnings()
        {
            var now = DateTime.UtcNow;
            var ok = new UdeEnvironment { Id = UdeValidation.NewId(), DisplayName = "A", Status = ConnectionStatus.Connected, LastValidatedUtc = now, TenantId = "t1", ErpUrl = "https://a", ErpVersion = "10.0.1" };
            var other = new UdeEnvironment { Id = UdeValidation.NewId(), DisplayName = "B", Status = ConnectionStatus.Connected, LastValidatedUtc = now, TenantId = "t2", ErpUrl = "https://b", ErpVersion = "10.0.2" };
            var unchecked_ = new UdeEnvironment { Id = UdeValidation.NewId(), DisplayName = "C", Status = ConnectionStatus.NotChecked };
            var pipeline = new UdeEnvironment { Id = UdeValidation.NewId(), DisplayName = "D", DeploymentMethod = DeploymentMethods.AzureDevOps };
            var all = new List<UdeEnvironment> { ok, other, unchecked_, pipeline };

            var none = ReadinessService.Check(new DeploymentRequest(), all, new UdeSettings(), Pac, null, now);
            Assert.IsTrue(none.Any(i => i.Severity == ReadinessSeverity.Blocker && i.Title.Contains("target")));

            var issues = ReadinessService.Check(new DeploymentRequest { TargetIds = { ok.Id, other.Id, unchecked_.Id }, Mode = DeploymentMode.Full }, all, new UdeSettings(), Pac, null, now);
            Assert.IsTrue(issues.Any(i => i.Severity == ReadinessSeverity.Blocker && i.Title.StartsWith("C:") && i.Action == "validate"));
            Assert.IsTrue(issues.Any(i => i.Severity == ReadinessSeverity.Blocker && i.Title.Contains("deployable package")));
            Assert.IsTrue(issues.Any(i => i.Severity == ReadinessSeverity.Warning && i.Title.Contains("2 tenants")));
            Assert.IsTrue(issues.Any(i => i.Severity == ReadinessSeverity.Warning && i.Title.Contains("application versions")));

            var adoIncremental = ReadinessService.Check(new DeploymentRequest { TargetIds = { pipeline.Id }, Mode = DeploymentMode.Incremental }, all, new UdeSettings(), Pac, null, now);
            Assert.IsTrue(adoIncremental.Any(i => i.Severity == ReadinessSeverity.Blocker && i.Title.Contains("incremental")));

            var mixed = ReadinessService.Check(new DeploymentRequest { TargetIds = { ok.Id, pipeline.Id }, Mode = DeploymentMode.Full }, all, new UdeSettings(), Pac, null, now);
            Assert.IsTrue(mixed.Any(i => i.Title.Contains("Mixed")));
        }

        [TestMethod]
        public void SolutionModels_AreReadLeniently_AndCommitFromGitFiles()
        {
            var root = Path.Combine(Path.GetTempPath(), "xora-sol-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                Directory.CreateDirectory(Path.Combine(root, ".erp"));
                File.WriteAllText(Path.Combine(root, ".erp", "xpp.json"), "{\"version\":1,\"models\":[\"Contoso\",{\"name\":\"ContosoExt\"}]}");
                CollectionAssert.AreEqual(new[] { "Contoso", "ContosoExt" }, ModelDiscovery.ReadSolutionModels(root));
                Assert.AreEqual(root, ModelDiscovery.FindSolutionRoot(Path.Combine(root, "src", "Contoso"), 3) ?? ModelDiscovery.FindSolutionRoot(root, 0));

                var git = Path.Combine(root, ".git");
                Directory.CreateDirectory(Path.Combine(git, "refs", "heads"));
                File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
                File.WriteAllText(Path.Combine(git, "packed-refs"), "# pack-refs\n0123456789abcdef0123456789abcdef01234567 refs/heads/main\n");
                Assert.AreEqual("0123456789abcdef0123456789abcdef01234567", ModelDiscovery.ReadCommit(root));
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }
    }
}
