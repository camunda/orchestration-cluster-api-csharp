// Further machines of the contract kernel (Camunda_Contract sections 11-16 in
// https://github.com/camunda/orchestration-cluster-api-ada, src/camunda_contract.ads/.adb):
// activation poll pacing, client-scoped auth backoff, call-class routing and the initiation
// limiter, the Falcon link kernel and the transport pool. Like ContractKernel.cs, every machine
// is pure; ContractTraceReplayTests replays the golden traces against them.

namespace Camunda.Orchestration.Sdk.Contract;

/// <summary>SDK defaults the contract fixes (Ada <c>Default_*</c> constants, <c>spec/defaults.json</c>).</summary>
internal static class ContractDefaults
{
    public const int PollIntervalMs = 100;
    public const int PollErrorBaseMs = 2_000;
    public const int PollErrorCapMs = 60_000;

    /// <summary>
    /// First ceiling of the independent backpressure backoff (Ada <c>Default_Backpressure_Base_Ms</c>,
    /// decision activate.backpressure-pacing); it doubles per rejection up to the error cap.
    /// </summary>
    public const int PollBackpressureBaseMs = 500;

    /// <summary>The floor of every backpressure wait: max(pollIntervalMs, this).</summary>
    public const int MinBackpressureHoldMs = PollIntervalMs;

    public const int AuthBaseMs = 2_000;
    public const int AuthCapMs = 60_000;

    public const int InitiationCap = 256;

    public const int LinkBaseMs = 250;
    public const int LinkCapMs = 30_000;
    public const int LinkMaxFailures = 6;
    public const int LinkReprobeMs = 30_000;
    public const int LinkMinUpMs = 5_000;

    /// <summary>Upper bound of the <c>Poll_Ms</c> / <c>Initiation_Wait_Ms</c> subtypes.</summary>
    public const int MaxPollMs = 600_000;

    /// <summary>Upper bound of <c>Error_Streak</c>.</summary>
    public const int MaxErrorStreak = 100;
}

// ---------------------------------------------------------------- 11. poll machine

internal enum ActivateErrorClass
{
    Transient,
    Auth,
    Backpressure,
}

internal enum PollPacing
{
    Immediate,
    Empty,
    Error,
    AuthHold,
    BackpressureHold,
}

internal enum PollEvent
{
    Tick,
    ActivateOk,
    ActivateError,
}

/// <summary>What the poll loop waits before its next activation (jitter range, ms).</summary>
internal readonly record struct PollOutput(int MinMs, int MaxMs, PollPacing Pacing, bool Ready);

/// <summary>
/// Activation poll pacing: a full batch re-polls at once, an empty one waits the poll interval,
/// a transient error backs off exponentially (with equal jitter), auth and backpressure hold.
/// </summary>
internal struct PollState
{
    public int ErrorBaseMs { get; private set; }
    public int ErrorCapMs { get; private set; }
    public int PollIntervalMs { get; private set; }
    public int Streak { get; private set; }
    public int BackoffMs { get; private set; }

    /// <summary>The backpressure backoff ceiling; zero until the first rejection since the last successful poll.</summary>
    public int PressureBackoffMs { get; private set; }
    public PollPacing Pacing { get; private set; }
    public int WaitMinMs { get; private set; }
    public int WaitMaxMs { get; private set; }

    public static PollState Make(
        long pollIntervalMs = ContractDefaults.PollIntervalMs,
        long errorBaseMs = ContractDefaults.PollErrorBaseMs,
        long errorCapMs = ContractDefaults.PollErrorCapMs)
    {
        var cap = KernelLimits.Clamp(errorCapMs, 1, ContractDefaults.MaxPollMs);
        return new PollState
        {
            PollIntervalMs = KernelLimits.Clamp(pollIntervalMs, 0, ContractDefaults.MaxPollMs),
            ErrorCapMs = cap,
            ErrorBaseMs = KernelLimits.Clamp(errorBaseMs, 1, cap),
            Pacing = PollPacing.Immediate,
        };
    }

