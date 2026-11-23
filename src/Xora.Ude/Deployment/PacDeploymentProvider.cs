using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xora.Ude.Auth;
using Xora.Ude.Pac;

namespace Xora.Ude.Deployment
{
    /// <summary>
    /// Deploys with the Power Platform CLI: <c>pac package deploy --package-type erp</c> (Full or Incremental build
    /// type, optional database sync) and <c>pac package db-sync</c>. Each target runs under its own PAC CLI profile,
    /// after a pre-flight identity and tenant check in the same gate. Stages advance only on PAC CLI's own status lines.
    /// </summary>
    public sealed class PacDeploymentProvider : IUdeDeploymentProvider
    {
        public const string StageIdentity = "identity";
        public const string StageUpload = "upload";
        public const string StageDeploy = "deploy";
        public const string StageSync = "sync";

        private readonly PacCli pac;
        private readonly ITenantDiscovery tenants;

        public PacDeploymentProvider(PacCli pac, ITenantDiscovery tenants)
        {
            this.pac = pac;
            this.tenants = tenants;
        }

        public string Method => DeploymentMethods.PacCli;

        public string DisplayName => "Power Platform CLI";

        public ProviderCapabilities GetCapabilities(UdeEnvironment environment, UdeSettings settings)
        {
            var install = pac.Installation;
            return new ProviderCapabilities
            {
                Available = install.Found,
                Reason = install.Found ? null : install.Problem,
                Full = true,
                Incremental = true,
                SyncOnly = true,
                ChoosesDbSync = true,
                UsesLocalPackage = true,
                UnifiedPackages = install.Found && install.IsWindowsBuild,
                UnifiedReason = !install.Found ? install.Problem : install.IsWindowsBuild ? null :
                    "The installed PAC CLI (" + install.Source + ") is the cross-platform build, which cannot run Package Deployer. Install the Windows build with UDE Manager's Install button.",
            };
        }

        public IReadOnlyList<DeploymentStage> PlanStages(DeploymentRequest request)
        {
            var stages = new List<DeploymentStage> { Stage(StageIdentity, "Verify identity and tenant") };
            if (request.Mode != DeploymentMode.SyncOnly && ReadinessService.UsesUnifiedPackage(request))
            {
                stages.Add(Stage(StageDeploy, "Deploy unified package (Package Deployer)"));
            }
            else if (request.Mode != DeploymentMode.SyncOnly)
            {
                stages.Add(Stage(StageUpload, "Upload package"));
                stages.Add(Stage(StageDeploy, request.Mode == DeploymentMode.Incremental ? "Apply changes (incremental)" : "Apply package (full)"));
            }

            if (request.Mode == DeploymentMode.SyncOnly || request.DbSync != DbSyncMode.None)
            {
                stages.Add(Stage(StageSync, request.DbSync == DbSyncMode.Module ? "Synchronize database (models)" : "Synchronize database"));
            }

            return stages;
        }

        private static DeploymentStage Stage(string key, string title) => new DeploymentStage { Key = key, Title = title, State = StageState.Pending };

        /// <summary>PAC CLI arguments for the request. Public for tests.</summary>
        public static List<string> BuildArguments(DeploymentRequest request, string environmentUrl, string packagePath, string pacLogFile)
        {
            var args = new List<string>();
            if (request.Mode != DeploymentMode.SyncOnly && ReadinessService.IsUnifiedPackage(packagePath))
            {
                // A unified package goes through Package Deployer (the default package type). The database sync is a
                // separate, documented step (BuildSyncArguments) because --db-sync belongs to --package-type erp.
                args.AddRange(new[] { "package", "deploy", "--package", packagePath, "--environment", environmentUrl });
                if (!string.IsNullOrEmpty(pacLogFile))
                {
                    args.Add("--logFile");
                    args.Add(pacLogFile);
                }

                return args;
            }

            var sync = request.Mode == DeploymentMode.SyncOnly && request.DbSync == DbSyncMode.None ? DbSyncMode.Full : request.DbSync;
            if (request.Mode == DeploymentMode.SyncOnly)
            {
                args.AddRange(new[] { "package", "db-sync", "--environment", environmentUrl, "--db-sync", sync.ToString() });
            }
            else
            {
                args.AddRange(new[]
                {
                    "package", "deploy",
                    "--package-type", "erp",
                    "--package", packagePath,
                    "--environment", environmentUrl,
                    "--build-type", request.Mode == DeploymentMode.Incremental ? "Incremental" : "Full",
                    "--db-sync", sync.ToString(),
                });
            }

            if (sync == DbSyncMode.Module)
            {
                args.Add("--modules");
                args.Add(string.Join(",", request.Modules));
            }

            if (!string.IsNullOrEmpty(pacLogFile) && request.Mode != DeploymentMode.SyncOnly)
            {
                args.Add("--logFile");
                args.Add(pacLogFile);
            }

            return args;
        }

