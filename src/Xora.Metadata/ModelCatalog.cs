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

        public string DisplayName { get; set; }

        public string Publisher { get; set; }

        public int Layer { get; set; }

        /// <summary>Folder that holds the model's element folders (AxClass, AxTable, …).</summary>
        public string Folder { get; set; }

        /// <summary>The descriptor file (<c>&lt;package&gt;\Descriptor\&lt;model&gt;.xml</c>) the model was read from.</summary>
        public string DescriptorFile { get; set; }

        /// <summary><c>ModelModule</c> of the descriptor: the package (module) the model says it belongs to. Null when absent.</summary>
        public string ModelModule { get; set; }

        /// <summary><c>ModuleReferences</c>: packages this model compiles against, in descriptor order.</summary>
        public List<string> ModuleReferences { get; } = new List<string>();

        /// <summary><c>ModelReferences</c>: models this model references directly (usually nil in current descriptors).</summary>
        public List<string> ModelReferences { get; } = new List<string>();

        public bool IsMicrosoft => (Publisher ?? string.Empty).IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public sealed class PackageInfo
    {
        public string Name { get; set; }

        public string Root { get; set; }

        public List<ModelInfo> Models { get; } = new List<ModelInfo>();

        /// <summary>True when every model in the package is published by Microsoft.</summary>
        public bool IsMicrosoft => Models.Count > 0 && Models.All(m => m.IsMicrosoft);

        public bool IsTest =>
            Name.IndexOf("Test", StringComparison.OrdinalIgnoreCase) >= 0 ||
            Models.Any(m => (m.Name ?? string.Empty).IndexOf("Test", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    /// <summary>Something the catalog could not read or resolve (shown where coverage is partial).</summary>
    public sealed class CatalogIssue
    {
        public string File { get; set; }

        public string Package { get; set; }

        public string Message { get; set; }
    }

    /// <summary>
    /// Packages and models found under the metadata roots, read from <c>&lt;package&gt;\Descriptor\*.xml</c>.
    /// Scanning ~180 packages takes well under a second on the reference VM.
    /// <para>Verified descriptor shape (PU 10.0.x, <c>AxModelInfo</c>): <c>Name</c>, <c>DisplayName</c>, <c>Publisher</c>,
    /// <c>Layer</c>, <c>ModelModule</c> (owning package), <c>ModuleReferences/string</c> (referenced packages) and
    /// <c>ModelReferences</c> (nil on every descriptor of the reference VM, read when present).</para>
    /// </summary>
    public sealed class ModelCatalog : IModuleClassifier
    {
        private readonly Dictionary<string, PackageInfo> packages = new Dictionary<string, PackageInfo>(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyCollection<PackageInfo> Packages => packages.Values;

        /// <summary>The metadata roots the catalog was loaded from, in priority order (existing ones only).</summary>
        public List<string> Roots { get; } = new List<string>();

        /// <summary>Roots that were configured but do not exist.</summary>
        public List<string> MissingRoots { get; } = new List<string>();

        /// <summary>Unreadable descriptors and packages found in more than one root (the first root wins).</summary>
        public List<CatalogIssue> Issues { get; } = new List<CatalogIssue>();

        /// <summary>Package folders hidden by a package of the same name in an earlier root.</summary>
        public List<PackageInfo> Shadowed { get; } = new List<PackageInfo>();

        public DateTime LoadedUtc { get; private set; }

        public IEnumerable<ModelInfo> Models => packages.Values.SelectMany(p => p.Models);

        public static ModelCatalog Load(IEnumerable<string> roots)
        {
            var catalog = new ModelCatalog { LoadedUtc = DateTime.UtcNow };
            foreach (var root in roots ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(root))
                {
                    continue;
                }

                if (!Directory.Exists(root))
                {
                    catalog.MissingRoots.Add(root);
                    continue;
                }

                catalog.Roots.Add(root);
                IEnumerable<string> packageDirs;
                try
                {
                    packageDirs = Directory.EnumerateDirectories(root).ToList();
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    catalog.Issues.Add(new CatalogIssue { File = root, Message = "Metadata folder could not be listed: " + ex.Message });
                    continue;
                }

                foreach (var packageDir in packageDirs)
                {
                    var descriptorDir = Path.Combine(packageDir, "Descriptor");
                    if (!Directory.Exists(descriptorDir))
                    {
                        continue;
                    }

                    var name = Path.GetFileName(packageDir);
                    var package = new PackageInfo { Name = name, Root = root };
                    foreach (var descriptor in Directory.EnumerateFiles(descriptorDir, "*.xml"))
                    {
                        var model = ReadDescriptor(descriptor, packageDir, name, out var error);
                        if (model != null)
                        {
                            package.Models.Add(model);
                        }
                        else
                        {
                            catalog.Issues.Add(new CatalogIssue { File = descriptor, Package = name, Message = "Unreadable model descriptor: " + error });
                        }
                    }

                    if (catalog.packages.TryGetValue(name, out var first))
                    {
                        // First root wins (custom metadata is listed first); the other copy is reported, not merged.
                        catalog.Shadowed.Add(package);
                        catalog.Issues.Add(new CatalogIssue { File = packageDir, Package = name, Message = $"Package {name} also exists in {first.Root}; the copy in {first.Root} is used." });
                        continue;
                    }

                    catalog.packages[name] = package;
                }
            }

            return catalog;
        }

        public PackageInfo Find(string package) =>
            package != null && packages.TryGetValue(package, out var info) ? info : null;

        /// <summary>Models with this name (a model name is not guaranteed to be unique across packages).</summary>
        public IReadOnlyList<ModelInfo> FindModels(string modelName) =>
            Models.Where(m => string.Equals(m.Name, modelName, StringComparison.OrdinalIgnoreCase)).ToList();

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

        /// <summary>Reads one <c>AxModelInfo</c> descriptor. Returns null (with <paramref name="error"/>) when it cannot be read.</summary>
        public static ModelInfo ReadDescriptor(string file, string packageDir, string packageName, out string error)
        {
            error = null;
            try
            {
                var root = XDocument.Load(file).Root;
                if (root == null)
                {
                    error = "empty document";
                    return null;
                }

                string Value(string name) => root.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value?.Trim();
                List<string> Strings(string name) =>
                    root.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Elements()
                        .Select(e => e.Value.Trim()).Where(v => v.Length > 0).ToList() ?? new List<string>();

                var modelName = Value("Name") ?? Path.GetFileNameWithoutExtension(file);
                int.TryParse(Value("Layer"), out var layer);
                var model = new ModelInfo
                {
                    Package = packageName,
                    Name = modelName,
                    DisplayName = Value("DisplayName"),
                    Publisher = Value("Publisher"),
                    Layer = layer,
                    Folder = Path.Combine(packageDir, modelName),
                    DescriptorFile = file,
                    ModelModule = Value("ModelModule"),
                };
                model.ModuleReferences.AddRange(Strings("ModuleReferences"));
                model.ModelReferences.AddRange(Strings("ModelReferences"));
                return model;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Xml.XmlException)
            {
                error = ex.Message;
                return null; // unreadable descriptor: reported, not fatal
            }
        }
    }
}