    /// <summary>Classifies a failed activation: 401/403 auth, 429 or 503 RESOURCE_EXHAUSTED backpressure, else transient.</summary>
    public static ActivateErrorClass Classify(long status, bool resourceExhausted = false) =>
        status is 401 or 403 ? ActivateErrorClass.Auth
        : status == 429 || (status == 503 && resourceExhausted) ? ActivateErrorClass.Backpressure
        : ActivateErrorClass.Transient;

    /// <summary>Re-poll once at least the activation floor of slots is free and the worker runs.</summary>
    public static bool ShouldRepoll(in WorkerSlotState s) =>
        !s.Stopped && s.FreeSlots >= AimdState.ActivationFloor(s.Capacity);

    /// <summary>
    /// Ada <c>Next_Pressure_Backoff</c>: min(500, cap) on the first rejection, then doubling to the cap.
    /// </summary>
    public static int NextPressureBackoff(int previous, int capMs) =>
        previous == 0 ? Math.Min(ContractDefaults.PollBackpressureBaseMs, capMs)
        : previous > capMs / 2 ? capMs
        : 2 * previous;

    /// <summary>Ada <c>Pressure_Floor</c>: max(pollIntervalMs, 100).</summary>
    public static int PressureFloor(int pollIntervalMs) =>
        Kernel.Floored(ContractDefaults.MinBackpressureHoldMs, pollIntervalMs);

    public PollOutput Step(
        PollEvent ev, long nJobs = 0, ActivateErrorClass errorClass = ActivateErrorClass.Transient, long elapsedMs = 0)
    {
        var floor = PollIntervalMs;
        switch (ev)
        {
            case PollEvent.Tick:
                return new PollOutput(WaitMinMs, WaitMaxMs, Pacing, elapsedMs >= WaitMinMs);
            case PollEvent.ActivateOk:
                Streak = 0;
                BackoffMs = 0;
                PressureBackoffMs = 0;
                // The poll interval paces empty polls only, never a full batch.
                Pacing = nJobs == 0 ? PollPacing.Empty : PollPacing.Immediate;
                WaitMinMs = WaitMaxMs = nJobs == 0 ? floor : 0;
                break;
            case PollEvent.ActivateError when errorClass == ActivateErrorClass.Auth:
                Pacing = PollPacing.AuthHold;
                WaitMinMs = WaitMaxMs = floor;
                break;
            case PollEvent.ActivateError when errorClass == ActivateErrorClass.Backpressure:
                Pacing = PollPacing.BackpressureHold;
                PressureBackoffMs = NextPressureBackoff(PressureBackoffMs, ErrorCapMs);
                var pressureFloor = PressureFloor(floor);
                WaitMinMs = Kernel.Floored(Kernel.JitterMin(PressureBackoffMs), pressureFloor);
                WaitMaxMs = Kernel.Floored(PressureBackoffMs, pressureFloor);
                break;
            case PollEvent.ActivateError:
                var next = Streak == 0 ? ErrorBaseMs
                    : BackoffMs > ErrorCapMs / 2 ? ErrorCapMs
                    : 2 * BackoffMs;
                if (Streak < ContractDefaults.MaxErrorStreak)
                    Streak++;
                BackoffMs = next;
                Pacing = PollPacing.Error;
                WaitMinMs = Kernel.Floored(Kernel.JitterMin(next), floor);
                WaitMaxMs = Kernel.Floored(next, floor);
                break;
        }
        return new PollOutput(WaitMinMs, WaitMaxMs, Pacing, WaitMinMs == 0);
    }
}

// ---------------------------------------------------------------- 12. auth backoff

internal enum AuthEvent
{
    Rejected,
    RequestOk,
    TransientError,
    Probe,
    Tick,
}

internal readonly record struct AuthOutput(
    bool ProbeAllowed, bool LogRejected, bool LogRecovered, bool LogReminder, int WaitMs);

