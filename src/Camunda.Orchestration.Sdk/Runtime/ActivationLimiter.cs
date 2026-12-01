namespace Camunda.Orchestration.Sdk;

/// <summary>
/// Per-worker activation limit. An AIMD variant tuned for Camunda 8, which emits 429/503 as a
/// routine flow signal (roughly one per 8–16 activations at saturation).
/// </summary>
/// <remarks>
/// The contract kernel's <c>AimdState</c> halves the limit on every signal and recovers
/// +1 per 16 healthy calls, which pins the limit at 1 under that signal rate
/// (https://github.com/camunda/orchestration-cluster-api-csharp/issues/613). Until the shared
/// contract is retuned (https://github.com/camunda/orchestration-cluster-api-ada/issues/32),
/// the worker uses this limiter instead:
/// <list type="bullet">
/// <item>decrease by 10% (at least 1) per signal, so only sustained backpressure shrinks it far;</item>
/// <item>recover by max(1, limit/4) per <c>RecoveryWindow</c> consecutive healthy calls;</item>
/// <item>never go below max(1, capacity/4);</item>
/// <item>observe-only (never gates) under the LEGACY backpressure profile.</item>
/// </list>
/// Not thread-safe: the worker steps and reads it under its slot lock.
/// </remarks>
internal struct ActivationLimiter
{
    internal const int RecoveryWindow = 4;

    public int MinLimit { get; private set; }
    public int MaxLimit { get; private set; }
    public int CurrentLimit { get; private set; }
    public bool ObserveOnly { get; private set; }
    private int _healthyStreak;

    public static ActivationLimiter Make(int capacity, bool observeOnly)
    {
        var max = Math.Max(1, capacity);
        return new ActivationLimiter
        {
            MaxLimit = max,
            MinLimit = Math.Max(1, max / 4),
            CurrentLimit = max,
            ObserveOnly = observeOnly,
        };
    }

    /// <summary>The limit the activation gate enforces: capacity when observe-only.</summary>
    public readonly int EffectiveLimit => ObserveOnly ? MaxLimit : CurrentLimit;

    /// <summary>Whether a new activation may be issued with <paramref name="inFlight"/> jobs held.</summary>
    public readonly bool Admits(int inFlight) => inFlight < EffectiveLimit;

    public void OnBackpressure()
    {
        _healthyStreak = 0;
        CurrentLimit = Math.Max(MinLimit, CurrentLimit - Math.Max(1, CurrentLimit / 10));
    }

    public void OnHealthy()
    {
        if (++_healthyStreak < RecoveryWindow)
            return;
        _healthyStreak = 0;
        CurrentLimit = Math.Min(MaxLimit, CurrentLimit + Math.Max(1, CurrentLimit / 4));
    }
}
