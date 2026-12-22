using Camunda.Orchestration.Sdk.Contract;

namespace Camunda.Orchestration.Sdk;

/// <summary>
/// The client's transport pool: the runtime adapter of the kernel machine
/// <see cref="TransportPoolState"/> (contract decisions <c>transport.pool-overflow</c>,
/// <c>transport.capacity</c>, <c>transport.reuse</c>). Every REST request is admitted here
/// before it is handed to the HTTP library, and the HTTP connection pool is sized from
/// <see cref="Connections"/>, so admitted requests never exceed wire capacity and none waits
/// in the library's own queue. The machine decides admission, overflow and whether an
/// admitted call opens a new connection; this class only serialises access to it, parks
/// BLOCK waiters and wakes them on release. The machine's connection count is its own model:
/// it does not observe connections the HTTP library closes or reopens (keep-alive expiry,
/// server close), see https://github.com/camunda/orchestration-cluster-api-csharp/issues/784.
/// </summary>
internal sealed class TransportPool
{
    /// <summary>HTTP/1.1: one request per connection at a time.</summary>
    public const int StreamsPerConnection = 1;

    private readonly object _lock = new();
    private readonly TimeProvider _time;
    private readonly LinkedList<TaskCompletionSource> _waiters = new();
    private TransportPoolState _state;

    public TransportPool(TransportConfig config, TimeProvider time)
    {
        _time = time;
        _state = TransportPoolState.Make(
            config.MaxInFlight,
            StreamsPerConnection,
            config.Overflow == TransportOverflow.FailFast ? InitiationOverflow.FailFast : InitiationOverflow.Block,
            config.MaxWaitMs);
    }

    /// <summary>Connections the HTTP handler may open (<c>PoolSizeFor(cap, streams)</c>).</summary>
    public int Connections => _state.Connections;

    /// <summary>The admission cap.</summary>
    public int Cap => _state.Cap;

    /// <summary>Calls admitted and not yet released.</summary>
    public int InFlight
    {
        get
        {
            lock (_lock)
                return _state.InFlight;
        }
    }

    /// <summary>Callers queued for a slot under BLOCK.</summary>
    public int Waiting
    {
        get
        {
            lock (_lock)
                return _waiters.Count;
        }
    }

    /// <summary>Connections the machine has opened.</summary>
    public int OpenConnections
    {
        get
        {
            lock (_lock)
                return _state.Open;
        }
    }

    /// <summary>
    /// Admits one call, waiting in the kernel under BLOCK. Throws
    /// <see cref="TransportPoolExhaustedException"/> when the machine rejects it.
    /// </summary>
    public async ValueTask<Lease> AcquireAsync(CancellationToken ct)
    {
        var start = NowMs();
        var first = true;
        // Whether this caller holds a wake-up (a freed slot) it has not yet turned into an
        // admission. Any exit without admission must pass it on, or the next waiter would
        // sleep while the pool is empty.
        var woken = false;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                TaskCompletionSource waiter;
                LinkedListNode<TaskCompletionSource> node;
                long waited;
                int maxWait;
                lock (_lock)
                {
                    // The first attempt is always immediate: the kernel checks elapsed time
                    // before capacity, so a clock tick or lock contention before it must not
                    // reject a call that a free slot could admit (MaxWaitMs = 0 included).
                    waited = first ? 0 : Math.Max(0, NowMs() - start);
                    first = false;
                    switch (_state.Acquire(waited, out _))
                    {
                        case InitiationAdmission.Admitted:
                            woken = false;
                            return new Lease(this, NowMs());
                        case InitiationAdmission.Rejected:
                            throw Exhausted(waited);
                    }
                    // Still waiting: a wake-up we held is consumed by re-queueing.
                    woken = false;
                    maxWait = _state.MaxWaitMs;
                    waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    node = _waiters.AddLast(waiter);
                }

                try
                {
                    var remaining = Math.Max(1, maxWait - waited);
                    await waiter.Task.WaitAsync(TimeSpan.FromMilliseconds(remaining), _time, ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // The machine decides: the next Acquire with waited >= maxWaitMs rejects.
                }
                finally
                {
                    lock (_lock)
                    {
                        if (node.List is not null)
                            _waiters.Remove(node);
                        else
                            woken = true; // WakeNext dequeued us: we own a wake-up.
                    }
                }
            }
        }
        catch when (woken)
        {
            // Cancelled or rejected while holding a wake-up we will not use: pass it on.
            lock (_lock)
                WakeNext();
            throw;
        }
    }

    private long NowMs() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private TransportPoolExhaustedException Exhausted(long waited)
    {
        var message = _state.Overflow == InitiationOverflow.Block
            ? $"Transport pool exhausted: {_state.Cap} request(s) in flight and no slot freed within {_state.MaxWaitMs} ms (CAMUNDA_SDK_HTTP_MAX_IN_FLIGHT / CAMUNDA_SDK_HTTP_MAX_WAIT_MS)."
            : $"Transport pool exhausted: {_state.Cap} request(s) in flight and overflow is FAIL_FAST (CAMUNDA_SDK_HTTP_MAX_IN_FLIGHT / CAMUNDA_SDK_HTTP_OVERFLOW).";
        var ex = new TransportPoolExhaustedException(message, _state.Cap, waited);
        // Never sent: the retry executor must not treat it as an unknown outcome.
        ex.Data[HttpRetryExecutor.NotSentDataKey] = true;
        return ex;
    }

    private void Release()
    {
        lock (_lock)
        {
            _state.Release();
            WakeNext();
        }
    }

    // Caller holds _lock.
    private void WakeNext()
    {
        var first = _waiters.First;
        if (first is null)
            return;
        _waiters.Remove(first);
        first.Value.TrySetResult();
    }

    /// <summary>One admitted call; dispose it when the response has been read.</summary>
    internal sealed class Lease : IDisposable
    {
        private TransportPool? _pool;

        internal Lease(TransportPool pool, long admittedAt)
        {
            _pool = pool;
            AdmittedAt = admittedAt;
        }

        /// <summary>The admission time, Unix ms.</summary>
        public long AdmittedAt { get; }

        public void Dispose() => Interlocked.Exchange(ref _pool, null)?.Release();
    }
}

/// <summary>
/// The innermost delegating handler of the client's own pipeline: it stamps the moment a
/// request is handed to the HTTP library (after auth), which splits a call's latency into
/// <c>queuedMs</c> (admission until this handler) and <c>serverMs</c> (this handler until
/// response). <c>serverMs</c> therefore includes connection acquisition and setup (DNS,
/// TCP/TLS) inside the HTTP library; it is not a wire-send timestamp, see
/// https://github.com/camunda/orchestration-cluster-api-csharp/issues/784.
/// </summary>
internal sealed class WireTimingHandler(HttpMessageHandler inner, TimeProvider time) : DelegatingHandler(inner)
{
    internal static readonly HttpRequestOptionsKey<long> SentAtKey = new("Camunda.Sdk.SentAt");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Options.Set(SentAtKey, time.GetUtcNow().ToUnixTimeMilliseconds());
        return base.SendAsync(request, cancellationToken);
    }
}
