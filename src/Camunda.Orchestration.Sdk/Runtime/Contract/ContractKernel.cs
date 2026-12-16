// The contract kernel: a C# port of the SPARK-proved Camunda_Contract package in
// https://github.com/camunda/orchestration-cluster-api-ada (src/camunda_contract.ads/.adb).
//
// Every machine here is pure: a step takes the state and an event and yields an output and the
// next state. No I/O, no clock, no locks, no randomness. The runtime (JobWorker, its activation
// limit and job-command settle path, BackpressureManager, CamundaClient's retry loop) owns time,
// I/O, locking and jitter, and calls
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

/// <summary>
/// The AIMD activation limit (Ada <c>Backpressure_State</c>), tuned for Camunda 8, where 429/503
/// is a routine flow signal: a signal sheds about 10% (at least one slot) and keeps the healthy
/// streak; every <see cref="RecoveryWindow"/> healthy calls add ceil(<see cref="MaxLimit"/>/4).
/// Observe-only never lowers the limit.
/// </summary>
internal struct AimdState
{
    public int MinLimit { get; private set; }
    public int MaxLimit { get; private set; }
    public int CurrentLimit { get; private set; }
    public int HealthyStreak { get; private set; }
    public int RecoveryWindow { get; private set; }
    public bool ObserveOnly { get; private set; }

    /// <summary>The activation floor for a worker of <paramref name="capacity"/> slots: max(1, capacity / 4).</summary>
    public static int ActivationFloor(long capacity)
    {
        var c = KernelLimits.Clamp(capacity, 1, KernelLimits.MaxSlots);
        return c / 4 < 1 ? 1 : c / 4;
    }

    public static AimdState Make(long minLimit, long maxLimit, long recoveryWindow, bool observeOnly = false)
    {
        var max = KernelLimits.Clamp(maxLimit, 1, KernelLimits.MaxSlots);
        return new AimdState
        {
            MaxLimit = max,
            MinLimit = KernelLimits.Clamp(minLimit, 1, max),
            CurrentLimit = max,
            RecoveryWindow = KernelLimits.Clamp(recoveryWindow, 1, KernelLimits.MaxRecoveryWindow),
            ObserveOnly = observeOnly,
        };
    }

    public void OnBackpressure()
    {
        if (ObserveOnly)
            return;
        // Round to nearest, but always shed at least one slot. The healthy streak survives.
        var reduced = Math.Min(CurrentLimit - 1, ((CurrentLimit * 9) + 5) / 10);
        CurrentLimit = reduced < MinLimit ? MinLimit : reduced;
    }

    public void OnHealthy()
    {
        // Recover by a quarter of MaxLimit (rounded up), never of the current limit, so integer
        // rounding cannot trap a reduced limit.
        var step = (MaxLimit + 3) / 4;
        if (HealthyStreak + 1 >= RecoveryWindow)
        {
            HealthyStreak = 0;
            CurrentLimit = CurrentLimit + step >= MaxLimit ? MaxLimit : CurrentLimit + step;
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

    /// <summary>A status that proves the call was not applied: 429 or 503.</summary>
    public static bool IsNotAppliedStatus(long status) => status is 429 or 503;

    /// <summary>A status whose outcome is unknown: a 5xx other than 503.</summary>
    public static bool IsOutcomeUnknownStatus(long status) => status >= 500 && status != 503;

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
        bool withinCutoff = false,
        bool idempotent = true,
        bool retryUnknownOutcome = false)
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

        if (!idempotent)
        {
            // A non-idempotent call is resent only when it was certainly not applied, or after an
            // unknown outcome when opted in (call.no-retry-after-unknown).
            if (IsJobCommandRetryable(status, requestSent)
                || (retryUnknownOutcome && IsJobCommandOutcomeUnknown(status, requestSent)))
            {
                if (a < cap && a < KernelLimits.MaxAttempts)
                    return RetryNow();
                return Stop(unknownNow ? GiveUpReason.OutcomeUnknown : GiveUpReason.Exhausted);
            }
            // A later rejection does not show the earlier unknown attempt was not applied.
            return Stop(unknownNow ? GiveUpReason.OutcomeUnknown : GiveUpReason.Terminal);
        }

        if (IsRetryableStatus(status))
        {
            if (a < cap && a < KernelLimits.MaxAttempts)
                return RetryNow();
            return Stop(GiveUpReason.Exhausted);
        }
        return Stop(GiveUpReason.Terminal);
    }

