namespace Skiff.Core.Shell;

/// <summary>One painted frame of the load progress bar.</summary>
/// <param name="Fraction">Width fraction of the bar row, [0,1].</param>
/// <param name="Opacity">Bar opacity, [0,1]; 0 while hidden.</param>
/// <param name="Visible">Whether the bar should paint at all.</param>
public sealed record LoadProgressSnapshot(double Fraction, double Opacity, bool Visible);

/// <summary>
/// Chrome-like page-load progress curve as a pure function of the navigation
/// timestamps: an instant jump so the bar appears immediately, an asymptotic
/// creep that never reaches 1 while loading, a short ramp to 1 once the
/// navigation completes, then a fade-out and hidden. The shell keeps one
/// (start, complete) pair per tab and paints whatever this returns, so tab
/// switches and background loads need no extra state.
/// </summary>
public static class LoadProgressModel
{
    /// <summary>Fraction shown at the instant a navigation starts.</summary>
    public const double InitialJump = 0.1;

    /// <summary>Asymptote of the loading creep; the bar never claims done.</summary>
    public const double CreepCap = 0.8;

    /// <summary>Time constant of the asymptotic creep.</summary>
    public static readonly TimeSpan CreepTau = TimeSpan.FromSeconds(2.5);

    /// <summary>Ramp from the creep fraction to 1 after completion.</summary>
    public static readonly TimeSpan FinishDuration = TimeSpan.FromMilliseconds(250);

    /// <summary>Fade-out after the ramp; hidden once it elapses.</summary>
    public static readonly TimeSpan FadeDuration = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Computes the bar frame. <paramref name="startedAt"/> null means no load
    /// ever started (hidden). A <paramref name="completedAt"/> at or before the
    /// start is stale (previous navigation) and ignored. Times in the future
    /// clamp to the start so a clock skew cannot produce negative progress.
    /// </summary>
    public static LoadProgressSnapshot Compute(
        DateTimeOffset? startedAt,
        DateTimeOffset? completedAt,
        DateTimeOffset now)
    {
        if (startedAt is not { } start)
        {
            return new LoadProgressSnapshot(0, 0, false);
        }

        var elapsed = Math.Max(0, (now - start).TotalSeconds);
        var loadingFraction = InitialJump + (CreepCap - InitialJump) * (1 - Math.Exp(-elapsed / CreepTau.TotalSeconds));

        if (completedAt is not { } complete || complete <= start)
        {
            return new LoadProgressSnapshot(loadingFraction, 1, true);
        }

        var sinceComplete = Math.Max(0, (now - complete).TotalMilliseconds);
        var finishMs = FinishDuration.TotalMilliseconds;
        var fadeMs = FadeDuration.TotalMilliseconds;

        if (sinceComplete < finishMs)
        {
            var atComplete = InitialJump + (CreepCap - InitialJump)
                * (1 - Math.Exp(-Math.Max(0, (complete - start).TotalSeconds) / CreepTau.TotalSeconds));
            var fraction = atComplete + (1 - atComplete) * (sinceComplete / finishMs);
            return new LoadProgressSnapshot(fraction, 1, true);
        }

        if (sinceComplete < finishMs + fadeMs)
        {
            var opacity = 1 - (sinceComplete - finishMs) / fadeMs;
            return new LoadProgressSnapshot(1, opacity, true);
        }

        return new LoadProgressSnapshot(0, 0, false);
    }
}
