using System;
using System.Collections.Generic;

namespace Xora.Ude
{
    /// <summary>
    /// Connection status. Only <see cref="Connected"/> means a real operation (PAC CLI <c>env who</c> against the
    /// environment with its own profile) succeeded; a saved configuration alone is <see cref="NotChecked"/>.
    /// </summary>
    public enum ConnectionStatus
    {
        NotChecked,
        Checking,
        Connected,
        AuthenticationRequired,
        Error,
    }

    /// <summary>A registered Unified Developer Environment (a Dataverse environment with linked F&amp;O).</summary>
    public sealed class UdeEnvironment
    {
        /// <summary>Stable internal id (32 hex characters).</summary>
        public string Id { get; set; }

        public string DisplayName { get; set; }

        /// <summary>Dataverse environment URL, e.g. https://contoso-dev.crm.dynamics.com/ (normalized, trailing slash).</summary>
        public string Url { get; set; }

        /// <summary>Optional grouping: Personal, Internal, Customer, Testing (or empty).</summary>
        public string Group { get; set; }

        /// <summary>
        /// Entra tenant that owns the environment, discovered from the environment itself when it was registered and
        /// pinned: a later check that finds another tenant blocks deployment.
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>Optional friendly tenant label typed by the developer (never used for safety decisions).</summary>
        public string TenantLabel { get; set; }

        /// <summary>Power Platform environment id (from PAC CLI), when known.</summary>
        public string EnvironmentId { get; set; }

        /// <summary>Dataverse organization id (from PAC CLI), when known.</summary>
        public string OrganizationId { get; set; }

        public string FriendlyName { get; set; }

        /// <summary>The PAC CLI auth profile that belongs to this environment (created by Xora, <c>xora-…</c>).</summary>
        public string ProfileName { get; set; }

        /// <summary>The account the profile actually authenticated as (reported by PAC CLI), not a typed value.</summary>
        public string Account { get; set; }

        /// <summary>Account the developer intends to use (sign-in hint only).</summary>
        public string AccountHint { get; set; }

        /// <summary>Linked Finance and Operations URL and application version (reported by PAC CLI).</summary>
        public string ErpUrl { get; set; }

        public string ErpVersion { get; set; }

        /// <summary><c>pac</c> (PAC CLI package deploy) or <c>ado</c> (Azure DevOps pipeline).</summary>
        public string DeploymentMethod { get; set; } = DeploymentMethods.PacCli;

        public string PreferredModel { get; set; }

        /// <summary>Azure DevOps value for this environment's target parameter (pipeline method only).</summary>
        public string PipelineTarget { get; set; }

        public ConnectionStatus Status { get; set; } = ConnectionStatus.NotChecked;

        public string StatusMessage { get; set; }

        public DateTime? LastValidatedUtc { get; set; }

        public DateTime? LastDeploymentUtc { get; set; }

        public DateTime? LastUsedUtc { get; set; }

        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

        public UdeEnvironment Clone() => (UdeEnvironment)MemberwiseClone();
    }

    public static class DeploymentMethods
    {
        public const string PacCli = "pac";
        public const string AzureDevOps = "ado";
    }

    /// <summary>What is applied to the environment (PAC CLI <c>--build-type</c>).</summary>
    public enum DeploymentMode
    {
        /// <summary>Changed modules of the package only (<c>--build-type Incremental</c>).</summary>
        Incremental,

        /// <summary>The whole package (<c>--build-type Full</c>).</summary>
        Full,

        /// <summary>No package; database synchronization only (<c>pac package db-sync</c>).</summary>
        SyncOnly,
    }

    /// <summary>Database synchronization after deploy (PAC CLI <c>--db-sync</c>). Incremental needs an undocumented contract and is not offered.</summary>
    public enum DbSyncMode
    {
        None,
        Module,
        Full,
    }

    /// <summary>Where the deployed bits come from.</summary>
    public enum PackageSource
    {
        /// <summary>An existing deployable ZIP chosen by the developer (or produced earlier).</summary>
        ExistingPackage,

        /// <summary><c>pac package compile --package-type erp</c> in an X++ solution folder (<c>.erp/xpp.json</c>), then deploy its ZIP.</summary>
        CompileSolution,

        /// <summary>The compiled binaries of a model installed on this machine, packaged with Microsofts tools into a unified package.</summary>
        InstalledModel,
    }

    public enum DeploymentState
    {
        Pending,
        Running,
        Succeeded,
        Failed,
        Canceled,

        /// <summary>The CLI or pipeline lost contact; the server may still be applying it. Never shown as success.</summary>
        Unknown,

        /// <summary>Not started because an earlier target failed and stop-on-failure is on, or a check failed.</summary>
        Skipped,
    }

    public enum StageState
    {
        Pending,
        Running,
        Done,
        Failed,
        Skipped,
    }

    /// <summary>One stage as reported by real execution output (no invented percentages).</summary>
    public sealed class DeploymentStage
    {
        public string Key { get; set; }

        public string Title { get; set; }

        public StageState State { get; set; }

        public string Detail { get; set; }

        public DateTime? StartedUtc { get; set; }

        public DateTime? EndedUtc { get; set; }
    }

    /// <summary>The result for one environment of a deployment.</summary>
    public sealed class TargetResult
    {
        public string EnvironmentId { get; set; }

        public string EnvironmentName { get; set; }

