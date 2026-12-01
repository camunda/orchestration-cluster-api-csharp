using Microsoft.Extensions.Time.Testing;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Tests for backpressure management, mirroring the JS SDK's backpressure tests.
/// </summary>
public class BackpressureTests
{
    private static BackpressureManager Manager(BackpressureConfig config, TimeProvider? clock = null) =>
        new(config, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, clock ?? TimeProvider.System);

    /// <summary>A manager capped at one permit: the gate starts unlimited, and the first signal caps it at InitialMax.</summary>
    private static BackpressureManager CappedAtOne()
    {
        var bp = Manager(new BackpressureConfig { InitialMax = 1 });
        bp.RecordBackpressure();
        Assert.Equal(1, bp.GetState().PermitsMax);
        return bp;
    }

    [Fact]
    public void InitialStateIsHealthyAndUnlimited()
    {
        var state = Manager(new BackpressureConfig()).GetState();

        Assert.Equal("healthy", state.Severity);
        Assert.Equal(0, state.Consecutive);
        Assert.Null(state.PermitsMax); // unlimited until the first backpressure signal
    }

    [Fact]
    public void FirstSignalCapsAtInitialMaxThenScalesDown()
    {
        var bp = Manager(new BackpressureConfig()); // InitialMax 16, SoftFactor 0.7

        bp.RecordBackpressure();
        Assert.Equal(12, bp.GetState().PermitsMax); // ceil(16 * 0.7)
        Assert.Equal(1, bp.GetState().Consecutive);
        Assert.Equal("soft", bp.GetState().Severity);

        bp.RecordBackpressure();
        Assert.Equal(2, bp.GetState().Consecutive);
        Assert.Equal(9, bp.GetState().PermitsMax); // ceil(12 * 0.7)
    }

    [Fact]
    public void SevereThresholdTriggersWhenExceeded()
    {
        var bp = Manager(new BackpressureConfig { SevereThreshold = 2 });

        bp.RecordBackpressure();
        bp.RecordBackpressure();
        Assert.Equal("severe", bp.GetState().Severity);
    }

    [Fact]
    public void LegacyProfileIsObserveOnly()
    {
        var bp = Manager(new BackpressureConfig { ObserveOnly = true, Enabled = false });

        bp.RecordBackpressure();
        Assert.Null(bp.GetState().PermitsMax);
        Assert.Equal(1, bp.GetState().Consecutive); // still observed
    }

    [Fact]
    public async Task ObserveOnlyNeverQueues()
    {
        var bp = Manager(new BackpressureConfig { ObserveOnly = true, InitialMax = 1 });
        bp.RecordBackpressure();
        bp.RecordBackpressure();
        bp.RecordBackpressure();

        // Far more than InitialMax at once: none of them waits.
        var tokens = new List<Contract.PermitToken>();
        for (var i = 0; i < 20; i++)
            tokens.Add(await bp.AcquireAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            bp.Release(ref t);
        }
        Assert.Equal(0, bp.Outstanding);
    }

    [Fact]
    public async Task DuplicateReleaseOfTheSameToken_DoesNotFreeAnotherHoldersPermit()
    {
        var bp = Manager(new BackpressureConfig { InitialMax = 1 });
        bp.RecordBackpressure(); // cap the gate so occupancy is enforced

        var a = await bp.AcquireAsync();
        var waitingB = bp.AcquireAsync();
        bp.Release(ref a);
        var b = await waitingB.WaitAsync(TimeSpan.FromSeconds(5));

        bp.Release(ref a); // duplicate: must be a no-op
        Assert.Equal(1, bp.Outstanding);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bp.AcquireAsync(cts.Token));

