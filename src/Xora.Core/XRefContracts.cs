using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Xora.Core
{
    /// <summary>
    /// Mirrors <c>Microsoft.Dynamics.AX.Framework.Xlnt.XReference.CrossReferenceKind</c>
    /// (values verified by reflection on D365 tools 7.0.8199.32). Undocumented; version-sensitive.
    /// </summary>
    public enum ReferenceKind : byte
    {
        Any = 0,
        MethodCall = 1,
        TypeReference = 2,
        InterfaceImplementation = 3,
        ClassExtended = 4,
        TestCall = 5,
        Property = 6,
        Attribute = 7,
        TestHelperCall = 8,
        Tag = 9,
        MethodOverride = 10,
    }

    /// <summary>A named element in the cross-reference store.</summary>
    public sealed class XRefName
    {
        public int Id { get; set; }

        public string Path { get; set; }

        public string Module { get; set; }

        public short ModuleId { get; set; }
    }

    /// <summary>An aggregated reference between an anchor (the node being expanded) and another element.</summary>
    public sealed class XRefLink
    {
        public int AnchorId { get; set; }

        public int OtherId { get; set; }

        public string OtherPath { get; set; }

        public short OtherModuleId { get; set; }

        public int References { get; set; }

        public int FirstLine { get; set; }

        /// <summary>Total links for this anchor (before paging), excluding filtered modules.</summary>
        public int Total { get; set; }
    }

    /// <summary>Attribute recorded on the same source line as a method reference (event handlers).</summary>
    public sealed class XRefCoLocatedAttribute
    {
        public int SourceId { get; set; }

        public int TargetId { get; set; }

        public string AttributePath { get; set; }

        public string SourcePath { get; set; }

        public string TargetPath { get; set; }

        public short SourceModuleId { get; set; }

        public short TargetModuleId { get; set; }

        public int Line { get; set; }
    }

    /// <summary>Method names that exist in the element's source files (used to detect stale cross-references).</summary>
    public interface ISourceMethodProvider
    {
        /// <summary>Returns method names of the element owning <paramref name="path"/>, or null if the source cannot be found.</summary>
        IReadOnlyList<string> GetMethodNames(ElementPath path, string module);

        /// <summary>Method names whose body contains a call — the only ones the cross-reference database records.</summary>
        IReadOnlyList<string> GetMethodNamesWithCalls(ElementPath path, string module);
    }

    /// <summary>A class decorated with <c>[ExtensionOf(...)]</c> and the element it extends.</summary>
    public sealed class XRefExtension
    {
        public string ExtensionClassPath { get; set; }

        public string ExtendedElementPath { get; set; }
    }

    /// <summary>References between an element and another element, aggregated per owning element and category.</summary>
    public sealed class XRefElementLink
    {
        /// <summary>Category assigned by the query (see <c>XRefSql.ElementLinks</c>), e.g. <c>forms</c>, <c>relationsTo</c>.</summary>
        public string Category { get; set; }

        /// <summary>Owning element of the other end as recorded (<c>/Classes/A</c> or <c>Form/F</c>).</summary>
        public string OwnerPath { get; set; }

        public short ModuleId { get; set; }

        public int References { get; set; }
    }

    /// <summary>References from one element (or its members) to another, aggregated per source/target path and kind.</summary>
    public sealed class XRefReference
    {
        /// <summary>Referencing path, e.g. <c>/Classes/SalesFormLetter/Methods/run</c> or a metadata path.</summary>
        public string SourcePath { get; set; }

        /// <summary>Referenced path, e.g. <c>/Tables/SalesLine</c> or <c>/Tables/SalesLine/Methods/find</c>.</summary>
        public string TargetPath { get; set; }

        public ReferenceKind Kind { get; set; }

        /// <summary>First line of the reference in the source's X++ code (0 for metadata).</summary>
        public int Line { get; set; }

        public int References { get; set; }
    }

    /// <summary>One element that references a target name (Impact Analysis), aggregated per target, source and kind.</summary>
    public sealed class XRefReferencing
    {
        public int TargetId { get; set; }

        public int SourceId { get; set; }

        /// <summary>Referencing path as recorded: X++ (<c>/Classes/C/Methods/m</c>) or metadata (<c>Form/F/…?DataField</c>).</summary>
        public string SourcePath { get; set; }

        public short SourceModuleId { get; set; }

        public ReferenceKind Kind { get; set; }

        public int References { get; set; }

        /// <summary>First line of the reference in the source's X++ code (0 for metadata).</summary>
        public int FirstLine { get; set; }
    }

    public sealed class XRefModule
    {
        public short Id { get; set; }

        public string Name { get; set; }
    }

    public sealed class XRefStatus
    {
        public bool Available { get; set; }

        public string Server { get; set; }

        public string Database { get; set; }

        public string SchemaVersion { get; set; }

        public bool SchemaVersionKnown { get; set; }

        public string Error { get; set; }
    }

    /// <summary>Paging and filtering for link queries.</summary>
    public sealed class LinkQuery
    {
        public IReadOnlyCollection<int> AnchorIds { get; set; }

        public Direction Direction { get; set; }

        public ReferenceKind Kind { get; set; } = ReferenceKind.MethodCall;

        public int Offset { get; set; }

        public int Limit { get; set; } = 25;

        /// <summary>Modules ranked first (custom code).</summary>
        public IReadOnlyCollection<short> PreferredModuleIds { get; set; } = new short[0];

        /// <summary>Modules excluded entirely (e.g. test models).</summary>
        public IReadOnlyCollection<short> ExcludedModuleIds { get; set; } = new short[0];

        /// <summary>When true, only references whose other end is a method are returned.</summary>
        public bool MethodsOnly { get; set; }
    }

    /// <summary>
    /// Read-only access to cross-reference data. Implemented by <c>Xora.XRef</c> over DYNAMICSXREFDB;
    /// faked in tests. Shared by Method Map, Class Map and Impact Analysis.
    /// </summary>
    public interface IXRefSource
    {
        string Description { get; }

        Task<XRefStatus> GetStatusAsync(CancellationToken cancellationToken);

        Task<IReadOnlyList<XRefModule>> GetModulesAsync(CancellationToken cancellationToken);

        Task<IReadOnlyDictionary<string, XRefName>> ResolveAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken);

        Task<IReadOnlyList<XRefLink>> GetLinksAsync(LinkQuery query, CancellationToken cancellationToken);

        /// <summary>Returns, for MethodCall references between the given ids, attributes on the same source line.</summary>
        Task<IReadOnlyList<XRefCoLocatedAttribute>> GetCoLocatedAttributesAsync(
            IReadOnlyCollection<int> ids, Direction direction, IReadOnlyCollection<string> attributePaths, CancellationToken cancellationToken);

        /// <summary>Finds <c>[ExtensionOf]</c> classes by extended element path and/or by extension class path.</summary>
        Task<IReadOnlyList<XRefExtension>> GetExtensionsAsync(
            IReadOnlyCollection<string> extendedElementPaths, IReadOnlyCollection<string> extensionClassPaths, CancellationToken cancellationToken);

        /// <summary>Method names (paths) recorded under an owner path, e.g. all methods of a class.</summary>
        Task<IReadOnlyList<string>> GetMethodPathsAsync(string ownerPath, CancellationToken cancellationToken);

        Task<IReadOnlyList<XRefName>> SearchMethodsAsync(string query, int maxResults, CancellationToken cancellationToken);

        /// <summary>
        /// Element-level references. Upstream: who references any of <paramref name="elementNames"/>.
        /// Downstream: what the element (and its members) references. Aggregated by owning element and category.
        /// </summary>
        Task<IReadOnlyList<XRefElementLink>> GetElementLinksAsync(IReadOnlyCollection<string> elementNames, Direction direction, CancellationToken cancellationToken);

        /// <summary>Event-handler methods whose attribute shares a source line with a reference to the element or one of its members.</summary>
        Task<IReadOnlyList<XRefCoLocatedAttribute>> GetElementHandlersAsync(string elementCodePath, IReadOnlyCollection<string> attributePaths, CancellationToken cancellationToken);

        /// <summary>Names directly under a prefix (no deeper segments), e.g. <c>TableExtension/CustTable.</c>.</summary>
        Task<IReadOnlyList<XRefName>> GetNamesByPrefixAsync(string prefix, int maxResults, CancellationToken cancellationToken);

        /// <summary>Elements (classes, tables, forms, entities, …) whose name starts with <paramref name="prefix"/>.</summary>
        Task<IReadOnlyList<XRefName>> SearchElementsAsync(string prefix, int maxResults, CancellationToken cancellationToken);

        /// <summary>
        /// References from the element named by <paramref name="sourceNames"/> (or its members) to the element named by
        /// <paramref name="targetNames"/> (or its members), aggregated per source path, target path and kind.
        /// </summary>
        Task<IReadOnlyList<XRefReference>> GetReferencesBetweenAsync(IReadOnlyCollection<string> sourceNames, IReadOnlyCollection<string> targetNames,
            int maxResults, CancellationToken cancellationToken);

        /// <summary>
        /// Everything that references any of <paramref name="targetIds"/> (every reference kind except tags), aggregated per
        /// target, source and kind. At most <paramref name="maxRows"/> rows.
        /// </summary>
        Task<IReadOnlyList<XRefReferencing>> GetReferencingAsync(IReadOnlyCollection<int> targetIds, int maxRows, CancellationToken cancellationToken);

        /// <summary>
        /// Names below any of <paramref name="elementNames"/> (e.g. <c>Table/CustTable</c>, <c>/Tables/CustTable</c>) whose last
        /// segment is <paramref name="lastSegment"/>, without metadata property suffixes. Used to find every spelling of a part
        /// (field group, index, control, data source, …).
        /// </summary>
        Task<IReadOnlyList<XRefName>> FindNamesEndingWithAsync(IReadOnlyCollection<string> elementNames, string lastSegment, int maxResults, CancellationToken cancellationToken);

        /// <summary>
        /// For each of <paramref name="ids"/>: up to <paramref name="maxSourcesPerTarget"/> distinct other names that reference it
        /// (every kind except tags; self-references left out), and whether it is itself the source of a recorded override or
        /// attribute reference. Used by the unused-code analysis.
        /// </summary>
        Task<XRefUsage> GetUsageAsync(IReadOnlyCollection<int> ids, int maxSourcesPerTarget, CancellationToken cancellationToken);
    }

    /// <summary>Inbound references (sampled per target) and outbound override/attribute flags for a set of names.</summary>
    public sealed class XRefUsage
    {
        /// <summary>Target id → referencing names (at most the requested number per target).</summary>
        public Dictionary<int, List<XRefName>> Sources { get; } = new Dictionary<int, List<XRefName>>();

        /// <summary>Names that are the source of a MethodOverride reference: they override or implement another method.</summary>
        public HashSet<int> Overriding { get; } = new HashSet<int>();

        /// <summary>Names that are the source of an Attribute reference: they carry an attribute.</summary>
        public HashSet<int> Attributed { get; } = new HashSet<int>();
    }

    /// <summary>Classifies modules (packages) as custom or Microsoft and identifies test models.</summary>
    public interface IModuleClassifier
    {
        bool IsCustom(string module);

        bool IsTest(string module);
    }
}

