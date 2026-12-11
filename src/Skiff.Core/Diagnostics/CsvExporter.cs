using System.Globalization;
using System.Text;

namespace Skiff.Core.Diagnostics;

/// <summary>
/// One flat diagnostics observation: a process sample or a page-reported event
/// (e.g. a longtask window), attributed to a tab via the current frame map.
/// </summary>
/// <param name="At">When the row was produced (UTC offset preserved).</param>
/// <param name="TabId">Owning tab id, or a non-tab owner label such as
/// <c>environment</c> for processes the frame map attributes to no tab.</param>
/// <param name="Pid">Owning process id, or 0 for rows without a process.</param>
/// <param name="Kind">Process kind name or event kind (e.g. <c>LongTask</c>).</param>
/// <param name="PrivateBytes">Private commit bytes, or 0 for event rows.</param>
/// <param name="Event">Free-form detail; quoted automatically when it needs it.</param>
public record DiagRow(
    DateTimeOffset At,
    string TabId,
    int Pid,
    string Kind,
    long PrivateBytes,
    string Event);

/// <summary>
/// Renders <see cref="DiagRow"/>s as RFC 4180-style CSV for the acceptance
/// measurements. Pure logic: no file I/O, no timers. The header is fixed and
/// the timestamp is ISO-8601 round-trip form so an import can recover the
/// original instant and offset.
/// </summary>
public static class CsvExporter
{
    /// <summary>Fixed column order of the export; Task 14 parses exactly this.</summary>
    public const string Header = "at,tabId,pid,kind,privateBytes,event";

    /// <summary>
    /// Serializes <paramref name="rows"/> with an LF line ending and a trailing
    /// newline after every line (including the header). A field is quoted when
    /// it contains a comma, double quote, CR or LF; embedded double quotes are
    /// doubled. An empty sequence yields the header line only.
    /// </summary>
    public static string Export(IEnumerable<DiagRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var builder = new StringBuilder();
        builder.Append(Header).Append('\n');

        foreach (var row in rows)
        {
            AppendField(builder, row.At.ToString("O", CultureInfo.InvariantCulture));
            builder.Append(',');
            AppendField(builder, row.TabId);
            builder.Append(',');
            AppendField(builder, row.Pid.ToString(CultureInfo.InvariantCulture));
            builder.Append(',');
            AppendField(builder, row.Kind);
            builder.Append(',');
            AppendField(builder, row.PrivateBytes.ToString(CultureInfo.InvariantCulture));
            builder.Append(',');
            AppendField(builder, row.Event);
            builder.Append('\n');
        }

        return builder.ToString();
    }

    private static void AppendField(StringBuilder builder, string? value)
    {
        var text = value ?? string.Empty;
        if (text.IndexOfAny([',', '"', '\n', '\r']) < 0)
        {
            builder.Append(text);
            return;
        }

        builder.Append('"');
        builder.Append(text.Replace("\"", "\"\"", StringComparison.Ordinal));
        builder.Append('"');
    }
}
