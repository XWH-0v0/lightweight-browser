using Skiff.Core.Diagnostics;

namespace Skiff.Services;

/// <summary>
/// In-memory, bounded diagnostics feed shared by the 10s tick (writer), the
/// diagnostics window (reader) and the CSV export. Not thread-safe on its own:
/// the shell appends and renders it on the WPF UI thread. Once more than
/// <see cref="Capacity"/> rows are present the oldest are dropped, so a long
/// browsing session cannot grow without bound. Nothing is persisted across runs
/// (by design; the export is the acceptance artifact).
/// </summary>
public sealed class DiagnosticsLog
{
    /// <summary>Maximum retained rows; roughly 1000 ten-second ticks of samples.</summary>
    public const int Capacity = 2000;

    private readonly List<DiagRow> _rows = new();

    /// <summary>Raised after a batch was appended and trimmed.</summary>
    public event Action? Changed;

    /// <summary>Rows currently retained (never more than <see cref="Capacity"/>).</summary>
    public int Count => _rows.Count;

    /// <summary>Appends one row and raises <see cref="Changed"/>.</summary>
    public void Append(DiagRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        _rows.Add(row);
        Trim();
        Changed?.Invoke();
    }

    /// <summary>
    /// Appends a batch (an empty batch is a no-op), trims to
    /// <see cref="Capacity"/> once and raises <see cref="Changed"/> once.
    /// </summary>
    public void Append(IEnumerable<DiagRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var added = false;
        foreach (var row in rows)
        {
            if (row is null)
            {
                continue;
            }

            _rows.Add(row);
            added = true;
        }

        if (!added)
        {
            return;
        }

        Trim();
        Changed?.Invoke();
    }

    /// <summary>Copy of the retained rows, oldest first (safe to hand to export).</summary>
    public IReadOnlyList<DiagRow> Snapshot() => _rows.ToArray();

    private void Trim()
    {
        if (_rows.Count > Capacity)
        {
            _rows.RemoveRange(0, _rows.Count - Capacity);
        }
    }
}
