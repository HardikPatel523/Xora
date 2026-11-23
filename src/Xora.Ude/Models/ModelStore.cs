using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Xora.Ude.Pac;

namespace Xora.Ude.Models
{
    /// <summary>What an <c>.axmodel</c> file contains, read from its descriptor (<c>Static/&lt;Package&gt;/Descriptor/&lt;Model&gt;.xml</c>).</summary>
    public sealed class AxModelFileInfo
    {
        public string File { get; set; }

        public string Name { get; set; }

        public string DisplayName { get; set; }

        public string Package { get; set; }

        public string Publisher { get; set; }

        public string Version { get; set; }

        public int Layer { get; set; }
    }

    public sealed class ModelOperationException : Exception
    {
        public ModelOperationException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// Export, import and delete of models in this machine's metadata store with Microsoft's <c>ModelUtil.exe</c>
    /// (<c>PackagesLocalDirectory\Bin</c>; Microsoft Learn: "Export and import models"). Success is never taken from the
    /// exit code alone: ModelUtil returns 0 when it refuses to import over an existing model, so every operation is
    /// checked against the store afterwards (the model's descriptor file). Delete runs in ModelUtil's own console window,
    /// where the developer answers Microsoft's own "Are you sure (Y/N)" question; there is no supported way to skip it.
    /// </summary>
    public sealed class ModelStore
    {
        private readonly IProcessRunner runner;

        public ModelStore(IProcessRunner runner, string storePath)
        {
            this.runner = runner ?? throw new ArgumentNullException(nameof(runner));
            StorePath = storePath;
        }

        /// <summary>The metadata store (PackagesLocalDirectory).</summary>
        public string StorePath { get; }

        public string ModelUtil => Path.Combine(StorePath, "Bin", "ModelUtil.exe");

        public bool Available => !string.IsNullOrEmpty(StorePath) && File.Exists(ModelUtil);

        /// <summary>Descriptor of an installed model, or null.</summary>
        public string DescriptorOf(string model, string package) =>
            string.IsNullOrEmpty(package) ? null : Path.Combine(StorePath, package, "Descriptor", model + ".xml");

        /// <summary>Finds the package that holds <paramref name="model"/> by its descriptor file.</summary>
        public string FindPackage(string model)
        {
            if (!Directory.Exists(StorePath))
            {
                return null;
            }

            foreach (var package in Directory.EnumerateDirectories(StorePath))
            {
                if (File.Exists(Path.Combine(package, "Descriptor", model + ".xml")))
                {
                    return Path.GetFileName(package);
                }
            }

            return null;
        }

        /// <summary>Reads the model's identity from an <c>.axmodel</c> file without installing it. Public for tests.</summary>
        public static AxModelFileInfo ReadModelFile(string file)
        {
            try
            {
                using (var zip = ZipFile.OpenRead(file))
                {
                    var descriptor = zip.Entries.FirstOrDefault(e =>
                    {
                        var parts = e.FullName.Split('/');
                        return parts.Length == 4 && parts[0] == "Static" && parts[2] == "Descriptor" && parts[3].EndsWith(".xml", StringComparison.OrdinalIgnoreCase);
                    }) ?? throw new ModelOperationException("This file has no model descriptor; it is not an .axmodel file exported by ModelUtil.");
                    using (var stream = descriptor.Open())
                    {
                        var root = XDocument.Load(stream).Root;
                        string Value(string name) => root?.Elements().FirstOrDefault(x => x.Name.LocalName == name)?.Value;
                        var info = new AxModelFileInfo
                        {
                            File = file,
                            Name = Value("Name"),
                            DisplayName = Value("DisplayName"),
                            Package = Value("ModelModule") ?? descriptor.FullName.Split('/')[1],
                            Publisher = Value("Publisher"),
                            Version = string.Join(".", new[] { "VersionMajor", "VersionMinor", "VersionBuild", "VersionRevision" }.Select(v => Value(v) ?? "0")),
                            Layer = int.TryParse(Value("Layer"), out var layer) ? layer : 0,
                        };
                        if (!UdeValidation.IsModelName(info.Name) || !UdeValidation.IsModelName(info.Package))
                        {
                            throw new ModelOperationException("The model file's descriptor has no valid model or package name.");
                        }

                        return info;
                    }
                }
            }
            catch (InvalidDataException)
            {
                throw new ModelOperationException("This file is not an .axmodel file (not a readable archive).");
            }
            catch (System.Xml.XmlException ex)
            {
                throw new ModelOperationException("The model file's descriptor cannot be read: " + ex.Message);
            }
        }

