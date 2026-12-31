using Camunda.Orchestration.Sdk.Contract;

namespace Camunda.Orchestration.Sdk;

/// <summary>
/// Canonical <c>CAMUNDA_*</c> environment variable names. Referencing these constants
/// (rather than string literals) keeps key usages compile-checked across the schema,
/// the hydrator, and the config classes.
/// </summary>
internal static class ConfigKeys
{
    public const string RestAddress = "CAMUNDA_REST_ADDRESS";
    public const string RestAddressExact = "CAMUNDA_REST_ADDRESS_EXACT";
    public const string TokenAudience = "CAMUNDA_TOKEN_AUDIENCE";
    public const string DefaultTenantId = "CAMUNDA_DEFAULT_TENANT_ID";
    public const string TenantIds = "CAMUNDA_TENANT_IDS";
    public const string AuthStrategy = "CAMUNDA_AUTH_STRATEGY";
    public const string ClientId = "CAMUNDA_CLIENT_ID";
    public const string ClientSecret = "CAMUNDA_CLIENT_SECRET";
    public const string BasicAuthUsername = "CAMUNDA_BASIC_AUTH_USERNAME";
    public const string BasicAuthPassword = "CAMUNDA_BASIC_AUTH_PASSWORD";
    public const string BearerToken = "CAMUNDA_BEARER_TOKEN";
    public const string OAuthUrl = "CAMUNDA_OAUTH_URL";
    public const string OAuthGrantType = "CAMUNDA_OAUTH_GRANT_TYPE";
    public const string OAuthScope = "CAMUNDA_OAUTH_SCOPE";
    public const string OAuthCacheDir = "CAMUNDA_OAUTH_CACHE_DIR";
    public const string OAuthTimeoutMs = "CAMUNDA_OAUTH_TIMEOUT_MS";
    public const string OAuthRetryMax = "CAMUNDA_OAUTH_RETRY_MAX";
    public const string OAuthRetryBaseDelayMs = "CAMUNDA_OAUTH_RETRY_BASE_DELAY_MS";
    public const string LogLevel = "CAMUNDA_SDK_LOG_LEVEL";
    public const string UserAgent = "CAMUNDA_USER_AGENT";
    public const string Validation = "CAMUNDA_SDK_VALIDATION";
    public const string HttpRetryMaxAttempts = "CAMUNDA_SDK_HTTP_RETRY_MAX_ATTEMPTS";
    public const string HttpRetryBaseDelayMs = "CAMUNDA_SDK_HTTP_RETRY_BASE_DELAY_MS";
    public const string HttpRetryMaxDelayMs = "CAMUNDA_SDK_HTTP_RETRY_MAX_DELAY_MS";
    public const string RetryUnknownOutcome = "CAMUNDA_SDK_RETRY_UNKNOWN_OUTCOME";
    public const string InitiationRetryBackpressure = "CAMUNDA_SDK_INITIATION_RETRY_BACKPRESSURE";
    public const string InitiationMaxInFlight = "CAMUNDA_SDK_INITIATION_MAX_IN_FLIGHT";
    public const string InitiationOverflow = "CAMUNDA_SDK_INITIATION_OVERFLOW";
    public const string InitiationMaxWaitMs = "CAMUNDA_SDK_INITIATION_MAX_WAIT_MS";
    public const string HttpMaxInFlight = "CAMUNDA_SDK_HTTP_MAX_IN_FLIGHT";
    public const string HttpOverflow = "CAMUNDA_SDK_HTTP_OVERFLOW";
    public const string HttpMaxWaitMs = "CAMUNDA_SDK_HTTP_MAX_WAIT_MS";
    public const string BackpressureProfile = "CAMUNDA_SDK_BACKPRESSURE_PROFILE";
    public const string BackpressureInitialMax = "CAMUNDA_SDK_BACKPRESSURE_INITIAL_MAX";
    public const string BackpressureSoftFactor = "CAMUNDA_SDK_BACKPRESSURE_SOFT_FACTOR";
    public const string BackpressureSevereFactor = "CAMUNDA_SDK_BACKPRESSURE_SEVERE_FACTOR";
    public const string BackpressureRecoveryIntervalMs = "CAMUNDA_SDK_BACKPRESSURE_RECOVERY_INTERVAL_MS";
    public const string BackpressureRecoveryStep = "CAMUNDA_SDK_BACKPRESSURE_RECOVERY_STEP";
    public const string BackpressureDecayQuietMs = "CAMUNDA_SDK_BACKPRESSURE_DECAY_QUIET_MS";
    public const string BackpressureFloor = "CAMUNDA_SDK_BACKPRESSURE_FLOOR";
    public const string BackpressureSevereThreshold = "CAMUNDA_SDK_BACKPRESSURE_SEVERE_THRESHOLD";
    public const string EventualPollDefaultMs = "CAMUNDA_SDK_EVENTUAL_POLL_DEFAULT_MS";
    public const string JobCommandRetryUnfenced = "CAMUNDA_JOB_COMMAND_RETRY_UNFENCED";
    public const string JobCommandRetryLeaseMarginMs = "CAMUNDA_JOB_COMMAND_RETRY_LEASE_MARGIN_MS";
    public const string WorkerTimeout = "CAMUNDA_WORKER_TIMEOUT";
    public const string WorkerMaxConcurrentJobs = "CAMUNDA_WORKER_MAX_CONCURRENT_JOBS";
    public const string WorkerRequestTimeout = "CAMUNDA_WORKER_REQUEST_TIMEOUT";
    public const string WorkerName = "CAMUNDA_WORKER_NAME";
    public const string WorkerStartupJitterMaxSeconds = "CAMUNDA_WORKER_STARTUP_JITTER_MAX_SECONDS";
    public const string MtlsCert = "CAMUNDA_MTLS_CERT";
    public const string MtlsKey = "CAMUNDA_MTLS_KEY";
    public const string MtlsCa = "CAMUNDA_MTLS_CA";
    public const string MtlsCertPath = "CAMUNDA_MTLS_CERT_PATH";
    public const string MtlsKeyPath = "CAMUNDA_MTLS_KEY_PATH";
    public const string MtlsCaPath = "CAMUNDA_MTLS_CA_PATH";
    public const string MtlsKeyPassphrase = "CAMUNDA_MTLS_KEY_PASSPHRASE";
    public const string MtlsRevocationMode = "CAMUNDA_MTLS_REVOCATION_MODE";
}

