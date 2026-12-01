// The contract kernel: a C# port of the SPARK-proved Camunda_Contract package in
// https://github.com/camunda/orchestration-cluster-api-ada (src/camunda_contract.ads/.adb).
//
// Every machine here is pure: a step takes the state and an event and yields an output and the
// next state. No I/O, no clock, no locks, no randomness. The runtime (JobWorker,
// BackpressureManager, CamundaClient's retry loop) owns time, I/O, locking and jitter, and calls
// into this file for every decision, so there is no second copy of a status table or a limit
// rule. test/Camunda.Orchestration.Sdk.Tests/ContractTraceReplayTests.cs replays the golden
// traces against it; change the logic here only together with a new trace pin.

namespace Camunda.Orchestration.Sdk.Contract;

/// <summary>Bounds shared by every machine (the Ada subtypes' ranges).</summary>
internal static class KernelLimits
{
    public const int MaxSlots = 10_000;
    public const int MaxDelayMs = 600_000;
    public const int MaxAttempts = 100;
    public const int MaxRecoveryWindow = 10_000;
    public const int MaxGeneration = 1_000_000_000;

    /// <summary>The gate clock wraps after this value (Ada <c>Gate_Ms'Last</c>).</summary>
    public const long GateMsLast = 1_000_000_000;

    /// <summary>Gate durations are 1 .. 86_400_000 ms.</summary>
    public const int MaxGateDurationMs = 86_400_000;

    internal static int Clamp(long v, int lo, int hi) => v < lo ? lo : v > hi ? hi : (int)v;
}

// ---------------------------------------------------------------- worker slots

/// <summary>
/// Worker activation slots: <see cref="InFlight"/> counts activated jobs that are not yet
/// settled or lost, against <see cref="Capacity"/> (= the worker's max concurrent jobs).
/// </summary>
internal struct WorkerSlotState
{
    public int Capacity { get; private set; }
    public int InFlight { get; private set; }
    public bool Stopped { get; private set; }

    public static WorkerSlotState Make(long capacity) =>
        new() { Capacity = KernelLimits.Clamp(capacity, 1, KernelLimits.MaxSlots) };

    public readonly int FreeSlots => Capacity - InFlight;

    public readonly bool IsDrained => Stopped && InFlight == 0;

    /// <summary>How many jobs to ask for: the free slots, capped by <paramref name="permitted"/>.</summary>
    public readonly int RequestedBatchSize(long permitted)
    {
        if (Stopped)
            return 0;
        var p = KernelLimits.Clamp(permitted, 1, KernelLimits.MaxSlots);
        return FreeSlots <= p ? FreeSlots : p;
    }

    /// <summary>Takes up to <paramref name="count"/> slots; returns how many were taken.</summary>
    public int ReserveSlots(long count)
    {
        var c = KernelLimits.Clamp(count, 0, KernelLimits.MaxSlots);
        if (Stopped)
            return 0;
        var taken = c <= FreeSlots ? c : FreeSlots;
        InFlight += taken;
        return taken;
    }

    /// <summary>
    /// Frees <paramref name="count"/> slots (clamped at zero). Returns the wake bit: true when a
    /// running worker went from full to not full, so the poller should not sit out its interval.
    /// </summary>
    public bool ReleaseSlots(long count)
    {
        var c = KernelLimits.Clamp(count, 0, KernelLimits.MaxSlots);
        var wasFull = InFlight == Capacity;
        InFlight = c >= InFlight ? 0 : InFlight - c;
        return !Stopped && wasFull && InFlight < Capacity;
    }

    public void MarkStopped() => Stopped = true;
}

// ---------------------------------------------------------------- AIMD (worker poller / RPC gate)

/// <summary>Additive-increase, multiplicative-decrease limit for the worker's activation RPC.</summary>
internal struct AimdState
{
    public int MinLimit { get; private set; }
    public int MaxLimit { get; private set; }
    public int CurrentLimit { get; private set; }
    public int HealthyStreak { get; private set; }
    public int RecoveryWindow { get; private set; }

    public static AimdState Make(long minLimit, long maxLimit, long recoveryWindow)
    {
        var max = KernelLimits.Clamp(maxLimit, 1, KernelLimits.MaxSlots);
        return new AimdState
        {
            MaxLimit = max,
            MinLimit = KernelLimits.Clamp(minLimit, 1, max),
            CurrentLimit = max,
            RecoveryWindow = KernelLimits.Clamp(recoveryWindow, 1, KernelLimits.MaxRecoveryWindow),
        };
    }

