namespace Camunda.Orchestration.Sdk;

/// <summary>
/// Whether job commands that are <em>not</em> fenced by a job lease token (<c>failJob</c> and
/// <c>throwError</c>) are retried after an unknown outcome (HTTP 504 or another 5xx except 503,
/// a client timeout, or a connection lost after the request was sent).
/// </summary>
public enum UnfencedJobCommandRetry
{
    /// <summary>
    /// Do not retry an unfenced <c>failJob</c>/<c>throwError</c> after an unknown outcome
    /// (default). Retry only when the command was certainly not applied (429, 503, or a
    /// connection failure before sending).
    /// </summary>
    Off,

    /// <summary>
    /// Retry them, but only while this worker can still hold the job's lease: retries stop at
    /// <c>deadline - leaseMargin</c>. After that, another worker may have re-activated the job,
    /// and a late retry would fail or error-throw that worker's activation.
    /// </summary>
    WithinLease,
}

/// <summary>
/// Client-level job-command retry settings. Hydrated from <c>CAMUNDA_JOB_COMMAND_RETRY_UNFENCED</c>
/// (<c>off</c> | <c>within-lease</c>) and <c>CAMUNDA_JOB_COMMAND_RETRY_LEASE_MARGIN_MS</c>
/// (default 2000), or from <c>JobCommandRetry:UnfencedFailAndError</c> /
/// <c>JobCommandRetry:LeaseMarginMs</c> in explicit config. A job worker can override both with
/// <see cref="JobWorkerConfig.JobCommandRetry"/>.
/// </summary>
public sealed class JobCommandRetryConfig
{
    /// <summary>Retry of unfenced <c>failJob</c>/<c>throwError</c> after an unknown outcome. Default <see cref="UnfencedJobCommandRetry.Off"/>.</summary>
    public UnfencedJobCommandRetry UnfencedFailAndError { get; init; } = UnfencedJobCommandRetry.Off;

    /// <summary>Safety margin (ms) before the job deadline at which <see cref="UnfencedJobCommandRetry.WithinLease"/> retries stop. Default 2000.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int LeaseMarginMs
    {
        get => _leaseMarginMs;
        init => _leaseMarginMs = JobCommandRetrySettings.ValidateLeaseMargin(value);
    }

    private readonly int _leaseMarginMs = ConfigSchema.IntDefault(ConfigKeys.JobCommandRetryLeaseMarginMs);
}

/// <summary>
/// Per-worker override of <see cref="JobCommandRetryConfig"/>. A <c>null</c> property falls back
/// to the client value (explicit config, then environment, then default).
/// </summary>
public sealed class JobCommandRetryOptions
{
    /// <summary>Overrides <see cref="JobCommandRetryConfig.UnfencedFailAndError"/> for this worker.</summary>
    public UnfencedJobCommandRetry? UnfencedFailAndError { get; init; }

    /// <summary>Overrides <see cref="JobCommandRetryConfig.LeaseMarginMs"/> for this worker.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int? LeaseMarginMs
    {
        get => _leaseMarginMs;
        init => _leaseMarginMs = value is { } v ? JobCommandRetrySettings.ValidateLeaseMargin(v) : null;
    }

    private readonly int? _leaseMarginMs;
}

/// <summary>Effective job-command retry settings, after precedence is applied.</summary>
internal readonly record struct JobCommandRetrySettings(UnfencedJobCommandRetry Unfenced, int LeaseMarginMs)
{
    public static JobCommandRetrySettings Resolve(JobCommandRetryOptions? worker, JobCommandRetryConfig client) =>
        new(worker?.UnfencedFailAndError ?? client.UnfencedFailAndError,
            ValidateLeaseMargin(worker?.LeaseMarginMs ?? client.LeaseMarginMs));

    /// <summary>
    /// A negative margin would move the within-lease cutoff past the job deadline, letting an
    /// unfenced retry hit another worker's re-activation, so it is rejected.
    /// </summary>
    public static int ValidateLeaseMargin(int value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        return value;
    }
}

/// <summary>
/// Ambient context for one job command, flowing from the caller that knows the job (the worker,
/// or the <see cref="ActivatedJob"/> overloads on the client) into the client's retry loop.
/// Only the job deadline and the retry settings travel this way; the lease token travels on the
/// request body and is observed by <see cref="CamundaClient.SendVoidAsync"/>.
/// </summary>
internal sealed class JobCommandScope
{
    private static readonly AsyncLocal<JobCommandScope?> Current = new();

    public required long DeadlineMs { get; init; }
    public required JobCommandRetrySettings Settings { get; init; }

    public static JobCommandScope? Ambient => Current.Value;

    /// <summary>Sets the ambient scope until the returned handle is disposed.</summary>
    public static IDisposable Enter(long deadlineMs, JobCommandRetrySettings settings)
    {
        var previous = Current.Value;
        Current.Value = new JobCommandScope { DeadlineMs = deadlineMs, Settings = settings };
        return new Restore(previous);
    }

