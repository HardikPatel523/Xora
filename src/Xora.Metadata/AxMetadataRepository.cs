using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using Xora.Core;

namespace Xora.Metadata
{
    /// <summary>Where an element file was found.</summary>
    public sealed class ElementLocation
    {
        public string File { get; set; }

        public string Package { get; set; }

        public string Model { get; set; }

        /// <summary>AOT folder (<c>AxTable</c>, <c>AxTableExtension</c>, …).</summary>
        public string Folder { get; set; }

        /// <summary>Element name as in the file name (<c>CustTable</c>, <c>CustTable.MyModel</c>).</summary>
        public string Name { get; set; }
    }

    /// <summary>A declared index (table or table extension). Field order is the key order.</summary>
    public sealed class TableIndexInfo
    {
        public string Name { get; set; }

        public List<string> Fields { get; } = new List<string>();

        public bool AllowDuplicates { get; set; }

        public bool AlternateKey { get; set; }

        public bool Enabled { get; set; } = true;

        /// <summary>Null for the table itself; the extension name (<c>CustTable.MyModel</c>) for an extension index.</summary>
        public string Extension { get; set; }

        /// <summary>Package that declares the index.</summary>
        public string Package { get; set; }

        /// <summary>The kernel's RecId index, present on every table (not declared in XML).</summary>
        public bool IsImplicit { get; set; }

        public string Display => (Extension != null ? Extension + "." : string.Empty) + Name + " (" + string.Join(", ", Fields) + ")";
    }

    public sealed class TableInfo
    {
        public string Name { get; set; }

        public ElementLocation Location { get; set; }

        /// <summary><c>Table</c>, <c>View</c>, <c>DataEntityView</c> or <c>Map</c>.</summary>
        public string Kind { get; set; } = "Table";

        /// <summary>SaveDataPerCompany (default Yes): the kernel adds DataAreaId to every query and index.</summary>
        public bool PerCompany { get; set; } = true;

        /// <summary>Regular, TempDB or InMemory.</summary>
        public string TableType { get; set; } = "Regular";

        public bool IsTemporary => !string.Equals(TableType, "Regular", StringComparison.OrdinalIgnoreCase);

        /// <summary>CacheLookup (None, NotInTTS, Found, FoundAndEmpty, EntireTable); null when not set.</summary>
        public string CacheLookup { get; set; }

        /// <summary>Base table (table inheritance), or null.</summary>
        public string Extends { get; set; }

        public string PrimaryIndex { get; set; }

        public string ClusteredIndex { get; set; }

        public string ReplacementKey { get; set; }

        public HashSet<string> Fields { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public List<TableIndexInfo> Indexes { get; } = new List<TableIndexInfo>();

        /// <summary>Table extensions that were read (their fields and indexes are merged above).</summary>
        public List<ElementLocation> Extensions { get; } = new List<ElementLocation>();

        /// <summary>Extension files that could not be read: index coverage is incomplete when this is not empty.</summary>
        public List<string> UnreadableExtensions { get; } = new List<string>();

        /// <summary>For views and entities: the query behind it.</summary>
        public QueryInfo Query { get; set; }

        public static readonly IReadOnlyCollection<string> SystemFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "RecId", "RecVersion", "DataAreaId", "Partition", "TableId", "CreatedDateTime", "ModifiedDateTime", "CreatedBy", "ModifiedBy",
            "CreatedTransactionId", "ModifiedTransactionId", "InstanceRelationType", "ValidFrom", "ValidTo",
        };

        public bool HasField(string field) => Fields.Contains(field) || SystemFields.Contains(field);
    }

    /// <summary>A query data source (view, query or entity metadata), with its embedded data sources.</summary>
    public sealed class QueryDataSourceInfo
    {
        public string Name { get; set; }

        /// <summary>Table, view or entity the data source reads.</summary>
        public string Table { get; set; }