/// <summary>
/// Client-scoped auth backoff: after a credential rejection, one probe per window (doubling up
/// to the cap) until a request succeeds; a log line on rejection, on recovery and per reminder.
/// </summary>
internal struct AuthBackoffState
{
    public int BaseMs { get; private set; }
    public int CapMs { get; private set; }
    public int ReminderMs { get; private set; }
    public bool IsRejected { get; private set; }
    public int Streak { get; private set; }
    public int WindowMs { get; private set; }
    public long WindowStartMs { get; private set; }
    public bool ProbeTaken { get; private set; }
    public long LastLogMs { get; private set; }

    public static AuthBackoffState Make(
        long baseMs = ContractDefaults.AuthBaseMs, long capMs = ContractDefaults.AuthCapMs, long reminderMs = 0)
    {
        var cap = KernelLimits.Clamp(capMs, 1, ContractDefaults.MaxPollMs);
        return new AuthBackoffState
        {
            CapMs = cap,
            BaseMs = KernelLimits.Clamp(baseMs, 1, cap),
            ReminderMs = KernelLimits.Clamp(reminderMs, 0, ContractDefaults.MaxPollMs),
        };
    }

    public AuthOutput Step(AuthEvent ev, long nowMs)
    {
        var was = IsRejected;
        var probeAllowed = true;
        var logReminder = false;
        switch (ev)
        {
            case AuthEvent.Rejected when !IsRejected:
                IsRejected = true;
                Streak = 1;
                WindowMs = BaseMs;
                WindowStartMs = nowMs;
                ProbeTaken = true;
                LastLogMs = nowMs;
                break;
            case AuthEvent.Rejected:
                WindowMs = WindowMs > CapMs / 2 ? CapMs : 2 * WindowMs;
                if (Streak < ContractDefaults.MaxErrorStreak)
                    Streak++;
                WindowStartMs = nowMs;
                ProbeTaken = true;
                break;
            case AuthEvent.RequestOk:
                var lastLog = was ? nowMs : LastLogMs;
                this = new AuthBackoffState { BaseMs = BaseMs, CapMs = CapMs, ReminderMs = ReminderMs, LastLogMs = lastLog };
                break;
            case AuthEvent.TransientError:
                break;
            case AuthEvent.Probe:
                if (IsRejected)
                {
                    if (!ProbeTaken || Kernel.ElapsedMs(nowMs, WindowStartMs) >= WindowMs)
                    {
                        WindowStartMs = nowMs;
                        ProbeTaken = true;
                    }
                    else
                    {
                        probeAllowed = false;
                    }
                }
                break;
            case AuthEvent.Tick:
                if (IsRejected && ReminderMs > 0 && Kernel.ElapsedMs(nowMs, LastLogMs) >= ReminderMs)
                {
                    LastLogMs = nowMs;
                    logReminder = true;
                }
                break;
        }
        if (ev != AuthEvent.Probe)
            probeAllowed = !IsRejected;
        var waitMs = 0;
        if (IsRejected)
        {
            var e = Kernel.ElapsedMs(nowMs, WindowStartMs);
            waitMs = e >= WindowMs ? 0 : (int)(WindowMs - e);
        }
        return new AuthOutput(probeAllowed, IsRejected && !was, was && !IsRejected, logReminder, waitMs);
    }
}

// ---------------------------------------------------------------- 14. routing and initiation limiter

/// <summary>The class of a call, for routing its 429/503 signals.</summary>
internal enum SignalClass
{
    Activation,
    Initiation,
    Exempt,
}

internal enum SignalRoute
{
    ToHttpGate,
    ToCaller,
    Nowhere,
}

internal enum InitiationOverflow
{
    FailFast,
    Block,
}

internal enum InitiationAdmission
{
    Admitted,
    Wait,
    Rejected,
}

internal static class CallRouting
{
    /// <summary>Activation signals feed the HTTP gate; initiating ones go to the caller; exempt ones nowhere.</summary>
    public static SignalRoute RouteOf(SignalClass c) => c switch
    {
        SignalClass.Activation => SignalRoute.ToHttpGate,
        SignalClass.Initiation => SignalRoute.ToCaller,
        _ => SignalRoute.Nowhere,
    };