    public void OnBackpressure()
    {
        HealthyStreak = 0;
        var halved = CurrentLimit / 2;
        CurrentLimit = halved < MinLimit ? MinLimit : halved;
    }

    public void OnHealthy()
    {
        if (HealthyStreak + 1 >= RecoveryWindow)
        {
            HealthyStreak = 0;
            if (CurrentLimit < MaxLimit)
                CurrentLimit++;
        }
        else
        {
            HealthyStreak++;
        }
    }
}

// ---------------------------------------------------------------- lease, RPC kinds, retry

internal enum LeaseState
{
    None,
    Held,
    Lost,
    Settled,
}

internal enum RpcKind
{
    Activate,
    Complete,
    Fail,
    ThrowError,
}

internal enum CallClass
{
    Ordinary,
    Job,
}

internal enum RetryCommand
{
    Complete,
    Fail,
    ThrowError,
}

internal enum RetryAction
{
    Done,
    Retry,
    GiveUp,
}

internal enum GiveUpReason
{
    None,
    Exhausted,
    OutcomeUnknown,
    NotFound,
    Terminal,
}

/// <summary>The kernel's per-attempt retry decision (<c>Step</c>).</summary>
internal readonly record struct KernelRetryDecision(RetryAction Action, GiveUpReason Reason, int DelayMs, int NextAttempt);

internal static class Kernel
{
    // -- lease --------------------------------------------------------------

    public static bool MaySettle(LeaseState s) => s == LeaseState.Held;

    /// <summary>Settles a held lease; a lost or already settled lease is never settled.</summary>
    public static bool Settle(ref LeaseState s)
    {
        if (s != LeaseState.Held)
            return false;
        s = LeaseState.Settled;
        return true;
    }

    public static void ExpireLease(ref LeaseState s)
    {
        if (s == LeaseState.Held)
            s = LeaseState.Lost;
    }

    // -- RPC-scoped gate ----------------------------------------------------

    /// <summary>Only activation is gated; settling RPCs never are (they free capacity).</summary>
    public static bool UsesBackpressureGate(RpcKind k) => k == RpcKind.Activate;

    public static bool AdmitsRpc(in AimdState b, RpcKind rpc, long outstanding)
    {
        if (rpc != RpcKind.Activate)
            return true;
        var held = KernelLimits.Clamp(outstanding, 0, KernelLimits.MaxSlots);
        return held < b.CurrentLimit;
    }

    // -- retry --------------------------------------------------------------

    /// <summary>Ordinary calls retry 0 (transport error), 429, 502, 503 and 504.</summary>
    public static bool IsRetryableStatus(long status) =>
        status is 0 or 429 or 502 or 503 or 504;

    public static bool IsBackpressureStatus(long status) => status is 429 or 503;

    /// <summary>Delay before the retry that follows attempt <paramref name="attempt"/> (1-based), no jitter.</summary>
    public static int RetryDelayMs(long attempt, long baseMs, long maxDelayMs)
    {
        var a = KernelLimits.Clamp(attempt, 1, KernelLimits.MaxAttempts);
        var hi = KernelLimits.Clamp(maxDelayMs, 1, KernelLimits.MaxDelayMs);
        var d = KernelLimits.Clamp(baseMs, 1, hi);
        for (var i = 2; i <= a; i++)
        {
            if (d > hi / 2)
                return hi;
            d *= 2;
        }
        return d;
    }

    /// <summary>A job command that was certainly not applied: 429, 503, or a transport error before sending.</summary>
    public static bool IsJobCommandRetryable(long status, bool requestSent) =>
        status is 429 or 503 || (status == 0 && !requestSent);

    /// <summary>A job command whose outcome is unknown: lost after sending, or a 5xx other than 503.</summary>
    public static bool IsJobCommandOutcomeUnknown(long status, bool requestSent) =>
        (status == 0 && requestSent) || (status >= 500 && status != 503);

