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
    /// Builds a model's projects before its installed build is packaged. Implemented by the Visual Studio side with the
    /// public DTE build API (the same build as Build in Solution Explorer); the engine only orchestrates it.
    /// </summary>
    public interface IModelBuilder
    {
        Task<ModelBuildResult> BuildAsync(string model, IReadOnlyList<string> projectFiles, Action<string> log, CancellationToken cancellationToken);
    }
}
