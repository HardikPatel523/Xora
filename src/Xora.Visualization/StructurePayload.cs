using System.Collections.Generic;
using System.Linq;
using Xora.Core;

namespace Xora.Visualization
{
    /// <summary>Converts Structure Maps to the JSON shape consumed by web/app.js (<c>structure</c> and <c>structureCalls</c>).</summary>
    public static class StructurePayload
    {
        /// <summary>A whole map: the element card with its methods (and the calls of the selected method).</summary>
        public static Dictionary<string, object> Create(StructureMap map, string source = null) => new Dictionary<string, object>
        {
            ["type"] = "structure",
            ["focus"] = map.FocusId,
            ["selected"] = map.SelectedId,
            ["path"] = map.PathIds,
            ["root"] = Node(map.Root),
            ["elapsedMs"] = map.ElapsedMilliseconds,
            ["source"] = source,
            ["counters"] = map.Counters,
            ["notices"] = map.Notices.Select(n => new Dictionary<string, object> { ["level"] = n.Level.ToString().ToLowerInvariant(), ["text"] = n.Text }).ToList(),
        };

        /// <summary>The calls of one method, for the card instance that asked for them.</summary>
        public static Dictionary<string, object> Calls(int instance, StructureNode anchor, string error = null) => new Dictionary<string, object>
        {
            ["type"] = "structureCalls",
            ["instance"] = instance,
            ["anchor"] = anchor?.Id,
            ["items"] = (anchor?.Children ?? new List<StructureNode>()).Select(Node).ToList(),
            ["total"] = anchor?.ChildrenTotal ?? 0,
            ["note"] = anchor?.Note,
            ["error"] = error,
        };

        public static Dictionary<string, object> Node(StructureNode node) => new Dictionary<string, object>
        {
            ["id"] = node.Id,
            ["label"] = node.Label,
            ["owner"] = node.Owner,
            ["kind"] = node.Kind,
            ["elementKind"] = node.ElementKind,
            ["module"] = node.Module,
            ["custom"] = node.IsCustom,
            ["code"] = node.Code,
            ["codeLines"] = node.CodeLines,
            ["header"] = node.Header,
            ["access"] = node.Signature?.Access,
            ["modifiers"] = node.Signature?.Modifiers,
            ["returnType"] = node.Signature?.ReturnType,
            ["params"] = node.Signature?.Parameters,
            ["hasSource"] = node.HasSource,
            ["calls"] = node.Calls,
            ["line"] = node.Line,
            ["refs"] = node.References,
            ["note"] = node.Note,
            ["implements"] = node.ImplementsId,
            ["link"] = node.PathLink,
            ["total"] = node.ChildrenTotal,
            ["children"] = node.Children?.Select(Node).ToList(),
        };
    }
}
