using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Camunda.Orchestration.Sdk;

/// <summary>
/// Auth handler that injects authentication headers into HTTP requests.
/// Installed as a DelegatingHandler in the HttpClient pipeline.
/// </summary>
internal sealed class AuthHandler : DelegatingHandler
{
    private readonly CamundaConfig _config;
    private readonly OAuthManager? _oauth;
    private readonly string? _staticHeader;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly object _tokenClientGate = new();
    private HttpClient? _tokenClient;
    private bool _disposed;

    /// <summary>
    /// Data key marking an exception whose 401/403 was already published to
    /// <see cref="CredentialRejected"/>, so the send path does not record it again.
    /// </summary>
    internal const string AuthRejectionRecordedDataKey = "Camunda.AuthRejectionRecorded";

    /// <summary>
    /// Receives a token-endpoint 401/403 under the refresh lock, before queued callers re-check
    /// admission, so they observe the hold it establishes (activate.auth-backoff).
    /// </summary>
    internal Action<int>? CredentialRejected { get; set; }

    public AuthHandler(CamundaConfig config, HttpMessageHandler? inner, ILogger? logger, TimeProvider timeProvider, IRandomSource randomSource)
        : base(inner ?? new HttpClientHandler())
    {
        _config = config;
        _logger = logger ?? NullLogger.Instance;
        _timeProvider = timeProvider;

        switch (config.Auth.Strategy)
        {
            case AuthStrategy.OAuth:
                _oauth = new OAuthManager(config, _logger, timeProvider, randomSource);
                break;
            case AuthStrategy.Basic:
                if (config.Auth.Basic is { Username: not null, Password: not null })
                {
                    var encoded = Convert.ToBase64String(
                        Encoding.UTF8.GetBytes($"{config.Auth.Basic.Username}:{config.Auth.Basic.Password}"));
                    _staticHeader = $"Basic {encoded}";
                }
                break;
            case AuthStrategy.Bearer:
                if (!string.IsNullOrWhiteSpace(config.Auth.Bearer?.Token))
                    _staticHeader = $"Bearer {config.Auth.Bearer.Token}";
                break;
        }
    }

    private void OnTokenFetchFailure(Exception ex)
    {
        if (CredentialRejected is { } publish && CamundaClient.AuthRejectionStatus(ex) is { } status)
        {
            publish(status);
            ex.Data[AuthRejectionRecordedDataKey] = true;
        }
        TransportAdmission.ClaimOnCredentialFailure();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            if (_oauth != null)
            {
                // A gated send (the worker's auth probe) must not fetch tokens while the shared
                // auth hold is active; and a failed fetch still spends the probe, so the window
                // advances (activate.auth-backoff). Both are re-checked under the refresh lock: a
                // caller queued behind a failing fetch must see the hold that failure renewed.
                TransportAdmission.EnsureMayAcquireCredentials();
                string token;
                try
                {
                    token = await _oauth.GetTokenAsync(GetTokenClient(),
                        beforeFetch: TransportAdmission.EnsureMayAcquireCredentials,
                        onFetchFailure: OnTokenFetchFailure, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not CamundaClient.SendNotAdmittedException)
                {
                    // Failures outside the fetch itself (e.g. building the token client); the
                    // claim is one-shot, so this is a no-op when the lock-held hook already ran.
                    TransportAdmission.ClaimOnCredentialFailure();
                    throw;
                }
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            else if (_staticHeader != null)
            {
                request.Headers.TryAddWithoutValidation("Authorization", _staticHeader);
            }

            // Authentication may have waited (token fetch): an unfenced job command whose lease
            // lapsed meanwhile must not reach the wire (#606).
            JobCommandLedger.EnsureHeldAtTransport(_timeProvider.GetUtcNow().ToUnixTimeMilliseconds());

            // A send gated on admission (the worker's auth probe) claims it only now, after any
            // token wait, so callers held up by one shared refresh cannot all send together.
            TransportAdmission.EnsureAdmittedAtTransport();
        }
        catch (Exception ex)
        {
            // Nothing reached the wire yet: a timeout or failure here (e.g. waiting for the
            // OAuth refresh lock) proves the call was not applied, so it stays retryable (#717).
            ex.Data[HttpRetryExecutor.NotSentDataKey] = true;
            throw;
        }

        return await base.SendAsync(request, ct);
    }

    /// <summary>
    /// The HttpClient used for token-endpoint calls, created on first use and reused for the
    /// lifetime of this handler.
    ///
    /// <para>It is separate from the pipeline's own client so that a token fetch does not recurse
    /// back through this handler, and it carries the TLS handler so token requests present the
    /// same custom certificates as everything else.</para>
    ///
    /// <para>One per handler, not one per request: an HttpClient owns a connection pool, so
    /// building and disposing one on every outbound call left sockets in TIME_WAIT (port
    /// exhaustion under sustained load), gave the token endpoint a cold TLS handshake every
    /// refresh, and — with mTLS configured — re-read and re-parsed the certificate and key from
    /// disk on the hot path of every single request.</para>
    ///
    /// <para>The consequence is that certificate and key files are read on the first token fetch
    /// and not again: rotating them on disk takes effect when a new client is created, which is
    /// also how the API connection built in <c>CamundaClient</c> already behaves.</para>
    /// </summary>
    private HttpClient GetTokenClient()
    {
        lock (_tokenClientGate)
        {
            // A send already in flight can reach this gate after Dispose has released the
            // client. Without this it would build a replacement that nothing ever disposes.
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Left unset when BuildHandler throws (a missing certificate file, say), so the next
            // send retries the build rather than caching the failure for the handler's lifetime.
            if (_tokenClient == null)
            {
                var tlsHandler = TlsHelper.BuildHandler(_config.Tls);
                _tokenClient = tlsHandler != null ? new HttpClient(tlsHandler) : new HttpClient();
            }

            return _tokenClient;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _oauth?.Dispose();

            lock (_tokenClientGate)
            {
                _disposed = true;
                _tokenClient?.Dispose();
                _tokenClient = null;
            }
        }

        base.Dispose(disposing);
    }

    // Expose for tests
    internal OAuthManager? OAuthManagerInternal => _oauth;
}