        /// <summary>InnerJoin (default), OuterJoin, ExistsJoin, NoExistsJoin.</summary>
        public string JoinMode { get; set; } = "InnerJoin";

        public List<(string Field, string Value)> Ranges { get; } = new List<(string, string)>();

        public List<QueryDataSourceInfo> Children { get; } = new List<QueryDataSourceInfo>();

        public IEnumerable<QueryDataSourceInfo> Descendants() => Children.SelectMany(c => new[] { c }.Concat(c.Descendants()));
    }

    public sealed class QueryInfo
    {
        public string Name { get; set; }

        public ElementLocation Location { get; set; }

        /// <summary>When the view is based on a query element (<c>&lt;Query&gt;</c>), its name.</summary>
        public string QueryReference { get; set; }

        public List<QueryDataSourceInfo> Roots { get; } = new List<QueryDataSourceInfo>();

        /// <summary>Why the query could not be read completely (composite query, missing query, …); null when complete.</summary>
        public string Gap { get; set; }
    }

    public sealed class FormDataSourceInfo
    {
        public string Name { get; set; }

        public string Table { get; set; }

        /// <summary>The data source this one is joined to; null for a root data source.</summary>
        public string JoinSource { get; set; }

        /// <summary>LinkType (InnerJoin, OuterJoin, ExistJoin, NotExistJoin, Active, Delayed, Passive); null when not set.</summary>
        public string LinkType { get; set; }

        public string Index { get; set; }

        /// <summary>Form extension that adds this data source, or null.</summary>
        public string Extension { get; set; }

        public bool IsRoot => string.IsNullOrEmpty(JoinSource);

        /// <summary>
        /// Effective link type: a joined data source without LinkType is Delayed (the form default). Join types are part
        /// of the parent's query; Active/Delayed run a separate query per active parent record; Passive does not run on its own.
        /// </summary>
        public string EffectiveLinkType => IsRoot ? null : string.IsNullOrEmpty(LinkType) ? "Delayed" : LinkType;