    /// <summary>
    /// The retry step of an initiating call (createProcessInstance, createDeployment,
    /// publishMessage, broadcastSignal): a 429/503 fails fast (initiate.fail-fast) unless
    /// <paramref name="retryBackpressure"/> is set (initiate.retry-backpressure); everything
    /// else is <see cref="Step"/> for an ordinary call.
    /// </summary>
    public static KernelRetryDecision InitiationStep(
        long attempt,
        long status,
        bool requestSent,
        long maxAttempts,
        long baseMs,
        long maxDelayMs,
        bool sawUnknown = false,
        bool idempotent = false,
        bool retryUnknownOutcome = false,
        bool retryBackpressure = false)
    {
        if (IsBackpressureStatus(status) && !retryBackpressure)
            return new KernelRetryDecision(
                RetryAction.GiveUp,
                sawUnknown ? GiveUpReason.OutcomeUnknown : GiveUpReason.Terminal,
                0,
                KernelLimits.Clamp(attempt, 1, KernelLimits.MaxAttempts));
        var decision = Step(CallClass.Ordinary, attempt, status, requestSent, maxAttempts, baseMs, maxDelayMs,
            sawUnknown: sawUnknown, idempotent: idempotent, retryUnknownOutcome: retryUnknownOutcome);
        // Backpressure ending the call does not show an earlier unknown attempt was not applied,
        // whatever the call's idempotency.
        if (sawUnknown && IsBackpressureStatus(status) && decision.Action == RetryAction.GiveUp)
            return decision with { Reason = GiveUpReason.OutcomeUnknown };
        return decision;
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

// ---------------------------------------------------------------- handler settlement

internal enum HandlerOutcome
{
    /// <summary>The handler returned a settlement kind.</summary>
    Returned,

    /// <summary>The handler raised, and the exception was not a job-command error for this job.</summary>
    Raised,

    /// <summary>The handler raised a job-command error for this job.</summary>
    CommandError,
}

internal enum SettlementKind
{
    Complete,
    Leave,
    Fail,
    Throw,
}

internal enum HandlerCommand
{
    None,
    Complete,
    Fail,
    Throw,
}

internal enum HandlerReason
{
    Apply,
    Leave,
    SkipLedger,
    CommandError,
}

/// <summary>What the worker sends after the handler returns or raises (Ada <c>Handler_Decision</c>).</summary>
internal readonly record struct HandlerDecision(HandlerCommand Command, int Retries, HandlerReason Reason, HandlerCommand Suppressed);

internal static class HandlerKernel
{
    /// <summary>Fail's retries: the asked value when non-negative, else max(0, jobRetries - 1).</summary>
    public static int FailRetries(long askedRetries, long jobRetries)
    {
        if (askedRetries >= 0)
            return askedRetries > int.MaxValue ? int.MaxValue : (int)askedRetries;
        return jobRetries > 0 ? (int)Math.Min(jobRetries - 1, int.MaxValue) : 0;
    }

    /// <summary>
    /// One command, or none. A raise is a fail, never a BPMN error. A recorded terminal command
    /// (<paramref name="ledgerTerminal"/>) suppresses the command that would have been sent,
    /// except a returned Leave. A job-command error for this job sends nothing.
    /// </summary>
    public static HandlerDecision Decide(
        HandlerOutcome outcome,
        SettlementKind kind = SettlementKind.Complete,
        bool ledgerTerminal = false,
        long jobRetries = 1,
        long askedRetries = -1)
    {
        if (ledgerTerminal && !(outcome == HandlerOutcome.Returned && kind == SettlementKind.Leave))
        {
            var suppressed = outcome != HandlerOutcome.Returned
                ? HandlerCommand.Fail
                : kind switch
                {
                    SettlementKind.Complete => HandlerCommand.Complete,
                    SettlementKind.Throw => HandlerCommand.Throw,
                    _ => HandlerCommand.Fail,
                };
            return new(HandlerCommand.None, 0, HandlerReason.SkipLedger, suppressed);
        }
        return outcome switch
        {
            HandlerOutcome.CommandError => new(HandlerCommand.None, 0, HandlerReason.CommandError, HandlerCommand.None),
            HandlerOutcome.Raised => new(HandlerCommand.Fail, FailRetries(-1, jobRetries), HandlerReason.Apply, HandlerCommand.None),
            _ => kind switch
            {
                SettlementKind.Complete => new(HandlerCommand.Complete, 0, HandlerReason.Apply, HandlerCommand.None),
                SettlementKind.Leave => new(HandlerCommand.None, 0, HandlerReason.Leave, HandlerCommand.None),
                SettlementKind.Throw => new(HandlerCommand.Throw, 0, HandlerReason.Apply, HandlerCommand.None),
                _ => new(HandlerCommand.Fail, FailRetries(askedRetries, jobRetries), HandlerReason.Apply, HandlerCommand.None),
            },
        };
    }
}

// ---------------------------------------------------------------- command settlement (REST + Falcon)

internal enum SettlePhase
{
    Pending,
    Sent,
    Confirmed,
    Rejected,
    Unknown,
}

internal enum SettleTransport
{
    Rest,
    Falcon,
}

internal enum SettleEvent
{
    Send,
    AckOk,
    AckRejected,
    AckNotApplied,
    ErrorBeforeSend,
    ErrorAfterSend,
    DuplicateAck,
    AckForUnknownCommand,
    FallbackToRest,
    Abandon,
    Tick,
}

/// <summary>What one <see cref="CommandSettle.Step"/> tells the adapter.</summary>
internal readonly record struct SettleOutput(bool ReleaseSlot, bool CountCompleted, bool Ignored);

/// <summary>
/// One job command (complete / fail / throw) from send to confirmed outcome, identical for REST
/// and Falcon (Ada <c>Command_Settle</c>). The slot is released exactly once, on entering a final
/// state (Confirmed / Rejected / Unknown); only Confirmed counts as a completion; a sent command
/// is never sent again; a late ack after Unknown is a no-op.
/// </summary>
internal struct CommandSettle
{
    public SettlePhase Phase { get; private set; }
    public SettleTransport Transport { get; private set; }
    public bool Attempted { get; private set; }
    public int AckTimeoutMs { get; private set; }

    public readonly bool Released => IsFinal;
    public readonly bool Completed => Phase == SettlePhase.Confirmed;

    public static CommandSettle Make(SettleTransport transport, long ackTimeoutMs = 30_000) => new()
    {
        Phase = SettlePhase.Pending,
        Transport = transport,
        AckTimeoutMs = KernelLimits.Clamp(ackTimeoutMs, 1, KernelLimits.MaxDelayMs),
    };

    public readonly bool IsFinal => Phase is SettlePhase.Confirmed or SettlePhase.Rejected or SettlePhase.Unknown;

    public readonly bool CountsAsCompleted => Phase == SettlePhase.Confirmed;

    public readonly bool MayReleaseSlot => IsFinal;

    public readonly bool MaySend => Phase == SettlePhase.Pending;

    public readonly bool MayRetry => Phase == SettlePhase.Pending && Attempted;

    /// <summary>One event. <paramref name="elapsedMs"/> is read by <see cref="SettleEvent.Tick"/> only: the time since Send.</summary>
    public SettleOutput Step(SettleEvent ev, long elapsedMs = 0)
    {
        var ignored = new SettleOutput(false, false, true);
        if (IsFinal)
            return ignored;
        switch (ev)
        {
            case SettleEvent.Send when Phase == SettlePhase.Pending:
                Phase = SettlePhase.Sent;
                return new(false, false, false);
            case SettleEvent.AckOk when Phase == SettlePhase.Sent:
                return Finish(SettlePhase.Confirmed);
            case SettleEvent.AckRejected when Phase == SettlePhase.Sent:
                return Finish(SettlePhase.Rejected);
            case SettleEvent.AckNotApplied when Phase == SettlePhase.Sent:
                Phase = SettlePhase.Pending;
                Attempted = true;
                return new(false, false, false);
            case SettleEvent.ErrorBeforeSend when Phase == SettlePhase.Pending:
                Attempted = true;
                return new(false, false, false);
            case SettleEvent.ErrorAfterSend when Phase == SettlePhase.Sent:
                return Finish(SettlePhase.Unknown);
            case SettleEvent.FallbackToRest when Phase == SettlePhase.Sent:
                // The link dropped after the write: never resend.
                return Finish(SettlePhase.Unknown);
            case SettleEvent.FallbackToRest when Transport == SettleTransport.Falcon:
                Transport = SettleTransport.Rest;
                return new(false, false, false);
            case SettleEvent.Abandon when Phase == SettlePhase.Pending:
                return Finish(SettlePhase.Rejected);
            case SettleEvent.Tick when Phase == SettlePhase.Sent && elapsedMs >= AckTimeoutMs:
                return Finish(SettlePhase.Unknown);
            default:
                // Duplicate / unknown-command acks, and any event the phase does not accept.
                return ignored;
        }
    }

    private SettleOutput Finish(SettlePhase final)
    {
        Phase = final;
        return new(true, final == SettlePhase.Confirmed, false);
    }
}
