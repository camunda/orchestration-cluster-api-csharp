using Camunda.Orchestration.Sdk.Contract;
using Microsoft.Extensions.Configuration;

namespace Camunda.Orchestration.Sdk;

/// <summary>
/// Configuration hydration errors.
/// </summary>
public enum ConfigErrorCode
{
    MissingRequired,
    InvalidEnum,
    InvalidBoolean,
    InvalidInteger,
    InvalidValidationSyntax
}

public sealed class ConfigErrorDetail
{
    public string? Key { get; init; }
    public ConfigErrorCode Code { get; init; }
    public required string Message { get; init; }
}

/// <summary>
/// Thrown when configuration hydration encounters validation errors.
/// </summary>
public sealed class CamundaConfigurationException : Exception
{
    public IReadOnlyList<ConfigErrorDetail> Errors { get; }

    public CamundaConfigurationException(IReadOnlyList<ConfigErrorDetail> errors)
        : base(string.Join(Environment.NewLine,
            errors.Select(e => $"{e.Code}{(e.Key != null ? $"({e.Key})" : "")}: {e.Message}")))
    {
        Errors = errors;
    }
}

/// <summary>
/// Hydrates a <see cref="CamundaConfig"/> from environment variables and overrides.
/// Mirrors the JS SDK's hydrateConfig function.
/// </summary>
public static class ConfigurationHydrator
{
    // Defaults are derived from the single-source ConfigSchema.
    private static readonly IReadOnlyDictionary<string, string> Defaults = ConfigSchema.Defaults;

