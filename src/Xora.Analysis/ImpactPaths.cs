using System;
using System.Collections.Generic;
using System.Linq;
using Xora.Core;

namespace Xora.Analysis
{
    /// <summary>
    /// Path rules for Impact Analysis: which cross-reference names stand for a target (method, field, enum value, element),
    /// and what a referencing path means — an affected method, field or element, an entry point, or nothing (labels,
    /// security, configuration). Spellings verified against DYNAMICSXREFDB on PU73:
    /// fields <c>/Tables/T/Fields/F</c> (X++) and <c>Table/T/TableFieldString/F</c> (metadata); enum values
    /// <c>/Enums/E/EnumValues/V</c> and <c>Enum/E/EnumValue/V</c>; metadata methods <c>Class/C/Method/m</c>.
    /// </summary>
    public static class ImpactPaths
    {
        public const string MethodKind = "method";
        public const string FieldKind = "field";
        public const string EnumValueKind = "enumValue";
        public const string ElementKind = "element";

        /// <summary>Any other named part of an element: <c>/Tables/T/FieldGroups/G</c>, <c>/Forms/F/Controls/C</c>, <c>/Forms/F/DataSources/DS</c>, …</summary>
        public const string PartKind = "part";

        /// <summary>Entry points: places where a tester can start the affected code.</summary>
        public const string EntryMenuItem = "menuItem";
        public const string EntryForm = "form";
        public const string EntryEntity = "entity";
        public const string EntryService = "service";
        public const string EntryBatch = "batch";
        public const string EntryReport = "report";
        public const string EntryWorkflow = "workflow";
        public const string EntryTest = "test";

        private static readonly string[] TableFieldTypes =
        {
            "String", "Enum", "Real", "Int64", "Int", "Date", "UtcDateTime", "Guid", "Container", "Time",
        };

        private static readonly HashSet<string> SkippedMetaRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SecurityPrivilege", "SecurityDuty", "SecurityDutyExtension", "SecurityRole", "SecurityRoleExtension", "SecurityPolicy",
            "ConfigurationKey", "ConfigurationKeyGroup", "LicenseCode", "Menu", "MenuExtension",
        };

