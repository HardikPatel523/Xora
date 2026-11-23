using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using Xora.Metadata;

namespace Xora.Ude.Workspace
{
    /// <summary>A model that can be deployed, with what was found about it.</summary>
    public sealed class ModelCandidate
    {
        public string Name { get; set; }

        public string DisplayName { get; set; }

        /// <summary>Package (module) that holds the model (<c>ModelModule</c>).</summary>
        public string Package { get; set; }

        public string Publisher { get; set; }

        public bool IsCustom { get; set; }

        /// <summary>D365 projects of the open solution that belong to this model.</summary>
        public List<string> Projects { get; set; } = new List<string>();

        public string ProjectFile { get; set; }

        /// <summary>Every D365 project file of the open solution that belongs to this model.</summary>
        public List<string> ProjectFiles { get; set; } = new List<string>();

        public string DescriptorFile { get; set; }

        /// <summary>Custom packages this model's package references (must already be on the target, or deployed with it).</summary>
        public List<string> CustomDependencies { get; set; } = new List<string>();

        /// <summary>Referenced packages that are not installed on this machine.</summary>
        public List<string> MissingDependencies { get; set; } = new List<string>();

        /// <summary>X++ solution folder (with <c>.erp/xpp.json</c>) that lists this model, when found.</summary>
        public string SolutionRoot { get; set; }

        /// <summary>Most recent deployable ZIPs found for this model (solution <c>bin</c> folder), newest first.</summary>
        public List<string> Packages { get; set; } = new List<string>();

        /// <summary>The compiled binaries of the models package on this machine, when the model is installed.</summary>
        public Packaging.InstalledPackageInfo Installed { get; set; }
    }

    public sealed class WorkspaceSnapshot
    {
        public List<ModelCandidate> Models { get; set; } = new List<ModelCandidate>();

        /// <summary>Model of the active D365 project (context-aware default), when known.</summary>
        public string ActiveModel { get; set; }

        public string ActiveProjectFile { get; set; }

        public string SourceCommit { get; set; }

        public List<string> Notes { get; set; } = new List<string>();

