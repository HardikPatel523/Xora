using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Xora.Ude.Packaging
{
    /// <summary>
    /// The runtime content of an installed package, staged as the build drop Microsoft's packaging expects
    /// (<c>New-XppRuntimePackage -packageDrop</c>). On a build agent the drop is the build output; on a development VM the
    /// package folder is also a workspace, and Microsoft's runtime packaging zips every top-level folder that is not a
    /// model, <c>Descriptor</c> or <c>XppMetadata</c>. The drop leaves out what is never runtime content:
    /// <list type="bullet">
    /// <item>folders whose name starts with '.' (source control and tools: <c>.git</c>, <c>.vs</c>, <c>.claude</c>);</item>
    /// <item>folders holding Visual Studio solutions or projects (<c>Projects</c>, <c>VisualStudioProjects</c>, a solution
    /// saved next to the model), whose deep paths also break ModelUtil when it unpacks the package under %TEMP%;</item>
    /// <item>the model folders (metadata source), as Microsoft's packaging does.</item>
    /// </list>
    /// Files are hard-linked when the drop is on the same volume (no copy, and deleting the drop never touches the
    /// package), else copied.
    /// </summary>
    public static class RuntimeDrop
    {
        /// <summary>Visual Studio solution and project files: a folder that holds one is a workspace, not runtime content.</summary>
        public static readonly string[] ProjectPatterns = { "*.sln", "*.rnrproj", "*.csproj", "*.vbproj", "*.dynamicsproj" };

        /// <summary>Top-level files Microsoft's runtime packaging takes (<c>$filetypesIncluded</c> in CreatePackage.psm1).</summary>
        public static readonly string[] FilePatterns = { "*.config", "filelocations.xml", "*.xref" };

        /// <summary>
        /// Stages the runtime content of <paramref name="packageFolder"/> in <paramref name="dropFolder"/> (created, replaced
        /// if it exists) and returns the names of the top-level folders left out because they are not runtime content.
        /// </summary>
        public static List<string> Stage(string packageFolder, string dropFolder)
        {
            if (!Directory.Exists(packageFolder))
            {
                throw new PackagingException("The package folder " + packageFolder + " does not exist.");
            }

            if (Directory.Exists(dropFolder))
            {
                Directory.Delete(dropFolder, true);
            }

            Directory.CreateDirectory(dropFolder);
            var models = ModelFolders(packageFolder);
            var left = new List<string>();
            foreach (var folder in Directory.GetDirectories(packageFolder).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(folder);
                if (models.Contains(name) || string.Equals(name, "XppMetadata", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (IsWorkspaceFolder(folder))
                {
                    left.Add(name);
                    continue;
                }

                // Microsoft's packaging writes into the drop's AdditionalFiles: a copy, so it never writes through a link.
                CopyTree(folder, Path.Combine(dropFolder, name), link: !string.Equals(name, "AdditionalFiles", StringComparison.OrdinalIgnoreCase));
            }

            foreach (var file in FilePatterns.SelectMany(p => Directory.GetFiles(packageFolder, p)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!file.EndsWith(".delete", StringComparison.OrdinalIgnoreCase))
                {
                    LinkOrCopy(file, Path.Combine(dropFolder, Path.GetFileName(file)), link: true);
                }
            }

            return left;
        }

        /// <summary>Deletes a staged drop; failures are ignored (it is in a folder Xora owns and is replaced next time).</summary>
        public static void Remove(string dropFolder)
        {
            try
            {
                if (Directory.Exists(dropFolder))
                {
                    Directory.Delete(dropFolder, true);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
            }
        }

        /// <summary>True for a top-level folder that is not runtime content. Public for tests.</summary>
        public static bool IsWorkspaceFolder(string folder)
        {
            if (Path.GetFileName(folder).StartsWith(".", StringComparison.Ordinal) || (File.GetAttributes(folder) & FileAttributes.Hidden) != 0)
            {
                return true;
            }

            try
            {
                return ProjectPatterns.Any(p => Directory.EnumerateFiles(folder, p, SearchOption.AllDirectories).Any());
            }
            catch (PathTooLongException)
            {
                // Paths over the Windows limit cannot be packaged either; only workspaces nest that deep.
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>The package's model folders: the names of its descriptors.</summary>
        private static HashSet<string> ModelFolders(string packageFolder)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var descriptors = Path.Combine(packageFolder, "Descriptor");
            if (Directory.Exists(descriptors))
            {
                foreach (var file in Directory.GetFiles(descriptors, "*.xml"))
                {
                    names.Add(Path.GetFileNameWithoutExtension(file));
                }
            }

            return names;
        }

        private static void CopyTree(string source, string destination, bool link)
        {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(source))
            {
                LinkOrCopy(file, Path.Combine(destination, Path.GetFileName(file)), link);
            }

            foreach (var folder in Directory.GetDirectories(source))
            {
                // A junction or symbolic link is not followed: it is not content of this package.
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0)
                {
                    CopyTree(folder, Path.Combine(destination, Path.GetFileName(folder)), link);
                }
            }
        }

        private static void LinkOrCopy(string source, string destination, bool link)
        {
            if (!link || !NativeMethods.CreateHardLink(destination, source, IntPtr.Zero))
            {
                File.Copy(source, destination, true);
            }
        }

        private static class NativeMethods
        {
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
        }
    }
}
