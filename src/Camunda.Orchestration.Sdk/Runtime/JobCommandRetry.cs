using System.Collections.Concurrent;
using Camunda.Orchestration.Sdk.Contract;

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
/// The job's lease, owned by the worker while it executes one job: the contract kernel's
/// <see cref="LeaseState"/>, held at activation. The first job command (complete, fail,
/// throwError) handed to the transport settles it; a settled lease is never settled again, so
/// the worker never follows up with failJob or throwError, also not on cancellation (#584).
/// <para>Lease-expiry fencing (#606): the lease is lost (the kernel's <c>expire</c> event) once
/// the activation's deadline has passed, or once the same job is activated again by a worker of the
/// same client, which supersedes this activation. A lost lease is never settled: a stale
/// complete, fail or throwError is refused locally, before it reaches the transport, so it cannot
/// settle another worker's activation of the job.</para>
/// </summary>
internal sealed class JobCommandLedger
{
    private static readonly AsyncLocal<JobCommandLedger?> Current = new();

    /// <summary>Creates a registry of live activations, one per client: the newest live activation per job key.</summary>
    public static ConcurrentDictionary<string, JobCommandLedger> NewRegistry() => new(StringComparer.Ordinal);

    private readonly object _lock = new();
    private LeaseState _lease = LeaseState.Held;
    private object? _owner;
    private bool _superseded;
    private long? _deadlineMs;
    private readonly List<TimeoutUpdate> _inFlight = [];
    private bool _ambiguous;
    private long? _groupMinMs;
    private long? _groupBaseMs;
    private bool _groupAnyApplied;
    // Registered behind a live activation by epoch alone, with its own distinct server lease
    // token (#611): another client may have shortened the live lease, so the local order may be
    // wrong. A deferred activation keeps its lease (it is not superseded) but only commands and
    // updates fenced by its own lease token may be sent for it: the server's token check decides.
    // It is published under a token-qualified key (see DeferredKey), never replacing the live one.
    private bool _epochDeferred;

    public required string JobKey { get; init; }

    /// <summary>The activation's lease token, or <c>null</c> if it was activated without a lease.</summary>
    public string? LeaseToken { get; init; }

    /// <summary>
    /// The registry (one per client instance, hence one per cluster) this activation was
    /// registered in, or <c>null</c> for an unregistered ledger. A command for the same job key
    /// sent through another client is another job and never settles or fences this activation.
    /// </summary>
    public ConcurrentDictionary<string, JobCommandLedger>? Owner { get; init; }

    /// <summary>
    /// The activation's lease epoch: the deadline the server issued at activation (epoch ms), or
    /// <c>null</c> if unknown. The server re-activates a job only after the previous lease ended,
    /// so a newer activation of a job always carries a later activation deadline. Activations
    /// are ordered by this, never by when their responses arrived (#609).
    /// </summary>
    public long? LeaseEpoch { get; init; }

    /// <summary>
    /// The activating worker's effective job-command retry settings, or <c>null</c> if unknown.
    /// A handler that sends a job command by key (without a <see cref="JobCommandScope"/>) gets
    /// its retry rule and send cutoff from these.
    /// </summary>
    public JobCommandRetrySettings? RetrySettings { get; init; }

    /// <summary>The activation's deadline (epoch ms), or <c>null</c> if unknown (never expires by time).</summary>
    public long? DeadlineMs
    {
        get
        {
            lock (_lock)
                return _deadlineMs;
        }
        init => _deadlineMs = value;
    }

    private bool _confirmed;

    /// <summary>
    /// Whether the server confirmed the job command sent for this activation (by the worker or
    /// its handler): a 2xx, or a retry's 404 after an attempt that may have landed.
    /// </summary>
    public bool CommandConfirmed
    {
        get
        {
            lock (_lock)
                return _confirmed;
        }
    }

    /// <summary>Records that the server confirmed this activation's job command.</summary>
    public void RecordConfirmed()
    {
        lock (_lock)
            _confirmed = true;
    }

    /// <summary>Whether the lease may no longer be settled: a command was sent, or the lease was lost.</summary>
    public bool CommandSent
    {
        get
        {
            lock (_lock)
                return !Kernel.MaySettle(_lease);
        }
    }

    /// <summary>Whether the lease was lost (expired or superseded) before it was settled.</summary>
    public bool Lost
    {
        get
        {
            lock (_lock)
                return _lease == LeaseState.Lost;
        }
    }

