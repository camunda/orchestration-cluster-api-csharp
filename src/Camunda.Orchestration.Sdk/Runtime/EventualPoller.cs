using Microsoft.Extensions.Logging;

namespace Camunda.Orchestration.Sdk;

/// <summary>
/// Options for eventual consistency polling behavior.
/// </summary>
public sealed class ConsistencyOptions<T>
{
    /// <summary>
    /// Maximum time to wait for the data to become consistent, in milliseconds.
    /// Set to 0 to skip eventual consistency handling.
    /// The budget bounds the whole call, including any in-flight request: an attempt still
    /// running when the budget runs out is cancelled and the call throws
    /// <see cref="EventualConsistencyTimeoutException"/>.
    /// </summary>
    public int WaitUpToMs { get; init; }

    /// <summary>
    /// Poll interval in milliseconds (default: 500).
    /// </summary>
    public int PollIntervalMs { get; init; } = 500;

    /// <summary>
    /// Optional predicate: when true, the response is considered consistent.
    /// If not set, any non-null response with items (where applicable) is accepted.
    /// </summary>
    public Func<T, bool>? IsConsistent { get; init; }
}

/// <summary>
/// Handles eventual consistency polling for search endpoints.
/// </summary>
internal static class EventualPoller
{
    /// <summary>
    /// Overload for an <paramref name="invoke"/> that cannot observe a token. The budget is
    /// only checked between attempts: an attempt is never cut off, so no deadline timer is armed.
    /// </summary>
    public static Task<T> PollAsync<T>(
        string operationId,
        bool isGet,
        Func<Task<T>> invoke,
        ConsistencyOptions<T> options,
        ILogger logger,
        TimeProvider timeProvider,
        CancellationToken ct = default)
        => PollCoreAsync(operationId, isGet, _ => invoke(), boundAttempts: false, options, logger, timeProvider, ct);

    /// <summary>
    /// Polls <paramref name="invoke"/> until consistent or until <see cref="ConsistencyOptions{T}.WaitUpToMs"/>
    /// elapses. Each attempt receives a token that is cancelled at the overall deadline (on the
    /// injected <paramref name="timeProvider"/>) or when <paramref name="ct"/> is cancelled, so a
    /// single slow attempt cannot make the call exceed the budget.
    /// </summary>
    public static Task<T> PollAsync<T>(
        string operationId,
        bool isGet,
        Func<CancellationToken, Task<T>> invoke,
        ConsistencyOptions<T> options,
        ILogger logger,
        TimeProvider timeProvider,
        CancellationToken ct = default)
        => PollCoreAsync(operationId, isGet, invoke, boundAttempts: true, options, logger, timeProvider, ct);

    private static async Task<T> PollCoreAsync<T>(
        string operationId,
        bool isGet,
        Func<CancellationToken, Task<T>> invoke,
        bool boundAttempts,
        ConsistencyOptions<T> options,
        ILogger logger,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        if (options.WaitUpToMs <= 0)
            return await invoke(ct);

        var interval = TimeSpan.FromMilliseconds(options.PollIntervalMs > 0 ? options.PollIntervalMs : 500);
        var started = timeProvider.GetUtcNow();
        var deadline = started + TimeSpan.FromMilliseconds(options.WaitUpToMs);
        var nextPoll = started;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            CancellationTokenSource? deadlineCts = null;
            CancellationTokenSource? attemptCts = null;
            if (boundAttempts)
            {
                var remaining = deadline - timeProvider.GetUtcNow();
                if (remaining <= TimeSpan.Zero)
                    throw Timeout(operationId, timeProvider, started);
                // The deadline is observed on the injected clock, so it is virtual under a fake
                // clock. An EngineTimeProvider is the exception: arming a timer on it advances the
                // engine through the whole budget at once, so it would cancel the attempt before it
                // ran. There the timer runs on wall-clock time (passive), and the engine-clock
                // check after the attempt still rejects a result that lands past the deadline.
                var deadlineClock = timeProvider is EngineTimeProvider ? CamundaTimeProvider.Live : timeProvider;
                deadlineCts = new CancellationTokenSource(remaining, deadlineClock);
                attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct, deadlineCts.Token);
            }

