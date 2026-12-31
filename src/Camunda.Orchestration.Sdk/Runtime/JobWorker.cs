using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Camunda.Orchestration.Sdk.Contract;
using Microsoft.Extensions.Logging;

namespace Camunda.Orchestration.Sdk;

/// <summary>
/// Delegate for job handler functions. Return the output variables to complete the
/// job with, or <c>null</c> to complete with no output variables.
/// Return a <see cref="JobCompletionRequest"/> to send a structured completion
/// (e.g. with job corrections or a task denial).
///
/// <para>To signal a BPMN error, throw <see cref="BpmnErrorException"/>.</para>
/// <para>To explicitly fail a job with custom retries, throw <see cref="JobFailureException"/>.</para>
/// <para>Any other unhandled exception auto-fails the job with <c>retries - 1</c>.</para>
/// </summary>
public delegate Task<object?> JobHandler(ActivatedJob job, CancellationToken ct);

/// <summary>
/// Configuration for a <see cref="JobWorker"/>.
/// </summary>
public sealed class JobWorkerConfig
{
    /// <summary>
    /// The BPMN job type to subscribe to (e.g. <c>"payment-service"</c>).
    /// </summary>
    public required string JobType { get; init; }

    /// <summary>
    /// How long (in ms) the job is reserved for this worker before the broker
    /// makes it available to other workers.
    /// Falls back to <c>CAMUNDA_WORKER_TIMEOUT</c> environment variable.
    /// </summary>
    public long? JobTimeoutMs { get; init; }

    /// <summary>
    /// Maximum number of jobs that may be in-flight (activated and being handled)
    /// concurrently by this worker. Controls how many jobs are requested per poll
    /// and how many handler tasks run in parallel.
    ///
    /// <para>
    /// For I/O-bound handlers (HTTP calls, database queries), higher values (32–128)
    /// improve throughput because async handlers release threads during awaits.
    /// </para>
    /// <para>
    /// For CPU-bound handlers, set to <see cref="Environment.ProcessorCount"/> or lower
    /// to avoid over-subscribing the thread pool.
    /// </para>
    /// <para>Set to <c>1</c> for sequential (single-job-at-a-time) processing.</para>
    /// <para>Falls back to <c>CAMUNDA_WORKER_MAX_CONCURRENT_JOBS</c> environment variable, then <c>10</c>.</para>
    /// </summary>
    public int? MaxConcurrentJobs { get; init; }

    /// <summary>
    /// Delay (in ms) between poll cycles when no jobs are available or when at capacity.
    /// Default: 500 ms.
    /// </summary>
    public int PollIntervalMs { get; init; } = 500;

    /// <summary>
    /// Long-poll timeout (in ms) sent to the broker. The broker holds the activation
    /// request open until jobs are available or this timeout elapses.
    /// <c>null</c> or <c>0</c> = broker default; negative = long polling disabled.
    /// </summary>
    public long? PollTimeoutMs { get; init; }

    /// <summary>
    /// Variable names to fetch from the process instance scope. <c>null</c> = fetch all.
    /// </summary>
    public List<string>? FetchVariables { get; init; }

    /// <summary>
    /// Worker name sent to the broker for logging and diagnostics.
    /// Auto-generated if not set.
    /// </summary>
    public string? WorkerName { get; init; }

    /// <summary>
    /// Whether to start polling immediately on creation. Default: <c>true</c>.
    /// </summary>
    public bool AutoStart { get; init; } = true;

    /// <summary>
    /// Maximum random delay (in seconds) before the worker starts polling.
    /// When multiple application instances restart simultaneously, this spreads out
    /// initial activation requests to avoid saturating the server.
    /// <c>0</c> (the default) means no delay.
    /// </summary>
    public double StartupJitterMaxSeconds { get; init; }

    /// <summary>
    /// Restrict job activation to the given tenant IDs (multi-tenant setups).
    /// Cannot be combined with <see cref="TenantId"/> — setting both is
    /// rejected with <see cref="ArgumentException"/>.
    ///
    /// <para>If neither <see cref="TenantIds"/> nor <see cref="TenantId"/> is set
    /// (or <see cref="TenantIds"/> is empty), the activation request falls back to
    /// <c>CamundaConfig.TenantIds</c> (from the <c>CAMUNDA_TENANT_IDS</c> environment
    /// variable, comma-separated), then to <c>[CamundaConfig.DefaultTenantId]</c>
    /// (which itself defaults to <c>"&lt;default&gt;"</c> and can be overridden via the
    /// <c>CAMUNDA_DEFAULT_TENANT_ID</c> environment variable).</para>
    /// </summary>
    public IReadOnlyList<string>? TenantIds { get; init; }

    /// <summary>
    /// Convenience for the common single-tenant case. Equivalent to setting
    /// <see cref="TenantIds"/> to <c>[TenantId]</c>. Cannot be combined with
    /// <see cref="TenantIds"/>.
    /// </summary>
    public string? TenantId { get; init; }

    /// <summary>
    /// Tenant filtering strategy for job activation.
    ///
    /// <para><see cref="TenantFilterEnum.PROVIDED"/> (the server default when this is
    /// <c>null</c>) activates jobs for the tenants named in <see cref="TenantIds"/> /
    /// <see cref="TenantId"/>, falling back to the default tenant.</para>
    ///
    /// <para><see cref="TenantFilterEnum.ASSIGNED"/> activates jobs for whichever tenants
    /// are currently assigned to the authenticated client, re-evaluated by the server on
    /// every activation request — so tenant assignment changes take effect without
    /// restarting the worker. No tenant IDs are sent, and
    /// <see cref="TenantIds"/> / <see cref="TenantId"/> must not be set (the server would
    /// silently ignore them). Requires multi-tenancy to be enabled on the cluster;
    /// otherwise the server rejects the activation request with HTTP 400.</para>
    ///
    /// <para>Requires Camunda 8.9 or later.</para>
    /// </summary>
    public TenantFilterEnum? TenantFilter { get; init; }

    /// <summary>
    /// Activate jobs with a lease. Each job then carries a lease token that the worker sends
    /// back on complete, fail, and throw-error, so the engine can fence the command against a
    /// superseded activation (for example after the job timed out and another worker picked
    /// it up). Off by default, matching the engine.
    ///
    /// <para>Requires a server that returns lease tokens: rather than degrade to unfenced
    /// commands, a worker that asked for a lease and is handed a job whose token is missing or
    /// invalid stops with <see cref="LeaseNotHonoredException"/>, surfaced through
    /// <see cref="CamundaClient.RunWorkersAsync"/>.</para>
    /// </summary>
    public bool WithLease { get; init; }

