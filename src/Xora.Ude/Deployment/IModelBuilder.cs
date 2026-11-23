using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Xora.Ude.Deployment
{
    public sealed class ModelBuildResult
    {
        public bool Succeeded { get; set; }

        /// <summary>Why the build did not succeed, in words the developer can act on.</summary>
        public string Problem { get; set; }

        /// <summary>Short outcome for the stage line, for example "2 projects built".</summary>
        public string Summary { get; set; }
    }

    /// <summary>
    /// Builds an installed model before it is packaged. The Visual Studio side uses Microsoft's model build
    /// (<see cref="Packaging.MetadataModelBuilder"/>, no project needed) and falls back to building the model's projects
    /// through DTE; the engine only orchestrates it.
    /// </summary>
    public interface IModelBuilder
    {
        Task<ModelBuildResult> BuildAsync(DeploymentRequest request, Action<string> log, CancellationToken cancellationToken);
    }
}
