using System.Globalization;
using Skiff.Core.Lifecycle;

namespace Skiff.Core.Memory;

/// <summary>
/// Pure formatting for the per-tab HUD badge and the task-manager process table:
/// the memory text, the shared-attribution marker and the lifecycle state colour/
/// label. Kept free of WPF types so the view only maps the colour string to a
/// brush.
/// </summary>
/// <remarks>
/// The marker convention is <see cref="SharedMarker"/>: a tab whose number
/// includes a process shared with another tab (or the M0 <c>main</c> proxy
/// aggregate) is counted fully into every owning tab, so the badge marks the
/// double count instead of splitting it.
/// </remarks>
public static class TabBadge
{
    /// <summary>Trailing marker of a shared/full-counted attribution.</summary>
    public const string SharedMarker = "*";

    /// <summary>Formats private bytes as one decimal place of megabytes.</summary>
    public static string FormatMegabytes(long bytes) =>
        (Math.Max(0, bytes) / (1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture) + " MB";

    /// <summary>Formats private bytes, appending <see cref="SharedMarker"/> when shared.</summary>
    public static string Format(long bytes, bool shared) =>
        shared ? FormatMegabytes(bytes) + SharedMarker : FormatMegabytes(bytes);

    /// <summary>
    /// Hex colour of the lifecycle state dot. Active is green, Low amber,
    /// Frozen blue and Discarded grey.
    /// </summary>
    public static string StateColor(TabLifecycleState state) => state switch
    {
        TabLifecycleState.Active => "#2E7D32",
        TabLifecycleState.Low => "#F9A825",
        TabLifecycleState.Frozen => "#1565C0",
        TabLifecycleState.Discarded => "#757575",
        _ => "#757575",
    };

    /// <summary>User-facing Chinese label of the lifecycle state (tooltip).</summary>
    public static string StateLabel(TabLifecycleState state) => state switch
    {
        TabLifecycleState.Active => "活动",
        TabLifecycleState.Low => "低内存",
        TabLifecycleState.Frozen => "冻结",
        TabLifecycleState.Discarded => "已丢弃",
        _ => state.ToString(),
    };
}
