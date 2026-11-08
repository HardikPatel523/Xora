using System.Collections.Generic;

namespace Xora.Environment
{
    public enum EnvironmentKind
    {
        Unknown,

        /// <summary>Cloud-hosted / OneBox VM with a local AOS (DynamicsDevConfig.xml).</summary>
        Legacy,

        /// <summary>Unified Developer Experience (XPPConfig JSON). Detection implemented; not yet validated.</summary>
        UnifiedDeveloperExperience,
    }

    /// <summary>Result of environment discovery. Everything Xora needs to read metadata and cross-references.</summary>
    public sealed class DevelopmentEnvironment
    {
        public EnvironmentKind Kind { get; set; }

        public string ConfigurationName { get; set; }

        public string ConfigurationFile { get; set; }

        public string XRefServer { get; set; }

        public string XRefDatabase { get; set; }

        /// <summary>Folders that contain packages (PackagesLocalDirectory, custom metadata, ISV folders).</summary>
        public List<string> MetadataRoots { get; } = new List<string>();

        /// <summary>Diagnostic notes collected during discovery (shown in the Xora output pane).</summary>
        public List<string> Notes { get; } = new List<string>();

        public bool HasXRef => !string.IsNullOrWhiteSpace(XRefServer) && !string.IsNullOrWhiteSpace(XRefDatabase);

        public override string ToString() =>
            $"{Kind} '{ConfigurationName}' xref={XRefDatabase}@{XRefServer} roots={string.Join(";", MetadataRoots)}";
    }

    /// <summary>User overrides from Xora options. Empty values mean "auto-detect".</summary>
    public sealed class EnvironmentOverrides
    {
        public string XRefServer { get; set; }

        public string XRefDatabase { get; set; }

        public string MetadataRoots { get; set; }
    }
}
