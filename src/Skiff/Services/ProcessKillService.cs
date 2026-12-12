using System.ComponentModel;
using System.Diagnostics;
using System.Management;
using Skiff.Core.Memory;

namespace Skiff.Services;

/// <summary>
/// Kills an auxiliary (utility/other) WebView2 process on behalf of the
/// task-manager view, re-verifying the live process identity immediately before
/// the kill. The table row is built from a sample that can be up to one sampling
/// interval old, so a bare <c>Process.Kill()</c> could hit a reused pid or a
/// process whose role changed; the guard refuses those cases instead.
/// </summary>
/// <remarks>
/// All fact collection (process handle, name, start time, WMI command line) and
/// the kill itself run inside <see cref="Task.Run(Action)"/> so the UI thread is
/// never blocked by WMI. Every failure mode is mapped to a user-facing Chinese
/// status line; the method itself never throws for expected OS failures.
/// </remarks>
public static class ProcessKillService
{
    private const string ExitedMessage = "该进程已经退出。";

    /// <summary>
    /// Ends auxiliary process <paramref name="pid"/> after re-verifying it still
    /// matches the sample it was listed from.
    /// </summary>
    /// <param name="pid">Process id shown in the task-manager row.</param>
    /// <param name="sampledKind">Kind recorded when the row's sample was taken.</param>
    /// <param name="sampledAt">When that sample was taken (row's <c>At</c>).</param>
    /// <returns>The Chinese status line to show in the task manager.</returns>
    public static Task<string> EndAuxProcessAsync(
        int pid,
        ProcessKind sampledKind,
        DateTimeOffset sampledAt) =>
        Task.Run(() => EndAuxProcess(pid, sampledKind, sampledAt));

    private static string EndAuxProcess(int pid, ProcessKind sampledKind, DateTimeOffset sampledAt)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return ExitedMessage;
        }
        catch (Exception ex)
        {
            // A protected/otherwise inaccessible pid: map it instead of letting an
            // exception escape the Task.Run into the async void click handler.
            return $"结束进程失败：{ex.Message}";
        }

        using (process)
        {
            var liveProcessName = TryReadProcessName(process);
            var liveStartTime = TryReadStartTime(process);
            // An int is interpolated into the WQL text, so the query has no
            // injectable surface; a failed query means the kind is unknown and
            // the guard refuses rather than guessing.
            var liveKind = ClassifyLiveKind(QueryCommandLine(pid));

            var decision = ProcessKillGuard.Evaluate(
                sampledKind,
                sampledAt,
                liveProcessName,
                liveStartTime,
                liveKind);

            if (decision.Verdict == KillVerdict.Refuse)
            {
                return $"已取消结束 PID {pid}：{decision.Reason}";
            }

            try
            {
                process.Kill();
                return $"已结束 PID {pid}；进程列表在下次 10s 采样后更新。";
            }
            catch (Exception ex)
            {
                return $"结束进程失败：{ex.Message}";
            }
        }
    }

    private static string? TryReadProcessName(Process process)
    {
        try
        {
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // The process exited while the kill was in flight, or its identity is
            // unreadable; either way the guard must refuse.
            Debug.WriteLine($"[mem] cannot read live process name: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static DateTimeOffset? TryReadStartTime(Process process)
    {
        try
        {
            return new DateTimeOffset(process.StartTime);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            Debug.WriteLine($"[mem] cannot read live process start time: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static string? QueryCommandLine(int pid)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {pid}");
            using var results = searcher.Get();
            foreach (ManagementBaseObject result in results)
            {
                using (result)
                {
                    return result["CommandLine"] as string;
                }
            }

            return null;
        }
        catch (Exception ex)
        {
            // A WMI failure (process already gone, access denied, provider
            // trouble) only makes the live kind unknown; the guard refuses.
            Debug.WriteLine($"[mem] command-line query failed for pid {pid}: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static ProcessKind? ClassifyLiveKind(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        if (!commandLine.Contains("--type=", StringComparison.OrdinalIgnoreCase))
        {
            // The Chromium browser main process carries no --type switch. It
            // must never fall through to Other (which the guard would allow).
            return ProcessKind.Browser;
        }

        return ProcessKindClassifier.ByCommandLine(commandLine);
    }
}