    /// <summary>
    /// Whether the lease is lost at <paramref name="nowMs"/>: superseded, or held past its
    /// deadline (which expires it now).
    /// </summary>
    public bool IsLost(long nowMs)
    {
        lock (_lock)
        {
            if (_lease == LeaseState.Held && (_superseded || (_deadlineMs is { } deadline && nowMs >= deadline)))
                Kernel.ExpireLease(ref _lease);
            return _lease == LeaseState.Lost;
        }
    }

    /// <summary>
    /// A conservative lower bound of the deadline the server may currently hold for this
    /// activation: the activation epoch, bounded by the local deadline and by the earliest
    /// deadline any timeout update in flight could have set (its send time plus its timeout;
    /// the server applies it no earlier than it was sent). An extending update never lowers
    /// the bound; a shortening one does. An update not yet sent cannot have been applied.
    /// </summary>
    private long? CurrentEpoch
    {
        get
        {
            lock (_lock)
            {
                var bound = LeaseEpoch;
                if (bound is null)
                    return null;
                if (_deadlineMs is { } d)
                    bound = Math.Min(bound.Value, d);
                foreach (var update in _inFlight)
                {
                    if (update.StartMs is { } start && !update.Detached)
                        bound = Math.Min(bound.Value, start + update.TimeoutMs);
                }
                return bound;
            }
        }
    }

    /// <summary>The registry key of a deferred activation: its job key qualified by its lease token.</summary>
    private static string DeferredKey(string jobKey, string leaseToken) => jobKey + "\u0000" + leaseToken;

    /// <summary>
    /// Whether this activation was ordered behind a live one by deadline alone and may still be
    /// settled by a command carrying its lease token (the server decides; #611).
    /// </summary>
    public bool EpochDeferred
    {
        get
        {
            lock (_lock)
                return _epochDeferred;
        }
    }

    /// <summary>
    /// Whether this activation is lost only by local deadline ordering and its next command (which
    /// carries its lease token) is left to the server (#611): epoch-deferred, unsettled, and within
    /// its own deadline.
    /// </summary>
    public bool DeferredToServer(long nowMs)
    {
        lock (_lock)
            return _epochDeferred && _lease != LeaseState.Settled
                && !(_deadlineMs is { } deadline && nowMs >= deadline);
    }

    private bool HoldsLease(long nowMs) => !IsLost(nowMs) && !IsSettled();

    private bool IsSettled()
    {
        lock (_lock)
            return _lease == LeaseState.Settled;
    }

    /// <summary>Sets a fresh ambient ledger for <paramref name="jobKey"/> until the handle is disposed.</summary>
    public static IDisposable Enter(string jobKey, out JobCommandLedger ledger) => Enter(jobKey, null, null, out ledger);

    /// <summary>
    /// Registers and enters a fresh ledger for one activation of <paramref name="jobKey"/>; see
    /// <see cref="Register"/> and <see cref="Enter(JobCommandLedger, ConcurrentDictionary{string, JobCommandLedger}?)"/>.
    /// </summary>
    public static IDisposable Enter(string jobKey, long? deadlineMs,
        ConcurrentDictionary<string, JobCommandLedger>? registry, out JobCommandLedger ledger)
    {
        ledger = Register(jobKey, deadlineMs, registry);
        return Enter(ledger, registry);
    }

