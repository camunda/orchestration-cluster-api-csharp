namespace Camunda.Orchestration.Sdk;

/// <summary>
/// Supported authentication strategies.
/// </summary>
public enum AuthStrategy
{
    None,
    OAuth,
    Basic,

    /// <summary>Static bearer token sent as <c>Authorization: Bearer &lt;token&gt;</c> (no refresh).</summary>
    Bearer
}

/// <summary>
/// Validation modes for request/response validation.
/// </summary>
public enum ValidationMode
{
    None,
    Warn,
    Strict,
    Fanatical
}

/// <summary>
/// Hydrated Camunda configuration. Immutable after construction.
/// </summary>
public sealed class CamundaConfig
{
    public string RestAddress { get; init; } = string.Empty;
    public string TokenAudience { get; init; } = string.Empty;
    public string DefaultTenantId { get; init; } = ConfigSchema.StringDefault(ConfigKeys.DefaultTenantId);

    /// <summary>
    /// Tenant ids job workers activate for, from <c>CAMUNDA_TENANT_IDS</c> (comma-separated)
    /// or the <c>TenantIds</c> configuration path. <c>null</c> when unset, in which case
    /// activation falls back to <see cref="DefaultTenantId"/>.
    /// </summary>
    public IReadOnlyList<string>? TenantIds { get; init; }

    public HttpRetryConfig HttpRetry { get; init; } = new();

    /// <summary>
    /// The transport pool (<c>transport.pool-overflow</c>): every REST request is admitted
    /// through it before it is sent.
    /// </summary>
    public TransportConfig Transport { get; init; } = new();

    /// <summary>The optional client-side cap on initiating calls; off by default.</summary>
    public InitiationConfig Initiation { get; init; } = new();
    public BackpressureConfig Backpressure { get; init; } = new();
    public OAuthConfig OAuth { get; init; } = new();
    public AuthConfig Auth { get; init; } = new();
    public ValidationConfig Validation { get; init; } = new();
    public string LogLevel { get; init; } = ConfigSchema.StringDefault(ConfigKeys.LogLevel);

    /// <summary>
    /// Optional application user agent (<c>CAMUNDA_USER_AGENT</c>). Appended after the SDK
    /// identifier <c>camunda-orchestration-sdk-csharp/&lt;version&gt;</c>, never replacing it.
    /// </summary>
    public string? UserAgent { get; init; }
    public EventualConfig? Eventual { get; init; }
    public WorkerDefaultsConfig? WorkerDefaults { get; init; }
    public JobCommandRetryConfig JobCommandRetry { get; init; } = new();
    public TlsConfig? Tls { get; init; }
}

public sealed class HttpRetryConfig
{
    public int MaxAttempts { get; init; } = ConfigSchema.IntDefault(ConfigKeys.HttpRetryMaxAttempts);
    public int BaseDelayMs { get; init; } = ConfigSchema.IntDefault(ConfigKeys.HttpRetryBaseDelayMs);
    public int MaxDelayMs { get; init; } = ConfigSchema.IntDefault(ConfigKeys.HttpRetryMaxDelayMs);

    /// <summary>
    /// Whether a non-idempotent call (createProcessInstance) is resent after an unknown outcome
    /// (500/502/504, or a timeout or reset after the request was sent). Off by default: the call
    /// then fails with <see cref="OutcomeUnknownException"/> after one attempt.
    /// </summary>
    public bool RetryUnknownOutcome { get; init; } = ConfigSchema.BoolDefault(ConfigKeys.RetryUnknownOutcome);

    /// <summary>
    /// Whether an initiating call (createProcessInstance, createDeployment, publishMessage,
    /// broadcastSignal) answered 429/503 is retried with this backoff and budget. Off by default:
    /// the call is sent once and fails with <see cref="BackpressureException"/>. With it on, a
    /// spent budget still raises <see cref="BackpressureException"/>.
    /// </summary>
    public bool RetryInitiationBackpressure { get; init; } = ConfigSchema.BoolDefault(ConfigKeys.InitiationRetryBackpressure);
}

