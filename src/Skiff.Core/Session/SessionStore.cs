using System.Text.Json;

namespace Skiff.Core.Session;

/// <summary>
/// One tab captured for session restore: its URL, whether it was pinned, and
/// the vertical scroll offset at capture time.
/// </summary>
public record SessionTab(string Url, bool IsPinned, double ScrollY);

/// <summary>
/// Serializes and restores the ordered tab list as JSON. Pure logic: no file
/// I/O and no timers, so callers decide when and where to persist the result.
/// </summary>
public static class SessionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    /// <summary>
    /// Serializes <paramref name="tabs"/>. The result is an ordered JSON array.
    /// </summary>
    public static string Serialize(IReadOnlyList<SessionTab> tabs)
    {
        ArgumentNullException.ThrowIfNull(tabs);
        return JsonSerializer.Serialize(tabs, JsonOptions);
    }

    /// <summary>
    /// Restores the tab list from <paramref name="json"/>. Any malformed input
    /// (bad JSON, wrong shape, null elements) yields an empty list; this method
    /// never throws.
    /// </summary>
    public static IReadOnlyList<SessionTab> Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<SessionTab>();
        }

        try
        {
            var tabs = JsonSerializer.Deserialize<List<SessionTabDto?>>(json, JsonOptions);
            if (tabs is null || tabs.Count == 0)
            {
                return Array.Empty<SessionTab>();
            }

            var restored = new List<SessionTab>(tabs.Count);
            foreach (var tab in tabs)
            {
                if (tab is null || tab.Url is null)
                {
                    // A partially corrupt session must not be restored half-way.
                    return Array.Empty<SessionTab>();
                }

                restored.Add(new SessionTab(tab.Url, tab.IsPinned, tab.ScrollY));
            }

            return restored;
        }
        catch (Exception)
        {
            // A damaged session file must never block startup; start with no tabs.
            return Array.Empty<SessionTab>();
        }
    }

    /// <summary>
    /// Nullable mirror used for deserialization so a missing or null URL can be
    /// detected instead of silently creating an unusable tab.
    /// </summary>
    private sealed record SessionTabDto(string? Url, bool IsPinned, double ScrollY);
}
