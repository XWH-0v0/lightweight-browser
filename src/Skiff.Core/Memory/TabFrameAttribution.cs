namespace Skiff.Core.Memory;

/// <summary>
/// One renderer process observed in a snapshot, with the frame ids it currently
/// hosts (its own main frame plus any iframes/workers parked in the same
/// process). Supplied by <c>ProcessAccounting</c> from
/// <c>CoreWebView2ProcessExtendedInfo.AssociatedFrameInfos</c>.
/// </summary>
/// <param name="Pid">Operating-system process id.</param>
/// <param name="FrameIds">Frame ids hosted by this renderer; empty when the runtime reports none.</param>
public record FrameAttributedProcess(int Pid, IReadOnlyList<uint> FrameIds);

/// <summary>
/// Pure join of a shared WebView2 environment's renderer processes against the
/// main frame id of every open tab: the M1 <c>标签 → frame → 进程</c> attribution
/// the spec requires (§5.1.3).
/// </summary>
/// <remarks>
/// <para>
/// A renderer owns exactly one tab when one of its hosted frames is that tab's
/// main frame. A renderer that hosts the main frames of two or more tabs (a
/// same-site shared renderer) belongs to all of them; a renderer that hosts no
/// tab's main frame at all (a pure iframe/worker/utility renderer, or a stale
/// process) cannot be attributed to one tab, so it is treated as shared and
/// counted fully into every tab. This is the review-agreed "shared, full-count,
/// marked *" convention: overlapping attribution is visible and never silently
/// drops bytes.
/// </para>
/// <para>
/// A tab whose main frame id is still <c>0</c> (WebView2 reports 0 before the
/// first navigation) cannot be joined by id, but it still receives the shared
/// processes; its own main renderer is likewise shared until the id is
/// captured.
/// </para>
/// </remarks>
public static class TabFrameAttribution
{
    /// <summary>
    /// Builds the tab → owning-process-id map. Every tab in
    /// <paramref name="tabMainFrameIds"/> gets an entry (possibly empty); a
    /// process is listed at most once per tab.
    /// </summary>
    /// <param name="tabMainFrameIds">Tab id → its main frame id (<c>0</c> = not captured yet).</param>
    /// <param name="rendererProcesses">Sampled renderer processes and their hosted frame ids.</param>
    public static IReadOnlyDictionary<string, IReadOnlyList<int>> BuildMap(
        IReadOnlyDictionary<string, uint> tabMainFrameIds,
        IReadOnlyList<FrameAttributedProcess> rendererProcesses)
    {
        ArgumentNullException.ThrowIfNull(tabMainFrameIds);
        ArgumentNullException.ThrowIfNull(rendererProcesses);

        var ownedPids = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (var tabId in tabMainFrameIds.Keys)
        {
            ownedPids[tabId] = new List<int>();
        }

        var map = new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal);
        if (ownedPids.Count == 0)
        {
            return map;
        }

        var tabIds = ownedPids.Keys.ToArray();
        foreach (var process in rendererProcesses)
        {
            if (process is null)
            {
                continue;
            }

            var owners = FindMainFrameOwners(tabMainFrameIds, tabIds, process.FrameIds);
            if (owners.Count == 1)
            {
                AddDistinct(ownedPids[owners[0]], process.Pid);
                continue;
            }

            // Shared by several main frames, or by none (iframe/worker/stale):
            // full-count into every tab and let IsSharedPid mark it.
            foreach (var tabId in tabIds)
            {
                AddDistinct(ownedPids[tabId], process.Pid);
            }
        }

        foreach (var (tabId, pids) in ownedPids)
        {
            map[tabId] = pids;
        }

        return map;
    }

    private static List<string> FindMainFrameOwners(
        IReadOnlyDictionary<string, uint> tabMainFrameIds,
        IReadOnlyList<string> tabIds,
        IReadOnlyList<uint> hostedFrameIds)
    {
        var owners = new List<string>(1);
        if (hostedFrameIds is null || hostedFrameIds.Count == 0)
        {
            return owners;
        }

        var hosted = new HashSet<uint>(hostedFrameIds);
        foreach (var tabId in tabIds)
        {
            var mainFrameId = tabMainFrameIds[tabId];
            if (mainFrameId == 0 || !hosted.Contains(mainFrameId))
            {
                continue;
            }

            owners.Add(tabId);
            if (owners.Count > 1)
            {
                // More than one owner already means "all tabs"; stop early.
                break;
            }
        }

        return owners;
    }

    private static void AddDistinct(List<int> pids, int pid)
    {
        if (!pids.Contains(pid))
        {
            pids.Add(pid);
        }
    }
}
