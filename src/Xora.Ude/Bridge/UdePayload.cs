using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Xora.Ude.Deployment;
using Xora.Ude.Workspace;

namespace Xora.Ude.Bridge
{
    /// <summary>
    /// The JSON shapes the UDE Manager page reads (VS → page). Secrets never appear here: the Azure DevOps token is
    /// reported only as present or not, and PAC CLI tokens are never in Xora's hands.
    /// </summary>
    public static class UdePayload
    {
        public static string SourceName(PackageSource source) =>
            source == PackageSource.CompileSolution ? "compile" : source == PackageSource.InstalledModel ? "installed" : "package";

        public static string Iso(DateTime? utc) => utc?.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);

        public static Dictionary<string, object> Environment(UdeEnvironment e, bool checking, UdeSettings settings, DeploymentOrchestrator orchestrator)
        {
            var provider = orchestrator?.Provider(e.DeploymentMethod);
            var capabilities = provider?.GetCapabilities(e, settings);
            return new Dictionary<string, object>
            {
                ["id"] = e.Id,
                ["name"] = e.DisplayName,
                ["url"] = e.Url,
                ["host"] = SafeHost(e.Url),
                ["group"] = e.Group ?? string.Empty,
                ["tenantId"] = e.TenantId,
                ["tenantLabel"] = e.TenantLabel,
                ["environmentId"] = e.EnvironmentId,
                ["organizationId"] = e.OrganizationId,
                ["friendlyName"] = e.FriendlyName,
                ["profile"] = e.ProfileName,
                ["account"] = e.Account,
                ["accountHint"] = e.AccountHint,
                ["erpUrl"] = e.ErpUrl,
                ["erpVersion"] = e.ErpVersion,
                ["method"] = e.DeploymentMethod ?? DeploymentMethods.PacCli,
                ["pipelineTarget"] = e.PipelineTarget,
                ["preferredModel"] = e.PreferredModel,
                ["status"] = checking ? "Checking" : e.Status.ToString(),
                ["statusMessage"] = e.StatusMessage,
                ["lastValidated"] = Iso(e.LastValidatedUtc),
                ["lastDeployment"] = Iso(e.LastDeploymentUtc),
                ["lastUsed"] = Iso(e.LastUsedUtc),
                ["created"] = Iso(e.CreatedUtc),
                ["capabilities"] = capabilities == null ? null : new Dictionary<string, object>
                {
                    ["available"] = capabilities.Available,
                    ["reason"] = capabilities.Reason,
                    ["incremental"] = capabilities.Incremental,
                    ["full"] = capabilities.Full,
                    ["syncOnly"] = capabilities.SyncOnly,
                    ["dbSync"] = capabilities.ChoosesDbSync,
                    ["localPackage"] = capabilities.UsesLocalPackage,
                },
            };
        }

        public static Dictionary<string, object> Settings(UdeSettings s, bool hasAdoToken) => new Dictionary<string, object>
        {
            ["pacPath"] = s.PacPath ?? string.Empty,
            ["adoOrganizationUrl"] = s.AdoOrganizationUrl ?? string.Empty,
            ["adoProject"] = s.AdoProject ?? string.Empty,
            ["adoPipelineId"] = s.AdoPipelineId,
            ["adoTargetParameter"] = s.AdoTargetParameter ?? "environment",
            ["adoBranch"] = s.AdoBranch ?? string.Empty,
            ["hasAdoToken"] = hasAdoToken,
            ["adoProblem"] = AzureDevOpsDeploymentProvider.CheckSettings(s, hasAdoToken),
            ["confirmEveryDeployment"] = s.ConfirmEveryDeployment,
        };

        public static Dictionary<string, object> Preference(DeploymentPreference p, IReadOnlyList<UdeEnvironment> environments) => new Dictionary<string, object>
        {
            ["model"] = p.Model,
            ["targets"] = p.TargetIds.Where(id => environments.Any(e => e.Id == id)).ToList(),
            ["mode"] = p.Mode.ToString(),
            ["dbSync"] = p.DbSync.ToString(),
            ["source"] = SourceName(p.Source),
            ["packagePath"] = p.PackagePath,
            ["incrementalCompile"] = p.IncrementalCompile,

            ["updated"] = Iso(p.UpdatedUtc),
        };