        public bool JoinedIntoParentQuery
        {
            get
            {
                var link = EffectiveLinkType;
                return link != null && link.EndsWith("Join", StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    /// <summary>A grid column bound to a data method (display/edit method), which the client evaluates per visible row.</summary>
    public sealed class GridDataMethod
    {
        public string Grid { get; set; }

        public string Control { get; set; }

        public string DataSource { get; set; }

        public string Method { get; set; }

        public string Extension { get; set; }
    }

    public sealed class FormInfo
    {
        public string Name { get; set; }

        public ElementLocation Location { get; set; }

        public List<FormDataSourceInfo> DataSources { get; } = new List<FormDataSourceInfo>();

        public ElementSource Source { get; set; }

        public List<GridDataMethod> GridDataMethods { get; } = new List<GridDataMethod>();

        public int TabPages { get; set; }

        public int Grids { get; set; }

        public List<ElementLocation> Extensions { get; } = new List<ElementLocation>();

        public List<string> UnreadableExtensions { get; } = new List<string>();
    }

    /// <summary>
    /// Read-only access to element XML under the metadata roots for Performance Lens: tables with their extensions'
    /// fields and indexes, views/queries/entities as data source trees, and forms with their extensions' data sources.
    /// Results are cached for the lifetime of the repository (one scan).
    /// </summary>
    public sealed class AxMetadataRepository
    {
        private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";
        private readonly ModelCatalog catalog;
        private readonly ConcurrentDictionary<string, ElementLocation> locations = new ConcurrentDictionary<string, ElementLocation>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, TableInfo> tables = new ConcurrentDictionary<string, TableInfo>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, QueryInfo> queries = new ConcurrentDictionary<string, QueryInfo>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Dictionary<string, List<ElementLocation>>> extensionIndex =
            new ConcurrentDictionary<string, Dictionary<string, List<ElementLocation>>>(StringComparer.OrdinalIgnoreCase);

        public AxMetadataRepository(ModelCatalog catalog)
        {
            this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        }

        public ModelCatalog Catalog => catalog;

        /// <summary>Finds an element file (non-extension) by AOT folder and name; packages are searched in catalog order.</summary>
        public ElementLocation Find(string folder, string name)
        {
            if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                return null;
            }

            return locations.GetOrAdd(folder + "|" + name, _ =>
            {
                foreach (var package in catalog.Packages)
                {
                    foreach (var model in package.Models)
                    {
                        var file = Path.Combine(model.Folder, folder, name + ".xml");
                        if (File.Exists(file))
                        {
                            return new ElementLocation { File = file, Package = package.Name, Model = model.Name, Folder = folder, Name = name };
                        }
                    }
                }

                return null;
            });
        }

        /// <summary>Extension files (<c>&lt;Base&gt;.&lt;Suffix&gt;.xml</c>) of an element in any model, e.g. AxTableExtension/CustTable.*.</summary>
        public IReadOnlyList<ElementLocation> FindExtensions(string extensionFolder, string baseName)
        {
            var index = extensionIndex.GetOrAdd(extensionFolder, BuildExtensionIndex);
            return index.TryGetValue(baseName, out var list) ? list : (IReadOnlyList<ElementLocation>)new ElementLocation[0];
        }

        private Dictionary<string, List<ElementLocation>> BuildExtensionIndex(string folder)
        {
            var index = new Dictionary<string, List<ElementLocation>>(StringComparer.OrdinalIgnoreCase);
            foreach (var package in catalog.Packages)
            {
                foreach (var model in package.Models)
                {
                    var dir = Path.Combine(model.Folder, folder);
                    if (!Directory.Exists(dir))
                    {
                        continue;
                    }

                    foreach (var file in Directory.EnumerateFiles(dir, "*.xml"))
                    {
                        var name = Path.GetFileNameWithoutExtension(file);
                        var dot = name.IndexOf('.');
                        var baseName = dot > 0 ? name.Substring(0, dot) : name;
                        if (!index.TryGetValue(baseName, out var list))
                        {
                            index[baseName] = list = new List<ElementLocation>();
                        }

                        list.Add(new ElementLocation { File = file, Package = package.Name, Model = model.Name, Folder = folder, Name = name });
                    }
                }
            }

            return index;
        }

        /// <summary>A table, view, data entity or map by name, with extension fields and indexes merged. Null when not found.</summary>
        public TableInfo GetTable(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            return tables.GetOrAdd(name, LoadTable);
        }

        private TableInfo LoadTable(string name)
        {
            foreach (var (folder, kind, extensionFolder) in new[]
            {
                ("AxTable", "Table", "AxTableExtension"),
                ("AxView", "View", "AxViewExtension"),
                ("AxDataEntityView", "DataEntityView", "AxDataEntityViewExtension"),
                ("AxMap", "Map", "AxMapExtension"),
            })
            {
                var location = Find(folder, name);
                if (location == null)
                {
                    continue;
                }

                XElement root;
                try
                {
                    root = XDocument.Load(location.File).Root;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is XmlException)
                {
                    return new TableInfo { Name = name, Kind = kind, Location = location, TableType = "Unreadable" };
                }

                var table = new TableInfo { Name = name, Kind = kind, Location = location };
                table.PerCompany = !string.Equals(Value(root, "SaveDataPerCompany"), "No", StringComparison.OrdinalIgnoreCase);
                table.TableType = Value(root, "TableType") ?? "Regular";
                table.CacheLookup = Value(root, "CacheLookup");
                table.Extends = Value(root, "Extends");
                table.PrimaryIndex = Value(root, "PrimaryIndex");
                table.ClusteredIndex = Value(root, "ClusteredIndex");
                table.ReplacementKey = Value(root, "ReplacementKey");
                ReadFieldsAndIndexes(root, table, null, location.Package);
                if (kind == "Table")
                {
                    table.Indexes.Add(new TableIndexInfo { Name = "RecIdIdx", IsImplicit = true, Fields = { "RecId" }, Package = location.Package });
                }

                if (kind != "Table" && kind != "Map")
                {
                    table.Query = ReadQuery(root, location, name);
                }

                foreach (var extension in FindExtensions(extensionFolder, name))
                {
                    try
                    {
                        var extensionRoot = XDocument.Load(extension.File).Root;
                        ReadFieldsAndIndexes(extensionRoot, table, extension.Name, extension.Package);
                        table.Extensions.Add(extension);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is XmlException)
                    {
                        table.UnreadableExtensions.Add(extension.File);
                    }
                }

                return table;
            }

            return null;
        }

        private static void ReadFieldsAndIndexes(XElement root, TableInfo table, string extension, string package)
        {
            foreach (var field in Children(Child(root, "Fields"), null))
            {
                var fieldName = Value(field, "Name");
                if (!string.IsNullOrEmpty(fieldName))
                {
                    table.Fields.Add(fieldName);
                }
            }

            foreach (var index in Children(Child(root, "Indexes"), "AxTableIndex"))
            {
                var info = new TableIndexInfo
                {
                    Name = Value(index, "Name"),
                    AllowDuplicates = string.Equals(Value(index, "AllowDuplicates"), "Yes", StringComparison.OrdinalIgnoreCase),
                    AlternateKey = string.Equals(Value(index, "AlternateKey"), "Yes", StringComparison.OrdinalIgnoreCase),
                    Enabled = !string.Equals(Value(index, "Enabled"), "No", StringComparison.OrdinalIgnoreCase),
                    Extension = extension,
                    Package = package,
                };
                info.Fields.AddRange(Children(Child(index, "Fields"), "AxTableIndexField").Select(f => Value(f, "DataField")).Where(f => !string.IsNullOrEmpty(f)));
                if (!string.IsNullOrEmpty(info.Name) && info.Fields.Count > 0)
                {
                    table.Indexes.Add(info);
                }
            }
        }

        /// <summary>A query element (AxQuery) by name. Null when not found.</summary>
        public QueryInfo GetQuery(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            return queries.GetOrAdd(name, n =>
            {
                var location = Find("AxQuery", n);
                if (location == null)
                {
                    return null;
                }

                try
                {
                    return ReadQuery(XDocument.Load(location.File).Root, location, n);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is XmlException)
                {
                    return new QueryInfo { Name = n, Location = location, Gap = "Query file could not be read: " + ex.Message };
                }
            });
        }

        /// <summary>
        /// Data source tree of a view, entity or query: inline <c>ViewMetadata/DataSources</c>, a root <c>DataSources</c>
        /// (AxQuerySimple), or a referenced query (<c>&lt;Query&gt;</c>). Composite queries are reported as a gap.
        /// </summary>
        private QueryInfo ReadQuery(XElement root, ElementLocation location, string name)
        {
            var info = new QueryInfo { Name = name, Location = location };
            var type = (string)root.Attribute(Xsi + "type");
            if (type != null && type.IndexOf("Composite", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                info.Gap = "Composite query: its data sources come from another query and are not resolved.";
                return info;
            }

            var container = Child(Child(root, "ViewMetadata"), "DataSources") ?? Child(root, "DataSources");
            if (container != null && container.HasElements)
            {
                foreach (var ds in container.Elements())
                {
                    info.Roots.Add(ReadQueryDataSource(ds));
                }

                return info;
            }

            var reference = Value(root, "Query");
            if (!string.IsNullOrEmpty(reference))
            {
                info.QueryReference = reference;
                var query = GetQuery(reference);
                if (query == null)
                {
                    info.Gap = "Query " + reference + " was not found in the metadata folders.";
                }
                else
                {
                    info.Roots.AddRange(query.Roots);
                    info.Gap = query.Gap;
                }

                return info;
            }

            info.Gap = "No data sources found in the metadata.";
            return info;
        }

        private static QueryDataSourceInfo ReadQueryDataSource(XElement element)
        {
            var ds = new QueryDataSourceInfo
            {
                Name = Value(element, "Name"),
                Table = Value(element, "Table"),
                JoinMode = Value(element, "JoinMode") ?? "InnerJoin",
            };
            foreach (var range in Children(Child(element, "Ranges"), null))
            {
                ds.Ranges.Add((Value(range, "Field"), Value(range, "Value")));
            }

            foreach (var child in Children(Child(element, "DataSources"), null))
            {
                ds.Children.Add(ReadQueryDataSource(child));
            }

            return ds;
        }

        /// <summary>Reads a form (or null), merging data sources and grid controls added by form extensions in any model.</summary>
        public FormInfo GetForm(string name)
        {
            var location = Find("AxForm", name);
            return location == null ? null : ReadForm(location, name);
        }

        /// <summary>Reads a form from a known file (e.g. one in the scanned model), with its extensions.</summary>
        public FormInfo ReadForm(ElementLocation location, string name)
        {
            var root = XDocument.Load(location.File).Root;
            var form = new FormInfo { Name = name, Location = location };
            form.Source = AxSourceReader.ReadElementSource(root, "/Forms/" + name);
            form.Source.File = location.File;
            ReadFormParts(root, form, null);
            foreach (var extension in FindExtensions("AxFormExtension", name))
            {
                try
                {
                    ReadFormParts(XDocument.Load(extension.File).Root, form, extension.Name);
                    form.Extensions.Add(extension);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is XmlException)
                {
                    form.UnreadableExtensions.Add(extension.File);
                }
            }

            return form;
        }

        private static void ReadFormParts(XElement root, FormInfo form, string extension)
        {
            foreach (var ds in Children(Child(root, "DataSources"), "AxFormDataSource"))
            {
                form.DataSources.Add(new FormDataSourceInfo
                {
                    Name = Value(ds, "Name"),
                    Table = Value(ds, "Table"),
                    JoinSource = Value(ds, "JoinSource"),
                    LinkType = Value(ds, "LinkType"),
                    Index = Value(ds, "Index"),
                    Extension = extension,
                });
            }

            foreach (var control in root.Descendants().Where(e => e.Name.LocalName == "AxFormControl" || e.Name.LocalName == "FormControl"))
            {
                var type = (string)control.Attribute(Xsi + "type") ?? string.Empty;
                if (type == "AxFormTabPageControl")
                {
                    form.TabPages++;
                }
                else if (type == "AxFormGridControl")
                {
                    form.Grids++;
                    var gridName = Value(control, "Name");
                    var gridSource = Value(control, "DataSource");
                    foreach (var column in control.Descendants().Where(e => e.Name.LocalName == "AxFormControl"))
                    {
                        var method = Value(column, "DataMethod");
                        if (!string.IsNullOrEmpty(method))
                        {
                            form.GridDataMethods.Add(new GridDataMethod
                            {
                                Grid = gridName,
                                Control = Value(column, "Name"),
                                DataSource = Value(column, "DataSource") ?? gridSource,
                                Method = method,
                                Extension = extension,
                            });
                        }
                    }
                }
            }
        }

        /// <summary>Element files of a model folder (<c>AxClass</c>, <c>AxForm</c>, …).</summary>
        public static IEnumerable<string> ElementFiles(ModelInfo model, string folder)
        {
            var dir = Path.Combine(model.Folder, folder);
            return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.xml") : Enumerable.Empty<string>();
        }

        private static string Value(XElement parent, string name)
        {
            var value = Child(parent, name)?.Value?.Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }

        private static XElement Child(XElement parent, string name) =>
            parent?.Elements().FirstOrDefault(e => e.Name.LocalName == name);

        private static IEnumerable<XElement> Children(XElement parent, string name) =>
            parent == null ? Enumerable.Empty<XElement>() : parent.Elements().Where(e => name == null || e.Name.LocalName == name);
    }
}
