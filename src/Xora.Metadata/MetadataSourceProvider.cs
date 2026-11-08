using System;
using System.Collections.Concurrent;
using System.IO;
using System.Xml;
using Xora.Core;

namespace Xora.Metadata
{
    /// <summary>
    /// Reads element source code (declaration and methods) from element XML files for Structure Map code previews.
    /// Parsed files are cached and re-read when the file changes.
    /// </summary>
    public sealed class MetadataSourceProvider : IMethodSourceProvider
    {
        private const int CacheSize = 96;

        private readonly ElementFileLocator locator;
        private readonly ConcurrentDictionary<string, CacheEntry> cache = new ConcurrentDictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);

        public MetadataSourceProvider(ElementFileLocator locator)
        {
            this.locator = locator ?? throw new ArgumentNullException(nameof(locator));
        }

        public ElementSource GetElementSource(ElementPath path, string module)
        {
            if (path == null || ElementKinds.ByCodeRoot(path.Root)?.HasCode != true)
            {
                return null;
            }

            var file = locator.Find(path, module);
            if (file == null)
            {
                return null;
            }

            try
            {
                var stamp = File.GetLastWriteTimeUtc(file);
                if (cache.TryGetValue(file, out var entry) && entry.Stamp == stamp)
                {
                    return entry.Source;
                }

                var source = AxSourceReader.ReadElementSource(file, path.ElementRootPath);
                if (cache.Count >= CacheSize)
                {
                    cache.Clear();
                }

                cache[file] = new CacheEntry(stamp, source);
                return source;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is XmlException)
            {
                return null;
            }
        }

        private sealed class CacheEntry
        {
            public CacheEntry(DateTime stamp, ElementSource source)
            {
                Stamp = stamp;
                Source = source;
            }

            public DateTime Stamp { get; }

            public ElementSource Source { get; }
        }
    }
}
