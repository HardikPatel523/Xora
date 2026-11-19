using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace Xora.Metadata
{
    /// <summary>An element listed in a D365 project (<c>&lt;Content Include="AxClass\MyClass" /&gt;</c>).</summary>
    public sealed class ProjectElement
    {
        /// <summary>AOT folder, e.g. <c>AxClass</c>, <c>AxTableExtension</c>.</summary>
        public string Folder { get; set; }

        /// <summary>Element name, e.g. <c>MyClass</c> or <c>CustTable.MyModel</c>.</summary>
        public string Name { get; set; }

        public override string ToString() => Folder + "\\" + Name;
    }

    /// <summary>
    /// Reads a Dynamics 365 F&amp;O project file (<c>*.rnrproj</c>): the <c>Model</c> property names the model the project
    /// belongs to, and each <c>Content</c> item names an element (<c>AxClass\Name</c>). Only the file is read; the project
    /// system is not used.
    /// </summary>
    public sealed class D365ProjectFile
    {
        public string File { get; private set; }

        public string ProjectName { get; private set; }

        /// <summary>The <c>Model</c> property, or null when the project does not name one.</summary>
        public string Model { get; private set; }

        public List<ProjectElement> Elements { get; } = new List<ProjectElement>();

        /// <summary>D365 F&amp;O projects are <c>*.rnrproj</c> (verified on the reference VM's solutions).</summary>
        public static bool IsD365Project(string file) =>
            file != null && string.Equals(Path.GetExtension(file), ".rnrproj", StringComparison.OrdinalIgnoreCase);

        public static D365ProjectFile Load(string file) => Parse(XDocument.Load(file), file);

        /// <summary>Parses project XML. Public for tests.</summary>
        public static D365ProjectFile Parse(XDocument document, string file)
        {
            var result = new D365ProjectFile { File = file, ProjectName = file == null ? null : Path.GetFileNameWithoutExtension(file) };
            var root = document.Root;
            if (root == null)
            {
                return result;
            }

            result.Model = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "Model" && e.Parent?.Name.LocalName == "PropertyGroup")?.Value?.Trim();
            if (string.IsNullOrEmpty(result.Model))
            {
                result.Model = null;
            }

            foreach (var item in root.Descendants().Where(e => e.Name.LocalName == "Content" || e.Name.LocalName == "None"))
            {
                var include = ((string)item.Attribute("Include") ?? string.Empty).Replace('/', '\\').Trim();
                var slash = include.IndexOf('\\');
                if (slash <= 0 || slash == include.Length - 1 || !include.StartsWith("Ax", StringComparison.Ordinal))
                {
                    continue;
                }

                var name = include.Substring(slash + 1);
                if (name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                {
                    name = name.Substring(0, name.Length - 4);
                }

                if (name.IndexOf('\\') < 0)
                {
                    result.Elements.Add(new ProjectElement { Folder = include.Substring(0, slash), Name = name });
                }
            }

            return result;
        }
    }
}
