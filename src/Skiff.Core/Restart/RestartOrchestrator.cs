using System.Globalization;
using System.Text;
using Skiff.Core.Memory;
using Skiff.Core.Player;

namespace Skiff.Core.Restart;

/// <summary>
/// Terminal result of one <see cref="RestartOrchestrator.RunAsync"/> call.
/// </summary>
public enum RestartOutcome
{
    /// <summary>The prewarm restart completed and the new instance verified.</summary>
    Done,

    /// <summary>No capturable main-video state; nothing was created or swapped.</summary>
    AbortedNoState,

    /// <summary>
    /// The prewarm/readiness phase failed (timeout or fault) before the swap; the
    /// old instance was left exactly as it was.
    /// </summary>
    AbortedTimeout,

    /// <summary>Verification failed and the old instance could still be restored.</summary>
    RolledBack,

    /// <summary>
    /// Verification failed after the old instance was already released; the tab
    /// was rebuilt in place (cold restart).
    /// </summary>
    ColdRestarted,

    /// <summary>
    /// No hot restart was attempted, or the restart was deferred to the cold path
    /// (policy returned <see cref="RestartDecision.None"/>, the system was low on
    /// memory, or the cold path itself failed and a later tick may retry).
    /// </summary>
    Deferred,
}

/// <summary>
/// The shell operations a <see cref="RestartOrchestrator"/> run needs. The
/// production implementation is <c>Skiff.Services.HotRestartService</c> (raw
/// WebView2 controllers, <c>Skiff</c> project); tests supply a fake. The
/// orchestrator itself references no WebView2 type.
/// </summary>
/// <remarks>
/// Rollback contract: <see cref="RollbackAsync"/> restores the previous instance
/// and releases the prewarm instance when the previous one is still alive. When
/// the previous instance is already gone it must throw instead of silently
/// doing nothing — that exception is how the orchestrator learns that only a
/// cold rebuild can recover.
/// </remarks>
public interface IRestartServices
{
    /// <summary>Latest main-video state for <paramref name="tabId"/>, or <c>null</c>.</summary>
    Task<PlayerState?> CaptureAsync(string tabId);

    /// <summary>
    /// Creates an offscreen replacement controller for <paramref name="url"/> at
    /// <paramref name="t"/> seconds and returns an opaque handle.
    /// </summary>
    Task<string> PrewarmAsync(string url, double t, CancellationToken ct);

    /// <summary>
    /// Waits until the handle's page is ready at <paramref name="targetTime"/>:
    /// <c>readyState ≥ HAVE_FUTURE_DATA</c>, at least 10s buffered ahead and the
    /// position within ±2s. Returns <c>false</c> on timeout.
    /// </summary>
    Task<bool> WaitReadyAsync(string handle, double targetTime, TimeSpan timeout);

    /// <summary>
    /// Makes the prewarmed instance the visible tab, restores playback
    /// (rate/volume/muted/paused/fullscreen) and releases the old instance. The
    /// release is best effort: if the old instance survives, rollback may still
    /// restore it.
    /// </summary>
    Task SwapAsync(string oldTabId, string newHandle);

    /// <summary>
    /// Confirms within <paramref name="window"/> that the swapped-in instance is
    /// playing at the expected position (±2s).
    /// </summary>
    Task<bool> VerifyAsync(string handle, PlayerState expected, TimeSpan window);

    /// <summary>
    /// Restores the previous instance and releases the replacement. Throws when
    /// the previous instance is already gone (see the interface remarks).
    /// </summary>
    Task RollbackAsync(string oldTabId, string newHandle);

    /// <summary>Rebuilds the tab in place (cold restart) and seeks back to <paramref name="state"/>.</summary>
    Task ColdRestartAsync(string tabId, PlayerState state);

    /// <summary>Releases an unadopted prewarm instance. Idempotent.</summary>
    Task DisposeHandleAsync(string handle);
}

/// <summary>
/// Task 11 pure orchestration: capture → prewarm → wait ready → swap → verify,
/// with rollback when the old instance is recoverable and a cold rebuild when it
/// is not. Exceptions never escape <see cref="RunAsync"/>: every failure is
/// mapped to a terminal <see cref="RestartOutcome"/> so the 10s governance tick
/// cannot be taken down by a restart fault.
/// </summary>
public static class RestartOrchestrator
{
    /// <summary>Readiness cap for one prewarm (design: 30s).</summary>
    public static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Post-swap verification window (design: 5s).</summary>
    public static readonly TimeSpan VerifyWindow = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Runs one restart attempt for <paramref name="tabId"/>. This method never
    /// throws for a restart fault; argument validation is the only exception.
    /// </summary>
    /// <remarks>
    /// Outcome routing:
    /// <list type="bullet">
    /// <item><see cref="RestartDecision.None"/> — no service calls, <see cref="RestartOutcome.Deferred"/>.</item>
    /// <item><see cref="RestartDecision.DeferLowMemory"/> — capture, then a direct cold
    /// restart (no prewarm), <see cref="RestartOutcome.Deferred"/>.</item>
    /// <item>Prewarm or readiness fault/timeout — release the prewarm handle, old instance
    /// untouched, <see cref="RestartOutcome.AbortedTimeout"/>.</item>
    /// <item>Verification failure — rollback when possible, else cold rebuild.</item>
    /// </list>
    /// A cold-restart fault maps to <see cref="RestartOutcome.Deferred"/> (a later
    /// governance tick may retry) rather than escaping.
    /// </remarks>
    public static async Task<RestartOutcome> RunAsync(
        string tabId,
        RestartDecision decision,
        IRestartServices svc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);
        ArgumentNullException.ThrowIfNull(svc);