    /// <summary>
    /// Creates the ledger for one activation of <paramref name="jobKey"/> and publishes it in
    /// <paramref name="registry"/> (the client's live activations). Any older live activation of
    /// the same job is superseded <em>before</em> the new one is published, under one lock per
    /// registry, so a stale activation can never claim its lease after its replacement is visible.
    /// The worker calls this in activation order, before scheduling the handler, so a delayed
    /// handler task of an older activation cannot supersede a newer one.
    /// <para>An activation whose deadline is already at or before <paramref name="nowMs"/> (a
    /// delayed activation response) is registered lost and is neither published nor allowed to
    /// supersede the live activation: it can no longer hold the job.</para>
    /// <para>Activations are ordered by <see cref="LeaseEpoch"/> (#609): an activation whose
    /// epoch is older than the live one's (a delayed response processed after a newer
    /// activation, e.g. by another worker of the same client) is registered lost and does not
    /// supersede it, but only while the live activation still holds the lease: a settled or lost
    /// live activation is always superseded, since epochs depend on each worker's timeout. Equal or unknown epochs fall back to registration order.</para>
    /// </summary>
    public static JobCommandLedger Register(string jobKey, long? deadlineMs,
        ConcurrentDictionary<string, JobCommandLedger>? registry, long nowMs = long.MinValue, string? leaseToken = null,
        JobCommandRetrySettings? retrySettings = null)
    {
        var created = new JobCommandLedger
        {
            RetrySettings = retrySettings,
            JobKey = jobKey,
            DeadlineMs = deadlineMs,
            LeaseToken = leaseToken,
            LeaseEpoch = deadlineMs,
            Owner = registry,
        };
        if (deadlineMs is { } deadline && nowMs >= deadline)
        {
            created.Expire();
            return created;
        }
        if (registry is null)
            return created;
        lock (registry)
        {
            if (registry.TryGetValue(jobKey, out var old))
            {
                // Only a live activation that still holds the job (not settled, not lost) can
                // outrank the new one: the epoch is the activation deadline, which depends on
                // each worker's timeout and so is not monotonic across activations. A settled or
                // lost old activation no longer holds the job, so the new activation wins.
                // A timeout update recomputes the server deadline as now + timeout, so the
                // epoch is bounded by the live lease's current deadline and by the earliest
                // deadline any update still in flight could have set.
                if (old.HoldsLease(nowMs)
                    && old.CurrentEpoch is { } liveEpoch
                    && created.LeaseEpoch is { } epoch && epoch < liveEpoch)
                {
                    // A timeout change by another client (#611) can shorten the live lease on
                    // the server without this client seeing it, so an activation with its own
                    // distinct lease token and an older epoch may be a valid re-activation (the
                    // previous activation may be tokenless: workers can differ in WithLease).
                    // Neither ordering is trusted: both stay live, and the deferred one may only
                    // send commands fenced by its own token, which the server decides.
                    if (created.LeaseToken is { } token
                        && !string.Equals(token, old.LeaseToken, StringComparison.Ordinal))
                    {
                        lock (created._lock)
                            created._epochDeferred = true;
                        registry[DeferredKey(jobKey, token)] = created;
                        return created;
                    }
                    created.Supersede();
                    return created;
                }
                // Symmetrically, a newer epoch does not prove the live activation lost: a delayed
                // response of an earlier activation with a longer timeout can arrive after a valid
                // re-activation (#611). A live activation with its own distinct lease token stays
                // registered as deferred, so commands fenced by its token are left to the server.
                if (old.HoldsLease(nowMs) && old.LeaseToken is { } oldToken
                    && old.CurrentEpoch is { } heldEpoch
                    && created.LeaseEpoch is { } newEpoch && newEpoch > heldEpoch
                    && !string.Equals(oldToken, created.LeaseToken, StringComparison.Ordinal))
                {
                    lock (old._lock)
                        old._epochDeferred = true;
                    registry[DeferredKey(jobKey, oldToken)] = old;
                }
                else
                {
                    old.Supersede();
                }
            }
            registry[jobKey] = created;
        }
        return created;
    }

    /// <summary>
    /// Sets <paramref name="ledger"/> as the ambient ledger until the handle is disposed. With a
    /// <paramref name="registry"/>, disposing also unpublishes the ledger (if still current).
    /// </summary>
    public static IDisposable Enter(JobCommandLedger ledger,
        ConcurrentDictionary<string, JobCommandLedger>? registry = null)
    {
        var previous = Current.Value;
        Current.Value = ledger;
        return new Restore(previous, ledger, registry);
    }

    /// <summary>The kernel's <c>expire</c> event: a held lease becomes lost; a settled one stays settled.</summary>
    public void Expire()
    {
        lock (_lock)
            Kernel.ExpireLease(ref _lease);
    }

    /// <summary>
    /// A newer activation of the job replaced this one: a held lease is lost, and a settled one
    /// may no longer send unfenced retries (they could settle the newer activation).
    /// </summary>
    public void Supersede()
    {
        lock (_lock)
        {
            _superseded = true;
            Kernel.ExpireLease(ref _lease);
        }
    }

    /// <summary>
    /// A successful job update set a new timeout, sent (after authentication) at
    /// <paramref name="requestStartMs"/>. Equivalent to <see cref="BeginUpdate"/>,
    /// <see cref="TimeoutUpdate.MarkSent"/> and <see cref="CompleteUpdate"/> with no overlap.
    /// </summary>
    public void ExtendDeadline(long requestStartMs, long timeoutMs)
    {
        var update = BeginUpdate(timeoutMs);
        update.StartMs = requestStartMs;
        CompleteUpdate(update, applied: true);
    }