        private static readonly Dictionary<string, string> PartDisplay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["FieldGroup"] = "field group", ["Index"] = "index", ["Relation"] = "relation", ["DeleteAction"] = "delete action",
            ["DataSource"] = "data source", ["Control"] = "control", ["Mapping"] = "mapping", ["Field"] = "field", ["EnumValue"] = "enum value",
        };

        /// <summary>Readable type of a part id, e.g. <c>field group</c> for <c>/Tables/T/FieldGroups/G</c>; null for other kinds.</summary>
        public static string PartType(string id)
        {
            if (KindOf(id) != PartKind)
            {
                return null;
            }

            var keyword = PartKeyword(Segments(id)[2]);
            return PartDisplay.TryGetValue(keyword, out var display) ? display : keyword.ToLowerInvariant();
        }

        /// <summary>
        /// Kind of an impact target or item id: <c>method</c> (<c>…/Methods/m</c>), <c>field</c> (<c>/Tables/T/Fields/F</c>),
        /// <c>enumValue</c> (<c>/Enums/E/EnumValues/V</c>), <c>part</c> (any other <c>/Root/Element/Category/Name</c>, such as a
        /// field group, index, control or data source) or <c>element</c> (anything else; deeper paths count as their element).
        /// </summary>
        public static string KindOf(string id)
        {
            if (!ElementPath.TryParse(id, out var path))
            {
                return null;
            }

            if (path.IsMethod)
            {
                return MethodKind;
            }

            var segments = Segments(id);
            if (segments.Length != 4)
            {
                return ElementKind;
            }

            if (segments[2] == "Fields" && (segments[0] == "Tables" || segments[0] == "Views" || segments[0] == "Maps" || segments[0] == "DataEntityViews"))
            {
                return FieldKind;
            }

            return segments[0] == "Enums" && segments[2] == "EnumValues" ? EnumValueKind : PartKind;
        }

        /// <summary>The id an impact target is analysed as: methods, fields, enum values and parts as given, anything else as its element.</summary>
        public static string Normalize(string id)
        {
            var kind = KindOf(id);
            return kind == null ? null : kind == ElementKind ? ElementPath.Parse(id).ElementRootPath : id;
        }

        /// <summary>
        /// The word that marks a part's category in recorded paths: <c>FieldGroups</c> → <c>FieldGroup</c> (matches
        /// <c>TableFieldGroup</c> and <c>TableFieldGroups</c>), <c>Indexes</c> → <c>Index</c>, <c>Controls</c> → <c>Control</c>, …
        /// </summary>
        public static string PartKeyword(string category)
        {
            foreach (var key in new[] { "FieldGroup", "DeleteAction", "DataSource", "EnumValue", "Mapping", "Relation", "Control", "Index", "Field" })
            {
                if ((category ?? string.Empty).IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return key;
                }
            }

            var c = category ?? string.Empty;
            return c.EndsWith("s", StringComparison.Ordinal) ? c.Substring(0, c.Length - 1) : c;
        }

        /// <summary>
        /// True when a recorded name (e.g. <c>Table/CustTable/TableFieldGroup/AutoReport</c>, <c>/Forms/F/Controls/Grid</c>,
        /// <c>Form/F/FormDesign/FormDesign/FormGridControl/Grid</c>) is the part of that category: the segment before the
        /// name carries the category word.
        /// </summary>
        public static bool MatchesPart(string recordedPath, string category)
        {
            var segments = Segments(recordedPath ?? string.Empty);
            if (segments.Length < 4)
            {
                return false;
            }

            var type = segments[segments.Length - 2];
            var keyword = PartKeyword(category);
            if (type.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0)
            {
                return false;
            }

            // "Field" must not match field groups or data-source fields; "DataSource" must not match data-source fields.
            if (keyword == "Field" && (type.IndexOf("Group", StringComparison.OrdinalIgnoreCase) >= 0 || type.IndexOf("DataSource", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return false;
            }

            return !(keyword == "DataSource" && type.IndexOf("Field", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        /// <summary>Cross-reference names that represent the target: the X++ spelling plus the metadata spellings.</summary>
        public static IReadOnlyList<string> NamesFor(string id)
        {
            var path = ElementPath.Parse(id);
            var segments = Segments(id);
            var info = ElementKinds.ByCodeRoot(path.Root);
            var metaRoots = info?.MetaRoots ?? new string[0];
            switch (KindOf(id))
            {
                case MethodKind:
                    var names = new List<string> { id };
                    if (path.InnerSegments.Count == 0)
                    {
                        names.AddRange(metaRoots.Select(r => r + "/" + path.ElementName + "/Method/" + path.MethodName));
                    }

                    return names;

                case FieldKind:
                    var fields = new List<string> { id };
                    if (path.Root == "Tables")
                    {
                        fields.AddRange(TableFieldTypes.Select(t => "Table/" + path.ElementName + "/TableField" + t + "/" + segments[3]));
                    }

                    return fields;

                case EnumValueKind:
                    return new[] { id, "Enum/" + path.ElementName + "/EnumValue/" + segments[3] };

                case PartKind:
                    return new[] { id }; // the recorded spellings are looked up (FindNamesEndingWithAsync + MatchesPart)

                default:
                    return ElementKinds.XRefNamesFor(ElementPath.Parse(path.ElementRootPath));
            }
        }

        /// <summary>Display label and owner for an item id.</summary>
        public static (string Label, string Owner) Describe(string id)
        {
            var path = ElementPath.Parse(id);
            switch (KindOf(id))
            {
                case MethodKind: return (path.MethodName, path.OwnerDisplay);
                case FieldKind:
                case EnumValueKind:
                case PartKind: return (Segments(id)[3], path.ElementName);
                default: return (path.ElementName, path.ElementKindDisplay);
            }
        }

        /// <summary>
        /// Interprets one referencing path. Returns null for references that do not carry impact (labels, security,
        /// configuration keys, menus) or cannot be mapped to an element.
        /// </summary>
        public static ImpactReference Classify(string sourcePath, ReferenceKind kind)
        {
            if (string.IsNullOrEmpty(sourcePath))
            {
                return null;
            }

            var test = kind == ReferenceKind.TestCall || kind == ReferenceKind.TestHelperCall;
            return sourcePath[0] == '/' ? ClassifyCode(sourcePath, kind, test) : ClassifyMetadata(sourcePath, kind, test);
        }

        private static ImpactReference ClassifyCode(string sourcePath, ReferenceKind kind, bool test)
        {
            var methods = sourcePath.IndexOf("/Methods/", StringComparison.Ordinal);
            if (methods > 0)
            {
                // Local functions (/Classes/C/Methods/m/local) count as their method.
                var end = sourcePath.IndexOf('/', methods + "/Methods/".Length);
                var method = end < 0 ? sourcePath : sourcePath.Substring(0, end);
                if (!ElementPath.IsValid(method))
                {
                    return null;
                }

                return new ImpactReference
                {
                    Id = method,
                    Kind = MethodKind,
                    Relation = test ? "test" : kind == ReferenceKind.MethodCall ? "calls" : kind == ReferenceKind.MethodOverride ? "overrides"
                        : kind == ReferenceKind.Attribute ? "attribute" : "uses",
                    EntryKind = test ? EntryTest : null,
                    Follow = !test,
                };
            }

            var element = ElementKinds.ToElementId(sourcePath);
            if (element == null)
            {
                return null;
            }

            var inherits = kind == ReferenceKind.ClassExtended || kind == ReferenceKind.InterfaceImplementation;
            return new ImpactReference
            {
                Id = element,
                Kind = ElementKind,
                Relation = kind == ReferenceKind.ClassExtended ? "extends" : kind == ReferenceKind.InterfaceImplementation ? "implements" : "declares",
                EntryKind = test ? EntryTest : EntryKindOf(element),
                Follow = inherits && !test,
            };
        }

        private static ImpactReference ClassifyMetadata(string sourcePath, ReferenceKind kind, bool test)
        {
            var question = sourcePath.IndexOf('?');
            var basePath = question >= 0 ? sourcePath.Substring(0, question) : sourcePath;
            var property = question >= 0 ? sourcePath.Substring(question + 1) : null;
            var segments = basePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 2 || SkippedMetaRoots.Contains(segments[0]))
            {
                return null;
            }

            var root = segments[0];
            var name = segments[1];
            var detail = Detail(segments, property);

            // A table field (also one added by a table extension) typed by the target EDT or enum: the field is affected.
            if ((root == "Table" || root == "TableExtension") && segments.Length >= 4 && segments[2].StartsWith("TableField", StringComparison.Ordinal))
            {
                var table = root == "TableExtension" && name.Contains(".") ? name.Substring(0, name.IndexOf('.')) : name;
                var field = "/Tables/" + table + "/Fields/" + segments[3];
                if (ElementPath.IsValid(field))
                {
                    return new ImpactReference { Id = field, Kind = FieldKind, Relation = "field type", Detail = detail, Follow = true };
                }
            }

            var element = ElementKinds.ToElementId(basePath);
            if (element == null)
            {
                return null;
            }

            var reference = new ImpactReference { Id = element, Kind = ElementKind, Relation = "uses", Detail = detail, EntryKind = test ? EntryTest : EntryKindOf(element) };
            if (root.StartsWith("Edt", StringComparison.Ordinal))
            {
                // EDTs that extend the target inherit its change; other EDT references (relations, lookups) are listed only.
                reference.Relation = property == "Extends" ? "extends" : "uses";
                reference.Follow = property == "Extends";
            }
            else if (root == "View" || root == "ViewExtension" || root.StartsWith("Query", StringComparison.Ordinal) || root == "Map")
            {
                reference.Relation = "data source";
                reference.Follow = true; // views and queries are used by forms, entities and code
            }
            else if (reference.EntryKind == EntryMenuItem)
            {
                reference.Relation = "menu item";
            }
            else if (reference.EntryKind == EntryService)
            {
                reference.Relation = "service operation";
            }

            return reference;
        }

        /// <summary>Entry-point kind of an element id, or null.</summary>
        public static string EntryKindOf(string elementId)
        {
            if (!ElementPath.TryParse(elementId, out var path))
            {
                return null;
            }

            switch (path.Root)
            {
                case "MenuItemDisplays":
                case "MenuItemActions":
                case "MenuItemOutputs":
                case "MenuItemActionExtensions":
                    return EntryMenuItem;
                case "Forms":
                case "FormExtensions":
                    return EntryForm;
                case "DataEntityViews":
                case "CompositeDataEntityViews":
                case "AggregateDataEntities":
                case "DataEntityViewExtensions":
                    return EntryEntity;
                case "Services":
                    return EntryService;
                case "Reports":
                    return EntryReport;
                case "WorkflowTemplates":
                case "WorkflowApprovals":
                case "WorkflowTasks":
                case "WorkflowCategories":
                    return EntryWorkflow;
                default:
                    return null;
            }
        }

        /// <summary>Readable location inside a metadata element, e.g. <c>data source root CustTable › AccountNum (DataField)</c>.</summary>
        private static string Detail(string[] segments, string property)
        {
            if (segments.Length < 4)
            {
                return property;
            }

            var names = new List<string>();
            for (var i = 3; i < segments.Length; i += 2)
            {
                names.Add(segments[i]);
            }

            var type = Words(segments[2]);
            return (type + " " + string.Join(" › ", names) + (property != null ? " (" + property + ")" : string.Empty)).Trim();
        }

        private static string Words(string type)
        {
            foreach (var prefix in new[] { "DataEntityView", "Form", "Table", "View", "Query", "Service" })
            {
                if (type.StartsWith(prefix, StringComparison.Ordinal) && type.Length > prefix.Length)
                {
                    type = type.Substring(prefix.Length);
                    break;
                }
            }

            var text = new System.Text.StringBuilder();
            foreach (var c in type)
            {
                if (char.IsUpper(c) && text.Length > 0)
                {
                    text.Append(' ');
                }

                text.Append(char.ToLowerInvariant(c));
            }

            return text.ToString();
        }

        private static string[] Segments(string path) => path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>What a referencing path means for Impact Analysis.</summary>
    public sealed class ImpactReference
    {
        /// <summary>Affected item id: a method, field or element path.</summary>
        public string Id { get; set; }

        /// <summary><c>method</c>, <c>field</c> or <c>element</c>.</summary>
        public string Kind { get; set; }

        /// <summary>How the item uses the one it was reached from, e.g. <c>calls</c>, <c>field type</c>, <c>menu item</c>.</summary>
        public string Relation { get; set; }

        /// <summary>Where inside a metadata element the reference is, e.g. <c>data source root CustTable › AccountNum (DataField)</c>.</summary>
        public string Detail { get; set; }

        /// <summary>Entry-point kind (<see cref="ImpactPaths.EntryForm"/>, …) or null.</summary>
        public string EntryKind { get; set; }

        /// <summary>True when the item's own dependents are affected too and are followed.</summary>
        public bool Follow { get; set; }
    }
}
