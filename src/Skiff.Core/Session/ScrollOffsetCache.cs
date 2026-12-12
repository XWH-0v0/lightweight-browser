namespace Skiff.Core.Session;

/// <summary>
/// Remembers the last usable vertical scroll offset per tab for the session
/// writer. A capture that failed (timeout, script blocked, non-finite value) is
/// reported as <c>null</c> and must not erase the last good offset: only a real
/// capture — including a legitimate <c>0</c> after scrolling back to the top —
/// overwrites the entry (R29).
/// </summary>
public sealed class ScrollOffsetCache
{
    private readonly Dictionary<string, int> _offsets = new(StringComparer.Ordinal);

    /// <summary>
    /// Stores <paramref name="captured"/> for <paramref name="tabId"/>. A
    /// <c>null</c> capture (unavailable) leaves the previous value untouched;
    /// any value, including <c>0</c>, replaces it.
    /// </summary>
    public void Update(string tabId, int? captured)
    {
        if (captured is not int scrollY)
        {
            return;
        }

        _offsets[tabId] = scrollY;
    }

    /// <summary>
    /// Returns the last captured offset for <paramref name="tabId"/>, or <c>0</c>
    /// when nothing has been captured yet.
    /// </summary>
    public int Get(string tabId) =>
        _offsets.TryGetValue(tabId, out var scrollY) ? scrollY : 0;

    /// <summary>
    /// Drops every entry whose tab is no longer live, so a closed tab cannot
    /// leak into a later session or be resurrected by a reused id.
    /// </summary>
    public void Prune(IEnumerable<string> liveTabIds)
    {
        ArgumentNullException.ThrowIfNull(liveTabIds);

        var live = new HashSet<string>(liveTabIds, StringComparer.Ordinal);
        foreach (var tabId in _offsets.Keys.ToArray())
        {
            if (!live.Contains(tabId))
            {
                _offsets.Remove(tabId);
            }
        }
    }

    /// <summary>
    /// Normalises a captured <c>window.scrollY</c> to the stored offset: a
    /// non-finite (NaN/±Infinity) or negative value becomes <c>0</c>, otherwise
    /// the value is rounded and clamped to <c>[0, int.MaxValue]</c>.
    /// </summary>
    public static int Clamp(double scrollY)
    {
        if (!double.IsFinite(scrollY) || scrollY <= 0d)
        {
            return 0;
        }

        return (int)Math.Clamp(Math.Round(scrollY), 0d, int.MaxValue);
    }
}
