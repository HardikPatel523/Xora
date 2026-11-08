using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xora.Core;

namespace Xora.Metadata
{
    public sealed class ModelInfo
    {
        public string Package { get; set; }

        public string Name { get; set; }

        public string Publisher { get; set; }

        public int Layer { get; set; }

        /// <summary>Folder that holds the model's element folders (AxClass, AxTable, …).</summary>
        public string Folder { get; set; }
    }

    public sealed class PackageInfo
    {
        public string Name { get; set; }

        public string Root { get; set; }

        public List<ModelInfo> Models { get; } = new List<ModelInfo>();

        /// <summary>True when every model in the package is published by Microsoft.</summary>
        public bool IsMicrosoft => Models.Count > 0 && Models.All(m => (m.Publisher ?? string.Empty).IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0);

        public bool IsTest =>
            Name.IndexOf("Test", StringComparison.OrdinalIgnoreCase) >= 0 ||
            Models.Any(m => (m.Name ?? string.Empty).IndexOf("Test", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    /// <summary>
    /// Packages and models found under the metadata roots, read from <c>&lt;package&gt;\Descriptor\*.xml</c>.
    /// Scanning ~180 packages takes well under a second on the reference VM.
    /// </summary>
    public sealed class ModelCatalog : IModuleClassifier
    {
        private readonly Dictionary<string, PackageInfo> packages = new Dictionary<string, PackageInfo>(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyCollection<PackageInfo> Packages => packages.Values;

        public static ModelCatalog Load(IEnumerable<string> roots)
        {
            var catalog = new ModelCatalog();
            foreach (var root in roots.Where(Directory.Exists))
            {
                foreach (var packageDir in Directory.EnumerateDirectories(root))
                {
                    var descriptorDir = Path.Combine(packageDir, "Descriptor");
                    if (!Directory.Exists(descriptorDir))
                    {
                        continue;
                    }

                    var name = Path.GetFileName(packageDir);
                    if (catalog.packages.ContainsKey(name))
                    {
                        continue; // first root wins (custom metadata is listed first)
                    }

                    var package = new PackageInfo { Name = name, Root = root };
                    foreach (var descriptor in Directory.EnumerateFiles(descriptorDir, "*.xml"))
                    {
                        var model = ReadDescriptor(descriptor, packageDir, name);
                        if (model != null)
                        {
                            package.Models.Add(model);
                        }
                    }

                    catalog.packages[name] = package;
                }
            }

            return catalog;
        }

        public PackageInfo Find(string package) =>
            package != null && packages.TryGetValue(package, out var info) ? info : null;

        /// <summary>Custom = known package not published by Microsoft. Unknown packages are treated as Microsoft.</summary>
        public bool IsCustom(string module)
        {
            var package = Find(module);
            return package != null && !package.IsMicrosoft;
        }

        public bool IsTest(string module)
        {
            var package = Find(module);
            return package != null ? package.IsTest : (module ?? string.Empty).IndexOf("Test", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static ModelInfo ReadDescriptor(string file, string packageDir, string packageName)
        {
            try
            {
                var root = XDocument.Load(file).Root;
                string Value(string name) => root?.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value?.Trim();
                var modelName = Value("Name") ?? Path.GetFileNameWithoutExtension(file);
                int.TryParse(Value("Layer"), out var layer);
                return new ModelInfo
                {
                    Package = packageName,
                    Name = modelName,
                    Publisher = Value("Publisher"),
                    Layer = layer,
                    Folder = Path.Combine(packageDir, modelName),
                };
            }
            catch (Exception)
            {
                return null; // unreadable descriptor: ignore the model rather than fail discovery
            }
        }
    }
}
