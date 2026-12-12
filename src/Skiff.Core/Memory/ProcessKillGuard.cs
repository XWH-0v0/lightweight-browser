namespace Skiff.Core.Memory;

/// <summary>Outcome of a pre-kill re-verification.</summary>
public enum KillVerdict
{
    /// <summary>The live process still matches the sample; the kill may proceed.</summary>
    Allow,

    /// <summary>The live process no longer matches the sample; the kill must not proceed.</summary>
    Refuse,
}

/// <summary>One pre-kill decision and, when refused, the user-facing reason.</summary>
/// <param name="Verdict">Whether the kill may proceed.</param>
/// <param name="Reason">Chinese status reason; empty when <see cref="KillVerdict.Allow"/>.</param>
public sealed record KillDecision(KillVerdict Verdict, string Reason);

/// <summary>
/// Pre-kill guard for the task-manager "end process" action. The table row is
/// built from a process sample that may be up to one sampling interval old; by
/// the time the user confirms, the pid may already have been reused, the process
/// may have exited, or its role may have changed. The guard re-checks the live
/// identity (name, start time, current command-line kind) against the sample and
/// refuses the kill unless every check passes.
/// </summary>
/// <remarks>
/// Pure decision logic: BCL only, no WMI/WPF/WebView2, so it is unit-testable.
/// All live facts are collected by the caller inside the same background work
/// item that performs the kill, so the decision and the kill describe one
/// instant as closely as the OS allows.
/// </remarks>
public static class ProcessKillGuard
{
    private const string WebView2ProcessName = "msedgewebview2";

    /// <summary>
    /// Decides whether the live process behind <paramref name="sampledKind"/> may
    /// be killed. Rules are evaluated in order; the first failing rule refuses
    /// with its fixed reason.
    /// </summary>
    /// <param name="sampledKind">Kind recorded in the (possibly stale) sample row.</param>
    /// <param name="sampledAt">When the sample row was taken.</param>
    /// <param name="liveProcessName">Live process name, or <see langword="null"/> when the pid no longer exists.</param>
    /// <param name="liveStartTime">Live process start time, or <see langword="null"/> when it cannot be read.</param>
    /// <param name="liveKind">Kind re-derived from the live command line, or <see langword="null"/> when it cannot be classified.</param>
    public static KillDecision Evaluate(
        ProcessKind sampledKind,
        DateTimeOffset sampledAt,
        string? liveProcessName,
        DateTimeOffset? liveStartTime,
        ProcessKind? liveKind)
    {
        if (sampledKind is not (ProcessKind.Utility or ProcessKind.Other))
        {
            return Refuse("该进程类型不允许结束。");
        }

        if (string.IsNullOrWhiteSpace(liveProcessName))
        {
            return Refuse("进程已退出。");
        }

        if (!IsWebView2ProcessName(liveProcessName))
        {
            return Refuse("PID 已被其他进程复用。");
        }

        if (liveStartTime is null)
        {
            return Refuse("无法读取进程启动时间，已取消。");
        }

        if (liveStartTime.Value > sampledAt)
        {
            return Refuse("PID 已被复用（进程晚于采样启动）。");
        }

        if (liveKind is null)
        {
            return Refuse("无法重新分类进程，已取消。");
        }

        if (liveKind is not (ProcessKind.Utility or ProcessKind.Other))
        {
            return Refuse($"进程已重新分类为 {liveKind}，不可结束。");
        }

        return new KillDecision(KillVerdict.Allow, string.Empty);
    }

    private static bool IsWebView2ProcessName(string processName) =>
        string.Equals(processName, WebView2ProcessName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(processName, WebView2ProcessName + ".exe", StringComparison.OrdinalIgnoreCase);

    private static KillDecision Refuse(string reason) => new(KillVerdict.Refuse, reason);
}
