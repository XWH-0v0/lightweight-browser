namespace Skiff.Core.Lifecycle;

/// <summary>
/// Per-tab timer/state bookkeeping for the lifecycle engine. The policy itself
/// is pure; this tracker owns the two pieces of memory the policy deliberately
/// does not: how long a tab has been hidden and when it last produced audio.
/// </summary>
/// <remarks>
/// Two contracts from the policy task are enforced here:
/// <list type="bullet">
/// <item><b>No zero-audio trap.</b> A tab that has never been observed playing
/// audio must not look like "audio stopped this instant"; that would make it
/// permanently audio-protected. Such a tab reports its real elapsed age since
/// the first observation, floored at <see cref="LifecycleThresholds.AudioProtection"/>
/// (the policy exempts only ages strictly below that value, so the floor is
/// already unprotected and larger real ages are reported unchanged).</item>
/// <item><b>Activation resets both the clock and the stored state.</b> The
/// policy clamps to <c>Math.Max(current, byTime)</c>, so resetting only
/// <see cref="TabSignals.HiddenFor"/> would leave an activated tab stuck in
/// <see cref="TabLifecycleState.Frozen"/>. An active observation therefore
/// resets <see cref="Observation.CurrentState"/> to
/// <see cref="TabLifecycleState.Active"/> as well.</item>
/// </list>
/// Not thread-safe: call it from the UI thread that drives the timer.
/// </remarks>
public sealed class TabSignalTracker
{
    private readonly Dictionary<string, Track> _tracks = new(StringComparer.Ordinal);

    /// <summary>
    /// Identifiers currently tracked (one entry per tab seen since creation or
    /// since the last <see cref="Remove"/>).
    /// </summary>
    public IReadOnlyCollection<string> TabIds => _tracks.Keys.ToArray();

    /// <summary>
    /// Records one observation of <paramref name="tabId"/> and returns the
    /// signals plus the state the policy moved the tab to. The stored state is
    /// not changed: the caller applies the action and then calls
    /// <see cref="SetState"/> on success, so a failed suspend is retried on the
    /// next tick instead of being silently lost.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="tabId"/> is null, empty or whitespace.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="thresholds"/> is null.</exception>
    public Observation Observe(
        string tabId,
        DateTimeOffset now,
        bool isActive,
        bool isAudible,
        bool isPinned,
        bool hasFormInput,
        bool isCapturing,
        bool isWhitelisted,
        bool systemMemoryPressure,
        LifecycleThresholds thresholds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);
        ArgumentNullException.ThrowIfNull(thresholds);

        var track = GetOrCreate(tabId, now);
        if (isActive)
        {
            // Activation wins: reset the clock AND the stored state together.
            track.HiddenSince = null;
            track.State = TabLifecycleState.Active;
        }
        else if (track.HiddenSince is null)
        {
            track.HiddenSince = now;
        }

        if (isAudible)
        {
            track.LastAudibleAt = now;
        }

        var hiddenFor = isActive || track.HiddenSince is null
            ? TimeSpan.Zero
            : NonNegative(now - track.HiddenSince.Value);
        var sinceAudioStopped = isAudible
            ? TimeSpan.Zero
            : AudioStoppedAge(track, now, thresholds);

        var signals = new TabSignals(
            isActive,
            !isActive,
            hiddenFor,
            isAudible,
            sinceAudioStopped,
            isPinned,
            hasFormInput,
            isCapturing,
            isWhitelisted,
            systemMemoryPressure);

        var next = isActive
            ? TabLifecycleState.Active
            : LifecyclePolicy.NextState(track.State, signals, thresholds);

        return new Observation(signals, track.State, next);
    }

    /// <summary>The state currently stored for <paramref name="tabId"/>.</summary>
    /// <exception cref="ArgumentException">The tab has not been observed yet.</exception>
    public TabLifecycleState GetState(string tabId)
    {
        if (!_tracks.TryGetValue(tabId, out var track))
        {
            throw new ArgumentException($"Unknown tab id '{tabId}'.", nameof(tabId));
        }

        return track.State;
    }

    /// <summary>
    /// Non-throwing state read for the HUD/task-manager badges: a tab that has
    /// not been observed yet (or was already pruned) reports
    /// <see cref="TabLifecycleState.Active"/>.
    /// </summary>
    public bool TryGetState(string tabId, out TabLifecycleState state)
    {
        if (!string.IsNullOrWhiteSpace(tabId) && _tracks.TryGetValue(tabId, out var track))
        {
            state = track.State;
            return true;
        }

        state = TabLifecycleState.Active;
        return false;
    }

    /// <summary>
    /// Stores the state reached after <see cref="Observation.NextState"/> was
    /// applied successfully.
    /// </summary>
    /// <exception cref="ArgumentException">The tab has not been observed yet.</exception>
    public void SetState(string tabId, TabLifecycleState state)
    {
        if (!_tracks.TryGetValue(tabId, out var track))
        {
            throw new ArgumentException($"Unknown tab id '{tabId}'.", nameof(tabId));
        }

        track.State = state;
    }

    /// <summary>
    /// Resets a tab for activation and returns the state it had before the
    /// reset. Both the hidden clock and the stored state go back to Active, so
    /// the policy's <c>Math.Max</c> clamp cannot keep a visible tab frozen. The
    /// audio timestamp is intentionally kept: a tab that was audible shortly
    /// before activation still keeps its protection tail when hidden again.
    /// </summary>
    public TabLifecycleState ResetForActivation(string tabId)
    {
        if (!_tracks.TryGetValue(tabId, out var track))
        {
            return TabLifecycleState.Active;
        }

        var previous = track.State;
        track.State = TabLifecycleState.Active;
        track.HiddenSince = null;
        return previous;
    }

    /// <summary>Drops all bookkeeping for a closed tab.</summary>
    public void Remove(string tabId) => _tracks.Remove(tabId);

    private Track GetOrCreate(string tabId, DateTimeOffset now)
    {
        if (_tracks.TryGetValue(tabId, out var existing))
        {
            return existing;
        }

        var track = new Track { FirstSeenAt = now };
        _tracks[tabId] = track;
        return track;
    }

    private static TimeSpan AudioStoppedAge(Track track, DateTimeOffset now, LifecycleThresholds thresholds)
    {
        if (track.LastAudibleAt is { } lastAudibleAt)
        {
            return NonNegative(now - lastAudibleAt);
        }

        // Never audible: report the real age of the tab, but never an age that
        // the policy's strict "< AudioProtection" exemption would misread as a
        // fresh stop. Larger real ages stay untouched.
        var age = NonNegative(now - track.FirstSeenAt);
        return age >= thresholds.AudioProtection ? age : thresholds.AudioProtection;
    }

    private static TimeSpan NonNegative(TimeSpan elapsed) => elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;

    /// <summary>One observation: the signals fed to the policy, the stored state
    /// before the policy ran, and the policy's decision.</summary>
    public sealed record Observation(
        TabSignals Signals,
        TabLifecycleState CurrentState,
        TabLifecycleState NextState);

    private sealed class Track
    {
        public DateTimeOffset FirstSeenAt { get; init; }

        public DateTimeOffset? HiddenSince { get; set; }

        public DateTimeOffset? LastAudibleAt { get; set; }

        public TabLifecycleState State { get; set; } = TabLifecycleState.Active;
    }
}