    private sealed class Restore(JobCommandScope? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

/// <summary>
/// Per-job record, owned by the worker while it executes one job, of whether any job command
/// (complete, fail, throwError) for that job may already have reached the engine. Once one has,
/// its outcome is succeeded or unknown, so the worker must never follow up with failJob or
/// throwError, also not on cancellation (#584).
/// </summary>
internal sealed class JobCommandLedger
{
    private static readonly AsyncLocal<JobCommandLedger?> Current = new();
    private int _sent;

    public required string JobKey { get; init; }

    /// <summary>Whether a command for <see cref="JobKey"/> was handed to the transport.</summary>
    public bool CommandSent => Volatile.Read(ref _sent) != 0;

    /// <summary>Sets a fresh ambient ledger for <paramref name="jobKey"/> until the handle is disposed.</summary>
    public static IDisposable Enter(string jobKey, out JobCommandLedger ledger)
    {
        var previous = Current.Value;
        ledger = new JobCommandLedger { JobKey = jobKey };
        Current.Value = ledger;
        return new Restore(previous);
    }

    /// <summary>Called just before a job command is sent; marks the ambient ledger if it is for that job.</summary>
    public static void RecordSent(string? jobKey)
    {
        if (Current.Value is { } ledger && jobKey is not null && ledger.JobKey == jobKey)
            Interlocked.Exchange(ref ledger._sent, 1);
    }

    private sealed class Restore(JobCommandLedger? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

/// <summary>What the client learned about one job command while sending it.</summary>
internal sealed class JobCommandAttempt
{
    private static readonly AsyncLocal<JobCommandAttempt?> Current = new();

    public static JobCommandAttempt? Ambient
    {
        get => Current.Value;
        set => Current.Value = value;
    }

    public string? JobKey { get; set; }

    /// <summary>Whether the request carried a job lease token.</summary>
    public bool Fenced { get; set; }

    public static bool HasLeaseToken(object? body) => body switch
    {
        JobCompletionRequest c => IsUsable(c.JobLeaseToken),
        JobFailRequest f => IsUsable(f.JobLeaseToken),
        JobErrorRequest e => IsUsable(e.JobLeaseToken),
        _ => false,
    };

    /// <summary>
    /// Whether a lease token actually fences a command. <c>default(JobLeaseToken)</c> is non-null
    /// as a nullable struct but has a null value (serialized as JSON null), so it is unfenced.
    /// </summary>
    public static bool IsUsable(JobLeaseToken? token) => !string.IsNullOrEmpty(token?.Value);

    /// <summary>Extracts the job key from <c>/jobs/{key}/...</c>.</summary>
    public static string? KeyFromPath(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? Uri.UnescapeDataString(parts[1]) : null;
    }
}

/// <summary>
/// The job-command retry rule (#584): retry depends on whether the command is fenced by a job
/// lease token.
/// <list type="bullet">
/// <item>Not applied (429, 503, connection failure before send): always retried.</item>
/// <item>Unknown outcome: <c>completeJob</c> and any fenced command are retried; an unfenced
/// <c>failJob</c>/<c>throwError</c> only under <see cref="UnfencedJobCommandRetry.WithinLease"/>
/// with a known deadline, and only while the retry lands before <c>deadline - margin</c>.</item>
/// </list>
/// </summary>
internal static class JobCommandRetryPolicy
{
    public static string CommandName(string operationId) => operationId switch
    {
        "throwJobError" => "throwError",
        _ => operationId,
    };

    public static RetryDecision Classify(
        Exception ex, string operationId, bool fenced, JobCommandScope? scope)
    {
        if (HttpRetryExecutor.IsNotApplied(ex))
            return HttpRetryExecutor.ClassifyJobCommand(ex);

        if (!HttpRetryExecutor.IsOutcomeUnknown(ex))
            return HttpRetryExecutor.ClassifyJobCommand(ex);

        if (operationId == "completeJob" || fenced)
            return new RetryDecision(true, fenced ? "unknown-outcome (fenced)" : "unknown-outcome (complete)");

        if (scope is { Settings.Unfenced: UnfencedJobCommandRetry.WithinLease })
            return new RetryDecision(true, "unknown-outcome (within lease)");

        return HttpRetryExecutor.ClassifyJobCommand(ex);
    }

    /// <summary>
    /// For an unfenced fail/throwError retried after an unknown outcome, whether the next attempt
    /// (after <paramref name="delay"/>) still starts before <c>deadline - margin</c>.
    /// Every other retry is allowed. <paramref name="earlierUnknown"/> is whether any earlier
    /// attempt of this command had an unknown outcome: a later not-applied response (503/429)
    /// only proves that attempt was not applied, so the cutoff still binds.
    /// </summary>
    public static bool AllowRetryAfter(
        Exception ex, string operationId, bool fenced, JobCommandScope? scope, long nowMs, TimeSpan delay,
        bool earlierUnknown = false)
    {
        if (operationId == "completeJob" || fenced)
            return true;
        if (HttpRetryExecutor.IsNotApplied(ex) && !earlierUnknown)
            return true;
        if (scope is null)
            return false;
        var cutoff = scope.DeadlineMs - scope.Settings.LeaseMarginMs;
        return nowMs + (long)delay.TotalMilliseconds < cutoff;
    }
}

/// <summary>
/// Tags an exception thrown by a job command with the job key it targeted, so the worker can tell
/// a failed job command for the current job (never turned into failJob, #584) from a handler error.
/// </summary>
internal static class JobCommandFailure
{
    private const string DataKey = "Camunda.JobCommandFailure.JobKey";

    public static void Mark(Exception ex, string? jobKey)
    {
        if (jobKey is null)
            return;
        try
        {
            ex.Data[DataKey] = jobKey;
        }
        catch (ArgumentException)
        {
            // Read-only or non-serializable Data dictionary: leave the exception untagged.
        }
        catch (NotSupportedException)
        {
        }
    }

    /// <summary>Whether <paramref name="ex"/> (or any inner exception) is a failed job command for <paramref name="jobKey"/>.</summary>
    public static bool Targets(Exception? ex, string jobKey)
    {
        for (var depth = 0; ex is not null && depth < 16; depth++)
        {
            if (ex.Data[DataKey] is string key && key == jobKey)
                return true;
            if (ex is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions)
                {
                    if (Targets(inner, jobKey))
                        return true;
                }
                return false;
            }
            ex = ex.InnerException;
        }
        return false;
    }
}
