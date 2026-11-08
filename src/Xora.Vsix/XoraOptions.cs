using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Shell;
using Xora.Analysis;
using Xora.Environment;

namespace Xora.Vsix
{
    /// <summary>Tools › Options › Xora › Method Map.</summary>
    [Guid("ee376492-062f-4527-9dd9-a85247d147d0")]
    public sealed class XoraOptions : DialogPage
    {
        [Category("Method Map")]
        [DisplayName("Depth")]
        [Description("Levels of callers and calls loaded when a map opens (1–4). Default 2.")]
        [DefaultValue(MethodMapOptions.DefaultDepth)]
        public int Depth { get; set; } = MethodMapOptions.DefaultDepth;

        [Category("Method Map")]
        [DisplayName("References per node")]
        [Description("Callers or calls shown per node before a “+N more” node (3–200). Deeper levels show a quarter. Default 20.")]
        [DefaultValue(20)]
        public int MaxChildrenPerNode { get; set; } = 20;

        [Category("Method Map")]
        [DisplayName("Maximum nodes")]
        [Description("Upper bound for nodes loaded when a map opens (20–2000). Default 250.")]
        [DefaultValue(250)]
        public int MaxNodes { get; set; } = 250;

        [Category("Method Map")]
        [DisplayName("Hide test models")]
        [Description("Hide callers from packages or models whose name contains “Test”. Calls are always shown.")]
        [DefaultValue(true)]
        public bool ExcludeTestModels { get; set; } = true;

        [Category("Structure Map")]
        [DisplayName("Expanded code lines")]
        [Description("Most lines shown when a Structure Map card is expanded (20–2000). Longer methods end with “+N more lines”. Default 400.")]
        [DefaultValue(StructureMapOptions.DefaultMaxCodeLines)]
        public int StructureMaxCodeLines { get; set; } = StructureMapOptions.DefaultMaxCodeLines;

        [Category("Cross-references")]
        [DisplayName("Query timeout (seconds)")]
        [Description("Timeout for each read-only cross-reference query. Default 30.")]
        [DefaultValue(30)]
        public int QueryTimeoutSeconds { get; set; } = 30;

        [Category("Cross-references")]
        [DisplayName("Server override")]
        [Description("Leave empty to use the active D365 development configuration. Example: localhost or (localdb)\\.")]
        public string XRefServer { get; set; } = string.Empty;

        [Category("Cross-references")]
        [DisplayName("Database override")]
        [Description("Leave empty to use the active D365 development configuration. Example: DYNAMICSXREFDB")]
        public string XRefDatabase { get; set; } = string.Empty;

        [Category("Metadata")]
        [DisplayName("Metadata folders override")]
        [Description("Semicolon-separated package folders. Leave empty to auto-detect (PackagesLocalDirectory / UDE configuration).")]
        public string MetadataRoots { get; set; } = string.Empty;

        public MethodMapOptions ToMethodMapOptions() => new MethodMapOptions
        {
            Depth = Depth,
            MaxChildrenPerNode = MaxChildrenPerNode,
            MaxNodes = MaxNodes,
            ExcludeTestModels = ExcludeTestModels,
        }.Normalize();

        public StructureMapOptions ToStructureMapOptions() => new StructureMapOptions
        {
            MaxCodeLines = StructureMaxCodeLines,
        }.Normalize();

        public EnvironmentOverrides ToOverrides() => new EnvironmentOverrides
        {
            XRefServer = XRefServer,
            XRefDatabase = XRefDatabase,
            MetadataRoots = MetadataRoots,
        };

        /// <summary>Signature of the settings that require a new connection/catalog when changed.</summary>
        public string EnvironmentSignature => XRefServer + "|" + XRefDatabase + "|" + MetadataRoots + "|" + QueryTimeoutSeconds;
    }
}

