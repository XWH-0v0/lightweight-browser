using Skiff.Core.Diagnostics;
using Skiff.Core.Memory;
using Skiff.Core.Player;
using Skiff.Core.Restart;

namespace Skiff.Core.Tests;

/// <summary>
/// Task 11 orchestration contract, exercised entirely through a fake
/// <see cref="IRestartServices"/>: the orchestrator owns sequencing, outcome
/// routing and exception containment, never WebView2 types. The fake records the
/// exact call sequence and models the one piece of state the orchestrator cannot
/// see through the pinned interface: whether the old instance was already
/// released by the swap (rollback then throws) or is still alive.
/// </summary>
public class RestartOrchestratorTests
{
    private const string TabId = "tab-1";
    private const string Handle = "handle-1";

    [Fact]
    public async Task Run_Happy_Path_Prewarms_Swaps_Verifies_And_Releases_Old()
    {
        var svc = new FakeRestartServices();

        var outcome = await RestartOrchestrator.RunAsync(TabId, RestartDecision.PrewarmRestart, svc);

        Assert.Equal(RestartOutcome.Done, outcome);
        Assert.Equal(
            new[]
            {
                $"Capture:{TabId}",
                "Prewarm:https://www.bilibili.com/video/BV1test:101",
                $"WaitReady:{Handle}:101",
                $"Swap:{TabId}:{Handle}",
                $"Verify:{Handle}",
            },
            svc.Calls);
        Assert.True(svc.OldDisposed);
        Assert.True(svc.NewAlive);
        Assert.Empty(svc.DisposedHandles);
    }

    [Fact]
    public async Task Run_Capture_Null_Aborts_Without_Prewarm_Or_Swap()
    {
        // Review Focus 1: no capturable main video means no restart machinery at all.
        var svc = new FakeRestartServices { CaptureResult = null };

        var outcome = await RestartOrchestrator.RunAsync(TabId, RestartDecision.PrewarmRestart, svc);

        Assert.Equal(RestartOutcome.AbortedNoState, outcome);
        Assert.Equal(new[] { $"Capture:{TabId}" }, svc.Calls);
        Assert.Empty(svc.DisposedHandles);
        Assert.False(svc.OldDisposed);
    }

    [Fact]
    public async Task Run_WaitReady_False_Aborts_Keeps_Old_And_Disposes_Prewarm()
    {
        // Review Focus 3: a prewarm that never becomes ready is thrown away while
        // the old (still playing) instance is left untouched.
        var svc = new FakeRestartServices { WaitReadyResult = false };

        var outcome = await RestartOrchestrator.RunAsync(TabId, RestartDecision.PrewarmRestart, svc);

        Assert.Equal(RestartOutcome.AbortedTimeout, outcome);
        Assert.Equal(
            new[] { $"Capture:{TabId}", "Prewarm:https://www.bilibili.com/video/BV1test:101", $"WaitReady:{Handle}:101", $"DisposeHandle:{Handle}" },
            svc.Calls);
        Assert.Equal(new[] { Handle }, svc.DisposedHandles);
        Assert.False(svc.OldDisposed);
    }

    [Fact]
    public async Task Run_Verify_False_With_Old_Alive_Rolls_Back()
    {
        var svc = new FakeRestartServices { VerifyResult = false, OldAliveAfterSwap = true };

        var outcome = await RestartOrchestrator.RunAsync(TabId, RestartDecision.PrewarmRestart, svc);

        Assert.Equal(RestartOutcome.RolledBack, outcome);
        Assert.Equal($"Rollback:{TabId}:{Handle}", svc.Calls[^1]);
        Assert.False(svc.OldDisposed);
        Assert.True(svc.NewDisposed);
    }

    [Fact]
    public async Task Run_Verify_False_With_Old_Already_Released_Cold_Restarts()
    {
        // The pinned interface has no "is the old instance alive" query: the
        // rollback implementation reports that it cannot restore the old instance
        // by throwing, which routes the orchestrator to the cold-rebuild path.
        var svc = new FakeRestartServices { VerifyResult = false, OldAliveAfterSwap = false };

        var outcome = await RestartOrchestrator.RunAsync(TabId, RestartDecision.PrewarmRestart, svc);

        Assert.Equal(RestartOutcome.ColdRestarted, outcome);
        Assert.Equal(
            new[] { $"Rollback:{TabId}:{Handle}", $"ColdRestart:{TabId}" },
            svc.Calls.TakeLast(2));
        Assert.True(svc.OldDisposed);
    }

