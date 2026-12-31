using Camunda.Orchestration.Sdk.Contract;

namespace Camunda.Orchestration.Sdk;

/// <summary>
/// The client's optional cap on initiating calls: the runtime adapter of the kernel machine
/// <see cref="InitiationLimiterState"/>. The machine decides every admission; this class only
/// serialises access to it, measures the time waited and wakes BLOCK waiters on a release.
/// Every waiter asks the machine again after a release, so there is no queue order between them.
/// </summary>
internal sealed class InitiationLimiter
{
    private readonly object _lock = new();
    private readonly TimeProvider _time;
    private InitiationLimiterState _state;
    private TaskCompletionSource _released = NewSignal();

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
    /// <see cref="BackpressureException"/> (with no attempt made) when the machine rejects it.
    /// </summary>
    public async ValueTask<Lease> AcquireAsync(string operationId, CancellationToken ct)
    {
        var start = NowMs();
        // The first ask counts as no time waited, so MaxWaitMs = 0 still takes a free slot.
        long waited = 0;
        while (true)
        {
            Task released;
            int maxWaitMs;
            lock (_lock)
            {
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
                // Captured under the lock, so a release after this ask cannot be missed.
                released = _released.Task;
                maxWaitMs = _state.MaxWaitMs;
            }

            try
            {
                var remaining = Math.Max(1, maxWaitMs - waited);
                await released.WaitAsync(TimeSpan.FromMilliseconds(remaining), _time, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The machine decides: asked with the full wait elapsed, it rejects.
            }
            waited = Math.Max(0, NowMs() - start);
        }
    }

    private void Release()
    {
        TaskCompletionSource signal;
        lock (_lock)
        {
            _state.Release();
            signal = _released;
            _released = NewSignal();
        }
        signal.TrySetResult();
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
