using Camunda.Orchestration.Sdk.Contract;

namespace Camunda.Orchestration.Sdk;

/// <summary>
/// The job worker's activation error backoff (poll contract rules
/// <c>activate.error-backoff</c> and <c>activate.backoff-reset</c>).
///
/// <para>After the n-th consecutive transient failed activation (see <see cref="Classify"/>) the
/// next activation waits a delay in <c>[max(D - D/2, P), max(D, P)]</c>, where
/// <c>D = min(cap, base * 2^(n-1))</c> and <c>P</c> is the poll interval (equal jitter).
/// Any successful activation, with or without jobs, resets the streak. Auth rejections
/// (401/403) and backpressure (429, 503 RESOURCE_EXHAUSTED) neither grow nor reset it.</para>
///
/// <para>Backpressure has its own independent backoff (<c>activate.backpressure-pacing</c>,
/// camunda/orchestration-cluster-api-ada#117): the ceiling <c>C</c> starts at
/// <c>min(500, cap)</c> and doubles per rejection up to the cap; each wait is drawn from
/// <c>[max(F, C - C/2), max(F, C)]</c> with <c>F = max(pollIntervalMs, 100)</c>. Transient and
/// auth errors keep it; any successful activation resets both clocks.</para>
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
    private int _pressureBackoffMs;

    public ActivationErrorBackoff(int baseMs = DefaultBaseMs, int capMs = DefaultCapMs)
    {
        _baseMs = baseMs;
        _capMs = capMs;
    }

    /// <summary>The current count of consecutive transient activation failures.</summary>
    public int Streak => Volatile.Read(ref _streak);

    /// <summary><c>activate.backoff-reset</c>: a successful activation resets the streak.</summary>
    public void Reset()
    {
        Interlocked.Exchange(ref _streak, 0);
        Interlocked.Exchange(ref _pressureBackoffMs, 0);
    }

    /// <summary>The current backpressure backoff ceiling (ms); zero after a successful activation.</summary>
    public int PressureBackoffMs => Volatile.Read(ref _pressureBackoffMs);

    /// <summary>
    /// Records a backpressure rejection and returns the delay (ms) before the next activation.
    /// The transient streak is left untouched.
    /// </summary>
    public int OnBackpressure(int pollIntervalMs, IRandomSource random)
    {
        int prev, next;
        do
        {
            prev = Volatile.Read(ref _pressureBackoffMs);
            next = PollState.NextPressureBackoff(prev, _capMs);
        }
        while (Interlocked.CompareExchange(ref _pressureBackoffMs, next, prev) != prev);
        return ComputeBackpressureDelayMs(next, pollIntervalMs, random.NextDouble());
    }

    /// <summary>The backpressure wait for ceiling <paramref name="ceilingMs"/> and a uniform draw <paramref name="u"/> in [0, 1).</summary>
    public static int ComputeBackpressureDelayMs(int ceilingMs, int pollIntervalMs, double u)
    {
        var floor = PollState.PressureFloor(Math.Max(0, pollIntervalMs));
        var lo = Kernel.Floored(Kernel.JitterMin(ceilingMs), floor);
        var hi = Kernel.Floored(ceilingMs, floor);
        return (int)Math.Round(lo + (hi - lo) * u);
    }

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

    /// <summary>
    /// Ada <c>Classify_Activate_Error</c> (camunda/orchestration-cluster-api-ada#115): 401/403 is
    /// <see cref="ActivateErrorClass.Auth"/>; 429, or 503 with problem title
    /// <c>RESOURCE_EXHAUSTED</c>, is <see cref="ActivateErrorClass.Backpressure"/>; everything
    /// else (transport failures and timeouts as status 0, other 4xx/5xx) is
    /// <see cref="ActivateErrorClass.Transient"/>. Delegates to the contract kernel.
    /// </summary>
    public static ActivateErrorClass Classify(Exception ex)
    {
        var (status, title) = StatusOf(ex);
        return PollState.Classify(status, status == 503 && title == "RESOURCE_EXHAUSTED");
    }

    private static (int Status, string? Title) StatusOf(Exception ex) => ex switch
    {
        HttpSdkException { Status: { } s } http => (s, http.Title),
        CamundaSdkException { Status: { } s } => (s, null),
        CamundaSdkException { InnerException: { } inner } => StatusOf(inner),
        HttpRequestException http => (http.StatusCode is { } code ? (int)code : 0, null),
        // Transport failures, timeouts and anything without a status are status 0.
        _ => (0, null),
    };
}