    [Fact]
    public async Task Run_DeferLowMemory_Cold_Restarts_Without_Prewarm()
    {
        var svc = new FakeRestartServices();

        var outcome = await RestartOrchestrator.RunAsync(TabId, RestartDecision.DeferLowMemory, svc);

        Assert.Equal(RestartOutcome.Deferred, outcome);
        Assert.Equal(new[] { $"Capture:{TabId}", $"ColdRestart:{TabId}" }, svc.Calls);
        Assert.DoesNotContain(svc.Calls, call => call.StartsWith("Prewarm:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Run_None_Makes_No_Service_Calls()
    {
        var svc = new FakeRestartServices();

        var outcome = await RestartOrchestrator.RunAsync(TabId, RestartDecision.None, svc);

        Assert.Equal(RestartOutcome.Deferred, outcome);
        Assert.Empty(svc.Calls);
    }

    [Fact]
    public async Task Run_Swap_Failure_Rolls_Back_In_Place()
    {
        var svc = new FakeRestartServices { ThrowOnSwap = true };

        var outcome = await RestartOrchestrator.RunAsync(TabId, RestartDecision.PrewarmRestart, svc);

        Assert.Equal(RestartOutcome.RolledBack, outcome);
        Assert.Equal($"Rollback:{TabId}:{Handle}", svc.Calls[^1]);
        Assert.False(svc.OldDisposed);
    }

    [Fact]
    public async Task Run_Verify_Exception_Rolls_Back_Instead_Of_Escaping()
    {
        var svc = new FakeRestartServices { ThrowOnVerify = true, OldAliveAfterSwap = true };

        var outcome = await RestartOrchestrator.RunAsync(TabId, RestartDecision.PrewarmRestart, svc);

        Assert.Equal(RestartOutcome.RolledBack, outcome);
        Assert.Equal($"Rollback:{TabId}:{Handle}", svc.Calls[^1]);
    }

    [Fact]
    public async Task Run_Prewarm_Failure_Aborts_In_Place_Without_Throwing()
    {
        var svc = new FakeRestartServices { ThrowOnPrewarm = true };

        var outcome = await RestartOrchestrator.RunAsync(TabId, RestartDecision.PrewarmRestart, svc);

        Assert.Equal(RestartOutcome.AbortedTimeout, outcome);
        Assert.Equal(new[] { $"Capture:{TabId}", "Prewarm:https://www.bilibili.com/video/BV1test:101" }, svc.Calls);
        Assert.False(svc.OldDisposed);
    }

    [Fact]
    public async Task Run_WaitReady_Exception_Aborts_And_Disposes_Prewarm()
    {
        var svc = new FakeRestartServices { ThrowOnWaitReady = true };

        var outcome = await RestartOrchestrator.RunAsync(TabId, RestartDecision.PrewarmRestart, svc);

        Assert.Equal(RestartOutcome.AbortedTimeout, outcome);
        Assert.Equal(new[] { Handle }, svc.DisposedHandles);
        Assert.False(svc.OldDisposed);
    }

    [Fact]
    public async Task Run_Abort_Survives_A_Failing_Prewarm_Dispose()
    {
        var svc = new FakeRestartServices { WaitReadyResult = false, ThrowOnDispose = true };

        var outcome = await RestartOrchestrator.RunAsync(TabId, RestartDecision.PrewarmRestart, svc);

        Assert.Equal(RestartOutcome.AbortedTimeout, outcome);
    }

    [Fact]
    public async Task Run_Cold_Restart_Failure_Defers_Without_Throwing()
    {
        var svc = new FakeRestartServices
        {
            VerifyResult = false,
            OldAliveAfterSwap = false,
            ThrowOnColdRestart = true,
        };

        var outcome = await RestartOrchestrator.RunAsync(TabId, RestartDecision.PrewarmRestart, svc);

        Assert.Equal(RestartOutcome.Deferred, outcome);
    }

    [Fact]
    public async Task Run_Rejects_Blank_TabId_And_Null_Services()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => RestartOrchestrator.RunAsync("  ", RestartDecision.PrewarmRestart, new FakeRestartServices()));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => RestartOrchestrator.RunAsync(TabId, RestartDecision.PrewarmRestart, null!));
    }

    [Fact]
    public void FormatEvent_Encodes_Outcome_Reason_And_Duration()
    {
        var text = RestartDiagnostics.FormatEvent(
            RestartOutcome.Done,
            "slope",
            TimeSpan.FromMilliseconds(4321));

        Assert.Equal("restart:Done;reason=slope;ms=4321", text);
    }

    [Fact]
    public void FormatEvent_Is_Ascii_And_Csv_Safe()
    {
        // Task 14 parses this comma-free event field out of the existing CSV export.
        var text = RestartDiagnostics.FormatEvent(
            RestartOutcome.RolledBack,
            "low memory, \"quoted\"\r\n",
            TimeSpan.FromMilliseconds(12.6));

        Assert.Equal("restart:RolledBack;reason=low-memory---quoted-;ms=13", text);
        Assert.DoesNotContain(',', text);
        Assert.DoesNotContain('"', text);
        Assert.DoesNotContain('\n', text);
        Assert.DoesNotContain('\r', text);
        Assert.All(text, character => Assert.True(character <= 0x7F));
    }