    /// <summary>
    /// Per-worker override of the job-command retry rule for <c>failJob</c>/<c>throwError</c>
    /// sent without a lease token after an unknown outcome. Each property that is set overrides
    /// the client value (<c>CamundaConfig.JobCommandRetry</c>, from explicit config, then
    /// <c>CAMUNDA_JOB_COMMAND_RETRY_UNFENCED</c> / <c>CAMUNDA_JOB_COMMAND_RETRY_LEASE_MARGIN_MS</c>,
    /// then the default <see cref="UnfencedJobCommandRetry.Off"/> / 2000 ms).
    /// </summary>
    public JobCommandRetryOptions? JobCommandRetry { get; init; }
}

/// <summary>
/// An activated job received from the Camunda broker, with typed variable access.
/// This is what job handler functions receive.
/// </summary>
public sealed class ActivatedJob
{
    private readonly ActivatedJobResult _raw;

    internal ActivatedJob(ActivatedJobResult raw, TimeProvider timeProvider)
    {
        _raw = raw;
        Clock = timeProvider;
    }

    /// <summary>
    /// The activating worker's effective job-command retry settings, so handler-issued commands
    /// through the <see cref="ActivatedJob"/> client overloads honour the worker's overrides.
    /// </summary>
    internal JobCommandRetrySettings? CommandRetrySettings { get; init; }

    /// <summary>The activation's lease ledger, registered by the worker when it scheduled the job (#606).</summary>
    internal JobCommandLedger? Ledger { get; set; }

    /// <summary>
    /// The clock the worker's own cadence runs on. Handlers should read time and wait
    /// through this rather than <c>DateTimeOffset.UtcNow</c> or <c>Task.Delay(ms, ct)</c>,
    /// so that in-handler timing is virtual whenever the client's clock is.
    ///
    /// <code>
    /// var startedAt = job.Clock.GetUtcNow();
    /// await Task.Delay(TimeSpan.FromMilliseconds(200), job.Clock, ct);
    /// </code>
    ///
    /// <para>This is for short in-handler coordination — poll again shortly, back off
    /// before a retry, debounce. It is not for business waits: "wait three days, then
    /// escalate" belongs in the BPMN model as a timer event, which is durable, owned by
    /// the engine, and survives worker restarts.</para>
    /// </summary>
    public TimeProvider Clock { get; }

    /// <summary>The job type (matches the BPMN task definition type).</summary>
    public string Type => _raw.Type;

    /// <summary>The BPMN process ID of the job's process definition.</summary>
    public ProcessDefinitionId ProcessDefinitionId => _raw.ProcessDefinitionId;

    /// <summary>The version of the job's process definition.</summary>
    public int ProcessDefinitionVersion => _raw.ProcessDefinitionVersion;

    /// <summary>The associated task element ID.</summary>
    public ElementId ElementId => _raw.ElementId;

    /// <summary>Raw custom headers (typically a <see cref="JsonElement"/> at runtime).
    ///
    /// <para><b>Untrusted input.</b> Custom headers are defined in the process model, not written by
    /// process starters, service tasks or forms, so they are controlled by whoever can deploy or
    /// change the model — a narrower group than the one that controls <see cref="Variables"/>, but
    /// still not your handler's own code. See <see cref="Variables"/> for the rest of the trust
    /// model.</para>
    /// </summary>
    public object CustomHeaders => _raw.CustomHeaders;

    /// <summary>The name of the worker that activated this job.</summary>
    public string Worker => _raw.Worker;

    /// <summary>Retries remaining for this job.</summary>
    public int Retries => _raw.Retries;

    /// <summary>UNIX epoch timestamp (ms) when the job lock expires.</summary>
    public long Deadline => _raw.Deadline;

    /// <summary>Raw variables (typically a <see cref="JsonElement"/> at runtime).
    ///
    /// <para><b>Untrusted input.</b> The content is whatever was written into the process
    /// instance — by whoever started it, by an earlier service task, or by a form submission — so
    /// treat it as you would an HTTP request body, not as configuration.</para>
    ///
    /// <para>What the SDK guarantees: deserialization happens only when you ask for a type, and
    /// only into the type you name (<see cref="GetVariables{T}"/>). There is no unrestricted
    /// type-name resolution — the payload cannot name a type for the SDK to load — though
    /// <c>System.Text.Json</c> will dispatch to polymorphic subtypes that your own target type
    /// declares. Depth is bounded by the <c>System.Text.Json</c> default <c>MaxDepth</c> of 64,
    /// applied to the activation response as a whole (the envelope around the job takes the first
    /// levels of that budget), so a deeply nested payload fails with a <c>JsonException</c> during
    /// activation rather than recursing without bound. The SDK does not log variable payloads —
    /// with indirect routes: an exception that escapes the handler, other than the SDK's own
    /// <c>JobFailureException</c> and <c>BpmnErrorException</c>, is logged with its message and
    /// stack and its message is sent to the broker as the job's failure message. That includes a
    /// <c>JsonException</c> thrown by <see cref="GetVariables{T}"/>, which you call from the
    /// handler and whose message and path can name payload properties. The two control exceptions
    /// are not logged, but their messages are still sent to the broker (as the failure message or
    /// the BPMN error message), and a handler cancelled by worker shutdown is not reported to the
    /// broker (only a debug line naming the job key is logged). A failure while the activation
    /// response itself is parsed happens before a handler exists: the poll loop logs it, but there
    /// is no job to fail, so nothing is sent to the broker. A single job that cannot be converted
    /// afterwards is logged at warning level with its exception and skipped, also without a
    /// report to the broker. The exception to the poll-loop log is a parse failure on a requested
    /// lease token: it is replaced by a <see cref="LeaseNotHonoredException"/> (naming a
    /// placeholder job key and the <c>withLease</c> flag, not payload content; the original parse
    /// exception is not kept) that faults the poll task, so it reaches the caller through
    /// <see cref="JobWorker.Completion"/> instead. Nothing redacts exception contents.</para>
    ///
    /// <para>What the SDK does not do: there is no size cap on a payload, no schema validation,
    /// and no sanitisation. Conversion to a target type is <c>System.Text.Json</c> behaviour: by
    /// default, for an ordinary DTO, properties that do not match are ignored and missing ones keep
    /// their initializer or default, while <c>required</c> or <c>[JsonRequired]</c> members make
    /// an absent property throw and custom options can reject unmatched properties. Validate what
    /// you depend on, and escape anything you pass onward to a shell, a query, a path or a
    /// page.</para>
    /// </summary>
    public object Variables => _raw.Variables;

    /// <summary>The tenant that owns this job.</summary>
    public TenantId TenantId => _raw.TenantId;

