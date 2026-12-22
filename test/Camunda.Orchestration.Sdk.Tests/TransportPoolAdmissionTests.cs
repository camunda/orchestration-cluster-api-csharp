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
    /// <summary>A clock the test sets by hand; its timers never fire, so only wake-ups move waiters.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _now;
        private readonly long _stepPerRead;

        public ManualClock(long stepPerRead = 0) => _stepPerRead = stepPerRead;

        public void Set(long ms) => Interlocked.Exchange(ref _now, ms);

        public override DateTimeOffset GetUtcNow() =>
            DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Add(ref _now, _stepPerRead) - _stepPerRead);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new NeverTimer();

        private sealed class NeverTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task FirstAdmissionAttempt_IsImmediate_EvenWhenTheClockMovesBeforeIt(int maxWaitMs)
    {
        // Every clock read advances 5 ms: an elapsed-time reading before the first attempt
        // would exceed MaxWaitMs and reject a call an empty pool can admit.
        var pool = new TransportPool(new TransportConfig { MaxInFlight = 1, Overflow = TransportOverflow.Block, MaxWaitMs = maxWaitMs }, new ManualClock(stepPerRead: 5));
        using var lease = await pool.AcquireAsync(CancellationToken.None);
        Assert.Equal(1, pool.InFlight);
    }

    [Fact]
    public async Task WokenWaiter_RejectedAtItsDeadline_PassesTheWakeUpOn()
    {
        var clock = new ManualClock();
        var pool = new TransportPool(new TransportConfig { MaxInFlight = 1, Overflow = TransportOverflow.Block, MaxWaitMs = 100 }, clock);
        var holder = await pool.AcquireAsync(CancellationToken.None);
        var b = pool.AcquireAsync(CancellationToken.None).AsTask();
        clock.Set(50);
        var c = pool.AcquireAsync(CancellationToken.None).AsTask();
        await WaitUntil(() => !b.IsCompleted && !c.IsCompleted);
        await Task.Delay(50);
        // B is past its deadline, C is not: B is woken, rejected, and must hand the slot to C.
        clock.Set(120);
        holder.Dispose();
        await Assert.ThrowsAsync<TransportPoolExhaustedException>(() => b);
        using var lease = await c.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, pool.InFlight);
    }

    [Fact]
    public async Task WokenWaiter_Cancelled_PassesTheWakeUpOn()
    {
        var clock = new ManualClock();
        var pool = new TransportPool(new TransportConfig { MaxInFlight = 1, Overflow = TransportOverflow.Block, MaxWaitMs = 100_000 }, clock);
        var holder = await pool.AcquireAsync(CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var b = pool.AcquireAsync(cts.Token).AsTask();
        var c = pool.AcquireAsync(CancellationToken.None).AsTask();
        await Task.Delay(50);
        // Wake B and cancel it in one step under the pool's view: whichever B observes first,
        // the freed slot must reach C.
        cts.Cancel();
        holder.Dispose();
        try
        {
            (await b).Dispose();
        }
        catch (OperationCanceledException)
        {
        }
        using var lease = await c.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, pool.InFlight);
    }

    private static Task SendCommand(CamundaClient client, string command, CancellationToken ct = default) => command switch
    {
        "completion" => client.CompleteJobAsync(JobKey.AssumeExists("1"), new JobCompletionRequest(), ct),
        "failure" => client.FailJobAsync(JobKey.AssumeExists("1"), new JobFailRequest(), ct),
        _ => client.ThrowJobErrorAsync(JobKey.AssumeExists("1"), new JobErrorRequest { ErrorCode = "E" }, ct),
    };

    public static IEnumerable<object[]> UnsentCommandExits()
    {
        foreach (var command in new[] { "completion", "failure", "error" })
        {
            foreach (var exit in new[] { "overflow", "cancelled-wait" })
            {
                foreach (var next in new[] { "completion", "failure", "error" })
                    yield return new object[] { command, exit, next };
            }
        }
    }

    [Theory]
    [MemberData(nameof(UnsentCommandExits))]
    public async Task JobCommand_RefusedOrCancelledByThePool_DoesNotSettleTheActivation(string command, string exit, string next)
    {
        // A command the pool never admitted was not sent: it must not claim the activation's
        // settlement, so any later command for the same activation can still be sent.
        var handler = new GatedHandler();
        using var client = Client(handler, cap: 1, overflow: exit == "overflow" ? "FAIL_FAST" : "BLOCK");
        using var scope = JobCommandLedger.Enter("1", out _);
        var holder = client.GetTopologyAsync();
        await WaitUntil(() => handler.Seen == 1);

        if (exit == "overflow")
        {
            await Assert.ThrowsAsync<TransportPoolExhaustedException>(() => SendCommand(client, command));
        }
        else
        {
            using var cts = new CancellationTokenSource();
            var queued = SendCommand(client, command, cts.Token);
            await WaitUntil(() => client.Pool.Waiting == 1);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        }

        handler.Release();
        await holder;
        await SendCommand(client, next);
        Assert.Equal(2, handler.Seen);
    }

    [Fact]
    public async Task SuppliedHttpClient_ClaimsSendAdmission_OnlyAfterPoolAdmission()
    {
        // A caller-supplied HttpClient has no auth handler: the one-shot send gate must still be
        // claimed at the send itself, after a BLOCK wait in the pool, never before it.
        var handler = new GatedHandler();
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://mock.local/v2/") };
        using var client = new CamundaClient(new CamundaOptions
        {
            Config = new Dictionary<string, string>
            {
                ["CAMUNDA_REST_ADDRESS"] = "https://mock.local",
                ["CAMUNDA_SDK_BACKPRESSURE_PROFILE"] = "LEGACY",
                ["CAMUNDA_SDK_HTTP_RETRY_MAX_ATTEMPTS"] = "1",
                ["CAMUNDA_SDK_HTTP_MAX_IN_FLIGHT"] = "1",
                ["CAMUNDA_SDK_HTTP_OVERFLOW"] = "BLOCK",
            },
            HttpClient = httpClient,
        });
        var holder = client.GetTopologyAsync();
        await WaitUntil(() => handler.Seen == 1);

        var open = false;
        var claims = 0;
        var probe = client.ActivateJobsSingleAttemptAsync(
            new JobActivationRequest { Type = "t", MaxJobsToActivate = 1, Timeout = 1000 },
            admit: () =>
            {
                Interlocked.Increment(ref claims);
                return Volatile.Read(ref open);
            });
        await WaitUntil(() => client.Pool.Waiting == 1);
        Assert.Equal(0, Volatile.Read(ref claims));

        // Availability changes while the probe waits: the claim sees the state at the send.
        Volatile.Write(ref open, true);
        handler.Release();
        await holder;
        await probe;
        Assert.Equal(1, Volatile.Read(ref claims));
        Assert.Equal(2, handler.Seen);
    }
}

