using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xora.Core;

namespace Xora.Analysis
{
    /// <summary>
    /// Fills <see cref="GraphNode.Access"/> for method nodes from their element source files. Files are read in parallel,
    /// one per element; the source provider caches parsed files, so later maps are fast.
    /// </summary>
    internal static class AccessResolver
    {
        public static void Apply(IEnumerable<GraphNode> nodes, IMethodSourceProvider sources, CancellationToken cancellationToken)
        {
            if (sources == null)
            {
                return;
            }

            var groups = nodes
                .Where(n => n.Kind == "method" && n.Access == null && ElementPath.TryParse(n.Id, out var p) && p.IsMethod)
                .GroupBy(n => ElementPath.Parse(n.Id).ElementRootPath + "|" + n.Module, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (groups.Count == 0)
            {
                return;
            }

            var options = new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancellationToken };
            Parallel.ForEach(groups, options, group =>
            {
                var first = group.First();
                var element = ElementPath.Parse(ElementPath.Parse(first.Id).ElementRootPath);
                var source = sources.GetElementSource(element, first.Module);
                if (source == null)
                {
                    return;
                }

                var byPath = source.Methods
                    .GroupBy(m => m.Path, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().Source, StringComparer.OrdinalIgnoreCase);
                foreach (var node in group)
                {
                    if (byPath.TryGetValue(node.Id, out var code))
                    {
                        node.Access = MethodSignature.Parse(code)?.Access ?? string.Empty;
                    }
                }
            });
        }
    }
}
