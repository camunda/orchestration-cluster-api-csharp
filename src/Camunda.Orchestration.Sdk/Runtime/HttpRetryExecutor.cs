using Camunda.Orchestration.Sdk.Contract;
using Microsoft.Extensions.Logging;

namespace Camunda.Orchestration.Sdk;

/// <summary>
/// HTTP retry with exponential backoff and jitter. Mirrors the JS SDK's executeWithHttpRetry.
/// Whether and when to retry is the contract kernel's <see cref="Kernel.Step"/>; this class only
/// maps an exception to the kernel's (status, request sent) pair, adds jitter, and sleeps.
/// </summary>
internal static class HttpRetryExecutor
{
    /// <summary>
    /// Runs <paramref name="operation"/> under the kernel's retry loop. Without
    /// <paramref name="job"/> it is an ordinary call; with it, a job command
    /// (see <see cref="JobRetryContext"/>). <paramref name="onFailure"/> sees every failed
    /// attempt, including the last one, before the retry decision (used to feed backpressure).
    /// A job command that the kernel calls done on a retry (404, or 409 when fenced: an earlier
    /// attempt landed) returns <c>default</c>.
    /// </summary>
    public static async Task<T> ExecuteWithRetryAsync<T>(
        Func<Task<T>> operation,
        HttpRetryConfig config,
        ILogger logger,
        TimeProvider timeProvider,
        IRandomSource randomSource,
        Action<Exception>? onFailure = null,
        JobRetryContext? job = null,
        UnknownOutcomePolicy? unknownOutcome = null,
        InitiationPolicy? initiation = null,
        CancellationToken ct = default)
    {
        var attempt = 1;
        var sawUnknown = false;
        // Any initiating call (not only non-idempotent ones) whose earlier attempt had an unknown
        // outcome must not later be reported as "not applied" backpressure.
        var initiationSawUnknown = false;
        int? lastStatus = null;

        while (true)
        {
            try
            {
                return await operation();
            }
            catch (Exception ex)
            {
                // A caller-initiated cancellation is not a transient failure: never
                // classify or retry it, or a cancelled operation would be re-run (and a
                // still-blocked attempt would hang forever). Rethrow it immediately.
                // After an earlier unknown outcome of a non-idempotent call, the cancellation
                // must still tell the caller the call may have landed.
                if (ct.IsCancellationRequested)
                {
                    // The current failure counts too: a 5xx or post-send transport failure that
                    // races with the cancel may already have created the resource.
                    if (job is null && unknownOutcome is { } cancelPolicy
                        && (sawUnknown || (ex is not OperationCanceledException && IsOutcomeUnknownOrdinary(ex))))
                        throw Unknown(cancelPolicy, attempt, ex,
                            StatusOf(ex) ?? lastStatus);
                    throw;
                }

                onFailure?.Invoke(ex);

                KernelRetryDecision decision;
                var unfencedUnknown = false;
                var poolRejected = false;
                if (job is null)
                {
                    var ordinaryStatus = OrdinaryStatus(ex);
                    decision = Kernel.Step(
                        CallClass.Ordinary, attempt, ordinaryStatus, RequestSent(ex),
                        config.MaxAttempts, config.BaseDelayMs, config.MaxDelayMs);

                    // An initiating call rejected with backpressure fails fast unless opted in
                    // (initiate.fail-fast / initiate.retry-backpressure, #719): no hidden queue.
                    var initiationBackpressure = initiation is not null && Kernel.IsBackpressureStatus(ordinaryStatus);
                    if (initiationBackpressure && !initiation!.RetryBackpressure)
                        decision = new KernelRetryDecision(RetryAction.GiveUp, GiveUpReason.Terminal, 0, attempt);

                    // A non-idempotent call may already have been applied: never resend it after
                    // an unknown outcome unless opted in, and surface the distinct error (#717).
                    if (unknownOutcome is { } policy)
                    {
                        var unknownNow = IsOutcomeUnknownOrdinary(ex);
                        if (unknownNow && policy.Retry
                            && attempt < Math.Clamp(config.MaxAttempts, 1, KernelLimits.MaxAttempts)
                            && decision.Action != RetryAction.Retry)
                        {
                            // Opted in: an unknown outcome (e.g. a plain 500, terminal for ordinary
                            // calls) may use the remaining budget.
                            decision = new KernelRetryDecision(
                                RetryAction.Retry, decision.Reason,
                                Kernel.RetryDelayMs(attempt, config.BaseDelayMs, config.MaxDelayMs), attempt + 1);
                        }
                        sawUnknown |= unknownNow;
                        if (unknownNow && StatusOf(ex) is { } us)
                            lastStatus = us;
                        // Once any attempt had an unknown outcome, every way the call ends without
                        // success needs reconciliation: report it however the last attempt failed.
                        if (sawUnknown && (!policy.Retry || decision.Action != RetryAction.Retry))
                        {
                            if (logger.IsEnabled(LogLevel.Debug))
                                logger.LogDebug("Not retrying {Operation} after attempt {Attempt}: unknown outcome",
                                    policy.OperationId, attempt);
                            throw Unknown(policy, attempt, ex, StatusOf(ex));
                        }
                    }

                    if (initiationBackpressure && decision.Action != RetryAction.Retry && initiationSawUnknown)
                    {
                        if (logger.IsEnabled(LogLevel.Debug))
                            logger.LogDebug("Not retrying {Operation} after attempt {Attempt}: backpressure after an unknown outcome",
                                initiation!.OperationId, attempt);
                        throw Unknown(new UnknownOutcomePolicy(initiation!.OperationId, false), attempt, ex,
                            StatusOf(ex) ?? lastStatus);
                    }

                    if (initiationBackpressure && decision.Action != RetryAction.Retry)
                    {
                        if (logger.IsEnabled(LogLevel.Debug))
                            logger.LogDebug("Not retrying {Operation} after attempt {Attempt}: backpressure",
                                initiation!.OperationId, attempt);
                        throw Backpressure(initiation!, attempt, ex);
                    }

                    if (initiation is not null && IsOutcomeUnknownOrdinary(ex))
                    {
                        initiationSawUnknown = true;
                        if (StatusOf(ex) is { } ius)
                            lastStatus = ius;
                    }
                }
                else if (PoolRejected(ex))
                {
                    // Rejected locally by the transport pool, so never sent: retry it with the
                    // contract backoff while the retry is still sent before the job's lease
                    // deadline (transport.pool-rejected-command), e.g. while a pending activation
                    // long poll holds the only slot.
                    decision = Kernel.PoolRejectionStep(
                        PoolCallKind.JobCommand, attempt, timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
                        job.LeaseDeadlineMs(), config.BaseDelayMs, config.MaxDelayMs);
                    poolRejected = true;
                }
                else
                {
                    var status = JobStatus(ex);
                    var sent = RequestSent(ex);
                    var fenced = job.Fenced;
                    var planned = PlannedDelayMs(config, attempt);
                    var within = job.WithinCutoff(MaxJitteredMs(planned));
                    decision = Kernel.Step(
                        CallClass.Job, attempt, status, sent,
                        config.MaxAttempts, config.BaseDelayMs, config.MaxDelayMs,
                        job.Command, fenced, sawUnknown, within);
                    sawUnknown |= Kernel.IsJobCommandOutcomeUnknown(status, sent);
                    // Only an unfenced fail/throwError with an unknown outcome is bound by the cutoff.
                    unfencedUnknown = sawUnknown && !fenced && job.Command != RetryCommand.Complete;
                    if (decision.Action == RetryAction.Done)
                    {
                        job.OnDoneOnRetry(ex, sawUnknown);
                        return default!;
                    }
                }

                if (decision.Action != RetryAction.Retry)
                {
                    if (logger.IsEnabled(LogLevel.Debug))
                        logger.LogDebug("Not retrying after attempt {Attempt} ({Reason}): {Error}",
                            attempt, decision.Reason, ex.GetType().Name);
                    throw;
                }

                // A pool rejection is retried only until the lease deadline, not by attempt count:
                // keep the kernel's positive backoff there, or a zero base delay would spin.
                var delayMs = poolRejected ? decision.DelayMs : DelayMs(config, decision.DelayMs);
                var jitter = (int)(delayMs * 0.2 * (randomSource.NextDouble() - 0.5));
                // The kernel admitted this retry only because it starts before the lease
                // deadline: never push it later with jitter.
                if (poolRejected && jitter > 0)
                    jitter = -jitter;
                var sleepMs = delayMs + jitter;

                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug("Retry attempt {Attempt}/{Max} after {Delay}ms",
                        decision.NextAttempt, config.MaxAttempts, sleepMs);

                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(sleepMs), timeProvider, ct);
                }
                catch (OperationCanceledException oce) when (sawUnknown && unknownOutcome is not null)
                {
                    throw Unknown(unknownOutcome, attempt, oce, lastStatus);
                }

                // The delay can resume later than planned (e.g. thread-pool pressure): recheck the
                // cutoff with no remaining delay before the next attempt starts.
                if (unfencedUnknown && !job!.WithinCutoff(0))
                {
                    if (logger.IsEnabled(LogLevel.Debug))
                        logger.LogDebug("Retry stopped: the cutoff passed during the backoff");
                    throw;
                }

                // Likewise, a pool-rejected command must still start before its lease deadline;
                // otherwise give up with the pool rejection (the command was never sent).
                if (poolRejected && timeProvider.GetUtcNow().ToUnixTimeMilliseconds() >= job!.LeaseDeadlineMs())
                {
                    if (logger.IsEnabled(LogLevel.Debug))
                        logger.LogDebug("Retry stopped: the lease deadline passed during the backoff");
                    throw;
                }

                attempt = decision.NextAttempt;
            }
        }
    }

    private static OutcomeUnknownException Unknown(UnknownOutcomePolicy policy, int attempts, Exception ex, int? status) =>
        new($"{policy.OperationId}: outcome unknown after {attempts} attempt(s) ({ex.Message}); "
            + "the request may have been applied, reconcile before retrying",
            policy.OperationId, status, attempts, ex);

    private static BackpressureException Backpressure(InitiationPolicy policy, int attempts, Exception ex) =>
        new($"{policy.OperationId}: rejected with backpressure after {attempts} attempt(s) ({ex.Message}); "
            + (policy.RetryBackpressure
                ? "the retry budget is spent"
                : "not applied and not retried, try again later or enable RetryInitiationBackpressure"),
            policy.OperationId, StatusOf(ex), attempts, ex);

    /// <summary>
    /// Operation ids of initiating calls: on 429/503 they fail fast with
    /// <see cref="BackpressureException"/> unless <see cref="HttpRetryConfig.RetryInitiationBackpressure"/> is set.
    /// </summary>
    internal static readonly IReadOnlySet<string> InitiatingOperationIds =
        new HashSet<string>(StringComparer.Ordinal) { "createProcessInstance", "createDeployment", "publishMessage", "broadcastSignal" };

    /// <summary>The HTTP status a failure carries, from either SDK or HttpRequestException.</summary>
    internal static int? StatusOf(Exception ex) => ex switch
    {
        HttpSdkException { Status: { } s } => s,
        HttpRequestException { StatusCode: { } code } => (int)code,
        _ => null,
    };

    /// <summary>
    /// Exception.Data key set by <see cref="AuthHandler"/> on a failure raised before the
    /// request was handed to the transport (e.g. a timeout waiting for the OAuth refresh lock).
    /// </summary>
    internal const string NotSentDataKey = "Camunda.Sdk.RequestNotSent";

    /// <summary>Whether the failure is a local transport pool rejection (never sent).</summary>
    internal static bool PoolRejected(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
            if (e is TransportPoolExhaustedException)
                return true;
        return false;
    }

    private static bool MarkedNotSent(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
            if (e.Data.Contains(NotSentDataKey))
                return true;
        return false;
    }

    // A nonpositive base delay is honoured as "no delay" (the kernel's range starts at 1 ms).
    private static int DelayMs(HttpRetryConfig config, int kernelDelayMs) =>
        config.BaseDelayMs <= 0 ? 0 : kernelDelayMs;

    private static int PlannedDelayMs(HttpRetryConfig config, int attempt) =>
        DelayMs(config, Kernel.RetryDelayMs(attempt, config.BaseDelayMs, config.MaxDelayMs));

    // The jitter adds at most 10% of the delay; check the cutoff against the latest start.
    private static long MaxJitteredMs(int delayMs) => delayMs + (delayMs / 10) + 1;

    /// <summary>
    /// The kernel status of a failed ordinary call: the HTTP status; a 500 the server marked
    /// <c>RESOURCE_EXHAUSTED</c> counts as 503 (load shedding, not an outage); 0 for a transport
    /// error or client timeout; -1 (never retried) for anything else.
    /// </summary>
    internal static int OrdinaryStatus(Exception ex) => ex switch
    {
        HttpSdkException { IsBackpressure: true, Status: 500 } => 503,
        _ => JobStatus(ex),
    };

    /// <summary>
    /// The kernel status of a failed job command: as <see cref="OrdinaryStatus"/>, but any 500
    /// (including <c>RESOURCE_EXHAUSTED</c>) stays 500, an unknown outcome (#579).
    /// </summary>
    internal static int JobStatus(Exception ex) => ex switch
    {
        HttpSdkException s => s.Status ?? -1,
        HttpRequestException { StatusCode: { } code } => (int)code,
        HttpRequestException => 0,
        OperationCanceledException => 0,
        _ => -1,
    };

    /// <summary>
    /// Whether the request may have reached the server. Only a connection failure before
    /// sending (connect refused, DNS, TLS handshake), or a failure the auth handler marked as
    /// raised before sending (<see cref="NotSentDataKey"/>), proves it did not.
    /// </summary>
    internal static bool RequestSent(Exception ex) => !MarkedNotSent(ex) && ex switch
    {
        HttpRequestException { StatusCode: null } h => h.HttpRequestError is not (HttpRequestError.ConnectionError
            or HttpRequestError.NameResolutionError
            or HttpRequestError.SecureConnectionError),
        _ => true,
    };

    /// <summary>
    /// Whether a failed ordinary call has an unknown outcome: a 5xx other than 503 (a 500 marked
    /// RESOURCE_EXHAUSTED counts as 503), a client timeout, or a transport failure after sending.
    /// </summary>
    internal static bool IsOutcomeUnknownOrdinary(Exception ex) =>
        Kernel.IsJobCommandOutcomeUnknown(OrdinaryStatus(ex), RequestSent(ex));

    /// <summary>
    /// Operation ids of non-idempotent ordinary calls: not resent after an unknown outcome
    /// unless <see cref="HttpRetryConfig.RetryUnknownOutcome"/> (or a per-call override) is set.
    /// </summary>
    internal static readonly IReadOnlySet<string> NonIdempotentOperationIds =
        new HashSet<string>(StringComparer.Ordinal) { "createProcessInstance" };

    /// <summary>
    /// Whether an ordinary call would be retried after this failure (for one attempt with budget left).
    /// </summary>
    public static RetryDecision DefaultClassify(Exception ex)
    {
        var status = OrdinaryStatus(ex);
        return new RetryDecision(
            Kernel.IsRetryableStatus(status),
            status switch
            {
                -1 => ex.GetType().Name,
                0 => ex is OperationCanceledException ? "timeout" : "transport",
                _ => $"http-{status}",
            });
    }

    /// <summary>
    /// Operation ids of the job commands. They are not idempotent: a retry of a command that
    /// was applied but whose response was lost gets 404. They are therefore retried only when
    /// the server says the command was not applied (#579), or as <see cref="Kernel.Step"/> allows.
    /// </summary>
    internal static readonly IReadOnlySet<string> JobCommandOperationIds =
        new HashSet<string>(StringComparer.Ordinal) { "completeJob", "failJob", "throwJobError" };

    /// <summary>
    /// Whether the failure proves a job command was not applied: HTTP 429/503, or a connection
    /// failure before the request was sent (<see cref="Kernel.IsJobCommandRetryable"/>). Any 500
    /// (including RESOURCE_EXHAUSTED) is an unknown outcome (#579).
    /// </summary>
    internal static bool IsNotApplied(Exception ex) =>
        Kernel.IsJobCommandRetryable(JobStatus(ex), RequestSent(ex));

    /// <summary>
    /// Whether a failed job command has an unknown outcome (it may have been applied): a 5xx
    /// other than 503, a client timeout, or a transport failure after the request was sent
    /// (<see cref="Kernel.IsJobCommandOutcomeUnknown"/>).
    /// </summary>
    internal static bool IsOutcomeUnknown(Exception ex) =>
        Kernel.IsJobCommandOutcomeUnknown(JobStatus(ex), RequestSent(ex));
}

