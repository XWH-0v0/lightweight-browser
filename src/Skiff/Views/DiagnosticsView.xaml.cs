using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Skiff.Core;
using Skiff.Core.Diagnostics;
using Skiff.Core.Restart;
using Skiff.Services;

namespace Skiff.Views;

/// <summary>
/// Read-only diagnostics surface for one shell window: a per-tab memory
/// timeline, the restart/lifecycle/longtask event log, and the CSV export used
/// by the acceptance measurements. The view only renders the bounded
/// <see cref="DiagnosticsLog"/> buffer plus the lifecycle/restart history
/// providers handed in by <see cref="Skiff.MainWindow"/>; nothing is persisted.
/// </summary>
public partial class DiagnosticsView : Window
{
    private const string LongTaskKind = "LongTask";
    private const string BlockedKind = RequestBlocker.BlockedKind;
    private const int TimelineLimit = 100;
    private const int LongTaskEventLimit = 100;
    private const int BlockedEventLimit = 100;

    // Transitions are engine-capped at 200, longtask events at 100 and restart
    // history at 3, so 520 keeps every section (including the restart block)
    // visible instead of letting a global cutoff silently drop the oldest section
    // when blocked-request rows flood the log.
    private const int EventLogLineLimit = 520;

    private readonly DiagnosticsLog _log;
    private readonly Func<IReadOnlyList<LifecycleTransition>> _transitions;
    private readonly Func<IReadOnlyList<string>> _restartHistory;
    private readonly Func<string>? _memorySummary;
    private readonly Func<string>? _restartProgress;
    private readonly ObservableCollection<DiagMemoryRow> _memoryRows = [];
    private readonly DispatcherTimer _refreshTimer;
    private bool _timelineRefreshQueued;
    private bool _closed;

    public DiagnosticsView(
        DiagnosticsLog log,
        Func<IReadOnlyList<LifecycleTransition>> transitions,
        Func<IReadOnlyList<string>> restartHistory,
        Func<string>? memorySummary = null,
        Func<string>? restartProgress = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(transitions);
        ArgumentNullException.ThrowIfNull(restartHistory);

        InitializeComponent();
        _log = log;
        _transitions = transitions;
        _restartHistory = restartHistory;
        _memorySummary = memorySummary;
        _restartProgress = restartProgress;
        MemoryList.ItemsSource = _memoryRows;

        // The buffer only changes on the 10s tick, but restart/lifecycle events
        // can land in between; poll them cheaply and refresh immediately on a
        // diagnostics append. The two governance lines above the timeline are
        // polled on the same 2s beat.
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _refreshTimer.Tick += RefreshTimer_Tick;
        _log.Changed += Log_Changed;
        Closed += DiagnosticsView_Closed;
        ThemeManager.Changed += ThemeManager_Changed;
        WindowThemeHelper.Apply(this);
        _refreshTimer.Start();
        Refresh();
    }

    private void RefreshTimer_Tick(object? sender, EventArgs e)
    {
        RefreshEventLog();
        RefreshGovernanceLines();
    }

    private void ThemeManager_Changed() => WindowThemeHelper.Apply(this);

