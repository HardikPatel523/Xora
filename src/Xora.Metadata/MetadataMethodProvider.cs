using System;
using System.Collections.Generic;
using Xora.Core;

namespace Xora.Metadata
{
    /// <summary>Reads method names from element XML so Xora can tell when cross-reference data is stale.</summary>
    public sealed class MetadataMethodProvider : ISourceMethodProvider
    {
        private readonly ElementFileLocator locator;

        public MetadataMethodProvider(ElementFileLocator locator)
        {
            this.locator = locator ?? throw new ArgumentNullException(nameof(locator));
        }

        public IReadOnlyList<string> GetMethodNames(ElementPath path, string module) => Read(path, module, AxSourceReader.GetMethodNames);

        public IReadOnlyList<string> GetMethodNamesWithCalls(ElementPath path, string module) => Read(path, module, AxSourceReader.GetMethodNamesWithCalls);

        private IReadOnlyList<string> Read(ElementPath path, string module, Func<string, IReadOnlyList<string>> reader)
        {
            // Only root-level methods of classes and tables are compared; nested form members are skipped.
            if (path.InnerSegments.Count > 0 || (path.ElementKind != "Class" && path.ElementKind != "Table"))
            {
                return null;
            }

            var file = locator.Find(path, module);
            return file == null ? null : reader(file);
        }
    }
}