/// <summary>Primitive type of a configuration value (for parsing / validation).</summary>
internal enum ConfigValueType
{
    String,
    Int,
    SignedInt,
    Bool,
    Enum,
}

/// <summary>
/// Describes a single configuration key. The schema is the single source of truth for
/// each key's default value, canonical env-var name, legacy aliases, and
/// <c>IConfiguration</c> binding paths.
/// </summary>
internal sealed class ConfigKeyDescriptor
{
    /// <summary>Canonical <c>CAMUNDA_*</c> environment variable name.</summary>
    public required string EnvVar { get; init; }

    public ConfigValueType Type { get; init; } = ConfigValueType.String;

    /// <summary>Default value in canonical string form; <c>null</c> when the key has no default.</summary>
    public string? Default { get; init; }

    /// <summary>Allowed values for <see cref="ConfigValueType.Enum"/> keys.</summary>
    public string[]? Choices { get; init; }

    /// <summary>Legacy env-var names accepted as fallbacks when the canonical key is unset.</summary>
    public string[] Aliases { get; init; } = [];

    /// <summary>PascalCase <c>IConfiguration</c> binding paths that map to this key.</summary>
    public string[] ConfigPaths { get; init; } = [];

    /// <summary>Whether the value must be redacted in logs / diagnostics.</summary>
    public bool Secret { get; init; }

    public string? Doc { get; init; }
}