    /// <summary>Feeds an outcome to the activation gate when (and only when) it is an activation outcome.</summary>
    public static void RouteOutcome(ref HttpGateState gate, SignalClass c, long status, long nowMs)
    {
        if (c != SignalClass.Activation)
            return;
        if (status is >= 200 and <= 299)
            gate.OnHttpHealthy(nowMs);
        else if (Kernel.IsBackpressureStatus(status))
            gate.OnHttpBackpressure(nowMs);
    }
}

/// <summary>
/// The opt-in initiation limiter: a fixed concurrency cap on initiating calls with an overflow
/// policy (fail fast, or block until <see cref="MaxWaitMs"/>). Disabled by default: every acquire
/// is admitted and nothing is counted. The adapter owns the waiting and asks again with the time
/// waited so far.
/// </summary>
internal struct InitiationLimiterState
{
    public bool Enabled { get; private set; }
    public int Cap { get; private set; }
    public InitiationOverflow Overflow { get; private set; }
    public int MaxWaitMs { get; private set; }
    public int InFlight { get; private set; }

    public static InitiationLimiterState Disabled() =>
        new() { Cap = ContractDefaults.InitiationCap, Overflow = InitiationOverflow.FailFast };

    public static InitiationLimiterState Make(long cap, InitiationOverflow overflow, long maxWaitMs) => new()
    {
        Enabled = true,
        Cap = KernelLimits.Clamp(cap, 1, KernelLimits.MaxSlots),
        Overflow = overflow,
        MaxWaitMs = KernelLimits.Clamp(maxWaitMs, 0, ContractDefaults.MaxPollMs),
    };

    public InitiationAdmission Acquire(long waitedMs)
    {
        if (!Enabled)
            return InitiationAdmission.Admitted;
        // The BLOCK deadline expired while waiting: never admit late, even if a slot just freed.
        if (Overflow == InitiationOverflow.Block && waitedMs > 0 && waitedMs >= MaxWaitMs)
            return InitiationAdmission.Rejected;
        if (InFlight < Cap)
        {
            InFlight++;
            return InitiationAdmission.Admitted;
        }
        return Overflow == InitiationOverflow.Block && waitedMs < MaxWaitMs
            ? InitiationAdmission.Wait
            : InitiationAdmission.Rejected;
    }

    public void Release()
    {
        if (InFlight > 0)
            InFlight--;
    }
}

// ---------------------------------------------------------------- 15. Falcon link kernel

internal enum LinkPhase
{
    Probing,
    Up,
    Lost,
    Reconnecting,
    RestOnly,
}

internal enum LinkEvent
{
    ProbeOk,
    ProbeRejected,
    ProbeUnsupported,
    LinkLost,
    ReconnectOk,
    ReconnectFailed,
    Tick,
}

internal enum LinkAction
{
    None,
    Dial,
    UseFalcon,
    UseRest,
}

internal enum FalconFrame
{
    CommandResult,
    CreateResult,
    ActivationResponse,
    ActivationError,
    ProtocolError,
}

internal readonly record struct LinkOutput(
    LinkAction Action, bool FailInFlight, int WaitMinMs, int WaitMaxMs, bool LogGiveUp, bool Ignored);

/// <summary>How a Falcon frame maps onto the kernel: its signal class and, for a command result, its settle event.</summary>
internal readonly record struct FrameRoute(
    SignalClass Class, bool HasSettle, SettleEvent Settle, bool Fallback, int Status, bool LoseLink);

/// <summary>
/// The Falcon (streaming transport) link lifecycle: probe, use while up, back off and redial on
/// loss, and fall back to REST after too many failed reconnects (re-probing later when supported).
/// </summary>
internal struct FalconLinkState
{
    public LinkPhase Phase { get; private set; }
    public int BaseMs { get; private set; }
    public int CapMs { get; private set; }
    public int MaxFailures { get; private set; }
    public int ReprobeMs { get; private set; }
    public int MinUpMs { get; private set; }
    public bool Supported { get; private set; }
    public int Failures { get; private set; }
    public int BackoffMs { get; private set; }
    public int WaitMinMs { get; private set; }
    public int WaitMaxMs { get; private set; }
    public long SinceMs { get; private set; }

