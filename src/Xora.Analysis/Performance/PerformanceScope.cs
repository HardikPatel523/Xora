using System;
using System.Linq;
using Xora.Metadata;

namespace Xora.Analysis.Performance
{
    /// <summary>The model a scan will cover and where that choice came from.</summary>
    public sealed class ScopeResolution
    {
        public string Package { get; set; }

        public string Model { get; set; }

        /// <summary><c>explicit</c> (chosen by the developer) or <c>active project</c>; null when unresolved.</summary>
        public string Source { get; set; }

        public bool ProjectOnly { get; set; }

        /// <summary>Why no model (or the project-only scope) could be used; the developer must choose a model.</summary>
        public string Problem { get; set; }

        public bool Resolved => Package != null && Model != null && Problem == null;
    }

    /// <summary>
    /// Chooses the scan scope: an explicitly selected model wins; otherwise the model named by the active D365 project
    /// (<c>&lt;Model&gt;</c> in its .rnrproj), when that model is installed exactly once. Project-only scope needs an active
    /// project whose model is the selected model.
    /// </summary>
    public static class PerformanceScope
    {
        public static ScopeResolution Resolve(ModelCatalog catalog, D365ProjectFile activeProject, string explicitPackage, string explicitModel, bool projectOnly)
        {
            var result = new ScopeResolution { ProjectOnly = projectOnly };
            if (!string.IsNullOrEmpty(explicitModel))
            {
                var candidates = catalog.FindModels(explicitModel)
                    .Where(m => string.IsNullOrEmpty(explicitPackage) || string.Equals(m.Package, explicitPackage, StringComparison.OrdinalIgnoreCase)).ToList();
                if (candidates.Count == 0)
                {
                    result.Problem = $"Model {explicitModel}{(string.IsNullOrEmpty(explicitPackage) ? string.Empty : " in package " + explicitPackage)} is not installed under the metadata folders.";
                    return result;
                }

                if (candidates.Count > 1)
                {
                    result.Problem = $"Model {explicitModel} exists in several packages ({string.Join(", ", candidates.Select(c => c.Package))}); choose the package too.";
                    return result;
                }

                result.Package = candidates[0].Package;
                result.Model = candidates[0].Name;
                result.Source = "explicit";
            }
            else if (activeProject == null)
            {
                result.Problem = "No active Dynamics 365 project (.rnrproj) was found. Select a model to scan.";
                return result;
            }
            else if (string.IsNullOrEmpty(activeProject.Model))
            {
                result.Problem = $"Project {activeProject.ProjectName} does not name a model. Select a model to scan.";
                return result;
            }
            else
            {
                var candidates = catalog.FindModels(activeProject.Model);
                if (candidates.Count == 0)
                {
                    result.Problem = $"Project {activeProject.ProjectName} belongs to model {activeProject.Model}, which is not installed under the metadata folders. Select a model to scan.";
                    return result;
                }

                if (candidates.Count > 1)
                {
                    result.Problem = $"Project {activeProject.ProjectName} belongs to model {activeProject.Model}, which exists in several packages ({string.Join(", ", candidates.Select(c => c.Package))}). Select the model to scan.";
                    return result;
                }

                result.Package = candidates[0].Package;
                result.Model = candidates[0].Name;
                result.Source = "active project";
            }

            if (projectOnly)
            {
                if (activeProject == null)
                {
                    result.Problem = "Project-only scope needs an active Dynamics 365 project.";
                }
                else if (!string.Equals(activeProject.Model, result.Model, StringComparison.OrdinalIgnoreCase))
                {
                    result.Problem = $"Project {activeProject.ProjectName} belongs to model {activeProject.Model ?? "(none)"}, not {result.Model}; project-only scope applies to the project's own model.";
                }
            }

            return result;
        }

        /// <summary>The scan request for a resolved scope.</summary>
        public static PerformanceScanRequest ToRequest(ScopeResolution scope, D365ProjectFile activeProject) => new PerformanceScanRequest
        {
            Package = scope.Package,
            Model = scope.Model,
            ProjectOnly = scope.ProjectOnly,
            ProjectName = scope.ProjectOnly ? activeProject?.ProjectName : null,
            ProjectElements = scope.ProjectOnly && activeProject != null ? activeProject.Elements : new System.Collections.Generic.List<ProjectElement>(),
        };
    }
}
