using System;

namespace Xora.Analysis
{
    public sealed class MethodMapOptions
    {
        public const int DefaultDepth = 2;

        /// <summary>Levels loaded in each direction when a map opens (1–4).</summary>
        public int Depth { get; set; } = DefaultDepth;

        /// <summary>References shown per node and direction before a “+N more” node.</summary>
        public int MaxChildrenPerNode { get; set; } = 20;

        /// <summary>Upper bound for nodes loaded when a map opens.</summary>
        public int MaxNodes { get; set; } = 250;

        /// <summary>Hide references from test models (package or model name contains “Test”).</summary>
        public bool ExcludeTestModels { get; set; } = true;

        public MethodMapOptions Normalize() => new MethodMapOptions
        {
            Depth = Math.Max(1, Math.Min(4, Depth)),
            MaxChildrenPerNode = Math.Max(3, Math.Min(200, MaxChildrenPerNode)),
            MaxNodes = Math.Max(20, Math.Min(2000, MaxNodes)),
            ExcludeTestModels = ExcludeTestModels,
        };
    }
}
