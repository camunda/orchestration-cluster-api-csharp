using Microsoft.Extensions.Logging;

namespace Camunda.Orchestration.Sdk;

/// <summary>
/// OAuth token management with singleflight refresh, caching, and retry.
/// Mirrors the JS SDK's OAuthManager.
/// </summary>
internal sealed class OAuthManager : IDisposable, IAsyncDisposable
{
    private readonly CamundaConfig _config;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly IRandomSource _randomSource;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private OAuthToken? _token;

    internal sealed class OAuthToken
    {
        public required string AccessToken { get; init; }
        public required long ExpiresAtEpochMs { get; init; }
        public required long ObtainedAtEpochMs { get; init; }
    }

    public OAuthManager(CamundaConfig config, ILogger logger, TimeProvider timeProvider, IRandomSource randomSource)
    {
        _config = config;
        _logger = logger;
        _timeProvider = timeProvider;
        _randomSource = randomSource;
    }

    public Task<string> GetTokenAsync(HttpClient httpClient, CancellationToken ct = default)
        => GetTokenAsync(httpClient, beforeFetch: null, onFetchFailure: null, ct);

    /// <param name="httpClient">Client used for the token endpoint.</param>
    /// <param name="beforeFetch">Runs under the refresh lock immediately before a token fetch
    /// (not on a cache hit); may throw to refuse the fetch. Lets callers re-check admission after
    /// queueing behind another caller's refresh.</param>
    /// <param name="onFetchFailure">Runs under the refresh lock with the failure when a fetch fails,
    /// before the lock is released, so queued callers observe its effects.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<string> GetTokenAsync(HttpClient httpClient, Action? beforeFetch, Action<Exception>? onFetchFailure,
        CancellationToken ct = default)
    {
        if (_token != null && !ShouldRefresh(_token))
            return _token.AccessToken;

        await _refreshLock.WaitAsync(ct);
        try
        {
            // Double-check after acquiring lock
            if (_token != null && !ShouldRefresh(_token))
                return _token.AccessToken;

            beforeFetch?.Invoke();
            try
            {
                return await FetchAndStoreAsync(httpClient, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                onFetchFailure?.Invoke(ex);
                throw;
            }
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task<string> ForceRefreshAsync(HttpClient httpClient, CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct);
        try
        {
            return await FetchAndStoreAsync(httpClient, ct);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public void ClearCache()
    {
        _token = null;
    }

    public void Dispose()
    {
        _refreshLock.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        _refreshLock.Dispose();
        return ValueTask.CompletedTask;
    }

    private bool ShouldRefresh(OAuthToken token)
    {
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        const int refreshLeadMs = 5000;
        return now >= token.ExpiresAtEpochMs - refreshLeadMs;
    }

    private async Task<string> FetchAndStoreAsync(HttpClient httpClient, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_config.OAuth.ClientId) || string.IsNullOrEmpty(_config.OAuth.ClientSecret))
            throw new CamundaAuthException(CamundaAuthErrorCode.OAuthConfigMissing, "Missing OAuth client credentials");

        var max = _config.OAuth.Retry.Max;
        var baseDelay = _config.OAuth.Retry.BaseDelayMs;
        Exception? lastError = null;
        var attempts = 0;

        for (var attempt = 0; attempt < max; attempt++)
        {
            try
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug("OAuth token attempt {Attempt}/{Max}", attempt + 1, max);

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                // Deliberately real time, not the injected clock: this is a liveness bound
                // on a network call, and pinning it would let a hung token endpoint block
                // forever when the caller passes no cancellation token.
#pragma warning disable RS0030 // liveness bound: must fire regardless of the injected clock
                cts.CancelAfter(_config.OAuth.TimeoutMs);
#pragma warning restore RS0030

                var body = new FormUrlEncodedContent(BuildTokenRequestBody());

                using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, _config.OAuth.OAuthUrl) { Content = body };
                SdkUserAgent.Apply(tokenRequest, _config.UserAgent, httpClient.DefaultRequestHeaders.UserAgent);
                var response = await httpClient.SendAsync(tokenRequest, cts.Token);
                response.EnsureSuccessStatusCode();

                var json = await response.Content.ReadFromJsonAsync<TokenResponse>(cts.Token)
                           ?? throw new CamundaAuthException(CamundaAuthErrorCode.TokenParseFailed, "Empty token response");

                if (string.IsNullOrEmpty(json.AccessToken) || json.ExpiresIn <= 0)
                    throw new CamundaAuthException(CamundaAuthErrorCode.TokenParseFailed, "Missing access_token or expires_in in response");

                var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                var lifetimeMs = json.ExpiresIn * 1000L;
                var skewBuffer = Math.Max(30000, (long)(lifetimeMs * 0.05));

                _token = new OAuthToken
                {
                    AccessToken = json.AccessToken,
                    ObtainedAtEpochMs = now,
                    ExpiresAtEpochMs = now + lifetimeMs - skewBuffer,
                };

                if (_logger.IsEnabled(LogLevel.Information))
                    _logger.LogInformation("Token fetched; effective expiry (s)={Expiry}",
                        Math.Round((_token.ExpiresAtEpochMs - now) / 1000.0));

                return _token.AccessToken;
            }
            catch (Exception ex) when (ex is not CamundaAuthException)
            {
                lastError = ex;
                attempts = attempt + 1;
                // A credential rejection (401/403) is not transient: retrying it would pace it as
                // a transient failure, and a later transient failure would mask it as lastError.
                // Stop here so it surfaces as an auth rejection and drives the auth backoff.
                if (attempt + 1 >= max || CamundaClient.AuthRejectionStatus(ex) is not null)
                    break;

                var delay = baseDelay * (int)Math.Pow(2, attempt);
                var jitter = (int)(delay * 0.2 * (_randomSource.NextDouble() - 0.5));
                await Task.Delay(TimeSpan.FromMilliseconds(delay + jitter), _timeProvider, ct);
            }
        }

        throw new CamundaAuthException(
            CamundaAuthErrorCode.TokenFetchFailed,
            $"Failed to fetch token after {attempts} attempt(s): {lastError?.Message ?? "unknown"}",
            lastError);
    }

    private List<KeyValuePair<string, string>> BuildTokenRequestBody()
    {
        var body = new List<KeyValuePair<string, string>>
        {
            new("grant_type", _config.OAuth.GrantType),
            new("client_id", _config.OAuth.ClientId!),
            new("client_secret", _config.OAuth.ClientSecret!),
            new("audience", _config.TokenAudience),
        };
        if (!string.IsNullOrEmpty(_config.OAuth.Scope))
            body.Add(new("scope", _config.OAuth.Scope));
        return body;
    }

    // Internal test helper
    internal void Debug_SetTokenExpiry(long epochMs)
    {
        if (_token != null)
            _token = new OAuthToken
            {
                AccessToken = _token.AccessToken,
                ObtainedAtEpochMs = _token.ObtainedAtEpochMs,
                ExpiresAtEpochMs = epochMs,
            };
    }

    private sealed class TokenResponse
    {
        public string? AccessToken { get; init; }
        public int ExpiresIn { get; init; }
        public string? TokenType { get; init; }
        public string? Scope { get; init; }
    }
}

/// <summary>
/// Auth error codes matching the JS SDK.
/// </summary>
public enum CamundaAuthErrorCode
{
    TokenFetchFailed,
    TokenParseFailed,
    TokenExpired,
    OAuthConfigMissing,
    BasicCredentialsMissing,
}

/// <summary>
/// Authentication-specific exception.
/// </summary>
public sealed class CamundaAuthException : Exception
{
    public CamundaAuthErrorCode Code { get; }

    public CamundaAuthException(CamundaAuthErrorCode code, string message, Exception? inner = null)
        : base($"{code}: {message}", inner)
    {
        Code = code;
    }
}

// JSON deserialization helper using snake_case for OAuth responses
internal static class HttpContentExtensions
{
    private static readonly System.Text.Json.JsonSerializerOptions s_snakeCaseOptions = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower,
    };

    public static async Task<T?> ReadFromJsonAsync<T>(this HttpContent content, CancellationToken ct = default)
    {
        var stream = await content.ReadAsStreamAsync(ct);
        return await System.Text.Json.JsonSerializer.DeserializeAsync<T>(stream, s_snakeCaseOptions, ct);
    }
}