            try
            {
                T result;
                if (attemptCts is null)
                {
                    result = await invoke(ct);
                }
                else
                {
                    // Bound the wait itself: an invocation that ignores its token must not keep the
                    // call alive past the deadline. Observe the abandoned task so a late fault is
                    // not reported as an unobserved exception. Attach the observer on every canceled
                    // wait: the attempt may fault after WaitAsync detaches but before this handler runs.
                    var attempt = invoke(attemptCts.Token);
                    try
                    {
                        result = await attempt.WaitAsync(attemptCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        _ = attempt.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);
                        throw;
                    }
                    // A result that arrives once the deadline has passed is too late to accept.
                    if (deadlineCts!.IsCancellationRequested || timeProvider.GetUtcNow() >= deadline)
                    {
                        ct.ThrowIfCancellationRequested();
                        throw Timeout(operationId, timeProvider, started);
                    }
                }

                if (options.IsConsistent != null)
                {
                    if (options.IsConsistent(result))
                    {
                        if (logger.IsEnabled(LogLevel.Debug))
                            logger.LogDebug("Eventual consistency satisfied for {Op} after {Elapsed}ms",
                                operationId, ElapsedMs(timeProvider, started));
                        return result;
                    }
                }
                else if (result != null)
                {
                    return result;
                }
            }
            catch (HttpSdkException ex) when (ex.Status == 404 && isGet)
            {
                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug("Eventual consistency: 404 for GET {Op}, will retry", operationId);
            }
            catch (Exception ex) when (ex is not EventualConsistencyTimeoutException
                && IsCancellationShaped(ex)
                && deadlineCts is { IsCancellationRequested: true } && !ct.IsCancellationRequested)
            {
                // The attempt was cut off by the WaitUpToMs deadline, not by the caller. Layers such
                // as OAuth token acquisition wrap the cancellation (CamundaAuthException), so the
                // whole inner-exception chain is inspected.
                throw Timeout(operationId, timeProvider, started);
            }
            finally
            {
                attemptCts?.Dispose();
                deadlineCts?.Dispose();
            }

            var now = timeProvider.GetUtcNow();
            if (now >= deadline)
                throw Timeout(operationId, timeProvider, started);

            // Schedule against the previous tick rather than "now + interval" so a slow
            // invoke does not stretch the cadence. If ticks were missed entirely — a slow
            // invoke, or the clock jumping forward — resynchronise to one interval from now
            // rather than replaying every tick that fell in the gap.
            nextPoll += interval;
            if (nextPoll <= now)
                nextPoll = now + interval;
            if (nextPoll > deadline)
                nextPoll = deadline;

            var wait = nextPoll - now;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, timeProvider, ct);
        }
    }

    private static bool IsCancellationShaped(Exception ex)
    {
        for (Exception? e = ex; e != null; e = e.InnerException)
        {
            if (e is OperationCanceledException or HttpRequestException)
                return true;
            if (e is AggregateException agg && agg.InnerExceptions.Any(IsCancellationShaped))
                return true;
        }
        return false;
    }

    private static EventualConsistencyTimeoutException Timeout(
        string operationId, TimeProvider timeProvider, DateTimeOffset started)
    {
        var elapsed = ElapsedMs(timeProvider, started);
        return new EventualConsistencyTimeoutException(
            $"Eventual consistency timeout after {elapsed}ms for {operationId}",
            operationId,
            elapsed);
    }

    private static int ElapsedMs(TimeProvider timeProvider, DateTimeOffset started)
    {
        // WaitUpToMs is an int, so a long enough wait — trivial to reach once the clock is
        // virtual — would otherwise overflow the cast and report a negative wait.
        var elapsed = (timeProvider.GetUtcNow() - started).TotalMilliseconds;
        return elapsed <= 0 ? 0
            : elapsed >= int.MaxValue ? int.MaxValue
            : (int)elapsed;
    }
}
