using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using Xora.Environment;
using Xora.Metadata;
using Xora.Navigation;
using Xora.Ude;
using Xora.Ude.Auth;
using Xora.Ude.Bridge;
using Xora.Ude.Deployment;
using Xora.Ude.Pac;
using Xora.Ude.Workspace;
using Xora.Visualization;
using Payload = Xora.Ude.Bridge.UdePayload;
using Task = System.Threading.Tasks.Task;

namespace Xora.Vsix
{
    /// <summary>
    /// Xora UDE Manager: connects the UDE page (web/ude) with the UDE engine (Xora.Ude) and Visual Studio (solution
    /// projects, file picker, editor, clipboard, browser). Every network operation runs off the UI thread and only on
    /// an explicit request from the developer; nothing deploys in the background.
    /// </summary>
    internal sealed partial class UdeManagerController : IDisposable
    {
        private readonly XoraPackage package;
        private readonly UdeStore store;
        private readonly SecretStore secrets;
        private readonly PacCli pac;
        private readonly UdeAuthService auth;
        private readonly DeploymentOrchestrator orchestrator;
        private readonly HashSet<string> checking = new HashSet<string>();
        private readonly object postGate = new object();
        private GraphHostView view;
        private CancellationTokenSource signInCts;
        private string signingInId;
        private WorkspaceSnapshot workspace;
        private Task scanTask;
        private bool deploymentPostScheduled;
        private string pendingView;
        private bool staleChecked;
        private bool installingPac;
        private CancellationTokenSource disposeCts = new CancellationTokenSource();

        public UdeManagerController(XoraPackage package)
        {
            this.package = package;
            store = new UdeStore(UdeStore.DefaultFolder);
            secrets = new SecretStore(Path.Combine(store.Folder, "secrets"));
            pac = new PacCli(new ProcessRunner(), () => store.LoadSettings().PacPath, store.Folder);
            pac.Trace += line => XoraLog.Info("UDE pac: " + line);
            var tenants = new TenantDiscovery();
            auth = new UdeAuthService(pac, tenants);
            orchestrator = new DeploymentOrchestrator(store, pac, new IUdeDeploymentProvider[]
            {
                new PacDeploymentProvider(pac, tenants),
                new AzureDevOpsDeploymentProvider(secrets),
            });
            orchestrator.Builder = this;
            orchestrator.Changed += OnDeploymentChanged;

            try
            {
                var interrupted = store.MarkInterrupted(null);
                if (interrupted > 0)
                {
                    XoraLog.Warn("UDE Manager: " + interrupted + " deployment(s) were still running when Visual Studio closed; marked Unknown.");
                }
            }
            catch (IOException ex)
            {
                XoraLog.Warn("UDE Manager: history not readable: " + ex.Message);
            }
        }

        private static string ExtensionFolder => Path.GetDirectoryName(typeof(UdeManagerController).Assembly.Location);

        private static string UserDataFolder => Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "Xora", "WebView2");

        /// <summary>Opens the tool window; <paramref name="args"/> may name a view (workspace, deploy, activity).</summary>
        public async Task ShowAsync(string args)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var window = await package.ShowToolWindowAsync(typeof(UdeManagerToolWindow), 0, true, package.DisposalToken) as UdeManagerToolWindow;
            if (window == null)
            {
                throw new InvalidOperationException("Cannot create the UDE Manager window.");
            }

