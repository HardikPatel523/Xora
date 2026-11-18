using System.Collections.Generic;

namespace Xora.Core
{
    /// <summary>The outcome of an Impact Analysis.</summary>
    public sealed class ImpactResult
    {
        public string TargetId { get; set; }

        /// <summary><c>method</c>, <c>field</c>, <c>enumValue</c> or <c>element</c>.</summary>
        public string TargetKind { get; set; }

        public string TargetLabel { get; set; }

        public string TargetOwner { get; set; }

        /// <summary>For a part target: its readable type, e.g. <c>field group</c>, <c>control</c>, <c>data source</c>.</summary>
        public string TargetPartType { get; set; }

        /// <summary>False when the target is not in the cross-reference database.</summary>
        public bool Found { get; set; }

        /// <summary>Affected items, nearest first. The target itself is not included.</summary>
        public List<ImpactItem> Items { get; } = new List<ImpactItem>();

        public List<Notice> Notices { get; } = new List<Notice>();

        /// <summary>True when a limit stopped the analysis before every dependent was collected.</summary>
        public bool Truncated { get; set; }

        /// <summary>True when dependents exist beyond the depth limit.</summary>
        public bool DepthLimited { get; set; }

        public int DepthReached { get; set; }

        /// <summary>Tests in test models that reference the dependents but are hidden (Tools › Options › Xora).</summary>
        public int HiddenTests { get; set; }

        public long ElapsedMilliseconds { get; set; }
    }

    /// <summary>One affected method, field or element.</summary>
    public sealed class ImpactItem
    {
        public string Id { get; set; }

        /// <summary><c>method</c>, <c>field</c>, <c>enumValue</c> or <c>element</c>.</summary>
        public string Kind { get; set; }

        public string Label { get; set; }

        public string Owner { get; set; }

        public string ElementKind { get; set; }

        public string Module { get; set; }

        public bool IsCustom { get; set; }

        /// <summary>Levels from the target (1 = uses the target directly).</summary>
        public int Depth { get; set; }

        /// <summary>The item (or target) this one was reached from; following ViaId back explains why it is affected.</summary>
        public string ViaId { get; set; }

        /// <summary>How this item uses <see cref="ViaId"/>: <c>calls</c>, <c>uses</c>, <c>field type</c>, <c>wrapped by</c>, …</summary>
        public string Relation { get; set; }

        /// <summary>Location inside a metadata element (data source, control, mapped field, …).</summary>
        public string Detail { get; set; }

        public Confidence Confidence { get; set; }

        /// <summary>Recorded references to <see cref="ViaId"/>.</summary>
        public int References { get; set; }

        /// <summary>First line of the reference in this item's X++ code (0 for metadata).</summary>
        public int Line { get; set; }

        /// <summary>Entry-point kind (<c>menuItem</c>, <c>form</c>, <c>entity</c>, <c>service</c>, <c>batch</c>, <c>report</c>, <c>workflow</c>, <c>test</c>) or null.</summary>
        public string EntryKind { get; set; }

        /// <summary>Entry-point detail, e.g. the menu items that open a form or the batch base class.</summary>
        public string EntryNote { get; set; }

        /// <summary>Why a derived item is affected (CoC, event handler, batch framework).</summary>
        public string Note { get; set; }

        /// <summary>Dependents of this item that were not listed because of the per-item limit.</summary>
        public int NotFollowed { get; set; }

        /// <summary>
        /// True when the item is reached only through a call to a base or interface method (dispatch): it is affected only
        /// if that call runs on an object of the changed class at runtime.
        /// </summary>
        public bool Possible { get; set; }

        /// <summary>True when this item's own dependents were followed.</summary>
        public bool Follow { get; set; } = true;
    }
}