        if (decision == RestartDecision.None)
        {
            return RestartOutcome.Deferred;
        }

        PlayerState? state;
        try
        {
            state = await svc.CaptureAsync(tabId);
        }
        catch (Exception)
        {
            // A capture fault means "no state": there is nothing safe to restore.
            return RestartOutcome.AbortedNoState;
        }

        if (state is null)
        {
            return RestartOutcome.AbortedNoState;
        }

        var targetTime = Math.Floor(state.CurrentTime);

        if (decision == RestartDecision.DeferLowMemory)
        {
            // Low system memory: skip the double-instance prewarm and rebuild in
            // place so the old renderer is freed before the new one starts.
            return await ColdAsync(svc, tabId, state, RestartOutcome.Deferred);
        }

        string? handle = null;
        try
        {
            handle = await svc.PrewarmAsync(state.Url, targetTime, CancellationToken.None);
            var ready = await svc.WaitReadyAsync(handle, targetTime, ReadyTimeout);
            if (!ready)
            {
                await DisposeQuietlyAsync(svc, handle);
                return RestartOutcome.AbortedTimeout;
            }
        }
        catch (Exception)
        {
            // Abort keeps the old instance; the prewarm (if it was created) is
            // released so its renderer does not linger.
            if (handle is not null)
            {
                await DisposeQuietlyAsync(svc, handle);
            }

            return RestartOutcome.AbortedTimeout;
        }

        try
        {
            await svc.SwapAsync(tabId, handle);
        }
        catch (Exception)
        {
            return await RecoverAsync(svc, tabId, handle, state);
        }

        var verified = false;
        try
        {
            verified = await svc.VerifyAsync(handle, state, VerifyWindow);
        }
        catch (Exception)
        {
            // A verification fault is a failed verification, not an escape.
            verified = false;
        }

        return verified
            ? RestartOutcome.Done
            : await RecoverAsync(svc, tabId, handle, state);
    }

    private static async Task<RestartOutcome> RecoverAsync(
        IRestartServices svc,
        string tabId,
        string handle,
        PlayerState state)
    {
        try
        {
            await svc.RollbackAsync(tabId, handle);
            return RestartOutcome.RolledBack;
        }
        catch (Exception)
        {
            // Switch-back is no longer possible; rebuild the tab in place.
            return await ColdAsync(svc, tabId, state, RestartOutcome.ColdRestarted);
        }
    }

    private static async Task<RestartOutcome> ColdAsync(
        IRestartServices svc,
        string tabId,
        PlayerState state,
        RestartOutcome success)
    {
        try
        {
            await svc.ColdRestartAsync(tabId, state);
            return success;
        }
        catch (Exception)
        {
            return RestartOutcome.Deferred;
        }
    }

    private static async Task DisposeQuietlyAsync(IRestartServices svc, string handle)
    {
        try
        {
            await svc.DisposeHandleAsync(handle);
        }
        catch (Exception)
        {
            // Releasing an aborted prewarm is best effort; never mask the abort.
        }
    }
}

/// <summary>
/// Formatting of the Task 11 restart event that flows into the existing
/// <c>DiagRow</c> → <c>CsvExporter</c> path. The event is a comma-free ASCII
/// token so the CSV field never needs quoting:
/// <c>restart:&lt;Outcome&gt;;reason=&lt;reason&gt;;ms=&lt;duration&gt;</c>.
/// </summary>
public static class RestartDiagnostics
{
    /// <summary>Diagnostics row kind of a restart event.</summary>
    public const string Kind = "Restart";

    /// <summary>
    /// Builds the restart event token. Outcome names and reason tokens are ASCII;
    /// a reason is reduced to letters, digits, <c>-</c> and <c>_</c> so the field
    /// stays CSV-safe. The duration is whole milliseconds, invariant culture.
    /// </summary>
    public static string FormatEvent(RestartOutcome outcome, string reason, TimeSpan elapsed)
    {
        var builder = new StringBuilder();
        var text = string.IsNullOrWhiteSpace(reason) ? "unknown" : reason.Trim();
        foreach (var character in text)
        {
            if (character is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_')
            {
                builder.Append(character);
            }
            else
            {
                builder.Append('-');
            }
        }

        var milliseconds = (long)Math.Round(
            Math.Max(0d, elapsed.TotalMilliseconds),
            MidpointRounding.AwayFromZero);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"restart:{outcome};reason={builder};ms={milliseconds}");
    }
}