    /// <summary>
    /// Registers a timeout update for this activation before it is sent. Updates that are in
    /// flight at the same time are <em>ambiguous</em>: request start order does not establish the
    /// order in which the server applies them, so the local deadline only takes the shortest of
    /// their candidate deadlines (#606).
    /// </summary>
    public TimeoutUpdate BeginUpdate(long timeoutMs, bool fenced = false)
    {
        var update = new TimeoutUpdate(this, timeoutMs) { Fenced = fenced };
        lock (_lock)
        {
            if (_inFlight.Count == 0)
            {
                // The deadline before this group of updates: if none of them is known to have
                // been applied, the server may still hold it (#606).
                _groupBaseMs = _deadlineMs;
                _groupAnyApplied = false;
            }
            if (_inFlight.Count > 0)
            {
                _ambiguous = true;
                foreach (var other in _inFlight)
                    other.Ambiguous = true;
                update.Ambiguous = true;
            }
            _inFlight.Add(update);
        }
        return update;
    }

    /// <summary>
    /// A timeout update finished. Its candidate deadline is anchored to when it was handed to the
    /// network (<see cref="TimeoutUpdate.StartMs"/>), so neither authentication delay nor response
    /// latency lengthens the local lease. An update sent after the lease was lost (superseded, or
    /// at or past its deadline) does not restore it. A non-overlapping applied update sets the
    /// deadline; an ambiguous one (overlapping another update), or one whose outcome is unknown
    /// (<paramref name="applied"/> <c>false</c>), may only shorten it, and once the last of an
    /// overlapping group finishes the deadline is the shortest candidate of the group. Once the
    /// lease is settled, no update extends the deadline any more: its order relative to the
    /// settlement on the server is unknown (#609).
    /// </summary>
    public void CompleteUpdate(TimeoutUpdate update, bool applied)
    {
        lock (_lock)
        {
            if (!_inFlight.Remove(update))
                return;
            // Never handed to the network (failed before the transport): it changed nothing.
            if (update.StartMs is not { } start)
            {
            }
            else if (_lease == LeaseState.Lost || _superseded || update.Detached
                || (_deadlineMs is { } deadline && start >= deadline))
            {
                if (!update.Detached)
                    Kernel.ExpireLease(ref _lease);
            }
            else
            {
                var candidate = start + update.TimeoutMs;
                if (applied)
                    _groupAnyApplied = true;
                // A response that arrives after the lease was settled may only shorten the
                // deadline: the server may have applied the settlement first (#609).
                if (update.Ambiguous || !applied || _lease == LeaseState.Settled)
                {
                    _groupMinMs = _groupMinMs is { } m ? Math.Min(m, candidate) : candidate;
                    if (_deadlineMs is null || candidate < _deadlineMs)
                        _deadlineMs = candidate;
                }
                else
                {
                    _deadlineMs = candidate;
                }
            }
            if (_inFlight.Count == 0)
            {
                if (_ambiguous && _groupMinMs is { } groupMin && _lease != LeaseState.Lost)
                {
                    groupMin = _lease == LeaseState.Settled && _deadlineMs is { } current
                        ? Math.Min(groupMin, current)
                        : groupMin;
                    // With no update of the group known to be applied, the server may have
                    // applied none of them: the pre-group deadline still bounds the lease.
                    _deadlineMs = !_groupAnyApplied && _groupBaseMs is { } groupBase
                        ? Math.Min(groupMin, groupBase)
                        : groupMin;
                }
                _ambiguous = false;
                _groupMinMs = null;
                _groupBaseMs = null;
                _groupAnyApplied = false;
            }
        }
    }

    /// <summary>
    /// Called by the transport, after authentication, just before a timeout update is handed to
    /// the network. If the activation's lease was lost while the update waited, it is detached
    /// (it never moves the deadline) and, when it carries no lease token, refused: it could
    /// otherwise change the timeout of another worker's re-activation.
    /// </summary>
    private void MarkUpdateSent(TimeoutUpdate update, long nowMs, bool fenced)
    {
        lock (_lock)
        {
            // A deferred activation (#611) may only send updates fenced by its own lease token.
            if (_epochDeferred && !fenced)
            {
                // Left registered: CompleteUpdate (always called by the sender) removes it and
                // clears the overlap-group state, so a stale group minimum cannot linger.
                update.Detached = true;
                throw new JobLeaseLostException(JobKey);
            }
            if (_superseded || _lease == LeaseState.Lost || (_deadlineMs is { } deadline && nowMs >= deadline))
            {
                Kernel.ExpireLease(ref _lease);
                update.Detached = true;
                if (!fenced)
                {
                    throw new JobLeaseLostException(JobKey);
                }
                return;
            }
            if (_lease == LeaseState.Settled)
            {
                // Sent after the settlement: the activation is over. An unfenced update could
                // change the timeout of a re-activation by another worker (#609).
                update.Detached = true;
                if (!fenced)
                {
                    throw new JobLeaseLostException(JobKey);
                }
                return;
            }
            update.StartMs = nowMs;
        }
    }

