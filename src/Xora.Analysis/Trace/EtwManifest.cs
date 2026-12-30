using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;

namespace Xora.Analysis.Trace
{
    /// <summary>Field types of an instrumentation manifest template that the decoder can walk.</summary>
    public enum EtwFieldType
    {
        Unsupported,
        UnicodeString,
        AnsiString,
        Int8,
        UInt8,
        Int16,
        UInt16,
        Int32,
        UInt32,
        Int64,
        UInt64,
        Pointer,
        Float,
        Double,
        Boolean,
        Guid,
        FileTime,
        SystemTime,
        Binary,
    }

    public sealed class EtwField
    {
        public string Name { get; set; }

        public EtwFieldType Type { get; set; }

        /// <summary>Fixed length (Binary), or -1 when <see cref="LengthField"/> names the field holding it.</summary>
        public int Length { get; set; }

        public int LengthField { get; set; } = -1;
    }

    /// <summary>The payload layout of one event (provider, id, version) from a manifest template.</summary>
    public sealed class EtwEventLayout
    {
        public string Provider { get; set; }

        public string Name { get; set; }

        public List<EtwField> Fields { get; } = new List<EtwField>();

        public int IndexOf(string field) => Fields.FindIndex(f => string.Equals(f.Name, field, StringComparison.Ordinal));
    }

    /// <summary>Byte range of one decoded field inside a payload.</summary>
    public struct EtwFieldSpan
    {
        public int Offset;
        public int Length;
    }

    /// <summary>
    /// Event layouts read from the instrumentation manifests (<c>*.man</c>) that ship with the AOS
    /// (<c>…\AOSService\webroot\bin\Monitoring</c>). Payloads are decoded field by field from these templates; nothing is
    /// bundled with Xora and no Microsoft decoding library is used.
    /// </summary>
    public sealed class EtwManifest
    {
        private const string EventsNamespace = "http://schemas.microsoft.com/win/2004/08/events";
        private readonly Dictionary<(Guid, ushort, byte), EtwEventLayout> layouts = new Dictionary<(Guid, ushort, byte), EtwEventLayout>();
        private readonly Dictionary<(Guid, ushort), EtwEventLayout> anyVersion = new Dictionary<(Guid, ushort), EtwEventLayout>();

        public List<string> Files { get; } = new List<string>();

        public int EventCount => layouts.Count;

        /// <summary>Loads the given providers (by name) from every manifest in <paramref name="folder"/>.</summary>
        public static EtwManifest Load(string folder, ICollection<string> providers)
        {
            var manifest = new EtwManifest();
            if (!Directory.Exists(folder))
            {
                return manifest;
            }

            foreach (var file in Directory.GetFiles(folder, "*.man"))
            {
                try
                {
                    var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
                    var doc = new XmlDocument { XmlResolver = null };
                    using (var reader = XmlReader.Create(file, settings))
                    {
                        doc.Load(reader);
                    }

                    if (manifest.Add(doc, providers) > 0)
                    {
                        manifest.Files.Add(file);
                    }
                }
                catch (Exception ex) when (ex is XmlException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    // An unreadable manifest only matters if it holds a provider we need; the caller reports missing providers.
                }
            }

            return manifest;
        }

        /// <summary>Adds the providers of an already parsed manifest (also used by tests). Returns the number of events added.</summary>
        public int Add(XmlDocument doc, ICollection<string> providers)
        {
            var ns = new XmlNamespaceManager(doc.NameTable);
            ns.AddNamespace("e", EventsNamespace);
            var added = 0;
            foreach (XmlElement provider in doc.SelectNodes("//e:provider", ns))
            {
                var providerName = provider.GetAttribute("name");
                if (providers != null && !providers.Contains(providerName) || !Guid.TryParse(provider.GetAttribute("guid"), out var guid))
                {
                    continue;
                }

                var templates = new Dictionary<string, List<EtwField>>(StringComparer.Ordinal);
                foreach (XmlElement template in provider.SelectNodes("e:templates/e:template", ns))
                {
                    var fields = new List<EtwField>();
                    foreach (XmlElement data in template.SelectNodes("e:data", ns))
                    {
                        var field = new EtwField { Name = data.GetAttribute("name"), Type = TypeOf(data.GetAttribute("inType")) };
                        if (data.HasAttribute("count"))
                        {
                            field.Type = EtwFieldType.Unsupported; // arrays are not used by the events Xora reads
                        }

                        var length = data.GetAttribute("length");
                        if (length.Length > 0)
                        {
                            if (int.TryParse(length, out var fixedLength))
                            {
                                field.Length = fixedLength;
                            }
                            else
                            {
                                field.Length = -1;
                                field.LengthField = fields.FindIndex(f => f.Name == length);
                                if (field.LengthField < 0)
                                {
                                    field.Type = EtwFieldType.Unsupported;
                                }
                            }
                        }

                        fields.Add(field);
                    }

                    templates[template.GetAttribute("tid")] = fields;
                }

                foreach (XmlElement e in provider.SelectNodes("e:events/e:event", ns))
                {
                    if (!ushort.TryParse(e.GetAttribute("value"), out var id))
                    {
                        continue;
                    }

                    byte.TryParse(e.GetAttribute("version"), out var version);
                    var layout = new EtwEventLayout { Provider = providerName, Name = e.GetAttribute("symbol") };
                    if (layout.Name.Length == 0)
                    {
                        layout.Name = "Event" + id;
                    }

                    var templateId = e.GetAttribute("template");
                    if (templateId.Length > 0 && templates.TryGetValue(templateId, out var templateFields))
                    {
                        layout.Fields.AddRange(templateFields);
                    }

                    layouts[(guid, id, version)] = layout;
                    if (!anyVersion.TryGetValue((guid, id), out var existing) || version == 0)
                    {
                        anyVersion[(guid, id)] = layout;
                    }

                    added++;
                }
            }

            return added;
        }