            var requested = (args ?? string.Empty).Trim().ToLowerInvariant();
            pendingView = requested == "deploy" || requested == "activity" || requested == "workspace" || requested == "models" ? requested : null;
            if (view == null)
            {
                view = window.View;
                view.RawMessageReceived += (s, json) => OnRawMessage(json);
                view.Diagnostic += (s, text) => XoraLog.Warn("UDE page: " + text);
#if DEBUG
                const bool devTools = true;
#else
                const bool devTools = false;
#endif
                await view.InitializeAsync(Path.Combine(ExtensionFolder, "web"), UserDataFolder, devTools);
                XoraLog.Info("UDE Manager opened");
            }
            else if (pendingView != null)
            {
                Post(new Dictionary<string, object> { ["type"] = "navigate", ["view"] = pendingView });
                pendingView = null;
            }
        }

        private void OnRawMessage(string json)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!UdeBridge.TryParse(json, out var message, out var error))
            {
                XoraLog.Warn("UDE page message rejected: " + error);
                return;
            }

            switch (message.Type)
            {
                case "ready":
                    PostState();
                    PostHistory();
                    if (orchestrator.Current != null)
                    {
                        PostDeployment(orchestrator.Current);
                    }

                    if (pendingView != null)
                    {
                        Post(new Dictionary<string, object> { ["type"] = "navigate", ["view"] = pendingView });
                        pendingView = null;
                    }

                    Run(() => ScanWorkspaceAsync(false));
                    if (!staleChecked)
                    {
                        staleChecked = true;
                        Run(ValidateStaleAsync);
                    }

                    break;
                case "refresh":
                    pac.ResetInstallation();
                    PostState();
                    PostHistory();
                    Run(() => ScanWorkspaceAsync(true));
                    break;
                case "rescan":
                    Run(() => ScanWorkspaceAsync(true));
                    break;
                case "validate":
                    Run(() => ValidateAsync(message.Id));
                    break;
                case "validateAll":
                    Run(ValidateAllAsync);
                    break;
                case "signIn":
                    Run(() => SignInAsync(message.Id, message.DeviceCode));
                    break;
                case "installPac":
                    Run(InstallPacAsync);
                    break;
                case "modelExport":
                    ExportModel(message.Model);
                    break;
                case "modelImportPick":
                    PickModelFile();
                    break;
                case "modelImport":
                    ImportModel(message.Replace, message.Text);
                    break;
                case "modelDelete":
                    DeleteModel(message.Model, message.Text);
                    break;
                case "modelReveal":
                    RevealModelFile();
                    break;
                case "cancelSignIn":
                    signInCts?.Cancel();
                    break;
                case "saveEnvironment":
                    SaveEnvironment(message.Environment, message.DeviceCode);
                    break;
                case "removeEnvironment":
                    Run(() => RemoveEnvironmentAsync(message.Id));
                    break;
                case "open":
                    OpenEnvironment(message.Id, message.Target);
                    break;
                case "openUrl":
                    OpenExternal(message.Url);
                    break;
                case "readiness":
                    Run(() => ReadinessAsync(message.Draft, message.RequestId));
                    break;
                case "deploy":
                    Deploy(message.Draft, message.ConfirmedTenants);
                    break;
                case "cancelDeploy":
                    orchestrator.Cancel();
                    Toast("info", "Canceling…", "Xora stops waiting. An operation already submitted to the environment may still complete there.");
                    break;
                case "retry":
                    Run(() => RetryAsync(message.Id));
                    break;
                case "pickPackage":
                    PickPackage(message.RequestId);
                    break;
                case "openLog":
                    OpenLog(message.Id, message.EnvironmentId);
                    break;
                case "selectModel":
                    PostPreference(message.Model);
                    break;
                case "saveSettings":
                    SaveSettings(message.Settings);
                    break;
                case "copy":
                    if (!string.IsNullOrEmpty(message.Text))
                    {
                        try
                        {
                            System.Windows.Clipboard.SetText(message.Text);
                        }
                        catch (System.Runtime.InteropServices.COMException)
                        {
                            Toast("warn", "Clipboard busy", "Another application is using the clipboard. Try again.");
                        }
                    }

                    break;
                case "log":
                    XoraLog.Info("UDE page: " + message.Text);
                    break;
            }
        }

        // ---------------------------------------------------------------- environments

        private void SaveEnvironment(EnvironmentForm form, bool deviceCode)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!UdeValidation.TryNormalizeEnvironmentUrl(form.Url, out var url, out var error))
            {
                PostFormError(error);
                return;
            }

            var all = store.LoadEnvironments();
            var duplicate = all.FirstOrDefault(e => string.Equals(e.Url, url, StringComparison.OrdinalIgnoreCase) && e.Id != form.Id);
            if (duplicate != null)
            {
                PostFormError("This environment is already registered as “" + duplicate.DisplayName + "”.");
                return;
            }

            if (form.Method == DeploymentMethods.AzureDevOps && string.IsNullOrEmpty(form.PipelineTarget))
            {
                PostFormError("Pipeline environments need the value the pipeline's target parameter receives.");
                return;
            }

            var existing = form.Id == null ? null : all.FirstOrDefault(e => e.Id == form.Id);
            if (form.Id != null && existing == null)
            {
                PostFormError("This environment was removed meanwhile.");
                return;
            }

            var env = existing?.Clone() ?? new UdeEnvironment { Id = UdeValidation.NewId() };
            var urlChanged = existing != null && !string.Equals(existing.Url, url, StringComparison.OrdinalIgnoreCase);
            env.Url = url;
            env.DisplayName = string.IsNullOrEmpty(form.Name) ? new Uri(url).Host.Split('.')[0] : form.Name;
            env.Group = form.Group;
            env.TenantLabel = form.TenantLabel;
            env.AccountHint = form.AccountHint;
            env.DeploymentMethod = form.Method;
            env.PipelineTarget = string.IsNullOrEmpty(form.PipelineTarget) ? null : form.PipelineTarget;
            env.ProfileName = env.ProfileName ?? UdeValidation.ProfileNameFor(env.Id);

            if (urlChanged)
            {
                // Another URL is another environment: forget everything that was verified for the old one.
                env.TenantId = env.EnvironmentId = env.OrganizationId = env.Account = env.ErpUrl = env.ErpVersion = env.FriendlyName = null;
                env.Status = ConnectionStatus.NotChecked;
                env.StatusMessage = "URL changed; sign in again.";
                env.LastValidatedUtc = null;
                var oldProfile = existing.ProfileName;
                Run(() => auth.RemoveProfileAsync(oldProfile, disposeCts.Token));
            }

            store.Upsert(env);
            XoraLog.Info("UDE environment saved: " + env.DisplayName + " " + env.Url);
            Post(new Dictionary<string, object> { ["type"] = "environmentSaved", ["id"] = env.Id, ["isNew"] = existing == null });
            PostState();

            if (env.DeploymentMethod == DeploymentMethods.PacCli && (existing == null || urlChanged))
            {
                Run(() => SignInAsync(env.Id, deviceCode));
            }
        }

        private async Task RemoveEnvironmentAsync(string id)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var env = store.LoadEnvironments().FirstOrDefault(e => e.Id == id);
            if (env == null)
            {
                return;
            }

            store.RemoveEnvironment(id);
            PostState();
            Toast("ok", env.DisplayName + " removed", "Its Xora sign-in profile is removed from PAC CLI. Deployment history is kept.");
            try
            {
                await auth.RemoveProfileAsync(env.ProfileName, disposeCts.Token);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                XoraLog.Warn("UDE: could not remove PAC CLI profile " + env.ProfileName + ": " + ex.Message);
            }
        }

        private async Task SignInAsync(string id, bool deviceCode)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var env = store.LoadEnvironments().FirstOrDefault(e => e.Id == id);
            if (env == null)
            {
                return;
            }

            if (!pac.Installation.Found)
            {
                PostSignIn(id, "failed", pac.Installation.Problem);
                return;
            }

            signInCts?.Cancel();
            signInCts = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token);
            var token = signInCts.Token;
            signingInId = id;
            if (string.IsNullOrEmpty(env.ProfileName))
            {
                env = store.UpdateEnvironment(id, e => e.ProfileName = UdeValidation.ProfileNameFor(e.Id));
            }

            PostSignIn(id, "waiting", deviceCode
                ? "Requesting a sign-in code…"
                : "Complete the Microsoft sign-in in the window that opens. Choose the account for this environment, not necessarily your Visual Studio account.");
            try
            {
                await Task.Run(() => auth.SignInAsync(env, deviceCode, (code, url) =>
                {
                    _ = package.JoinableTaskFactory.RunAsync(async () =>
                    {
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        Post(new Dictionary<string, object> { ["type"] = "signIn", ["id"] = id, ["state"] = "code", ["code"] = code, ["url"] = url });
                    });
                }, token), token);

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                PostSignIn(id, "validating", "Signed in. Checking the environment…");
                await ValidateAsync(id);
                var after = store.LoadEnvironments().FirstOrDefault(e => e.Id == id);
                PostSignIn(id, after?.Status == ConnectionStatus.Connected ? "done" : "failed", after?.StatusMessage);
            }
            catch (OperationCanceledException)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                PostSignIn(id, "canceled", "Sign-in canceled.");
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                XoraLog.Warn("UDE sign-in failed for " + env.DisplayName + ": " + ex.Message);
                store.UpdateEnvironment(id, e =>
                {
                    e.Status = ConnectionStatus.AuthenticationRequired;
                    e.StatusMessage = ex.Message;
                });
                PostSignIn(id, "failed", ex.Message);
                PostState();
            }
            finally
            {
                if (signingInId == id)
                {
                    signingInId = null;
                }
            }
        }

        /// <summary>
        /// Once per session: re-checks PAC CLI environments whose last check is older than the freshness window
        /// (read-only <c>pac env who</c>; it never opens a sign-in). Environments never signed in are left alone.
        /// </summary>
        private async Task ValidateStaleAsync()
        {
            var fresh = TimeSpan.FromHours(Math.Max(1, store.LoadSettings().ValidationFreshHours));
            var stale = store.LoadEnvironments()
                .Where(e => (e.DeploymentMethod ?? DeploymentMethods.PacCli) == DeploymentMethods.PacCli && !string.IsNullOrEmpty(e.Account))
                .Where(e => e.LastValidatedUtc == null || DateTime.UtcNow - e.LastValidatedUtc.Value > fresh)
                .ToList();
            if (stale.Count == 0 || !pac.Installation.Found)
            {
                return;
            }

            XoraLog.Info("UDE: re-checking " + stale.Count + " environment(s) last validated more than " + fresh.TotalHours + " h ago");
            foreach (var env in stale)
            {
                await ValidateAsync(env.Id);
            }
        }

        private async Task ValidateAllAsync()
        {
            foreach (var env in store.LoadEnvironments().Where(e => (e.DeploymentMethod ?? DeploymentMethods.PacCli) == DeploymentMethods.PacCli))
            {
                await ValidateAsync(env.Id);
            }
        }

        private async Task ValidateAsync(string id)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var env = store.LoadEnvironments().FirstOrDefault(e => e.Id == id);
            if (env == null || !checking.Add(id))
            {
                return;
            }

            try
            {
                if (!pac.Installation.Found && (env.DeploymentMethod ?? DeploymentMethods.PacCli) == DeploymentMethods.PacCli)
                {
                    store.UpdateEnvironment(id, e =>
                    {
                        e.Status = ConnectionStatus.Error;
                        e.StatusMessage = pac.Installation.Problem;
                    });
                    PostState();
                    return;
                }

                PostState();
                var result = await Task.Run(() => auth.ValidateAsync(env, disposeCts.Token));
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                string accountChanged = null;
                var updated = store.UpdateEnvironment(id, e =>
                {
                    e.Status = result.Status;
                    e.StatusMessage = result.Message;
                    if (result.Status == ConnectionStatus.Connected)
                    {
                        e.LastValidatedUtc = DateTime.UtcNow;
                    }

                    if (!result.TenantChanged && !string.IsNullOrEmpty(result.TenantId) && string.IsNullOrEmpty(e.TenantId))
                    {
                        e.TenantId = result.TenantId; // pinned at first successful discovery
                    }

                    var who = result.Who;
                    if (who != null)
                    {
                        if (!string.IsNullOrEmpty(e.Account) && !string.IsNullOrEmpty(who.Account) && !string.Equals(e.Account, who.Account, StringComparison.OrdinalIgnoreCase))
                        {
                            accountChanged = e.Account;
                        }

                        e.Account = who.Account ?? e.Account;
                        e.EnvironmentId = UdeValidation.IsGuid(who.EnvironmentId) ? who.EnvironmentId : e.EnvironmentId;
                        e.OrganizationId = UdeValidation.IsGuid(who.OrgId) ? who.OrgId : e.OrganizationId;
                        e.FriendlyName = who.FriendlyName ?? e.FriendlyName;
                        e.ErpUrl = BridgeSafeUrl(who.ErpUrl) ?? e.ErpUrl;
                        e.ErpVersion = who.ErpVersion ?? e.ErpVersion;
                    }
                });

                if (accountChanged != null && updated != null)
                {
                    Toast("warn", updated.DisplayName + " now uses " + updated.Account, "It was validated as " + accountChanged + " before. Deployments use the new account from now on.");
                }

                XoraLog.Info($"UDE validate {env.DisplayName}: {result.Status} {result.Message}");
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                store.UpdateEnvironment(id, e =>
                {
                    e.Status = ConnectionStatus.Error;
                    e.StatusMessage = ex.Message;
                });
                XoraLog.Error("UDE validate failed for " + env.DisplayName, ex);
            }
            finally
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                checking.Remove(id);
                PostState();
            }
        }

        private static string BridgeSafeUrl(string url) => UdeBridge.IsAllowedExternalUrl(url) ? url : null;

        private void OpenEnvironment(string id, string target)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var env = store.LoadEnvironments().FirstOrDefault(e => e.Id == id);
            if (env == null)
            {
                return;
            }

            string url;
            switch (target)
            {
                case "erp":
                    url = env.ErpUrl;
                    if (url == null)
                    {
                        Toast("warn", "No Finance and Operations URL yet", "Check the connection first; PAC CLI reports the linked F&O URL.");
                        return;
                    }

                    break;
                case "admin":
                    url = UdeValidation.IsGuid(env.EnvironmentId)
                        ? "https://admin.powerplatform.microsoft.com/environments/environment/" + env.EnvironmentId + "/hub"
                        : "https://admin.powerplatform.microsoft.com/environments";
                    break;
                default:
                    url = env.Url;
                    break;
            }

            store.UpdateEnvironment(id, e => e.LastUsedUtc = DateTime.UtcNow);
            OpenExternal(url);
        }

        private void OpenExternal(string url)
        {
            if (!UdeBridge.IsAllowedExternalUrl(url))
            {
                XoraLog.Warn("UDE: blocked opening " + url);
                return;
            }

            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
            {
                Toast("warn", "Could not open the browser", ex.Message);
            }
        }

        // ---------------------------------------------------------------- workspace and preferences

        private Task ScanWorkspaceAsync(bool force)
        {
            if (!force && (workspace != null || (scanTask != null && !scanTask.IsCompleted)))
            {
                if (workspace != null)
                {
                    PostWorkspace();
                }

                return Task.CompletedTask;
            }

            scanTask = ScanCoreAsync();
            return scanTask;
        }

        private async Task ScanCoreAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            Post(new Dictionary<string, object> { ["type"] = "workspace", ["scanning"] = true });
            var projects = SolutionProjectFiles(out var solutionFolder);
            var active = ProjectAccess.GetActiveD365Project();
            var overrides = package.Options.ToOverrides();
            try
            {
                workspace = await Task.Run(() =>
                {
                    var environment = EnvironmentDetector.Detect(overrides);
                    var catalog = environment.MetadataRoots.Count > 0 ? ModelCatalog.Load(environment.MetadataRoots) : null;
                    var snapshot = ModelDiscovery.Discover(projects, active.File, catalog, solutionFolder);
                    if (catalog == null)
                    {
                        snapshot.Notes.Add("No metadata folder found; models come from the open solution only.");
                    }

                    return snapshot;
                });
                XoraLog.Info($"UDE workspace: {workspace.Models.Count} models, active {workspace.ActiveModel ?? "-"}, {projects.Count} D365 projects");
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                XoraLog.Error("UDE workspace scan failed", ex);
                workspace = new WorkspaceSnapshot();
                workspace.Notes.Add("Model discovery failed: " + ex.Message);
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            PostWorkspace();
            PostPreference(workspace.ActiveModel ?? workspace.Models.FirstOrDefault(m => m.Projects.Count > 0)?.Name);
        }

        private static List<string> SolutionProjectFiles(out string solutionFolder)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var result = new List<string>();
            solutionFolder = null;
            if (!(Package.GetGlobalService(typeof(DTE)) is DTE dte) || dte.Solution == null || !dte.Solution.IsOpen)
            {
                return result;
            }

            try
            {
                solutionFolder = Path.GetDirectoryName(dte.Solution.FullName);
                foreach (Project project in dte.Solution.Projects)
                {
                    Collect(project, result, 0);
                }

                // D365 projects (.rnrproj) expose no name or path through Project automation (verified in VS 2026);
                // the solution's build contexts list them by their solution-relative unique name.
                foreach (var file in D365BuildContexts(dte).Keys)
                {
                    if (!result.Contains(file, StringComparer.OrdinalIgnoreCase))
                    {
                        result.Add(file);
                    }
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is InvalidOperationException || ex is ArgumentException)
            {
            }

            return result;
        }

        /// <summary>
        /// D365 project files of the open solution mapped to their unique names (what <c>SolutionBuild.BuildProject</c>
        /// takes), from the active configuration's solution contexts.
        /// </summary>
        private static Dictionary<string, string> D365BuildContexts(DTE dte)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var folder = Path.GetDirectoryName(dte.Solution.FullName);
            var contexts = dte.Solution.SolutionBuild?.ActiveConfiguration?.SolutionContexts;
            if (contexts == null || string.IsNullOrEmpty(folder))
            {
                return map;
            }

            foreach (SolutionContext context in contexts)
            {
                var unique = context.ProjectName;
                if (string.IsNullOrEmpty(unique) || !unique.EndsWith(".rnrproj", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var file = Path.GetFullPath(Path.IsPathRooted(unique) ? unique : Path.Combine(folder, unique));
                if (File.Exists(file))
                {
                    map[file] = unique;
                }
            }

            return map;
        }

        private static void Collect(Project project, List<string> result, int depth)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (project == null || depth > 6)
            {
                return;
            }

            try
            {
                var file = project.FullName;
                if (!string.IsNullOrEmpty(file) && D365ProjectFile.IsD365Project(file))
                {
                    result.Add(file);
                }

                if (project.ProjectItems != null)
                {
                    foreach (ProjectItem item in project.ProjectItems)
                    {
                        if (item.SubProject != null)
                        {
                            Collect(item.SubProject, result, depth + 1);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is NotImplementedException)
            {
            }
        }

        private string ScopeFor(string model)
        {
            var candidate = workspace?.Models.FirstOrDefault(m => string.Equals(m.Name, model, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(candidate?.ProjectFile))
            {
                return "project:" + Path.GetFullPath(candidate.ProjectFile).ToLowerInvariant();
            }

            return string.IsNullOrEmpty(model) ? null : "model:" + model.ToLowerInvariant();
        }

        private void PostPreference(string model)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var scope = ScopeFor(model);
            var preference = scope == null ? null : store.LoadPreference(scope);
            var environments = store.LoadEnvironments();
            Post(new Dictionary<string, object>
            {
                ["type"] = "preference",
                ["model"] = model,
                ["preference"] = preference == null ? null : Payload.Preference(preference, environments),
            });
        }

        // ---------------------------------------------------------------- deployment

        private async Task ReadinessAsync(DeploymentRequest draft, int requestId)
        {
            var environments = store.LoadEnvironments();
            var settings = store.LoadSettings();
            var model = workspace?.Models.FirstOrDefault(m => string.Equals(m.Name, draft.Model, StringComparison.OrdinalIgnoreCase));
            if (draft.DbSync == DbSyncMode.Module && !string.IsNullOrEmpty(model?.Package))
            {
                draft.Modules = new List<string> { model.Package };
            }

            draft.ProjectFiles = model?.ProjectFiles?.ToList() ?? new List<string>();
            var issues = await Task.Run(() => ReadinessService.Check(
                draft,
                environments,
                settings,
                env => orchestrator.Provider(env.DeploymentMethod)?.GetCapabilities(env, settings) ?? new ProviderCapabilities { Reason = "Unknown method" },
                model,
                DateTime.UtcNow));
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            Post(new Dictionary<string, object>
            {
                ["type"] = "readiness",
                ["requestId"] = requestId,
                ["issues"] = issues.Select(Payload.Issue).ToList(),
                ["blockers"] = issues.Count(i => i.Severity == ReadinessSeverity.Blocker),
                ["warnings"] = issues.Count(i => i.Severity == ReadinessSeverity.Warning),
            });
        }

        private void Deploy(DeploymentRequest draft, List<string> confirmedTenants)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var environments = store.LoadEnvironments();
            var targets = draft.TargetIds.Select(id => environments.FirstOrDefault(e => e.Id == id)).ToList();
            if (targets.Any(t => t == null))
            {
                Toast("error", "Not deployed", "A selected environment no longer exists.");
                return;
            }

            // The confirmation sheet lists every tenant; a deploy without that confirmation is refused here, not only in the page.
            var unconfirmed = targets.Where(t => !string.IsNullOrEmpty(t.TenantId) && !confirmedTenants.Contains(t.TenantId.ToLowerInvariant())).ToList();
            if (unconfirmed.Count > 0)
            {
                Toast("error", "Not deployed", "The target tenant was not confirmed: " + string.Join(", ", unconfirmed.Select(t => t.DisplayName)) + ".");
                return;
            }

            var model = workspace?.Models.FirstOrDefault(m => string.Equals(m.Name, draft.Model, StringComparison.OrdinalIgnoreCase));
            draft.SolutionRoot = model?.SolutionRoot;
            draft.Package = model?.Installed?.Package ?? model?.Package;
            draft.PackagesRoot = model?.Installed?.PackagesRoot;
            draft.ProjectFiles = model?.ProjectFiles?.ToList() ?? new List<string>();
            draft.ProjectFile = model?.ProjectFile;
            draft.SourceCommit = ModelDiscovery.ReadCommit(model?.SolutionRoot ?? model?.ProjectFile);
            if (draft.DbSync == DbSyncMode.Module)
            {
                draft.Modules = string.IsNullOrEmpty(model?.Package) ? new List<string>() : new List<string> { model.Package };
            }

            try
            {
                var record = orchestrator.Start(draft);
                XoraLog.Info($"UDE deployment {record.Id} started: {draft.Model} {draft.Mode} sync {draft.DbSync} → {string.Join(", ", targets.Select(t => t.DisplayName))}");
                store.SavePreference(new DeploymentPreference
                {
                    Scope = ScopeFor(draft.Model),
                    Model = draft.Model,
                    TargetIds = draft.TargetIds.ToList(),
                    Mode = draft.Mode,
                    DbSync = draft.DbSync,
                    Source = draft.Source,
                    PackagePath = draft.PackagePath,
                    IncrementalCompile = draft.IncrementalCompile,
                    BuildFirst = draft.BuildFirst,
                });
                foreach (var target in targets)
                {
                    store.UpdateEnvironment(target.Id, e =>
                    {
                        e.LastUsedUtc = DateTime.UtcNow;
                        e.PreferredModel = draft.Model ?? e.PreferredModel;
                    });
                }

                PostDeployment(record);
                PostState();
            }
            catch (DeploymentRejectedException ex)
            {
                Toast("error", "Not deployed", ex.Message);
            }
        }

        private async Task RetryAsync(string deploymentId)
        {
            var record = store.LoadHistory().FirstOrDefault(r => r.Id == deploymentId);
            if (record == null)
            {
                return;
            }

            // A retry is a new, explicitly confirmed deployment of the same choices to the targets that did not succeed.
            var targets = record.Targets.Where(t => !(t.State == DeploymentState.Succeeded && t.Verified)).Select(t => t.EnvironmentId).ToList();
            var packageStillSame = await Task.Run(() =>
                record.PackagePath != null && File.Exists(record.PackagePath) && record.PackageHash != null && UdeValidation.Sha256(record.PackagePath) == record.PackageHash);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            Post(new Dictionary<string, object>
            {
                ["type"] = "draft",
                ["draft"] = new Dictionary<string, object>
                {
                    ["model"] = record.Model,
                    ["mode"] = record.Mode.ToString(),
                    ["dbSync"] = record.DbSync.ToString(),
                    ["source"] = Payload.SourceName(record.Source),
                    ["packagePath"] = packageStillSame || record.Source == PackageSource.ExistingPackage ? record.PackagePath : null,
                    ["targets"] = targets,
                },
                ["note"] = record.Source == PackageSource.ExistingPackage && !packageStillSame && record.PackagePath != null
                    ? "The original package changed or is gone; check the package before deploying."
                    : "Retrying " + targets.Count + " environment(s) that did not succeed.",
            });
        }

        private void PickPackage(int requestId)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var last = store.LoadHistory().FirstOrDefault(r => r.PackagePath != null)?.PackagePath;
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Choose a deployable package",
                Filter = "Deployable package (*.zip)|*.zip|Unified package (TemplatePackage.dll)|TemplatePackage.dll",
                CheckFileExists = true,
                InitialDirectory = last != null && Directory.Exists(Path.GetDirectoryName(last)) ? Path.GetDirectoryName(last) : null,
            };
            if (dialog.ShowDialog() == true)
            {
                var info = new FileInfo(dialog.FileName);
                Post(new Dictionary<string, object>
                {
                    ["type"] = "packagePicked",
                    ["requestId"] = requestId,
                    ["path"] = info.FullName,
                    ["size"] = DeploymentOrchestrator.FormatBytes(info.Length),
                    ["modified"] = Payload.Iso(info.LastWriteTimeUtc),
                    ["problem"] = DeploymentOrchestrator.CheckPackage(info.FullName),
                });
            }
        }

        private void OpenLog(string deploymentId, string environmentId)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var record = orchestrator.Current?.Id == deploymentId ? orchestrator.Current : store.LoadHistory().FirstOrDefault(r => r.Id == deploymentId);
            var file = environmentId == null ? record?.LogFile : record?.Targets.FirstOrDefault(t => t.EnvironmentId == environmentId)?.LogFile;
            file = file ?? record?.Targets.FirstOrDefault()?.LogFile;
            if (file == null || !File.Exists(file) || !Path.GetFullPath(file).StartsWith(store.LogFolder, StringComparison.OrdinalIgnoreCase))
            {
                Toast("warn", "No log", "This deployment has no log file (yet).");
                return;
            }

            VsShellUtilities.OpenDocument(package, file);
        }

        private void SaveSettings(SettingsForm form)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var settings = store.LoadSettings();
            settings.PacPath = form.PacPath;
            settings.AdoOrganizationUrl = form.AdoOrganizationUrl;
            settings.AdoProject = form.AdoProject;
            settings.AdoPipelineId = form.AdoPipelineId;
            settings.AdoTargetParameter = string.IsNullOrEmpty(form.AdoTargetParameter) ? "environment" : form.AdoTargetParameter;
            settings.AdoBranch = form.AdoBranch;
            settings.ConfirmEveryDeployment = form.ConfirmEveryDeployment;
            store.SaveSettings(settings);
            if (form.ClearAdoToken)
            {
                secrets.Remove(AzureDevOpsDeploymentProvider.SecretName);
            }
            else if (!string.IsNullOrEmpty(form.AdoToken))
            {
                secrets.Set(AzureDevOpsDeploymentProvider.SecretName, form.AdoToken);
            }

            pac.ResetInstallation();
            PostState();
            Toast("ok", "Settings saved", null);
        }

        /// <summary>
        /// One-click install of Power Platform CLI as a per-user .NET tool (the user clicked Install). Not while a
        /// deployment or sign-in runs: they call pac.exe between steps, and the install may replace it.
        /// </summary>
        private async Task InstallPacAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (installingPac)
            {
                return;
            }

            if (orchestrator.IsRunning || signingInId != null)
            {
                PostState();
                Toast("warn", "Not now", "Install Power Platform CLI after the running deployment or sign-in has finished.");
                return;
            }

            installingPac = true;
            PostState();
            Post(new Dictionary<string, object> { ["type"] = "pacInstall", ["state"] = "running", ["line"] = "Starting…" });
            XoraLog.Info("UDE: installing Power Platform CLI (" + PacInstaller.PackageId + " from nuget.org, license accepted in UDE Manager)");
            PacInstallResult result;
            try
            {
                var installer = new PacInstaller();
                result = await Task.Run(() => pac.ExclusiveAsync(
                    "Installing Power Platform CLI",
                    () => installer.InstallAsync(
                        line =>
                        {
                            XoraLog.Info("UDE install: " + line);
                            _ = package.JoinableTaskFactory.RunAsync(async () =>
                            {
                                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                                Post(new Dictionary<string, object> { ["type"] = "pacInstall", ["state"] = "running", ["line"] = line });
                            });
                        },
                        disposeCts.Token),
                    disposeCts.Token));
            }
            finally
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                installingPac = false;
            }

            pac.ResetInstallation();
            var found = pac.Installation;
            if (result.Succeeded && !found.Found)
            {
                // A PAC CLI path in settings wins over automatic discovery; point out why the new install is not used.
                result.Succeeded = false;
                result.Problem = "Power Platform CLI was installed to " + result.PacPath + ", but UDE Manager settings point to another pac.exe: " + found.Problem + " Clear the path in settings.";
            }

            XoraLog.Info("UDE: Power Platform CLI install " + (result.Succeeded ? "succeeded: " + found.Path + " " + found.Version : "failed: " + result.Problem));
            Post(new Dictionary<string, object> { ["type"] = "pacInstall", ["state"] = result.Succeeded ? "done" : "failed", ["line"] = result.Succeeded ? null : result.Problem });
            PostState();
            if (result.Succeeded)
            {
                Toast("ok", "Power Platform CLI installed", "Version " + (found.Version ?? "?") + " (" + found.Path + "). You can sign in to your environments now.");
            }
            else
            {
                Toast("error", "Power Platform CLI was not installed", result.Problem);
            }
        }

        // ---------------------------------------------------------------- page updates

        private void OnDeploymentChanged(DeploymentRecord record)
        {
            lock (postGate)
            {
                if (deploymentPostScheduled && orchestrator.IsRunning)
                {
                    return;
                }

                deploymentPostScheduled = true;
            }

            _ = package.JoinableTaskFactory.RunAsync(async () =>
            {
                if (orchestrator.IsRunning)
                {
                    await Task.Delay(200);
                }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                lock (postGate)
                {
                    deploymentPostScheduled = false;
                }

                PostDeployment(orchestrator.Current ?? record);
                if (!orchestrator.IsRunning)
                {
                    PostHistory();
                    PostState();
                    var state = (orchestrator.Current ?? record).State;
                    Toast(
                        state == DeploymentState.Succeeded ? "ok" : state == DeploymentState.Unknown ? "warn" : "error",
                        state == DeploymentState.Succeeded ? "Deployment succeeded" : "Deployment " + state.ToString().ToLowerInvariant(),
                        state == DeploymentState.Succeeded ? "Every target reported success." : (orchestrator.Current ?? record).Error);
                }
            });
        }

        private void PostState()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var settings = store.LoadSettings();
            var environments = store.LoadEnvironments();
            var install = pac.Installation;
            Post(new Dictionary<string, object>
            {
                ["type"] = "state",
                ["environments"] = environments.Select(e => Payload.Environment(e, checking.Contains(e.Id), settings, orchestrator)).ToList(),
                ["pac"] = new Dictionary<string, object> { ["found"] = install.Found, ["path"] = install.Path, ["version"] = install.Version, ["source"] = install.Source, ["problem"] = install.Problem, ["windowsBuild"] = install.IsWindowsBuild, ["busy"] = pac.BusyWith },
                ["settings"] = Payload.Settings(settings, secrets.Has(AzureDevOpsDeploymentProvider.SecretName)),
                ["running"] = orchestrator.IsRunning,
                ["signingIn"] = signingInId,
                ["installingPac"] = installingPac,
            });
        }

        private void PostHistory()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            List<DeploymentRecord> history;
            try
            {
                history = store.LoadHistory();
            }
            catch (IOException)
            {
                history = new List<DeploymentRecord>();
            }

            Post(new Dictionary<string, object> { ["type"] = "history", ["records"] = history.Take(200).Select(Payload.Record).ToList() });
        }

        private void PostWorkspace()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Post(Payload.Workspace(workspace));
        }

        private void PostDeployment(DeploymentRecord record)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Post(new Dictionary<string, object> { ["type"] = "deployment", ["record"] = Payload.Record(record), ["running"] = orchestrator.IsRunning });
        }

        private void PostSignIn(string id, string state, string message)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Post(new Dictionary<string, object> { ["type"] = "signIn", ["id"] = id, ["state"] = state, ["message"] = message });
        }

        private void PostFormError(string message) => Post(new Dictionary<string, object> { ["type"] = "formError", ["message"] = message });

        private void Toast(string kind, string title, string detail)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Post(new Dictionary<string, object> { ["type"] = "toast", ["kind"] = kind, ["title"] = title, ["detail"] = detail });
        }

        private void Post(object payload)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            view?.PostJson(BridgeProtocol.Serialize(payload));
        }

        private void Run(Func<Task> work)
        {
            _ = package.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await work();
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    XoraLog.Error("UDE Manager action failed", ex);
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    Toast("error", "Something went wrong", ex.Message);
                }
            });
        }

        public void Dispose()
        {
            disposeCts.Cancel();
            signInCts?.Cancel();
            orchestrator.Cancel(); // stops waiting; a submitted server operation is recorded as Unknown, never success
            pac.Dispose();
        }
    }
}