    /// <summary>Unique identifier for this job.</summary>
    public JobKey JobKey => _raw.JobKey;

    /// <summary>
    /// The lease token for this job, or <c>null</c> if it was not activated with a lease.
    /// Present exactly when the worker set <see cref="JobWorkerConfig.WithLease"/>; the worker
    /// threads it back onto the fenced commands automatically.
    /// </summary>
    public JobLeaseToken? JobLeaseToken => _raw.JobLeaseToken;

    /// <summary>The process instance this job belongs to.</summary>
    public ProcessInstanceKey ProcessInstanceKey => _raw.ProcessInstanceKey;

    /// <summary>The process definition key.</summary>
    public ProcessDefinitionKey ProcessDefinitionKey => _raw.ProcessDefinitionKey;

    /// <summary>The element instance key.</summary>
    public ElementInstanceKey ElementInstanceKey => _raw.ElementInstanceKey;

    /// <summary>The job kind, or <c>null</c> when the server did not send it (an older server).</summary>
    public JobKindEnum? Kind => _raw.Kind;

    /// <summary>The listener event type, or <c>null</c> when the server did not send it (an older server).</summary>
    public JobListenerEventTypeEnum? ListenerEventType => _raw.ListenerEventType;

    /// <summary>User task properties (if this is a user task job).</summary>
    public UserTaskProperties? UserTask => _raw.UserTask;

    /// <summary>Tags associated with this job.</summary>
    public List<Tag>? Tags => _raw.Tags;

    /// <summary>
    /// Deserialize the job's <c>variables</c> payload into a strongly-typed DTO.
    ///
    /// <para>The payload is untrusted input — see <see cref="Variables"/>. Deserializing into
    /// <typeparamref name="T"/> is a shape conversion, not validation: with the default options,
    /// unmatched properties are ignored and absent ones keep their initializer or default, unless
    /// <typeparamref name="T"/> marks them <c>required</c> or you pass options that reject
    /// unmatched members. A payload that does not fit throws a <c>JsonException</c> whose message
    /// can name payload properties; see <see cref="Variables"/> for where exception messages
    /// end up. <paramref name="options"/>
    /// can only tighten the depth bound on this element: it was parsed off the activation
    /// response under the <c>System.Text.Json</c> default <c>MaxDepth</c> of 64 already, so a
    /// larger value here cannot admit a payload that activation rejected.</para>
    /// </summary>
    /// <typeparam name="T">The target DTO type.</typeparam>
    /// <param name="options">Optional JSON serializer options. Uses camelCase by default.</param>
    public T? GetVariables<T>(JsonSerializerOptions? options = null)
        => _raw.Variables.DeserializeAs<T>(options);

    /// <summary>
    /// Deserialize the job's <c>customHeaders</c> payload into a strongly-typed DTO.
    ///
    /// <para>The payload is untrusted input — see <see cref="CustomHeaders"/>.</para>
    /// </summary>
    /// <typeparam name="T">The target DTO type.</typeparam>
    /// <param name="options">Optional JSON serializer options. Uses camelCase by default.</param>
    public T? GetCustomHeaders<T>(JsonSerializerOptions? options = null)
        => _raw.CustomHeaders.DeserializeAs<T>(options);
}

/// <summary>
/// A long-running worker that polls the Camunda broker for jobs of a specific type,
/// dispatches them to a handler, and auto-completes or auto-fails based on the outcome.
///
/// <para><b>Concurrency model:</b> jobs are dispatched as concurrent <see cref="Task"/>s
/// on the .NET thread pool. <see cref="JobWorkerConfig.MaxConcurrentJobs"/> controls how
/// many jobs may be in-flight simultaneously. For async handlers (the typical case), the
/// thread pool thread is released during <c>await</c> points, so many jobs can be handled
/// by a small number of OS threads. For CPU-bound handlers, set <c>MaxConcurrentJobs</c>
/// to <see cref="Environment.ProcessorCount"/> to match available cores.</para>
/// </summary>
public sealed class JobWorker : IAsyncDisposable, IDisposable
{
    private static int _counter;

    private readonly CamundaClient _client;
    private readonly JobWorkerConfig _config;
    private readonly JobHandler _handler;
    private readonly string _name;
    private readonly ILogger _logger;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly long _jobTimeoutMs;
    private readonly int _maxConcurrentJobs;
    private readonly List<TenantId>? _resolvedTenantIds;
    private readonly TimeProvider _timeProvider;
    private readonly IRandomSource _randomSource;
    // Activation poll pacing is the contract kernel's poll machine (activate.error-backoff),
    // stepped only by the poll loop. Auth pacing is the client's shared auth machine.
    private PollState _poll;
    private readonly JobCommandRetrySettings _jobCommandRetry;

    private CancellationTokenSource? _cts;
    private Task? _pollTask;

    // Activation slots and the activation AIMD limit are the contract kernel's machines; every
    // read and step happens under _slotLock. The poller sleeps on _wake between polls, and a
    // release that takes the worker from full to not full (the kernel's wake bit) ends the sleep.
    private readonly object _slotLock = new();
    private WorkerSlotState _slots;
    private ActivationLimiter _activationLimit;
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _completedJobs;

