using System.Text.Json;

namespace Skiff.Core.Bookmarks;

/// <summary>One bookmark bar entry.</summary>
public record Bookmark(string Title, string Url);

/// <summary>
/// Serializes and restores the bookmark bar as JSON. Pure logic: no file I/O,
/// so the caller decides where and when to persist the result (the shell writes
/// the output to <see cref="SkiffPaths.BookmarksPath"/>).
/// </summary>
public static class BookmarkStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    /// <summary>
    /// Serializes <paramref name="bookmarks"/> as an ordered JSON array.
    /// </summary>
    public static string Serialize(IReadOnlyList<Bookmark> bookmarks)
    {
        ArgumentNullException.ThrowIfNull(bookmarks);
        return JsonSerializer.Serialize(bookmarks, JsonOptions);
    }

    /// <summary>
    /// Restores the bookmark list from <paramref name="json"/>. Malformed input
    /// or an entry without a usable URL yields an empty list; this method never
    /// throws, so a corrupt user file cannot break startup.
    /// </summary>
    public static IReadOnlyList<Bookmark> Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<Bookmark>();
        }

        try
        {
            var bookmarks = JsonSerializer.Deserialize<List<BookmarkDto?>>(json, JsonOptions);
            if (bookmarks is null || bookmarks.Count == 0)
            {
                return Array.Empty<Bookmark>();
            }

            var restored = new List<Bookmark>(bookmarks.Count);
            foreach (var bookmark in bookmarks)
            {
                if (bookmark is null || string.IsNullOrWhiteSpace(bookmark.Url))
                {
                    // A bookmark without a URL is unusable; drop the whole file
                    // instead of restoring a partially corrupt bar.
                    return Array.Empty<Bookmark>();
                }

                restored.Add(new Bookmark(bookmark.Title ?? string.Empty, bookmark.Url));
            }

            return restored;
        }
        catch (Exception)
        {
            return Array.Empty<Bookmark>();
        }
    }

    /// <summary>
    /// Nullable mirror used for deserialization so a missing title/URL can be
    /// distinguished from an intentionally empty title.
    /// </summary>
    private sealed record BookmarkDto(string? Title, string? Url);
}
