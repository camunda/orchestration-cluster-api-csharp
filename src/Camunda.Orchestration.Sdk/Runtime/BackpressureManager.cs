using Camunda.Orchestration.Sdk.Contract;
using Microsoft.Extensions.Logging;

namespace Camunda.Orchestration.Sdk;

/// <summary>
/// Adaptive backpressure management. Mirrors the JS SDK's BackpressureManager.
/// Every counter and limit decision is the contract kernel's <see cref="HttpGateState"/>;
/// this class owns only what the kernel cannot: the lock, the FIFO waiter queue, the clock,
/// cancellation and logging.
/// </summary>
/// <remarks>
/// The gate starts unlimited. The first backpressure signal caps it at
/// <see cref="BackpressureConfig.InitialMax"/> and scales it down (soft, then severe);
/// healthy responses grow it back and, after sustained health, return it to unlimited.
/// <see cref="AcquireAsync"/> returns the <see cref="PermitToken"/> that
/// <see cref="Release(PermitToken)"/> must be given back: the token's generation keeps a
/// permit counted in one epoch from draining another epoch's in-flight count.
/// </remarks>
internal sealed class BackpressureManager : IDisposable, IAsyncDisposable
{
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private long _lastWallMs = long.MinValue;

    // All mutable state below is guarded by _lock. The waiter queue is a LinkedList so a
    // cancelled acquisition can remove its own node under the lock (#479 review).
    private readonly object _lock = new();
    private readonly LinkedList<TaskCompletionSource<PermitToken>> _waiters = new();
    private readonly bool _enabled;
    private HttpGateState _gate;
    private bool _disposed;

    public BackpressureManager(BackpressureConfig config, ILogger logger, TimeProvider timeProvider)
    {
        _logger = logger;
        _timeProvider = timeProvider;

        if (config.Enabled && !config.ObserveOnly)
        {
            // A nonpositive cap can never admit a request. Reject the misconfiguration here
            // rather than let the kernel silently clamp it (#479).
            ArgumentOutOfRangeException.ThrowIfLessThan(config.InitialMax, 1);
            ArgumentOutOfRangeException.ThrowIfLessThan(config.Floor, 1);
        }

        // A disabled gate never queues a request, but still tracks the signals (observe-only)
        // so GetBackpressureState keeps reporting them.
        _enabled = config.Enabled;
        _gate = HttpGateState.Make(
            observeOnly: config.ObserveOnly || !config.Enabled,
            bootstrap: config.InitialMax,
            floor: config.Floor,
            softNum: Percent(config.SoftFactor),
            softDen: 100,
            severeNum: Percent(config.SevereFactor),
            severeDen: 100,
            growNum: 3,
            growDen: 2,
            severeThreshold: config.SevereThreshold,
            recoveryInterval: config.RecoveryIntervalMs,
            recoveryStep: config.RecoveryStep,
            decayQuietMs: config.DecayQuietMs,
            unlimitedAfterMs: 30_000);
    }

    // Factors are configured as fractions (0.7); the kernel takes a ratio of integers.
    private static long Percent(double factor) => (long)Math.Round(factor * 100, MidpointRounding.AwayFromZero);

    // The kernel reads any backwards step of its clock as a wrap, so a wall-clock correction
    // would look like a very long quiet period and reopen the gate at once. Clamp the wall
    // clock to never run backwards (the SDK's timing is wall-clock only). Called under _lock.
    private long NowMs()
    {
        var wall = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        if (wall > _lastWallMs)
            _lastWallMs = wall;
        return Kernel.GateClock(_lastWallMs);
    }

    /// <summary>
    /// Waits for a permit and returns its token. A disabled gate hands out an uncounted token
    /// immediately; releasing it is a no-op.
    /// </summary>
    public async Task<PermitToken> AcquireAsync(CancellationToken ct = default)
    {
        if (!_enabled)
            return default;

        TaskCompletionSource<PermitToken> tcs;
        LinkedListNode<TaskCompletionSource<PermitToken>> node;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Honor cancellation before granting or queuing a permit, so a pre-cancelled call
            // never starts its operation (#479).
            ct.ThrowIfCancellationRequested();

            // FIFO: only take a permit directly when nobody is queued ahead of us.
            if (_waiters.Count == 0)
            {
                var permit = _gate.AcquirePermit();
                if (permit.Acquired)
                    return permit.Token;
            }

            tcs = new TaskCompletionSource<PermitToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            node = _waiters.AddLast(tcs);
        }

