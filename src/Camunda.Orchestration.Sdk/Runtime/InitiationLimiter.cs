using Camunda.Orchestration.Sdk.Contract;

namespace Camunda.Orchestration.Sdk;

/// <summary>
/// The client's optional cap on initiating calls: the runtime adapter of the kernel machine
/// <see cref="InitiationLimiterState"/>. The machine decides every admission; this class only
/// serialises access to it, measures the time waited and wakes BLOCK waiters on a release or on disposal.
/// Every waiter asks the machine again after a release, so there is no queue order between them.
/// </summary>
internal sealed class InitiationLimiter : IDisposable
{
    private readonly object _lock = new();
    private readonly TimeProvider _time;
    private InitiationLimiterState _state;
    private TaskCompletionSource _changed = NewSignal();
    private bool _disposed;

    public InitiationLimiter(InitiationConfig config, TimeProvider time)
    {
        _time = time;
        _state = config.MaxInFlight > 0
            ? InitiationLimiterState.Make(
                config.MaxInFlight,
                config.Overflow == InitiationOverflowMode.Block ? InitiationOverflow.Block : InitiationOverflow.FailFast,
                config.MaxWaitMs)
            : InitiationLimiterState.Disabled();
    }

    /// <summary>Initiating calls admitted and not yet finished (0 while disabled).</summary>
    public int InFlight
    {
        get
        {
            lock (_lock)
                return _state.InFlight;
        }
    }

    /// <summary>
    /// Admits one initiating call for its whole duration, retries included. Throws
    /// <see cref="BackpressureException"/> (with no attempt made) when the machine rejects it, and
    /// <see cref="ObjectDisposedException"/> when the client is disposed before it is admitted.
    /// </summary>
    public async ValueTask<Lease> AcquireAsync(string operationId, CancellationToken ct)
    {
        var start = NowMs();
        var first = true;
        while (true)
        {
            Task changed;
            long remaining;
            lock (_lock)
            {
                // Everything the decision depends on is read under the lock, so waiting for the
                // lock cannot make it stale.
                ObjectDisposedException.ThrowIf(_disposed && _state.Enabled, typeof(CamundaClient));
                ct.ThrowIfCancellationRequested();
                // The first ask counts as no time waited, so MaxWaitMs = 0 still takes a free slot.
                var waited = first ? 0 : Math.Max(0, NowMs() - start);
                first = false;
                switch (_state.Acquire(waited))
                {
                    case InitiationAdmission.Admitted:
                        return new Lease(this);
                    case InitiationAdmission.Rejected:
                        throw new BackpressureException(
                            $"{operationId}: initiation limiter full ({_state.InFlight} in flight, "
                            + $"{ConfigKeys.InitiationMaxInFlight}={_state.Cap}); not sent",
                            operationId);
                }
                // Captured under the lock, so a release or disposal after this ask cannot be missed.
                changed = _changed.Task;
                remaining = Math.Max(1, _state.MaxWaitMs - waited);
            }

            try
            {
                await changed.WaitAsync(TimeSpan.FromMilliseconds(remaining), _time, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The machine decides: asked with the full wait elapsed, it rejects.
            }
        }
    }

    /// <summary>
    /// Faults the queued calls and refuses later ones; calls already admitted still release their
    /// slot. A limiter that is off keeps admitting.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            WakeAllLocked();
        }
    }

    private void Release()
    {
        lock (_lock)
        {
            _state.Release();
            WakeAllLocked();
        }
    }

    // Caller holds _lock. Continuations run asynchronously, so no waiter runs under it.
    private void WakeAllLocked()
    {
        _changed.TrySetResult();
        _changed = NewSignal();
    }

    private long NowMs() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>One admitted call; dispose it when the call has ended.</summary>
    internal sealed class Lease : IDisposable
    {
        private InitiationLimiter? _limiter;

        internal Lease(InitiationLimiter limiter) => _limiter = limiter;

        public void Dispose() => Interlocked.Exchange(ref _limiter, null)?.Release();
    }
}
