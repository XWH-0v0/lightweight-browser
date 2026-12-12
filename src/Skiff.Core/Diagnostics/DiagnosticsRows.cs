using System.Globalization;
using Skiff.Core.Memory;

namespace Skiff.Core.Diagnostics;

/// <summary>
/// One page-reported longtask window: how many long tasks a tab's monitor
/// aggregated since the previous tick, and their combined duration.
/// </summary>
/// <param name="TabId">Tab whose page reported the window.</param>
/// <param name="Pid">Main frame's process id, or 0 when no frame is mapped.</param>
/// <param name="Count">Number of long tasks in the window (&gt; 0).</param>
/// <param name="TotalMs">Combined longtask duration in milliseconds.</param>
public sealed record LongTaskReport(string TabId, int Pid, int Count, double TotalMs);

/// <summary>
/// Builds one tick's <see cref="DiagRow"/>s from a process sample pass and the
/// page-reported longtask windows. Pure logic: no timers, no I/O, no WPF types.
/// </summary>
public static class DiagnosticsRows
{
    /// <summary>
    /// Tab id written for sampled processes the frame map attributes to no tab
    /// (browser/GPU/utility, and renderer processes without an active frame).
    /// </summary>
    public const string EnvironmentTabId = "environment";

    /// <summary>Diagnostics event kind of a page longtask window row.</summary>
    public const string LongTaskKind = "LongTask";

    /// <summary>
    /// One row per sampled process, in sample order, then one row per longtask
    /// report, in report order. Attribution uses the current frame map: a pid
    /// owned by several tabs keeps the first owner (frame-map enumeration order)
    /// and names every owner in <c>shared=&lt;tab|tab&gt;</c>; an unmapped
    /// pid becomes an <see cref="EnvironmentTabId"/> row. Longtask rows carry
    /// the report's tab and pid, <see cref="LongTaskKind"/>, zero private bytes
    /// and a <c>count=N,totalMs=X.X</c> detail (F1, invariant culture).
    /// </summary>
    public static IReadOnlyList<DiagRow> Build(
        DateTimeOffset at,
        IReadOnlyList<ProcessSample> samples,
        IReadOnlyDictionary<string, IReadOnlyList<int>> frameMap,
        IReadOnlyList<LongTaskReport> longTasks)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(frameMap);
        ArgumentNullException.ThrowIfNull(longTasks);

        var rows = new List<DiagRow>(samples.Count + longTasks.Count);

        foreach (var sample in samples)
        {
            var owners = new List<string>();
            foreach (var (tabId, pids) in frameMap)
            {
                foreach (var pid in pids)
                {
                    if (pid == sample.Pid)
                    {
                        owners.Add(tabId);
                        break;
                    }
                }
            }

            var tab = owners.Count > 0 ? owners[0] : EnvironmentTabId;
            var detail = owners.Count > 1
                ? "shared=" + string.Join("|", owners)
                : string.Empty;
            rows.Add(new DiagRow(at, tab, sample.Pid, sample.Kind.ToString(), sample.PrivateBytes, detail));
        }

        foreach (var report in longTasks)
        {
            rows.Add(new DiagRow(
                at,
                report.TabId,
                report.Pid,
                LongTaskKind,
                0,
                $"count={report.Count},totalMs={report.TotalMs.ToString("F1", CultureInfo.InvariantCulture)}"));
        }

        return rows;
    }
}