    /// <summary>One timeout update of an activation, from before it is sent until its response.</summary>
    internal sealed class TimeoutUpdate(JobCommandLedger ledger, long timeoutMs)
    {
        private static readonly AsyncLocal<TimeoutUpdate?> CurrentUpdate = new();

        public JobCommandLedger Ledger { get; } = ledger;
        public long TimeoutMs { get; } = timeoutMs;
        public long? StartMs { get; set; }
        public bool Ambiguous { get; set; }
        public bool Detached { get; set; }

        /// <summary>Whether the update carries a lease token (the server then fences it).</summary>
        public bool Fenced { get; init; }

        /// <summary>The timeout update being sent in this async context, if any.</summary>
        public static TimeoutUpdate? Ambient
        {
            get => CurrentUpdate.Value;
            set => CurrentUpdate.Value = value;
        }

        /// <summary>See <see cref="MarkUpdateSent"/>.</summary>
        public void MarkSent(long nowMs) => Ledger.MarkUpdateSent(this, nowMs, Fenced);
    }

    /// <summary>
    /// The activation a job update for <paramref name="jobKey"/> was issued for, resolved when the
    /// update is sent: the ambient activation (the handler's own job), else the client's current
    /// live activation of the job. An update carrying a lease token applies only to the
    /// activation holding that token; one for another (older or newer) activation is out of
    /// context and resolves to <c>null</c>, so it never moves this activation's deadline.
    /// </summary>
    public static JobCommandLedger? ForUpdate(string? jobKey, string? leaseToken,
        ConcurrentDictionary<string, JobCommandLedger>? registry)
    {
        if (jobKey is null)
            return null;
        var ledger = AmbientFor(jobKey, registry) ?? Resolve(jobKey, leaseToken, registry);
        if (ledger is null)
            return null;
        // A token-bearing update targets exactly the activation holding that token. An update
        // whose activation is not registered yet (it races registration) must not fall through to
        // another activation, tokenless or not: it is a no-op locally, so it can never move a
        // deadline that orders, and so blocks, the token's own fenced completion (#611).
        if (leaseToken is not null
            && !string.Equals(leaseToken, ledger.LeaseToken, StringComparison.Ordinal))
            return null;
        return ledger;
    }

    /// <summary>
    /// Called by the transport pipeline just before a request is handed to the network, after
    /// any authentication delay (e.g. an OAuth token fetch). An unfenced job command whose lease
    /// was lost while it waited is refused here, so it cannot reach another worker's
    /// re-activation. A fenced command is left to the server's lease token check.
    /// </summary>
    /// <exception cref="JobLeaseLostException">The ambient unfenced command's lease was lost.</exception>
    public static void EnsureHeldAtTransport(long nowMs)
    {
        TimeoutUpdate.Ambient?.MarkSent(nowMs);
        // A retry of an unfenced fail/throwError bound by deadline - margin must not reach the
        // network past it, also when authentication (a token fetch) delayed it (#584).
        JobCommandAttempt.Ambient?.EnsureBeforeCutoff(nowMs);
        if (JobCommandAttempt.Ambient is not { Fenced: false, JobKey: { } jobKey } attempt
            || AmbientFor(jobKey, attempt.Registry) is not { } ledger)
            return;
        lock (ledger._lock)
        {
            if (ledger._epochDeferred)
                throw new JobLeaseLostException(jobKey);
            if (ledger._superseded || (ledger._deadlineMs is { } deadline && nowMs >= deadline))
            {
                Kernel.ExpireLease(ref ledger._lease);
                throw new JobLeaseLostException(jobKey);
            }
        }
    }

    /// <summary>
    /// The ambient ledger if it tracks <paramref name="jobKey"/> for the client owning
    /// <paramref name="registry"/>: the same job key sent through another client (another
    /// cluster) is another job. The client sends every command with its registry; a
    /// <c>null</c> on either side (an unregistered ledger, or a caller that names no client)
    /// does not distinguish clients.
    /// </summary>
    public static JobCommandLedger? AmbientFor(string? jobKey,
        ConcurrentDictionary<string, JobCommandLedger>? registry = null) =>
        jobKey is not null && Current.Value is { } ledger && ledger.JobKey == jobKey
            && (ledger.Owner is null || registry is null || ReferenceEquals(ledger.Owner, registry))
            ? ledger
            : null;