    public readonly bool UsesFalcon => Phase == LinkPhase.Up;

    public static FalconLinkState Make(
        long baseMs = ContractDefaults.LinkBaseMs,
        long capMs = ContractDefaults.LinkCapMs,
        long maxFailures = ContractDefaults.LinkMaxFailures,
        long reprobeMs = ContractDefaults.LinkReprobeMs,
        long minUpMs = ContractDefaults.LinkMinUpMs,
        long nowMs = 0)
    {
        var cap = KernelLimits.Clamp(capMs, 1, ContractDefaults.MaxPollMs);
        return new FalconLinkState
        {
            Phase = LinkPhase.Probing,
            CapMs = cap,
            BaseMs = KernelLimits.Clamp(baseMs, 1, cap),
            MaxFailures = KernelLimits.Clamp(maxFailures, 1, 100),
            ReprobeMs = KernelLimits.Clamp(reprobeMs, 0, ContractDefaults.MaxPollMs),
            MinUpMs = KernelLimits.Clamp(minUpMs, 0, ContractDefaults.MaxPollMs),
            Supported = true,
            SinceMs = nowMs,
        };
    }

    // Base first, then doubling up to the cap.
    private readonly int NextBackoff() =>
        BackoffMs == 0 ? BaseMs : BackoffMs > CapMs / 2 ? CapMs : 2 * BackoffMs;

    private void Enter(LinkPhase phase, int waitMin, int waitMax, long nowMs)
    {
        Phase = phase;
        WaitMinMs = waitMin;
        WaitMaxMs = waitMax;
        SinceMs = nowMs;
    }

    public LinkOutput Step(LinkEvent ev, long nowMs)
    {
        var elapsed = Kernel.ElapsedMs(nowMs, SinceMs);
        var action = LinkAction.None;
        var lose = false;
        var giveUp = false;
        var changed = true;
        switch (Phase)
        {
            case LinkPhase.Probing when ev == LinkEvent.ProbeOk:
                Enter(LinkPhase.Up, 0, 0, nowMs);
                action = LinkAction.UseFalcon;
                break;
            case LinkPhase.Probing when ev is LinkEvent.ProbeRejected or LinkEvent.ProbeUnsupported:
                var again = ev == LinkEvent.ProbeRejected;
                Supported = again;
                Failures = 0;
                BackoffMs = 0;
                var w = again ? ReprobeMs : 0;
                Enter(LinkPhase.RestOnly, w, w, nowMs);
                action = LinkAction.UseRest;
                break;
            case LinkPhase.Up when ev == LinkEvent.LinkLost:
                BackoffMs = NextBackoff();
                Enter(LinkPhase.Lost, Kernel.JitterMin(BackoffMs), BackoffMs, nowMs);
                lose = true;
                break;
            case LinkPhase.Up when ev == LinkEvent.Tick && elapsed >= MinUpMs:
                Failures = 0;
                BackoffMs = 0;
                break;
            case LinkPhase.Lost when ev == LinkEvent.Tick && elapsed >= WaitMinMs:
                Enter(LinkPhase.Reconnecting, 0, 0, nowMs);
                action = LinkAction.Dial;
                break;
            case LinkPhase.Reconnecting when ev == LinkEvent.ReconnectOk:
                Phase = LinkPhase.Up;
                SinceMs = nowMs;
                action = LinkAction.UseFalcon;
                break;
            case LinkPhase.Reconnecting when ev == LinkEvent.ReconnectFailed && Failures + 1 >= MaxFailures:
                Failures = 0;
                BackoffMs = 0;
                var rw = Supported ? ReprobeMs : 0;
                Enter(LinkPhase.RestOnly, rw, rw, nowMs);
                action = LinkAction.UseRest;
                giveUp = true;
                break;
            case LinkPhase.Reconnecting when ev == LinkEvent.ReconnectFailed:
                var next = NextBackoff();
                Failures++;
                BackoffMs = next;
                Enter(LinkPhase.Lost, Kernel.JitterMin(next), next, nowMs);
                break;
            case LinkPhase.RestOnly when ev == LinkEvent.Tick && Supported && ReprobeMs > 0 && elapsed >= ReprobeMs:
                Enter(LinkPhase.Probing, 0, 0, nowMs);
                action = LinkAction.Dial;
                break;
            default:
                changed = false;
                break;
        }
        return new LinkOutput(action, lose, WaitMinMs, WaitMaxMs, giveUp, !changed);
    }