/// <summary>
/// The canonical configuration schema. Every default value, alias, and
/// <c>IConfiguration</c> binding path is declared exactly once here; the hydrator and
/// the <see cref="CamundaConfig"/> classes derive from it rather than restating literals.
/// Mirrors the JS SDK's <c>SCHEMA</c> (see camunda/orchestration-cluster-api-js#145).
/// </summary>
internal static class ConfigSchema
{
    public static readonly IReadOnlyList<ConfigKeyDescriptor> All =
    [
        new() { EnvVar = ConfigKeys.RestAddress, Default = "http://localhost:8080/v2", Aliases = ["ZEEBE_REST_ADDRESS"], ConfigPaths = ["RestAddress"], Doc = "Base REST endpoint address." },
        new() { EnvVar = ConfigKeys.RestAddressExact, Type = ConfigValueType.Bool, Default = "false", ConfigPaths = ["RestAddressExact"], Doc = "When true, use RestAddress exactly as provided and skip the automatic /v2 suffix (for gateway-fronted deployments)." },
        new() { EnvVar = ConfigKeys.TokenAudience, Default = "zeebe.camunda.io", ConfigPaths = ["TokenAudience"], Doc = "Token audience for OAuth flows." },
        new() { EnvVar = ConfigKeys.DefaultTenantId, Default = "<default>", ConfigPaths = ["DefaultTenantId"], Doc = "Default tenant id applied when none is provided." },
        new() { EnvVar = ConfigKeys.TenantIds, ConfigPaths = ["TenantIds"], Doc = "Comma-separated tenant ids job workers activate for; overrides the single default tenant id." },
        new() { EnvVar = ConfigKeys.AuthStrategy, Type = ConfigValueType.Enum, Choices = ["NONE", "OAUTH", "BASIC", "BEARER"], Default = "NONE", ConfigPaths = ["Auth:Strategy"], Doc = "Authentication strategy." },
        new() { EnvVar = ConfigKeys.ClientId, ConfigPaths = ["Auth:ClientId", "OAuth:ClientId"], Doc = "OAuth client id (required when strategy is OAUTH)." },
        new() { EnvVar = ConfigKeys.ClientSecret, Secret = true, ConfigPaths = ["Auth:ClientSecret", "OAuth:ClientSecret"], Doc = "OAuth client secret (required when strategy is OAUTH)." },
        new() { EnvVar = ConfigKeys.BasicAuthUsername, ConfigPaths = ["Auth:BasicUsername"], Doc = "Basic auth username (required when strategy is BASIC)." },
        new() { EnvVar = ConfigKeys.BasicAuthPassword, Secret = true, ConfigPaths = ["Auth:BasicPassword"], Doc = "Basic auth password (required when strategy is BASIC)." },
        new() { EnvVar = ConfigKeys.BearerToken, Secret = true, ConfigPaths = ["Auth:BearerToken"], Doc = "Static bearer token sent as Authorization: Bearer <token> (required when strategy is BEARER; selects BEARER when the strategy is unset and OAuth is not configured)." },
        new() { EnvVar = ConfigKeys.OAuthUrl, Default = "https://login.cloud.camunda.io/oauth/token", ConfigPaths = ["OAuth:Url"], Doc = "OAuth token URL." },
        new() { EnvVar = ConfigKeys.OAuthGrantType, Default = "client_credentials", ConfigPaths = ["OAuth:GrantType"], Doc = "OAuth grant type." },
        new() { EnvVar = ConfigKeys.OAuthScope, ConfigPaths = ["OAuth:Scope"], Doc = "Optional OAuth scope." },
        new() { EnvVar = ConfigKeys.OAuthCacheDir, Doc = "Directory for disk caching OAuth tokens." },
        new() { EnvVar = ConfigKeys.OAuthTimeoutMs, Type = ConfigValueType.Int, Default = "5000", ConfigPaths = ["OAuth:TimeoutMs"], Doc = "Timeout in ms for OAuth token fetch." },
        new() { EnvVar = ConfigKeys.OAuthRetryMax, Type = ConfigValueType.Int, Default = "5", ConfigPaths = ["OAuth:RetryMax"], Doc = "Maximum OAuth token fetch attempts." },
        new() { EnvVar = ConfigKeys.OAuthRetryBaseDelayMs, Type = ConfigValueType.Int, Default = "1000", ConfigPaths = ["OAuth:RetryBaseDelayMs"], Doc = "Base delay (ms) for OAuth retry backoff." },
        new() { EnvVar = ConfigKeys.LogLevel, Default = "error", ConfigPaths = ["LogLevel"], Doc = "SDK log level." },
        new() { EnvVar = ConfigKeys.UserAgent, ConfigPaths = ["UserAgent"], Doc = "Application user agent appended after the SDK identifier (camunda-orchestration-sdk-csharp/<version>) in the User-Agent header." },
        new() { EnvVar = ConfigKeys.Validation, Default = "req:none,res:none", ConfigPaths = ["Validation"], Doc = "Validation mini-language controlling req/res modes." },
        new() { EnvVar = ConfigKeys.HttpRetryMaxAttempts, Type = ConfigValueType.Int, Default = Contract("call.maxAttempts"), ConfigPaths = ["HttpRetry:MaxAttempts"], Doc = "Maximum total HTTP attempts for transient failures." },
        new() { EnvVar = ConfigKeys.HttpRetryBaseDelayMs, Type = ConfigValueType.Int, Default = Contract("call.retryBaseMs"), ConfigPaths = ["HttpRetry:BaseDelayMs"], Doc = "Base delay (ms) for HTTP retry backoff." },
        new() { EnvVar = ConfigKeys.HttpRetryMaxDelayMs, Type = ConfigValueType.Int, Default = Contract("call.retryMaxMs"), ConfigPaths = ["HttpRetry:MaxDelayMs"], Doc = "Maximum delay cap (ms) for HTTP retry backoff." },
        new() { EnvVar = ConfigKeys.RetryUnknownOutcome, Type = ConfigValueType.Bool, Default = Contract("call.retryUnknownOutcome"), ConfigPaths = ["HttpRetry:RetryUnknownOutcome"], Doc = "When true, resend non-idempotent calls (createProcessInstance) after an unknown outcome (500/502/504, timeout or reset after send) within the retry budget. Off by default: such a failure raises OutcomeUnknownException." },
        new() { EnvVar = ConfigKeys.InitiationRetryBackpressure, Type = ConfigValueType.Bool, Default = Contract("initiation.retryBackpressure"), ConfigPaths = ["HttpRetry:RetryInitiationBackpressure"], Doc = "When true, retry initiating calls (createProcessInstance, createDeployment, publishMessage, broadcastSignal) answered 429/503 with the HTTP retry backoff and budget. Off by default: such a call is sent once and raises BackpressureException." },
        new() { EnvVar = ConfigKeys.InitiationMaxInFlight, Type = ConfigValueType.Int, Default = Contract("initiation.maxInFlight"), ConfigPaths = ["Initiation:MaxInFlight"], Doc = "Optional cap on initiating calls (createProcessInstance, createDeployment, publishMessage, broadcastSignal) in flight from this client. 0 or an invalid value: no cap." },
        new() { EnvVar = ConfigKeys.InitiationOverflow, Type = ConfigValueType.Enum, Choices = ["FAIL_FAST", "BLOCK"], Default = Contract("initiation.overflow"), ConfigPaths = ["Initiation:Overflow"], Doc = "An initiating call over the initiation cap: FAIL_FAST raises BackpressureException at once, BLOCK waits for a free slot up to CAMUNDA_SDK_INITIATION_MAX_WAIT_MS. An unknown value means FAIL_FAST." },
        new() { EnvVar = ConfigKeys.InitiationMaxWaitMs, Type = ConfigValueType.Int, Default = Contract("initiation.maxWaitMs"), ConfigPaths = ["Initiation:MaxWaitMs"], Doc = "With BLOCK overflow, how long (ms) an initiating call over the cap waits for a slot before it raises BackpressureException. An invalid value means 0." },
        new() { EnvVar = ConfigKeys.HttpMaxInFlight, Type = ConfigValueType.Int, Default = "256", ConfigPaths = ["Transport:MaxInFlight"], Doc = "Transport pool cap: REST requests admitted in flight at once (1..10000). The HTTP connection pool is sized from it, so no admitted request waits inside the HTTP library." },
        new() { EnvVar = ConfigKeys.HttpOverflow, Type = ConfigValueType.Enum, Choices = ["BLOCK", "FAIL_FAST"], Default = "BLOCK", ConfigPaths = ["Transport:Overflow"], Doc = "A REST request over the transport pool cap: BLOCK waits for a free slot up to CAMUNDA_SDK_HTTP_MAX_WAIT_MS, FAIL_FAST raises TransportPoolExhaustedException at once." },
        new() { EnvVar = ConfigKeys.HttpMaxWaitMs, Type = ConfigValueType.Int, Default = "30000", ConfigPaths = ["Transport:MaxWaitMs"], Doc = "With BLOCK overflow, how long (ms) a request over the cap waits for a slot before it raises TransportPoolExhaustedException." },
        new() { EnvVar = ConfigKeys.BackpressureProfile, Type = ConfigValueType.Enum, Choices = ["BALANCED", "CONSERVATIVE", "AGGRESSIVE", "LEGACY"], Default = "BALANCED", ConfigPaths = ["Backpressure:Profile"], Doc = "Preset profile for backpressure tuning." },
        new() { EnvVar = ConfigKeys.BackpressureInitialMax, Type = ConfigValueType.Int, Default = "16", ConfigPaths = ["Backpressure:InitialMax"], Doc = "Initial bootstrap concurrency cap." },
        new() { EnvVar = ConfigKeys.BackpressureSoftFactor, Type = ConfigValueType.Int, Default = "70", ConfigPaths = ["Backpressure:SoftFactor"], Doc = "Percentage multiplier on soft backpressure (e.g. 70 => 0.7x)." },
        new() { EnvVar = ConfigKeys.BackpressureSevereFactor, Type = ConfigValueType.Int, Default = "50", ConfigPaths = ["Backpressure:SevereFactor"], Doc = "Percentage multiplier on severe backpressure (e.g. 50 => 0.5x)." },
        new() { EnvVar = ConfigKeys.BackpressureRecoveryIntervalMs, Type = ConfigValueType.Int, Default = "1000", ConfigPaths = ["Backpressure:RecoveryIntervalMs"], Doc = "Interval (ms) between passive recovery checks." },
        new() { EnvVar = ConfigKeys.BackpressureRecoveryStep, Type = ConfigValueType.Int, Default = "1", ConfigPaths = ["Backpressure:RecoveryStep"], Doc = "Permits regained per recovery interval." },
        new() { EnvVar = ConfigKeys.BackpressureDecayQuietMs, Type = ConfigValueType.Int, Default = "2000", ConfigPaths = ["Backpressure:DecayQuietMs"], Doc = "Quiet period (ms) required to downgrade severity." },
        new() { EnvVar = ConfigKeys.BackpressureFloor, Type = ConfigValueType.Int, Default = "1", ConfigPaths = ["Backpressure:Floor"], Doc = "Minimum floor concurrency when degraded." },
        new() { EnvVar = ConfigKeys.BackpressureSevereThreshold, Type = ConfigValueType.Int, Default = "3", ConfigPaths = ["Backpressure:SevereThreshold"], Doc = "Consecutive events required to enter severe state." },
        new() { EnvVar = ConfigKeys.EventualPollDefaultMs, Type = ConfigValueType.Int, Default = "500", ConfigPaths = ["Eventual:PollDefaultMs"], Doc = "Default poll interval (ms) for eventually consistent endpoints." },
        new() { EnvVar = ConfigKeys.JobCommandRetryUnfenced, Type = ConfigValueType.Enum, Choices = ["off", "within-lease"], Default = Contract("jobCommandRetry.unfencedFailAndError"), ConfigPaths = ["JobCommandRetry:UnfencedFailAndError"], Doc = "Retry of failJob/throwError without a job lease token after an unknown outcome: off (never) or within-lease (until the job deadline minus the lease margin)." },
        new() { EnvVar = ConfigKeys.JobCommandRetryLeaseMarginMs, Type = ConfigValueType.Int, Default = Contract("jobCommandRetry.leaseMarginMs"), ConfigPaths = ["JobCommandRetry:LeaseMarginMs"], Doc = "Margin (ms) before the job deadline at which within-lease retries of unfenced failJob/throwError stop." },
        new() { EnvVar = ConfigKeys.WorkerTimeout, Type = ConfigValueType.Int, ConfigPaths = ["Worker:Timeout"], Doc = "Default job timeout (ms) for all workers." },
        new() { EnvVar = ConfigKeys.WorkerMaxConcurrentJobs, Type = ConfigValueType.Int, ConfigPaths = ["Worker:MaxConcurrentJobs"], Doc = "Default max parallel jobs for all workers." },
        new() { EnvVar = ConfigKeys.WorkerRequestTimeout, Type = ConfigValueType.SignedInt, ConfigPaths = ["Worker:RequestTimeout"], Doc = "Default long-poll timeout (ms) for all workers; a negative value disables long polling." },
        new() { EnvVar = ConfigKeys.WorkerName, ConfigPaths = ["Worker:Name"], Doc = "Default worker name for all workers." },
        new() { EnvVar = ConfigKeys.WorkerStartupJitterMaxSeconds, Type = ConfigValueType.Int, ConfigPaths = ["Worker:StartupJitterMaxSeconds"], Doc = "Default startup jitter (seconds) for all workers." },
        new() { EnvVar = ConfigKeys.MtlsCert, Doc = "Inline PEM client certificate." },
        new() { EnvVar = ConfigKeys.MtlsKey, Secret = true, Doc = "Inline PEM client private key." },
        new() { EnvVar = ConfigKeys.MtlsCa, Doc = "Inline PEM CA bundle." },
        new() { EnvVar = ConfigKeys.MtlsCertPath, Doc = "Path to client certificate (PEM)." },
        new() { EnvVar = ConfigKeys.MtlsKeyPath, Doc = "Path to client private key (PEM)." },
        new() { EnvVar = ConfigKeys.MtlsCaPath, Doc = "Path to CA certificate bundle (PEM)." },
        new() { EnvVar = ConfigKeys.MtlsKeyPassphrase, Secret = true, Doc = "Optional passphrase for encrypted private key." },
        new() { EnvVar = ConfigKeys.MtlsRevocationMode, Type = ConfigValueType.Enum, Choices = ["nocheck", "online", "offline"], Default = "nocheck", Doc = "Revocation checking for server chains validated against the custom CA: nocheck (default; private CAs without CRL/OCSP keep working), online or offline (opt-in)." },
    ];