    /// <summary>
    /// Called just before each attempt of a job command is sent. Settles the ambient lease if it
    /// is for that job, claiming it for <paramref name="command"/> (one logical command, across
    /// its retries). A different command for an already settled lease is rejected before it is
    /// sent: the kernel only settles a held lease, so a handler cannot complete and then fail a job.
    /// A lease whose deadline is at or before <paramref name="nowMs"/>, or that was superseded by
    /// a newer activation, is lost and refused with <see cref="JobLeaseLostException"/>. Lease
    /// validity is rechecked on every attempt: a retry of the settling command that carries no
    /// lease token is refused once the lease has expired or been superseded.
    /// </summary>
    /// <exception cref="InvalidOperationException">The lease was settled by another command, or lost.</exception>
    /// <returns>
    /// The activation the command targets (the ambient one, or the registered activation an
    /// out-of-context command settles), or <c>null</c> if it targets none; the caller confirms
    /// this same activation when the server accepts the command.
    /// </returns>
    public static JobCommandLedger? RecordSent(string? jobKey, object? command, long nowMs = long.MinValue,
        string? leaseToken = null, ConcurrentDictionary<string, JobCommandLedger>? registry = null)
    {
        if (AmbientFor(jobKey, registry) is not { } ledger)
            return SettleOutOfContext(jobKey, leaseToken, registry);
        lock (ledger._lock)
        {
            // A deferred activation may only send commands fenced by its own lease token (#611).
            if (ledger._epochDeferred && (command is not JobCommandAttempt { Fenced: true }
                || !string.Equals(leaseToken, ledger.LeaseToken, StringComparison.Ordinal)))
                throw new JobLeaseLostException(jobKey!);
            var stale = ledger._superseded || (ledger._deadlineMs is { } deadline && nowMs >= deadline);
            if (stale)
                Kernel.ExpireLease(ref ledger._lease);
            if (Kernel.Settle(ref ledger._lease))
            {
                ledger._owner = command;
                return ledger;
            }
            if (ledger._lease == LeaseState.Settled && command is not null && ReferenceEquals(ledger._owner, command))
            {
                // A retry of the command that settled the lease. A fenced retry is checked by the
                // server's lease token; an unfenced one must still hold the lease locally.
                if (stale && command is not JobCommandAttempt { Fenced: true })
                    throw new JobLeaseLostException(jobKey!);
                return ledger;
            }
            if (ledger._lease == LeaseState.Lost)
                throw new JobLeaseLostException(jobKey!);
        }
        throw new InvalidOperationException(
            $"Job {jobKey} was already settled by an earlier complete, fail or throwError command; a job can be settled only once.");
    }

    /// <summary>
    /// A complete, fail or throwError sent outside the activation's ambient context (e.g. from
    /// another task). A token-bearing command targets the registered activation holding that lease
    /// token; a tokenless one targets only a tokenless live activation (the server rejects it
    /// for an activation that carries a lease token). The targeted activation
    /// then no longer holds the job: the server may make the job activatable again (a failure
    /// with retries left), so it must not keep local ownership and outrank a re-activation (#609).
    /// </summary>
    private static JobCommandLedger? SettleOutOfContext(string? jobKey, string? leaseToken,
        ConcurrentDictionary<string, JobCommandLedger>? registry)
    {
        if (Resolve(jobKey, leaseToken, registry) is not { } ledger)
            return null;
        // The server fences a leased activation by its token: a command whose token differs
        // (including a tokenless command against a token-bearing activation) is rejected and
        // must not settle it. Tokenless activations match only tokenless commands.
        if (!string.Equals(ledger.LeaseToken, leaseToken, StringComparison.Ordinal))
            return null;
        lock (ledger._lock)
        {
            // Only an activation this command actually settles is its target: a lost or
            // already settled ledger must not be confirmed by it.
            if (!Kernel.Settle(ref ledger._lease))
                return null;
            ledger._owner = null;
        }
        return ledger;
    }

    /// <summary>
    /// The registered activation of <paramref name="jobKey"/> that a command or update carrying
    /// <paramref name="leaseToken"/> targets: the live activation, else a deferred activation
    /// holding that token (#611).
    /// </summary>
    private static JobCommandLedger? Resolve(string? jobKey, string? leaseToken,
        ConcurrentDictionary<string, JobCommandLedger>? registry)
    {
        if (jobKey is null || registry is null)
            return null;
        // A token naming a deferred activation targets it exactly, even when the live
        // activation has no token: a tokenless live ledger must not absorb its commands.
        // Read both keys under the registry lock that Register and Restore take, so a lookup
        // cannot straddle Register moving the live activation to its deferred key (and then
        // see the replacement for a token that names the moved activation).
        lock (registry)
        {
            if (leaseToken is not null && registry.TryGetValue(DeferredKey(jobKey, leaseToken), out var deferred))
                return deferred;
            registry.TryGetValue(jobKey, out var live);
            return live;
        }
    }

