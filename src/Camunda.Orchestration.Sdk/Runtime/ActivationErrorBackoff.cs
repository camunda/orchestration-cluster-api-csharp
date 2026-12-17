using System.Net;

namespace Camunda.Orchestration.Sdk;

/// <summary>
/// The job worker's activation error backoff (poll contract rules
/// <c>activate.error-backoff</c> and <c>activate.backoff-reset</c>).
///
/// <para>After the n-th consecutive transient failed activation (status 0, 5xx or 429) the
/// next activation waits a delay in <c>[max(D - D/2, P), max(D, P)]</c>, where
/// <c>D = min(cap, base * 2^(n-1))</c> and <c>P</c> is the poll interval (equal jitter).
/// Any successful activation, with or without jobs, resets the streak. Auth rejections
/// (401/403) and other non-transient errors neither grow nor reset it.</para>
/// </summary>
internal sealed class ActivationErrorBackoff
{
    /// <summary>Default base delay (ms).</summary>
    public const int DefaultBaseMs = 2_000;

    /// <summary>Default cap (ms).</summary>
    public const int DefaultCapMs = 60_000;

    private readonly int _baseMs;
    private readonly int _capMs;
    private int _streak;

    public ActivationErrorBackoff(int baseMs = DefaultBaseMs, int capMs = DefaultCapMs)
    {
        _baseMs = baseMs;
        _capMs = capMs;
    }

    /// <summary>The current count of consecutive transient activation failures.</summary>
    public int Streak => Volatile.Read(ref _streak);

    /// <summary><c>activate.backoff-reset</c>: a successful activation resets the streak.</summary>
    public void Reset() => Interlocked.Exchange(ref _streak, 0);

    /// <summary>
    /// Records a transient failure and returns the delay (ms) before the next activation.
    /// </summary>
    public int OnTransientError(int pollIntervalMs, IRandomSource random)
    {
        var n = Interlocked.Increment(ref _streak);
        return ComputeDelayMs(n, pollIntervalMs, _baseMs, _capMs, random.NextDouble());
    }

    /// <summary>
    /// The delay after the <paramref name="streak"/>-th consecutive transient failure, for a
    /// uniform draw <paramref name="u"/> in [0, 1).
    /// </summary>
    public static int ComputeDelayMs(int streak, int pollIntervalMs, int baseMs, int capMs, double u)
    {
        if (streak < 1)
            streak = 1;
        var exp = Math.Min(streak - 1, 30);
        var d = Math.Min((double)capMs, baseMs * Math.Pow(2, exp));
        var p = Math.Max(0, pollIntervalMs);
        var lo = Math.Max(d - d / 2, p);
        var hi = Math.Max(d, p);
        return (int)Math.Round(lo + (hi - lo) * u);
    }

    /// <summary>Whether an activation failure is transient: status 0 (transport), 5xx or 429.</summary>
    public static bool IsTransient(Exception ex)
    {
        int? status = ex switch
        {
            CamundaSdkException sdk => sdk.Status,
            HttpRequestException http => http.StatusCode is { } code ? (int)code : 0,
            // A transport timeout may surface as a bare OperationCanceledException; the poll
            // loop handles worker-requested cancellation before classifying the failure.
            OperationCanceledException or TimeoutException => 0,
            _ => null,
        };
        if (status is null && ex is CamundaSdkException { InnerException: { } inner })
            return IsTransient(inner);
        return status is 0 or 429 or >= 500;
    }

    /// <summary>Whether an activation failure is an auth rejection (401/403).</summary>
    public static bool IsAuthRejection(Exception ex) => ex switch
    {
        CamundaSdkException sdk => sdk.Status is 401 or 403,
        HttpRequestException http => http.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
        _ => false,
    };
}