        public string EnvironmentUrl { get; set; }

        public string TenantId { get; set; }

        /// <summary>Account that ran it (from the pre-flight identity check), when known.</summary>
        public string Account { get; set; }

        public DeploymentState State { get; set; }

        /// <summary>True only when the provider received an explicit success from the service.</summary>
        public bool Verified { get; set; }

        public string Error { get; set; }

        public string SuggestedAction { get; set; }

        /// <summary>Dataverse async operation id of the deploy (PAC CLI) or the pipeline run id.</summary>
        public string OperationId { get; set; }

        public string SyncOperationId { get; set; }

        public string RunUrl { get; set; }

        public string LogFile { get; set; }

        public DateTime? StartedUtc { get; set; }

        public DateTime? EndedUtc { get; set; }

        public List<DeploymentStage> Stages { get; set; } = new List<DeploymentStage>();
    }

    /// <summary>A deployment initiated from Xora (local history). External deployments are never recorded here.</summary>
    public sealed class DeploymentRecord
    {
        public string Id { get; set; }

        public string Model { get; set; }

        public List<string> Modules { get; set; } = new List<string>();

        public DeploymentMode Mode { get; set; }

        public DbSyncMode DbSync { get; set; }

        public PackageSource Source { get; set; }

        public string Method { get; set; }

        public string PackagePath { get; set; }

        /// <summary>SHA-256 of the package that was deployed (the same immutable file for every target).</summary>
        public string PackageHash { get; set; }

        public long PackageBytes { get; set; }

        public string SourceCommit { get; set; }

        public string ProjectFile { get; set; }

        public DateTime StartedUtc { get; set; }

        public DateTime? EndedUtc { get; set; }

        public DeploymentState State { get; set; }

        public string Error { get; set; }

        /// <summary>Log of the local steps that are not per target (compile).</summary>
        public string LogFile { get; set; }

        /// <summary>Process (Visual Studio) that runs it; another instance must not mark it interrupted.</summary>
        public int OwnerProcessId { get; set; }

        public List<DeploymentStage> Stages { get; set; } = new List<DeploymentStage>();

        public List<TargetResult> Targets { get; set; } = new List<TargetResult>();
    }

    /// <summary>What the developer asked for (validated before anything runs).</summary>
    public sealed class DeploymentRequest
    {
        public string Model { get; set; }

        public List<string> Modules { get; set; } = new List<string>();

        public PackageSource Source { get; set; }

        public string PackagePath { get; set; }

        /// <summary>Folder that holds <c>.erp/xpp.json</c> (compile only).</summary>
        public string SolutionRoot { get; set; }

        public bool IncrementalCompile { get; set; }

        /// <summary>Package (module) of the installed model (installed model only).</summary>
        public string Package { get; set; }

        /// <summary>Packages folder (PackagesLocalDirectory) that holds it (installed model only).</summary>
        public string PackagesRoot { get; set; }

        /// <summary>Build the model's projects in Visual Studio before packaging its installed build (installed model only).</summary>
        public bool BuildFirst { get; set; }

        /// <summary>The model's D365 projects in the open solution (built when <see cref="BuildFirst"/>).</summary>
        public List<string> ProjectFiles { get; set; } = new List<string>();

        public DeploymentMode Mode { get; set; }

        public DbSyncMode DbSync { get; set; }

        public List<string> TargetIds { get; set; } = new List<string>();

        public bool StopOnFirstFailure { get; set; } = true;

        public string ProjectFile { get; set; }

        public string SourceCommit { get; set; }

        /// <summary>Id of the record this retries (history link only).</summary>
        public string RetryOf { get; set; }
    }

    /// <summary>Per project (or per model) remembered choices. Never shared across projects.</summary>
    public sealed class DeploymentPreference
    {
        /// <summary>Normalized project file path, or <c>model:Name</c> when no project is open.</summary>
        public string Scope { get; set; }

        public string Model { get; set; }

        public List<string> TargetIds { get; set; } = new List<string>();

        public DeploymentMode Mode { get; set; } = DeploymentMode.Incremental;

        public DbSyncMode DbSync { get; set; } = DbSyncMode.None;

        public PackageSource Source { get; set; }

        public string PackagePath { get; set; }

        public bool IncrementalCompile { get; set; } = true;

        public bool BuildFirst { get; set; } = true;

        public DateTime UpdatedUtc { get; set; }
    }

    /// <summary>Global UDE Manager settings (no secrets; the Azure DevOps token is in <see cref="SecretStore"/>).</summary>
    public sealed class UdeSettings
    {
        /// <summary>Explicit pac.exe path; empty = auto-detect.</summary>
        public string PacPath { get; set; }

        public string AdoOrganizationUrl { get; set; }

        public string AdoProject { get; set; }

        public int? AdoPipelineId { get; set; }

        /// <summary>Name of the pipeline's runtime parameter that receives the environment's <see cref="UdeEnvironment.PipelineTarget"/>.</summary>
        public string AdoTargetParameter { get; set; } = "environment";

        public string AdoBranch { get; set; }

        /// <summary>Also ask for confirmation for a single Personal/Testing environment (multi-target and Customer always confirm).</summary>
        public bool ConfirmEveryDeployment { get; set; } = true;

        /// <summary>Hours a successful validation stays fresh for readiness.</summary>
        public int ValidationFreshHours { get; set; } = 12;
    }
}