    private void Log_Changed()
    {
        // Blocked requests can append many rows per second; each append used to
        // trigger a full O(n) regroup of the whole diagnostics ring on the UI
        // thread. Coalesce every burst into one background-priority refresh.
        if (_closed || _timelineRefreshQueued)
        {
            return;
        }

        _timelineRefreshQueued = true;
        Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() =>
            {
                _timelineRefreshQueued = false;
                if (_closed)
                {
                    return;
                }

                RefreshMemoryTimeline();
            }));
    }

    private void DiagnosticsView_Closed(object? sender, EventArgs e)
    {
        _closed = true;
        _refreshTimer.Stop();
        _log.Changed -= Log_Changed;
        ThemeManager.Changed -= ThemeManager_Changed;
        Closed -= DiagnosticsView_Closed;
    }

    private void Refresh()
    {
        RefreshMemoryTimeline();
        RefreshEventLog();
        RefreshGovernanceLines();
    }

    /// <summary>
    /// Renders the two governance lines the Chrome-style shell no longer shows:
    /// the latest memory HUD summary and the technical hot-restart progress. Both
    /// are providers owned by <see cref="Skiff.MainWindow"/>; a missing provider
    /// renders an empty line instead of failing the diagnostics window.
    /// </summary>
    private void RefreshGovernanceLines()
    {
        MemorySummaryText.Text = _memorySummary?.Invoke() ?? string.Empty;
        RestartProgressText.Text = _restartProgress?.Invoke() ?? string.Empty;
    }

    /// <summary>
    /// Groups the buffered process rows by (sample instant, tab) and sums their
    /// private bytes: the minimal "per-tab memory timeline" table. Newest first.
    /// Longtask and restart rows carry event payloads rather than a per-tab
    /// process breakdown, so they are shown in the event log / exported instead.
    /// </summary>
    private void RefreshMemoryTimeline()
    {
        _memoryRows.Clear();

        var rows = _log.Snapshot()
            .Where(row => !string.Equals(row.Kind, LongTaskKind, StringComparison.Ordinal)
                && !string.Equals(row.Kind, RestartDiagnostics.Kind, StringComparison.Ordinal)
                && !string.Equals(row.Kind, BlockedKind, StringComparison.Ordinal))
            .GroupBy(row => (row.At, row.TabId))
            .OrderByDescending(group => group.Key.At)
            .Take(TimelineLimit);

        foreach (var group in rows)
        {
            _memoryRows.Add(new DiagMemoryRow(
                Stamp(group.Key.At),
                group.Key.TabId,
                group.Count(),
                string.Join("/", group.Select(row => row.Kind).Distinct(StringComparer.Ordinal)),
                FormatMegabytes(group.Sum(row => row.PrivateBytes))));
        }
    }

    private void RefreshEventLog()
    {
        var lines = new List<string> { "== 重启历史 ==" };
        var restarts = _restartHistory();
        if (restarts.Count == 0)
        {
            lines.Add("(无)");
        }
        else
        {
            lines.AddRange(restarts);
        }

        lines.Add(string.Empty);
        lines.Add("== 生命周期事件 ==");
        var transitions = _transitions();
        if (transitions.Count == 0)
        {
            lines.Add("(无)");
        }
        else
        {
            lines.AddRange(transitions.Select(transition =>
                $"[{Stamp(transition.At)}] tab {transition.TabId}: "
                + $"{transition.From}->{transition.To} ({transition.Reason})"));
        }

        lines.Add(string.Empty);
        lines.Add("== 长任务 (longtask) ==");
        var longTasks = _log.Snapshot()
            .Where(row => string.Equals(row.Kind, LongTaskKind, StringComparison.Ordinal))
            .TakeLast(LongTaskEventLimit)
            .ToArray();
        if (longTasks.Length == 0)
        {
            lines.Add("(无)");
        }
        else
        {
            lines.AddRange(longTasks.Select(row => $"[{Stamp(row.At)}] tab {row.TabId}: {row.Event}"));
        }

        lines.Add(string.Empty);
        lines.Add("== 请求拦截 (blocked) ==");
        var blocked = _log.Snapshot()
            .Where(row => string.Equals(row.Kind, BlockedKind, StringComparison.Ordinal))
            .TakeLast(BlockedEventLimit)
            .ToArray();
        if (blocked.Length == 0)
        {
            lines.Add("(无)");
        }
        else
        {
            lines.AddRange(blocked.Select(row => $"[{Stamp(row.At)}] tab {row.TabId}: {row.Event}"));
        }

        var text = string.Join(Environment.NewLine, lines.TakeLast(EventLogLineLimit));
        if (!string.Equals(EventLog.Text, text, StringComparison.Ordinal))
        {
            EventLog.Text = text;
        }
    }

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出诊断 CSV",
            FileName = SkiffPaths.DiagnosticsPath,
            DefaultExt = ".csv",
            AddExtension = true,
            OverwritePrompt = true,
            Filter = "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(dialog.FileName);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(dialog.FileName, CsvExporter.Export(_log.Snapshot()));
            ExportStatus.Text =
                $"[{DateTime.Now:HH:mm:ss}] 已导出 {_log.Count} 行到 {dialog.FileName}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ExportStatus.Text = $"导出失败：{ex.Message}";
            MessageBox.Show(
                this,
                $"导出失败：{ex.Message}",
                "轻舟 Skiff",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private static string Stamp(DateTimeOffset at) =>
        at.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static string FormatMegabytes(long bytes) =>
        (bytes / (1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture) + " MB";
}

/// <summary>One timeline row: one sampling instant aggregated per tab.</summary>
public sealed record DiagMemoryRow(
    string At,
    string TabId,
    int Processes,
    string Kinds,
    string Total);