        try
        {
            return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_lock)
            {
                if (tcs.Task.IsCompletedSuccessfully)
                {
                    // The grant won the race: give the permit back so it is not leaked.
                    var token = tcs.Task.Result;
                    _gate.ReleasePermit(ref token);
                    GrantWaitersLocked();
                }
                else if (node.List == _waiters)
                {
                    // Still queued: unqueue it so no later release grants it an unreturned
                    // permit. A node Dispose() already detached has had its fate resolved (#480).
                    _waiters.Remove(node);
                    tcs.TrySetCanceled(ct);
                }
            }

            throw;
        }
    }

    /// <summary>Returns a permit taken by <see cref="AcquireAsync"/>. Releasing a token twice is a no-op.</summary>
    public void Release(PermitToken token)
    {
        if (!_enabled || !token.Counted)
            return;

        lock (_lock)
        {
            _gate.ReleasePermit(ref token);
            GrantWaitersLocked();
        }
    }

    /// <summary>
    /// Hands permits to queued waiters, in order, while the kernel grants them. A waiter that
    /// was cancelled meanwhile gives its permit straight back. Caller must hold <see cref="_lock"/>.
    /// </summary>
    private void GrantWaitersLocked()
    {
        while (_waiters.Count > 0)
        {
            var permit = _gate.AcquirePermit();
            if (!permit.Acquired)
                return;

            var waiter = _waiters.First!.Value;
            _waiters.RemoveFirst();
            if (!waiter.TrySetResult(permit.Token))
            {
                var token = permit.Token;
                _gate.ReleasePermit(ref token);
            }
        }
    }

    public void RecordBackpressure()
    {
        lock (_lock)
        {
            var before = _gate.ReportedPermitsMax;
            _gate.OnHttpBackpressure(NowMs());
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Backpressure: signal (consecutive={Consecutive}, severity={Severity}); permits {Old} -> {New} (0 = unlimited)",
                    _gate.Consecutive, _gate.Severity, before, _gate.ReportedPermitsMax);
        }
    }

    public void RecordHealthy()
    {
        lock (_lock)
        {
            var before = _gate.ReportedPermitsMax;
            _gate.OnHttpHealthy(NowMs());
            if (before != _gate.ReportedPermitsMax && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Backpressure: recovering permits {Old} -> {New} (0 = unlimited)",
                    before, _gate.ReportedPermitsMax);
            // A raised cap (or a return to unlimited) may admit queued waiters immediately.
            GrantWaitersLocked();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;

            // Fault queued waiters so a dispose during contention does not hang them; in-flight
            // holders release normally.
            while (_waiters.Count > 0)
            {
                var waiter = _waiters.First!.Value;
                _waiters.RemoveFirst();
                waiter.TrySetException(new ObjectDisposedException(nameof(BackpressureManager)));
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public BackpressureState GetState()
    {
        lock (_lock)
        {
            return new()
            {
                Severity = _gate.Severity switch
                {
                    GateSeverity.Healthy => "healthy",
                    GateSeverity.Soft => "soft",
                    _ => "severe",
                },
                // Null when nothing caps requests: the gate is disabled, observe-only, or unlimited.
                PermitsMax = _enabled && !_gate.ObserveOnly && !_gate.Unlimited ? _gate.PermitsMax : null,
                Consecutive = _gate.Consecutive,
            };
        }
    }

    /// <summary>Permits currently counted (in flight plus carried over from earlier epochs).</summary>
    internal int Outstanding
    {
        get
        {
            lock (_lock)
                return _gate.Outstanding;
        }
    }
}

/// <summary>A snapshot of the client's adaptive backpressure gate.</summary>
public sealed class BackpressureState
{
    /// <summary><c>healthy</c>, <c>soft</c> or <c>severe</c>.</summary>
    public string Severity { get; init; } = "healthy";

    /// <summary>The current concurrency cap, or null when nothing caps requests (unlimited, observe-only or disabled).</summary>
    public int? PermitsMax { get; init; }

    /// <summary>Consecutive backpressure signals since the gate last became healthy.</summary>
    public int Consecutive { get; init; }
}