    /// <summary>
    /// Hydrate configuration from environment and optional overrides.
    /// </summary>
    public static CamundaConfig Hydrate(
        Dictionary<string, string?>? env = null,
        Dictionary<string, string>? overrides = null,
        IConfiguration? configuration = null)
    {
        var errors = new List<ConfigErrorDetail>();
        var rawMap = new Dictionary<string, string>();

        // Build merged input: env → override (override wins)
        var input = new Dictionary<string, string>();
        if (env != null)
        {
            foreach (var (k, v) in env)
            {
                var trimmed = v?.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                    input[k] = trimmed;
            }
        }
        else
        {
            // Read every schema key (and its legacy aliases) from the actual environment.
            foreach (var key in ConfigSchema.AllEnvVars)
            {
                var trimmed = Environment.GetEnvironmentVariable(key)?.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                    input[key] = trimmed;
            }
            foreach (var (alias, _) in ConfigSchema.Aliases)
            {
                var trimmed = Environment.GetEnvironmentVariable(alias)?.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                    input[alias] = trimmed;
            }
        }

        if (overrides != null)
        {
            foreach (var (k, v) in overrides)
                input[k] = v;
        }

        // IConfiguration section (appsettings.json etc.) — between env and overrides in precedence
        if (configuration != null)
        {
            var configValues = ExtractFromConfiguration((IConfiguration)configuration);
            foreach (var (k, v) in configValues)
            {
                // Configuration wins over env vars but loses to explicit overrides
                if (overrides == null || !overrides.ContainsKey(k))
                    input[k] = v;
            }
        }

        // Aliases: accept schema-declared legacy env-var names when the canonical key is unset.
        foreach (var (alias, envVar) in ConfigSchema.Aliases)
        {
            if (!input.ContainsKey(envVar) && input.TryGetValue(alias, out var aliasVal))
                input[envVar] = aliasVal;
        }

        // Fill defaults for missing keys
        foreach (var (k, def) in Defaults)
        {
            if (!input.ContainsKey(k) && def.Length > 0)
                rawMap[k] = def;
            else if (input.TryGetValue(k, out var v))
                rawMap[k] = v;
        }

        // Copy extra keys
        foreach (var k in input.Keys)
        {
            if (!rawMap.ContainsKey(k))
                rawMap[k] = input[k];
        }

        // Auth strategy inference
        var userSetStrategy = input.ContainsKey(ConfigKeys.AuthStrategy);
        if (!userSetStrategy &&
            rawMap.GetValueOrDefault(ConfigKeys.AuthStrategy) == "NONE" &&
            !string.IsNullOrEmpty(rawMap.GetValueOrDefault(ConfigKeys.OAuthUrl)) &&
            !string.IsNullOrEmpty(rawMap.GetValueOrDefault(ConfigKeys.ClientId)) &&
            !string.IsNullOrEmpty(rawMap.GetValueOrDefault(ConfigKeys.ClientSecret)))
        {
            rawMap[ConfigKeys.AuthStrategy] = "OAUTH";
        }
        else if (!userSetStrategy &&
            rawMap.GetValueOrDefault(ConfigKeys.AuthStrategy) == "NONE" &&
            !string.IsNullOrEmpty(rawMap.GetValueOrDefault(ConfigKeys.BearerToken)))
        {
            // Only a static bearer token is configured: select BEARER. OAuth detection above
            // keeps precedence.
            rawMap[ConfigKeys.AuthStrategy] = "BEARER";
        }

        // Validate auth strategy
        var authStrategyRaw = rawMap.GetValueOrDefault(ConfigKeys.AuthStrategy, "NONE")!.Trim().ToUpperInvariant();
        if (!Enum.TryParse<AuthStrategy>(authStrategyRaw, true, out var authStrategy))
        {
            errors.Add(new ConfigErrorDetail
            {
                Code = ConfigErrorCode.InvalidEnum,
                Key = ConfigKeys.AuthStrategy,
                Message = $"Invalid auth strategy '{authStrategyRaw}'. Expected NONE|OAUTH|BASIC|BEARER."
            });
            authStrategy = AuthStrategy.None;
        }

        // Validate conditional requirements
        if (authStrategy == AuthStrategy.OAuth)
        {
            var missing = new List<string>();
            if (string.IsNullOrEmpty(rawMap.GetValueOrDefault(ConfigKeys.ClientId)))
                missing.Add(ConfigKeys.ClientId);
            if (string.IsNullOrEmpty(rawMap.GetValueOrDefault(ConfigKeys.ClientSecret)))
                missing.Add(ConfigKeys.ClientSecret);
            if (string.IsNullOrEmpty(rawMap.GetValueOrDefault(ConfigKeys.OAuthUrl)))
                missing.Add(ConfigKeys.OAuthUrl);
            if (missing.Count > 0)
            {
                errors.Add(new ConfigErrorDetail
                {
                    Code = ConfigErrorCode.MissingRequired,
                    Message = $"Missing required configuration for OAUTH: {string.Join(", ", missing)}"
                });
            }
        }
        else if (authStrategy == AuthStrategy.Basic)
        {
            var missing = new List<string>();
            if (string.IsNullOrEmpty(rawMap.GetValueOrDefault(ConfigKeys.BasicAuthUsername)))
                missing.Add(ConfigKeys.BasicAuthUsername);
            if (string.IsNullOrEmpty(rawMap.GetValueOrDefault(ConfigKeys.BasicAuthPassword)))
                missing.Add(ConfigKeys.BasicAuthPassword);
            if (missing.Count > 0)
            {
                errors.Add(new ConfigErrorDetail
                {
                    Code = ConfigErrorCode.MissingRequired,
                    Message = $"Missing required configuration for BASIC: {string.Join(", ", missing)}"
                });
            }
        }
        else if (authStrategy == AuthStrategy.Bearer)
        {
            if (string.IsNullOrWhiteSpace(rawMap.GetValueOrDefault(ConfigKeys.BearerToken)))
            {
                errors.Add(new ConfigErrorDetail
                {
                    Code = ConfigErrorCode.MissingRequired,
                    Key = ConfigKeys.BearerToken,
                    Message = $"Missing required configuration for BEARER: {ConfigKeys.BearerToken}"
                });
            }
        }

        // TLS / mTLS validation.
        // CA-only is valid (trust a self-signed server cert without client identity).
        // Client cert and key must come as a pair.
        // A passphrase without a client key is invalid.
        var mtlsCertProvided = !string.IsNullOrEmpty(rawMap.GetValueOrDefault(ConfigKeys.MtlsCert))
                            || !string.IsNullOrEmpty(rawMap.GetValueOrDefault(ConfigKeys.MtlsCertPath));
        var mtlsKeyProvided = !string.IsNullOrEmpty(rawMap.GetValueOrDefault(ConfigKeys.MtlsKey))
                           || !string.IsNullOrEmpty(rawMap.GetValueOrDefault(ConfigKeys.MtlsKeyPath));
        if (mtlsCertProvided != mtlsKeyProvided)
        {
            errors.Add(new ConfigErrorDetail
            {
                Code = ConfigErrorCode.MissingRequired,
                Message = "Incomplete mTLS configuration: both certificate "
                    + "(CAMUNDA_MTLS_CERT or CAMUNDA_MTLS_CERT_PATH) and key "
                    + "(CAMUNDA_MTLS_KEY or CAMUNDA_MTLS_KEY_PATH) must be provided together."
            });
        }
        if (!string.IsNullOrEmpty(rawMap.GetValueOrDefault(ConfigKeys.MtlsKeyPassphrase)) && !mtlsKeyProvided)
        {
            errors.Add(new ConfigErrorDetail
            {
                Code = ConfigErrorCode.MissingRequired,
                Message = "CAMUNDA_MTLS_KEY_PASSPHRASE is set but no client key was provided."
            });
        }
        var hasTls = mtlsCertProvided || mtlsKeyProvided
            || !string.IsNullOrEmpty(rawMap.GetValueOrDefault(ConfigKeys.MtlsCa))
            || !string.IsNullOrEmpty(rawMap.GetValueOrDefault(ConfigKeys.MtlsCaPath));

        // Validate integers. Unsigned + invariant to match the contract in the error
        // message: rejects signs, digit separators, and decimals. Leading/trailing
        // whitespace is trimmed first (env values are already trimmed at ingest).
        int ParseInt(string key, int fallback)
        {
            var raw = rawMap.GetValueOrDefault(key, fallback.ToString(System.Globalization.CultureInfo.InvariantCulture))!;
            if (int.TryParse(raw.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var val))
                return val;
            errors.Add(new ConfigErrorDetail
            {
                Code = ConfigErrorCode.InvalidInteger,
                Key = key,
                Message = $"Invalid integer '{raw}'. Only unsigned base-10 integers allowed."
            });
            return fallback;
        }

        // Signed integer parse (invariant) for keys documented to accept negatives,
        // e.g. CAMUNDA_WORKER_REQUEST_TIMEOUT (negative = long polling disabled).
        int ParseSignedInt(string key, int fallback)
        {
            var raw = rawMap.GetValueOrDefault(key, fallback.ToString(System.Globalization.CultureInfo.InvariantCulture))!;
            if (int.TryParse(raw.Trim(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var val))
                return val;
            errors.Add(new ConfigErrorDetail
            {
                Code = ConfigErrorCode.InvalidInteger,
                Key = key,
                Message = $"Invalid integer '{raw}'. Only base-10 integers (optionally negative) allowed."
            });
            return fallback;
        }

        // Parse an integer key using its schema default as the fallback (no literal duplication).
        int ParseSchemaInt(string key) => ParseInt(key, ConfigSchema.IntDefault(key));

        // Parse a boolean key. Accepts true/false, 1/0, yes/no, on/off (case-insensitive);
        // anything else is an InvalidBoolean error.
        bool ParseBool(string key, bool fallback)
        {
            var raw = rawMap.GetValueOrDefault(key);
            if (raw == null)
                return fallback;
            switch (raw.Trim().ToLowerInvariant())
            {
                case "true" or "1" or "yes" or "on":
                    return true;
                case "false" or "0" or "no" or "off":
                    return false;
                default:
                    errors.Add(new ConfigErrorDetail
                    {
                        Code = ConfigErrorCode.InvalidBoolean,
                        Key = key,
                        Message = $"Invalid boolean '{raw}'. Expected true|false (also 1|0, yes|no, on|off)."
                    });
                    return fallback;
            }
        }

        // Parse a boolean key using its schema default as the fallback.
        bool ParseSchemaBool(string key) => ParseBool(key, ConfigSchema.BoolDefault(key));

        // Parse validation
        var validation = ParseValidation(rawMap.GetValueOrDefault(ConfigKeys.Validation, ConfigSchema.StringDefault(ConfigKeys.Validation))!, errors);

        // Eagerly parse all integer config values so errors are collected before the check
        var retryMaxAttempts = ParseSchemaInt(ConfigKeys.HttpRetryMaxAttempts);
        var retryBaseDelayMs = ParseSchemaInt(ConfigKeys.HttpRetryBaseDelayMs);
        var retryMaxDelayMs = ParseSchemaInt(ConfigKeys.HttpRetryMaxDelayMs);
        var bpInitialMax = ParseSchemaInt(ConfigKeys.BackpressureInitialMax);
        var bpSoftFactor = ParseSchemaInt(ConfigKeys.BackpressureSoftFactor);
        var bpSevereFactor = ParseSchemaInt(ConfigKeys.BackpressureSevereFactor);
        var bpRecoveryIntervalMs = ParseSchemaInt(ConfigKeys.BackpressureRecoveryIntervalMs);
        var bpRecoveryStep = ParseSchemaInt(ConfigKeys.BackpressureRecoveryStep);
        var bpDecayQuietMs = ParseSchemaInt(ConfigKeys.BackpressureDecayQuietMs);
        var bpFloor = ParseSchemaInt(ConfigKeys.BackpressureFloor);
        var bpSevereThreshold = ParseSchemaInt(ConfigKeys.BackpressureSevereThreshold);
        var oauthTimeoutMs = ParseSchemaInt(ConfigKeys.OAuthTimeoutMs);
        var oauthRetryMax = ParseSchemaInt(ConfigKeys.OAuthRetryMax);
        var oauthRetryBaseDelayMs = ParseSchemaInt(ConfigKeys.OAuthRetryBaseDelayMs);
        var eventualPollDefaultMs = ParseSchemaInt(ConfigKeys.EventualPollDefaultMs);
        var jobCommandLeaseMarginMs = ParseSchemaInt(ConfigKeys.JobCommandRetryLeaseMarginMs);
        var httpMaxInFlight = ParseSchemaInt(ConfigKeys.HttpMaxInFlight);
        if (httpMaxInFlight < 1)
        {
            errors.Add(new ConfigErrorDetail
            {
                Code = ConfigErrorCode.InvalidInteger,
                Key = ConfigKeys.HttpMaxInFlight,
                Message = $"Invalid value '{httpMaxInFlight}'. The transport pool cap must be at least 1.",
            });
        }
        var httpMaxWaitMs = ParseSchemaInt(ConfigKeys.HttpMaxWaitMs);

        if (jobCommandLeaseMarginMs < 0)
        {
            errors.Add(new ConfigErrorDetail
            {
                Code = ConfigErrorCode.InvalidInteger,
                Key = ConfigKeys.JobCommandRetryLeaseMarginMs,
                Message = $"Invalid value '{jobCommandLeaseMarginMs}'. Expected an integer >= 0.",
            });
            jobCommandLeaseMarginMs = 0;
        }

        // Job-command retry of unfenced failJob/throwError after an unknown outcome (#584).
        var unfencedRaw = rawMap.GetValueOrDefault(ConfigKeys.JobCommandRetryUnfenced,
            ConfigSchema.StringDefault(ConfigKeys.JobCommandRetryUnfenced))!.Trim().ToLowerInvariant();
        var unfenced = UnfencedJobCommandRetry.Off;
        switch (unfencedRaw)
        {
            case "off":
                break;
            case "within-lease":
                unfenced = UnfencedJobCommandRetry.WithinLease;
                break;
            default:
                errors.Add(new ConfigErrorDetail
                {
                    Code = ConfigErrorCode.InvalidEnum,
                    Key = ConfigKeys.JobCommandRetryUnfenced,
                    Message = $"Invalid value '{unfencedRaw}'. Expected one of: off, within-lease.",
                });
                break;
        }

        // Transport pool overflow (transport.pool-overflow).
        var overflowRaw = rawMap.GetValueOrDefault(ConfigKeys.HttpOverflow,
            ConfigSchema.StringDefault(ConfigKeys.HttpOverflow))!.Trim().ToUpperInvariant().Replace('-', '_');
        var httpOverflow = TransportOverflow.Block;
        switch (overflowRaw)
        {
            case "BLOCK":
                break;
            case "FAIL_FAST":
                httpOverflow = TransportOverflow.FailFast;
                break;
            default:
                errors.Add(new ConfigErrorDetail
                {
                    Code = ConfigErrorCode.InvalidEnum,
                    Key = ConfigKeys.HttpOverflow,
                    Message = $"Invalid value '{overflowRaw}'. Expected one of: BLOCK, FAIL_FAST.",
                });
                break;
        }

        // Opt-in TLS revocation checking (#636). Default nocheck keeps private CAs working.
        var revocationRaw = rawMap.GetValueOrDefault(ConfigKeys.MtlsRevocationMode,
            ConfigSchema.StringDefault(ConfigKeys.MtlsRevocationMode))!.Trim().ToLowerInvariant();
        var revocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
        switch (revocationRaw)
        {
            case "nocheck":
                break;
            case "online":
                revocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.Online;
                break;
            case "offline":
                revocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.Offline;
                break;
            default:
                errors.Add(new ConfigErrorDetail
                {
                    Code = ConfigErrorCode.InvalidEnum,
                    Key = ConfigKeys.MtlsRevocationMode,
                    Message = $"Invalid value '{revocationRaw}'. Expected one of: nocheck, online, offline.",
                });
                break;
        }

        // Whether to use RestAddress verbatim (skip the automatic /v2 suffix).
        var restAddressExact = ParseSchemaBool(ConfigKeys.RestAddressExact);
        var retryUnknownOutcome = ParseSchemaBool(ConfigKeys.RetryUnknownOutcome);
        var retryInitiationBackpressure = ParseSchemaBool(ConfigKeys.InitiationRetryBackpressure);

        // The initiation limiter's keys follow the contract's own (lenient) parsing rules.
        object ResolveContract(string contractKey, string key) =>
            ContractConfig.Resolve(contractKey, rawMap.GetValueOrDefault(key));
        var initiation = new InitiationConfig
        {
            MaxInFlight = (int)ResolveContract("initiation.maxInFlight", ConfigKeys.InitiationMaxInFlight),
            Overflow = ResolveContract("initiation.overflow", ConfigKeys.InitiationOverflow) is "Block"
                ? InitiationOverflowMode.Block
                : InitiationOverflowMode.FailFast,
            MaxWaitMs = (int)ResolveContract("initiation.maxWaitMs", ConfigKeys.InitiationMaxWaitMs),
        };

        // Parse optional worker defaults
        int? workerTimeout = rawMap.ContainsKey(ConfigKeys.WorkerTimeout)
            ? ParseInt(ConfigKeys.WorkerTimeout, 0)
            : null;
        int? workerMaxConcurrent = rawMap.ContainsKey(ConfigKeys.WorkerMaxConcurrentJobs)
            ? ParseInt(ConfigKeys.WorkerMaxConcurrentJobs, 0)
            : null;
        int? workerRequestTimeout = rawMap.ContainsKey(ConfigKeys.WorkerRequestTimeout)
            ? ParseSignedInt(ConfigKeys.WorkerRequestTimeout, 0)
            : null;
        var workerName = rawMap.GetValueOrDefault(ConfigKeys.WorkerName);
        int? workerJitter = rawMap.ContainsKey(ConfigKeys.WorkerStartupJitterMaxSeconds)
            ? ParseInt(ConfigKeys.WorkerStartupJitterMaxSeconds, 0)
            : null;
        var hasWorkerDefaults = workerTimeout != null || workerMaxConcurrent != null
            || workerRequestTimeout != null || workerName != null || workerJitter != null;

        // Plural tenant ids: comma-separated. Blank entries are dropped, and a value
        // that yields no entries at all is treated as unset (falls back to the
        // singular DefaultTenantId).
        var tenantIds = rawMap.GetValueOrDefault(ConfigKeys.TenantIds)
            ?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (tenantIds is { Length: 0 })
            tenantIds = null;

        if (errors.Count > 0)
            throw new CamundaConfigurationException(errors);

        // Normalize restAddress to /v2, unless the caller opted out via
        // CAMUNDA_REST_ADDRESS_EXACT (e.g. a gateway-fronted deployment whose base
        // path does not follow the /v2 convention).
        var restAddress = rawMap.GetValueOrDefault(ConfigKeys.RestAddress, ConfigSchema.StringDefault(ConfigKeys.RestAddress))!;
        if (!restAddressExact && !string.IsNullOrEmpty(restAddress) && !restAddress.TrimEnd('/').EndsWith("/v2", StringComparison.OrdinalIgnoreCase))
            restAddress = restAddress.TrimEnd('/') + "/v2";

        // Backpressure profile
        var profile = rawMap.GetValueOrDefault(ConfigKeys.BackpressureProfile, ConfigSchema.StringDefault(ConfigKeys.BackpressureProfile))!.Trim().ToUpperInvariant();

        return new CamundaConfig
        {
            RestAddress = restAddress,
            TokenAudience = rawMap.GetValueOrDefault(ConfigKeys.TokenAudience, ConfigSchema.StringDefault(ConfigKeys.TokenAudience))!,
            DefaultTenantId = rawMap.GetValueOrDefault(ConfigKeys.DefaultTenantId, ConfigSchema.StringDefault(ConfigKeys.DefaultTenantId))!,
            TenantIds = tenantIds,
            HttpRetry = new HttpRetryConfig
            {
                MaxAttempts = retryMaxAttempts,
                BaseDelayMs = retryBaseDelayMs,
                MaxDelayMs = retryMaxDelayMs,
                RetryUnknownOutcome = retryUnknownOutcome,
                RetryInitiationBackpressure = retryInitiationBackpressure,
            },
            Transport = new TransportConfig
            {
                MaxInFlight = httpMaxInFlight,
                Overflow = httpOverflow,
                MaxWaitMs = httpMaxWaitMs,
            },
            Initiation = initiation,
            Backpressure = new BackpressureConfig
            {
                Enabled = profile != "LEGACY",
                Profile = profile,
                ObserveOnly = profile == "LEGACY",
                InitialMax = bpInitialMax,
                SoftFactor = Math.Clamp(bpSoftFactor / 100.0, 0.01, 1.0),
                SevereFactor = Math.Clamp(bpSevereFactor / 100.0, 0.01, 1.0),
                RecoveryIntervalMs = bpRecoveryIntervalMs,
                RecoveryStep = bpRecoveryStep,
                DecayQuietMs = bpDecayQuietMs,
                Floor = bpFloor,
                SevereThreshold = bpSevereThreshold,
            },
            OAuth = new OAuthConfig
            {
                ClientId = rawMap.GetValueOrDefault(ConfigKeys.ClientId),
                ClientSecret = rawMap.GetValueOrDefault(ConfigKeys.ClientSecret),
                OAuthUrl = rawMap.GetValueOrDefault(ConfigKeys.OAuthUrl, ConfigSchema.StringDefault(ConfigKeys.OAuthUrl))!,
                GrantType = rawMap.GetValueOrDefault(ConfigKeys.OAuthGrantType, ConfigSchema.StringDefault(ConfigKeys.OAuthGrantType))!,
                Scope = rawMap.GetValueOrDefault(ConfigKeys.OAuthScope),
                TimeoutMs = oauthTimeoutMs,
                Retry = new OAuthRetryConfig
                {
                    Max = oauthRetryMax,
                    BaseDelayMs = oauthRetryBaseDelayMs,
                },
            },
            Auth = new AuthConfig
            {
                Strategy = authStrategy,
                Basic = authStrategy == AuthStrategy.Basic
                    ? new BasicAuthConfig
                    {
                        Username = rawMap.GetValueOrDefault(ConfigKeys.BasicAuthUsername),
                        Password = rawMap.GetValueOrDefault(ConfigKeys.BasicAuthPassword),
                    }
                    : null,
                Bearer = authStrategy == AuthStrategy.Bearer
                    ? new BearerAuthConfig { Token = rawMap.GetValueOrDefault(ConfigKeys.BearerToken)?.Trim() }
                    : null,
            },
            Validation = validation,
            LogLevel = rawMap.GetValueOrDefault(ConfigKeys.LogLevel, ConfigSchema.StringDefault(ConfigKeys.LogLevel))!,
            UserAgent = rawMap.GetValueOrDefault(ConfigKeys.UserAgent),
            Eventual = new EventualConfig
            {
                PollDefaultMs = eventualPollDefaultMs,
            },
            JobCommandRetry = new JobCommandRetryConfig
            {
                UnfencedFailAndError = unfenced,
                LeaseMarginMs = jobCommandLeaseMarginMs,
            },
            WorkerDefaults = hasWorkerDefaults
                ? new WorkerDefaultsConfig
                {
                    JobTimeoutMs = workerTimeout,
                    MaxConcurrentJobs = workerMaxConcurrent,
                    PollTimeoutMs = workerRequestTimeout,
                    WorkerName = workerName,
                    StartupJitterMaxSeconds = workerJitter,
                }
                : null,
            // A non-default revocation mode alone also needs a TLS config, or the opt-in is lost.
            Tls = hasTls || revocationMode != System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck
                ? new TlsConfig
                {
                    Cert = rawMap.GetValueOrDefault(ConfigKeys.MtlsCert),
                    CertPath = rawMap.GetValueOrDefault(ConfigKeys.MtlsCertPath),
                    Key = rawMap.GetValueOrDefault(ConfigKeys.MtlsKey),
                    KeyPath = rawMap.GetValueOrDefault(ConfigKeys.MtlsKeyPath),
                    Ca = rawMap.GetValueOrDefault(ConfigKeys.MtlsCa),
                    CaPath = rawMap.GetValueOrDefault(ConfigKeys.MtlsCaPath),
                    KeyPassphrase = rawMap.GetValueOrDefault(ConfigKeys.MtlsKeyPassphrase),
                    RevocationMode = revocationMode,
                }
                : null,
        };
    }

    private static ValidationConfig ParseValidation(string raw, List<ConfigErrorDetail> errors)
    {
        var val = raw.Trim();
        if (val.Length == 0)
            return new ValidationConfig();

        if (Enum.TryParse<ValidationMode>(val, true, out var single))
            return new ValidationConfig { Request = single, Response = single, Raw = $"req:{val.ToLowerInvariant()},res:{val.ToLowerInvariant()}" };

        var parts = val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var req = ValidationMode.None;
        var res = ValidationMode.None;

        foreach (var part in parts)
        {
            var split = part.Split(':', 2);
            if (split.Length != 2)
            {
                errors.Add(new ConfigErrorDetail
                {
                    Code = ConfigErrorCode.InvalidValidationSyntax,
                    Key = ConfigKeys.Validation,
                    Message = $"Malformed segment '{part}'"
                });
                continue;
            }

            var scope = split[0].Trim().ToLowerInvariant();
            var mode = split[1].Trim().ToLowerInvariant();

            if (scope != "req" && scope != "res")
            {
                errors.Add(new ConfigErrorDetail
                {
                    Code = ConfigErrorCode.InvalidValidationSyntax,
                    Key = ConfigKeys.Validation,
                    Message = $"Unknown scope '{scope}'"
                });
                continue;
            }

            if (!Enum.TryParse<ValidationMode>(mode, true, out var parsed))
            {
                errors.Add(new ConfigErrorDetail
                {
                    Code = ConfigErrorCode.InvalidValidationSyntax,
                    Key = ConfigKeys.Validation,
                    Message = $"Unknown mode '{mode}'"
                });
                continue;
            }

            if (scope == "req")
                req = parsed;
            else
                res = parsed;
        }

        return new ValidationConfig
        {
            Request = req,
            Response = res,
            Raw = $"req:{req.ToString().ToLowerInvariant()},res:{res.ToString().ToLowerInvariant()}",
        };
    }

    /// <summary>
    /// Maps PascalCase <c>IConfiguration</c> keys (from <c>appsettings.json</c>) to canonical
    /// <c>CAMUNDA_*</c> env-var names. Derived from the single-source <see cref="ConfigSchema"/>
    /// (each descriptor's <c>ConfigPaths</c>).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> ConfigKeyMap = ConfigSchema.ConfigKeyMap;

    /// <summary>
    /// Extract configuration values from an <see cref="IConfiguration"/> section,
    /// mapping PascalCase keys to canonical <c>CAMUNDA_*</c> env-var names.
    /// </summary>
    internal static Dictionary<string, string> ExtractFromConfiguration(IConfiguration configuration)
    {
        var result = new Dictionary<string, string>();

        foreach (var (configKey, envKey) in ConfigKeyMap)
        {
            var value = configuration[configKey];
            if (!string.IsNullOrEmpty(value))
            {
                result[envKey] = value;
                continue;
            }

            // A JSON array (e.g. "TenantIds": ["acme", "globex"]) has no scalar value —
            // it binds as children keyed by numeric index. Join those into the canonical
            // comma-separated form the env-var path already uses. Object-shaped sections
            // (non-numeric keys) are left alone: joining them would fabricate a nonsense
            // value for a key that never accepts a list.
            var children = configuration.GetSection(configKey).GetChildren().ToList();
            if (children.Count == 0)
                continue;

            // Parse each index exactly once, invariant and strict: NumberStyles.None
            // rejects signs, separators, and surrounding whitespace, so what counts as
            // an index cannot shift with the ambient culture.
            var indexed = new List<(int Index, string? Value)>(children.Count);
            foreach (var child in children)
            {
                if (!int.TryParse(child.Key, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var index))
                {
                    indexed.Clear();
                    break;
                }
                indexed.Add((index, child.Value));
            }
            if (indexed.Count == 0)
                continue;

            var values = indexed
                .OrderBy(x => x.Index)
                .Select(x => x.Value)
                .Where(v => !string.IsNullOrEmpty(v))
                .ToList();
            if (values.Count > 0)
                result[envKey] = string.Join(',', values);
        }

        return result;
    }

    /// <summary>
    /// Redact a secret value for logging.
    /// </summary>
    public static string RedactSecret(string value)
    {
        if (value.Length <= 4)
            return new string('*', value.Length);
        return new string('*', value.Length - 4) + value[^4..];
    }
}
