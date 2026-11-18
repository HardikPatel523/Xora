using System.Collections.Generic;
using System.Linq;
using Xora.Core;

namespace Xora.Visualization
{
    /// <summary>A part of an element that can be analysed on its own: a method, field or enum value.</summary>
    public sealed class ImpactTargetOption
    {
        /// <summary>Impact target id, e.g. <c>/Tables/CustTable/Fields/AccountNum</c>.</summary>
        public string Id { get; set; }

        /// <summary><c>Methods</c>, <c>Fields</c> or <c>EnumValues</c>.</summary>
        public string Category { get; set; }

        public string Name { get; set; }
    }

    /// <summary>Converts an Impact Analysis to the JSON shape consumed by web/app.js (<c>impact</c>).</summary>
    public static class ImpactPayload
    {
        public static Dictionary<string, object> Create(ImpactResult result, string elementId, IReadOnlyList<ImpactTargetOption> targets, string source = null) =>
            new Dictionary<string, object>
            {
                ["type"] = "impact",
                ["target"] = result.TargetId,
                ["targetKind"] = result.TargetKind,
                ["label"] = result.TargetLabel,
                ["owner"] = result.TargetOwner,
                ["partType"] = result.TargetPartType,
                ["element"] = elementId,
                ["found"] = result.Found,
                ["truncated"] = result.Truncated,
                ["depthLimited"] = result.DepthLimited,
                ["depth"] = result.DepthReached,
                ["hiddenTests"] = result.HiddenTests,
                ["elapsedMs"] = result.ElapsedMilliseconds,
                ["source"] = source,
                ["notices"] = result.Notices.Select(n => new Dictionary<string, object> { ["level"] = n.Level.ToString().ToLowerInvariant(), ["text"] = n.Text }).ToList(),
                ["targets"] = (targets ?? new ImpactTargetOption[0]).Select(t => new Dictionary<string, object> { ["id"] = t.Id, ["category"] = t.Category, ["name"] = t.Name }).ToList(),
                ["items"] = result.Items.Select(Item).ToList(),
            };

        /// <summary>An error reply for the target the page asked for.</summary>
        public static Dictionary<string, object> Error(string targetId, string error) => new Dictionary<string, object>
        {
            ["type"] = "impact",
            ["target"] = targetId,
            ["error"] = error,
            ["items"] = new object[0],
            ["targets"] = new object[0],
            ["notices"] = new object[0],
        };

        private static Dictionary<string, object> Item(ImpactItem item) => new Dictionary<string, object>
        {
            ["id"] = item.Id,
            ["kind"] = item.Kind,
            ["label"] = item.Label,
            ["owner"] = item.Owner,
            ["elementKind"] = item.ElementKind,
            ["module"] = item.Module,
            ["custom"] = item.IsCustom,
            ["depth"] = item.Depth,
            ["via"] = item.ViaId,
            ["rel"] = item.Relation,
            ["detail"] = item.Detail,
            ["conf"] = item.Confidence.ToString().ToLowerInvariant(),
            ["refs"] = item.References,
            ["line"] = item.Line,
            ["entry"] = item.EntryKind,
            ["entryNote"] = item.EntryNote,
            ["note"] = item.Note,
            ["more"] = item.NotFollowed,
            ["possible"] = item.Possible,
        };
    }
}