        public static Dictionary<string, object> Issue(ReadinessIssue i) => new Dictionary<string, object>
        {
            ["severity"] = i.Severity.ToString().ToLowerInvariant(),
            ["title"] = i.Title,
            ["detail"] = i.Detail,
            ["action"] = i.Action,
            ["environmentId"] = i.EnvironmentId,
        };

        public static Dictionary<string, object> Workspace(WorkspaceSnapshot w) => new Dictionary<string, object>
        {
            ["type"] = "workspace",
            ["scanning"] = false,
            ["activeModel"] = w?.ActiveModel,
            ["commit"] = w?.SourceCommit,
            ["notes"] = w?.Notes ?? new List<string>(),
            ["scanned"] = Iso(w?.ScannedUtc),
            ["models"] = (w?.Models ?? new List<ModelCandidate>()).Select(m => new Dictionary<string, object>
            {
                ["name"] = m.Name,
                ["displayName"] = m.DisplayName,
                ["package"] = m.Package,
                ["publisher"] = m.Publisher,
                ["projects"] = m.Projects,
                ["inSolution"] = m.Projects.Count > 0,
                ["solutionRoot"] = m.SolutionRoot,
                ["canCompile"] = m.SolutionRoot != null,
                ["customDependencies"] = m.CustomDependencies,
                ["missingDependencies"] = m.MissingDependencies,
                ["packages"] = m.Packages,
                ["installed"] = m.Installed == null ? null : new Dictionary<string, object>
                {
                    ["canPackage"] = m.Installed.CanPackage,
                    ["canBuild"] = m.Installed.CanBuild,
                    ["problem"] = m.Installed.Problem,
                    ["built"] = Iso(m.Installed.BuiltUtc),
                    ["changed"] = Iso(m.Installed.ChangedUtc),
                    ["stale"] = m.Installed.Stale,
                    ["root"] = m.Installed.PackagesRoot,
                },
            }).ToList(),
        };

        public static Dictionary<string, object> Record(DeploymentRecord r) => new Dictionary<string, object>
        {
            ["id"] = r.Id,
            ["model"] = r.Model,
            ["mode"] = r.Mode.ToString(),
            ["dbSync"] = r.DbSync.ToString(),
            ["source"] = SourceName(r.Source),
            ["method"] = r.Method,
            ["packagePath"] = r.PackagePath,
            ["packageHash"] = r.PackageHash,
            ["packageSize"] = r.PackageBytes > 0 ? DeploymentOrchestrator.FormatBytes(r.PackageBytes) : null,
            ["commit"] = r.SourceCommit,
            ["started"] = Iso(r.StartedUtc),
            ["ended"] = Iso(r.EndedUtc),
            ["state"] = r.State.ToString(),
            ["error"] = r.Error,
            ["hasLog"] = r.LogFile != null,
            ["stages"] = r.Stages.Select(Stage).ToList(),
            ["targets"] = r.Targets.Select(t => new Dictionary<string, object>
            {
                ["environmentId"] = t.EnvironmentId,
                ["name"] = t.EnvironmentName,
                ["url"] = t.EnvironmentUrl,
                ["tenantId"] = t.TenantId,
                ["account"] = t.Account,
                ["state"] = t.State.ToString(),
                ["verified"] = t.Verified,
                ["error"] = t.Error,
                ["suggestion"] = t.SuggestedAction,
                ["operationId"] = t.OperationId,
                ["syncOperationId"] = t.SyncOperationId,
                ["runUrl"] = t.RunUrl,
                ["started"] = Iso(t.StartedUtc),
                ["ended"] = Iso(t.EndedUtc),
                ["stages"] = t.Stages.Select(Stage).ToList(),
            }).ToList(),
        };

        private static Dictionary<string, object> Stage(DeploymentStage s) => new Dictionary<string, object>
        {
            ["key"] = s.Key,
            ["title"] = s.Title,
            ["state"] = s.State.ToString(),
            ["detail"] = s.Detail,
            ["started"] = Iso(s.StartedUtc),
            ["ended"] = Iso(s.EndedUtc),
        };

        private static string SafeHost(string url) => Uri.TryCreate(url ?? string.Empty, UriKind.Absolute, out var uri) ? uri.Host : url;
    }
}
