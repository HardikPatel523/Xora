using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Xora.Core;

namespace Xora.Metadata
{
    /// <summary>
    /// Splits an element XML (current or historical) into parts whose history can be followed: methods and the
    /// declaration (X++ code), properties, and every named item of the element's collections — fields, field groups,
    /// indexes, relations, delete actions, data sources, form controls, … Non-code parts are rendered as readable
    /// "Property: value" lines so a diff shows exactly which property changed.
    /// </summary>
    public static class ElementPartReader
    {
        private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

        /// <summary>Parts of the element, by key. Returns an empty set for unreadable XML.</summary>
        public static IReadOnlyDictionary<string, ElementPart> Read(string xml, string elementPath)
        {
            var parts = new Dictionary<string, ElementPart>(StringComparer.OrdinalIgnoreCase);
            XElement root;
            try
            {
                root = XDocument.Parse(xml ?? string.Empty).Root;
            }
            catch (XmlException)
            {
                return parts;
            }

            if (root == null)
            {
                return parts;
            }

            void Add(ElementPart part)
            {
                if (!parts.ContainsKey(part.Key))
                {
                    part.Order = parts.Count;
                    parts[part.Key] = part;
                }
            }

            // X++ code: declaration and methods (incl. form data source, data field and control methods).
            var source = AxSourceReader.ReadElementSource(root, elementPath);
            if (source.Declaration != null)
            {
                Add(new ElementPart { Key = "Declaration", Category = "Declaration", Name = "Declaration", IsCode = true, Text = Normalize(source.Declaration) });
            }

            foreach (var method in source.Methods)
            {
                var path = ElementPath.Parse(method.Path);
                var owner = path.InnerOwnerName;
                Add(new ElementPart
                {
                    Key = method.Path,
                    Category = "Methods",
                    Name = owner == null ? method.Name : owner + "." + method.Name,
                    IsCode = true,
                    Text = Normalize(method.Source),
                });
            }

            // Properties: simple values directly on the element (Label, TableGroup, Extends, …).
            var properties = root.Elements().Where(e => !e.HasElements && e.Name.LocalName != "Name" && e.Value.Trim().Length > 0).ToList();
            if (properties.Count > 0)
            {
                Add(new ElementPart { Key = "Properties", Category = "Properties", Name = "Properties", Text = string.Join("\n", properties.Select(p => p.Name.LocalName + ": " + p.Value.Trim())) });
            }

            // Named items of the element's collections: Fields, FieldGroups, Indexes, Relations, DeleteActions, DataSources, …
            foreach (var collection in root.Elements().Where(e => e.HasElements && e.Name.LocalName != "SourceCode" && e.Name.LocalName != "Design"))
            {
                var items = collection.Elements().ToList();
                if (items.Count == 0 || !items.All(i => NameOf(i) != null))
                {
                    continue;
                }

                foreach (var item in items)
                {
                    Add(new ElementPart
                    {
                        Key = collection.Name.LocalName + "/" + NameOf(item),
                        Category = collection.Name.LocalName,
                        Name = NameOf(item),
                        Text = Render(item, skipNested: null),
                    });
                }
            }

            // Form controls anywhere in the design; a control's own text excludes its child controls.
            var design = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Design");
            if (design != null)
            {
                foreach (var control in design.Descendants().Where(e => e.Name.LocalName == "AxFormControl" && NameOf(e) != null))
                {
                    Add(new ElementPart { Key = "Controls/" + NameOf(control), Category = "Controls", Name = NameOf(control), Text = Render(control, skipNested: "Controls") });
                }

                var designProperties = design.Elements().Where(e => !e.HasElements).ToList();
                if (designProperties.Count > 0)
                {
                    Add(new ElementPart { Key = "Design", Category = "Design", Name = "Design properties", Text = string.Join("\n", designProperties.Select(p => p.Name.LocalName + ": " + p.Value.Trim())) });
                }
            }

            return parts;
        }

        private static string NameOf(XElement item)
        {
            var name = item.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value?.Trim();
            return string.IsNullOrEmpty(name) ? null : name;
        }

        /// <summary>Readable, stable text of an XML node: one "Property: value" line per value, nested items indented.</summary>
        public static string Render(XElement node, string skipNested)
        {
            var text = new StringBuilder();
            void Walk(XElement e, int depth)
            {
                foreach (var child in e.Elements())
                {
                    if (skipNested != null && child.Name.LocalName == skipNested)
                    {
                        continue;
                    }

                    var indent = new string(' ', depth * 2);
                    var type = (string)child.Attribute(Xsi + "type");
                    var label = child.Name.LocalName + (type != null ? " [" + type + "]" : string.Empty);
                    if (!child.HasElements)
                    {
                        text.Append(indent).Append(label).Append(": ").Append(child.Value.Trim()).Append('\n');
                    }
                    else
                    {
                        var name = NameOf(child);
                        text.Append(indent).Append(label).Append(name != null ? " " + name : string.Empty).Append('\n');
                        Walk(child, depth + 1);
                    }
                }
            }

            Walk(node, 0);
            return text.ToString().TrimEnd('\n');
        }

        private static string Normalize(string code) => (code ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Trim('\n');
    }
}
