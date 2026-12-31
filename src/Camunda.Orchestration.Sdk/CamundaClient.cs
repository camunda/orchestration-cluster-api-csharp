using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Camunda.Orchestration.Sdk.Contract;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Camunda.Orchestration.Sdk;
/// <summary>
/// Primary Camunda client. Provides typed methods for all Camunda 8 REST API operations.
/// 
/// Auto-generated operation methods are added in the Generated/ partial class files.
/// This class provides the infrastructure: configuration, auth, retry, backpressure.
/// </summary>
public partial class CamundaClient : IDisposable, IEngineClockTarget
{
    /// <summary>
    /// Create a new CamundaClient.
    /// </summary>
    public static CamundaClient Create(CamundaOptions? options = null)
        => new(options);

    private readonly CamundaConfig _config;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ILogger _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly BackpressureManager _bp;
    private readonly TimeProvider _timeProvider;
    private readonly TransportPool _pool;
    private readonly InitiationLimiter _initiation;

    /// <summary>The client's transport pool (test seam).</summary>
    internal TransportPool Pool => _pool;

    /// <summary>The client's initiation limiter (test seam).</summary>
    internal InitiationLimiter Initiation => _initiation;

    /// <summary>
    /// Receives each REST call's <c>queuedMs</c> (admission until the innermost SDK handler) and
    /// <c>serverMs</c> (innermost SDK handler until response, including connection setup) (contract decision <c>transport.pool-overflow</c>).
    /// </summary>
    internal Action<long, long>? CallTimed { get; set; }

    /// <summary>Identifies this client instance (one client talks to one cluster) in job-command failure tags.</summary>
    internal string InstanceId { get; } = Guid.NewGuid().ToString("N");

    /// <summary>The live job activations of this client's workers, for lease supersession (#606).</summary>
    internal System.Collections.Concurrent.ConcurrentDictionary<string, JobCommandLedger> LiveActivations { get; } = JobCommandLedger.NewRegistry();
    private readonly IRandomSource _randomSource;
    internal readonly JsonSerializerOptions _jsonOptions;

    /// <summary>
    /// The client-scoped auth backoff (<c>activate.auth-backoff</c>), shared by every worker of
    /// this client and fed by every request outcome.
    /// </summary>
    internal ClientAuthBackoff AuthBackoff { get; private set; } = null!;

    /// <summary>
    /// Create a new CamundaClient with the given options.
    /// </summary>
    public CamundaClient(CamundaOptions? options = null)
    {
        options ??= new CamundaOptions();

        _config = ConfigurationHydrator.Hydrate(
            env: options.Env,
            overrides: options.Config,
            configuration: options.Configuration);

        var loggerFactory = options.LoggerFactory ?? CreateDefaultLoggerFactory(_config.LogLevel);
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<CamundaClient>();

        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNameCaseInsensitive = true,
            Converters =
            {
                new TolerantEnumConverterFactory(),
                new CamundaKeyJsonConverterFactory(),
                new CamundaLongKeyJsonConverterFactory(),
            },
        };

        _timeProvider = CamundaTimeProvider.Resolve(options.TimeProvider);
        _randomSource = options.RandomSource ?? CamundaRandomSource.Live;

        // Every REST call is admitted through the kernel's transport pool machine, and our own
        // HTTP connection pool is sized from it (transport.capacity / transport.reuse).
        _pool = new TransportPool(_config.Transport, _timeProvider);
        _initiation = new InitiationLimiter(_config.Initiation, _timeProvider);

        AuthHandler? authHandler = null;
        if (options.HttpClient != null)
        {
            _httpClient = options.HttpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var tlsHandler = TlsHelper.BuildHandler(_config.Tls, _logger);
            HttpMessageHandler innerHandler;
            if (options.HttpMessageHandler is { } custom)
            {
                // A caller-supplied handler is the caller's to configure; admission still caps it.
                innerHandler = custom;
            }
            else
            {
                var handler = tlsHandler ?? new HttpClientHandler();
                // Never an HTTP library default: the library may open exactly the connections
                // the machine sizes for the cap, so an admitted call never queues inside it.
                handler.MaxConnectionsPerServer = _pool.Connections;
                innerHandler = handler;
            }
            innerHandler = new WireTimingHandler(innerHandler, _timeProvider);
            authHandler = new AuthHandler(_config, innerHandler, _logger, _timeProvider, _randomSource);
            _httpClient = new HttpClient(authHandler)
            {
                BaseAddress = string.IsNullOrEmpty(_config.RestAddress)
                    ? null
                    : new Uri(_config.RestAddress.TrimEnd('/') + "/"),
            };
            _ownsHttpClient = true;
        }

