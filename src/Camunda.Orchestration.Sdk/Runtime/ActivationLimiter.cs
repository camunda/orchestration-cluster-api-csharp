using Camunda.Orchestration.Sdk.Contract;

namespace Camunda.Orchestration.Sdk;

/// <summary>
/// Per-worker activation limit: the contract kernel's <see cref="AimdState"/>, sized for the
/// worker. Camunda 8 emits 429/503 as a routine flow signal (roughly one per 8–16 activations at
/// saturation), and the kernel is tuned for that
/// (https://github.com/camunda/orchestration-cluster-api-ada/issues/32): a signal sheds about
/// 10% and keeps the healthy streak, recovery adds ceil(capacity/4) per
/// min(<see cref="RecoveryWindow"/>, capacity) healthy calls (so a one-slot dip at a small
/// capacity recovers as fast as it costs), the floor is max(1, capacity/4), and observe-only
/// (the LEGACY backpressure profile) never lowers the limit.
/// </summary>
/// <remarks>Not thread-safe: the worker steps and reads it under its slot lock.</remarks>
internal struct ActivationLimiter
{
    internal const int RecoveryWindow = 4;

    private AimdState _aimd;

    public static ActivationLimiter Make(int capacity, bool observeOnly)
    {
        var max = KernelLimits.Clamp(capacity, 1, KernelLimits.MaxSlots);
        return new ActivationLimiter
        {
            _aimd = AimdState.Make(AimdState.ActivationFloor(max), max, Math.Min(RecoveryWindow, max), observeOnly),
        };
    }

    public readonly int MinLimit => _aimd.MinLimit;
    public readonly int MaxLimit => _aimd.MaxLimit;
    public readonly int CurrentLimit => _aimd.CurrentLimit;
    public readonly bool ObserveOnly => _aimd.ObserveOnly;

    /// <summary>The limit the activation gate enforces (capacity when observe-only).</summary>
    public readonly int EffectiveLimit => _aimd.CurrentLimit;

    /// <summary>Whether a new activation may be issued with <paramref name="inFlight"/> jobs held.</summary>
    public readonly bool Admits(int inFlight) => Kernel.AdmitsRpc(_aimd, RpcKind.Activate, inFlight);

    public void OnBackpressure() => _aimd.OnBackpressure();

    public void OnHealthy() => _aimd.OnHealthy();
}