        /// <summary>
        /// Files of the package's <c>bin</c> folder that another process holds open (typically the local AOS or batch
        /// service on a development VM). Deleting or replacing a built model while they are open can fail half-way.
        /// </summary>
        public List<string> LockedFiles(string package)
        {
            var locked = new List<string>();
            var bin = Path.Combine(StorePath, package ?? string.Empty, "bin");
            if (string.IsNullOrEmpty(package) || !Directory.Exists(bin))
            {
                return locked;
            }

            foreach (var file in Directory.EnumerateFiles(bin, "*.dll"))
            {
                try
                {
                    using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                    }
                }
                catch (IOException)
                {
                    locked.Add(Path.GetFileName(file));
                }
                catch (UnauthorizedAccessException)
                {
                    locked.Add(Path.GetFileName(file) + " (access denied)");
                }
            }

            return locked;
        }

        /// <summary><c>ModelUtil -export</c> into a folder Xora owns, then the file is moved to <paramref name="destinationFile"/>.</summary>
        public async Task<string> ExportAsync(string model, string destinationFile, Action<string> onLine, CancellationToken cancellationToken)
        {
            RequireTool();
            var temp = Path.Combine(Path.GetTempPath(), "xora-export-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(temp);
            try
            {
                var result = await Run(new[] { "-export", "-metadatastorepath=" + StorePath, "-modelname=" + model, "-outputpath=" + temp }, onLine, cancellationToken).ConfigureAwait(false);
                var produced = Directory.GetFiles(temp, "*.axmodel");
                if (result.ExitCode != 0 || produced.Length != 1)
                {
                    throw new ModelOperationException("Export failed: " + Last(result));
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destinationFile));
                if (File.Exists(destinationFile))
                {
                    File.Delete(destinationFile);
                }

                File.Move(produced[0], destinationFile);
                return destinationFile;
            }
            finally
            {
                TryDeleteFolder(temp);
            }
        }

        /// <summary><c>ModelUtil -import</c>. Refuses when the model exists (Microsoft: delete it first); verified by its descriptor.</summary>
        public async Task ImportAsync(AxModelFileInfo file, Action<string> onLine, CancellationToken cancellationToken)
        {
            RequireTool();
            if (FindPackage(file.Name) != null)
            {
                throw new ModelOperationException("The model " + file.Name + " is already installed. Replace it instead (Xora backs it up, deletes it, then imports).");
            }

            var result = await Run(new[] { "-import", "-metadatastorepath=" + StorePath, "-file=" + file.File }, onLine, cancellationToken).ConfigureAwait(false);
            var text = string.Join("\n", result.Lines);
            if (text.IndexOf("already exists", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                throw new ModelOperationException("ModelUtil did not import: a model with the same name already exists in the metadata store.");
            }

            if (result.ExitCode != 0 || !File.Exists(DescriptorOf(file.Name, file.Package)))
            {
                throw new ModelOperationException("Import failed: " + Last(result));
            }
        }

        /// <summary>
        /// <c>ModelUtil -delete</c> in its own console window: the developer answers ModelUtil's confirmation. Succeeds
        /// only when the model's descriptor is gone afterwards.
        /// </summary>
        public async Task DeleteAsync(string model, string package, CancellationToken cancellationToken)
        {
            RequireTool();
            var descriptor = DescriptorOf(model, package);
            if (descriptor == null || !File.Exists(descriptor))
            {
                throw new ModelOperationException("The model " + model + " is not installed in " + StorePath + ".");
            }

            await runner.RunAsync(
                new ProcessRequest
                {
                    FileName = ModelUtil,
                    Arguments = new[] { "-delete", "-metadatastorepath=" + StorePath, "-modelname=" + model },
                    Interactive = true,
                    Timeout = TimeSpan.FromMinutes(30),
                },
                null,
                cancellationToken).ConfigureAwait(false);

            if (File.Exists(descriptor))
            {
                throw new ModelOperationException("The model was not deleted (ModelUtil's confirmation was not answered with Y, or it failed). Nothing was changed by Xora.");
            }
        }

        private Task<ProcessResult> Run(IReadOnlyList<string> args, Action<string> onLine, CancellationToken cancellationToken) =>
            runner.RunAsync(new ProcessRequest { FileName = ModelUtil, Arguments = args, Timeout = TimeSpan.FromMinutes(30), WorkingDirectory = Path.GetDirectoryName(ModelUtil) }, onLine, cancellationToken);

        private void RequireTool()
        {
            if (!Available)
            {
                throw new ModelOperationException("ModelUtil.exe was not found in " + Path.Combine(StorePath ?? "?", "Bin") + ". Model management needs a development VM with the Finance and Operations tools.");
            }
        }

        private static string Last(ProcessResult result) =>
            result.Lines.LastOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? "exit code " + result.ExitCode;

        private static void TryDeleteFolder(string folder)
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