        _bp = new BackpressureManager(_config.Backpressure, _logger, _timeProvider);
        AuthBackoff = new ClientAuthBackoff(_timeProvider, _logger);
        if (authHandler != null)
            authHandler.CredentialRejected = AuthBackoff.NoteRequestOutcome;

        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("CamundaClient constructed with auth strategy {Strategy}", _config.Auth.Strategy);
    }

    /// <summary>
    /// The current hydrated configuration (read-only).
    /// </summary>
    public CamundaConfig Config => _config;

    /// <summary>
    /// Current backpressure state snapshot.
    /// </summary>
    public BackpressureState GetBackpressureState() => _bp.GetState();

    /// <summary>Backpressure permits currently counted (test seam).</summary>
    internal int BackpressureOutstanding => _bp.Outstanding;

    /// <summary>
    /// Invoke an API operation with retry and backpressure management.
    /// </summary>
    internal async Task<T> InvokeWithRetryAsync<T>(
        Func<Task<T>> operation,
        string operationId,
        bool exempt = false,
        CancellationToken ct = default) =>
        await InvokeWithRetryAsync(operation, operationId, exempt, retryUnknownOutcome: null, ct);

    /// <summary>
    /// As above, with a per-call override of <see cref="HttpRetryConfig.RetryUnknownOutcome"/>
    /// for non-idempotent operations (null: use the configured value).
    /// </summary>
    internal async Task<T> InvokeWithRetryAsync<T>(
        Func<Task<T>> operation,
        string operationId,
        bool exempt,
        bool? retryUnknownOutcome,
        CancellationToken ct,
        HttpRetryConfig? retryConfig = null,
        Func<bool>? admit = null,
        Func<bool>? admitAvailable = null)
    {
        // Job commands free capacity: they never wait for a permit and never feed the gate
        // (contract kernel: only initiating RPCs go through the backpressure gate).
        if (HttpRetryExecutor.JobCommandOperationIds.Contains(operationId))
            return await InvokeJobCommandWithRetryAsync(operation, operationId, ct);

        // The optional cap on initiating calls, held for the whole call. Asked before the
        // backpressure gate, so a rejected call neither waits for a permit nor holds one.
        var initiating = HttpRetryExecutor.InitiatingOperationIds.Contains(operationId);
        using var initiationSlot = initiating ? await _initiation.AcquireAsync(operationId, ct) : null;

        var permit = exempt ? default : await _bp.AcquireAsync(ct);
        try
        {
            // A one-shot gate on the send itself, claimed at the transport boundary so a caller
            // queued for a permit, a token refresh or a pool slot cannot claim it early and then
            // send late (e.g. an auth probe). With our own pipeline the auth handler claims it
            // after token acquisition; a caller-supplied HttpClient has no auth handler, so
            // SendTrackedAsync claims it after pool admission, immediately before the send.
            using var admission = admit is not null ? TransportAdmission.Install(admit, admitAvailable) : null;
            var result = await HttpRetryExecutor.ExecuteWithRetryAsync(
                operation,
                retryConfig ?? _config.HttpRetry,
                _logger,
                _timeProvider,
                _randomSource,
                // Record every backpressure response exactly once: the executor reports every
                // failed attempt here, including the final one, before it decides to rethrow.
                onFailure: ex =>
                {
                    if (IsBackpressureSignal(ex))
                        _bp.RecordBackpressure();
                },
                unknownOutcome: HttpRetryExecutor.NonIdempotentOperationIds.Contains(operationId)
                    ? new UnknownOutcomePolicy(operationId, retryUnknownOutcome ?? _config.HttpRetry.RetryUnknownOutcome)
                    : null,
                initiation: initiating
                    ? new InitiationPolicy(
                        operationId,
                        InitiationBackpressureOverride.Value ?? _config.HttpRetry.RetryInitiationBackpressure)
                    : null,
                ct: ct);

            _bp.RecordHealthy();
            return result;
        }
        finally
        {
            _bp.Release(ref permit);
        }
    }

    /// <summary>
    /// Job activation for the job worker: a single HTTP attempt, so the worker's poll loop
    /// owns every retry of a failed activation (contract rule <c>activate.error-backoff</c>).
    /// Backpressure is still acquired and recorded as for <see cref="ActivateJobsAsync"/>.
    /// </summary>
    /// <param name="body">The activation request.</param>
    /// <param name="admit">
    /// Checked after the backpressure permit is acquired and after authentication (including any
    /// token refresh), immediately before sending; when it
    /// returns false nothing is sent, the permit is released, and
    /// <see cref="SendNotAdmittedException"/> is thrown.
    /// </param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="admitAvailable">
    /// Answers, without claiming, whether <paramref name="admit"/> would pass now; checked before
    /// OAuth token acquisition so a held send never reaches the token endpoint. A failed token
    /// acquisition claims <paramref name="admit"/>.
    /// </param>
    internal async Task<JobActivationResult> ActivateJobsSingleAttemptAsync(JobActivationRequest body, Func<bool>? admit = null, Func<bool>? admitAvailable = null, CancellationToken ct = default)
    {
        const string path = "/jobs/activation";
        if (body is ITenantIdsSettable ts)
            ts.SetDefaultTenantIds(_config.DefaultTenantId);
        var retry = _config.HttpRetry;
        var singleAttempt = new HttpRetryConfig
        {
            MaxAttempts = 1,
            BaseDelayMs = retry.BaseDelayMs,
            MaxDelayMs = retry.MaxDelayMs,
            RetryUnknownOutcome = retry.RetryUnknownOutcome,
            RetryInitiationBackpressure = retry.RetryInitiationBackpressure,
        };
        return await InvokeWithRetryAsync(
            () => SendAsync<JobActivationResult>(HttpMethod.Post, path, body, useRootServer: false, ct),
            "activateJobs", exempt: false, retryUnknownOutcome: null, ct, singleAttempt, admit, admitAvailable);
    }

    /// <summary>A send refused by its admission check; nothing was sent.</summary>
    internal sealed class SendNotAdmittedException : Exception
    {
        public SendNotAdmittedException() : base("Send not admitted") { }
    }

    private static readonly AsyncLocal<bool?> InitiationBackpressureOverride = new();

    /// <summary>
    /// Overrides <see cref="HttpRetryConfig.RetryInitiationBackpressure"/> (and
    /// <c>CAMUNDA_SDK_INITIATION_RETRY_BACKPRESSURE</c>) for the initiating calls
    /// (createProcessInstance, createDeployment, publishMessage, broadcastSignal) made in the
    /// current async flow until the returned handle is disposed. The override takes precedence
    /// over configuration in both directions (contract decision <c>initiate.retry-backpressure</c>).
    /// <code>
    /// using (CamundaClient.OverrideInitiationBackpressureRetry(true))
    ///     await client.PublishMessageAsync(msg);
    /// </code>
    /// </summary>
    public static IDisposable OverrideInitiationBackpressureRetry(bool retryBackpressure)
    {
        var previous = InitiationBackpressureOverride.Value;
        InitiationBackpressureOverride.Value = retryBackpressure;
        return new InitiationBackpressureRestore(previous);
    }

    private sealed class InitiationBackpressureRestore(bool? previous) : IDisposable
    {
        public void Dispose() => InitiationBackpressureOverride.Value = previous;
    }

    /// <summary>
    /// Create a process instance, overriding <see cref="HttpRetryConfig.RetryUnknownOutcome"/>
    /// (and <c>CAMUNDA_SDK_RETRY_UNKNOWN_OUTCOME</c>) for this call. With
    /// <paramref name="retryUnknownOutcome"/> false, a 500/502/504 or a timeout/reset after the
    /// request was sent fails at once with <see cref="OutcomeUnknownException"/>; with true, the
    /// call is resent within the retry budget (it may then create a duplicate instance).
    /// </summary>
    public async Task<CreateProcessInstanceResult> CreateProcessInstanceWithUnknownOutcomeRetryAsync(
        ProcessInstanceCreationInstruction body, bool retryUnknownOutcome, CancellationToken ct = default)
    {
        var path = "/process-instances";
        if (body is ITenantIdSettable t)
            t.SetDefaultTenantId(_config.DefaultTenantId);
        return await InvokeWithRetryAsync(
            () => SendAsync<CreateProcessInstanceResult>(HttpMethod.Post, path, body, useRootServer: false, ct),
            "createProcessInstance", false, retryUnknownOutcome, ct);
    }

    /// <summary>
    /// Runs a job command (complete, fail, throwError) under the contract kernel's job-command
    /// retry rule (#584, <see cref="Kernel.Step"/>): retry depends on whether the command carries
    /// a job lease token. A 404 on a retry, or a 409 on a retry of a leased command, means the
    /// first attempt landed or the job moved on: it counts as done. When the command still fails
    /// with a not-applied or unknown outcome, one warning is logged and the error is rethrown;
    /// the job then times out and is re-activated.
    /// </summary>
    private async Task<T> InvokeJobCommandWithRetryAsync<T>(
        Func<Task<T>> operation, string operationId, CancellationToken ct)
    {
        var command = JobCommandRetryPolicy.CommandName(operationId);
        var scope = JobCommandScope.Ambient;
        var attempt = new JobCommandAttempt();
        var attempts = 0;
        Exception? previousError = null;

        async Task<T> Attempt()
        {
            attempts++;
            JobCommandAttempt.Ambient = attempt;
            // A retry of an unfenced fail/throwError must not reach the network at or after
            // deadline - margin; SendVoidAsync and the transport check it right before the send.
            // The cutoff is recomputed at every send-time check (not cached here), so a deadline
            // shortened while this retry waits (e.g. for authentication) still binds it.
            attempt.SendCutoffProvider = attempts > 1
                ? () => JobCommandRetryPolicy.SendCutoff(operationId, attempt.Fenced,
                    JobCommandRetryPolicy.EffectiveScope(scope, attempt.JobKey, LiveActivations),
                    JobCommandRetryPolicy.CurrentDeadline(attempt.JobKey, LiveActivations))
                : null;
            try
            {
                return await operation();
            }
            catch (Exception ex) when (ex is not JobCommandCutoffException)
            {
                previousError = ex;
                throw;
            }
        }

        var doneUnconfirmed = false;
        var job = new JobRetryContext(
            JobCommandRetryPolicy.KernelCommand(operationId),
            fenced: () => attempt.Fenced,
            withinCutoff: delayMs => JobCommandRetryPolicy.WithinCutoff(
                JobCommandRetryPolicy.EffectiveScope(scope, attempt.JobKey, LiveActivations), _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), delayMs,
                JobCommandRetryPolicy.CurrentDeadline(attempt.JobKey, LiveActivations)),
            onDoneOnRetry: (ex, sawUnknown) =>
            {
                // Only a 404 after an attempt that may have landed confirms the command; a 404
                // after attempts proven not applied means the job is gone, and a 409 is superseded.
                doneUnconfirmed = !(sawUnknown && IsStatus(ex, 404));
                if (IsStatus(ex, 409))
                {
                    if (_logger.IsEnabled(LogLevel.Information))
                        _logger.LogInformation("job {JobKey}: {Command} retry got 409; the job was re-activated (stale lease token), treating as superseded",
                            attempt.JobKey, command);
                }
                else if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("job {JobKey}: {Command} retry got 404; the first attempt landed or the job is gone, treating as done",
                        attempt.JobKey, command);
                }
            },
            leaseDeadlineMs: () => JobCommandRetryPolicy.CurrentDeadline(attempt.JobKey, LiveActivations)
                ?? JobCommandRetryPolicy.EffectiveScope(scope, attempt.JobKey, LiveActivations)?.DeadlineMs
                ?? 0);

        try
        {
            var result = await HttpRetryExecutor.ExecuteWithRetryAsync(
                Attempt,
                _config.HttpRetry,
                _logger,
                _timeProvider,
                _randomSource,
                job: job,
                ct: ct);
            // The server confirmed the command: record it on the activation it targeted when it
            // was sent (also outside the handler's async context), so the worker counts it as
            // completed also when the handler sent it.
            if (!doneUnconfirmed)
                attempt.Target?.RecordConfirmed();
            return result;
        }
        catch (JobCommandCutoffException cutoff) when (previousError is not null)
        {
            // The retry was abandoned unsent: the command's outcome is still the previous
            // attempt's, so report that (tagged, so the worker never follows up with failJob).
            JobCommandFailure.Mark(previousError, InstanceId, attempt.JobKey);
            _logger.LogWarning(
                "job {JobKey}: {Command} not retried: its lease cutoff passed before the retry could be sent; the job will time out and be re-activated",
                attempt.JobKey, command);
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug(cutoff, "job {JobKey}: {Command} retry abandoned", attempt.JobKey, command);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(previousError).Throw();
            throw;
        }
        catch (Exception ex) when (TagJobCommandFailure(ex, attempt.JobKey))
        {
            // Never entered: the filter tags every failure (also cancellation and pre-transport
            // failures such as auth or DNS) with the client and job it targeted, so the worker
            // never mistakes it for a handler error and follows up with failJob (#584).
            throw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (IsStatus(ex, 404) || IsStatus(ex, 409)))
        {
            // The job was already completed, failed, timed out or taken over: an expected race,
            // reported once and without a stack trace (#584).
            _logger.LogWarning(
                "job {JobKey}: {Command} rejected: job not found or not in an activatable state (already completed, failed, timed out or taken over)",
                attempt.JobKey, command);
            throw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && (HttpRetryExecutor.IsNotApplied(ex) || HttpRetryExecutor.IsOutcomeUnknown(ex)))
        {
            // Never follow up with failJob: the engine is unreachable, so it would fail the same way.
            _logger.LogWarning(
                "job {JobKey}: {Command} outcome unknown after {Attempts} attempts; the job will time out and be re-activated",
                attempt.JobKey, command, attempts);
            throw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpSdkException or HttpRequestException)
        {
            // A permanent rejection (e.g. 400): SendVoidAsync logs job-command failures only at
            // Debug, so report it here once (#584).
            _logger.LogWarning(ex, "job {JobKey}: {Command} failed after {Attempts} attempt(s)",
                attempt.JobKey, command, attempts);
            throw;
        }
    }

    private bool TagJobCommandFailure(Exception ex, string? jobKey)
    {
        JobCommandFailure.Mark(ex, InstanceId, jobKey);
        return false;
    }

    private static bool IsStatus(Exception ex, int status) => ex switch
    {
        HttpSdkException s => s.Status == status,
        HttpRequestException { StatusCode: { } code } => (int)code == status,
        _ => false,
    };

    /// <summary>
    /// Whether an exception carries a broker/gateway backpressure signal: HTTP 429,
    /// or a 503/500 the server marked <c>RESOURCE_EXHAUSTED</c> (surfaced as
    /// <see cref="HttpSdkException.IsBackpressure"/>). An ordinary 503/500 outage is
    /// still retried, but it is <em>not</em> load shedding, so it must not shrink the
    /// adaptive gate: SDK exceptions therefore match only on the parsed
    /// <see cref="HttpSdkException.IsBackpressure"/> flag or an explicit 429. Transport
    /// <see cref="HttpRequestException"/>s carry no parsed body, so they fall back to a
    /// status-only match on 429/503.
    /// </summary>
    private static bool IsBackpressureSignal(Exception ex) => ex switch
    {
        HttpSdkException sdkEx => sdkEx.IsBackpressure || sdkEx.Status == 429,
        HttpRequestException httpEx => httpEx.StatusCode
            is HttpStatusCode.TooManyRequests
            or HttpStatusCode.ServiceUnavailable,
        _ => false,
    };

    /// <summary>
    /// Sends one request and feeds its outcome to the client's shared auth machine
    /// (activate.auth-backoff). A 401/403 from the OAuth token endpoint never yields a response:
    /// it surfaces as a <see cref="CamundaAuthException"/> thrown by the auth handler, so that
    /// rejection is recorded here, once per request (a thrown request has no response to record).
    /// A caller-supplied handler can also throw a status-bearing <see cref="HttpRequestException"/>
    /// (401/403) instead of returning a response; that is recorded the same way.
    /// </summary>
    private async Task<HttpResponseMessage> SendTrackedAsync(HttpRequestMessage request, CancellationToken ct, Action? afterAdmission = null)
    {
        HttpResponseMessage response;
        try
        {
            using var lease = await _pool.AcquireAsync(ct);
            // Checks that must hold at the send itself run after admission: a BLOCK wait can
            // outlast a lease or retry cutoff.
            afterAdmission?.Invoke();
            if (!_ownsHttpClient)
                TransportAdmission.EnsureAdmittedAtTransport();
            response = await _httpClient.SendAsync(request, ct);
            ReportTiming(request, lease);
        }
        catch (Exception ex) when (ex is CamundaAuthException or HttpRequestException
            && AuthRejectionStatus(ex) is { } status)
        {
            // A token-endpoint rejection is published under the refresh lock by the auth handler.
            if (!IsRejectionRecorded(ex))
                AuthBackoff.NoteRequestOutcome(status);
            throw;
        }
        AuthBackoff.NoteRequestOutcome((int)response.StatusCode);
        return response;
    }

    private void ReportTiming(HttpRequestMessage request, TransportPool.Lease lease)
    {
        var responded = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        // A caller-supplied HttpClient has no wire stamp: count the whole call as server time.
        var sent = request.Options.TryGetValue(WireTimingHandler.SentAtKey, out var s) ? s : lease.AdmittedAt;
        var (queuedMs, serverMs) = TransportPoolState.SplitTiming(lease.AdmittedAt, sent, responded);
        // Wall-clock readings can step backwards; a negative span is reported as 0.
        queuedMs = Math.Max(0, queuedMs);
        serverMs = Math.Max(0, serverMs);
        CallTimed?.Invoke(queuedMs, serverMs);
        if (_logger.IsEnabled(LogLevel.Trace))
            _logger.LogTrace("HTTP {Method} {Uri} queuedMs={QueuedMs} serverMs={ServerMs}", request.Method, request.RequestUri, queuedMs, serverMs);
    }

    private static bool IsRejectionRecorded(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e.Data.Contains(AuthHandler.AuthRejectionRecordedDataKey))
                return true;
        }
        return false;
    }

    /// <summary>The 401/403 carried by an exception or its cause chain, if any.</summary>
    internal static int? AuthRejectionStatus(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } h)
                return (int)h.StatusCode!.Value;
        }
        return null;
    }

    /// <summary>
    /// Execute an HTTP request and deserialize the response.
    /// </summary>
    internal async Task<TResponse> SendAsync<TResponse>(
        HttpMethod method,
        string path,
        object? body = null,
        bool useRootServer = false,
        CancellationToken ct = default)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("HTTP {Method} {Path}", method, path);

        using var request = new HttpRequestMessage(method, ResolveRequestUri(path, useRootServer));

        if (body != null)
        {
            var json = JsonSerializer.Serialize(body, _jsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        else if (IsJobCommandPath(method, path))
        {
            // A body-less request is one SocketsHttpHandler may transparently resend when the
            // connection closes before a response arrives, even if the server already applied
            // it. Job commands are not idempotent (#579), so always give them content.
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        SdkUserAgent.Apply(request, _config.UserAgent, _httpClient.DefaultRequestHeaders.UserAgent);
        var response = await SendTrackedAsync(request, ct);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(ct);
            var exception = BuildHttpException(response.StatusCode, errorBody, path);
            if (_logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning("HTTP {Method} {Path} failed with {Status}", method, path, (int)response.StatusCode);

            throw exception;
        }
        else
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("HTTP {Method} {Path} -> {Status}", method, path, (int)response.StatusCode);
        }

        if (response.StatusCode == HttpStatusCode.NoContent || typeof(TResponse) == typeof(VoidResponse))
            return default!;

        var content = await response.Content.ReadAsStringAsync(ct);

        // Non-JSON scalar payloads (text/xml, text/plain) are typed as string by the
        // generator and returned verbatim (including empty/whitespace bodies) rather
        // than parsed as JSON.
        if (typeof(TResponse) == typeof(string) && !IsJsonMediaType(response.Content.Headers.ContentType?.MediaType))
            return (TResponse)(object)content;

        if (string.IsNullOrWhiteSpace(content))
            return default!;

        return JsonSerializer.Deserialize<TResponse>(content, _jsonOptions)!;
    }

    private static bool IsJsonMediaType(string? mediaType) =>
        mediaType != null && mediaType.Contains("json", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a request is a non-idempotent job command (<c>POST /jobs/{key}/completion|failure|error</c>).
    /// </summary>
    internal static bool IsJobCommandPath(HttpMethod method, string path) =>
        method == HttpMethod.Post
        && path.StartsWith("/jobs/", StringComparison.Ordinal)
        && (path.EndsWith("/completion", StringComparison.Ordinal)
            || path.EndsWith("/failure", StringComparison.Ordinal)
            || path.EndsWith("/error", StringComparison.Ordinal));

    /// <summary>
    /// Execute an HTTP request that returns no content (void operations like DELETE).
    /// </summary>
    internal async Task SendVoidAsync(
        HttpMethod method,
        string path,
        object? body = null,
        bool useRootServer = false,
        CancellationToken ct = default)
    {
        // Attribute a job command to its client and job before anything else can fail (URI,
        // serialization, auth, DNS, cancellation), so every failure is reported as this job's
        // command and never turned into failJob (#584).
        var jobCommand = IsJobCommandPath(method, path) ? JobCommandAttempt.Ambient : null;
        if (jobCommand is not null)
        {
            jobCommand.JobKey = JobCommandAttempt.KeyFromPath(path);
            jobCommand.Fenced = JobCommandAttempt.HasLeaseToken(body);
            jobCommand.Registry = LiveActivations;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("HTTP {Method} {Path}", method, path);

        using var request = new HttpRequestMessage(method, ResolveRequestUri(path, useRootServer));

        if (body != null)
        {
            var json = JsonSerializer.Serialize(body, _jsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        else if (IsJobCommandPath(method, path))
        {
            // A body-less request is one SocketsHttpHandler may transparently resend when the
            // connection closes before a response arrives, even if the server already applied
            // it. Job commands are not idempotent (#579), so always give them content.
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        SdkUserAgent.Apply(request, _config.UserAgent, _httpClient.DefaultRequestHeaders.UserAgent);
        // A command cancelled before it is sent must not consume the job's settlement claim.
        ct.ThrowIfCancellationRequested();
        // Nor must a retry past its lease cutoff (#584).
        jobCommand?.EnsureBeforeCutoff(_timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
        // The activation a timeout update was issued for is fixed before it is sent; the
        // transport anchors and revalidates it after authentication (#606).
        var updated = method == HttpMethod.Patch && body is JobUpdateRequest { Changeset.Timeout: { } timeout } update
            ? JobCommandLedger.ForUpdate(JobCommandAttempt.KeyFromPath(path), update.JobLeaseToken?.Value, LiveActivations) is { } target
                ? target.BeginUpdate(timeout, fenced: update.JobLeaseToken is not null)
                : null
            : null;
        var applied = false;
        HttpResponseMessage response;
        var previousUpdate = JobCommandLedger.TimeoutUpdate.Ambient;
        JobCommandLedger.TimeoutUpdate.Ambient = updated;
        try
        {
            // Revalidated after pool admission, since a BLOCK wait can outlast the cutoff.
            // A caller-supplied HttpClient has no AuthHandler, so also revalidate and anchor
            // here: otherwise updates are never anchored and lease loss is not caught.
            response = await SendTrackedAsync(request, ct, () =>
            {
                ct.ThrowIfCancellationRequested();
                var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                jobCommand?.EnsureBeforeCutoff(now);
                if (!_ownsHttpClient)
                    JobCommandLedger.EnsureHeldAtTransport(now);
                // Claim the settlement only once the pool admitted the command: a refused or
                // cancelled pool wait sends nothing and must leave the activation unsettled.
                if (IsJobCommandPath(method, path))
                {
                    var sentTo = JobCommandLedger.RecordSent(JobCommandAttempt.KeyFromPath(path), JobCommandAttempt.Ambient,
                        _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), JobCommandAttempt.LeaseToken(body), LiveActivations);
                    // First send wins: a retry that resolves a replacement activation of the same job
                    // must not redirect the confirmation away from the activation originally targeted.
                    // That includes a first send that targeted no activation.
                    if (JobCommandAttempt.Ambient is { TargetResolved: false } sending)
                    {
                        sending.Target = sentTo;
                        sending.TargetResolved = true;
                    }
                }
            });
            applied = response.IsSuccessStatusCode;
        }
        finally
        {
            JobCommandLedger.TimeoutUpdate.Ambient = previousUpdate;
            // A successful update moves the deadline; a failed one may have been applied
            // (unknown outcome), so it may only shorten it.
            if (updated is not null)
                updated.Ledger.CompleteUpdate(updated, applied);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(ct);
            // A job command's failure is reported once, by the job-command retry loop (#584).
            var level = IsJobCommandPath(method, path) ? LogLevel.Debug : LogLevel.Warning;
            if (_logger.IsEnabled(level))
                _logger.Log(level, "HTTP {Method} {Path} failed with {Status}", method, path, (int)response.StatusCode);
            throw BuildHttpException(response.StatusCode, errorBody, path);
        }

        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("HTTP {Method} {Path} -> {Status}", method, path, (int)response.StatusCode);
    }

    /// <summary>
    /// Execute an HTTP request and return the response body as raw bytes.
    /// Used for operations that return application/octet-stream (binary content).
    /// </summary>
    internal async Task<byte[]> SendBinaryAsync(
        HttpMethod method,
        string path,
        object? body = null,
        bool useRootServer = false,
        CancellationToken ct = default)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("HTTP {Method} {Path} (binary)", method, path);

        using var request = new HttpRequestMessage(method, ResolveRequestUri(path, useRootServer));

        if (body != null)
        {
            var json = JsonSerializer.Serialize(body, _jsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        else if (IsJobCommandPath(method, path))
        {
            // A body-less request is one SocketsHttpHandler may transparently resend when the
            // connection closes before a response arrives, even if the server already applied
            // it. Job commands are not idempotent (#579), so always give them content.
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        SdkUserAgent.Apply(request, _config.UserAgent, _httpClient.DefaultRequestHeaders.UserAgent);
        using var response = await SendTrackedAsync(request, ct);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(ct);
            if (_logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning("HTTP {Method} {Path} (binary) failed with {Status}", method, path, (int)response.StatusCode);
            throw BuildHttpException(response.StatusCode, errorBody, path);
        }

        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("HTTP {Method} {Path} (binary) -> {Status}", method, path, (int)response.StatusCode);

        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>
    /// Send a multipart/form-data request (used for deployment).
    /// </summary>
    internal async Task<TResponse> SendMultipartAsync<TResponse>(
        string path,
        MultipartFormDataContent content,
        bool useRootServer = false,
        CancellationToken ct = default)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("HTTP POST {Path} (multipart)", path);

        // This delegate is re-invoked across retry attempts (see InvokeWithRetryAsync),
        // always with the SAME caller-owned content. HttpClient disposes a request's
        // content once the send completes, so attaching the caller's content directly
        // would destroy it after the first attempt and a retried attempt would fail
        // reading a disposed multipart body. Send a fresh, replayable copy each attempt
        // and leave the caller's content intact for the next one.
        using var request = new HttpRequestMessage(HttpMethod.Post, ResolveRequestUri(path, useRootServer))
        {
            Content = await CloneMultipartAsync(content, ct),
        };
        SdkUserAgent.Apply(request, _config.UserAgent, _httpClient.DefaultRequestHeaders.UserAgent);
        var response = await SendTrackedAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(ct);
            if (_logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning("HTTP POST {Path} (multipart) failed with {Status}", path, (int)response.StatusCode);
            throw BuildHttpException(response.StatusCode, errorBody, path);
        }

        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("HTTP POST {Path} (multipart) -> {Status}", path, (int)response.StatusCode);

        var responseContent = await response.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<TResponse>(responseContent, _jsonOptions)!;
    }

    /// <summary>
    /// Builds a fresh, independently sendable copy of a multipart payload so the caller's
    /// content survives being sent (and disposed) on each retry attempt. The original
    /// boundary is reused so the serialized body is byte-identical across attempts, and
    /// the caller's content is only read, never disposed.
    /// </summary>
    /// <remarks>
    /// To avoid buffering large uploads into memory, a part backed by a replayable
    /// (seekable) stream is cloned as a thin wrapper that re-reads the caller's stream
    /// from its original position on each attempt and rewinds it afterwards — the stream
    /// is never buffered wholesale and never disposed (caller ownership is preserved).
    /// Only a non-seekable part (which cannot be rewound for a retry) is buffered, once,
    /// into bytes. See https://github.com/camunda/orchestration-cluster-api-csharp/issues/479.
    /// </remarks>
    private static async Task<MultipartFormDataContent> CloneMultipartAsync(
        MultipartFormDataContent source,
        CancellationToken ct)
    {
        // Reuse the source's boundary so every attempt serializes to the same bytes.
        var boundary = source.Headers.ContentType?.Parameters
            .FirstOrDefault(p => string.Equals(p.Name, "boundary", StringComparison.OrdinalIgnoreCase))
            ?.Value?.Trim('"');
        var copy = string.IsNullOrEmpty(boundary)
            ? new MultipartFormDataContent()
            : new MultipartFormDataContent(boundary);

        foreach (var part in source)
        {
            var clonePart = await CreateReplayablePartAsync(part, ct);
            foreach (var header in part.Headers)
            {
                // Content-Length is recomputed by the cloned part; copying it would
                // duplicate the header. All other part headers (Content-Type,
                // Content-Disposition with name/filename) must be preserved verbatim.
                if (string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    continue;
                clonePart.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            copy.Add(clonePart);
        }

        return copy;

        static async Task<HttpContent> CreateReplayablePartAsync(HttpContent part, CancellationToken ct)
        {
            // A seekable stream can be replayed from its original position on each
            // attempt, so wrap it instead of buffering it. ReadAsStreamAsync returns the
            // underlying stream for StreamContent without buffering; for content that
            // has already been buffered (e.g. StringContent, ByteArrayContent) it returns
            // that in-memory buffer, which is likewise cheap to re-read.
            var stream = await part.ReadAsStreamAsync(ct);
            if (stream.CanSeek)
                return new ReplayableStreamContent(stream);

            // A non-seekable stream cannot be rewound for a retry, so buffer it once.
            return new ByteArrayContent(await part.ReadAsByteArrayAsync(ct));
        }
    }

    /// <summary>
    /// An <see cref="HttpContent"/> that serializes a seekable stream from a captured
    /// position and rewinds it afterwards, so the same caller-owned stream can be
    /// re-sent on every retry without being buffered into memory. Disposing this content
    /// only detaches it from the stream — it never disposes the caller's stream.
    /// </summary>
    private sealed class ReplayableStreamContent : HttpContent
    {
        private readonly Stream _stream;
        private readonly long _origin;

        public ReplayableStreamContent(Stream stream)
        {
            _stream = stream;
            _origin = stream.Position;
        }

        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context)
            // The tokenless overload is the legacy entry point; forward to the
            // cancellation-aware one with no token so both paths share one implementation.
            => SerializeToStreamAsync(target, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream target, TransportContext? context, CancellationToken cancellationToken)
        {
            _stream.Position = _origin;
            try
            {
                await _stream.CopyToAsync(target, cancellationToken);
            }
            finally
            {
                _stream.Position = _origin; // leave the caller's stream rewound for reuse
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _stream.Length - _origin;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            // Detach only — never dispose the caller-owned stream.
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Resolves an operation path against the configured base address.
    /// </summary>
    /// <param name="path">The operation path from the spec (starts with '/').</param>
    /// <param name="useRootServer">
    /// When true, the path-item-level <c>servers</c> override applies: the upstream spec
    /// declares the cluster-admin operations under <c>/cluster/v2/...</c> with a server URL
    /// that drops the document's <c>/v2</c> base path (<c>{schema}://{host}:{port}</c>), so
    /// the request must resolve against the bare root rather than the <c>/v2</c> base.
    /// See https://github.com/camunda/orchestration-cluster-api-csharp/issues/470.
    /// </param>
    private Uri ResolveRequestUri(string path, bool useRootServer)
    {
        var relativePath = path.TrimStart('/');
        var baseAddress = _httpClient.BaseAddress;
        if (baseAddress == null)
        {
            // No BaseAddress configured (custom HttpClient without one): keep the previous
            // relative-URI behaviour and let the inner handler resolve it.
            return new Uri(relativePath, UriKind.Relative);
        }

        if (!useRootServer)
        {
            // Relative resolution keeps the "/v2" segment of the base address.
            // Without this, "/topology" would be absolute from the host root,
            // overriding the "/v2" segment of the base address.
            return new Uri(baseAddress, relativePath);
        }

        // Root-server override: strip a single trailing "/v2" segment from the base
        // address, then append the (already "/cluster/v2/...-prefixed") path.
        // Use the path-only left part: AbsoluteUri would carry any query/fragment of a
        // caller-supplied BaseAddress (e.g. "https://host/v2/?routing=admin"), and
        // concatenating after them would fold the operation path into the query.
        // Strip only when "/v2" is a trailing *path* segment — never when it is part of
        // the authority. A host literally named "v2" ("https://v2/") has an empty path, so
        // checking the path component avoids deleting the hostname and misrouting the
        // request to "https://cluster/v2/topology".
        var rootBase = baseAddress.GetLeftPart(UriPartial.Path).TrimEnd('/');
        var basePath = baseAddress.AbsolutePath.TrimEnd('/');
        if (basePath.EndsWith("/v2", StringComparison.OrdinalIgnoreCase))
            rootBase = rootBase[..^3];
        return new Uri(rootBase + "/" + relativePath, UriKind.Absolute);
    }

    /// <summary>
    /// Formats a path or query parameter value for the request URL using culture-invariant,
    /// wire-compatible representations. Notably:
    /// <list type="bullet">
    /// <item><see cref="DateTimeOffset"/> and <see cref="DateTime"/> render as ISO 8601 (round-trip "O").</item>
    /// <item><see cref="DateOnly"/> and <see cref="TimeOnly"/> render as ISO 8601 ("O").</item>
    /// <item><see cref="bool"/> renders as lowercase <c>true</c>/<c>false</c>.</item>
    /// <item><see cref="ICamundaLongKey"/> renders its numeric <c>Value</c> invariantly.</item>
    /// <item>All other <see cref="IFormattable"/> values use <see cref="CultureInfo.InvariantCulture"/>.</item>
    /// </list>
    /// This prevents locale-dependent formatting (e.g. <c>01/06/2026</c>) from reaching the server.
    /// </summary>
    private static string FormatParam(object value) => value switch
    {
        DateTimeOffset dto => dto.ToString("O", CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString("O", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("O", CultureInfo.InvariantCulture),
        TimeOnly t => t.ToString("O", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        ICamundaLongKey k => k.Value.ToString(CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()!,
    };

    private static HttpSdkException BuildHttpException(HttpStatusCode statusCode, string body, string path)
    {
        string? type = null, title = null, detail = null, instance = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            title = root.TryGetProperty("title", out var ti) ? ti.GetString() : null;
            detail = root.TryGetProperty("detail", out var d) ? d.GetString() : null;
            instance = root.TryGetProperty("instance", out var i) ? i.GetString() : null;
        }
        catch
        {
            // Not a problem details response
        }

        var message = title ?? detail ?? $"HTTP {(int)statusCode}";
        // The RESOURCE_EXHAUSTED marker may appear in either title or detail; accept both
        // on 503 and 500 so load shedding is never misread as an unknown outcome.
        var marked = title?.Contains("RESOURCE_EXHAUSTED", StringComparison.Ordinal) == true ||
                     detail?.Contains("RESOURCE_EXHAUSTED", StringComparison.Ordinal) == true;
        var isBp = statusCode == HttpStatusCode.TooManyRequests ||
                   ((statusCode == HttpStatusCode.ServiceUnavailable || statusCode == HttpStatusCode.InternalServerError) && marked);

        return new HttpSdkException(message, (int)statusCode, path)
        {
            Type = type,
            Title = title,
            Detail = detail,
            Instance = instance,
            IsBackpressure = isBp,
        };
    }

    /// <summary>
    /// Inject default tenantId into a body if the body has a TenantId property that is null.
    /// </summary>
    internal void InjectDefaultTenantId(IDictionary<string, object?>? bodyDict)
    {
        if (bodyDict == null)
            return;
        if (!bodyDict.TryGetValue("tenantId", out var tenantId) || tenantId != null)
            return;
        bodyDict["tenantId"] = _config.DefaultTenantId;
        if (_logger.IsEnabled(LogLevel.Trace))
            _logger.LogTrace("tenant.default.inject: {Tenant}", _config.DefaultTenantId);
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _httpClient.Dispose();
        _initiation.Dispose();
        _bp.Dispose();
        GC.SuppressFinalize(this);
    }

    private static ILoggerFactory CreateDefaultLoggerFactory(string sdkLogLevel)
    {
        var level = SdkConsoleLogger.ParseSdkLogLevel(sdkLogLevel);
        if (level == LogLevel.None)
            return NullLoggerFactory.Instance;
        return new SdkConsoleLoggerFactory(level);
    }
}

/// <summary>
/// Marker type for void HTTP responses.
/// </summary>
internal readonly struct VoidResponse;

/// <summary>
/// Factory method for creating CamundaClient instances.
/// </summary>
[Obsolete("Use CamundaClient.Create() instead.")]
public static class Camunda
{
    /// <summary>
    /// Create a new CamundaClient.
    /// </summary>
    [Obsolete("Use CamundaClient.Create() instead.")]
    public static CamundaClient CreateClient(CamundaOptions? options = null)
        => CamundaClient.Create(options);
}