    private sealed class Restore(JobCommandLedger? previous, JobCommandLedger entered,
        ConcurrentDictionary<string, JobCommandLedger>? registry) : IDisposable
    {
        public void Dispose()
        {
            if (registry is not null)
            {
                lock (registry)
                {
                    registry.TryRemove(new KeyValuePair<string, JobCommandLedger>(entered.JobKey, entered));
                    if (entered.LeaseToken is { } token)
                        registry.TryRemove(new KeyValuePair<string, JobCommandLedger>(DeferredKey(entered.JobKey, token), entered));
                }
            }
            Current.Value = previous;
        }
    }
}

/// <summary>
/// A job command was refused locally because this activation's lease was lost: the job's deadline
/// passed, or the job was activated again (superseding this activation). Sending it could settle
/// another worker's activation of the job (#606).
/// </summary>
internal sealed class JobLeaseLostException(string jobKey)
    : InvalidOperationException($"Job {jobKey}: the activation's lease has expired or been superseded; the stale complete, fail or throwError command was not sent.")
{
    public string JobKey { get; } = jobKey;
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

    /// <summary>
    /// The activation this command targets, captured when it is sent (also out of the
    /// activation's async context), so a server confirmation is recorded on that same activation.
    /// </summary>
    public JobCommandLedger? Target { get; set; }

    /// <summary>
    /// Whether <see cref="Target"/> was resolved by the first send. Retries keep that result,
    /// including a <c>null</c> target, so an activation registered between attempts is never adopted.
    /// </summary>
    public bool TargetResolved { get; set; }

    /// <summary>The live-activation registry of the client sending the command.</summary>
    public ConcurrentDictionary<string, JobCommandLedger>? Registry { get; set; }

    /// <summary>
    /// When set, this attempt must not be sent at or after this time (epoch ms): a retry of an
    /// unfenced fail/throwError is bound by <c>deadline - margin</c>, since after the deadline
    /// another worker may hold the job. Checked immediately before the request is sent and again
    /// after authentication.
    /// </summary>
    public long? SendCutoffMs { get; set; }

    /// <summary>
    /// Recomputes the send cutoff at each check, so a deadline that changes while the attempt
    /// is pending (e.g. a timeout update that shortens it during authentication) is honoured.
    /// Takes precedence over <see cref="SendCutoffMs"/>.
    /// </summary>
    public Func<long?>? SendCutoffProvider { get; set; }

    /// <exception cref="JobCommandCutoffException">The send cutoff has passed.</exception>
    public void EnsureBeforeCutoff(long nowMs)
    {
        var current = SendCutoffProvider is { } provider ? provider() : SendCutoffMs;
        if (current is { } cutoff && nowMs >= cutoff)
            throw new JobCommandCutoffException();
    }

    public static bool HasLeaseToken(object? body) => body switch
    {
        JobCompletionRequest c => c.JobLeaseToken is not null,
        JobFailRequest f => f.JobLeaseToken is not null,
        JobErrorRequest e => e.JobLeaseToken is not null,
        _ => false,
    };

    /// <summary>The job lease token a job command carries, if any.</summary>
    public static string? LeaseToken(object? body) => body switch
    {
        JobCompletionRequest c => c.JobLeaseToken?.Value,
        JobFailRequest f => f.JobLeaseToken?.Value,
        JobErrorRequest e => e.JobLeaseToken?.Value,
        _ => null,
    };

    /// <summary>Extracts the job key from <c>/jobs/{key}/...</c>.</summary>
    public static string? KeyFromPath(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? Uri.UnescapeDataString(parts[1]) : null;
    }
}