        public EtwEventLayout Find(Guid provider, ushort id, byte version) =>
            layouts.TryGetValue((provider, id, version), out var layout) ? layout : anyVersion.TryGetValue((provider, id), out layout) ? layout : null;

        /// <summary>Finds an event by provider and symbol name; returns its id.</summary>
        public (Guid Provider, ushort Id, EtwEventLayout Layout)? FindByName(string provider, string symbol)
        {
            foreach (var pair in layouts)
            {
                if (pair.Value.Provider == provider && pair.Value.Name == symbol)
                {
                    return (pair.Key.Item1, pair.Key.Item2, pair.Value);
                }
            }

            return null;
        }

        /// <summary>
        /// Walks the payload and records where each field up to <paramref name="lastNeeded"/> starts and ends.
        /// Returns false when the payload is shorter than the template or uses a type the decoder cannot walk.
        /// </summary>
        public static unsafe bool Locate(EtwEventLayout layout, byte* data, int length, EtwFieldSpan[] spans, int lastNeeded)
        {
            var offset = 0;
            var fields = layout.Fields;
            var count = Math.Min(fields.Count, lastNeeded + 1);
            for (var i = 0; i < count; i++)
            {
                var field = fields[i];
                int size;
                switch (field.Type)
                {
                    case EtwFieldType.UnicodeString:
                        {
                            var end = offset;
                            while (end + 1 < length && (data[end] != 0 || data[end + 1] != 0))
                            {
                                end += 2;
                            }

                            if (end + 1 >= length)
                            {
                                // Unterminated last string: take the rest of the payload.
                                spans[i] = new EtwFieldSpan { Offset = offset, Length = Math.Max(0, length - offset) & ~1 };
                                offset = length;
                                continue;
                            }

                            spans[i] = new EtwFieldSpan { Offset = offset, Length = end - offset };
                            offset = end + 2;
                            continue;
                        }

                    case EtwFieldType.AnsiString:
                        {
                            var end = offset;
                            while (end < length && data[end] != 0)
                            {
                                end++;
                            }

                            spans[i] = new EtwFieldSpan { Offset = offset, Length = end - offset };
                            offset = Math.Min(length, end + 1);
                            continue;
                        }

                    case EtwFieldType.Int8:
                    case EtwFieldType.UInt8:
                        size = 1;
                        break;
                    case EtwFieldType.Int16:
                    case EtwFieldType.UInt16:
                        size = 2;
                        break;
                    case EtwFieldType.Int32:
                    case EtwFieldType.UInt32:
                    case EtwFieldType.Float:
                    case EtwFieldType.Boolean:
                        size = 4;
                        break;
                    case EtwFieldType.Int64:
                    case EtwFieldType.UInt64:
                    case EtwFieldType.Pointer:
                    case EtwFieldType.Double:
                    case EtwFieldType.FileTime:
                        size = 8;
                        break;
                    case EtwFieldType.Guid:
                    case EtwFieldType.SystemTime:
                        size = 16;
                        break;
                    case EtwFieldType.Binary:
                        size = field.LengthField >= 0 ? (int)ReadInteger(fields[field.LengthField].Type, data + spans[field.LengthField].Offset) : field.Length;
                        if (size < 0)
                        {
                            return false;
                        }

                        break;
                    default:
                        return false;
                }

                if (offset + size > length)
                {
                    return false;
                }

                spans[i] = new EtwFieldSpan { Offset = offset, Length = size };
                offset += size;
            }

            return count == lastNeeded + 1;
        }

