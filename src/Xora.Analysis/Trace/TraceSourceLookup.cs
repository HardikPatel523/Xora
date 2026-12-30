using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xora.Core;
using Xora.Metadata;

namespace Xora.Analysis.Trace
{
    /// <summary>A traced method matched to the local metadata.</summary>
    public sealed class TraceMethodSource
    {
        /// <summary>Cross-reference style path used for navigation, e.g. <c>/Forms/F/Controls/C/Methods/modified</c>.</summary>
        public string Path { get; set; }

        /// <summary>The method's X++ source from the local metadata (may differ from the traced build).</summary>
        public string Source { get; set; }

        public string Package { get; set; }

        public string Model { get; set; }
    }

    /// <summary>Finds a traced method's source in the local metadata; null when it is not installed here.</summary>
    public interface ITraceSourceLookup
    {
        TraceMethodSource Find(string traceMethodName, string traceSourcePath);
    }

    /// <summary>
    /// Matches traced methods to local metadata using the source path the trace records
    /// (<c>xppSource://Source/Model\AxForm_X.xpp</c>: element kind and name) and the method name
    /// (<c>Form+Control::method</c>: nested owner and method). Results are cached.
    /// </summary>
    public sealed class MetadataTraceSourceLookup : ITraceSourceLookup
    {
        private readonly AxMetadataRepository repository;
        private readonly Dictionary<string, TraceMethodSource> cache = new Dictionary<string, TraceMethodSource>(StringComparer.Ordinal);
        private readonly Dictionary<string, ElementSource> elements = new Dictionary<string, ElementSource>(StringComparer.OrdinalIgnoreCase);

        public MetadataTraceSourceLookup(AxMetadataRepository repository)
        {
            this.repository = repository ?? throw new ArgumentNullException(nameof(repository));
        }

        public TraceMethodSource Find(string traceMethodName, string traceSourcePath)
        {
            var key = traceMethodName + "\u0001" + traceSourcePath;
            lock (cache)
            {
                if (cache.TryGetValue(key, out var hit))
                {
                    return hit;
                }
            }

            TraceMethodSource result = null;
            try
            {
                lock (elements)
                {
                    result = FindCore(traceMethodName, traceSourcePath);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Xml.XmlException)
            {
                result = null;
            }

            lock (cache)
            {
                cache[key] = result;
            }

            return result;
        }

        /// <summary>Splits <c>Element+Inner::method</c> (or <c>Element::method</c>, <c>Element.method</c>) into its parts.</summary>
        public static (string Element, string Inner, string Method)? SplitName(string traceMethodName)
        {
            if (string.IsNullOrEmpty(traceMethodName))
            {
                return null;
            }

            var name = traceMethodName;
            const string Prefix = "Dynamics.AX.Application.";
            if (name.StartsWith(Prefix, StringComparison.Ordinal))
            {
                name = name.Substring(Prefix.Length);
            }

            var split = name.LastIndexOf("::", StringComparison.Ordinal);
            var width = 2;
            if (split <= 0)
            {
                split = name.LastIndexOf('.');
                width = 1;
            }

            if (split <= 0 || split + width >= name.Length)
            {
                return null;
            }

            var owner = name.Substring(0, split);
            var method = name.Substring(split + width);
            var plus = owner.IndexOf('+');
            var element = plus > 0 ? owner.Substring(0, plus) : owner;
            var inner = plus > 0 ? owner.Substring(owner.LastIndexOf('+') + 1) : null;

            // Generated namespaces: form classes are traced as Forms.CustTable(+Control)::method.
            var dot = element.LastIndexOf('.');
            if (dot >= 0 && dot < element.Length - 1)
            {
                element = element.Substring(dot + 1);
            }

            return element.Length == 0 ? ((string, string, string)?)null : (element, inner, method);
        }

        private TraceMethodSource FindCore(string traceMethodName, string traceSourcePath)
        {
            var parts = SplitName(traceMethodName);
            if (parts == null)
            {
                return null;
            }

            var (elementName, inner, methodName) = parts.Value;
            var fromPath = EtlTraceIndexer.ElementFromSourcePath(traceSourcePath);
            var kinds = fromPath != null && string.Equals(fromPath.Value.Name, elementName, StringComparison.OrdinalIgnoreCase)
                ? new[] { ElementKinds.ByKind(fromPath.Value.Kind) }
                : new[] { "Class", "Table", "Form", "View", "Map", "DataEntityView" }.Select(ElementKinds.ByKind).ToArray();
            foreach (var kind in kinds.Where(k => k != null))
            {
                var location = repository.Find(kind.AotFolder, elementName);
                if (location == null)
                {
                    continue;
                }

                var root = "/" + kind.CodeRoot + "/" + location.Name;
                if (!elements.TryGetValue(location.File, out var source))
                {
                    source = AxSourceReader.ReadElementSource(location.File, root);
                    elements[location.File] = source;
                }

                var method = source.Methods.FirstOrDefault(m =>
                    string.Equals(m.Name, methodName, StringComparison.OrdinalIgnoreCase) &&
                    (inner == null
                        ? m.Path.Equals(root + "/Methods/" + m.Name, StringComparison.OrdinalIgnoreCase)
                        : m.Path.EndsWith("/" + inner + "/Methods/" + m.Name, StringComparison.OrdinalIgnoreCase)));
                if (method != null)
                {
                    return new TraceMethodSource { Path = method.Path, Source = method.Source, Package = location.Package, Model = location.Model };
                }
            }

            return null;
        }
    }
}
