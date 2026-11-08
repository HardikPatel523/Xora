using System.Collections.Generic;
using System.Linq;
using Xora.Core;

namespace Xora.Analysis
{
    /// <summary>Module ids ranked first (custom code) or excluded (test models), and module names by id.</summary>
    internal sealed class ModuleContext
    {
        private readonly Dictionary<short, string> names;

        public ModuleContext(IEnumerable<XRefModule> modules, IModuleClassifier classifier)
        {
            names = modules.ToDictionary(m => m.Id, m => m.Name);
            Preferred = names.Where(p => classifier.IsCustom(p.Value)).Select(p => p.Key).ToList();
            Excluded = names.Where(p => classifier.IsTest(p.Value)).Select(p => p.Key).ToList();
        }

        private ModuleContext(Dictionary<short, string> names, IReadOnlyCollection<short> preferred)
        {
            this.names = names;
            Preferred = preferred;
            Excluded = new short[0];
        }

        public IReadOnlyCollection<short> Preferred { get; }

        public IReadOnlyCollection<short> Excluded { get; }

        public string Name(short id) => names.TryGetValue(id, out var name) ? name : null;

        public ModuleContext WithoutExclusions() => new ModuleContext(names, Preferred);
    }
}