/// <summary>
/// What the kernel needs to know about a job command beyond its status: which command it is,
/// whether it is fenced by a lease token (read per attempt, as the token is attached when the
/// request is built), and whether a retry starting after a given delay is still before the
/// lease cutoff.
/// </summary>
internal sealed class JobRetryContext
{
    private readonly Func<bool> _fenced;
    private readonly Func<long, bool> _withinCutoff;
    private readonly Action<Exception, bool> _onDoneOnRetry;

    private readonly Func<long> _leaseDeadlineMs;

    public JobRetryContext(RetryCommand command, Func<bool> fenced, Func<long, bool> withinCutoff, Action<Exception, bool> onDoneOnRetry,
        Func<long>? leaseDeadlineMs = null)
    {
        Command = command;
        _leaseDeadlineMs = leaseDeadlineMs ?? (() => 0);
        _fenced = fenced;
        _withinCutoff = withinCutoff;
        _onDoneOnRetry = onDoneOnRetry;
    }

    public RetryCommand Command { get; }

    public bool Fenced => _fenced();

    public bool WithinCutoff(long delayMs) => _withinCutoff(delayMs);

    /// <summary>The job's lease deadline (Unix ms), or 0 when unknown.</summary>
    public long LeaseDeadlineMs() => _leaseDeadlineMs();

    /// <summary>
    /// Called when the kernel calls a retry done. <c>sawUnknown</c> is whether an earlier attempt
    /// had an unknown outcome, so may have landed.
    /// </summary>
    public void OnDoneOnRetry(Exception ex, bool sawUnknown) => _onDoneOnRetry(ex, sawUnknown);
}

/// <summary>Unknown-outcome handling for a non-idempotent call.</summary>
internal sealed record UnknownOutcomePolicy(string OperationId, bool Retry);

/// <summary>Backpressure handling for an initiating call (#719).</summary>
internal sealed record InitiationPolicy(string OperationId, bool RetryBackpressure);

/// <summary>A retry classification: whether a failure is retryable, and why.</summary>
public readonly record struct RetryDecision(bool Retryable, string Reason);
