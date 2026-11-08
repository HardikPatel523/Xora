using System;
using System.Collections.Generic;
using System.Linq;

namespace Xora.Core
{
    /// <summary>One AOT element kind and how it appears in the cross-reference database and on disk.</summary>
    public sealed class ElementKindInfo
    {
        public ElementKindInfo(string kind, string codeRoot, string[] metaRoots, string aotFolder, string display)
        {
            Kind = kind;
            CodeRoot = codeRoot;
            MetaRoots = metaRoots;
            AotFolder = aotFolder;
            Display = display;
        }

        /// <summary>Xora kind name, e.g. <c>Table</c>.</summary>
        public string Kind { get; }

        /// <summary>Root used by X++ (compiler) references and by Xora ids, e.g. <c>Tables</c> → <c>/Tables/CustTable</c>.</summary>
        public string CodeRoot { get; }

        /// <summary>Roots used by metadata references, e.g. <c>Table</c> → <c>Table/CustTable</c>.</summary>
        public string[] MetaRoots { get; }

        /// <summary>Element folder in a model, e.g. <c>AxTable</c>.</summary>
        public string AotFolder { get; }

        public string Display { get; }

        /// <summary>True when the element has X++ source shown in the D365 code editor.</summary>
        public bool HasCode => Kind == "Class" || Kind == "Table" || Kind == "Form" || Kind == "View" || Kind == "Map" ||
                               Kind == "DataEntityView" || Kind == "Query";
    }

    /// <summary>
    /// Catalog of element kinds. The cross-reference database records X++ references with plural roots
    /// (<c>/Tables/CustTable</c>) and metadata references with singular roots (<c>Table/CustTable</c>, provider
    /// "Metadata"); Xora merges both into one element id: <c>/&lt;CodeRoot&gt;/&lt;Name&gt;</c>.
    /// Root names verified against DYNAMICSXREFDB on PU73.
    /// </summary>
    public static class ElementKinds
    {
        public static readonly IReadOnlyList<ElementKindInfo> All = new[]
        {
            K("Class", "Classes", "AxClass", "Class", "Class"),
            K("Table", "Tables", "AxTable", "Table", "Table"),
            K("Form", "Forms", "AxForm", "Form", "Form"),
            K("View", "Views", "AxView", "View", "View"),
            K("Map", "Maps", "AxMap", "Map", "Map"),
            K("DataEntityView", "DataEntityViews", "AxDataEntityView", "Data entity", "DataEntityView"),
            K("CompositeDataEntityView", "CompositeDataEntityViews", "AxCompositeDataEntityView", "Composite entity", "CompositeDataEntityView"),
            K("AggregateDataEntity", "AggregateDataEntities", "AxAggregateDataEntity", "Aggregate entity", "AggregateDataEntity"),
            K("Query", "Queries", "AxQuery", "Query", "QuerySimple", "QueryComposite"),
            K("Report", "Reports", "AxReport", "Report", "Report"),
            K("Enum", "Enums", "AxEnum", "Enum", "Enum"),
            K("Edt", "Edts", "AxEdt", "EDT", "EdtString", "EdtEnum", "EdtInt", "EdtInt64", "EdtReal", "EdtDate", "EdtUtcDateTime", "EdtTime", "EdtGuid", "EdtContainer"),
            K("TableExtension", "TableExtensions", "AxTableExtension", "Table extension", "TableExtension"),
            K("FormExtension", "FormExtensions", "AxFormExtension", "Form extension", "FormExtension"),
            K("EnumExtension", "EnumExtensions", "AxEnumExtension", "Enum extension", "EnumExtension"),
            K("ViewExtension", "ViewExtensions", "AxViewExtension", "View extension", "ViewExtension"),
            K("DataEntityViewExtension", "DataEntityViewExtensions", "AxDataEntityViewExtension", "Entity extension", "DataEntityViewExtension"),
            K("QuerySimpleExtension", "QuerySimpleExtensions", "AxQuerySimpleExtension", "Query extension", "QuerySimpleExtension"),
            K("MenuItemDisplay", "MenuItemDisplays", "AxMenuItemDisplay", "Display menu item", "MenuItemDisplay"),
            K("MenuItemAction", "MenuItemActions", "AxMenuItemAction", "Action menu item", "MenuItemAction"),
            K("MenuItemOutput", "MenuItemOutputs", "AxMenuItemOutput", "Output menu item", "MenuItemOutput"),
            K("MenuItemActionExtension", "MenuItemActionExtensions", "AxMenuItemActionExtension", "Menu item extension", "MenuItemActionExtension"),
            K("Menu", "Menus", "AxMenu", "Menu", "Menu"),
            K("MenuExtension", "MenuExtensions", "AxMenuExtension", "Menu extension", "MenuExtension"),
            K("SecurityPrivilege", "SecurityPrivileges", "AxSecurityPrivilege", "Privilege", "SecurityPrivilege"),
            K("SecurityDuty", "SecurityDuties", "AxSecurityDuty", "Duty", "SecurityDuty"),
            K("SecurityDutyExtension", "SecurityDutyExtensions", "AxSecurityDutyExtension", "Duty extension", "SecurityDutyExtension"),
            K("SecurityRole", "SecurityRoles", "AxSecurityRole", "Role", "SecurityRole"),
            K("SecurityRoleExtension", "SecurityRoleExtensions", "AxSecurityRoleExtension", "Role extension", "SecurityRoleExtension"),
            K("SecurityPolicy", "SecurityPolicies", "AxSecurityPolicy", "Security policy", "SecurityPolicy"),
            K("ConfigurationKey", "ConfigurationKeys", "AxConfigurationKey", "Configuration key", "ConfigurationKey"),
            K("ConfigurationKeyGroup", "ConfigurationKeyGroups", "AxConfigurationKeyGroup", "Configuration key group", "ConfigurationKeyGroup"),
            K("LicenseCode", "LicenseCodes", "AxLicenseCode", "License code", "LicenseCode"),
            K("Service", "Services", "AxService", "Service", "Service"),
            K("ServiceGroup", "ServiceGroups", "AxServiceGroup", "Service group", "ServiceGroup"),
            K("Tile", "Tiles", "AxTile", "Tile", "Tile"),
            K("Kpi", "KPIs", "AxKPI", "KPI", "KPI"),
            K("AggregateMeasurement", "AggregateMeasurements", "AxAggregateMeasurement", "Aggregate measurement", "AggregateMeasurement"),
            K("AggregateDimension", "AggregateDimensions", "AxAggregateDimension", "Aggregate dimension", "AggregateDimension"),
            K("WorkflowTemplate", "WorkflowTemplates", "AxWorkflowTemplate", "Workflow type", "WorkflowTemplate"),
            K("WorkflowApproval", "WorkflowApprovals", "AxWorkflowApproval", "Workflow approval", "WorkflowApproval"),
            K("WorkflowTask", "WorkflowTasks", "AxWorkflowTask", "Workflow task", "WorkflowTask"),
            K("WorkflowCategory", "WorkflowCategories", "AxWorkflowCategory", "Workflow category", "WorkflowCategory"),
            K("Resource", "Resources", "AxResource", "Resource", "Resource"),
        };