    /// <summary>
    /// The per-call retry loop step. <paramref name="status"/> is the HTTP status, 0 for a
    /// transport error, or any non-retryable value (e.g. -1) for a local failure.
    /// </summary>
    public static KernelRetryDecision Step(
        CallClass callClass,
        long attempt,
        long status,
        bool requestSent,
        long maxAttempts,
        long baseMs,
        long maxDelayMs,
        RetryCommand command = RetryCommand.Complete,
        bool fenced = false,
        bool sawUnknown = false,
        bool withinCutoff = false)
    {
        var a = KernelLimits.Clamp(attempt, 1, KernelLimits.MaxAttempts);
        var cap = KernelLimits.Clamp(maxAttempts, 1, KernelLimits.MaxAttempts);
        var unknownNow = sawUnknown || IsJobCommandOutcomeUnknown(status, requestSent);
        var maySendRetry = command == RetryCommand.Complete || fenced || !unknownNow || withinCutoff;

        KernelRetryDecision Done() => new(RetryAction.Done, GiveUpReason.None, 0, a);
        KernelRetryDecision RetryNow() => new(
            RetryAction.Retry, GiveUpReason.None, RetryDelayMs(a, baseMs, maxDelayMs),
            a < KernelLimits.MaxAttempts ? a + 1 : a);
        KernelRetryDecision Stop(GiveUpReason why) => new(RetryAction.GiveUp, why, 0, a);

        if (status is >= 200 and <= 299)
            return Done();

        if (callClass == CallClass.Job)
        {
            // A retry that finds the job gone (or, fenced, re-activated) means an earlier attempt landed.
            if (a > 1 && (status == 404 || (status == 409 && fenced)))
                return Done();
            if ((IsJobCommandRetryable(status, requestSent) || IsJobCommandOutcomeUnknown(status, requestSent))
                && maySendRetry)
            {
                if (a < cap && a < KernelLimits.MaxAttempts)
                    return RetryNow();
                return Stop(unknownNow ? GiveUpReason.OutcomeUnknown : GiveUpReason.Exhausted);
            }
            if (status == 404)
                return Stop(GiveUpReason.NotFound);
            if (IsJobCommandOutcomeUnknown(status, requestSent)
                || (sawUnknown && IsJobCommandRetryable(status, requestSent)))
                return Stop(GiveUpReason.OutcomeUnknown);
            return Stop(GiveUpReason.Terminal);
        }

        if (IsRetryableStatus(status))
        {
            if (a < cap && a < KernelLimits.MaxAttempts)
                return RetryNow();
            return Stop(GiveUpReason.Exhausted);
        }
        return Stop(GiveUpReason.Terminal);
    }

    // -- gate clock ---------------------------------------------------------

    /// <summary>Milliseconds from <paramref name="since"/> to <paramref name="now"/> on the wrapping gate clock.</summary>
    public static long ElapsedMs(long now, long since) =>
        now >= since ? now - since : now + (KernelLimits.GateMsLast - since) + 1;

    /// <summary>Reduces a millisecond timestamp onto the wrapping gate clock (0 .. <see cref="KernelLimits.GateMsLast"/>).</summary>
    public static long GateClock(long unixMs) =>
        ((unixMs % (KernelLimits.GateMsLast + 1)) + KernelLimits.GateMsLast + 1) % (KernelLimits.GateMsLast + 1);
}

// ---------------------------------------------------------------- HTTP permit gate

internal enum GateSeverity
{
    Healthy,
    Soft,
    Severe,
}

/// <summary>
/// What <see cref="HttpGateState.AcquirePermit"/> hands out and <see cref="HttpGateState.ReleasePermit"/>
/// takes back. The generation ties the permit to the epoch it was counted in.
/// </summary>
internal record struct PermitToken(bool Counted, int Generation);

internal readonly record struct AcquiredPermit(bool Acquired, PermitToken Token);