    internal JobWorker(
        CamundaClient client,
        JobWorkerConfig config,
        JobHandler handler,
        ILoggerFactory loggerFactory,
        JsonSerializerOptions jsonOptions,
        TimeProvider timeProvider,
        IRandomSource randomSource)
    {
        _client = client;
        _config = config;
        _handler = handler;
        _jsonOptions = jsonOptions;
        _timeProvider = timeProvider;
        _randomSource = randomSource;
        _jobCommandRetry = JobCommandRetrySettings.Resolve(config.JobCommandRetry, client.Config.JobCommandRetry);

        if (config.JobTimeoutMs is null)
            throw new ArgumentException(
                "JobTimeoutMs is required: set it on JobWorkerConfig or via CAMUNDA_WORKER_TIMEOUT environment variable.",
                nameof(config));
        if (config.MaxConcurrentJobs is null)
            throw new ArgumentException(
                "MaxConcurrentJobs is required: set it on JobWorkerConfig, via CAMUNDA_WORKER_MAX_CONCURRENT_JOBS environment variable, or accept the default (10).",
                nameof(config));

        if (config.TenantIds is not null && !string.IsNullOrEmpty(config.TenantId))
            throw new ArgumentException(
                "JobWorkerConfig.TenantIds and JobWorkerConfig.TenantId are mutually exclusive — set one, not both.",
                nameof(config));

        if (config.TenantId is not null && string.IsNullOrWhiteSpace(config.TenantId))
            throw new ArgumentException(
                "JobWorkerConfig.TenantId must not be empty or whitespace — omit it (null) to use the default tenant.",
                nameof(config));

        // The server derives the tenant set from the authenticated principal under
        // ASSIGNED and ignores any tenant IDs in the body. Fail fast rather than let
        // an explicit tenant list be silently dropped. An empty TenantIds list counts
        // as unset here, consistently with ResolveTenantIds and the env-var fallback.
        if (config.TenantFilter is TenantFilterEnum.ASSIGNED
            && (config.TenantIds is { Count: > 0 } || config.TenantId is not null))
            throw new ArgumentException(
                "JobWorkerConfig.TenantFilter = ASSIGNED cannot be combined with TenantIds or TenantId — " +
                "the server activates jobs for the tenants assigned to the authenticated client and ignores provided tenant IDs.",
                nameof(config));

        _resolvedTenantIds = ResolveTenantIds(config);

        _jobTimeoutMs = config.JobTimeoutMs.Value;
        _maxConcurrentJobs = config.MaxConcurrentJobs.Value;
        _slots = WorkerSlotState.Make(_maxConcurrentJobs);
        _poll = PollState.Make(_config.PollIntervalMs);
        _activationLimit = ActivationLimiter.Make(
            _slots.Capacity,
            client.Config.Backpressure.ObserveOnly || !client.Config.Backpressure.Enabled);
        _name = config.WorkerName ?? $"worker-{config.JobType}-{Interlocked.Increment(ref _counter)}";
        _logger = loggerFactory.CreateLogger($"Camunda.Orchestration.Sdk.JobWorker.{_name}");

        if (config.AutoStart)
            Start();
    }

    /// <summary>Number of jobs currently being processed.</summary>
    public int ActiveJobs
    {
        get
        {
            lock (_slotLock)
                return _slots.InFlight;
        }
    }

    /// <summary>
    /// Jobs whose job command (complete, fail or throwError) the server confirmed: the contract
    /// kernel's <c>Count_Completed</c> output. A handler return alone never counts.
    /// </summary>
    internal int CompletedJobs => Volatile.Read(ref _completedJobs);

    private void MarkStopped()
    {
        lock (_slotLock)
            _slots.MarkStopped();
    }

    /// <summary>
    /// One job's settle machine (the contract kernel's <see cref="CommandSettle"/>). The worker
    /// frees the job's slot, and counts it as completed, only on the kernel's outputs; a final
    /// phase is absorbing, so the slot is freed exactly once.
    /// </summary>
    private sealed class JobSettlement
    {
        public CommandSettle Command = CommandSettle.Make(SettleTransport.Rest);
    }

    private void SettleStep(JobSettlement settlement, SettleEvent ev)
    {
        var output = settlement.Command.Step(ev);
        if (output.CountCompleted)
            Interlocked.Increment(ref _completedJobs);
        if (output.ReleaseSlot)
            ReleaseSlot();
    }

    /// <summary>
    /// Sends one job command through the settle machine: Send, then the event its outcome maps
    /// to. The exception is rethrown for the caller's logging. A command that was not applied
    /// returns to Pending; the job's final settle (<see cref="FinishSettlement"/>) abandons it.
    /// </summary>
    private async Task SendJobCommandAsync(JobSettlement settlement, JobCommandLedger ledger, Func<Task> send)
    {
        if (!settlement.Command.MaySend)
            return;
        SettleStep(settlement, SettleEvent.Send);
        try
        {
            await send().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SettleStep(settlement, SettleOutcome(ex));
            throw;
        }
        // A retry the kernel called done is not necessarily a confirmation (e.g. 429 then 404:
        // the job is gone; or a fenced 409: superseded). Only a confirmed command counts.
        SettleStep(settlement, ledger.CommandConfirmed ? SettleEvent.AckOk : SettleEvent.AckRejected);
    }

    private static SettleEvent SettleOutcome(Exception ex)
    {
        // Refused locally before sending (stale lease), or the server said it was not applied.
        if (ex is JobLeaseLostException || HttpRetryExecutor.IsNotApplied(ex))
            return SettleEvent.AckNotApplied;
        if (HttpRetryExecutor.IsOutcomeUnknown(ex))
            return SettleEvent.ErrorAfterSend;
        // Any other server answer (404, 409, 400, ...) is a rejection.
        if (ex is HttpSdkException { Status: > 0 } or HttpRequestException { StatusCode: not null })
            return SettleEvent.AckRejected;
        // A local failure building the request: nothing was sent.
        return SettleEvent.AckNotApplied;
    }

    /// <summary>
    /// Ends the job's settle: a command never sent (no command, the handler sent its own, or it
    /// was not applied) is abandoned; one still in flight has an unknown outcome. Both free the slot.
    /// </summary>
    private void FinishSettlement(JobSettlement settlement, JobCommandLedger ledger)
    {
        if (settlement.Command.IsFinal)
            return;
        // The handler sent the job command itself and the server confirmed it: settle it as
        // the activation's command, so it counts as completed.
        if (settlement.Command.Phase == SettlePhase.Pending && ledger.CommandConfirmed && settlement.Command.MaySend)
        {
            SettleStep(settlement, SettleEvent.Send);
            SettleStep(settlement, SettleEvent.AckOk);
            return;
        }
        SettleStep(settlement, settlement.Command.Phase == SettlePhase.Sent ? SettleEvent.ErrorAfterSend : SettleEvent.Abandon);
    }

