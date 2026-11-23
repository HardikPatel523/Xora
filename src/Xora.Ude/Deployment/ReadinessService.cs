using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xora.Ude.Workspace;

namespace Xora.Ude.Deployment
{
    public enum ReadinessSeverity
    {
        Info,
        Warning,
        Blocker,
    }

    public sealed class ReadinessIssue
    {
        public ReadinessSeverity Severity { get; set; }

        public string Title { get; set; }

        public string Detail { get; set; }

        /// <summary>Optional fix the page can offer: <c>validate</c>, <c>signin</c>, <c>settings</c>, <c>package</c>, <c>edit</c>.</summary>
        public string Action { get; set; }

        public string EnvironmentId { get; set; }
    }

    /// <summary>
    /// Pre-deployment checks. Each check is based on stored validation results, the local file system or installed
    /// metadata; what cannot be verified locally (for example package-to-environment version compatibility) is
    /// reported as information, not as a pass.
    /// </summary>
    public static class ReadinessService
    {
        /// <summary>A unified (Package Deployer) package is deployed through its TemplatePackage.dll.</summary>
        public static bool IsUnifiedPackage(string path) => string.Equals(Path.GetExtension(path ?? string.Empty), ".dll", StringComparison.OrdinalIgnoreCase);

        /// <summary>True when this request deploys a unified package (installed model, or a chosen TemplatePackage.dll).</summary>
        public static bool UsesUnifiedPackage(DeploymentRequest request) =>
            request.Source == PackageSource.InstalledModel || (request.Source == PackageSource.ExistingPackage && IsUnifiedPackage(request.PackagePath));

