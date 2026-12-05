using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Static bearer token auth (CAMUNDA_AUTH_STRATEGY=BEARER), needed for Nano >= 0.16.0.
/// </summary>
public class BearerAuthTests
{
    private const string Token = "sentinel-bearer-token-cccc";

    [Fact]
    public void Explicit_bearer_strategy_is_parsed()
    {
        var config = ConfigurationHydrator.Hydrate(env: new Dictionary<string, string?>
        {
            ["CAMUNDA_AUTH_STRATEGY"] = "BEARER",
            ["CAMUNDA_BEARER_TOKEN"] = Token,
        });

        Assert.Equal(AuthStrategy.Bearer, config.Auth.Strategy);
        Assert.Equal(Token, config.Auth.Bearer!.Token);
    }

    [Fact]
    public void Bearer_is_inferred_when_only_the_token_is_set()
    {
        var config = ConfigurationHydrator.Hydrate(env: new Dictionary<string, string?>
        {
            ["CAMUNDA_BEARER_TOKEN"] = Token,
        });

        Assert.Equal(AuthStrategy.Bearer, config.Auth.Strategy);
        Assert.Equal(Token, config.Auth.Bearer!.Token);
    }

    [Fact]
    public void OAuth_inference_keeps_precedence_over_bearer()
    {
        var config = ConfigurationHydrator.Hydrate(env: new Dictionary<string, string?>
        {
            ["CAMUNDA_BEARER_TOKEN"] = Token,
            ["CAMUNDA_OAUTH_URL"] = "https://auth.example/token",
            ["CAMUNDA_CLIENT_ID"] = "id",
            ["CAMUNDA_CLIENT_SECRET"] = "secret",
        });

        Assert.Equal(AuthStrategy.OAuth, config.Auth.Strategy);
        Assert.Null(config.Auth.Bearer);
    }

    [Fact]
    public void Explicit_strategy_is_not_overridden_by_a_token()
    {
        var config = ConfigurationHydrator.Hydrate(env: new Dictionary<string, string?>
        {
            ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
            ["CAMUNDA_BEARER_TOKEN"] = Token,
        });

        Assert.Equal(AuthStrategy.None, config.Auth.Strategy);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Bearer_without_a_token_fails_at_client_construction(string? token)
    {
        var cfg = new Dictionary<string, string>
        {
            [ConfigKeys.RestAddress] = "https://mock.local",
            [ConfigKeys.AuthStrategy] = "BEARER",
        };
        if (token != null)
            cfg[ConfigKeys.BearerToken] = token;

        var ex = Assert.Throws<CamundaConfigurationException>(() =>
            new CamundaClient(new CamundaOptions { Config = cfg, Env = new Dictionary<string, string?>(), HttpMessageHandler = new MockHttpMessageHandler() }));
        Assert.Contains(ex.Errors, e => e.Code == ConfigErrorCode.MissingRequired && e.Message.Contains(ConfigKeys.BearerToken));
    }

    [Fact]
    public void Bearer_token_is_redacted_in_config_dumps()
    {
        var descriptor = ConfigSchema.All.Single(d => d.EnvVar == ConfigKeys.BearerToken);
        Assert.True(descriptor.Secret);
    }

    [Fact]
    public async Task Every_request_carries_the_bearer_header_including_the_topology_probe()
    {
        using var server = new LoopbackServer();
        using var camunda = new CamundaClient(new CamundaOptions
        {
            Env = new Dictionary<string, string?>(),
            Config = new Dictionary<string, string>
            {
                [ConfigKeys.RestAddress] = server.BaseUrl,
                [ConfigKeys.BearerToken] = Token,
                [ConfigKeys.HttpRetryMaxAttempts] = "1",
            },
        });

        // Topology probe.
        await Record.ExceptionAsync(() => camunda.GetTopologyAsync());
        // A regular REST operation.
        await Record.ExceptionAsync(() => camunda.CancelBatchOperationAsync(BatchOperationKey.AssumeExists("123")));

        var requests = server.Requests;
        Assert.Contains(requests, r => r.Path.EndsWith("/topology", StringComparison.Ordinal));
        Assert.Contains(requests, r => r.Path.Contains("/batch-operations/123", StringComparison.Ordinal));
        Assert.All(requests, r => Assert.Equal($"Bearer {Token}", r.Authorization));
    }

    /// <summary>Minimal HTTP/1.1 server on loopback that records each request's path and Authorization header.</summary>
    private sealed class LoopbackServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentQueue<(string Path, string? Authorization)> _requests = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public LoopbackServer()
        {
            _listener.Start();
            _loop = Task.Run(AcceptLoopAsync);
        }

        public string BaseUrl => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public IReadOnlyList<(string Path, string? Authorization)> Requests => _requests.ToList();

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception)
                {
                    return;
                }
                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                while (true)
                {
                    var requestLine = await reader.ReadLineAsync();
                    if (string.IsNullOrEmpty(requestLine))
                        return;
                    string? auth = null;
                    var contentLength = 0;
                    string? line;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                    {
                        var idx = line.IndexOf(':');
                        var name = line[..idx].Trim();
                        var value = line[(idx + 1)..].Trim();
                        if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                            auth = value;
                        else if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                            contentLength = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                    }
                    if (contentLength > 0)
                    {
                        var buf = new char[contentLength];
                        var read = 0;
                        while (read < contentLength)
                        {
                            var n = await reader.ReadAsync(buf.AsMemory(read));
                            if (n == 0)
                                break;
                            read += n;
                        }
                    }
                    _requests.Enqueue((requestLine.Split(' ')[1], auth));
                    var response = "HTTP/1.1 204 No Content\r\nContent-Length: 0\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
                    await stream.FlushAsync();
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            try
            { _loop.GetAwaiter().GetResult(); }
            catch (Exception) { }
            _stop.Dispose();
        }
    }
}
