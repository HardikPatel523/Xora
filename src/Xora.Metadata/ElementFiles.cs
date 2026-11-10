using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xora.Core;

namespace Xora.Metadata
{
    /// <summary>Locates element XML files (e.g. <c>…\ApplicationSuite\Foundation\AxClass\SalesFormLetter.xml</c>).</summary>
    public sealed class ElementFileLocator
    {
        private readonly ModelCatalog catalog;
        private readonly ConcurrentDictionary<string, string> cache = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public ElementFileLocator(ModelCatalog catalog)
        {
            this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        }

        public static string FolderFor(string elementKind) =>
            ElementKinds.ByKind(elementKind)?.AotFolder;

        /// <summary>Finds the XML file of the element that owns <paramref name="path"/>. Returns null if not found.</summary>
        public string Find(ElementPath path, string module)
        {
            var folder = FolderFor(path.ElementKind);
            if (folder == null)
            {
                return null;
            }

            var key = module + "|" + folder + "|" + path.ElementName;
            return cache.GetOrAdd(key, _ => Search(folder, path.ElementName, module));
        }

        private string Search(string folder, string elementName, string module)
        {
            var fileName = elementName + ".xml";
            var preferred = catalog.Find(module);
            var candidates = preferred != null
                ? new[] { preferred }.Concat(catalog.Packages.Where(p => p != preferred))
                : catalog.Packages;

            foreach (var package in candidates)
            {
                foreach (var model in package.Models)
                {
                    var file = Path.Combine(model.Folder, folder, fileName);
                    if (File.Exists(file))
                    {
                        return file;
                    }
                }
            }

            return null;
        }
    }

    /// <summary>Reads method names straight from element XML (used to detect stale cross-reference data).</summary>
    public static class AxSourceReader
    {
        private static readonly System.Text.RegularExpressions.Regex CallInBody =
            new System.Text.RegularExpressions.Regex(@"\{[\s\S]*?(\w\s*\(|::)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>
        /// Root-level methods whose body contains a call. The cross-reference database only records methods that take
        /// part in a reference (verified: empty methods such as <c>displayProgress() { }</c> have no Names row), so only
        /// these are expected to appear there.
        /// </summary>
        public static IReadOnlyList<string> GetMethodNamesWithCalls(string xmlFile)
        {
            var root = XDocument.Load(xmlFile).Root;
            var methods = root?.Elements().FirstOrDefault(e => e.Name.LocalName == "SourceCode")
                ?.Elements().FirstOrDefault(e => e.Name.LocalName == "Methods");
            if (methods == null)
            {
                return Array.Empty<string>();
            }

            return methods.Elements()
                .Where(e => e.Name.LocalName == "Method")
                .Where(e => CallInBody.IsMatch(e.Elements().FirstOrDefault(n => n.Name.LocalName == "Source")?.Value ?? string.Empty))
                .Select(e => e.Elements().FirstOrDefault(n => n.Name.LocalName == "Name")?.Value?.Trim())
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList();
        }

        /// <summary>
        /// Declaration and method source of an element file. Besides root methods (<c>SourceCode/Methods</c>) it reads
        /// form data source, data source field and control methods, with the cross-reference paths
        /// (<c>/Forms/F/DataSources/DS/Methods/m</c>, <c>/Forms/F/DataSources/DS/DataFields/F/Methods/m</c>,
        /// <c>/Forms/F/Controls/C/Methods/m</c>).
        /// </summary>
        /// <param name="xmlFile">The element XML file.</param>
        /// <param name="elementPath">Root path of the element, e.g. <c>/Classes/SalesFormLetter</c>.</param>
        public static ElementSource ReadElementSource(string xmlFile, string elementPath)
        {
            var source = ReadElementSource(XDocument.Load(xmlFile).Root, elementPath);
            source.File = xmlFile;
            return source;
        }

        /// <summary>Same as <see cref="ReadElementSource(string, string)"/> for an already parsed element (e.g. a historical version).</summary>
        public static ElementSource ReadElementSource(XElement root, string elementPath)
        {
            var code = Child(root, "SourceCode");
            var methods = new List<MethodSource>();
            var declaration = Child(code, "Declaration")?.Value;
            foreach (var method in Children(Child(code, "Methods"), "Method"))
            {
                var name = Child(method, "Name")?.Value?.Trim();
                var source = Child(method, "Source")?.Value;
                if (string.Equals(name, "classDeclaration", StringComparison.OrdinalIgnoreCase))
                {
                    declaration = declaration ?? source; // forms keep their declaration as a method
                    continue;
                }

                AddMethod(methods, elementPath, name, source);
            }

            foreach (var dataSource in Children(Child(code, "DataSources"), "DataSource"))
            {
                var owner = elementPath + "/DataSources/" + Child(dataSource, "Name")?.Value?.Trim();
                AddMethods(methods, owner, Child(dataSource, "Methods"));
                foreach (var field in Children(Child(dataSource, "Fields"), "Field"))
                {
                    var fieldName = (Child(field, "DataField") ?? Child(field, "Name"))?.Value?.Trim();
                    // Verified in DYNAMICSXREFDB: /Forms/CustTable/DataSources/CustTable/DataFields/BankAccount/Methods/modified
                    AddMethods(methods, owner + "/DataFields/" + fieldName, Child(field, "Methods"));
                }
            }

            foreach (var control in Children(Child(code, "DataControls"), "Control"))
            {
                AddMethods(methods, elementPath + "/Controls/" + Child(control, "Name")?.Value?.Trim(), Child(control, "Methods"));
            }

            return new ElementSource { Declaration = declaration, Methods = methods };
        }

        private static void AddMethods(List<MethodSource> methods, string owner, XElement container)
        {
            foreach (var method in Children(container, "Method"))
            {
                AddMethod(methods, owner, Child(method, "Name")?.Value?.Trim(), Child(method, "Source")?.Value);
            }
        }

        private static void AddMethod(List<MethodSource> methods, string owner, string name, string source)
        {
            var path = owner + "/Methods/" + name;
            if (!string.IsNullOrEmpty(name) && ElementPath.IsValid(path))
            {
                methods.Add(new MethodSource { Path = path, Name = name, Source = source ?? string.Empty });
            }
        }

        private static XElement Child(XElement parent, string name) =>
            parent?.Elements().FirstOrDefault(e => e.Name.LocalName == name);

        private static IEnumerable<XElement> Children(XElement parent, string name) =>
            parent == null ? Enumerable.Empty<XElement>() : parent.Elements().Where(e => e.Name.LocalName == name);

        /// <summary>Root-level method names of a class/table XML file (<c>SourceCode/Methods/Method/Name</c>).</summary>
        public static IReadOnlyList<string> GetMethodNames(string xmlFile)
        {
            var root = XDocument.Load(xmlFile).Root;
            var methods = root?.Elements().FirstOrDefault(e => e.Name.LocalName == "SourceCode")
                ?.Elements().FirstOrDefault(e => e.Name.LocalName == "Methods");
            if (methods == null)
            {
                return Array.Empty<string>();
            }

            return methods.Elements()
                .Where(e => e.Name.LocalName == "Method")
                .Select(e => e.Elements().FirstOrDefault(n => n.Name.LocalName == "Name")?.Value?.Trim())
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList();
        }
    }
}
