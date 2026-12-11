namespace Skiff.Core.Memory;

/// <summary>
/// Attributes shared-environment process memory to tabs.
/// Owned processes come from <see cref="SetFrameMap"/>; their private bytes come
/// from a caller-supplied snapshot. A mapped pid that is absent from the
/// snapshot contributes zero (it may have exited between the two observations).
/// </summary>
public sealed class TabMemoryAggregator
{
    private IReadOnlyDictionary<string, IReadOnlyList<int>> _tabToPids =
        new Dictionary<string, IReadOnlyList<int>>();

    /// <summary>
    /// Replaces the tab → owning-process-id map. Pids are matched against the
    /// <see cref="ProcessSample"/> list passed to <see cref="TabBytes"/>.
    /// </summary>
    public void SetFrameMap(IReadOnlyDictionary<string, IReadOnlyList<int>> tabToPids)
    {
        ArgumentNullException.ThrowIfNull(tabToPids);
        _tabToPids = tabToPids;
    }

    /// <summary>
    /// Sum of <see cref="ProcessSample.PrivateBytes"/> over the processes mapped
    /// to <paramref name="tabId"/>. Pids missing from <paramref name="latest"/>
    /// count as zero. An unmapped tab id yields zero.
    /// </summary>
    public long TabBytes(string tabId, IReadOnlyList<ProcessSample> latest)
    {
        ArgumentNullException.ThrowIfNull(tabId);
        ArgumentNullException.ThrowIfNull(latest);

        if (!_tabToPids.TryGetValue(tabId, out var ownedPids))
        {
            return 0;
        }

        var bytesByPid = new Dictionary<int, long>();
        foreach (var sample in latest)
        {
            bytesByPid[sample.Pid] = sample.PrivateBytes;
        }

        long total = 0;
        foreach (var pid in ownedPids)
        {
            if (bytesByPid.TryGetValue(pid, out var privateBytes))
            {
                total += privateBytes;
            }
        }

        return total;
    }

    /// <summary>
    /// True when <paramref name="pid"/> is mapped to two or more tabs. A shared
    /// pid is still counted fully into each owning tab's <see cref="TabBytes"/>;
    /// the flag only tells callers that attribution overlaps.
    /// </summary>
    public bool IsSharedPid(int pid)
    {
        var owningTabs = 0;

        foreach (var ownedPids in _tabToPids.Values)
        {
            foreach (var ownedPid in ownedPids)
            {
                if (ownedPid != pid)
                {
                    continue;
                }

                owningTabs++;
                break;
            }

            if (owningTabs >= 2)
            {
                return true;
            }
        }

        return false;
    }
}
