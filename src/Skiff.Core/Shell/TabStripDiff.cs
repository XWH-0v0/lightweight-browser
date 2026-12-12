namespace Skiff.Core.Shell;

/// <summary>Kind of one incremental tab-strip reconciliation operation.</summary>
public enum TabStripOpKind
{
    /// <summary>Remove the tab with <see cref="TabStripOp.TabId"/> (Index unused).</summary>
    Remove,

    /// <summary>Insert a new row for <see cref="TabStripOp.TabId"/> at <see cref="TabStripOp.Index"/>.</summary>
    Insert,

    /// <summary>Move the existing row for <see cref="TabStripOp.TabId"/> to <see cref="TabStripOp.Index"/>.</summary>
    Move,
}

/// <summary>
/// One reconciliation operation. Ops are applied in order to the live row
/// list; <paramref name="Index"/> is the position in the list as it stands
/// when the op is applied (-1 for <see cref="TabStripOpKind.Remove"/>).
/// </summary>
public sealed record TabStripOp(TabStripOpKind Kind, string TabId, int Index = -1);

/// <summary>
/// Pure reconciliation for the tab strip: given the currently rendered tab ids
/// and the desired ones, produce the minimal Remove/Insert/Move sequence that
/// transforms the former into the latter. Surviving tabs are never rebuilt —
/// the shell updates their view-model properties in place, so a frequent
/// <c>TabsChanged</c> burst (SPA URL/title changes) costs no container
/// regeneration.
/// </summary>
public static class TabStripDiff
{
    /// <summary>
    /// Computes the ops. Duplicate ids are not expected (tab ids are GUIDs);
    /// the algorithm treats the lists as sets with order.
    /// </summary>
    public static IReadOnlyList<TabStripOp> Compute(
        IReadOnlyList<string> current,
        IReadOnlyList<string> desired)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(desired);

        var desiredSet = new HashSet<string>(desired, StringComparer.Ordinal);
        var ops = new List<TabStripOp>();

        // 1. Close: every rendered tab missing from the desired list.
        foreach (var id in current)
        {
            if (!desiredSet.Contains(id))
            {
                ops.Add(new TabStripOp(TabStripOpKind.Remove, id));
            }
        }

        // 2. Align the survivors with the desired order, inserting new tabs.
        var surviving = current.Where(desiredSet.Contains).ToList();
        for (var i = 0; i < desired.Count; i++)
        {
            var target = desired[i];
            if (i < surviving.Count && string.Equals(surviving[i], target, StringComparison.Ordinal))
            {
                continue;
            }

            var from = surviving.IndexOf(target);
            if (from > i)
            {
                ops.Add(new TabStripOp(TabStripOpKind.Move, target, i));
                surviving.RemoveAt(from);
                surviving.Insert(i, target);
            }
            else
            {
                // from < 0: a brand-new tab; from == i cannot happen (checked
                // above), and from < i would mean a duplicate id.
                ops.Add(new TabStripOp(TabStripOpKind.Insert, target, i));
                surviving.Insert(i, target);
            }
        }

        return ops;
    }
}