    /// <summary>Maps a Falcon frame onto the kernel events and signal class it stands for.</summary>
    public static FrameRoute MapFrame(FalconFrame frame, int status) => frame switch
    {
        FalconFrame.CommandResult when status is >= 200 and <= 299 =>
            new(SignalClass.Exempt, true, SettleEvent.AckOk, false, status, false),
        FalconFrame.CommandResult when Kernel.IsBackpressureStatus(status) =>
            new(SignalClass.Exempt, true, SettleEvent.AckNotApplied, true, status, false),
        FalconFrame.CommandResult when status is >= 400 and <= 499 =>
            new(SignalClass.Exempt, true, SettleEvent.AckRejected, false, status, false),
        FalconFrame.CommandResult =>
            new(SignalClass.Exempt, true, SettleEvent.ErrorAfterSend, false, status, false),
        FalconFrame.CreateResult =>
            new(SignalClass.Initiation, false, SettleEvent.Tick, false, status, false),
        FalconFrame.ActivationResponse =>
            new(SignalClass.Activation, false, SettleEvent.Tick, false, 200, false),
        FalconFrame.ActivationError =>
            new(SignalClass.Activation, false, SettleEvent.Tick, false, status, false),
        _ => new(SignalClass.Exempt, false, SettleEvent.Tick, false, status, true),
    };

    /// <summary>An in-flight Falcon command when the link drops: it falls back to REST.</summary>
    public static SettleOutput SettleOnLinkLoss(ref CommandSettle c) => c.Step(SettleEvent.FallbackToRest);

    /// <summary>Whether resending the command over REST is safe: complete or fail of a known job.</summary>
    public static bool RestResendSafe(SettlementKind kind, bool hasJobKey) =>
        hasJobKey && kind is SettlementKind.Complete or SettlementKind.Fail;
}

// ---------------------------------------------------------------- 16. transport pool

/// <summary>
/// The connection pool for the wire: admission (cap and overflow, like the initiation limiter)
/// and which admitted call opens a new connection. Live calls never exceed open streams, so there
/// is no hidden queue inside the HTTP library.
/// </summary>
internal struct TransportPoolState
{
    public const int MaxStreams = 1_000;
    public const int MaxConnections = 10_000;
    public const int MaxReconnects = 1_000_000_000;

    public int Connections { get; private set; }
    public int Streams { get; private set; }
    public int Cap { get; private set; }
    public InitiationOverflow Overflow { get; private set; }
    public int MaxWaitMs { get; private set; }
    public int InFlight { get; private set; }
    public int Open { get; private set; }
    public int Lost { get; private set; }
    public int Orphaned { get; private set; }
    public int Reconnects { get; private set; }

    public readonly int WireCapacity => Connections * Streams;

    /// <summary>Calls in flight on connections that are still open.</summary>
    public readonly int LiveInFlight => InFlight - Orphaned;

    /// <summary>Free streams on the open connections.</summary>
    public readonly int IdleStreams => Open * Streams > LiveInFlight ? Open * Streams - LiveInFlight : 0;

    /// <summary>Connections needed to carry <paramref name="cap"/> concurrent requests.</summary>
    public static int PoolSizeFor(int cap, int streams) => (cap + streams - 1) / streams;