/// <summary>
/// The client-wide HTTP permit gate (JS SDK knobs). It starts unlimited; the first backpressure
/// signal caps it at <see cref="Bootstrap"/> and scales down; sustained health grows it back
/// and finally returns it to unlimited.
/// </summary>
internal struct HttpGateState
{
    public bool ObserveOnly { get; private set; }
    public bool Unlimited { get; private set; }
    public int PermitsMax { get; private set; }
    public int InFlight { get; private set; }
    public int Carried { get; private set; }
    public int Floor { get; private set; }
    public int Bootstrap { get; private set; }
    public int SoftNum { get; private set; }
    public int SoftDen { get; private set; }
    public int SevereNum { get; private set; }
    public int SevereDen { get; private set; }
    public int GrowNum { get; private set; }
    public int GrowDen { get; private set; }
    public bool GrowEnabled { get; private set; }
    public int SevereThreshold { get; private set; }
    public int Consecutive { get; private set; }
    public GateSeverity Severity { get; private set; }
    public long LastEventMs { get; private set; }
    public long LastRecoverMs { get; private set; }
    public long HealthySinceMs { get; private set; }
    public bool HasHealthySince { get; private set; }
    public int RecoveryInterval { get; private set; }
    public int RecoveryStep { get; private set; }
    public int DecayQuietMs { get; private set; }
    public int UnlimitedAfterMs { get; private set; }
    public bool UnlimitedImmediate { get; private set; }
    public int Generation { get; private set; }

    /// <summary>The default gate (Ada <c>Make_Http_Gate (Observe_Only)</c>).</summary>
    public static HttpGateState Make(bool observeOnly) => Make(
        observeOnly,
        bootstrap: 16,
        floor: 1,
        softNum: 7,
        softDen: 10,
        severeNum: 1,
        severeDen: 2,
        growNum: 3,
        growDen: 2,
        severeThreshold: 3,
        recoveryInterval: 1_000,
        recoveryStep: 1,
        decayQuietMs: 2_000,
        unlimitedAfterMs: 30_000);

    /// <summary>A gate with every knob given; out-of-range values are clamped to the Ada subtypes.</summary>
    public static HttpGateState Make(
        bool observeOnly,
        long bootstrap,
        long floor,
        long softNum,
        long softDen,
        long severeNum,
        long severeDen,
        long growNum,
        long growDen,
        long severeThreshold,
        long recoveryInterval,
        long recoveryStep,
        long decayQuietMs,
        long unlimitedAfterMs,
        bool growEnabled = true,
        bool unlimitedImmediate = false)
    {
        var boot = KernelLimits.Clamp(bootstrap, 1, KernelLimits.MaxSlots);
        return new HttpGateState
        {
            ObserveOnly = observeOnly,
            Unlimited = true,
            PermitsMax = boot,
            Floor = KernelLimits.Clamp(floor, 1, KernelLimits.MaxSlots),
            Bootstrap = boot,
            SoftNum = KernelLimits.Clamp(softNum, 1, 100),
            SoftDen = KernelLimits.Clamp(softDen, 1, 100),
            SevereNum = KernelLimits.Clamp(severeNum, 1, 100),
            SevereDen = KernelLimits.Clamp(severeDen, 1, 100),
            GrowNum = KernelLimits.Clamp(growNum, 2, 1_000),
            GrowDen = KernelLimits.Clamp(growDen, 1, 100),
            GrowEnabled = growEnabled,
            SevereThreshold = KernelLimits.Clamp(severeThreshold, 1, 10_000),
            Severity = GateSeverity.Healthy,
            RecoveryInterval = KernelLimits.Clamp(recoveryInterval, 1, KernelLimits.MaxGateDurationMs),
            RecoveryStep = KernelLimits.Clamp(recoveryStep, 0, KernelLimits.MaxSlots),
            DecayQuietMs = KernelLimits.Clamp(decayQuietMs, 1, KernelLimits.MaxGateDurationMs),
            UnlimitedAfterMs = KernelLimits.Clamp(unlimitedAfterMs, 1, KernelLimits.MaxGateDurationMs),
            UnlimitedImmediate = unlimitedImmediate,
        };
    }

    /// <summary>The cap as reported to callers: 0 while unlimited.</summary>
    public readonly int ReportedPermitsMax => Unlimited ? 0 : PermitsMax;

    public readonly int Outstanding => InFlight + Carried;

    public AcquiredPermit AcquirePermit()
    {
        if (ObserveOnly || Unlimited)
        {
            // In_Flight = 0 here; refuse at saturation rather than hand out a permit the counters cannot see.
            if (InFlight + Carried < KernelLimits.MaxSlots)
            {
                Carried++;
                return new AcquiredPermit(true, new PermitToken(true, Generation));
            }
        }
        else if (InFlight + Carried < PermitsMax)
        {
            InFlight++;
            return new AcquiredPermit(true, new PermitToken(true, Generation));
        }
        return new AcquiredPermit(false, new PermitToken(false, Generation));
    }

