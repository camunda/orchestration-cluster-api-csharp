# Camunda 8 Orchestration Cluster API — C# SDK

<!-- WARNING: The content and specific structure of this file drives Docusaurus generation in camunda-docs. Also, code examples are injected during build. Please refer to MAINTAINER.md before editing. -->
<!-- docs:cut:start -->
[![NuGet](https://img.shields.io/nuget/v/Camunda.Orchestration.Sdk)](https://www.nuget.org/packages/Camunda.Orchestration.Sdk)
[![Documentation](https://img.shields.io/badge/docs-API%20Reference-blue)](https://camunda.github.io/orchestration-cluster-api-csharp)
[![License](https://img.shields.io/github/license/camunda/orchestration-cluster-api-csharp)](LICENSE)
<!-- docs:cut:end -->

The C# client SDK for the [Camunda 8 Orchestration Cluster REST API](https://docs.camunda.io/docs/apis-tools/camunda-api-rest/camunda-api-rest-overview/).

Unified configuration, OAuth/Basic auth, automatic retry, backpressure management, strongly-typed domain keys, and opt-in typed variables.

<!-- docs:cut:start -->
Full API Documentation available [here](https://camunda.github.io/orchestration-cluster-api-csharp).
<!-- docs:cut:end -->

## Support status

The C# SDK is fully supported from Camunda 8.10.

[Report an issue or share feedback](https://github.com/camunda/orchestration-cluster-api-csharp/issues) on GitHub.

## Installation

```bash
dotnet add package Camunda.Orchestration.Sdk
```

### Versioning

This SDK has a different release cadence from the Camunda server. Features and fixes land in the SDK during a server release. 

The major version of the SDK signals a 1:1 type coherence with the server API for a Camunda minor release. 

SDK version `n.y.z` -> server version `8.n`, so the type surface of SDK version 9.y.z matches the API surface of Camunda 8.9.

Using a later SDK version, for example: SDK version 10.y.z with Camunda 8.9, means that the SDK contains additive surfaces that are not guaranteed at runtime, and the compiler cannot warn of unsupported operations. 

Using an earlier SDK version, for example: SDK version 9.y.z with Camunda 8.10, results in slightly degraded compiler reasoning: exhaustiveness checks cannot be guaranteed by the compiler for any extended surfaces (principally, enums with added members). 

In the vast majority of use-cases, this will not be an issue; but you should be aware that using the matching SDK major version for the server minor version provides the strongest compiler guarantees about runtime reliability. 

**Release lines** map to branches. Stable releases for a given server minor come from the `stable/<major>` branch — `stable/10` publishes the `10.x` line for Camunda 8.10, and `stable/9` the `9.x` line for Camunda 8.9. The `main` branch publishes alpha prereleases for the **next** server minor — currently the `11.0.0-alpha.N` line for Camunda 8.11. Pick the line that matches your server: the latest `10.x` for 8.10 (the line starts at `10.0.1`), the latest `9.x` for 8.9, or opt into `11.x-alpha` to preview 8.11.

**Recommended approach**:

- Check the [CHANGELOG](https://github.com/camunda/orchestration-cluster-api-csharp/releases).
- As a sanity check during server version upgrade, rebuild applications with the matching SDK major version to identify any affected runtime surfaces.

## Quick Start (Zero-Config — Recommended)

Keep configuration out of application code. Let the factory read `CAMUNDA_*` variables from the environment (12-factor style). This makes rotation, secret management, and environment promotion safer and simpler.

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+QuickStart -->
```csharp
using Camunda.Orchestration.Sdk;

// Zero-config construction: reads CAMUNDA_* from environment variables.
// If no configuration is present, defaults to Camunda 8 Run on localhost.
using var client = CamundaClient.Create();

var topology = await client.GetTopologyAsync();
Console.WriteLine($"Brokers: {topology.Brokers?.Count ?? 0}");
```

Typical environment (example):

```bash
CAMUNDA_REST_ADDRESS=https://cluster.example   # SDK appends /v2 automatically
CAMUNDA_REST_ADDRESS_EXACT=false                # optional: true = use address verbatim (no /v2), e.g. behind a gateway
CAMUNDA_AUTH_STRATEGY=OAUTH
CAMUNDA_CLIENT_ID=***
CAMUNDA_CLIENT_SECRET=***
CAMUNDA_OAUTH_URL=https://login.cloud.camunda.io/oauth/token
CAMUNDA_DEFAULT_TENANT_ID=<default>            # optional: override default tenant
```

> **Why zero-config?**
>
> - **Separation of concerns**: business code depends on an interface, not on secrets/constants wiring.
> - **12-Factor alignment**: config lives in the environment → simpler promotion (dev → staging → prod).
> - **Secret rotation**: rotate credentials without a code change or redeploy.
> - **Immutable start**: single hydration pass prevents drift / mid-request mutations.
> - **Test ergonomics**: swap env vars per test without touching source; create multiple clients for multi-tenant tests.
> - **Security review**: fewer code paths handling secrets; scanners & vault tooling work at the boundary.
> - **Deploy portability**: same artifact runs everywhere; only the environment differs.
> - **Cross-SDK consistency**: identical variable names across JavaScript, C#, and Python SDKs.

### Programmatic Overrides (Advanced)

Use only when you must supply or mutate configuration dynamically (e.g. multi-tenant routing, tests, ephemeral preview environments). Keys mirror their `CAMUNDA_*` env names:

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+ProgrammaticOverrides -->
```csharp
using Camunda.Orchestration.Sdk;

using var client = CamundaClient.Create(new CamundaOptions
{
    Config = new Dictionary<string, string>
    {
        ["CAMUNDA_REST_ADDRESS"] = "https://my-cluster.camunda.io",
        ["CAMUNDA_AUTH_STRATEGY"] = "OAUTH",
        ["CAMUNDA_CLIENT_ID"] = "my-client-id",
        ["CAMUNDA_CLIENT_SECRET"] = "my-secret",
        ["CAMUNDA_OAUTH_URL"] = "https://login.cloud.camunda.io/oauth/token",
        ["CAMUNDA_TOKEN_AUDIENCE"] = "zeebe.camunda.io",
    },
});
```

### Configuration via `appsettings.json`

The SDK can read configuration from any `IConfiguration` source (appsettings.json, user secrets, Azure Key Vault, etc.) using idiomatic .NET PascalCase section keys:

```json
{
  "Camunda": {
    "RestAddress": "https://cluster.example.com",
    "Auth": {
      "Strategy": "OAUTH",
      "ClientId": "my-client-id",
      "ClientSecret": "my-secret"
    },
    "OAuth": {
      "Url": "https://login.cloud.camunda.io/oauth/token"
    },
    "Backpressure": {
      "Profile": "CONSERVATIVE"
    }
  }
}
```

Pass the section to the client:

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+AppSettingsConfig -->
```csharp
using Camunda.Orchestration.Sdk;

var builder = WebApplication.CreateBuilder(args);

using var client = CamundaClient.Create(new CamundaOptions
{
    Configuration = builder.Configuration.GetSection("Camunda"),
});
```

Precedence (highest wins): `Config` dictionary > `IConfiguration` section > environment variables > defaults.

This means you can set secrets via environment variables (or a vault) and non-sensitive settings via `appsettings.json` — they layer naturally:

```json
// appsettings.json — non-sensitive, checked into source control
{
  "Camunda": {
    "RestAddress": "https://cluster.example.com",
    "Backpressure": { "Profile": "CONSERVATIVE" }
  }
}
```

```bash
# Secrets injected via environment (vault, CI, container orchestrator)
CAMUNDA_CLIENT_ID=***
CAMUNDA_CLIENT_SECRET=***
CAMUNDA_OAUTH_URL=https://login.cloud.camunda.io/oauth/token
```

<details>
<summary>appsettings.json key reference</summary>

| appsettings.json key | Maps to env var |
|---|---|
| `RestAddress` | `CAMUNDA_REST_ADDRESS` |
| `RestAddressExact` | `CAMUNDA_REST_ADDRESS_EXACT` (true = use `RestAddress` verbatim, skip the automatic `/v2` suffix) |
| `TokenAudience` | `CAMUNDA_TOKEN_AUDIENCE` |
| `DefaultTenantId` | `CAMUNDA_DEFAULT_TENANT_ID` |
| `TenantIds` | `CAMUNDA_TENANT_IDS` (JSON array or comma-separated string) |
| `LogLevel` | `CAMUNDA_SDK_LOG_LEVEL` |
| `UserAgent` | `CAMUNDA_USER_AGENT` |
| `Validation` | `CAMUNDA_SDK_VALIDATION` |
| `Auth:Strategy` | `CAMUNDA_AUTH_STRATEGY` |
| `Auth:ClientId` | `CAMUNDA_CLIENT_ID` |
| `Auth:ClientSecret` | `CAMUNDA_CLIENT_SECRET` |
| `Auth:BasicUsername` | `CAMUNDA_BASIC_AUTH_USERNAME` |
| `Auth:BasicPassword` | `CAMUNDA_BASIC_AUTH_PASSWORD` |
| `Auth:BearerToken` | `CAMUNDA_BEARER_TOKEN` |
| `OAuth:Url` | `CAMUNDA_OAUTH_URL` |
| `OAuth:ClientId` | `CAMUNDA_CLIENT_ID` |
| `OAuth:ClientSecret` | `CAMUNDA_CLIENT_SECRET` |
| `OAuth:GrantType` | `CAMUNDA_OAUTH_GRANT_TYPE` |
| `OAuth:Scope` | `CAMUNDA_OAUTH_SCOPE` |
| `OAuth:TimeoutMs` | `CAMUNDA_OAUTH_TIMEOUT_MS` |
| `OAuth:RetryMax` | `CAMUNDA_OAUTH_RETRY_MAX` |
| `OAuth:RetryBaseDelayMs` | `CAMUNDA_OAUTH_RETRY_BASE_DELAY_MS` |
| `HttpRetry:MaxAttempts` | `CAMUNDA_SDK_HTTP_RETRY_MAX_ATTEMPTS` |
| `HttpRetry:BaseDelayMs` | `CAMUNDA_SDK_HTTP_RETRY_BASE_DELAY_MS` |
| `HttpRetry:MaxDelayMs` | `CAMUNDA_SDK_HTTP_RETRY_MAX_DELAY_MS` |
| `HttpRetry:RetryUnknownOutcome` | `CAMUNDA_SDK_RETRY_UNKNOWN_OUTCOME` |
| `HttpRetry:RetryInitiationBackpressure` | `CAMUNDA_SDK_INITIATION_RETRY_BACKPRESSURE` |
| `Initiation:MaxInFlight` | `CAMUNDA_SDK_INITIATION_MAX_IN_FLIGHT` |
| `Initiation:Overflow` | `CAMUNDA_SDK_INITIATION_OVERFLOW` |
| `Initiation:MaxWaitMs` | `CAMUNDA_SDK_INITIATION_MAX_WAIT_MS` |
| `Transport:MaxInFlight` | `CAMUNDA_SDK_HTTP_MAX_IN_FLIGHT` |
| `Transport:Overflow` | `CAMUNDA_SDK_HTTP_OVERFLOW` |
| `Transport:MaxWaitMs` | `CAMUNDA_SDK_HTTP_MAX_WAIT_MS` |
| `Backpressure:Profile` | `CAMUNDA_SDK_BACKPRESSURE_PROFILE` |
| `Backpressure:InitialMax` | `CAMUNDA_SDK_BACKPRESSURE_INITIAL_MAX` |
| `Backpressure:SoftFactor` | `CAMUNDA_SDK_BACKPRESSURE_SOFT_FACTOR` |
| `Backpressure:SevereFactor` | `CAMUNDA_SDK_BACKPRESSURE_SEVERE_FACTOR` |
| `Backpressure:RecoveryIntervalMs` | `CAMUNDA_SDK_BACKPRESSURE_RECOVERY_INTERVAL_MS` |
| `Backpressure:RecoveryStep` | `CAMUNDA_SDK_BACKPRESSURE_RECOVERY_STEP` |
| `Backpressure:DecayQuietMs` | `CAMUNDA_SDK_BACKPRESSURE_DECAY_QUIET_MS` |
| `Backpressure:Floor` | `CAMUNDA_SDK_BACKPRESSURE_FLOOR` |
| `Backpressure:SevereThreshold` | `CAMUNDA_SDK_BACKPRESSURE_SEVERE_THRESHOLD` |
| `Eventual:PollDefaultMs` | `CAMUNDA_SDK_EVENTUAL_POLL_DEFAULT_MS` |

</details>

### Dependency Injection (`AddCamundaClient`)

For ASP.NET Core and other DI-based applications, use the `AddCamundaClient()` extension method on `IServiceCollection`. The client is registered as a singleton and automatically picks up `ILoggerFactory` from the container.

**Zero-config** (environment variables only):

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+DIZeroConfig -->
```csharp
using Camunda.Orchestration.Sdk;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCamundaClient();
```

**With `appsettings.json`**:

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+DIAppSettings -->
```csharp
using Camunda.Orchestration.Sdk;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCamundaClient(builder.Configuration.GetSection("Camunda"));
```

**With options callback** (full control):

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+DIOptionsCallback -->
```csharp
using Camunda.Orchestration.Sdk;

builder.Services.AddCamundaClient(options =>
{
    options.Configuration = builder.Configuration.GetSection("Camunda");
    // or: options.Config = new Dictionary<string, string> { ... };
});
```

Inject the client anywhere via constructor injection:

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: DIControllerInjection -->
```csharp
public class OrderController(CamundaClient camunda) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> StartProcess()
    {
        var result = await camunda.CreateProcessInstanceAsync(
            new ProcessInstanceCreationInstructionById
            {
                ProcessDefinitionId = ProcessDefinitionId.AssumeExists("order-process"),
            });
        return Ok(result);
    }
}
```

### Custom HttpClient

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+CustomHttpClient -->
```csharp
using Camunda.Orchestration.Sdk;

var httpClient = new HttpClient { BaseAddress = new Uri("https://my-cluster/v2/") };
using var client = CamundaClient.Create(new CamundaOptions
{
    HttpClient = httpClient,
});
```

## Configuration Reference

The SDK uses environment variables for configuration, matching the [JS SDK](https://github.com/camunda/orchestration-cluster-api-js) conventions:

| Variable | Description | Default |
|---|---|---|
| `CAMUNDA_REST_ADDRESS` | Cluster REST API address | — |
| `CAMUNDA_REST_ADDRESS_EXACT` | Use `CAMUNDA_REST_ADDRESS` verbatim, skipping the automatic `/v2` suffix (e.g. behind a gateway) | `false` |
| `CAMUNDA_AUTH_STRATEGY` | `NONE`, `OAUTH`, `BASIC`, or `BEARER` | Auto-detected |
| `CAMUNDA_CLIENT_ID` | OAuth client ID | — |
| `CAMUNDA_CLIENT_SECRET` | OAuth client secret | — |
| `CAMUNDA_OAUTH_URL` | OAuth token endpoint | — |
| `CAMUNDA_TOKEN_AUDIENCE` | OAuth audience | — |
| `CAMUNDA_OAUTH_GRANT_TYPE` | OAuth grant type | `client_credentials` |
| `CAMUNDA_OAUTH_SCOPE` | OAuth scope | — |
| `CAMUNDA_OAUTH_TIMEOUT_MS` | OAuth token request timeout (ms) | `5000` |
| `CAMUNDA_OAUTH_RETRY_MAX` | Max OAuth token fetch retries | `5` |
| `CAMUNDA_OAUTH_RETRY_BASE_DELAY_MS` | OAuth retry base delay (ms) | `1000` |
| `CAMUNDA_BASIC_AUTH_USERNAME` | Basic auth username | — |
| `CAMUNDA_BASIC_AUTH_PASSWORD` | Basic auth password | — |
| `CAMUNDA_BEARER_TOKEN` | Static bearer token (secret), sent as `Authorization: Bearer <token>` | — |
| `CAMUNDA_DEFAULT_TENANT_ID` | Default tenant ID | `<default>` |
| `CAMUNDA_TENANT_IDS` | Comma-separated tenant IDs for job activation (overrides `CAMUNDA_DEFAULT_TENANT_ID` for workers) | — |
| `CAMUNDA_SDK_LOG_LEVEL` | Log level (`error`, `warn`, `info`, `debug`, `trace`, `silent`) | `error` |
| `CAMUNDA_USER_AGENT` | Application user agent, appended after the SDK identifier `camunda-orchestration-sdk-csharp/<version>` in every request's `User-Agent` header | — |
| `CAMUNDA_SDK_VALIDATION` | Validation mode (see below) | `req:none,res:none` |
| `CAMUNDA_SDK_HTTP_RETRY_MAX_ATTEMPTS` | Total HTTP retry attempts (initial + retries) | `3` |
| `CAMUNDA_SDK_HTTP_RETRY_BASE_DELAY_MS` | HTTP retry base backoff (ms) | `100` |
| `CAMUNDA_SDK_HTTP_RETRY_MAX_DELAY_MS` | HTTP retry max backoff cap (ms) | `2000` |
| `CAMUNDA_SDK_RETRY_UNKNOWN_OUTCOME` | Resend `createProcessInstance` after an unknown outcome (500/502/504, timeout or reset after send); off raises `OutcomeUnknownException` | `false` |
| `CAMUNDA_SDK_INITIATION_RETRY_BACKPRESSURE` | Retry initiating calls (`createProcessInstance`, `createDeployment`, `publishMessage`, `broadcastSignal`) answered 429/503; off sends them once and raises `BackpressureException` | `false` |
| `CAMUNDA_SDK_INITIATION_MAX_IN_FLIGHT` | Optional cap on initiating calls in flight from this client (`0`: no cap) | `0` |
| `CAMUNDA_SDK_INITIATION_OVERFLOW` | An initiating call over that cap: `FAIL_FAST` or `BLOCK` | `FAIL_FAST` |
| `CAMUNDA_SDK_INITIATION_MAX_WAIT_MS` | With `BLOCK`, the longest wait (ms) for a slot | `0` |
| `CAMUNDA_SDK_HTTP_MAX_IN_FLIGHT` | Transport pool cap: REST requests in flight at once; the HTTP connection pool is sized from it | `256` |
| `CAMUNDA_SDK_HTTP_OVERFLOW` | A request over the cap: `BLOCK` waits for a slot, `FAIL_FAST` raises `TransportPoolExhaustedException` at once | `BLOCK` |
| `CAMUNDA_SDK_HTTP_MAX_WAIT_MS` | With `BLOCK`, the longest wait for a slot before `TransportPoolExhaustedException` (ms) | `30000` |
| `CAMUNDA_JOB_COMMAND_RETRY_UNFENCED` | Retry unfenced failJob/throwError after an unknown outcome: `off` or `within-lease` | `off` |
| `CAMUNDA_JOB_COMMAND_RETRY_LEASE_MARGIN_MS` | Margin before the job deadline at which `within-lease` retries stop (ms) | `2000` |
| `CAMUNDA_SDK_EVENTUAL_POLL_DEFAULT_MS` | Default eventual consistency poll interval (ms) | `500` |
| `ZEEBE_REST_ADDRESS` | Alias for `CAMUNDA_REST_ADDRESS` | — |
| `CAMUNDA_MTLS_CERT` | Inline PEM client certificate | — |
| `CAMUNDA_MTLS_KEY` | Inline PEM client private key | — |
| `CAMUNDA_MTLS_CA` | Inline PEM CA bundle | — |
| `CAMUNDA_MTLS_CERT_PATH` | Path to client certificate (PEM) | — |
| `CAMUNDA_MTLS_KEY_PATH` | Path to client private key (PEM) | — |
| `CAMUNDA_MTLS_CA_PATH` | Path to CA bundle (PEM) | — |
| `CAMUNDA_MTLS_KEY_PASSPHRASE` | Passphrase for encrypted private key | — |
| `CAMUNDA_MTLS_REVOCATION_MODE` | Revocation checking for server chains validated against the custom CA: `nocheck`, `online` or `offline` | `nocheck` |

For backpressure configuration variables, see [Global Backpressure](#global-backpressure-adaptive-concurrency).

## Authentication

- **OAuth** — Automatic token management with singleflight refresh, caching, and retry
- **Basic** — HTTP Basic Authentication
- **Bearer** — Static bearer token (`CAMUNDA_BEARER_TOKEN`), sent unchanged on every request; no refresh
- **None** — No authentication (local development)

Auth strategy is auto-detected from environment variables when not explicitly set: complete OAuth settings select `OAUTH`; otherwise a `CAMUNDA_BEARER_TOKEN` alone selects `BEARER`. `BEARER` without a token is a configuration error at client construction.

### Connecting to a remote Nano (>= 0.16.0)

Nano 0.16.0 and later only accept non-loopback connections when the server is started with `NANOBPM_API_TOKEN`, and every remote request must then present that token as a bearer token:

```bash
# Server side
NANOBPM_API_TOKEN=my-secret-token nano ...

# Client side
export CAMUNDA_REST_ADDRESS=http://nano-host:8080
export CAMUNDA_AUTH_STRATEGY=BEARER   # optional: inferred when only the token is set
export CAMUNDA_BEARER_TOKEN=my-secret-token
```

## Self-signed TLS / mTLS

The SDK supports custom TLS certificates via environment variables. This is useful for:

- **Self-signed server certificates** — trust a CA that signed your server's certificate, without presenting a client identity.
- **Mutual TLS (mTLS)** — present a client certificate and key to prove the client's identity.
- **Both** — trust a custom CA _and_ present client credentials.

### Trusting a self-signed server certificate

Set only the CA certificate to trust the server's self-signed certificate:

```bash
# Path to PEM file:
CAMUNDA_MTLS_CA_PATH=/path/to/ca.pem

# Or inline PEM:
CAMUNDA_MTLS_CA="-----BEGIN CERTIFICATE-----\n..."
```

### Mutual TLS (client certificate)

To present a client certificate for mutual TLS, provide both the certificate and private key:

```bash
CAMUNDA_MTLS_CERT_PATH=/path/to/client.crt
CAMUNDA_MTLS_KEY_PATH=/path/to/client.key

# Optional — passphrase if the key is encrypted:
# CAMUNDA_MTLS_KEY_PASSPHRASE=secret
```

### Full mTLS with custom CA

Combine a custom CA with client credentials:

```bash
CAMUNDA_MTLS_CA_PATH=/path/to/ca.pem
CAMUNDA_MTLS_CERT_PATH=/path/to/client.crt
CAMUNDA_MTLS_KEY_PATH=/path/to/client.key
```

Inline PEM values (`CAMUNDA_MTLS_CERT`, `CAMUNDA_MTLS_KEY`, `CAMUNDA_MTLS_CA`) take precedence over their `_PATH` counterparts. TLS is applied to all outbound calls, including OAuth token requests.

Certificates are read once per client, not per request: the API connection reads them when the client is created, and the OAuth token connection reads them the first time a token is fetched and then reuses that connection. After rotating a certificate or key on disk, create a new client (and dispose the old one) to pick it up.

### Certificate revocation (opt-in)

When a custom CA is configured, the SDK does not check certificate revocation by default (`CAMUNDA_MTLS_REVOCATION_MODE=nocheck`), so private CAs without CRL or OCSP endpoints keep working. To opt in, set `CAMUNDA_MTLS_REVOCATION_MODE=online` (fetch CRL/OCSP over the network) or `offline` (use only cached revocation data), or pass the same key in code through `CamundaOptions.Config` (for example `Config = new Dictionary<string, string> { ["CAMUNDA_MTLS_REVOCATION_MODE"] = "online" }`). With `online`, revocation is also checked for server chains trusted by the system store.

### Key strength recommendations (CNSA 1.0)

For client keys and private CAs, use **ECDSA P-384** or **RSA-3072 and above**, as recommended by CNSA 1.0. Google Chrome stops trusting TLS chains that contain an ECDSA P-256 CA key from **2027-03-15**, and P-256 should be treated as near its end of life. The SDK keeps working with P-256 and RSA-2048 material: when the configured client certificate or CA uses an EC P-256 key or an RSA key under 3072 bits, it logs one warning naming the key type and carries on. It never rejects such material, and it connects to any server chain the platform trusts, P-256 included.

The SDK deliberately does not pin TLS versions, cipher suites or key-exchange groups, so hybrid post-quantum key exchange (X25519MLKEM768) is negotiated whenever the platform and server support it (see [Post-quantum TLS](#post-quantum-tls)).

No code changes are needed — the SDK picks up TLS configuration from environment variables automatically:

<!-- snippet-exempt: trivial env-var usage illustration -->
```csharp
using Camunda.Orchestration.Sdk;

var client = CamundaClient.Create(); // TLS configured from env vars
```

### Post-quantum TLS

The SDK does not choose TLS versions, cipher suites, curves or key-exchange groups. It uses the .NET defaults (`SslStream`), which hand these decisions to the operating system's TLS stack. Whether the connection can use the hybrid post-quantum key exchange **X25519MLKEM768** therefore depends on the platform (and on the server offering it):

| Platform | TLS stack used by .NET | X25519MLKEM768 support |
| --- | --- | --- |
| Linux | OpenSSL (system library) | Yes with OpenSSL **3.5 or later** (on by default). Older OpenSSL: classical key exchange only. |
| Windows | SChannel | **Not by default.** At the time of writing, SChannel supports ML-KEM hybrid groups only in specific Windows Insider Preview builds, and they are disabled by default and must be enabled explicitly (see Microsoft's [TLS supported groups in Windows 11 24H2 and later](https://learn.microsoft.com/en-us/windows/win32/secauthn/tls-supported-groups-in-windows-11-24h2-and-later)). An updated Windows 11 / Server 2025 installation does not negotiate it automatically. |
| macOS | Apple Network/Security frameworks | **Unconfirmed.** Not verified for .NET `SslStream`. |
| Containers | The image's OpenSSL | Use a base image that ships OpenSSL 3.5+ (check with `openssl version`). |

**How to check:**

- Linux / containers: `openssl version` should report 3.5 or later. To see what your endpoint negotiates, run `openssl s_client -connect <host>:443 -groups X25519MLKEM768 </dev/null 2>/dev/null | grep -i "group"`. It should print `X25519MLKEM768`.
- Any platform: capture the handshake (e.g. with Wireshark) and look at the key-share group in the ServerHello.

**Custom HTTP clients or TLS settings:** you can still pass your own handler (`CamundaOptions.HttpMessageHandler`) or TLS options. If you set `SslProtocols`, a `CipherSuitesPolicy`, or otherwise restrict versions, ciphers or groups, you may disable the post-quantum hybrid. Leave them at the defaults unless you need to restrict them.

A unit test (`PostQuantumTlsGuardTests`) fails if SDK code pins TLS versions, cipher suites or key-exchange groups.

## Resilience

### HTTP Retry

Automatic retry with exponential backoff and jitter for transient failures: 429, 502, 503, 504, a 500 carrying `RESOURCE_EXHAUSTED`, timeouts and transport errors. Other statuses, including a plain 500, fail fast. The retry decision is the shared Camunda SDK contract kernel (`Camunda.Orchestration.Sdk.Contract.Kernel.Step`), replayed in the tests against the golden traces from orchestration-cluster-api-ada.

#### Initiating calls: fail fast on backpressure

Initiating calls start new work on the cluster: `CreateProcessInstanceAsync`, `CreateDeploymentAsync` (and the `DeployResourcesFromFilesAsync` helpers), `PublishMessageAsync` and `BroadcastSignalAsync`. When the cluster answers one of them with backpressure (`429`, `503`, or a `500` carrying `RESOURCE_EXHAUSTED`), the SDK sends it **once** and throws `BackpressureException` (with `Attempts`, `Status` and `OperationId`). The call was not applied. There is no hidden SDK queue on the producer path: your code decides whether and when to try again.

`BackpressureException` is distinct from a terminal failure (`HttpSdkException`) and from `OutcomeUnknownException`. If an earlier attempt had an unknown outcome (for example a 504 or a timeout on a retried deployment, message or signal, or any unknown outcome of `CreateProcessInstanceAsync` with `CAMUNDA_SDK_RETRY_UNKNOWN_OUTCOME`), a later 429/503 raises `OutcomeUnknownException` instead, because the earlier attempt may have landed.

"No hidden queue" means the SDK does not retry backpressure rejections. Admission control is separate: with an adaptive backpressure profile (the default `BALANCED`), initiating calls still take a permit from the shared concurrency gate and their 429/503 responses tighten it, so a call can wait for a permit before it is sent. Use `CAMUNDA_SDK_BACKPRESSURE_PROFILE=LEGACY` to disable that gate.

To retry them instead, set `CAMUNDA_SDK_INITIATION_RETRY_BACKPRESSURE=true` (or `HttpRetry:RetryInitiationBackpressure`). A 429/503 is then retried with the backoff and budget above (`CAMUNDA_SDK_HTTP_RETRY_*`); once the budget is spent the call still throws `BackpressureException`. This is the Camunda SDK contract decision `initiate.retry-backpressure` ([orchestration-cluster-api-ada#99](https://github.com/camunda/orchestration-cluster-api-ada/issues/99)). To override the setting for specific calls (in either direction), wrap them in `using (CamundaClient.OverrideInitiationBackpressureRetry(true)) { ... }`; the override applies to initiating calls in the current async flow until disposed. Other statuses, job commands and all non-initiating calls are unchanged.

To limit how many initiating calls this client has in flight, set `CAMUNDA_SDK_INITIATION_MAX_IN_FLIGHT` (or `Initiation:MaxInFlight`); the default `0` means no cap. A call holds its slot until it ends, retries included. A call over the cap throws `BackpressureException` at once (`CAMUNDA_SDK_INITIATION_OVERFLOW=FAIL_FAST`, the default), or with `BLOCK` waits up to `CAMUNDA_SDK_INITIATION_MAX_WAIT_MS` (default `0`) for a slot and then throws. A call refused this way was never sent: `Attempts` is `0`, and `Status` and `InnerException` are null.

#### Job commands

Job commands (`CompleteJobAsync`, `FailJobAsync`, `ThrowJobErrorAsync`) are not idempotent: if a command was applied but the response was lost, a retry gets `404 Job not found`, or acts on a later activation of the job. Whether they are retried depends on the error class and on whether the command is **fenced by a job lease token**.

Error classes:

- **not-applied**: HTTP `429`, `503`, or a connection failure before the request was sent (connection refused, DNS, TLS handshake).
- **unknown**: `500`, `502`, `504`, a client timeout, or a connection lost after the request was sent. The command may have been applied.

| Command | Lease token present | No lease token |
|---|---|---|
| `completeJob` | Retry not-applied and unknown | Retry not-applied and unknown |
| `failJob` | Retry not-applied and unknown | Retry not-applied only (default). Unknown is governed by the switch below. |
| `throwError` (BPMN error) | Retry not-applied and unknown | Same as `failJob` |

On Camunda 8.10+, a job worker created with `WithLease = true` activates jobs with a lease, and each job carries `JobLeaseToken`. The worker sends the token on complete, fail and throwError. When you issue a command yourself, pass the `ActivatedJob` (`client.CompleteJobAsync(job, ...)`, `FailJobAsync(job, ...)`, `ThrowJobErrorAsync(job, ...)`) and the token is attached for you. A command with the current token is applied; a stale token is rejected with `409`, so a retry can never act on another worker's activation. `completeJob` is always safe to retry: the handler's work is done, and a late completion only completes the job early (the other worker then gets `404`).

Outcome of a retry:

- `404` on a retry (any command): the first attempt landed, or the job is gone. Treated as done, logged at debug.
- `409` on a retry of a leased command: the job was re-activated (stale token). Treated as done, logged at info.
- Retries exhausted: the SDK does **not** send `failJob` (the engine is unreachable, so it would fail the same way). It logs one warning, "job <key>: <command> outcome unknown after N attempts; the job will time out and be re-activated".

An error from the SDK's own job command is never turned into `failJob`. `failJob` is only sent for errors thrown by your handler's code. A `404`/`409` on a first attempt is logged at warning level without a stack trace.

**Handlers must be idempotent.** When a command's outcome is unknown, the job times out and is re-activated, and your handler runs again. This is already true under at-least-once delivery.

##### Unfenced `failJob` / `throwError` after an unknown outcome

| Setting | Env var | Default | Values |
|---|---|---|---|
| `JobCommandRetry:UnfencedFailAndError` | `CAMUNDA_JOB_COMMAND_RETRY_UNFENCED` | `off` | `off`, `within-lease` |
| `JobCommandRetry:LeaseMarginMs` | `CAMUNDA_JOB_COMMAND_RETRY_LEASE_MARGIN_MS` | `2000` | milliseconds |

- `off` (default): an unfenced `failJob`/`throwError` is not retried after an unknown outcome.
- `within-lease`: it is retried, but only while this worker can still hold the job: retries stop at `deadline - margin`, with `deadline` from the activated job. A `failJob`/`throwError` called by job key from inside a job worker handler, for the job that handler is processing, inherits that activation's deadline and worker settings and is retried the same way. A standalone by-key call (outside a handler, or for another job) carries no deadline and is not retried.

Whenever the deadline is known, every retry of an unfenced `failJob`/`throwError` (also one after a `429`/`503`) is checked against `deadline - margin` immediately before it is sent, after the backoff and any token acquisition. A retry that would leave at or after that point is dropped unsent, and the previous attempt's error is reported.

The trade-off: before the job deadline no other worker can hold the job, so a retry that lands only shortens the time until the job is re-activated or the error path is taken. After the deadline another worker may have re-activated the job, and a late retry would fail or error-throw that worker's activation. That is why retries stop at the deadline and there is no `always` value. Jobs activated without `WithLease` are unfenced, so the default leaves their `failJob` behaviour unchanged.

A job worker can override both values with `JobWorkerConfig.JobCommandRetry`. Precedence: per-worker option, then explicit client config, then environment, then the default `off`.

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: JobCommandRetry -->
```csharp
client.CreateJobWorker(new JobWorkerConfig
{
    JobType = "payment",
    JobTimeoutMs = 30_000,
    JobCommandRetry = new JobCommandRetryOptions
    {
        UnfencedFailAndError = UnfencedJobCommandRetry.WithinLease,
        LeaseMarginMs = 5_000,
    },
}, async (job, ct) =>
{
    await SendNotification(job.GetVariables<NotificationInput>()!, ct);
});
```

All other operations keep the retry policy above.

| Variable | Default | Description |
|---|---|---|
| `CAMUNDA_SDK_HTTP_RETRY_MAX_ATTEMPTS` | `3` | Total attempts (initial + retries) |
| `CAMUNDA_SDK_HTTP_RETRY_BASE_DELAY_MS` | `100` | Base backoff delay (ms) |
| `CAMUNDA_SDK_HTTP_RETRY_MAX_DELAY_MS` | `2000` | Maximum backoff cap (ms) |
| `CAMUNDA_SDK_RETRY_UNKNOWN_OUTCOME` | `false` | Resend non-idempotent `createProcessInstance` after an unknown outcome (500/502/504, timeout or reset after send). Off: one attempt, then `OutcomeUnknownException`. Per call: `CreateProcessInstanceWithUnknownOutcomeRetryAsync(body, retryUnknownOutcome: true)` |
| `CAMUNDA_SDK_INITIATION_RETRY_BACKPRESSURE` | `false` | Retry initiating calls (`createProcessInstance`, `createDeployment`, `publishMessage`, `broadcastSignal`) on 429/503 within the budget above. Off: one attempt, then `BackpressureException`. |

### Transport pool

Every REST call is admitted through the client's transport pool before it is sent (Camunda SDK contract decisions `transport.pool-overflow`, `transport.capacity` and `transport.reuse`, [orchestration-cluster-api-ada#108](https://github.com/camunda/orchestration-cluster-api-ada/issues/108)). At most `CAMUNDA_SDK_HTTP_MAX_IN_FLIGHT` requests (default `256`) are on the wire at once, and the client's HTTP connection pool is sized to carry exactly that many, so an admitted request never waits in the HTTP library's own queue. The pool sizes the HTTP library's connection limit; the HTTP library itself opens, reuses and closes the connections, and the SDK does not observe those closes.

A call over the cap waits in the SDK (`CAMUNDA_SDK_HTTP_OVERFLOW=BLOCK`, the default) for up to `CAMUNDA_SDK_HTTP_MAX_WAIT_MS` (default `30000`), or raises at once (`FAIL_FAST`). Either way a refused call throws `TransportPoolExhaustedException` (with `Cap` and `WaitedMs`); it was never sent. With a caller-supplied `HttpMessageHandler` or `HttpClient`, admission still applies but the connection pool is yours to configure.

A terminal job command (complete, fail, throw error) the pool refuses is not given up at once (contract decision `transport.pool-rejected-command`, [orchestration-cluster-api-ada#124](https://github.com/camunda/orchestration-cluster-api-ada/issues/124)): it is retried with the HTTP retry backoff (`CAMUNDA_SDK_HTTP_RETRY_BASE_DELAY_MS` / `CAMUNDA_SDK_HTTP_RETRY_MAX_DELAY_MS`) while the retry would still be sent before the job's lease deadline, so a pending activation long poll cannot make a finished handler's command fail unsent. Only then, or when the job's deadline is unknown, does it throw `TransportPoolExhaustedException`. Every other request keeps the fail-fast behaviour above.

| Variable | Default | Description |
|---|---|---|
| `CAMUNDA_SDK_HTTP_MAX_IN_FLIGHT` | `256` | REST requests in flight at once (1–10000) |
| `CAMUNDA_SDK_HTTP_OVERFLOW` | `BLOCK` | `BLOCK` or `FAIL_FAST` |
| `CAMUNDA_SDK_HTTP_MAX_WAIT_MS` | `30000` | Longest `BLOCK` wait for a slot (ms) |

### Global Backpressure (Adaptive Concurrency)

The client includes an adaptive backpressure manager that throttles the number of in-flight operations when the cluster signals resource exhaustion. It complements (not replaces) per-request HTTP retry.

#### Signals Considered

An HTTP response is treated as a backpressure signal when it matches one of:

- `429` (Too Many Requests) — always
- `503` with `title === "RESOURCE_EXHAUSTED"`
- `500` whose RFC 9457 / 7807 `detail` text contains `RESOURCE_EXHAUSTED`

All other 5xx variants are treated as non-retryable (fail fast) and do **not** influence the adaptive gate.

#### How It Works

1. The gate starts unlimited. The first backpressure signal caps it at `CAMUNDA_SDK_BACKPRESSURE_INITIAL_MAX` (default 16), and every signal reduces the cap by the soft factor (70% by default, rounded up).
2. Requests already in flight when the cap drops still count against it, so the gate never overshoots the new cap.
3. Repeated consecutive signals escalate severity to `severe`, applying a stronger reduction factor (50%).
4. Successful (non-backpressure) completions trigger recovery checks, at most once per recovery interval: while still under pressure the cap steps back up by `recoveryStep` towards the initial cap; once healthy it grows by 3/2.
5. Quiet periods (no signals for a configurable decay interval) downgrade severity and reset the consecutive counter. After 30 seconds healthy the gate returns to unlimited.
6. Job commands (complete, fail, throwError) free capacity: they never wait for a permit and never feed the gate.

The policy is intentionally conservative: it only engages after genuine pressure signals and recovers gradually to avoid oscillation.

#### Configuration

| Variable | Default | Description |
|---|---|---|
| `CAMUNDA_SDK_BACKPRESSURE_PROFILE` | `BALANCED` | Preset profile (see below) |
| `CAMUNDA_SDK_BACKPRESSURE_INITIAL_MAX` | `16` | Bootstrap concurrency cap |
| `CAMUNDA_SDK_BACKPRESSURE_SOFT_FACTOR` | `70` | Percentage multiplier on soft backpressure (70 → 0.70×) |
| `CAMUNDA_SDK_BACKPRESSURE_SEVERE_FACTOR` | `50` | Percentage multiplier on severe backpressure |
| `CAMUNDA_SDK_BACKPRESSURE_RECOVERY_INTERVAL_MS` | `1000` | Interval between passive recovery checks (ms) |
| `CAMUNDA_SDK_BACKPRESSURE_RECOVERY_STEP` | `1` | Permits regained per recovery interval |
| `CAMUNDA_SDK_BACKPRESSURE_DECAY_QUIET_MS` | `2000` | Quiet period to downgrade severity (ms) |
| `CAMUNDA_SDK_BACKPRESSURE_FLOOR` | `1` | Minimum concurrency floor while degraded |
| `CAMUNDA_SDK_BACKPRESSURE_SEVERE_THRESHOLD` | `3` | Consecutive signals required to enter severe state |

#### Profiles

Profiles supply coordinated defaults. Any explicitly set env var overrides the profile value.

| Profile | initialMax | softFactor% | severeFactor% | recoveryMs | recoveryStep | quietDecayMs | floor | severeThreshold | Use case |
|---|---|---|---|---|---|---|---|---|---|
| `BALANCED` | 16 | 70 | 50 | 1000 | 1 | 2000 | 1 | 3 | General workloads |
| `CONSERVATIVE` | 12 | 60 | 40 | 1200 | 1 | 2500 | 1 | 2 | Tighter capacity constraints |
| `AGGRESSIVE` | 24 | 80 | 60 | 800 | 2 | 1500 | 2 | 4 | High throughput scenarios |
| `LEGACY` | — | — | — | — | — | — | — | — | Observe-only (no gating) |

Select via environment:

```bash
CAMUNDA_SDK_BACKPRESSURE_PROFILE=AGGRESSIVE
```

Override individual knobs on top of a profile:

```bash
CAMUNDA_SDK_BACKPRESSURE_PROFILE=AGGRESSIVE
CAMUNDA_SDK_BACKPRESSURE_INITIAL_MAX=32
```

The `LEGACY` profile disables adaptive gating entirely — signals are still tracked for observability but no concurrency limits are applied. Use this to opt out of backpressure management while retaining per-request retry.

#### Inspecting State Programmatically

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: BackpressureState -->
```csharp
var state = client.GetBackpressureState();
// state.Severity: "healthy", "soft", or "severe"
// state.Consecutive: consecutive backpressure signals observed
// state.PermitsMax: current concurrency cap (null while unlimited, or when LEGACY)
```

### Eventual Consistency

Built-in polling for eventually consistent endpoints with configurable wait times and predicates.

## Logging

The SDK uses `Microsoft.Extensions.Logging` — the standard .NET logging abstraction. This means it integrates with any logging framework that supports `ILoggerFactory` (Serilog, NLog, the built-in console logger, etc.).

### Default Behavior

When no logger is injected, the SDK uses a built-in console logger filtered by `CAMUNDA_SDK_LOG_LEVEL`:

| `CAMUNDA_SDK_LOG_LEVEL` | What is logged |
|---|---|
| `error` (default) | Errors only |
| `warn` | Errors + warnings |
| `info` | + OAuth token events, worker start/stop |
| `debug` | + HTTP requests/responses, retry decisions, backpressure changes |
| `trace` | + tenant injection, internal diagnostics |
| `silent` | Nothing (same as `NullLoggerFactory`) |

Output uses a tagged format matching the JS SDK:

```
[camunda-sdk][info][CamundaClient] CamundaClient constructed with auth strategy OAuth
[camunda-sdk][debug][CamundaClient] HTTP POST process-instances/search -> 200
[camunda-sdk][info][JobWorker.worker-process-order-1] JobWorker 'worker-process-order-1' started for type 'process-order'
```

### Injecting Your Own Logger

Pass an `ILoggerFactory` via `CamundaOptions` to integrate with your application's logging:

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+InjectLogger -->
```csharp
using Camunda.Orchestration.Sdk;

using var loggerFactory = LoggerFactory.Create(builder =>
{
    builder
        .AddConsole()
        .SetMinimumLevel(LogLevel.Debug);
});

using var client = CamundaClient.Create(new CamundaOptions
{
    LoggerFactory = loggerFactory,
});
```

When an `ILoggerFactory` is provided, `CAMUNDA_SDK_LOG_LEVEL` is ignored — filtering is controlled entirely by the injected factory.

### ASP.NET Core / Dependency Injection

When using `AddCamundaClient()`, the SDK automatically resolves `ILoggerFactory` from the DI container — no manual wiring needed:

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+DILogging -->
```csharp
using Camunda.Orchestration.Sdk;

var builder = WebApplication.CreateBuilder(args);

// Logging configuration
builder.Logging.SetMinimumLevel(LogLevel.Debug);

// SDK automatically uses the host's ILoggerFactory
builder.Services.AddCamundaClient(builder.Configuration.GetSection("Camunda"));
```

All SDK log entries appear alongside your application logs with proper category names (`Camunda.Orchestration.Sdk.CamundaClient`, `Camunda.Orchestration.Sdk.JobWorker.*`, etc.).

### Serilog Integration

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: SerilogIntegration -->
```csharp
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Debug()
    .WriteTo.Console()
    .CreateLogger();

using var loggerFactory = new SerilogLoggerFactory();
using var client = CamundaClient.Create(new CamundaOptions
{
    LoggerFactory = loggerFactory,
});
```

### What Gets Logged

| Component | Level | Events |
|---|---|---|
| `CamundaClient` | Debug | HTTP request method + path, response status codes |
| `CamundaClient` | Warning | HTTP request failures (non-2xx) |
| `CamundaClient` | Trace | Default tenant ID injection |
| `OAuthManager` | Debug | Token request attempts |
| `OAuthManager` | Info | Token acquired (with effective expiry) |
| `BackpressureManager` | Debug | Permit reduction/recovery |
| `HttpRetryExecutor` | Debug | Retry attempts with delay and reason |
| `JobWorker.*` | Info | Worker started, worker stopped |
| `JobWorker.*` | Debug | Job completed |
| `JobWorker.*` | Error | Handler exceptions, poll failures |
| `EventualPoller` | Debug | Consistency polling progress |

## Strongly-Typed Domain Keys

All domain identifiers (process definition keys, job keys, user task keys, etc.) are `readonly record struct` types rather than plain strings. This prevents accidentally mixing different key types at compile time — the same pattern as the JS SDK's branded types.

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+DomainKeys -->
```csharp
using Camunda.Orchestration.Sdk;

// Lift a raw value into the correct nominal type
var defKey = ProcessDefinitionKey.AssumeExists("2251799813686749");

// Type safety — compiler prevents mixing key types
var taskKey = UserTaskKey.AssumeExists("123456");
// await client.GetProcessDefinitionAsync(taskKey); // ← compile error

// Validation — constraints (pattern, length) checked at construction
ProcessDefinitionKey.IsValid("2251799813686749"); // true

// Values returned from API calls are already typed
var result = await client.GetProcessDefinitionAsync(defKey);
// result.ProcessDefinitionKey is ProcessDefinitionKey, not string

// Transparent JSON serialization — no special handling needed
```

Key types implement `ICamundaKey` (string-backed) or `ICamundaLongKey` (long-backed) and serialize as plain JSON values. Constraint validation (regex pattern, min/max length) is enforced in `AssumeExists()` and queryable via `IsValid()`.

## Deploying Resources

Deploy BPMN, DMN, or Form files from disk:

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+DeployResources -->
```csharp
using Camunda.Orchestration.Sdk;

using var client = CamundaClient.Create();

var result = await client.DeployResourcesFromFilesAsync(["process.bpmn", "decision.dmn"]);

Console.WriteLine($"Deployment key: {result.DeploymentKey}");
foreach (var process in result.Processes)
{
    Console.WriteLine($"  Process: {process.ProcessDefinitionId} (key: {process.ProcessDefinitionKey})");
}
```

## Creating a Process Instance

The recommended pattern is to obtain keys from a prior API response (e.g. a deployment) and pass them directly — no manual conversion needed:

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+ReadmeCreateProcessInstance -->
```csharp
using Camunda.Orchestration.Sdk;

using var client = CamundaClient.Create();

var deployment = await client.DeployResourcesFromFilesAsync(["process.bpmn"]);
var processKey = deployment.Processes[0].ProcessDefinitionKey;

var result = await client.CreateProcessInstanceAsync(
    new ProcessInstanceCreationInstructionByKey
    {
        ProcessDefinitionKey = processKey,
    });

Console.WriteLine($"Process instance key: {result.ProcessInstanceKey}");
```

If you need to restore a key from external storage (database, message queue, config file), wrap the raw value with the domain key constructor:

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+CreateProcessFromStorage -->
```csharp
using Camunda.Orchestration.Sdk;

using var client = CamundaClient.Create();

var storedKey = "2251799813685249"; // from a DB row or config
var result = await client.CreateProcessInstanceAsync(
    new ProcessInstanceCreationInstructionByKey
    {
        ProcessDefinitionKey = ProcessDefinitionKey.AssumeExists(storedKey),
    });

Console.WriteLine($"Process instance key: {result.ProcessInstanceKey}");
```

You can also start a process instance by BPMN process ID (which uses the latest deployed version):

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: CreateProcessById -->
```csharp
var result = await client.CreateProcessInstanceAsync(
    new ProcessInstanceCreationInstructionById
    {
        ProcessDefinitionId = ProcessDefinitionId.AssumeExists("my-process-id"),
    });
```

## Typed Variables with DTOs

Camunda API operations use dynamic `variables` and `customHeaders` payloads. By default these are untyped (`object`), but you can opt in to compile-time type safety using your own DTOs.

### Sending Variables (Input)

Assign any DTO or dictionary to the `Variables` property — `System.Text.Json` serializes the runtime type automatically:

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+SendingVariables+SendingVariablesBody -->
```csharp
using Camunda.Orchestration.Sdk;

// Define your application domain models
public record OrderInput(string OrderId, decimal Amount);

// Assign the DTO directly
await client.CreateProcessInstanceAsync(new ProcessInstanceCreationInstructionById
{
    ProcessDefinitionId = processDefinitionId,
    Variables = new OrderInput("ord-123", 99.99m),
});

// Dictionaries also work — no DTO required
await client.CompleteJobAsync(jobKey, new JobCompletionRequest
{
    Variables = new Dictionary<string, object> { ["processed"] = true },
});
```

### Receiving Variables (Output)

Use `DeserializeAs<T>()` to extract typed DTOs from API responses:

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+ReceivingVariables+ReceivingVariablesBody -->
```csharp
using Camunda.Orchestration.Sdk;

public record OrderResult(bool Processed, string InvoiceNumber);

// Deserialize variables from any API response
var result = await client.CreateProcessInstanceAsync(
    new ProcessInstanceCreationInstructionById
    {
        ProcessDefinitionId = processDefinitionId,
    });
var output = result.Variables.DeserializeAs<OrderResult>();
// output.Processed, output.InvoiceNumber — fully typed
```

`DeserializeAs<T>()` handles the common runtime shapes:
- `JsonElement` (standard API response) → deserialized via `System.Text.Json`
- Already the target type → returned as-is (zero-copy)
- `null` → returns `default(T)`

Custom `JsonSerializerOptions` can be passed for non-standard naming conventions.

### Searching Variables as a DTO

`SearchVariablesAsDtoAsync<T>()` queries a process instance for exactly the variables declared on your DTO, pages through all results, and collapses them into a typed `VariableMap<T>`. Variable names are derived from the same `JsonSerializerOptions` used to deserialize (camelCase by default, overridable with `[JsonPropertyName]`), so the query filter, the raw keys, and DTO binding always agree.

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+SearchVariablesAsDto+SearchVariablesAsDtoBody -->
```csharp
using Camunda.Orchestration.Sdk;

public record OrderVariables(string OrderId, decimal Amount, string? Notes);

// Query only the variables declared on the DTO, across all pages, and
// collapse them into a single typed object.
var map = await client.SearchVariablesAsDtoAsync<OrderVariables>(processInstanceKey);

// Inspect individual values without materializing the whole DTO
if (map.Contains("amount"))
{
    var amount = map.Get<decimal>("amount");
}

// Validate() enforces that every non-nullable DTO member is present,
// throwing VariableValidationException if any required variable is missing.
OrderVariables order = map.Validate();
// order.OrderId, order.Amount — fully typed; order.Notes is optional
```

Behavior notes:
- **Scope collision**: if the same variable name appears at more than one scope (e.g. a local and a parent scope), `SearchVariablesAsDtoAsync` throws `VariableScopeCollisionException` rather than guessing. Narrow the query with the optional `scopeKey` parameter.
- **`Validate()`** throws `VariableValidationException` listing every missing required member; nullable members (`string?`, `int?`) are optional.
- **`Get<TValue>(name)`** and **`Get(name)`** read individual values lazily and return `default`/`null` when absent.

## Job Workers

Job workers subscribe to a specific job type and process jobs as they become available. The worker handles polling, concurrent dispatch, auto-completion, and error handling.

### Basic Worker

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+BasicWorker+BasicWorkerBody -->
```csharp
using Camunda.Orchestration.Sdk;

// Define input/output DTOs
public record OrderOutput(bool Processed, string InvoiceNumber);

using var client = CamundaClient.Create();

client.CreateJobWorker(
    new JobWorkerConfig
    {
        JobType = "process-order",
        JobTimeoutMs = 30_000,
    },
    async (job, ct) =>
    {
        var input = job.GetVariables<OrderInput>();
        var invoice = await ProcessOrder(input!, ct);

        // Return value auto-completes the job with these output variables
        return new OrderOutput(true, invoice);
    });

// Block until Ctrl+C
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
await client.RunWorkersAsync(ct: cts.Token);
```

### Handler Contract

The handler return value determines the job outcome:

| Handler behavior | Job outcome |
|---|---|
| Return `object` | Auto-complete with those variables |
| Return `null` | Auto-complete with no variables |
| Return `JobCompletionRequest` | Complete with structured result (corrections, denial) |
| Throw `BpmnErrorException` | Trigger a BPMN error boundary event (optionally with variables, or from a full `JobErrorRequest`) |
| Throw `JobFailureException` | Fail with custom retries / back-off / variables, or from a full `JobFailRequest`. Without `Retries`, `retries - 1` |
| Throw any other exception | Auto-fail with `retries - 1` |

**Behaviour change:** if the handler itself already sent a terminal command for its own job
(`CompleteJobAsync`, `FailJobAsync` or `ThrowJobErrorAsync`), the worker sends no automatic
command afterwards. A handler that returns normally after such a call is not auto-completed, and
one that throws after it is not auto-failed. The command's outcome is succeeded or unknown, so a
second command would only fail or race the first. The skip is logged at debug level. Previously
the worker still sent an automatic complete when the handler returned.

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: ErrorHandling+ErrorHandlingFailure+ErrorHandlingFailureRequest -->
```csharp
// BPMN error — caught by error boundary events in the process model
throw new BpmnErrorException("INVALID_ORDER", "Order not found");

// Explicit failure with retry control
throw new JobFailureException("Service unavailable", retries: 2, retryBackOffMs: 5000);

// Explicit failure with the full request body: every JobFailRequest field
// (including variables) is forwarded; the worker injects only the lease token.
throw new JobFailureException(new JobFailRequest
{
    ErrorMessage = "Service unavailable",
    Retries = 2,
    RetryBackOff = 5000,
    Variables = new { lastError = "503" },
});
```

### Job Variables Are Untrusted Input

A job's `variables` and `customHeaders` are both **untrusted input**, but they come from different
places, so they are untrusted for different reasons:

- `variables` carry whatever was written into the process instance — by whoever started it, by an
  earlier service task, or by a form submission. A handler must treat them the way it would treat
  an HTTP request body, not the way it would treat its own configuration.
- `customHeaders` are defined in the process model (during modelling), not written by process
  starters, service tasks or forms. They are controlled by whoever can deploy or change the model.
  That is a narrower group than the one that controls `variables`, but it is still not your
  handler's own code, so validate them before you rely on them for anything sensitive.

What the SDK does:

- **Deserialization is explicit.** Variables reach the handler as `object` (a `JsonElement` at
  runtime) and are only materialised when you ask for a type, via `job.GetVariables<T>()` or
  `job.GetCustomHeaders<T>()`. There is no unrestricted type-name resolution: the payload cannot
  name a type for the SDK to load and instantiate. `System.Text.Json` will dispatch to
  polymorphic subtypes that *your own* target type declares (`[JsonDerivedType]`), which is your
  declaration rather than the payload's choice, and it will use converters you pass yourself.
- **Two sets of `JsonSerializerOptions` are involved.** The client's options parse the activation
  response and register a closed set — tolerant enums and the SDK's own key types.
  `TypedVariables.DefaultOptions`, which `GetVariables<T>()` uses when you pass no options of your
  own, registers no converters at all. Neither set does payload-driven type resolution.
- **Depth is bounded, and the bound is on the whole response.** The SDK sets no `MaxDepth` of its
  own, so the `System.Text.Json` default of **64** applies — to the activation response document
  as a whole, not to the variable payload in isolation. The envelope around a job (response
  object → `jobs` array → job object) consumes the first levels of that budget, so a variable
  payload has the remainder. A response nested deeper fails with a `JsonException` during
  activation, before the handler runs, rather than recursing without bound.
- **The SDK does not log variable payloads.** The worker logs job keys, worker names and statuses.
  There are indirect routes, though, and they differ by where the exception is raised:
  - An exception that escapes your handler and is not one of the SDK's own control exceptions is
    logged with its message and stack trace by the default logger, and its message is also sent to
    the broker as that job's failure message. That includes the `JsonException` that
    `job.GetVariables<T>()` throws, because you call it from the handler: on a payload that does
    not fit `T`, its message and path can name payload properties.
  - `JobFailureException` and `BpmnErrorException` are not logged by the worker, but their
    messages are sent to the broker (as the failure message, or as the BPMN error message), so
    they carry the same risk toward the broker. A handler cancelled by worker shutdown is
    not reported to the broker, and only a debug line naming the job key is logged; the job is
    left to time out.
  - A failure while the activation response is parsed (for example, nesting beyond the depth
    limit) happens before any handler exists. It is logged by the worker's poll loop, with the
    exception, but it is not sent to the broker, because there is no job to fail yet. A single
    job that cannot be converted after the response was parsed is logged at warning level with its
    exception and skipped, and is likewise not reported to the broker.
  - The exception to the poll-loop log is a parse failure on a lease token the worker asked for
    (`WithLease`). It does not reach that log: it is replaced by a `LeaseNotHonoredException`
    that faults the poll task, so it surfaces through the worker's `Completion` task (and
    `RunWorkersAsync`). That exception names a placeholder job key and the `withLease` flag, not
    payload content, and the original parse exception is not kept.

  A variable value or property name that ends up in an exception message therefore reaches the
  broker for handler exceptions, and the log for unexpected ones and activation failures (a
  rejected lease token excepted, as above). Nothing redacts exception contents: keep variable
  values out of the exception messages you throw.
- **Each job's payload is its own.** Every activated job gets its own wrapper over its own result,
  and `JsonElement` is immutable, so nothing is shared or mutated across concurrent handler tasks.

What the SDK does **not** do — your handler owns these:

- **No size limit.** There is no cap on the byte size of a variable payload, beyond the limits the
  broker itself enforces. A large payload is deserialized as given.
- **No schema validation.** The SDK checks the payload against no schema. `GetVariables<T>()` is
  a `System.Text.Json` conversion, so what it does with a mismatched payload is `System.Text.Json`
  behaviour. By default, for an ordinary DTO, properties that do not match `T` are ignored and
  missing ones keep their initializer or default (`null` for reference types). Members marked
  `required` or `[JsonRequired]` make an absent property throw a `JsonException`, and options you
  pass yourself (for example `UnmappedMemberHandling = Disallow`) can reject unmatched properties.
  Neither is a substitute for validating the values you depend on — ranges, formats, required
  fields — in the handler.
- **No sanitisation.** Strings arrive exactly as stored. Anything you pass onward to a shell, a
  SQL statement, a file path or an HTML page needs the same escaping you would apply to any
  external input.

Note on depth: 64 is the `System.Text.Json` default rather than a limit this SDK declares. Treat
it as the limit that applies today, not as a contract. Passing your own `JsonSerializerOptions`
to `GetVariables<T>()` can only *tighten* the bound on a job's variables: that element has already
been parsed off the activation response, so a larger `MaxDepth` there cannot admit a payload the
activation parse already rejected. The guarantee is qualified: it holds when no custom `MaxDepth`
is given and the element came from the activation response. Custom options passed to
`DeserializeAs` on an element that was parsed elsewhere can raise the limit, and an object that
is already a typed DTO skips conversion, so no depth bound is applied to it.

### Job Corrections (User Task Listeners)

When handling jobs from [user task listeners](https://docs.camunda.io/docs/components/concepts/user-task-listeners/), you can return a `JobCompletionRequest` to apply corrections to the task or deny the action. Return a `JobCompletionRequest` from the handler instead of a plain variables object:

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: JobCorrections -->
```csharp
client.CreateJobWorker(config, async (job, ct) =>
{
    // Apply corrections to the user task
    return new JobCompletionRequest
    {
        Variables = new { reviewed = true },
        Result = new JobResultUserTask
        {
            Corrections = new JobResultCorrections
            {
                Assignee = "new-assignee",
                Priority = 75,
                CandidateGroups = new List<string> { "managers" },
            },
        },
    };
});
```

`DueDate` and `FollowUpDate` are cleared with `ClearDueDate()` / `ClearFollowUpDate()`, which send an empty string. Leaving them `null` keeps the task's current value. Assigning the property after a clear replaces it, and the reverse is also true. The same methods exist on `Changeset` for `UpdateUserTaskAsync`:

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: JobCorrectionsClearDates -->
```csharp
client.CreateJobWorker(config, async (job, ct) =>
{
    return new JobCompletionRequest
    {
        Result = new JobResultUserTask
        {
            // Set the due date and remove the follow-up date. Leaving a date
            // unset (null) keeps the task's current value.
            Corrections = new JobResultCorrections
            {
                DueDate = DateTimeOffset.UtcNow.AddDays(7),
            }.ClearFollowUpDate(),
        },
    };
});
```

To deny the user task action (e.g. reject a completion):

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: JobCorrectionsDenied -->
```csharp
client.CreateJobWorker(config, async (job, ct) =>
{
    return new JobCompletionRequest
    {
        Result = new JobResultUserTask
        {
            Denied = true,
            DeniedReason = "Missing required fields",
        },
    };
});
```

### Void Handler (No Output Variables)

For handlers that don't return output variables, use the void overload:

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: VoidHandler+VoidHandlerBody -->
```csharp
public record NotificationInput(string Message);

client.CreateJobWorker(config, async (job, ct) =>
{
    await SendNotification(job.GetVariables<NotificationInput>()!, ct);
    // Auto-completes with no variables
});
```

### Configuration

| Property | Default | Description |
|---|---|---|
| `JobType` | *(required)* | BPMN task type to subscribe to |
| `JobTimeoutMs` | *(env / required)* | Job lock duration (ms). Falls back to `CAMUNDA_WORKER_TIMEOUT` env var. |
| `JobCommandRetry` | *(client config)* | Per-worker override of `UnfencedFailAndError` / `LeaseMarginMs` for job-command retry. See [Job commands](#job-commands). |
| `MaxConcurrentJobs` | `10` | Max in-flight jobs per worker. Falls back to `CAMUNDA_WORKER_MAX_CONCURRENT_JOBS` env var, then `10`. |
| `PollIntervalMs` | `500` | Delay between polls when idle |
| `PollTimeoutMs` | `null` | Long-poll timeout (null = broker default). Falls back to `CAMUNDA_WORKER_REQUEST_TIMEOUT` env var. |
| `FetchVariables` | `null` | Variable names to fetch (null = all) |
| `WorkerName` | auto | Worker name for logging. Falls back to `CAMUNDA_WORKER_NAME` env var. |
| `AutoStart` | `true` | Start polling on creation |
| `StartupJitterMaxSeconds` | `0` | Max random delay (seconds) before first poll. Falls back to `CAMUNDA_WORKER_STARTUP_JITTER_MAX_SECONDS` env var. |
| `TenantIds` | `null` | Tenant IDs to activate jobs for. Falls back to `CAMUNDA_TENANT_IDS`, then `[CAMUNDA_DEFAULT_TENANT_ID]`. Mutually exclusive with `TenantId`. |
| `TenantId` | `null` | Single-tenant convenience for `TenantIds`. Mutually exclusive with `TenantIds`. |
| `TenantFilter` | `null` | Tenant filtering strategy (`PROVIDED` / `ASSIGNED`). See [Multi-Tenant Workers](#multi-tenant-workers). Requires Camunda 8.9+. |

### Multi-Tenant Workers

A worker activates jobs for a fixed tenant set (`TenantIds` / `TenantId`), or delegates the choice to the server with `TenantFilter`:

| `TenantFilter` | Behavior |
|---|---|
| `null` / `PROVIDED` | Activate jobs for the tenants named in `TenantIds` / `TenantId`, falling back to `CAMUNDA_TENANT_IDS`, then the default tenant. |
| `ASSIGNED` | Activate jobs for whichever tenants are currently assigned to the authenticated client. No tenant IDs are sent. |

The fixed tenant set can also come from configuration, so a fleet of workers shares one tenant list:

```bash
export CAMUNDA_TENANT_IDS=acme,globex
```

```json
// appsettings.json — array or comma-separated string
{
  "Camunda": {
    "TenantIds": ["acme", "globex"]
  }
}
```

**Tenant precedence** (highest wins): `JobWorkerConfig.TenantIds` / `TenantId` > `CAMUNDA_TENANT_IDS` > `[CAMUNDA_DEFAULT_TENANT_ID]`. An empty `TenantIds` list counts as unset. `TenantFilter = ASSIGNED` opts out of the chain entirely — the configured tenant IDs are ignored, not sent.

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: MultiTenantWorker -->
```csharp
// Fixed tenant set — activate jobs for these tenants only
client.CreateJobWorker(
    new JobWorkerConfig
    {
        JobType = "process-order",
        JobTimeoutMs = 30_000,
        TenantIds = new[] { "acme", "globex" },
    },
    async (job, ct) => null);

// Dynamic tenant set — activate jobs for whichever tenants are currently
// assigned to the authenticated client. The server re-evaluates the
// assignment on every activation request, so tenants added or removed in
// Camunda take effect without restarting the worker.
client.CreateJobWorker(
    new JobWorkerConfig
    {
        JobType = "process-order",
        JobTimeoutMs = 30_000,
        TenantFilter = TenantFilterEnum.ASSIGNED,
    },
    async (job, ct) => null);
```

`ASSIGNED` re-reads the assignment on every activation request, so the worker picks up newly assigned tenants and drops removed ones without restarting and without the application querying or caching the tenant list. Notes:

- `ASSIGNED` cannot be combined with `TenantIds` or `TenantId` — the server would ignore them, so `CreateJobWorker` throws `ArgumentException` instead.
- `ASSIGNED` requires multi-tenancy to be enabled on the cluster; otherwise the activation request is rejected with HTTP 400.

### Heritable Worker Defaults

When running many workers with the same base configuration, you can set global defaults via environment variables. These apply to every worker created by the client unless the individual `JobWorkerConfig` explicitly overrides them.

| Environment Variable | Config Property | Type |
|---|---|---|
| `CAMUNDA_WORKER_TIMEOUT` | `JobTimeoutMs` | long |
| `CAMUNDA_WORKER_MAX_CONCURRENT_JOBS` | `MaxConcurrentJobs` | int |
| `CAMUNDA_WORKER_REQUEST_TIMEOUT` | `PollTimeoutMs` | long |
| `CAMUNDA_WORKER_NAME` | `WorkerName` | string |
| `CAMUNDA_WORKER_STARTUP_JITTER_MAX_SECONDS` | `StartupJitterMaxSeconds` | int |

**Precedence:** explicit `JobWorkerConfig` value > environment variable > hardcoded default.

```bash
export CAMUNDA_WORKER_TIMEOUT=30000
export CAMUNDA_WORKER_MAX_CONCURRENT_JOBS=8
export CAMUNDA_WORKER_NAME=order-service
```

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: WorkerDefaultsEnv -->
```csharp
// Workers inherit timeout, concurrency, and name from environment
client.CreateJobWorker(
    new JobWorkerConfig { JobType = "validate-order" },
    async (job, ct) => null);

client.CreateJobWorker(
    new JobWorkerConfig { JobType = "ship-order" },
    async (job, ct) => null);

// Per-worker override: this worker uses 32 concurrent jobs instead of the global 8
client.CreateJobWorker(
    new JobWorkerConfig { JobType = "bulk-import", MaxConcurrentJobs = 32 },
    async (job, ct) => null);
```

You can also pass defaults programmatically via the client constructor:

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: WorkerDefaultsClient -->
```csharp
var client = CamundaClient.Create(new CamundaOptions
{
    Config = new Dictionary<string, string>
    {
        ["CAMUNDA_WORKER_TIMEOUT"] = "30000",
        ["CAMUNDA_WORKER_MAX_CONCURRENT_JOBS"] = "8",
    },
});
```

### Concurrency

Jobs are dispatched as concurrent `Task`s on the .NET thread pool. `MaxConcurrentJobs` controls how many jobs may be in-flight simultaneously.

- **I/O-bound handlers** (HTTP calls, database queries): higher values like 32–128 improve throughput because `async` handlers release threads during `await` points — many jobs, few OS threads.
- **CPU-bound handlers**: set `MaxConcurrentJobs` to `Environment.ProcessorCount` to match cores.
- **Sequential processing**: set `MaxConcurrentJobs = 1`.

### Lifecycle

<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: WorkerLifecycle -->
```csharp
// Manual start/stop
var worker = client.CreateJobWorker(new JobWorkerConfig { JobType = "example", JobTimeoutMs = 30_000, AutoStart = false }, handler);
worker.Start();

// Graceful stop — waits up to 10s for in-flight jobs to finish
var result = await worker.StopAsync(gracePeriod: TimeSpan.FromSeconds(10));
// result.RemainingJobs, result.TimedOut

// Or stop all workers at once
await client.StopAllWorkersAsync(TimeSpan.FromSeconds(10));

// DisposeAsync stops workers automatically
await using var disposableClient = CamundaClient.Create();
```

## Migration Guide: v9 → v10

Upgrading from `Camunda.Orchestration.Sdk` v9 (Camunda 8.9) to v10 (Camunda 8.10)?

**→ See [MIGRATION.md](https://github.com/camunda/orchestration-cluster-api-csharp/blob/main/MIGRATION.md) for the full guide.**

In short: 55 client method parameters moved from `string` to semantic key types
(`GroupId`, `RoleId`, `MappingRuleId`, `ClientId`, `ClusterVariableName`), 26 types
were renamed, 45 bare-`string` properties became typed enums, and binary responses
now return `byte[]`. The compiler will point you at every affected call site.

```xml
<!-- The -* suffix is required while v10 is an alpha prerelease -->
<PackageReference Include="Camunda.Orchestration.Sdk" Version="10.*-*" />
```

## Contributing

See [MAINTAINER.md](MAINTAINER.md) for build instructions, project structure, and release strategy.

## License

[Apache 2.0](LICENSE)