    private void ReleaseSlot()
    {
        bool wake;
        lock (_slotLock)
        {
            // Wake the poller when the release frees the worker's capacity (the kernel's wake
            // bit), or when it reopens activation under a reduced AIMD limit.
            var wasBlocked = !_activationLimit.Admits(_slots.InFlight);
            wake = _slots.ReleaseSlots(1);
            wake |= wasBlocked && _activationLimit.Admits(_slots.InFlight);
        }
        if (wake)
            Interlocked.Exchange(ref _wake, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    /// <summary>
    /// Sleeps for the poll interval, or until a released slot wakes the poller. Capture
    /// <paramref name="wake"/> before reading the slots, so a release in between is not lost.
    /// </summary>
    private async Task WaitForPollAsync(Task wake, CancellationToken ct)
    {
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = Task.Delay(TimeSpan.FromMilliseconds(_config.PollIntervalMs), _timeProvider, delayCts.Token);
        await Task.WhenAny(wake, delay).ConfigureAwait(false);
        delayCts.Cancel();
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// The delay before the next activation after a failed one. The worker only classifies the
    /// failure; the kernel's poll machine (activate.error-backoff) gives the wait, and an auth
    /// rejection (401/403) is held for the rest of the client's shared auth window
    /// (activate.auth-backoff).
    /// </summary>
    private int ActivationErrorDelayMs(Exception ex)
    {
        var status = ActivationStatus(ex);
        // Backpressure (429, 503 RESOURCE_EXHAUSTED) is a transient error here: it extends the
        // error streak and backs off exponentially, like any other non-auth failure.
        var errorClass = PollState.Classify(status);
        var o = _poll.Step(PollEvent.ActivateError, errorClass: errorClass);
        var waitMs = Draw(o);
        if (errorClass == ActivateErrorClass.Auth || _client.AuthBackoff.IsRejected)
            waitMs = Math.Max(waitMs, _client.AuthBackoff.RemainingWaitMs());
        return waitMs;
    }

    /// <summary>A wait drawn uniformly from the poll machine's jitter range.</summary>
    private int Draw(PollOutput o) =>
        o.MaxMs <= o.MinMs ? o.MinMs : (int)Math.Round(o.MinMs + (o.MaxMs - o.MinMs) * _randomSource.NextDouble());

    /// <summary>The HTTP status of a failed activation; 0 for a transport or local failure.</summary>
    private static int ActivationStatus(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case CamundaSdkException { Status: { } s }:
                    return s;
                case HttpRequestException { StatusCode: { } code }:
                    return (int)code;
            }
        }
        return 0;
    }

    private void OnActivationBackpressure()
    {
        lock (_slotLock)
            _activationLimit.OnBackpressure();
    }

    private void OnActivationHealthy()
    {
        lock (_slotLock)
            _activationLimit.OnHealthy();
    }

    /// <summary>Whether the poll loop is currently running.</summary>
    public bool IsRunning => _pollTask is { IsCompleted: false };

    /// <summary>
    /// The poll loop task, or <c>null</c> before <see cref="Start"/> has run. Completes when
    /// the worker stops; faults with <see cref="LeaseNotHonoredException"/> if the server does
    /// not honor a requested lease. <see cref="CamundaClient.RunWorkersAsync"/> observes this
    /// so that terminal fault reaches the caller instead of being lost on a background task.
    /// </summary>
    public Task? Completion => _pollTask;

    /// <summary>The worker's name (auto-generated or from config).</summary>
    public string Name => _name;

    /// <summary>
    /// Start the polling loop. No-op if already running.
    /// </summary>
    public void Start()
    {
        if (_cts != null)
            return;
        _cts = new CancellationTokenSource();
        // Drawn synchronously so that sequentially started workers draw in a reproducible order.
        var startupJitterMs = _config.StartupJitterMaxSeconds > 0
            ? (int)(_randomSource.NextDouble() * _config.StartupJitterMaxSeconds * 1000)
            : 0;
        _pollTask = PollLoopAsync(startupJitterMs, _cts.Token);
    }

    /// <summary>
    /// Stop the polling loop and optionally wait for in-flight jobs to drain.
    /// </summary>
    /// <param name="gracePeriod">
    /// Maximum time to wait for active jobs to finish. <c>null</c> = don't wait.
    /// </param>
    /// <returns>A snapshot of remaining active jobs and whether the grace period was exceeded.</returns>
    public async Task<StopResult> StopAsync(TimeSpan? gracePeriod = null)
    {
        MarkStopped();
        _cts?.Cancel();

        if (_pollTask != null)
        {
            try
            { await _pollTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            // Terminal faults are surfaced through RunWorkersAsync, which observes Completion
            // directly; swallow them here so the stop path itself does not throw.
            catch (LeaseNotHonoredException) { }
            catch (TypeInitializationException) { }
        }

        if (gracePeriod.HasValue && ActiveJobs > 0)
        {
            // Deliberately real time, not the injected clock. This is a liveness bound on
            // shutdown, not cadence: if it ran on a pinned clock, disposing a worker while
            // a job was in flight would block forever waiting for a clock nobody is going
            // to advance. Monotonic rather than wall-clock, so a backward NTP or VM-resume
            // correction cannot extend the grace period either.
#pragma warning disable RS0030 // liveness bound: must fire regardless of the injected clock
            var drained = Stopwatch.StartNew();
            while (ActiveJobs > 0 && drained.Elapsed < gracePeriod.Value)
                await Task.Delay(50).ConfigureAwait(false);
#pragma warning restore RS0030
        }

        var remaining = ActiveJobs;
        return new StopResult(remaining, remaining > 0);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        _cts?.Dispose();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        MarkStopped();
        _cts?.Cancel();

        if (_pollTask != null)
        {
            try
            { _pollTask.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            catch (LeaseNotHonoredException) { }
            catch (TypeInitializationException) { }
            catch (AggregateException) { }
        }

        _cts?.Dispose();
    }

    private async Task PollLoopAsync(int jitterMs, CancellationToken ct)
    {
        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("JobWorker '{Name}' started for type '{JobType}'",
                _name, _config.JobType);

        if (_config.StartupJitterMaxSeconds > 0)
        {
            if (_logger.IsEnabled(LogLevel.Information))
                _logger.LogInformation(
                    "JobWorker '{Name}' delaying start by {JitterMs}ms (jitter)",
                    _name, jitterMs);
            await Task.Delay(TimeSpan.FromMilliseconds(jitterMs), _timeProvider, ct).ConfigureAwait(false);
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var wake = Volatile.Read(ref _wake).Task;
                int batch;
                lock (_slotLock)
                {
                    // Only activation is gated by the AIMD limit; the batch is the free slots,
                    // capped by the limit's headroom over the jobs already in flight.
                    batch = _activationLimit.Admits(_slots.InFlight)
                        ? _slots.RequestedBatchSize(_activationLimit.EffectiveLimit - _slots.InFlight)
                        : 0;
                }
                if (batch <= 0)
                {
                    await WaitForPollAsync(wake, ct).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    JobActivationResult response;
                    var authWaitMs = 0;
                    try
                    {
                        // activate.auth-backoff: while the client's credentials are rejected, its
                        // workers send at most one activation probe per window in total. The probe
                        // is claimed only once the backpressure permit is held and the token acquired, right before the
                        // send, so probes claimed while queued cannot be sent back-to-back later.
                        response = await _client.ActivateJobsSingleAttemptAsync(new JobActivationRequest
                        {
                            Type = _config.JobType,
                            Worker = _name,
                            Timeout = _jobTimeoutMs,
                            MaxJobsToActivate = batch,
                            FetchVariable = _config.FetchVariables,
                            RequestTimeout = _config.PollTimeoutMs ?? 0,
                            TenantIds = _resolvedTenantIds,
                            TenantFilter = _config.TenantFilter,
                            WithLease = _config.WithLease ? true : null,
                        }, ct: ct, admit: () => _client.AuthBackoff.TryProbe(out authWaitMs),
                            admitAvailable: () => _client.AuthBackoff.ProbeAvailable(out authWaitMs)).ConfigureAwait(false);
                    }
                    catch (CamundaClient.SendNotAdmittedException)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, authWaitMs)), _timeProvider, ct).ConfigureAwait(false);
                        continue;
                    }
                    catch (Exception ex) when (_config.WithLease && IsLeaseTokenValidationFailure(ex))
                    {
                        // A lease was requested and the server returned a malformed token (e.g. an
                        // empty string), which fails the strict JobLeaseToken deserialization deep
                        // in the client. Left as a generic poll error it would just be logged and
                        // retried; surface it as the same lease fault RequireLeasePresence raises
                        // for a missing token, so the worker stops rather than silently looping.
                        throw new LeaseNotHonoredException(UnknownJobKey, PresentWhen.LeaseRequestFlag());
                    }

                    OnActivationHealthy();
                    // activate.backoff-reset: any successful activation resets the error streak.
                    var okWait = Draw(_poll.Step(PollEvent.ActivateOk, nJobs: response?.Jobs?.Count ?? 0));

                    if (response?.Jobs == null || response.Jobs.Count == 0)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(okWait), _timeProvider, ct).ConfigureAwait(false);
                        continue;
                    }