        bp.Release(ref b);
        Assert.Equal(0, bp.Outstanding);
    }

    [Fact]
    public async Task AcquireAndReleaseBalance()
    {
        var bp = Manager(new BackpressureConfig { InitialMax = 2 });

        var a = await bp.AcquireAsync();
        var b = await bp.AcquireAsync();
        Assert.Equal(2, bp.Outstanding);
        bp.Release(ref a);
        bp.Release(ref b);
        Assert.Equal(0, bp.Outstanding);
    }

    [Fact]
    public async Task PermitsTakenWhileUnlimited_CountAgainstTheNewCap()
    {
        // A permit acquired before the gate was capped still occupies capacity after it:
        // the generation on its token routes its release to the carried count.
        var bp = Manager(new BackpressureConfig { InitialMax = 1 });
        var early = await bp.AcquireAsync();

        bp.RecordBackpressure(); // cap 1, held by the early permit
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bp.AcquireAsync(cts.Token));

        var waiting = bp.AcquireAsync();
        bp.Release(ref early);
        var late = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        bp.Release(ref late);
        Assert.Equal(0, bp.Outstanding);
    }

    // ---- Zero / negative capacity must be rejected (#479 review) ----
    // A gate constructed with a nonpositive cap can never admit a request: a zero
    // InitialMax queues every acquisition forever, and a zero Floor lets the cap
    // degrade to zero and stall. Reject the misconfiguration at construction rather
    // than wedge the gate at runtime.

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_RejectsNonPositiveInitialMax(int initialMax)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new BackpressureManager(
                new BackpressureConfig { InitialMax = initialMax },
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                TimeProvider.System));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_RejectsNonPositiveFloor(int floor)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new BackpressureManager(
                new BackpressureConfig { Floor = floor },
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                TimeProvider.System));
    }

    [Fact]
    public void Constructor_AllowsNonPositiveCaps_WhenGateDisabled()
    {
        // Observe-only / disabled managers never open the gate, so a nonpositive cap
        // is inert and must not throw.
        var bp = new BackpressureManager(
            new BackpressureConfig { Enabled = false, InitialMax = 0, Floor = 0 },
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            TimeProvider.System);

        Assert.Null(bp.GetState().PermitsMax);
    }

    // ---- Recovery must continue past the first interval (#479 review) ----
    // Severity decay and permit recovery were coupled in one block: the first healthy
    // completion after the quiet period zeroed _consecutive *and* raised the cap once,
    // so every later completion skipped the block and the cap stuck one step above the
    // floor even after the broker recovered.

    [Fact]
    public void RecordHealthy_KeepsRecoveringPermits_AcrossMultipleIntervals()
    {
        var clock = new FakeTimeProvider();
        var bp = new BackpressureManager(
            new BackpressureConfig
            {
                InitialMax = 16,
                SevereThreshold = 3,
                SevereFactor = 0.5,
                SoftFactor = 0.7,
                Floor = 1,
                RecoveryStep = 1,
                DecayQuietMs = 1000,
                RecoveryIntervalMs = 1000,
            },
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            clock);

        // Three consecutive signals shrink the cap well below the initial 16.
        bp.RecordBackpressure();
        bp.RecordBackpressure();
        bp.RecordBackpressure();
        var degraded = bp.GetState().PermitsMax;
        Assert.True(degraded < 16);

        // Cross the quiet period: the first healthy completion decays severity and
        // recovers one step.
        clock.Advance(TimeSpan.FromMilliseconds(1500));
        bp.RecordHealthy();
        var afterFirst = bp.GetState().PermitsMax;
        Assert.True(afterFirst > degraded);

        // The regression: subsequent healthy completions (one per recovery interval)
        // must keep restoring capacity instead of stopping after the first increment.
        clock.Advance(TimeSpan.FromMilliseconds(1000));
        bp.RecordHealthy();
        var afterSecond = bp.GetState().PermitsMax;
        Assert.True(afterSecond > afterFirst);

        clock.Advance(TimeSpan.FromMilliseconds(1000));
        bp.RecordHealthy();
        Assert.True(bp.GetState().PermitsMax > afterSecond);
    }

    [Fact]
    public void RecordHealthy_RecoversOnlyOncePerRecoveryInterval()
    {
        var clock = new FakeTimeProvider();
        var bp = Manager(new BackpressureConfig
        {
            InitialMax = 4,
            RecoveryStep = 1,
            DecayQuietMs = 1000,
            RecoveryIntervalMs = 1000,
        }, clock);

        bp.RecordBackpressure(); // capped at 4, then ceil(4 * 0.7) = 3
        Assert.Equal(3, bp.GetState().PermitsMax);

        clock.Advance(TimeSpan.FromMilliseconds(1500));
        bp.RecordHealthy(); // quiet: soft -> healthy, then grows by 3/2 -> 5
        Assert.Equal(5, bp.GetState().PermitsMax);

        // A second healthy completion within the same recovery interval must not
        // recover again: recovery is rate-limited by the clock, not by call count.
        bp.RecordHealthy();
        Assert.Equal(5, bp.GetState().PermitsMax);
    }

    // ---- Recovery is additive, and only up to InitialMax, until the system is quiet ----
    // A success recorded soon after a backpressure signal may only step the cap back up
    // towards InitialMax; growing past it (multiplicatively) needs a quiet period since
    // the last signal, so queued requests are not flooded into a broker still shedding load.

    [Fact]
    public void RecordHealthy_GrowsPastInitialMax_OnlyAfterQuietPeriod()
    {
        var clock = new FakeTimeProvider();
        var bp = Manager(new BackpressureConfig
        {
            InitialMax = 4,
            RecoveryStep = 1,
            DecayQuietMs = 2000,
            RecoveryIntervalMs = 1000,
        }, clock);

        bp.RecordBackpressure(); // 3
        Assert.Equal(3, bp.GetState().PermitsMax);

        clock.Advance(TimeSpan.FromMilliseconds(1000));
        bp.RecordHealthy(); // still soft: +1, capped at InitialMax
        Assert.Equal(4, bp.GetState().PermitsMax);
        Assert.Equal("soft", bp.GetState().Severity);

        clock.Advance(TimeSpan.FromMilliseconds(1000));
        bp.RecordHealthy(); // 2000 ms is not past the quiet period: stays at InitialMax
        Assert.Equal(4, bp.GetState().PermitsMax);

        clock.Advance(TimeSpan.FromMilliseconds(1000)); // 3000 ms past the signal
        bp.RecordHealthy(); // healthy: 4 * 3/2
        Assert.Equal("healthy", bp.GetState().Severity);
        Assert.Equal(6, bp.GetState().PermitsMax);
    }

    [Fact]
    public void Gate_StaysCapped_WhenTheWallClockStepsBackwards()
    {
        // The kernel treats a backwards clock step as a wrap (a huge elapsed time). A wall-clock
        // correction must not read as 30 s of health and reopen the gate at once. The SDK's
        // live clock (CamundaTimeProvider) is non-decreasing and is what prevents it (ruling 2a).
        var clock = new SettableClock();
        var bp = Manager(new BackpressureConfig { DecayQuietMs = 1000, RecoveryIntervalMs = 1000 }, new CamundaTimeProvider(clock));

        bp.RecordBackpressure();
        clock.Now += TimeSpan.FromMilliseconds(1500);
        bp.RecordHealthy(); // healthy from here
        clock.Now -= TimeSpan.FromMilliseconds(1);
        bp.RecordHealthy();
        clock.Now += TimeSpan.FromMilliseconds(1000);
        bp.RecordHealthy();

        Assert.NotNull(bp.GetState().PermitsMax);
    }

    [Fact]
    public void Gate_ReturnsToUnlimited_AfterSustainedHealth()
    {
        var clock = new FakeTimeProvider();
        var bp = Manager(new BackpressureConfig { DecayQuietMs = 1000, RecoveryIntervalMs = 1000 }, clock);

        bp.RecordBackpressure();
        Assert.NotNull(bp.GetState().PermitsMax);

        for (var i = 0; i < 40; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(1000));
            bp.RecordHealthy();
        }
        Assert.Null(bp.GetState().PermitsMax);
    }

    // ---- A pre-cancelled token must not be granted a permit (#479 review) ----
    // With free capacity the fast path returned a permit without observing the
    // cancellation token, whereas the previous SemaphoreSlim.WaitAsync(ct) rejected an
    // already-cancelled acquisition. InvokeWithRetryAsync would then start the
    // operation (and serialize its body) despite cancellation.

    [Fact]
    public async Task AcquireAsync_Throws_WhenTokenAlreadyCancelled_WithFreeCapacity()
    {
        var bp = new BackpressureManager(
            new BackpressureConfig { InitialMax = 4 },
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            TimeProvider.System);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Free capacity is available, yet the pre-cancelled token must still win.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bp.AcquireAsync(cts.Token));

        // No permit may have been consumed by the cancelled acquisition.
        Assert.Equal(0, bp.Outstanding);
    }

    [Fact]
    public async Task AcquireAsync_Throws_WhenTokenAlreadyCancelled_WhileQueued()
    {
        var bp = CappedAtOne();

        _ = await bp.AcquireAsync(); // hold the only permit so the next acquire must queue

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bp.AcquireAsync(cts.Token));
    }

    // ---- Cancelled waiters must be removed from the queue, not retained (#479 review) ----
    // With a plain FIFO queue a cancelled waiter stayed enqueued until a release dequeued
    // and discarded it, so repeated cancelled acquisitions under a held permit grew the
    // queue without bound — retaining completed waiter tasks and their tokens after the
    // callers had finished. Cancelled nodes are now removed under _gate.

    [Fact]
    public async Task AcquireAsync_CancelledWaiters_DoNotAccumulateOrBlockLaterWaiters()
    {
        var bp = CappedAtOne();

        var held = await bp.AcquireAsync(); // hold the only permit so every later acquire must queue

        // Cancel many queued acquisitions while the permit stays held. Under the old
        // queue these stacked up as dead waiters; now each is removed as it cancels.
        for (var i = 0; i < 50; i++)
        {
            using var cts = new CancellationTokenSource();
            var queued = bp.AcquireAsync(cts.Token);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await queued);
        }

        // A waiter that is still pending must be granted the released permit — the
        // cancelled acquisitions must not have consumed capacity or left dead weight
        // ahead of it.
        var pending = bp.AcquireAsync();
        bp.Release(ref held);
        var granted = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        // Releasing the pending waiter returns the gate to full capacity: a fresh
        // acquire is granted immediately (fast path), proving no permit leaked.
        bp.Release(ref granted);
        await bp.AcquireAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AcquireAsync_DisposeDuringContention_FaultsOnlyLiveWaiters()
    {
        var bp = CappedAtOne();

        _ = await bp.AcquireAsync(); // hold the only permit

        // A cancelled waiter is removed from the queue, so Dispose must not try to fault
        // it — only the still-pending waiter is faulted.
        using var cts = new CancellationTokenSource();
        var cancelled = bp.AcquireAsync(cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelled);

        var pending = bp.AcquireAsync();
        bp.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await pending);
    }

    // ---- Cancellation cleanup racing Dispose must not throw InvalidOperationException ----
    // WaitAsync(ct)'s cancellation continuation is scheduled asynchronously
    // (RunContinuationsAsynchronously), so Dispose() can drain the queue — detaching the
    // node and faulting its source — before the cancellation handler re-acquires _gate.
    // The handler then found the source not-successfully-completed and ran an
    // UNCONDITIONAL _waiters.Remove(node) on the already-detached node, throwing
    // InvalidOperationException and replacing the intended cancellation exception
    // (#480 review 5677142565). The removal must be guarded by the node still belonging
    // to the queue.

    [Fact]
    public async Task AcquireAsync_CancellationRacingDispose_ThrowsCancellationNotInvalidOperation()
    {
        // The race window is narrow, so loop to make the interleaving likely. Each
        // iteration is independent; any InvalidOperationException from the cancellation
        // path fails the test. Iteration count is a safety net, not a correctness
        // signal — the assertion is the deterministic guard.
        for (var iter = 0; iter < 2000; iter++)
        {
            var bp = CappedAtOne();

            _ = await bp.AcquireAsync(); // hold the only permit so the next acquire must queue

            using var cts = new CancellationTokenSource();
            var queued = bp.AcquireAsync(cts.Token);

            // Race the waiter's cancellation against disposal of the manager.
            var cancelTask = Task.Run(() => cts.Cancel());
            var disposeTask = Task.Run(() => bp.Dispose());
            await Task.WhenAll(cancelTask, disposeTask);

            // The queued acquisition must observe either its cancellation (the caller's
            // token) or the disposal fault — but never InvalidOperationException, which
            // would prove the cancellation handler removed a node Dispose had detached.
            var ex = await Record.ExceptionAsync(async () => await queued);
            Assert.True(
                ex is OperationCanceledException or ObjectDisposedException,
                $"iter {iter}: expected cancellation/disposal but got {(ex == null ? "no exception" : ex.GetType().Name)}: {ex?.Message}");
        }
    }

    private sealed class SettableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