        public static unsafe string ReadString(EtwEventLayout layout, int field, byte* data, EtwFieldSpan[] spans)
        {
            var span = spans[field];
            if (span.Length <= 0)
            {
                return string.Empty;
            }

            return layout.Fields[field].Type == EtwFieldType.AnsiString
                ? Encoding.ASCII.GetString(data + span.Offset, span.Length)
                : new string((char*)(data + span.Offset), 0, span.Length / 2);
        }

        /// <summary>Reads an integer, boolean or floating-point field as a double; strings are parsed (invariant culture).</summary>
        public static unsafe double ReadNumber(EtwEventLayout layout, int field, byte* data, EtwFieldSpan[] spans)
        {
            var type = layout.Fields[field].Type;
            var p = data + spans[field].Offset;
            switch (type)
            {
                case EtwFieldType.Double:
                    return *(double*)p;
                case EtwFieldType.Float:
                    return *(float*)p;
                case EtwFieldType.UnicodeString:
                case EtwFieldType.AnsiString:
                    return double.TryParse(ReadString(layout, field, data, spans), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
                default:
                    return ReadInteger(type, p);
            }
        }

        public static unsafe Guid ReadGuid(EtwEventLayout layout, int field, byte* data, EtwFieldSpan[] spans) =>
            layout.Fields[field].Type == EtwFieldType.Guid ? *(Guid*)(data + spans[field].Offset) : Guid.Empty;

        private static unsafe long ReadInteger(EtwFieldType type, byte* p)
        {
            switch (type)
            {
                case EtwFieldType.Int8: return *(sbyte*)p;
                case EtwFieldType.UInt8: return *p;
                case EtwFieldType.Int16: return *(short*)p;
                case EtwFieldType.UInt16: return *(ushort*)p;
                case EtwFieldType.Int32: return *(int*)p;
                case EtwFieldType.UInt32: return *(uint*)p;
                case EtwFieldType.Boolean: return *(int*)p != 0 ? 1 : 0;
                case EtwFieldType.Int64: return *(long*)p;
                case EtwFieldType.UInt64:
                case EtwFieldType.Pointer:
                case EtwFieldType.FileTime: return (long)*(ulong*)p;
                default: return 0;
            }
        }

        private static EtwFieldType TypeOf(string inType)
        {
            switch (inType.StartsWith("win:", StringComparison.Ordinal) ? inType.Substring(4) : inType)
            {
                case "UnicodeString": return EtwFieldType.UnicodeString;
                case "AnsiString": return EtwFieldType.AnsiString;
                case "Int8": return EtwFieldType.Int8;
                case "UInt8": return EtwFieldType.UInt8;
                case "Int16": return EtwFieldType.Int16;
                case "UInt16": return EtwFieldType.UInt16;
                case "Int32": return EtwFieldType.Int32;
                case "UInt32":
                case "HexInt32": return EtwFieldType.UInt32;
                case "Int64": return EtwFieldType.Int64;
                case "UInt64":
                case "HexInt64": return EtwFieldType.UInt64;
                case "Pointer": return EtwFieldType.Pointer;
                case "Float": return EtwFieldType.Float;
                case "Double": return EtwFieldType.Double;
                case "Boolean": return EtwFieldType.Boolean;
                case "GUID": return EtwFieldType.Guid;
                case "FILETIME": return EtwFieldType.FileTime;
                case "SYSTEMTIME": return EtwFieldType.SystemTime;
                case "Binary": return EtwFieldType.Binary;
                default: return EtwFieldType.Unsupported;
            }
        }

        /// <summary>The providers the execution tree needs.</summary>
        public static readonly string[] XoraProviders = { "Microsoft-Dynamics-AX-XppExecutionTraces", "Microsoft-Dynamics-AX-ExecutionTraces" };

        /// <summary>Folders that usually hold the AOS manifests.</summary>
        public static IEnumerable<string> DefaultFolders()
        {
            foreach (var drive in new[] { "C", "K", "J", "D", "E", "F" })
            {
                yield return drive + @":\AOSService\webroot\bin\Monitoring";
            }
        }

        public static string FindDefaultFolder(string overrideFolder) =>
            !string.IsNullOrWhiteSpace(overrideFolder) ? overrideFolder.Trim() : DefaultFolders().FirstOrDefault(f => File.Exists(Path.Combine(f, "DynamicsAXXppExecutionTraces.man")));
    }
}