/// <summary>
/// The transport pool: the cap on REST requests in flight, sizing the HTTP connection pool,
/// and what a request over the cap does (contract decisions <c>transport.pool-overflow</c>,
/// <c>transport.capacity</c>, <c>transport.reuse</c>).
/// </summary>
public sealed class TransportConfig
{
    /// <summary>REST requests admitted in flight at once (<c>CAMUNDA_SDK_HTTP_MAX_IN_FLIGHT</c>).</summary>
    public int MaxInFlight { get; init; } = ConfigSchema.IntDefault(ConfigKeys.HttpMaxInFlight);

    /// <summary>
    /// A request over the cap: <see cref="TransportOverflow.Block"/> waits up to
    /// <see cref="MaxWaitMs"/>, <see cref="TransportOverflow.FailFast"/> raises at once
    /// (<c>CAMUNDA_SDK_HTTP_OVERFLOW</c>). Either way the refusal is a
    /// <see cref="TransportPoolExhaustedException"/>.
    /// </summary>
    public TransportOverflow Overflow { get; init; } = TransportOverflow.Block;

    /// <summary>With <see cref="TransportOverflow.Block"/>, the longest wait for a slot in ms (<c>CAMUNDA_SDK_HTTP_MAX_WAIT_MS</c>).</summary>
    public int MaxWaitMs { get; init; } = ConfigSchema.IntDefault(ConfigKeys.HttpMaxWaitMs);
}

/// <summary>What a REST request over the transport pool cap does.</summary>
public enum TransportOverflow
{
    /// <summary>Wait for a free slot, up to <see cref="TransportConfig.MaxWaitMs"/>.</summary>
    Block,

    /// <summary>Raise <see cref="TransportPoolExhaustedException"/> at once.</summary>
    FailFast,
}

/// <summary>
/// The optional cap on initiating calls (createProcessInstance, createDeployment, publishMessage,
/// broadcastSignal) in flight from this client. A refused call is never sent and raises
/// <see cref="BackpressureException"/>.
/// </summary>
public sealed class InitiationConfig
{
    /// <summary>Initiating calls in flight at once (<c>CAMUNDA_SDK_INITIATION_MAX_IN_FLIGHT</c>); 0 means no cap.</summary>
    public int MaxInFlight { get; init; } = ConfigSchema.IntDefault(ConfigKeys.InitiationMaxInFlight);

    /// <summary>
    /// A call over the cap: <see cref="InitiationOverflowMode.FailFast"/> raises at once,
    /// <see cref="InitiationOverflowMode.Block"/> waits up to <see cref="MaxWaitMs"/>
    /// (<c>CAMUNDA_SDK_INITIATION_OVERFLOW</c>).
    /// </summary>
    public InitiationOverflowMode Overflow { get; init; } = InitiationOverflowMode.FailFast;

    /// <summary>With <see cref="InitiationOverflowMode.Block"/>, the longest wait for a slot in ms (<c>CAMUNDA_SDK_INITIATION_MAX_WAIT_MS</c>).</summary>
    public int MaxWaitMs { get; init; } = ConfigSchema.IntDefault(ConfigKeys.InitiationMaxWaitMs);
}

/// <summary>What an initiating call over the initiation cap does.</summary>
public enum InitiationOverflowMode
{
    /// <summary>Raise <see cref="BackpressureException"/> at once.</summary>
    FailFast,

    /// <summary>Wait for a free slot, up to <see cref="InitiationConfig.MaxWaitMs"/>.</summary>
    Block,
}

public sealed class BackpressureConfig
{
    public bool Enabled { get; init; } = true;
    public string Profile { get; init; } = ConfigSchema.StringDefault(ConfigKeys.BackpressureProfile);
    public bool ObserveOnly { get; init; }
    public int InitialMax { get; init; } = ConfigSchema.IntDefault(ConfigKeys.BackpressureInitialMax);
    public double SoftFactor { get; init; } = ConfigSchema.IntDefault(ConfigKeys.BackpressureSoftFactor) / 100.0;
    public double SevereFactor { get; init; } = ConfigSchema.IntDefault(ConfigKeys.BackpressureSevereFactor) / 100.0;
    public int RecoveryIntervalMs { get; init; } = ConfigSchema.IntDefault(ConfigKeys.BackpressureRecoveryIntervalMs);
    public int RecoveryStep { get; init; } = ConfigSchema.IntDefault(ConfigKeys.BackpressureRecoveryStep);
    public int DecayQuietMs { get; init; } = ConfigSchema.IntDefault(ConfigKeys.BackpressureDecayQuietMs);
    public int Floor { get; init; } = ConfigSchema.IntDefault(ConfigKeys.BackpressureFloor);
    public int SevereThreshold { get; init; } = ConfigSchema.IntDefault(ConfigKeys.BackpressureSevereThreshold);
}