        /// <summary><c>pac package db-sync</c> after a unified package. Public for tests.</summary>
        public static List<string> BuildSyncArguments(DeploymentRequest request, string environmentUrl)
        {
            var args = new List<string> { "package", "db-sync", "--environment", environmentUrl, "--db-sync", request.DbSync.ToString() };
            if (request.DbSync == DbSyncMode.Module)
            {
                args.Add("--modules");
                args.Add(string.Join(",", request.Modules));
            }

            return args;
        }

        public async Task DeployAsync(TargetContext context, CancellationToken cancellationToken)
        {
            var env = context.Environment;
            var target = context.Target;
            var request = context.Request;
            if (!UdeValidation.TryNormalizeEnvironmentUrl(env.Url, out var url, out var urlError))
            {
                Fail(context, StageIdentity, urlError, "Edit the environment URL.");
                return;
            }

            // 1. Tenant: the environment must still belong to the pinned tenant.
            context.Begin(StageIdentity, "Checking tenant…");
            string tenant;
            try
            {
                tenant = await tenants.DiscoverTenantAsync(url, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                Fail(context, StageIdentity, "The environment could not be reached: " + (ex.InnerException?.Message ?? ex.Message), "Check the network and that the environment is running.");
                return;
            }

            if (!string.IsNullOrEmpty(env.TenantId) && !string.Equals(env.TenantId, tenant, StringComparison.OrdinalIgnoreCase))
            {
                Fail(context, StageIdentity, $"Tenant mismatch: the environment reports tenant {tenant ?? "(none)"}, it was registered under {env.TenantId}. Nothing was deployed.", "Verify the environment URL; re-register the environment if the move is expected.");
                return;
            }

            target.TenantId = tenant ?? env.TenantId;
            var unified = request.Mode != DeploymentMode.SyncOnly && ReadinessService.IsUnifiedPackage(context.PackagePath);
            if (unified && !pac.Installation.IsWindowsBuild)
            {
                Fail(context, StageIdentity, GetCapabilities(env, context.Settings).UnifiedReason, "Install the Windows build of Power Platform CLI from UDE Manager, then retry.");
                return;
            }
            var pacLog = context.Target.LogFile == null ? null : System.IO.Path.ChangeExtension(context.Target.LogFile, ".pac.log");
            var args = BuildArguments(request, url, context.PackagePath, pacLog);

            try
            {
                await pac.WithProfileAsync(env.ProfileName, "Deploying to " + env.DisplayName, async () =>
                {
                    // 2. Identity: the profile must answer for this environment, as the expected account.
                    var who = await pac.RunAsync(new[] { "env", "who", "--environment", url }, context.WriteLog, cancellationToken, TimeSpan.FromMinutes(3)).ConfigureAwait(false);
                    var info = who.ExitCode == 0 ? PacOutput.ParseWho(who.Lines) : null;
                    if (info == null)
                    {
                        var signIn = PacOutput.NeedsSignIn(who.Lines);
                        Fail(context, StageIdentity, signIn ? "The sign-in for this environment expired or needs another step (MFA, consent)." : PacOutput.LastError(who.Lines), signIn ? "Sign in to the environment again, then retry." : null);
                        return false;
                    }

                    if (!string.IsNullOrEmpty(info.OrgUrl) && UdeValidation.TryNormalizeEnvironmentUrl(info.OrgUrl, out var reported, out _) && !string.Equals(reported, url, StringComparison.OrdinalIgnoreCase))
                    {
                        Fail(context, StageIdentity, "PAC CLI answered for " + reported + " instead of " + url + ". Nothing was deployed.", "Sign in to the environment again.");
                        return false;
                    }

                    if (!string.IsNullOrEmpty(env.Account) && !string.IsNullOrEmpty(info.Account) && !string.Equals(env.Account, info.Account, StringComparison.OrdinalIgnoreCase))
                    {
                        Fail(context, StageIdentity, $"The profile now signs in as {info.Account}, but this environment was validated as {env.Account}. Nothing was deployed.", "Check the connection on the environment card to accept the new account.");
                        return false;
                    }

                    if (request.Mode != DeploymentMode.SyncOnly && string.IsNullOrEmpty(info.ErpUrl))
                    {
                        context.WriteLog("PAC CLI reports no linked Finance and Operations URL; the deploy may be rejected.");
                    }

                    target.Account = info.Account;
                    context.Complete(StageIdentity, StageState.Done, (info.Account ?? "signed in") + " · tenant " + (target.TenantId ?? "unknown"));

                    // 3. Deploy / sync.
                    if (unified)
                    {
                        await RunUnifiedAsync(context, args, url, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await RunDeployAsync(context, args, cancellationToken).ConfigureAwait(false);
                    }
                    return true;
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (PacProfileMissingException ex)
            {
                Fail(context, StageIdentity, ex.Message, "Sign in to the environment again.");
            }
            catch (PacCommandException ex)
            {
                Fail(context, CurrentStage(context) ?? StageIdentity, ex.Message, null);
            }
        }

        private async Task RunDeployAsync(TargetContext context, List<string> args, CancellationToken cancellationToken)
        {
            var target = context.Target;
            var request = context.Request;
            var deploySucceeded = false;
            var syncSucceeded = false;
            string failure = null;

            void OnLine(string line)
            {
                context.WriteLog(line);
                var e = PacOutput.Classify(line);
                switch (e.Kind)
                {
                    case PacEventKind.UploadStarted:
                        context.Begin(StageUpload, line.Trim());
                        break;
                    case PacEventKind.DeployStarted:
                        target.OperationId = e.Value;
                        context.Complete(StageUpload, StageState.Done);
                        context.Begin(StageDeploy, "Operation " + e.Value);
                        break;
                    case PacEventKind.DeployWaiting:
                        context.Begin(StageDeploy);
                        break;
                    case PacEventKind.DeploySucceeded:
                        deploySucceeded = true;
                        context.Complete(StageUpload, StageState.Done);
                        context.Complete(StageDeploy, StageState.Done, "The service reported the deployment complete.");
                        break;
                    case PacEventKind.DeployFailed:
                        failure = e.Value;
                        context.Complete(StageDeploy, StageState.Failed, e.Value);
                        break;
                    case PacEventKind.SyncStarted:
                        target.SyncOperationId = e.Value;
                        context.Begin(StageSync, "Operation " + e.Value);
                        break;
                    case PacEventKind.SyncWaiting:
                        context.Begin(StageSync);
                        break;
                    case PacEventKind.SyncSucceeded:
                        syncSucceeded = true;
                        context.Complete(StageSync, StageState.Done, "The service reported the synchronization complete.");
                        break;
                    case PacEventKind.SyncFailed:
                        failure = "Database synchronization failed: " + e.Value;
                        context.Complete(StageSync, StageState.Failed, e.Value);
                        break;
                }

                context.Changed?.Invoke();
            }

            ProcessResult result;
            try
            {
                if (request.Mode == DeploymentMode.SyncOnly)
                {
                    context.Begin(StageSync, "Starting…");
                }
                else
                {
                    context.Begin(StageUpload, "Starting PAC CLI…");
                }

                result = await pac.RunAsync(args, OnLine, cancellationToken, TimeSpan.FromHours(3)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Killing PAC CLI does not stop a server operation that was already submitted.
                var submitted = !string.IsNullOrEmpty(target.OperationId) || !string.IsNullOrEmpty(target.SyncOperationId);
                target.State = submitted ? DeploymentState.Unknown : DeploymentState.Canceled;
                target.Error = submitted
                    ? "Canceled in Xora after the operation was submitted. The environment may still be applying it."
                    : "Canceled before anything was submitted.";
                target.SuggestedAction = submitted ? "Check the operation in the Finance and Operations Package Manager app (Operation History) before retrying." : null;
                MarkRunning(context, StageState.Skipped);
                throw;
            }

            var syncRequested = context.Stage(StageSync) != null;
            if (result.ExitCode == 0 && !result.TimedOut)
            {
                if (request.Mode == DeploymentMode.SyncOnly)
                {
                    target.Verified = syncSucceeded;
                    target.State = syncSucceeded ? DeploymentState.Succeeded : DeploymentState.Unknown;
                    if (!syncSucceeded)
                    {
                        context.Complete(StageSync, StageState.Skipped, "PAC CLI ended without reporting the result.");
                    }
                }
                else
                {
                    if (syncRequested && !syncSucceeded && deploySucceeded)
                    {
                        // The sync option is sent with the deploy request (msprov_dbsyncoptions): the operation that
                        // reported success includes it.
                        context.Complete(StageSync, StageState.Done, "Requested with the deployment; the service reported the operation complete.");
                    }

                    target.Verified = deploySucceeded;
                    target.State = deploySucceeded ? DeploymentState.Succeeded : DeploymentState.Unknown;
                }

                if (target.State == DeploymentState.Unknown)
                {
                    target.Error = "PAC CLI exited without reporting success or failure. The result is unknown.";
                    target.SuggestedAction = "Check the environment's Operation History before retrying.";
                    MarkRunning(context, StageState.Skipped);
                }

                return;
            }

            target.State = result.TimedOut ? DeploymentState.Unknown : DeploymentState.Failed;
            target.Error = result.TimedOut
                ? "PAC CLI did not finish within 3 hours. The environment may still be applying the package."
                : failure ?? PacOutput.LastError(result.Lines);
            target.SuggestedAction = Suggest(result.Lines, target.Error);
            MarkRunning(context, StageState.Failed);
        }

        /// <summary>
        /// Package Deployer run, then (when asked) <c>pac package db-sync</c>. Success needs PAC CLI's own success line for
        /// each step; anything else is Failed or Unknown, never assumed.
        /// </summary>
        private async Task RunUnifiedAsync(TargetContext context, List<string> args, string url, CancellationToken cancellationToken)
        {
            var target = context.Target;
            var deployed = false;
            context.Begin(StageDeploy, "Package Deployer is importing the package…");
            ProcessResult result;
            try
            {
                result = await pac.RunAsync(
                    args,
                    line =>
                    {
                        context.WriteLog(line);
                        if (PacOutput.Classify(line).Kind == PacEventKind.PackageDeployed)
                        {
                            deployed = true;
                            context.Complete(StageDeploy, StageState.Done, "PAC CLI reported the package deployed.");
                        }

                        context.Changed?.Invoke();
                    },
                    cancellationToken,
                    TimeSpan.FromHours(3)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                target.State = DeploymentState.Unknown;
                target.Error = "Canceled in Xora while Package Deployer was running. The environment may still be importing the package.";
                target.SuggestedAction = "Check the environment (Power Platform admin center › the environment › History) before retrying.";
                MarkRunning(context, StageState.Skipped);
                throw;
            }

            if (result.TimedOut || result.ExitCode != 0)
            {
                target.State = result.TimedOut ? DeploymentState.Unknown : DeploymentState.Failed;
                target.Error = result.TimedOut ? "PAC CLI did not finish within 3 hours. The environment may still be importing the package." : PacOutput.LastError(result.Lines);
                target.SuggestedAction = Suggest(result.Lines, target.Error);
                MarkRunning(context, StageState.Failed);
                return;
            }

            if (!deployed)
            {
                target.State = DeploymentState.Unknown;
                target.Error = "PAC CLI exited without reporting that the package was deployed. The result is unknown.";
                target.SuggestedAction = "Open the log and check the environment before retrying.";
                MarkRunning(context, StageState.Skipped);
                return;
            }

            if (context.Stage(StageSync) == null)
            {
                target.State = DeploymentState.Succeeded;
                target.Verified = true;
                return;
            }

            // Database synchronization as its own documented step.
            var synced = false;
            string syncFailure = null;
            context.Begin(StageSync, "Starting…");
            try
            {
                result = await pac.RunAsync(
                    BuildSyncArguments(context.Request, url),
                    line =>
                    {
                        context.WriteLog(line);
                        var e = PacOutput.Classify(line);
                        switch (e.Kind)
                        {
                            case PacEventKind.SyncStarted:
                                target.SyncOperationId = e.Value;
                                context.Begin(StageSync, "Operation " + e.Value);
                                break;
                            case PacEventKind.SyncSucceeded:
                                synced = true;
                                context.Complete(StageSync, StageState.Done, "The service reported the synchronization complete.");
                                break;
                            case PacEventKind.SyncFailed:
                                syncFailure = "the database synchronization failed: " + e.Value;
                                context.Complete(StageSync, StageState.Failed, e.Value);
                                break;
                        }

                        context.Changed?.Invoke();
                    },
                    cancellationToken,
                    TimeSpan.FromHours(3)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                target.State = DeploymentState.Unknown;
                target.Error = "The package was deployed; the database synchronization was canceled in Xora and may still be running.";
                MarkRunning(context, StageState.Skipped);
                throw;
            }

            if (synced && result.ExitCode == 0)
            {
                target.State = DeploymentState.Succeeded;
                target.Verified = true;
                return;
            }

            target.State = syncFailure != null || result.ExitCode != 0 ? DeploymentState.Failed : DeploymentState.Unknown;
            target.Error = "The package was deployed, but " + (syncFailure ?? (result.ExitCode != 0 ? "the database synchronization failed: " + PacOutput.LastError(result.Lines) : "PAC CLI did not report the synchronization result."));
            target.SuggestedAction = "Run Sync only from UDE Manager before using the new code.";
            MarkRunning(context, StageState.Failed);
        }

        /// <summary>A concrete next step for known failures (Microsoft UDE FAQ). Public for tests.</summary>
        public static string Suggest(IEnumerable<string> lines, string error)
        {
            var text = string.Join("\n", lines ?? Enumerable.Empty<string>()) + "\n" + error;
            if (text.IndexOf("EnvironmentNotInReadyState", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "The environment is busy (another operation is running). Retry after a few minutes.";
            }

            if (text.IndexOf("prvCreatemsprov_fnopackage", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "Your account lacks the privilege to create F&O packages. It needs the System Administrator role in the environment.";
            }

            if (text.IndexOf("not linked to Finance and Operations", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "This Dataverse environment has no linked Finance and Operations. Choose a Unified Developer Environment.";
            }

            if (PacOutput.NeedsSignIn(lines))
            {
                return "Sign in to the environment again, then retry.";
            }

            if (text.IndexOf("already exists", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "The package contains a module twice. Rebuild the package with one version of each module.";
            }

            return "Open the log, fix the cause, then retry. Support needs the operation ID, this machine's name and the time.";
        }

        private static string CurrentStage(TargetContext context) => context.Target.Stages.FirstOrDefault(s => s.State == StageState.Running)?.Key;

        private static void MarkRunning(TargetContext context, StageState state)
        {
            foreach (var stage in context.Target.Stages.Where(s => s.State == StageState.Running))
            {
                context.Complete(stage.Key, state);
            }
        }

        private static void Fail(TargetContext context, string stage, string error, string suggestion)
        {
            context.Target.State = DeploymentState.Failed;
            context.Target.Error = error;
            context.Target.SuggestedAction = suggestion;
            context.WriteLog("FAILED: " + error);
            context.Complete(stage, StageState.Failed, error);
        }
    }
}
