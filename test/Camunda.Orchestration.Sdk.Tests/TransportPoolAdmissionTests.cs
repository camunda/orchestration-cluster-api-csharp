using System.Net;
using System.Text;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Every REST call is admitted through the kernel's transport pool machine (#777, contract
/// decisions transport.pool-overflow / transport.capacity / transport.reuse): live requests
/// on the wire never exceed the cap, overflow follows FAIL_FAST / BLOCK, the connection pool
/// is sized from the machine and each call reports queuedMs / serverMs.
/// </summary>
public class TransportPoolAdmissionTests
{
    /// <summary>Holds every request until released; records the peak concurrency it saw.</summary>
    private sealed class GatedHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _live;
        private int _peak;
        private int _seen;

        public int Peak => Volatile.Read(ref _peak);
        public int Seen => Volatile.Read(ref _seen);

        public void Release() => _release.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _seen);
            var live = Interlocked.Increment(ref _live);
            int peak;
            while (live > (peak = Volatile.Read(ref _peak)) && Interlocked.CompareExchange(ref _peak, live, peak) != peak)
            {
            }
            try
            {
                await _release.Task.WaitAsync(ct);
                var body = request.RequestUri!.AbsolutePath.Contains("/documents/", StringComparison.Ordinal)
                    ? new ByteArrayContent([1, 2, 3])
                    : (HttpContent)new StringContent("{}", Encoding.UTF8, "application/json");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = body };
            }
            finally
            {
                Interlocked.Decrement(ref _live);
            }
        }
    }

    private static CamundaClient Client(HttpMessageHandler handler, int cap, string overflow, int maxWaitMs = 30_000) =>
        new(new CamundaOptions
        {
            Config = new Dictionary<string, string>
            {
                ["CAMUNDA_REST_ADDRESS"] = "https://mock.local",
                ["CAMUNDA_SDK_BACKPRESSURE_PROFILE"] = "LEGACY",
                ["CAMUNDA_SDK_HTTP_RETRY_MAX_ATTEMPTS"] = "1",
                ["CAMUNDA_SDK_HTTP_MAX_IN_FLIGHT"] = cap.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["CAMUNDA_SDK_HTTP_OVERFLOW"] = overflow,
                ["CAMUNDA_SDK_HTTP_MAX_WAIT_MS"] = maxWaitMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
            HttpMessageHandler = handler,
        });

    /// <summary>One call through each send path of the client (JSON, void, binary).</summary>
    private static readonly Func<CamundaClient, Task>[] SendPaths =
    [
        c => c.GetTopologyAsync(),
        c => c.GetDocumentAsync(DocumentId.AssumeExists("doc-1")),
        c => c.DeleteDocumentAsync(DocumentId.AssumeExists("doc-1")),
    ];

    private static async Task WaitUntil(Func<bool> condition)
    {
        // Safety net only: the conditions are set by the calls themselves.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("condition not reached");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task FailFast_CallOverCapRaises_AndWireNeverExceedsCap_OnEverySendPath()
    {
        foreach (var path in SendPaths)
        {
            var handler = new GatedHandler();
            using var client = Client(handler, cap: 2, overflow: "FAIL_FAST");
            var admitted = new[] { path(client), path(client) };
            await WaitUntil(() => handler.Seen == 2);

            var ex = await Assert.ThrowsAsync<TransportPoolExhaustedException>(() => path(client));
            Assert.Equal(2, ex.Cap);

            handler.Release();
            await Task.WhenAll(admitted);
            Assert.Equal(2, handler.Peak);
            Assert.Equal(2, handler.Seen);
            Assert.Equal(0, client.Pool.InFlight);
        }
    }

    [Fact]
    public async Task Block_WaitsInTheKernel_ThenSends()
    {
        var handler = new GatedHandler();
        using var client = Client(handler, cap: 1, overflow: "BLOCK");
        var calls = Enumerable.Range(0, 4).Select(_ => client.GetTopologyAsync()).ToArray();
        await WaitUntil(() => handler.Seen == 1);
        Assert.Equal(1, client.Pool.InFlight);

        handler.Release();
        await Task.WhenAll(calls);
        Assert.Equal(1, handler.Peak);
        Assert.Equal(4, handler.Seen);
        Assert.Equal(0, client.Pool.InFlight);
        // Keep-alive: one connection carried every call.
        Assert.Equal(1, client.Pool.OpenConnections);
    }

    [Fact]
    public async Task Block_RejectsAfterMaxWait()
    {
        var handler = new GatedHandler();
        using var client = Client(handler, cap: 1, overflow: "BLOCK", maxWaitMs: 50);
        var first = client.GetTopologyAsync();
        await WaitUntil(() => handler.Seen == 1);

        var ex = await Assert.ThrowsAsync<TransportPoolExhaustedException>(() => client.GetTopologyAsync());
        Assert.True(ex.WaitedMs >= 50, $"waited {ex.WaitedMs} ms");

        handler.Release();
        await first;
        Assert.Equal(1, handler.Seen);
    }

    [Fact]
    public async Task CancelledWaiter_LeavesNoSlotBehind()
    {
        var handler = new GatedHandler();
        using var client = Client(handler, cap: 1, overflow: "BLOCK");
        var first = client.GetTopologyAsync();
        await WaitUntil(() => handler.Seen == 1);

        using var cts = new CancellationTokenSource();
        var waiting = client.GetTopologyAsync(cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        var third = client.GetTopologyAsync();
        handler.Release();
        await Task.WhenAll(first, third);
        Assert.Equal(2, handler.Seen);
        Assert.Equal(0, client.Pool.InFlight);
    }

    [Fact]
    public async Task EachCall_ReportsQueuedAndServerMs()
    {
        var handler = new GatedHandler();
        handler.Release();
        using var client = Client(handler, cap: 4, overflow: "FAIL_FAST");
        var timings = new List<(long Queued, long Server)>();
        client.CallTimed = (q, s) =>
        {
            lock (timings)
                timings.Add((q, s));
        };
        await client.GetTopologyAsync();
        await client.GetTopologyAsync();
        Assert.Equal(2, timings.Count);
        Assert.All(timings, t =>
        {
            Assert.True(t.Queued >= 0);
            Assert.True(t.Server >= 0);
        });
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(64, 64)]
    [InlineData(256, 256)]
    public void ConnectionPool_IsSizedFromTheMachine(int cap, int connections)
    {
        using var client = Client(new GatedHandler(), cap, "BLOCK");
        Assert.Equal(connections, client.Pool.Connections);
        Assert.Equal(cap, client.Pool.Cap);
    }

    [Fact]
    public void Defaults_Block256_Wait30s()
    {
        var config = ConfigurationHydrator.Hydrate(env: new Dictionary<string, string?>());
        Assert.Equal(256, config.Transport.MaxInFlight);
        Assert.Equal(TransportOverflow.Block, config.Transport.Overflow);
        Assert.Equal(30_000, config.Transport.MaxWaitMs);
    }

    [Theory]
    [InlineData("CAMUNDA_SDK_HTTP_OVERFLOW", "sometimes")]
    [InlineData("CAMUNDA_SDK_HTTP_MAX_IN_FLIGHT", "0")]
    [InlineData("CAMUNDA_SDK_HTTP_MAX_WAIT_MS", "-1")]
    public void InvalidTransportConfig_IsRejected(string key, string value)
    {
        var ex = Assert.Throws<CamundaConfigurationException>(() =>
            ConfigurationHydrator.Hydrate(env: new Dictionary<string, string?> { [key] = value }));
        Assert.Contains(ex.Errors, e => e.Key == key);
    }

    [Fact]
    public void FailFastOverflow_AcceptsDashedSpelling()
    {
        var config = ConfigurationHydrator.Hydrate(env: new Dictionary<string, string?> { ["CAMUNDA_SDK_HTTP_OVERFLOW"] = "fail-fast" });
        Assert.Equal(TransportOverflow.FailFast, config.Transport.Overflow);
    }
}