        private static readonly Dictionary<string, ElementKindInfo> ByKindMap = All.ToDictionary(k => k.Kind, StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, ElementKindInfo> ByCodeRootMap = All.ToDictionary(k => k.CodeRoot, StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, ElementKindInfo> ByMetaRootMap =
            All.SelectMany(k => k.MetaRoots.Select(r => (r, k))).ToDictionary(p => p.r, p => p.k, StringComparer.OrdinalIgnoreCase);

        public static ElementKindInfo ByKind(string kind) => kind != null && ByKindMap.TryGetValue(kind, out var k) ? k : null;

        public static ElementKindInfo ByCodeRoot(string root) => root != null && ByCodeRootMap.TryGetValue(root, out var k) ? k : null;

        public static ElementKindInfo ByMetaRoot(string root) => root != null && ByMetaRootMap.TryGetValue(root, out var k) ? k : null;

        /// <summary>
        /// Converts any cross-reference path (X++ <c>/Forms/F/Methods/init</c> or metadata
        /// <c>Form/F/FormDataSourceRoot/CustTable?Table</c>) to the owning element id (<c>/Forms/F</c>).
        /// Returns null for paths that are not elements (labels, tags, …).
        /// </summary>
        public static string ToElementId(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            var question = path.IndexOf('?');
            if (question >= 0)
            {
                path = path.Substring(0, question);
            }

            var segments = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 2)
            {
                return null;
            }

            string root;
            if (path[0] == '/')
            {
                if (segments[0] == "Labels" || segments[0] == "Tags" || segments[0] == "ClrType" || segments[0] == "Property")
                {
                    return null;
                }

                root = segments[0];
            }
            else
            {
                root = ByMetaRoot(segments[0])?.CodeRoot ?? segments[0];
            }

            var id = "/" + root + "/" + segments[1];
            return ElementPath.IsValid(id) ? id : null;
        }

        /// <summary>Cross-reference names that may represent the element (X++ and metadata spellings).</summary>
        public static IReadOnlyList<string> XRefNamesFor(ElementPath element)
        {
            var names = new List<string> { element.ElementRootPath };
            var info = ByCodeRoot(element.Root);
            if (info != null)
            {
                names.AddRange(info.MetaRoots.Select(r => r + "/" + element.ElementName));
            }

            return names;
        }

        private static ElementKindInfo K(string kind, string codeRoot, string folder, string display, params string[] metaRoots) =>
            new ElementKindInfo(kind, codeRoot, metaRoots, folder, display);
    }
}