    [Fact]
    public void Restart_Event_Flows_Through_The_Existing_Csv_Export()
    {
        // Task 11 acceptance: the diagnostics CSV must carry restart events with
        // trigger reason, duration and outcome through the same DiagRow feed the
        // memory rows use.
        var row = new DiagRow(
            new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero),
            TabId,
            4242,
            RestartDiagnostics.Kind,
            123_456_789,
            RestartDiagnostics.FormatEvent(RestartOutcome.Done, "slope", TimeSpan.FromMilliseconds(4321)));

        var csv = CsvExporter.Export(new[] { row });

        Assert.Contains(",4242,Restart,123456789,restart:Done;reason=slope;ms=4321", csv);
    }

    private static PlayerState PlayingState() => new(
        "https://www.bilibili.com/video/BV1test",
        CurrentTime: 101.7,
        PlaybackRate: 1.5,
        Volume: 0.8,
        Muted: false,
        Fullscreen: false,
        PartIndex: 0,
        QualityLabel: "1080P",
        Paused: false);

    /// <summary>
    /// Deterministic <see cref="IRestartServices"/> fake. <see cref="OldDisposed"/>
    /// is set by a successful swap unless <see cref="OldAliveAfterSwap"/> models a
    /// failed old-instance close; <see cref="RollbackAsync"/> then decides whether
    /// a switch-back is still possible.
    /// </summary>
    private sealed class FakeRestartServices : IRestartServices
    {
        public List<string> Calls { get; } = [];

        public List<string> DisposedHandles { get; } = [];

        public PlayerState? CaptureResult { get; set; } = PlayingState();

        public bool WaitReadyResult { get; set; } = true;

        public bool VerifyResult { get; set; } = true;

        public bool OldAliveAfterSwap { get; set; }

        public bool OldDisposed { get; private set; }

        public bool NewDisposed { get; private set; }

        public bool NewAlive { get; private set; } = true;

        public bool ThrowOnPrewarm { get; set; }

        public bool ThrowOnWaitReady { get; set; }

        public bool ThrowOnSwap { get; set; }

        public bool ThrowOnVerify { get; set; }

        public bool ThrowOnColdRestart { get; set; }

        public bool ThrowOnDispose { get; set; }

        public Task<PlayerState?> CaptureAsync(string tabId)
        {
            Calls.Add($"Capture:{tabId}");
            return Task.FromResult(CaptureResult);
        }

        public Task<string> PrewarmAsync(string url, double t, CancellationToken ct)
        {
            Calls.Add($"Prewarm:{url}:{(long)t}");
            if (ThrowOnPrewarm)
            {
                throw new InvalidOperationException("prewarm failed");
            }

            return Task.FromResult(Handle);
        }

        public Task<bool> WaitReadyAsync(string handle, double targetTime, TimeSpan timeout)
        {
            Calls.Add($"WaitReady:{handle}:{(long)targetTime}");
            if (ThrowOnWaitReady)
            {
                throw new InvalidOperationException("wait ready failed");
            }

            return Task.FromResult(WaitReadyResult);
        }

        public Task SwapAsync(string oldTabId, string newHandle)
        {
            Calls.Add($"Swap:{oldTabId}:{newHandle}");
            if (ThrowOnSwap)
            {
                throw new InvalidOperationException("swap failed");
            }

            OldDisposed = !OldAliveAfterSwap;
            return Task.CompletedTask;
        }

        public Task<bool> VerifyAsync(string handle, PlayerState expected, TimeSpan window)
        {
            Calls.Add($"Verify:{handle}");
            if (ThrowOnVerify)
            {
                throw new InvalidOperationException("verify failed");
            }

            return Task.FromResult(VerifyResult);
        }

        public Task RollbackAsync(string oldTabId, string newHandle)
        {
            Calls.Add($"Rollback:{oldTabId}:{newHandle}");
            if (OldDisposed)
            {
                // The old instance no longer exists; only a cold rebuild can recover.
                throw new InvalidOperationException("old instance already released");
            }

            NewDisposed = true;
            NewAlive = false;
            return Task.CompletedTask;
        }

        public Task ColdRestartAsync(string tabId, PlayerState state)
        {
            Calls.Add($"ColdRestart:{tabId}");
            if (ThrowOnColdRestart)
            {
                throw new InvalidOperationException("cold restart failed");
            }

            return Task.CompletedTask;
        }

        public Task DisposeHandleAsync(string handle)
        {
            Calls.Add($"DisposeHandle:{handle}");
            DisposedHandles.Add(handle);
            if (ThrowOnDispose)
            {
                throw new InvalidOperationException("dispose failed");
            }

            return Task.CompletedTask;
        }
    }
}