/// <summary>
/// Inputs to the job-command retry rule (#584), which <see cref="Kernel.Step"/> decides: retry
/// depends on whether the command is fenced by a job lease token.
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

    /// <summary>The kernel's command for a job-command operation id.</summary>
    public static RetryCommand KernelCommand(string operationId) => operationId switch
    {
        "completeJob" => RetryCommand.Complete,
        "failJob" => RetryCommand.Fail,
        "throwJobError" => RetryCommand.ThrowError,
        _ => throw new ArgumentOutOfRangeException(nameof(operationId), operationId, "not a job command"),
    };

    /// <summary>
    /// The kernel's <c>withinCutoff</c>: whether a retry starting <paramref name="delayMs"/> from
    /// <paramref name="nowMs"/> lands before <c>deadline - margin</c>. Only true under
    /// <see cref="UnfencedJobCommandRetry.WithinLease"/> with a known deadline; the default
    /// <see cref="UnfencedJobCommandRetry.Off"/> never retries an unfenced unknown outcome.
    /// </summary>
    public static bool WithinCutoff(JobCommandScope? scope, long nowMs, long delayMs, long? deadlineMs = null)
    {
        if (scope is not { Settings.Unfenced: UnfencedJobCommandRetry.WithinLease })
            return false;
        var cutoff = (deadlineMs ?? scope.DeadlineMs) - scope.Settings.LeaseMarginMs;
        return nowMs + delayMs < cutoff;
    }

    /// <summary>
    /// The time (epoch ms) at or after which a retry of this command must not be sent, or
    /// <c>null</c> when no lease cutoff applies (complete, fenced commands, or no known deadline).
    /// Unlike <see cref="WithinCutoff"/> it binds every retry, also one after a not-applied
    /// response (429/503): an unfenced command sent after the deadline could hit another
    /// worker's activation. <paramref name="deadlineMs"/>, when known, is the job's current
    /// deadline (see <see cref="CurrentDeadline"/>) and replaces the activation deadline.
    /// </summary>
    public static long? SendCutoff(string operationId, bool fenced, JobCommandScope? scope, long? deadlineMs = null) =>
        operationId == "completeJob" || fenced || scope is null
            ? null
            : (deadlineMs ?? scope.DeadlineMs) - scope.Settings.LeaseMarginMs;

    /// <summary>
    /// The scope to apply to a job command: the given scope, else one built from the client's
    /// activation ledger for the job (its retry settings and current deadline), else <c>null</c>.
    /// </summary>
    public static JobCommandScope? EffectiveScope(JobCommandScope? scope, string? jobKey,
        ConcurrentDictionary<string, JobCommandLedger>? registry) =>
        scope ?? (JobCommandLedger.AmbientFor(jobKey, registry) is { RetrySettings: { } settings, DeadlineMs: { } deadline }
            ? new JobCommandScope { DeadlineMs = deadline, Settings = settings }
            : null);

    /// <summary>
    /// The job's current deadline: the client's live activation ledger for the job, which a
    /// successful timeout extension (or shortening) updates, else the scope's activation deadline.
    /// </summary>
    public static long? CurrentDeadline(string? jobKey, ConcurrentDictionary<string, JobCommandLedger>? registry) =>
        JobCommandLedger.AmbientFor(jobKey, registry)?.DeadlineMs;
}

/// <summary>
/// Thrown before the send when a retry of an unfenced job command reaches the network only at or
/// after its lease cutoff; the client abandons the retry unsent and reports the previous error.
/// </summary>
internal sealed class JobCommandCutoffException()
    : Exception("job command retry reached its lease cutoff before it was sent");

/// <summary>
/// Tags an exception thrown by a job command with the client instance and job key it targeted, so
/// the worker can tell a failed job command for the current job (never turned into failJob, #584)
/// from a handler error. The client is part of the tag: the same job key on another cluster is
/// another job.
/// </summary>
internal static class JobCommandFailure
{
    private const string DataKey = "Camunda.JobCommandFailure.JobKey";

    private static string Tag(string clientId, string jobKey) => clientId + "/" + jobKey;

    public static void Mark(Exception ex, string clientId, string? jobKey)
    {
        if (jobKey is null)
            return;
        try
        {
            ex.Data[DataKey] = Tag(clientId, jobKey);
        }
        catch (ArgumentException)
        {
            // Read-only or non-serializable Data dictionary: leave the exception untagged.
        }
        catch (NotSupportedException)
        {
        }
    }

    /// <summary>Whether <paramref name="ex"/> (or any inner exception) is a failed job command for <paramref name="jobKey"/> sent through the client <paramref name="clientId"/>.</summary>
    public static bool Targets(Exception? ex, string clientId, string jobKey)
    {
        var tag = Tag(clientId, jobKey);
        for (var depth = 0; ex is not null && depth < 16; depth++)
        {
            if (ex.Data[DataKey] is string key && key == tag)
                return true;
            if (ex is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions)
                {
                    if (Targets(inner, clientId, jobKey))
                        return true;
                }
                return false;
            }
            ex = ex.InnerException;
        }
        return false;
    }
}