        public static List<ReadinessIssue> Check(
            DeploymentRequest request,
            IReadOnlyList<UdeEnvironment> environments,
            UdeSettings settings,
            Func<UdeEnvironment, ProviderCapabilities> capabilities,
            ModelCandidate model,
            DateTime nowUtc)
        {
            var issues = new List<ReadinessIssue>();
            void Add(ReadinessSeverity severity, string title, string detail = null, string action = null, string env = null) =>
                issues.Add(new ReadinessIssue { Severity = severity, Title = title, Detail = detail, Action = action, EnvironmentId = env });

            var targets = (request.TargetIds ?? new List<string>()).Select(id => environments.FirstOrDefault(e => e.Id == id)).Where(e => e != null).ToList();
            if (targets.Count == 0)
            {
                Add(ReadinessSeverity.Blocker, "Choose a target environment");
            }

            var methods = targets.Select(t => t.DeploymentMethod ?? DeploymentMethods.PacCli).Distinct().ToList();
            if (methods.Count > 1)
            {
                Add(ReadinessSeverity.Blocker, "Mixed deployment methods", "PAC CLI and Azure DevOps environments are selected together. Deploy them separately.");
            }

            var fresh = TimeSpan.FromHours(Math.Max(1, settings?.ValidationFreshHours ?? 12));
            foreach (var env in targets)
            {
                var caps = capabilities(env);
                if (!caps.Available)
                {
                    Add(ReadinessSeverity.Blocker, env.DisplayName + ": not deployable", caps.Reason, "settings", env.Id);
                    continue;
                }

                if (request.Mode == DeploymentMode.Incremental && !caps.Incremental)
                {
                    Add(ReadinessSeverity.Blocker, env.DisplayName + ": incremental not supported", "This environment deploys through an Azure DevOps pipeline, which defines what it builds and deploys. Choose Full.", null, env.Id);
                }

                if (request.Mode == DeploymentMode.SyncOnly && !caps.SyncOnly)
                {
                    Add(ReadinessSeverity.Blocker, env.DisplayName + ": database sync only is not available", "Pipeline environments synchronize as defined in the pipeline.", null, env.Id);
                }

                if ((env.DeploymentMethod ?? DeploymentMethods.PacCli) == DeploymentMethods.AzureDevOps)
                {
                    continue; // identity is the pipeline's service connection
                }

                switch (env.Status)
                {
                    case ConnectionStatus.AuthenticationRequired:
                        Add(ReadinessSeverity.Blocker, env.DisplayName + ": sign-in required", env.StatusMessage, "signin", env.Id);
                        break;
                    case ConnectionStatus.Error:
                        Add(ReadinessSeverity.Blocker, env.DisplayName + ": connection error", env.StatusMessage, "validate", env.Id);
                        break;
                    case ConnectionStatus.NotChecked:
                    case ConnectionStatus.Checking:
                        Add(ReadinessSeverity.Blocker, env.DisplayName + ": connection not checked", "Check the connection so Xora knows the account and tenant.", "validate", env.Id);
                        break;
                    case ConnectionStatus.Connected when env.LastValidatedUtc == null || nowUtc - env.LastValidatedUtc.Value > fresh:
                        Add(ReadinessSeverity.Warning, env.DisplayName + ": checked " + Age(env.LastValidatedUtc, nowUtc), "The identity and tenant are checked again when the deployment starts.", "validate", env.Id);
                        break;
                }

                if (string.IsNullOrEmpty(env.TenantId))
                {
                    Add(ReadinessSeverity.Warning, env.DisplayName + ": tenant not pinned", "Xora could not read the environment's tenant, so it cannot detect a tenant change.", "validate", env.Id);
                }

                if (env.Status == ConnectionStatus.Connected && string.IsNullOrEmpty(env.ErpUrl) && request.Mode != DeploymentMode.SyncOnly)
                {
                    Add(ReadinessSeverity.Warning, env.DisplayName + ": no linked Finance and Operations", "PAC CLI reported no ERP URL. X++ packages deploy only to environments with Finance and Operations.", null, env.Id);
                }
            }

            var tenants = targets.Where(t => !string.IsNullOrEmpty(t.TenantId)).Select(t => t.TenantId.ToLowerInvariant()).Distinct().ToList();
            if (tenants.Count > 1)
            {
                Add(ReadinessSeverity.Warning, "Targets span " + tenants.Count + " tenants", "You will be asked to confirm each tenant before anything is deployed.");
            }

            var versions = targets.Where(t => !string.IsNullOrEmpty(t.ErpVersion)).Select(t => t.ErpVersion).Distinct().ToList();
            if (versions.Count > 1)
            {
                Add(ReadinessSeverity.Warning, "Different application versions", "Targets run " + string.Join(", ", versions) + ". One package compiled against one version may not suit all of them.");
            }

            var usesLocalPackage = targets.Count > 0 && methods.Count == 1 && methods[0] == DeploymentMethods.PacCli;
            if (usesLocalPackage && request.Mode != DeploymentMode.SyncOnly)
            {
                if (UsesUnifiedPackage(request))
                {
                    var unsupported = targets.Select(capabilities).FirstOrDefault(c => c != null && c.Available && !c.UnifiedPackages);
                    if (unsupported != null)
                    {
                        Add(ReadinessSeverity.Blocker, "Needs the Windows build of Power Platform CLI", unsupported.UnifiedReason, "installpac");
                    }

                    if (request.Mode == DeploymentMode.Incremental)
                    {
                        Add(ReadinessSeverity.Blocker, "Choose Full", "A unified package is applied as a whole; incremental deployment applies only to packages from pac package compile.");
                    }
                }

                if (request.Source == PackageSource.ExistingPackage)
                {
                    if (string.IsNullOrEmpty(request.PackagePath))
                    {
                        Add(ReadinessSeverity.Blocker, "Choose a deployable package", "A .zip produced by 'pac package compile --package-type erp' or the 'Create Deployable Package' pipeline task (Power Platform unified package).", "package");
                    }
                    else
                    {
                        var problem = File.Exists(request.PackagePath) ? null : "The file does not exist: " + request.PackagePath;
                        if (problem == null && IsUnifiedPackage(request.PackagePath))
                        {
                            problem = Packaging.InstalledModelPackager.CheckUnifiedPackage(request.PackagePath);
                        }
                        else if (problem == null && !string.Equals(Path.GetExtension(request.PackagePath), ".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            problem = "The package must be a .zip file, or the TemplatePackage.dll of a unified package.";
                        }

                        if (problem != null)
                        {
                            Add(ReadinessSeverity.Blocker, "Package not usable", problem, "package");
                        }
                        else
                        {
                            var age = nowUtc - File.GetLastWriteTimeUtc(request.PackagePath);
                            if (age > TimeSpan.FromDays(1))
                            {
                                Add(ReadinessSeverity.Info, "Package is " + Age(File.GetLastWriteTimeUtc(request.PackagePath), nowUtc).Replace(" ago", string.Empty) + " old", "It will not contain changes made since. Rebuild it if needed.");
                            }

                            Add(ReadinessSeverity.Info, "Version compatibility is not verifiable locally", "Make sure the package was compiled against the target's application version (shown on its card).");
                        }
                    }
                }
                else if (request.Source == PackageSource.InstalledModel)
                {
                    var installed = model?.Installed;
                    if (installed == null)
                    {
                        Add(ReadinessSeverity.Blocker, "Model not installed on this machine", "Choose a model from the installed packages, or another package source.", "package");
                    }
                    else if (!installed.CanPackage)
                    {
                        Add(ReadinessSeverity.Blocker, "Cannot package " + installed.Package, installed.Problem, "package");
                    }
                    else
                    {
                        if (installed.CanBuild || (request.ProjectFiles != null && request.ProjectFiles.Count > 0))
                        {
                            Add(ReadinessSeverity.Info, "Builds " + installed.Package + " first", installed.CanBuild
                                ? "Microsoft's model build (X++ compiler, labels, reports, best practices) runs on the current metadata; nothing is packaged or deployed unless it succeeds."
                                : "Visual Studio builds " + string.Join(", ", request.ProjectFiles.Select(Path.GetFileNameWithoutExtension)) + "; nothing is packaged or deployed unless it succeeds.");
                        }
                        else if (installed.Stale)
                        {
                            Add(ReadinessSeverity.Warning, "Changed since the last build", installed.Package + " was changed " + Age(installed.ChangedUtc.Value, nowUtc) + " but last built " + Age(installed.BuiltUtc.Value, nowUtc) + ". Build the model in Visual Studio first, or the deployment will not contain those changes.");
                        }
                        else
                        {
                            Add(ReadinessSeverity.Warning, "Not built first", "Microsoft's model build is not on this machine and no project of " + installed.Package + " is in the open solution, so its last build is packaged.");
                            Add(ReadinessSeverity.Info, "Deploys the build from " + Age(installed.BuiltUtc.Value, nowUtc), "Xora packages the compiled binaries of " + installed.Package + " from " + installed.PackagesRoot + " with Microsofts packaging tools; it does not compile.");
                        }

                        Add(ReadinessSeverity.Info, "Version compatibility is not verifiable locally", "The binaries were built against this machines application version. Make sure the target (version on its card) is the same or newer.");
                    }
                }
                else
                {
                    if (model == null || string.IsNullOrEmpty(model.SolutionRoot))
                    {
                        Add(ReadinessSeverity.Blocker, "No X++ solution folder for this model", "'pac package compile' needs a folder with .erp/xpp.json that lists the model ('pac package init --package-type erp'). Classic Visual Studio projects: build and deploy them with Visual Studio's Dynamics 365 › Deploy, or deploy a package.");
                    }
                }
            }

            if (model != null)
            {
                if (model.MissingDependencies.Count > 0)
                {
                    Add(ReadinessSeverity.Warning, "Missing references on this machine", model.Name + " references " + string.Join(", ", model.MissingDependencies) + ", which are not installed locally. They must exist on the target.");
                }

                if (model.CustomDependencies.Count > 0)
                {
                    Add(ReadinessSeverity.Info, "Depends on custom packages", string.Join(", ", model.CustomDependencies) + " must already be deployed on the target (or be in this package), in dependency order.");
                }
            }

            if (request.DbSync == DbSyncMode.Module && (request.Modules == null || request.Modules.Count == 0))
            {
                Add(ReadinessSeverity.Blocker, "No module to synchronize", "Model synchronization needs the model's package name. Choose Full synchronization or a model from the installed metadata.");
            }

            return issues
                .OrderByDescending(i => i.Severity)
                .ToList();
        }

        public static string Age(DateTime? utc, DateTime nowUtc)
        {
            if (utc == null)
            {
                return "never";
            }

            var span = nowUtc - utc.Value;
            if (span.TotalMinutes < 1)
            {
                return "just now";
            }

            if (span.TotalHours < 1)
            {
                return (int)span.TotalMinutes + " min ago";
            }

            if (span.TotalDays < 1)
            {
                return (int)span.TotalHours + " h ago";
            }

            return (int)span.TotalDays + " d ago";
        }
    }
}