public sealed class OAuthConfig
{
    public string? ClientId { get; init; }
    public string? ClientSecret { get; init; }
    public string OAuthUrl { get; init; } = string.Empty;
    public string GrantType { get; init; } = ConfigSchema.StringDefault(ConfigKeys.OAuthGrantType);
    public string? Scope { get; init; }
    public int TimeoutMs { get; init; } = ConfigSchema.IntDefault(ConfigKeys.OAuthTimeoutMs);
    public OAuthRetryConfig Retry { get; init; } = new();
}

public sealed class OAuthRetryConfig
{
    public int Max { get; init; } = ConfigSchema.IntDefault(ConfigKeys.OAuthRetryMax);
    public int BaseDelayMs { get; init; } = ConfigSchema.IntDefault(ConfigKeys.OAuthRetryBaseDelayMs);
}

public sealed class AuthConfig
{
    public AuthStrategy Strategy { get; init; } = AuthStrategy.None;
    public BasicAuthConfig? Basic { get; init; }
    public BearerAuthConfig? Bearer { get; init; }
}

/// <summary>
/// Static bearer token configuration (strategy BEARER). The token is a secret.
/// </summary>
public sealed class BearerAuthConfig
{
    public string? Token { get; init; }
}

public sealed class BasicAuthConfig
{
    public string? Username { get; init; }
    public string? Password { get; init; }
}

public sealed class ValidationConfig
{
    public ValidationMode Request { get; init; } = ValidationMode.None;
    public ValidationMode Response { get; init; } = ValidationMode.None;
    public string Raw { get; init; } = ConfigSchema.StringDefault(ConfigKeys.Validation);
}

public sealed class EventualConfig
{
    public int PollDefaultMs { get; init; } = ConfigSchema.IntDefault(ConfigKeys.EventualPollDefaultMs);
}

public sealed class WorkerDefaultsConfig
{
    public long? JobTimeoutMs { get; init; }
    public int? MaxConcurrentJobs { get; init; }
    public long? PollTimeoutMs { get; init; }
    public string? WorkerName { get; init; }
    public double? StartupJitterMaxSeconds { get; init; }
}

/// <summary>
/// TLS / mTLS configuration for custom certificates.
/// </summary>
public sealed class TlsConfig
{
    /// <summary>Inline PEM client certificate (overrides CertPath).</summary>
    public string? Cert { get; init; }

    /// <summary>Path to PEM client certificate file.</summary>
    public string? CertPath { get; init; }

    /// <summary>Inline PEM client private key (overrides KeyPath).</summary>
    public string? Key { get; init; }

    /// <summary>Path to PEM client private key file.</summary>
    public string? KeyPath { get; init; }

    /// <summary>Inline PEM CA bundle (overrides CaPath).</summary>
    public string? Ca { get; init; }

    /// <summary>Path to PEM CA certificate bundle file.</summary>
    public string? CaPath { get; init; }

    /// <summary>Passphrase for an encrypted private key.</summary>
    public string? KeyPassphrase { get; init; }

    /// <summary>
    /// Revocation checking for server chains validated against the custom CA.
    /// Defaults to <see cref="System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck"/>
    /// so that private CAs without CRL/OCSP endpoints keep working. Opt in with
    /// <c>Online</c> or <c>Offline</c> via <c>CAMUNDA_MTLS_REVOCATION_MODE</c> (environment variable or <c>CamundaOptions.Config</c>).
    /// </summary>
    public System.Security.Cryptography.X509Certificates.X509RevocationMode RevocationMode { get; init; }
        = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
}
