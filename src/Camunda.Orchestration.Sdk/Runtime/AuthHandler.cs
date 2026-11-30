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
    private readonly string? _basicHeader;
    private readonly ILogger _logger;

    public AuthHandler(CamundaConfig config, HttpMessageHandler? inner, ILogger? logger, TimeProvider timeProvider, IRandomSource randomSource)
        : base(inner ?? new HttpClientHandler())
    {
        _config = config;
        _logger = logger ?? NullLogger.Instance;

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
                    _basicHeader = $"Basic {encoded}";
                }
                break;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (_oauth != null)
        {
            // Use a separate HttpClient for token fetches to avoid recursion.
            // Apply TLS handler so token requests also use custom certificates.
            var tlsHandler = TlsHelper.BuildHandler(_config.Tls);
            using var tokenClient = tlsHandler != null ? new HttpClient(tlsHandler) : new HttpClient();
            var token = await _oauth.GetTokenAsync(tokenClient, ct);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        else if (_basicHeader != null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", _basicHeader);
        }

        // A job-command retry bound by a lease cutoff must not be sent once the cutoff passed,
        // which token acquisition above may have taken it past.
        JobCommandCutoffException.Check(request);
        return await base.SendAsync(request, ct);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _oauth?.Dispose();
        base.Dispose(disposing);
    }

    // Expose for tests
    internal OAuthManager? OAuthManagerInternal => _oauth;
}