    /// <summary>A pool sized from the admission cap (the default).</summary>
    public static TransportPoolState Make(long cap, long streams, InitiationOverflow overflow, long maxWaitMs)
    {
        var c = KernelLimits.Clamp(cap, 1, KernelLimits.MaxSlots);
        var s = KernelLimits.Clamp(streams, 1, MaxStreams);
        return new TransportPoolState
        {
            Connections = PoolSizeFor(c, s),
            Streams = s,
            Cap = c,
            Overflow = overflow,
            MaxWaitMs = KernelLimits.Clamp(maxWaitMs, 0, ContractDefaults.MaxPollMs),
        };
    }

    /// <summary>Admission bounded to a fixed pool.</summary>
    public static TransportPoolState MakeBounded(
        long connections, long streams, long cap, InitiationOverflow overflow, long maxWaitMs)
    {
        var n = KernelLimits.Clamp(connections, 1, MaxConnections);
        var s = KernelLimits.Clamp(streams, 1, MaxStreams);
        return new TransportPoolState
        {
            Connections = n,
            Streams = s,
            Cap = Math.Min(KernelLimits.Clamp(cap, 1, KernelLimits.MaxSlots), n * s),
            Overflow = overflow,
            MaxWaitMs = KernelLimits.Clamp(maxWaitMs, 0, ContractDefaults.MaxPollMs),
        };
    }

    /// <summary>
    /// Asks to put one call on the wire after waiting <paramref name="waitedMs"/>.
    /// <paramref name="newConnection"/>: the adapter opens one more connection for this call.
    /// </summary>
    public InitiationAdmission Acquire(long waitedMs, out bool newConnection)
    {
        newConnection = false;
        if (Overflow == InitiationOverflow.Block && waitedMs > 0 && waitedMs >= MaxWaitMs)
            return InitiationAdmission.Rejected;
        if (InFlight < Cap)
        {
            if (IdleStreams == 0)
            {
                // Every open stream is busy and InFlight < Cap <= wire capacity: a connection slot is free.
                newConnection = true;
                Open++;
                if (Lost > 0)
                {
                    Lost--;
                    Reconnects = Math.Min(Reconnects + 1, MaxReconnects);
                }
            }
            InFlight++;
            return InitiationAdmission.Admitted;
        }
        return Overflow == InitiationOverflow.Block && waitedMs < MaxWaitMs
            ? InitiationAdmission.Wait
            : InitiationAdmission.Rejected;
    }

    public void Release(bool onClosedConnection = false)
    {
        if (onClosedConnection && Orphaned > 0)
        {
            Orphaned--;
            InFlight--;
        }
        else if (InFlight > 0)
        {
            // A live call was released; keep Orphaned <= InFlight.
            InFlight--;
            Orphaned = Math.Min(Orphaned, InFlight);
        }
    }

    /// <summary>One open connection closed with <paramref name="calls"/> calls on it (as reported).</summary>
    public void ConnectionClosed(long calls = 0)
    {
        if (Open <= 0)
            return;
        Orphaned += ClosedOrphans(calls);
        Open--;
        Lost++;
    }

    // The reported calls, clamped to one connection's streams and the live calls, but at least the
    // live calls the remaining open connections cannot carry (those were on the closed one).
    private readonly int ClosedOrphans(long calls)
    {
        var live = LiveInFlight;
        var reported = (int)Math.Min(Math.Max(calls, 0), Math.Min(Streams, live));
        var rest = (Open - 1) * Streams;
        var forced = live > rest ? live - rest : 0;
        return Math.Max(reported, forced);
    }

    /// <summary>Splits a call's latency into time queued before sending and time at the server.</summary>
    public static (long QueuedMs, long ServerMs) SplitTiming(long admittedAtMs, long sentAtMs, long respondedAtMs) =>
        (sentAtMs - admittedAtMs, respondedAtMs - sentAtMs);
}

// ---------------------------------------------------------------- spec/defaults.json

