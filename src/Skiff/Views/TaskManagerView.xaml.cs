using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Skiff.Core.Lifecycle;
using Skiff.Core.Memory;
using Skiff.Services;

namespace Skiff.Views;

/// <summary>
/// Task-manager surface for one shell window (Shift+Esc): the 10s process
/// samples as a PID/type/private-bytes/owning-tabs table with shared pids marked,
/// a manual hot restart for the selected tab, and an end-process action limited
/// to auxiliary (utility/other) processes. Renderer/browser/GPU selections show
/// their crash-recovery/impact explanation instead of being killed.
/// </summary>
/// <remarks>
/// Pure view: every number comes from the providers handed in by
/// <see cref="Skiff.MainWindow"/>; nothing is sampled or persisted here. The
/// table refreshes on a 2s timer so it catches the next 10s sample without
/// driving its own process snapshot. All members run on the WPF UI thread.
/// </remarks>
public partial class TaskManagerView : Window
{
    private const string EnvironmentOwner = "环境进程";

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);

    private readonly Func<IReadOnlyList<ProcessSample>> _samples;
    private readonly Func<IReadOnlyDictionary<string, IReadOnlyList<int>>> _frameMap;
    private readonly Func<IReadOnlyList<TabRecord>> _tabs;
    private readonly Func<string, string> _tabTitle;
    private readonly Func<string, TabLifecycleState> _tabState;
    private readonly Func<string, Task<string>> _restartTab;
    private readonly ObservableCollection<TaskManagerProcessRow> _rows = [];
    private readonly ObservableCollection<TaskManagerTabOption> _tabOptions = [];
    private readonly DispatcherTimer _refreshTimer;

    private string _tabSignature = string.Empty;
    private int _selectedPid;
    private bool _restartRunning;

    public TaskManagerView(
        Func<IReadOnlyList<ProcessSample>> samples,
        Func<IReadOnlyDictionary<string, IReadOnlyList<int>>> frameMap,
        Func<IReadOnlyList<TabRecord>> tabs,
        Func<string, string> tabTitle,
        Func<string, TabLifecycleState> tabState,
        Func<string, Task<string>> restartTab)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(frameMap);
        ArgumentNullException.ThrowIfNull(tabs);
        ArgumentNullException.ThrowIfNull(tabTitle);
        ArgumentNullException.ThrowIfNull(tabState);
        ArgumentNullException.ThrowIfNull(restartTab);

        InitializeComponent();
        _samples = samples;
        _frameMap = frameMap;
        _tabs = tabs;
        _tabTitle = tabTitle;
        _tabState = tabState;
        _restartTab = restartTab;

        ProcessGrid.ItemsSource = _rows;
        TabSelector.ItemsSource = _tabOptions;

        _refreshTimer = new DispatcherTimer { Interval = RefreshInterval };
        _refreshTimer.Tick += RefreshTimer_Tick;
        Closed += TaskManagerView_Closed;
        ThemeManager.Changed += ThemeManager_Changed;
        WindowThemeHelper.Apply(this);
        Refresh();
        _refreshTimer.Start();
    }

    private void RefreshTimer_Tick(object? sender, EventArgs e) => Refresh();

    private void ThemeManager_Changed() => WindowThemeHelper.Apply(this);

    private void TaskManagerView_Closed(object? sender, EventArgs e)
    {
        _refreshTimer.Stop();
        ThemeManager.Changed -= ThemeManager_Changed;
        Closed -= TaskManagerView_Closed;
    }

    private void Refresh()
    {
        var tabs = _tabs();
        RefreshTabOptions(tabs);
        RefreshProcessRows();

        var samples = _samples();
        if (samples.Count == 0)
        {
            SummaryText.Text = "等待进程采样（每 10s 一次）…";
            return;
        }

        var at = samples.Max(sample => sample.At);
        SummaryText.Text =
            $"快照 {at.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} · 进程 {samples.Count} 个 · "
            + "内存采样每 10s 更新，共享 PID 按各所属标签全量计入（* 标记）";
    }

    /// <summary>
    /// Rebuilds the tab selector only when its content actually changed, so a
    /// 2s refresh cannot collapse an open dropdown on the user. The selected tab
    /// is kept by id.
    /// </summary>
    private void RefreshTabOptions(IReadOnlyList<TabRecord> tabs)
    {
        var signature = string.Join(
            "|",
            tabs.Select(tab => $"{tab.TabId}:{tab.IsPinned}:{(int)_tabState(tab.TabId)}"));
        if (string.Equals(signature, _tabSignature, StringComparison.Ordinal)
            && _tabOptions.Count == tabs.Count)
        {
            return;
        }

        _tabSignature = signature;
        var selectedTabId = (TabSelector.SelectedItem as TaskManagerTabOption)?.TabId;
        _tabOptions.Clear();
        foreach (var tab in tabs)
        {
            var title = _tabTitle(tab.TabId);
            if (string.IsNullOrWhiteSpace(title))
            {
                title = tab.TabId;
            }

            var display = (tab.IsPinned ? "📌 " : string.Empty) + title;
            var state = _tabState(tab.TabId);
            if (state != TabLifecycleState.Active)
            {
                display += $" · {TabBadge.StateLabel(state)}";
            }

            _tabOptions.Add(new TaskManagerTabOption(tab.TabId, display));
        }

        var preserved = _tabOptions.FirstOrDefault(option =>
            string.Equals(option.TabId, selectedTabId, StringComparison.Ordinal));
        TabSelector.SelectedItem = preserved ?? _tabOptions.FirstOrDefault();
    }

    private void RefreshProcessRows()
    {
        var frameMap = _frameMap();
        var ownersByPid = new Dictionary<int, List<string>>();
        foreach (var (tabId, pids) in frameMap)
        {
            foreach (var pid in pids)
            {
                if (!ownersByPid.TryGetValue(pid, out var owners))
                {
                    owners = [];
                    ownersByPid[pid] = owners;
                }

                if (!owners.Contains(tabId, StringComparer.Ordinal))
                {
                    owners.Add(tabId);
                }
            }
        }

        var selectedPid = (ProcessGrid.SelectedItem as TaskManagerProcessRow)?.Pid ?? _selectedPid;
        var rows = _samples()
            .OrderBy(sample => sample.Pid)
            .Select(sample =>
            {
                ownersByPid.TryGetValue(sample.Pid, out var owners);
                // Shared = owned by more than one tab (same-site shared renderer,
                // iframe/worker process or WMI-fallback renderer); the full-count
                // convention is visible through the existing * marker.
                var shared = owners is { Count: > 1 };
                var ownerText = owners is null || owners.Count == 0
                    ? EnvironmentOwner
                    : string.Join(" | ", owners.Select(OwnerLabel));
                return new TaskManagerProcessRow(
                    sample.Pid,
                    sample.Kind,
                    KindLabel(sample.Kind),
                    TabBadge.FormatMegabytes(sample.PrivateBytes),
                    ownerText,
                    shared ? TabBadge.SharedMarker : string.Empty,
                    sample.At);
            })
            .ToArray();

        _rows.Clear();
        foreach (var row in rows)
        {
            _rows.Add(row);
        }

        ProcessGrid.SelectedItem = selectedPid == 0
            ? null
            : _rows.FirstOrDefault(row => row.Pid == selectedPid);
    }

    private string OwnerLabel(string tabId)
    {
        var title = _tabTitle(tabId);
        return string.IsNullOrWhiteSpace(title) ? tabId : title;
    }

    private void TabSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RestartButton.IsEnabled = !_restartRunning && TabSelector.SelectedItem is TaskManagerTabOption;
    }

    private void ProcessGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var row = ProcessGrid.SelectedItem as TaskManagerProcessRow;
        _selectedPid = row?.Pid ?? 0;
        EndProcessButton.IsEnabled = row is not null;
    }

    private async void RestartButton_Click(object sender, RoutedEventArgs e)
    {
        if (TabSelector.SelectedItem is not TaskManagerTabOption option)
        {
            StatusText.Text = "请先选择一个标签。";
            return;
        }

        RestartButton.IsEnabled = false;
        _restartRunning = true;
        StatusText.Text = $"正在热重启 {option.Display}…";
        try
        {
            StatusText.Text = await _restartTab(option.TabId);
        }
        catch (Exception ex)
        {
            // The orchestrator maps restart faults to outcomes; this only guards
            // an unexpected shell-side fault so the window never crashes.
            StatusText.Text = $"热重启失败：{ex.Message}";
        }
        finally
        {
            _restartRunning = false;
            RestartButton.IsEnabled = TabSelector.SelectedItem is TaskManagerTabOption;
            Refresh();
        }
    }

    private async void EndProcessButton_Click(object sender, RoutedEventArgs e)
    {
        if (ProcessGrid.SelectedItem is not TaskManagerProcessRow row)
        {
            StatusText.Text = "请先选择一个进程。";
            return;
        }

        if (row.Kind is not (ProcessKind.Utility or ProcessKind.Other))
        {
            ShowNonKillableExplanation(row);
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"结束辅助进程 PID {row.Pid}（{row.KindLabel}）？\n\n"
            + "WebView2 会按需自动重启该辅助进程，标签页面通常不受影响。",
            "结束进程",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        // The row can be up to one 10s sample old, so the service re-verifies the
        // live name/start-time/kind inside its own background work item (and maps
        // every failure to a status line) before killing anything.
        StatusText.Text = await ProcessKillService.EndAuxProcessAsync(row.Pid, row.Kind, row.At);
    }

    /// <summary>
    /// Task 12 guard: renderer/browser/GPU are never killed here. The explanation
    /// names the crash-recovery path for a renderer and the environment-wide
    /// impact for the browser/GPU processes.
    /// </summary>
    private void ShowNonKillableExplanation(TaskManagerProcessRow row)
    {
        var explanation = row.Kind switch
        {
            ProcessKind.Renderer =>
                "renderer 是页面渲染进程。结束它等同于让页面崩溃：WebView2 会重新拉起 renderer，"
                + "并走崩溃恢复/重建路径，页面状态（表单、播放进度等）可能丢失。\n\n"
                + "M1 不提供结束 renderer；请选择“热重启所选标签”完成可控的实例替换。",
            ProcessKind.Browser =>
                "browser 是共享环境的浏览器主进程，结束它会终止所有标签和整个 WebView2 环境。\n\n"
                + "M1 不提供结束 browser；请关闭对应标签或重启应用。",
            ProcessKind.Gpu =>
                "GPU 是共享图形进程，结束它会影响所有标签的渲染/视频硬解，WebView2 随后也会重新拉起它。\n\n"
                + "M1 不提供结束 GPU；如怀疑图形异常，请热重启对应标签。",
            _ => "该进程类型不允许结束。",
        };

        StatusText.Text = $"PID {row.Pid}（{row.KindLabel}）不可结束。";
        MessageBox.Show(this, explanation, "结束进程", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static string KindLabel(ProcessKind kind) => kind switch
    {
        ProcessKind.Browser => "浏览器进程",
        ProcessKind.Renderer => "渲染进程",
        ProcessKind.Gpu => "GPU 进程",
        ProcessKind.Utility => "辅助进程",
        _ => "其他进程",
    };
}

/// <summary>One process row; <see cref="SharedMarker"/> is "*" when several tabs own the pid.</summary>
/// <param name="At">
/// When the row's sample was taken; the kill guard refuses a live process that
/// started after it (pid reuse).
/// </param>
public sealed record TaskManagerProcessRow(
    int Pid,
    ProcessKind Kind,
    string KindLabel,
    string Memory,
    string Owners,
    string SharedMarker,
    DateTimeOffset At);

/// <summary>One tab-selector entry for the manual hot restart.</summary>
public sealed record TaskManagerTabOption(string TabId, string Display);
