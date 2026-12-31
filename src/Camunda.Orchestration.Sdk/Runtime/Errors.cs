namespace Camunda.Orchestration.Sdk;

/// <summary>
/// SDK error types mirroring the JS SDK's error structure.
/// </summary>
public class CamundaSdkException : Exception
{
    public string? OperationId { get; init; }
    public int? Status { get; init; }

    public CamundaSdkException(string message, string? operationId = null, int? status = null, Exception? inner = null)
        : base(message, inner)
    {
        OperationId = operationId;
        Status = status;
    }
}

/// <summary>
/// HTTP-specific SDK error with RFC 7807 Problem Details.
/// </summary>
public sealed class HttpSdkException : CamundaSdkException
{
    public string? Type { get; init; }
    public string? Title { get; init; }
    public string? Detail { get; init; }
    public string? Instance { get; init; }
    public bool IsBackpressure { get; init; }

    public HttpSdkException(string message, int status, string? operationId = null, Exception? inner = null)
        : base(message, operationId, status, inner)
    {
    }
}

/// <summary>
/// Thrown when a non-idempotent call (createProcessInstance) failed with an unknown outcome:
/// a 500/502/504, or a timeout or connection reset after the request was sent. The server may
/// have applied it (e.g. the process instance may exist), so the SDK does not resend it unless
/// <c>RetryUnknownOutcome</c> is enabled. Reconcile before trying again, e.g. by searching for
/// the instance. <see cref="Exception.InnerException"/> is the last underlying failure.
/// </summary>
public sealed class OutcomeUnknownException : CamundaSdkException
{
    /// <summary>The number of attempts made.</summary>
    public int Attempts { get; init; }

    public OutcomeUnknownException(string message, string? operationId, int? status, int attempts, Exception inner)
        : base(message, operationId, status, inner)
    {
        Attempts = attempts;
    }
}

/// <summary>
/// Thrown when an initiating call (createProcessInstance, createDeployment, publishMessage,
/// broadcastSignal) was rejected with backpressure (429, 503, or 500 RESOURCE_EXHAUSTED). The
/// server did not apply it. By default the SDK does not retry such a call, so the caller decides when
/// to try again (it may still wait for a permit from the adaptive backpressure gate before it is sent); with <c>RetryInitiationBackpressure</c>
/// (<c>CAMUNDA_SDK_INITIATION_RETRY_BACKPRESSURE</c>) it is retried within the HTTP retry budget
/// and this is raised once the budget is spent. <see cref="Exception.InnerException"/> is the last
/// underlying failure.
/// <para>Also thrown when the client's own cap on initiating calls
/// (<c>CAMUNDA_SDK_INITIATION_MAX_IN_FLIGHT</c>) refuses the call. It was then never sent:
/// <see cref="Attempts"/> is 0, and the status and inner exception are null.</para>
/// </summary>
public sealed class BackpressureException : CamundaSdkException
{
    /// <summary>The number of attempts made.</summary>
    public int Attempts { get; init; }

    /// <summary>A call refused locally by the initiation limiter: never sent.</summary>
    internal BackpressureException(string message, string operationId)
        : base(message, operationId)
    {
    }

    public BackpressureException(string message, string? operationId, int? status, int attempts, Exception inner)
        : base(message, operationId, status, inner)
    {
        Attempts = attempts;
    }
}

/// <summary>
/// Thrown when a REST request is refused by the client's transport pool (contract decision
/// <c>transport.pool-overflow</c>): the cap on requests in flight
/// (<c>CAMUNDA_SDK_HTTP_MAX_IN_FLIGHT</c>) is reached and the overflow is
/// <see cref="TransportOverflow.FailFast"/>, or <see cref="TransportOverflow.Block"/> waited
/// <see cref="TransportConfig.MaxWaitMs"/> without a slot. The request was never sent.
/// </summary>
public sealed class TransportPoolExhaustedException : CamundaSdkException
{
    /// <summary>The transport pool cap in force.</summary>
    public int Cap { get; init; }

    /// <summary>How long the request waited for a slot, in ms.</summary>
    public long WaitedMs { get; init; }

    public TransportPoolExhaustedException(string message, int cap, long waitedMs)
        : base(message)
    {
        Cap = cap;
        WaitedMs = waitedMs;
    }
}

/// <summary>
/// Thrown when an eventually consistent endpoint times out waiting for data.
/// </summary>
public sealed class EventualConsistencyTimeoutException : CamundaSdkException
{
    public int WaitedMs { get; init; }

    public EventualConsistencyTimeoutException(string message, string? operationId = null, int waitedMs = 0)
        : base(message, operationId)
    {
        WaitedMs = waitedMs;
    }
}

/// <summary>
/// Thrown when a cancellable operation is cancelled.
/// </summary>
public sealed class CancelSdkException : CamundaSdkException
{
    public CancelSdkException() : base("Cancelled") { }
}