    /// <summary>The contract's default for <paramref name="key"/> in canonical string form, so it is never restated here.</summary>
    private static string Contract(string key) => ContractConfig.Default(key) switch
    {
        bool b => b ? "true" : "false",
        int i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "Fail_Fast" => "FAIL_FAST",
        "Off" => "off",
        var other => throw new InvalidOperationException($"No canonical form for the contract default '{other}' of '{key}'."),
    };

    private static readonly Dictionary<string, ConfigKeyDescriptor> ByEnvVar =
        All.ToDictionary(d => d.EnvVar, StringComparer.Ordinal);

    /// <summary>Env-var name → canonical default string, for every key that declares a default.</summary>
    public static readonly IReadOnlyDictionary<string, string> Defaults =
        All.Where(d => d.Default != null).ToDictionary(d => d.EnvVar, d => d.Default!, StringComparer.Ordinal);

    /// <summary><c>IConfiguration</c> binding path → canonical env-var name (case-insensitive).</summary>
    public static readonly IReadOnlyDictionary<string, string> ConfigKeyMap =
        All.SelectMany(d => d.ConfigPaths.Select(p => (Path: p, d.EnvVar)))
           .ToDictionary(x => x.Path, x => x.EnvVar, StringComparer.OrdinalIgnoreCase);