/// <summary>
/// The contract's configuration defaults and env-var parsing rules (Ada <c>spec/defaults.json</c>):
/// the value each key resolves to, unset or from its environment variable. A pure resolver the
/// defaults traces replay against; <see cref="ConfigurationHydrator"/> is the SDK's own config surface.
/// </summary>
internal static class ContractConfig
{
    /// <summary>Thrown for a value the contract rejects.</summary>
    internal sealed class InvalidValueException(string key, string value)
        : Exception($"invalid value '{value}' for {key}");

    private static readonly Dictionary<string, object> Defaults = new()
    {
        ["worker.pollIntervalMs"] = ContractDefaults.PollIntervalMs,
        ["worker.pollBackpressureBaseMs"] = ContractDefaults.PollBackpressureBaseMs,
        ["worker.pollErrorBaseMs"] = ContractDefaults.PollErrorBaseMs,
        ["worker.pollErrorCapMs"] = ContractDefaults.PollErrorCapMs,
        ["worker.maxJobsActive"] = 32,
        ["auth.backoffBaseMs"] = ContractDefaults.AuthBaseMs,
        ["auth.backoffCapMs"] = ContractDefaults.AuthCapMs,
        ["jobCommandRetry.unfencedFailAndError"] = "Off",
        ["jobCommandRetry.leaseMarginMs"] = 2_000,
        ["worker.commandAckTimeoutMs"] = 30_000,
        ["call.maxAttempts"] = 3,
        ["call.retryBaseMs"] = 100,
        ["call.retryMaxMs"] = 2_000,
        ["call.retryUnknownOutcome"] = false,
        ["gate.floorBackoffBaseMs"] = HttpGateState.DefaultFloorBackoffBaseMs,
        ["gate.floorBackoffCapMs"] = HttpGateState.DefaultFloorBackoffCapMs,
        ["initiation.retryBackpressure"] = false,
        ["initiation.maxInFlight"] = 0,
        ["initiation.overflow"] = "Fail_Fast",
        ["initiation.maxWaitMs"] = 0,
        ["falcon.reconnectBaseMs"] = ContractDefaults.LinkBaseMs,
        ["falcon.reconnectCapMs"] = ContractDefaults.LinkCapMs,
        ["falcon.maxFailures"] = ContractDefaults.LinkMaxFailures,
        ["falcon.reprobeMs"] = ContractDefaults.LinkReprobeMs,
        ["falcon.minUpMs"] = ContractDefaults.LinkMinUpMs,
    };

    /// <summary>The default for <paramref name="key"/>.</summary>
    public static object Default(string key) =>
        Defaults.TryGetValue(key, out var v) ? v : throw new ArgumentException($"unknown key {key}", nameof(key));

    /// <summary>The value <paramref name="key"/> resolves to when its env var holds <paramref name="raw"/> (null: unset).</summary>
    public static object Resolve(string key, string? raw)
    {
        if (raw is null)
            return Default(key);
        var v = raw.Trim();
        switch (key)
        {
            case "jobCommandRetry.unfencedFailAndError":
                return v.ToLowerInvariant() switch
                {
                    "off" => "Off",
                    "within-lease" => "Within_Lease",
                    _ => throw new InvalidValueException(key, raw),
                };
            case "jobCommandRetry.leaseMarginMs":
                return int.TryParse(v, out var m) && m >= 0 ? m : throw new InvalidValueException(key, raw);
            case "call.retryUnknownOutcome":
            case "initiation.retryBackpressure":
                // Lenient: only a recognised "on" value enables; anything else is off.
                return v.ToLowerInvariant() is "true" or "on" or "1" or "yes";
            case "initiation.maxInFlight":
            case "initiation.maxWaitMs":
                // Lenient: an unparsable or negative value means "unset" (0).
                return int.TryParse(v, out var n) && n > 0 ? n : 0;
            case "initiation.overflow":
                return v.Equals("block", StringComparison.OrdinalIgnoreCase) ? "Block" : "Fail_Fast";
            default:
                return Default(key);
        }
    }
}