/// <summary>
/// Thrown when a worker activated jobs with a lease but the server returned a job whose lease
/// token is missing or invalid.
///
/// <para>The specification declares the token present exactly when the activation sets the
/// lease flag (see <c>PresentWhen.cs</c>). A server that predates job leases, ignores the flag,
/// or returns an unusable token breaks that quietly: the worker would go on to complete, fail,
/// or throw an error for the job without a usable token, so the engine could not fence the
/// command against a superseded activation. The caller asked for fencing and would not be
/// getting it, which is worth failing over rather than proceeding.</para>
/// </summary>
public sealed class LeaseNotHonoredException : CamundaSdkException
{
    /// <summary>The key of the job whose lease token was missing or invalid.</summary>
    public string JobKey { get; }

    /// <summary>The activation flag the specification couples the token to (<c>withLease</c>).</summary>
    public string RequestFlag { get; }

    public LeaseNotHonoredException(string jobKey, string requestFlag)
        : base($"activation for job {jobKey} set '{requestFlag}' but the server did not return a usable "
            + "lease token (missing or invalid); commands for this job could not be fenced")
    {
        JobKey = jobKey;
        RequestFlag = requestFlag;
    }
}

/// <summary>
/// Throw from a job handler to trigger a BPMN error boundary event on the job's task.
/// The error code is matched against error catch events in the process model.
/// </summary>
public sealed class BpmnErrorException : Exception
{
    /// <summary>The error code matched against BPMN error catch events.</summary>
    public string ErrorCode { get; }

    /// <summary>Optional additional context message.</summary>
    public string? ErrorMessage { get; }

    /// <summary>Optional variables to set at the error catch event scope.</summary>
    public object? Variables { get; }

    public BpmnErrorException(string errorCode, string? errorMessage = null, object? variables = null)
        : base(errorMessage ?? $"BPMN error: {errorCode}")
    {
        ErrorCode = errorCode;
        ErrorMessage = errorMessage;
        Variables = variables;
        _request = new JobErrorRequest { ErrorCode = errorCode, ErrorMessage = errorMessage, Variables = variables };
    }

    /// <summary>
    /// Throw a BPMN error described by the full spec request body. Every field of
    /// <paramref name="request"/> is forwarded to the engine; the worker only injects the
    /// job's lease token (any <see cref="JobErrorRequest.JobLeaseToken"/> set here is replaced).
    /// </summary>
    public BpmnErrorException(JobErrorRequest request)
        : base((request ?? throw new ArgumentNullException(nameof(request))).ErrorMessage ?? $"BPMN error: {request.ErrorCode}")
    {
        _request = JobRequestCopy.Clone(request);
        ErrorCode = request.ErrorCode;
        ErrorMessage = request.ErrorMessage;
        Variables = request.Variables;
    }

    private readonly JobErrorRequest _request;

    /// <summary>
    /// A copy of the request body the worker sends for this error (without the lease token,
    /// which the worker injects per job).
    /// </summary>
    public JobErrorRequest Request => JobRequestCopy.Clone(_request);
}

/// <summary>
/// Throw from a job handler to explicitly fail a job with custom retry settings.
/// </summary>
public sealed class JobFailureException : Exception
{
    /// <summary>
    /// How many retries the job should have remaining. <c>null</c> (or negative) = the job's
    /// current retries minus one.
    /// </summary>
    public int? Retries { get; }

    /// <summary>Retry back-off in milliseconds. <c>null</c> = immediate retry.</summary>
    public long? RetryBackOffMs { get; }

    /// <summary>Optional variables to set at the local scope of the job's element.</summary>
    public object? Variables { get; }

    public JobFailureException(string message, int? retries = null, long? retryBackOffMs = null)
        : this(message, retries, retryBackOffMs, null)
    {
    }

    /// <summary>
    /// Fail the job with custom retry settings and variables to set at the job's local scope.
    /// </summary>
    public JobFailureException(string message, int? retries, long? retryBackOffMs, object? variables)
        : base(message)
    {
        Retries = retries;
        RetryBackOffMs = retryBackOffMs;
        Variables = variables;
        _request = new JobFailRequest
        {
            ErrorMessage = message,
            Retries = retries,
            RetryBackOff = retryBackOffMs,
            Variables = variables,
        };
    }

    /// <summary>
    /// Fail the job with the full spec request body. Every field of <paramref name="request"/>
    /// is forwarded to the engine; the worker only injects the job's lease token (any
    /// <see cref="JobFailRequest.JobLeaseToken"/> set here is replaced).
    /// </summary>
    public JobFailureException(JobFailRequest request)
        : base((request ?? throw new ArgumentNullException(nameof(request))).ErrorMessage ?? "Job failed")
    {
        _request = JobRequestCopy.Clone(request);
        Retries = request.Retries;
        RetryBackOffMs = request.RetryBackOff;
        Variables = request.Variables;
    }

    private readonly JobFailRequest _request;

    /// <summary>
    /// A copy of the request body the worker sends for this failure (without the lease token,
    /// which the worker injects per job).
    /// </summary>
    public JobFailRequest Request => JobRequestCopy.Clone(_request);
}

/// <summary>
/// Copies a generated job command request body property by property, so a field added to the
/// spec is forwarded without hand-written copying code that could drop it.
/// </summary>
internal static class JobRequestCopy
{
    internal static T Clone<T>(T source) where T : class, new()
    {
        var copy = new T();
        foreach (var p in typeof(T).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0)
                p.SetValue(copy, p.GetValue(source));
        }
        return copy;
    }
}
