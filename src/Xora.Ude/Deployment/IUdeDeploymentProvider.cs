using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Xora.Ude.Deployment
{
    /// <summary>What a provider can do for one environment, with the reason when it cannot.</summary>
    public sealed class ProviderCapabilities
    {
        public bool Available { get; set; }

        public string Reason { get; set; }

        public bool Incremental { get; set; }

        public bool Full { get; set; }

        public bool SyncOnly { get; set; }

        public bool ChoosesDbSync { get; set; }

        /// <summary>The provider deploys the local package file (false: the pipeline produces its own artifact).</summary>
        public bool UsesLocalPackage { get; set; }

        /// <summary>Unified (Package Deployer) packages can be deployed; <see cref="UnifiedReason"/> says why not.</summary>
        public bool UnifiedPackages { get; set; }

        public string UnifiedReason { get; set; }
    }

    /// <summary>Everything one target deployment needs. Progress is reported by mutating <see cref="Target"/> and calling <see cref="Changed"/>.</summary>
    public sealed class TargetContext
    {
        public DeploymentRecord Record { get; set; }

        public DeploymentRequest Request { get; set; }

        public UdeEnvironment Environment { get; set; }

        public TargetResult Target { get; set; }

        public UdeSettings Settings { get; set; }

        /// <summary>The immutable package (same file and hash for every target), null for sync only.</summary>
        public string PackagePath { get; set; }

        public string PackageHash { get; set; }

        public TextWriter Log { get; set; }

        public Action Changed { get; set; }

        public DeploymentStage Stage(string key) => Target.Stages.Find(s => s.Key == key);

        public void Begin(string key, string detail = null)
        {
            var stage = Stage(key);
            if (stage == null || stage.State == StageState.Running)
            {
                return;
            }

            stage.State = StageState.Running;
            stage.StartedUtc = DateTime.UtcNow;
            if (detail != null)
            {
                stage.Detail = detail;
            }

            Changed?.Invoke();
        }

        public void Complete(string key, StageState state, string detail = null)
        {
            var stage = Stage(key);
            if (stage == null)
            {
                return;
            }

            if (stage.StartedUtc == null && state != StageState.Skipped)
            {
                stage.StartedUtc = DateTime.UtcNow;
            }

            stage.State = state;
            stage.EndedUtc = DateTime.UtcNow;
            if (detail != null)
            {
                stage.Detail = detail;
            }

            Changed?.Invoke();
        }

        public void WriteLog(string line)
        {
            lock (Log)
            {
                Log.WriteLine(DateTime.Now.ToString("HH:mm:ss") + "  " + line);
                Log.Flush();
            }
        }
    }

    /// <summary>
    /// A way to apply a deployment to one environment. Implementations must report only what their mechanism
    /// actually reports: <see cref="TargetResult.Verified"/> is set only on an explicit success from the service.
    /// </summary>
    public interface IUdeDeploymentProvider
    {
        /// <summary><see cref="DeploymentMethods"/> value.</summary>
        string Method { get; }

        string DisplayName { get; }

        ProviderCapabilities GetCapabilities(UdeEnvironment environment, UdeSettings settings);

        /// <summary>The stages this provider will report for the request (shown pending before the run starts).</summary>
        IReadOnlyList<DeploymentStage> PlanStages(DeploymentRequest request);

        Task DeployAsync(TargetContext context, CancellationToken cancellationToken);
    }
}