                    foreach (var rawJob in response.Jobs)
                    {
                        var jobResult = DeserializeJob(rawJob);
                        if (jobResult == null)
                        {
                            _logger.LogWarning("JobWorker '{Name}': failed to deserialize activated job", _name);
                            continue;
                        }

                        var job = new ActivatedJob(jobResult, _timeProvider)
                        {
                            CommandRetrySettings = _jobCommandRetry,
                        };

                        // A lease requested but not returned leaves every fenced command going
                        // out unfenced. Reject the whole activation on the fault path rather than
                        // hand the handler an unfenced job.
                        PresentWhen.RequireLeasePresence(
                            _config.WithLease,
                            job.JobKey.Value,
                            job.JobLeaseToken?.Value);

                        int taken;
                        lock (_slotLock)
                            taken = _slots.ReserveSlots(1);
                        if (taken == 0)
                        {
                            // Stopped (or full) while the batch was in flight: leave the job to
                            // time out and be re-activated rather than run it past the slot limit.
                            if (_logger.IsEnabled(LogLevel.Debug))
                                _logger.LogDebug("JobWorker '{Name}': no free slot for job {JobKey}; leaving it to time out",
                                    _name, job.JobKey);
                            continue;
                        }

                        // Register the activation in activation order, before its handler is
                        // scheduled, so a delayed handler task of an older activation cannot
                        // supersede this one (#606).
                        job.Ledger = JobCommandLedger.Register(job.JobKey.Value, job.Deadline, _client.LiveActivations,
                            _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), job.JobLeaseToken?.Value, _jobCommandRetry);