    /// <summary>Env-var names whose values must be redacted.</summary>
    public static readonly IReadOnlySet<string> SecretKeys =
        All.Where(d => d.Secret).Select(d => d.EnvVar).ToHashSet(StringComparer.Ordinal);

    /// <summary>All canonical env-var names.</summary>
    public static readonly IReadOnlyList<string> AllEnvVars = All.Select(d => d.EnvVar).ToList();

    /// <summary>(legacy alias → canonical env-var) pairs declared in the schema.</summary>
    public static readonly IReadOnlyList<(string Alias, string EnvVar)> Aliases =
        All.SelectMany(d => d.Aliases.Select(a => (Alias: a, d.EnvVar))).ToList();

    private static string RequireDefault(string envVar)
    {
        if (ByEnvVar.TryGetValue(envVar, out var d) && d.Default != null)
            return d.Default;
        throw new InvalidOperationException($"No schema default declared for '{envVar}'.");
    }

    /// <summary>Schema default for a string key.</summary>
    public static string StringDefault(string envVar) => RequireDefault(envVar);

    /// <summary>Schema default for an integer key.</summary>
    public static int IntDefault(string envVar) =>
        int.Parse(RequireDefault(envVar), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Schema default for a boolean key.</summary>
    public static bool BoolDefault(string envVar) =>
        RequireDefault(envVar).Trim().ToLowerInvariant() is "true" or "1" or "yes" or "on";
}