        public DateTime ScannedUtc { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Finds deployable models: the open solution's D365 projects (<c>.rnrproj</c> <c>Model</c>), the installed custom
    /// model descriptors (dependencies, package names), X++ solution folders (<c>.erp/xpp.json</c>, needed by
    /// <c>pac package compile</c>) and recent package ZIPs. Read-only; descriptors are read once per refresh.
    /// </summary>
    public static class ModelDiscovery
    {
        public static WorkspaceSnapshot Discover(IReadOnlyList<string> projectFiles, string activeProjectFile, ModelCatalog catalog, string solutionFolder)
        {
            var snapshot = new WorkspaceSnapshot { ActiveProjectFile = activeProjectFile };
            var byName = new Dictionary<string, ModelCandidate>(StringComparer.OrdinalIgnoreCase);

            ModelCandidate Get(string name)
            {
                if (!byName.TryGetValue(name, out var candidate))
                {
                    candidate = new ModelCandidate { Name = name, DisplayName = name, IsCustom = true };
                    byName[name] = candidate;
                }

                return candidate;
            }

            foreach (var file in (projectFiles ?? new string[0]).Where(f => !string.IsNullOrEmpty(f)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var project = D365ProjectFile.Load(file);
                    if (!UdeValidation.IsModelName(project.Model))
                    {
                        continue;
                    }

                    var candidate = Get(project.Model);
                    candidate.Projects.Add(project.ProjectName ?? Path.GetFileNameWithoutExtension(file));
                    candidate.ProjectFiles.Add(file);
                    if (candidate.ProjectFile == null || string.Equals(file, activeProjectFile, StringComparison.OrdinalIgnoreCase))
                    {
                        candidate.ProjectFile = file;
                    }

                    if (string.Equals(file, activeProjectFile, StringComparison.OrdinalIgnoreCase))
                    {
                        snapshot.ActiveModel = project.Model;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Xml.XmlException)
                {
                    snapshot.Notes.Add("Project " + Path.GetFileName(file) + " could not be read: " + ex.Message);
                }
            }

            if (catalog != null)
            {
                foreach (var model in catalog.Models.Where(m => !m.IsMicrosoft && UdeValidation.IsModelName(m.Name)))
                {
                    var candidate = Get(model.Name);
                    candidate.DisplayName = string.IsNullOrEmpty(model.DisplayName) ? model.Name : model.DisplayName;
                    candidate.Package = model.ModelModule ?? model.Package;
                    candidate.Publisher = model.Publisher;
                    candidate.DescriptorFile = model.DescriptorFile;
                    var owner = catalog.Find(candidate.Package);
                    if (owner != null && candidate.Installed == null)
                    {
                        candidate.Installed = Packaging.InstalledModelPackager.Inspect(owner.Root, owner.Name, owner.Models.Select(x => x.Folder).Where(f => !string.IsNullOrEmpty(f)).ToList());
                    }
                    foreach (var reference in model.ModuleReferences.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        if (string.Equals(reference, candidate.Package, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var package = catalog.Find(reference);
                        if (package == null)
                        {
                            candidate.MissingDependencies.Add(reference);
                        }
                        else if (!package.IsMicrosoft)
                        {
                            candidate.CustomDependencies.Add(reference);
                        }
                    }
                }
            }

            // X++ solution folders: near the projects and the solution.
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var start in (projectFiles ?? new string[0]).Select(Path.GetDirectoryName).Concat(new[] { solutionFolder }).Where(d => !string.IsNullOrEmpty(d)))
            {
                var root = FindSolutionRoot(start, 4);
                if (root != null)
                {
                    roots.Add(root);
                }
            }

            foreach (var root in roots)
            {
                foreach (var model in ReadSolutionModels(root))
                {
                    if (!UdeValidation.IsModelName(model))
                    {
                        continue;
                    }

                    var candidate = Get(model);
                    candidate.SolutionRoot = candidate.SolutionRoot ?? root;
                }

                var bin = Path.Combine(root, "bin");
                if (Directory.Exists(bin))
                {
                    foreach (var zip in Directory.GetFiles(bin, "*.zip", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).Take(20))
                    {
                        var owner = byName.Values.FirstOrDefault(c => Path.GetFileNameWithoutExtension(zip).IndexOf(c.Name, StringComparison.OrdinalIgnoreCase) >= 0 && c.SolutionRoot == root);
                        owner?.Packages.Add(zip);
                    }
                }
            }

            snapshot.Models = byName.Values
                .OrderByDescending(m => string.Equals(m.Name, snapshot.ActiveModel, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(m => m.Projects.Count > 0)
                .ThenByDescending(m => m.SolutionRoot != null)
                .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            snapshot.SourceCommit = ReadCommit(activeProjectFile ?? solutionFolder);
            return snapshot;
        }

        /// <summary>Walks up from <paramref name="start"/> looking for <c>.erp/xpp.json</c>.</summary>
        public static string FindSolutionRoot(string start, int levels)
        {
            var dir = start;
            for (var i = 0; i <= levels && !string.IsNullOrEmpty(dir); i++)
            {
                if (File.Exists(Path.Combine(dir, ".erp", "xpp.json")))
                {
                    return dir;
                }

                dir = Path.GetDirectoryName(dir);
            }

            return null;
        }

        /// <summary>
        /// Model names in <c>.erp/xpp.json</c>. The file's schema is not published, so this reads leniently: strings, or
        /// objects with a <c>name</c>, under any <c>models</c> key. Public for tests.
        /// </summary>
        public static List<string> ReadSolutionModels(string root)
        {
            var result = new List<string>();
            try
            {
                var json = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 }.DeserializeObject(File.ReadAllText(Path.Combine(root, ".erp", "xpp.json")));
                Collect(json, false, result);
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is InvalidOperationException || ex is UnauthorizedAccessException)
            {
            }

            return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static void Collect(object node, bool inModels, List<string> result)
        {
            switch (node)
            {
                case Dictionary<string, object> map:
                    if (inModels)
                    {
                        var name = map.FirstOrDefault(p => string.Equals(p.Key, "name", StringComparison.OrdinalIgnoreCase) || string.Equals(p.Key, "model", StringComparison.OrdinalIgnoreCase)).Value as string;
                        if (name != null)
                        {
                            result.Add(name);
                        }
                    }

                    foreach (var pair in map)
                    {
                        Collect(pair.Value, string.Equals(pair.Key, "models", StringComparison.OrdinalIgnoreCase), result);
                    }

                    break;
                case object[] list:
                    foreach (var item in list)
                    {
                        if (inModels && item is string s)
                        {
                            result.Add(s);
                        }
                        else
                        {
                            Collect(item, inModels, result);
                        }
                    }

                    break;
                case System.Collections.ArrayList arrayList:
                    Collect(arrayList.ToArray(), inModels, result);
                    break;
            }
        }

        /// <summary>The current commit of the repository that contains <paramref name="path"/>, read from <c>.git</c> files (no process). Public for tests.</summary>
        public static string ReadCommit(string path)
        {
            try
            {
                var dir = File.Exists(path) ? Path.GetDirectoryName(path) : path;
                for (var i = 0; i < 12 && !string.IsNullOrEmpty(dir); i++)
                {
                    var git = Path.Combine(dir, ".git");
                    if (File.Exists(git))
                    {
                        // Worktree / submodule: "gitdir: <path>"
                        var pointer = File.ReadAllText(git).Trim();
                        if (pointer.StartsWith("gitdir:", StringComparison.Ordinal))
                        {
                            git = Path.GetFullPath(Path.Combine(dir, pointer.Substring(7).Trim()));
                        }
                    }

                    if (Directory.Exists(git))
                    {
                        var head = File.ReadAllText(Path.Combine(git, "HEAD")).Trim();
                        if (!head.StartsWith("ref:", StringComparison.Ordinal))
                        {
                            return IsHash(head) ? head : null;
                        }

                        var reference = head.Substring(4).Trim();
                        var loose = Path.Combine(git, reference.Replace('/', Path.DirectorySeparatorChar));
                        if (File.Exists(loose))
                        {
                            var value = File.ReadAllText(loose).Trim();
                            return IsHash(value) ? value : null;
                        }

                        var packed = Path.Combine(git, "packed-refs");
                        if (File.Exists(packed))
                        {
                            foreach (var line in File.ReadLines(packed))
                            {
                                if (line.EndsWith(" " + reference, StringComparison.Ordinal))
                                {
                                    var value = line.Substring(0, line.IndexOf(' '));
                                    return IsHash(value) ? value : null;
                                }
                            }
                        }

                        return null;
                    }

                    dir = Path.GetDirectoryName(dir);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
            }

            return null;
        }

        private static bool IsHash(string value) => value != null && value.Length == 40 && value.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));
    }
}