                        // Fire-and-forget: concurrency is bounded by the reserved slot
                        _ = Task.Run(() => ExecuteJobAsync(job, ct), CancellationToken.None);
                    }

                    // Got jobs — poll again immediately
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (LeaseNotHonoredException)
                {
                    // Not a transient poll error: the server is answering a lease request with an
                    // unusable token, so retrying just loses every activated batch to its timeout.
                    // Fault the poll task so the caller sees it (see Completion).
                    throw;
                }
                catch (TypeInitializationException ex) when (ex.TypeName == typeof(PresentWhen).FullName)
                {
                    // The coupling table and the runtime disagree, which PresentWhen's static
                    // constructor rejects. The CLR delivers that as TypeInitializationException, so
                    // without this it would fall to the generic handler and be retried forever,
                    // hiding the very fail-fast it exists to provide.
                    throw;
                }
                catch (Exception ex) when (IsBackpressureRejection(ex))
                {
                    // The broker is shedding load (429, or 503/500 RESOURCE_EXHAUSTED).
                    // The client has already retried and fed the backpressure manager;
                    // log quietly rather than as an error (#479) and back off
                    // exponentially like any transient activation error. It also halves the activation limit.
                    OnActivationBackpressure();
                    if (_logger.IsEnabled(LogLevel.Debug))
                        _logger.LogDebug("JobWorker '{Name}': activation backpressured ({Message}); backing off",
                            _name, ex.Message);
                    await Task.Delay(TimeSpan.FromMilliseconds(ActivationErrorDelayMs(ex)), _timeProvider, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "JobWorker '{Name}': error during activation poll", _name);
                    await Task.Delay(TimeSpan.FromMilliseconds(ActivationErrorDelayMs(ex)), _timeProvider, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown
        }

        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("JobWorker '{Name}' stopped", _name);
    }

    private async Task ExecuteJobAsync(ActivatedJob job, CancellationToken ct)
    {
        // Tracks whether any complete/fail/throwError for this job was sent (by the worker or the
        // handler). Once one was, its outcome is succeeded or unknown: no follow-up command,
        // including after a cancellation (#584).
        var ledger = job.Ledger ??= JobCommandLedger.Register(job.JobKey.Value, job.Deadline, _client.LiveActivations,
            _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), job.JobLeaseToken?.Value, _jobCommandRetry);
        using var ledgerScope = JobCommandLedger.Enter(ledger, _client.LiveActivations);
        var settlement = new JobSettlement();
        try
        {
            var handled = await RunHandlerAsync(job, ct).ConfigureAwait(false);

            // The lease ended while the handler ran: nothing may settle this activation any more.
            if (ledger.IsLost(_timeProvider.GetUtcNow().ToUnixTimeMilliseconds()))
            {
                LogLeaseLost(job, handled.Error is null ? "completion" : "follow-up command");
                return;
            }

            // The kernel decides which command, if any, settles the job, and a fail's retries. A
            // command the handler already sent itself has succeeded or has an unknown outcome,
            // so it suppresses the worker's own (#584, #586).
            var decision = HandlerKernel.Decide(
                handled.Outcome, handled.Kind, ledger.CommandSent, job.Retries, handled.Fail?.Retries ?? -1);
            switch (decision.Command)
            {
                case HandlerCommand.Complete:
                    await SafeCompleteAsync(job, handled.Result, settlement, ledger, ct).ConfigureAwait(false);
                    break;
                case HandlerCommand.Throw:
                    await SafeThrowErrorAsync(job, handled.BpmnError!, settlement, ledger).ConfigureAwait(false);
                    break;
                case HandlerCommand.Fail:
                    if (handled.Outcome == HandlerOutcome.Raised)
                        _logger.LogError(handled.Error, "JobWorker '{Name}': handler failed for job {JobKey}", _name, job.JobKey);
                    var request = handled.Fail ?? new JobFailRequest { ErrorMessage = handled.Error!.Message };
                    request.Retries = decision.Retries;
                    await SafeFailAsync(job, request, settlement, ledger).ConfigureAwait(false);
                    break;
                default:
                    LogNothingSent(job, decision);
                    break;
            }
        }
        finally
        {
            FinishSettlement(settlement, ledger);
        }
    }

    /// <summary>How a handler ended, in the kernel's terms, with what the command it asks for carries.</summary>
    private readonly record struct HandledJob(
        HandlerOutcome Outcome,
        SettlementKind Kind = SettlementKind.Complete,
        object? Result = null,
        JobFailRequest? Fail = null,
        JobErrorRequest? BpmnError = null,
        Exception? Error = null);

    /// <summary>
    /// Runs the handler and classifies how it ended. <see cref="BpmnErrorException"/> and
    /// <see cref="JobFailureException"/> are how a handler asks for a throw or a fail, so they are
    /// settlements it returned, not raises.
    /// </summary>
    private async Task<HandledJob> RunHandlerAsync(ActivatedJob job, CancellationToken ct)
    {
        try
        {
            return new(HandlerOutcome.Returned, Result: await _handler(job, ct).ConfigureAwait(false));
        }
        catch (BpmnErrorException ex)
        {
            return new(HandlerOutcome.Returned, SettlementKind.Throw, BpmnError: ex.Request, Error: ex);
        }
        catch (JobFailureException ex)
        {
            return new(HandlerOutcome.Returned, SettlementKind.Fail, Fail: ex.Request, Error: ex);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            // The worker is stopping: leave the job to be re-activated after its timeout.
            return new(HandlerOutcome.Returned, SettlementKind.Leave, Error: ex);
        }
        catch (Exception ex) when (JobCommandFailure.Targets(ex, _client.InstanceId, job.JobKey.Value))
        {
            // The handler's own command for this job failed; the client already logged it (#584).
            return new(HandlerOutcome.CommandError, Error: ex);
        }
        catch (Exception ex)
        {
            return new(HandlerOutcome.Raised, Error: ex);
        }
    }

    private void LogNothingSent(ActivatedJob job, HandlerDecision decision)
    {
        if (!_logger.IsEnabled(LogLevel.Debug))
            return;
        switch (decision.Reason)
        {
            case HandlerReason.SkipLedger:
                _logger.LogDebug("JobWorker '{Name}': a command for job {JobKey} was already sent; skipping the worker's own {Command}",
                    _name, job.JobKey, decision.Suppressed);
                break;
            case HandlerReason.CommandError:
                _logger.LogDebug("JobWorker '{Name}': handler's job command for job {JobKey} failed; not following up with failJob",
                    _name, job.JobKey);
                break;
            default:
                LogShutdown(job);
                break;
        }
    }

    private void LogShutdown(ActivatedJob job)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("JobWorker '{Name}': job {JobKey} cancelled due to worker shutdown",
                _name, job.JobKey);
    }

    private async Task SafeCompleteAsync(ActivatedJob job, object? result, JobSettlement settlement, JobCommandLedger ledger, CancellationToken ct)
    {
        try
        {
            // If the handler returned a full JobCompletionRequest (e.g. with
            // corrections or a denial), forward it as-is. Otherwise treat the
            // return value as output variables.
            var completionRequest = result is JobCompletionRequest req
                ? req
                : new JobCompletionRequest { Variables = result };

            // A leased job's token must ride the fenced command. Copy first when the request
            // is the caller's object, so this job's token is never written into a request a
            // handler might reuse across jobs.
            if (job.JobLeaseToken is { } lease)
            {
                completionRequest = JobRequestCopy.Clone(completionRequest);
                completionRequest.JobLeaseToken = lease;
            }

            using (JobCommandScope.Enter(job.Deadline, _jobCommandRetry))
                await SendJobCommandAsync(settlement, ledger, () => _client.CompleteJobAsync(job.JobKey, completionRequest, ct: ct)).ConfigureAwait(false);

            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("JobWorker '{Name}': completed job {JobKey}", _name, job.JobKey);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            LogShutdown(job);
        }
        catch (Exception ex) when (TryLogUnappliedJobCommand(ex, job, "complete"))
        {
            // Outcome unknown or job not found: never follow up with failJob (#579).
        }
        catch (JobLeaseLostException)
        {
            // The lease expired or was superseded before completion: the stale complete was
            // refused locally so it cannot settle another worker's activation (#606).
            LogLeaseLost(job, "completion");
        }
        catch (Exception ex) when (HttpRetryExecutor.IsNotApplied(ex))
        {
            // The handler succeeded; only reporting it failed (retries exhausted on 429/503,
            // or a connection failure before sending). The client already logged the warning.
            // Never follow up with failJob: the job times out and is re-activated (#584).
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("JobWorker '{Name}': completion of job {JobKey} not applied; it will be re-activated after its timeout",
                    _name, job.JobKey);
        }
        catch (Exception ex)
        {
            // Permanent completion failure (e.g. HTTP 400, serialization error). This is an
            // error from the SDK's own job command, not from the handler, so it must never be
            // turned into failJob (#584): log it; the job times out and is re-activated.
            _logger.LogError(ex, "JobWorker '{Name}': failed to complete job {JobKey}; it will be re-activated after its timeout",
                _name, job.JobKey);
        }
    }

    private void LogLeaseLost(ActivatedJob job, string what)
    {
        if (_logger.IsEnabled(LogLevel.Warning))
            _logger.LogWarning("JobWorker '{Name}': lease of job {JobKey} expired or was superseded; {What} not sent",
                _name, job.JobKey, what);
    }

    // `request` is a worker-owned copy; the runtime only injects what it owns (the lease token).
    private async Task SafeFailAsync(ActivatedJob job, JobFailRequest request, JobSettlement settlement, JobCommandLedger ledger)
    {
        try
        {
            using var scope = JobCommandScope.Enter(job.Deadline, _jobCommandRetry);
            request.JobLeaseToken = job.JobLeaseToken;
            await SendJobCommandAsync(settlement, ledger, () => _client.FailJobAsync(job.JobKey, request, ct: CancellationToken.None)).ConfigureAwait(false);
        }
        catch (Exception ex) when (TryLogUnappliedJobCommand(ex, job, "fail"))
        {
        }
        catch (JobLeaseLostException)
        {
            // The lease expired or was superseded: the stale command was refused locally so it
            // cannot settle another worker's activation (#606). Intended outcome, not an error.
            if (_logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning("JobWorker '{Name}': lease of job {JobKey} expired or was superseded; failure not sent",
                    _name, job.JobKey);
        }
        catch (Exception ex) when (HttpRetryExecutor.IsNotApplied(ex))
        {
            // Retries exhausted; the client already logged the warning.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "JobWorker '{Name}': failed to report job failure for {JobKey}",
                _name, job.JobKey);
        }
    }

    // `request` is a worker-owned copy; the runtime only injects what it owns (the lease token).
    private async Task SafeThrowErrorAsync(ActivatedJob job, JobErrorRequest request, JobSettlement settlement, JobCommandLedger ledger)
    {
        try
        {
            using var scope = JobCommandScope.Enter(job.Deadline, _jobCommandRetry);
            request.JobLeaseToken = job.JobLeaseToken;
            await SendJobCommandAsync(settlement, ledger, () => _client.ThrowJobErrorAsync(job.JobKey, request, ct: CancellationToken.None)).ConfigureAwait(false);
        }
        catch (Exception ex) when (TryLogUnappliedJobCommand(ex, job, "throwError"))
        {
        }
        catch (JobLeaseLostException)
        {
            // The lease expired or was superseded: the stale command was refused locally so it
            // cannot settle another worker's activation (#606). Intended outcome, not an error.
            if (_logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning("JobWorker '{Name}': lease of job {JobKey} expired or was superseded; BPMN error not sent",
                    _name, job.JobKey);
        }
        catch (Exception ex) when (HttpRetryExecutor.IsNotApplied(ex))
        {
            // Retries exhausted; the client already logged the warning.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "JobWorker '{Name}': failed to throw BPMN error for {JobKey}",
                _name, job.JobKey);
        }
    }

    /// <summary>
    /// Handles the two job-command failures that must not trigger a follow-up command (#579, #584):
    /// 404/409 (job already completed, failed, timed out or taken over) and an unknown outcome (500/502/504,
    /// client timeout, connection lost after sending). The client already logged the warning; this
    /// logs at Debug and returns true; returns false for any other failure.
    /// </summary>
    private bool TryLogUnappliedJobCommand(Exception ex, ActivatedJob job, string command)
    {
        if (ex is HttpSdkException { Status: 404 or 409 }
            or HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Conflict })
        {
            // The client logged the single warning for this rejection (#584).
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug(
                    "JobWorker '{Name}': {Command} for job {JobKey}: job not found or not in an activatable state (already completed, failed, timed out or taken over)",
                    _name, command, job.JobKey);
            return true;
        }

        if (HttpRetryExecutor.IsOutcomeUnknown(ex))
        {
            // The client logged the single "outcome unknown after N attempts" warning (#584).
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug(
                    "JobWorker '{Name}': {Command} for job {JobKey}: outcome unknown ({Reason}); the job may have completed, otherwise it will time out and be re-activated",
                    _name, command, job.JobKey, ex is HttpSdkException s ? $"HTTP {s.Status}" : ex.GetType().Name);
            return true;
        }

        return false;
    }

    private static List<TenantId>? ResolveTenantIds(JobWorkerConfig config)
    {
        if (config.TenantIds is { Count: > 0 } list)
        {
            var resolved = new List<TenantId>(list.Count);
            foreach (var id in list)
                resolved.Add(global::Camunda.Orchestration.Sdk.TenantId.AssumeExists(id));
            return resolved;
        }

        if (config.TenantId is not null)
            return new List<TenantId> { global::Camunda.Orchestration.Sdk.TenantId.AssumeExists(config.TenantId) };

        // Leave null so the generated ActivateJobsAsync injects [DefaultTenantId]
        // via ITenantIdsSettable.SetDefaultTenantIds — except under a non-PROVIDED
        // tenant filter, where SetDefaultTenantIds stands down and the request goes
        // out with no tenantIds at all.
        return null;
    }

    private ActivatedJobResult? DeserializeJob(object rawJob)
    {
        try
        {
            if (rawJob is JsonElement je)
                return je.Deserialize<ActivatedJobResult>(_jsonOptions);

            if (rawJob is ActivatedJobResult already)
                return already;

            // Fallback: re-serialize and deserialize
            var json = JsonSerializer.Serialize(rawJob, _jsonOptions);
            return JsonSerializer.Deserialize<ActivatedJobResult>(json, _jsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "JobWorker '{Name}': could not deserialize job object", _name);
            return null;
        }
    }

    // The job key is unavailable when the whole activation batch fails to deserialize, so a
    // lease fault raised from that failure carries this placeholder rather than a real key.
    private const string UnknownJobKey = "<unknown>";

    // The wire name of ActivatedJobResult.jobLeaseToken, used to attribute a JSON deserialization
    // failure (via JsonException.Path) to the lease token.
    private const string JobLeaseTokenJsonName = "jobLeaseToken";

    /// <summary>
    /// An activation failure counts as backpressure only when the server explicitly shed
    /// load: <see cref="HttpSdkException.IsBackpressure"/> (429, or 503/500
    /// RESOURCE_EXHAUSTED), or an explicit 429. An ordinary 503/500 outage is retried
    /// but is not load shedding, so it stays on the generic error path. Transport-level
    /// failures carry no parsed body, so they fall back to a status-only 429/503 match.
    /// </summary>
    private static bool IsBackpressureRejection(Exception ex) => ex switch
    {
        HttpSdkException sdkEx => sdkEx.IsBackpressure || sdkEx.Status == 429,
        HttpRequestException httpEx => httpEx.StatusCode
            is System.Net.HttpStatusCode.TooManyRequests
            or System.Net.HttpStatusCode.ServiceUnavailable,
        _ => false,
    };

    private static bool IsLeaseTokenValidationFailure(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            // Empty/too-short/pattern violation: JobLeaseToken.AssumeExists throws an
            // ArgumentException naming the type.
            if (e is ArgumentException && e.Message.Contains(nameof(JobLeaseToken), StringComparison.Ordinal))
                return true;

            // Wrong JSON type (number, object, …): System.Text.Json wraps the converter failure
            // in a JsonException whose Path points at the offending property (e.g. $.jobs[0].jobLeaseToken).
            if (e is JsonException je && je.Path is { } p
                && p.Contains(JobLeaseTokenJsonName, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}

/// <summary>
/// Result of a <see cref="JobWorker.StopAsync"/> call.
/// </summary>
/// <param name="RemainingJobs">Number of jobs still in-flight when stop completed.</param>
/// <param name="TimedOut">Whether the grace period was exceeded with jobs still active.</param>
public readonly record struct StopResult(int RemainingJobs, bool TimedOut);
