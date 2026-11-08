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