    /// <summary>
    /// Returns a permit. The token is consumed first, so a second release of it is a no-op.
    /// Previous-epoch and unlimited-epoch permits drain <see cref="Carried"/>, never the current
    /// epoch's <see cref="InFlight"/>.
    /// </summary>
    public void ReleasePermit(ref PermitToken token)
    {
        var live = token.Counted;
        var gen = token.Generation;
        token = token with { Counted = false };
        if (!live)
            return;
        if (Unlimited || gen != Generation)
        {
            if (Carried > 0)
                Carried--;
        }
        else if (InFlight > 0)
        {
            InFlight--;
        }
        else if (Carried > 0)
        {
            // Scale-down surplus of the current epoch.
            Carried--;
        }
    }

    public void OnHttpBackpressure(long nowMs)
    {
        LastEventMs = nowMs;
        HasHealthySince = false;
        HealthySinceMs = 0;
        if (Consecutive < int.MaxValue)
            Consecutive++;

        if (ObserveOnly)
        {
            if (Consecutive >= SevereThreshold)
                Severity = GateSeverity.Severe;
            else if (Severity == GateSeverity.Healthy)
                Severity = GateSeverity.Soft;
            return;
        }

        if (Unlimited)
        {
            PermitsMax = Bootstrap;
            Unlimited = false;
            // New epoch: tokens taken while unlimited keep their old generation and can only
            // drain Carried. Unlimited implies Generation < MaxGeneration, so this is always fresh.
            Generation++;
        }

        int next;
        if (Consecutive >= SevereThreshold)
        {
            Severity = GateSeverity.Severe;
            next = ScaleDown(PermitsMax, SevereNum, SevereDen);
        }
        else
        {
            if (Severity == GateSeverity.Healthy)
                Severity = GateSeverity.Soft;
            next = ScaleDown(PermitsMax, SoftNum, SoftDen);
        }

        if (next < Floor)
            next = Floor;
        if (next < PermitsMax)
        {
            var kept = InFlight > next ? next : InFlight;
            Carried += InFlight - kept;
            InFlight = kept;
            PermitsMax = next;
        }
    }

    public void OnHttpHealthy(long nowMs)
    {
        if (ObserveOnly || Unlimited)
            return;
        if (Kernel.ElapsedMs(nowMs, LastRecoverMs) < RecoveryInterval)
            return;
        LastRecoverMs = nowMs;

        if (Kernel.ElapsedMs(nowMs, LastEventMs) > DecayQuietMs)
        {
            if (Severity == GateSeverity.Severe)
            {
                Severity = GateSeverity.Soft;
            }
            else if (Severity == GateSeverity.Soft)
            {
                Severity = GateSeverity.Healthy;
                HasHealthySince = true;
                HealthySinceMs = nowMs;
                Consecutive = 0;
            }
        }

        if (Severity != GateSeverity.Healthy)
        {
            if (PermitsMax < Bootstrap)
            {
                var grown = PermitsMax <= KernelLimits.MaxSlots - RecoveryStep
                    ? PermitsMax + RecoveryStep
                    : KernelLimits.MaxSlots;
                PermitsMax = grown > Bootstrap ? Bootstrap : grown;
            }
            return;
        }

        // Returning to unlimited needs two fresh epochs (this one, and the capped one we later
        // leave into); when they are exhausted, stay capped.
        if (HasHealthySince
            && Generation <= KernelLimits.MaxGeneration - 2
            && (UnlimitedImmediate || Kernel.ElapsedMs(nowMs, HealthySinceMs) >= UnlimitedAfterMs))
        {
            Carried += InFlight;
            InFlight = 0;
            Generation++;
            Unlimited = true;
            return;
        }
        if (GrowEnabled)
            PermitsMax = ScaleUp(PermitsMax, GrowNum, GrowDen);
    }

    private static int ScaleDown(int permits, int num, int den)
    {
        var raw = ((long)permits * num + den - 1) / den;
        if (raw < 1)
            return 1;
        return raw > permits ? permits : (int)raw;
    }

    private static int ScaleUp(int permits, int num, int den)
    {
        var raw = ((long)permits * num + den - 1) / den;
        if (raw > KernelLimits.MaxSlots)
            return KernelLimits.MaxSlots;
        return raw < permits ? permits : (int)raw;
    }
}
