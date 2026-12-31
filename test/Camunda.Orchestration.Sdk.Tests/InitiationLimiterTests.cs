using System.Net;
using Camunda.Orchestration.Sdk.Contract;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// The initiation cap through the real client: <c>CAMUNDA_SDK_INITIATION_MAX_IN_FLIGHT</c>,
/// <c>_OVERFLOW</c> and <c>_MAX_WAIT_MS</c> drive the kernel's <see cref="InitiationLimiterState"/>
/// for every initiating call, and for nothing else.
/// </summary>
public class InitiationLimiterTests
{
    private static readonly TimeSpan SafetyNet = TimeSpan.FromSeconds(10);

    public static IEnumerable<object[]> Operations() =>
        HttpRetryExecutor.InitiatingOperationIds.Select(o => new object[] { o });

    /// <summary>Holds every request until <see cref="Finish"/>, then answers 400 (which ends any call).</summary>
    private sealed class HoldingHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _arrived = new(0);
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);
        public void Finish() => _finish.TrySetResult();
        public async Task ArrivedAsync() => Assert.True(await _arrived.WaitAsync(SafetyNet));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            _arrived.Release();
            await _finish.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
        }
    }

    private static CamundaClient CreateClient(HttpMessageHandler handler, params (string Key, string Value)[] settings)
    {
        var config = new Dictionary<string, string>
        {
            ["CAMUNDA_REST_ADDRESS"] = "http://mock.local/v2",
            ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
        };
        foreach (var (key, value) in settings)
            config[key] = value;
        return new CamundaClient(new CamundaOptions { Config = config, HttpMessageHandler = handler });
    }

    private static Task Call(CamundaClient c, string op, CancellationToken ct = default) => op switch
    {
        "createProcessInstance" => c.CreateProcessInstanceAsync(
            new ProcessInstanceCreationInstructionById { ProcessDefinitionId = ProcessDefinitionId.AssumeExists("p") }, ct: ct),
        "createDeployment" => c.CreateDeploymentAsync(
            new MultipartFormDataContent { { new StringContent("<definitions/>"), "resources", "p.bpmn" } }, ct: ct),
        "publishMessage" => c.PublishMessageAsync(new MessagePublicationRequest { Name = "m" }, ct: ct),
        "broadcastSignal" => c.BroadcastSignalAsync(new SignalBroadcastRequest { SignalName = "s" }, ct: ct),
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task FailFast_RefusesTheCallOverTheCap_WithoutSendingIt(string op)
    {
        using var handler = new HoldingHandler();
        using var client = CreateClient(handler, ("CAMUNDA_SDK_INITIATION_MAX_IN_FLIGHT", "1"));

        var first = Call(client, op);
        await handler.ArrivedAsync();

        var ex = await Assert.ThrowsAsync<BackpressureException>(() => Call(client, op));
        Assert.Equal(op, ex.OperationId);
        Assert.Equal(0, ex.Attempts);
        Assert.Null(ex.Status);
        Assert.Null(ex.InnerException);
        Assert.Equal(1, handler.Requests);
        Assert.Equal(1, client.Initiation.InFlight);

        handler.Finish();
        await Assert.ThrowsAsync<HttpSdkException>(() => first);
        // The failed call gave its slot back, so the next one is sent.
        Assert.Equal(0, client.Initiation.InFlight);
        await Assert.ThrowsAsync<HttpSdkException>(() => Call(client, op));
        Assert.Equal(2, handler.Requests);
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Block_WaitsForASlot_ThenSends(string op)
    {
        using var handler = new HoldingHandler();
        using var client = CreateClient(handler,
            ("CAMUNDA_SDK_INITIATION_MAX_IN_FLIGHT", "1"),
            ("CAMUNDA_SDK_INITIATION_OVERFLOW", "BLOCK"),
            ("CAMUNDA_SDK_INITIATION_MAX_WAIT_MS", "600000"));

        var first = Call(client, op);
        await handler.ArrivedAsync();
        var second = Call(client, op);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, handler.Requests);

        handler.Finish();
        await Assert.ThrowsAsync<HttpSdkException>(() => first.WaitAsync(SafetyNet));
        await Assert.ThrowsAsync<HttpSdkException>(() => second.WaitAsync(SafetyNet));
        Assert.Equal(2, handler.Requests);
        Assert.Equal(0, client.Initiation.InFlight);
    }

    [Fact]
    public async Task Block_RefusesOnceTheWaitIsSpent()
    {
        using var handler = new HoldingHandler();
        using var client = CreateClient(handler,
            ("CAMUNDA_SDK_INITIATION_MAX_IN_FLIGHT", "1"),
            ("CAMUNDA_SDK_INITIATION_OVERFLOW", "block"),
            ("CAMUNDA_SDK_INITIATION_MAX_WAIT_MS", "20"));

        var first = Call(client, "publishMessage");
        await handler.ArrivedAsync();
        await Assert.ThrowsAsync<BackpressureException>(() => Call(client, "publishMessage").WaitAsync(SafetyNet));
        Assert.Equal(1, handler.Requests);

        handler.Finish();
        await Assert.ThrowsAsync<HttpSdkException>(() => first);
    }

    [Fact]
    public async Task Block_CancelledWait_TakesNoSlot()
    {
        using var handler = new HoldingHandler();
        using var client = CreateClient(handler,
            ("CAMUNDA_SDK_INITIATION_MAX_IN_FLIGHT", "1"),
            ("CAMUNDA_SDK_INITIATION_OVERFLOW", "BLOCK"),
            ("CAMUNDA_SDK_INITIATION_MAX_WAIT_MS", "600000"));

        var first = Call(client, "publishMessage");
        await handler.ArrivedAsync();
        using var cts = new CancellationTokenSource();
        var second = Call(client, "publishMessage", cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(SafetyNet));

        handler.Finish();
        await Assert.ThrowsAsync<HttpSdkException>(() => first);
        Assert.Equal(0, client.Initiation.InFlight);
        Assert.Equal(1, handler.Requests);
    }

    /// <summary>A cancelled call reports its cancellation, never backpressure, and takes no slot.</summary>
    [Theory]
    [InlineData("FAIL_FAST", true)]
    [InlineData("FAIL_FAST", false)]
    [InlineData("BLOCK", true)]
    [InlineData("BLOCK", false)]
    public async Task AlreadyCancelledCall_ReportsCancellation(string overflow, bool full)
    {
        using var handler = new HoldingHandler();
        // MAX_WAIT_MS stays 0, so BLOCK also refuses at once when full.
        using var client = CreateClient(handler,
            ("CAMUNDA_SDK_INITIATION_MAX_IN_FLIGHT", "1"),
            ("CAMUNDA_SDK_INITIATION_OVERFLOW", overflow));
        using var held = full ? await client.Initiation.AcquireAsync("publishMessage", CancellationToken.None) : null;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Call(client, "publishMessage", new CancellationToken(canceled: true)));
        Assert.Equal(0, handler.Requests);
        Assert.Equal(full ? 1 : 0, client.Initiation.InFlight);
    }

    /// <summary>
    /// With a caller-owned HttpClient nothing else ends the call that holds the slot, so disposing
    /// the client must fault the queued ones itself.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposingTheClient_FaultsQueuedAndLaterCalls(bool disposeAsync)
    {
        using var handler = new HoldingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://mock.local/v2/") };
        var client = new CamundaClient(new CamundaOptions
        {
            HttpClient = http,
            Config = new Dictionary<string, string>
            {
                ["CAMUNDA_REST_ADDRESS"] = "http://mock.local/v2",
                ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
                // The backpressure gate is off, so only the limiter can refuse.
                ["CAMUNDA_SDK_BACKPRESSURE_PROFILE"] = "LEGACY",
                ["CAMUNDA_SDK_INITIATION_MAX_IN_FLIGHT"] = "1",
                ["CAMUNDA_SDK_INITIATION_OVERFLOW"] = "BLOCK",
                ["CAMUNDA_SDK_INITIATION_MAX_WAIT_MS"] = "600000",
            },
        });

        var first = Call(client, "publishMessage");
        await handler.ArrivedAsync();
        var queued = new[] { Call(client, "publishMessage"), Call(client, "publishMessage") };
        Assert.All(queued, q => Assert.False(q.IsCompleted));

        if (disposeAsync)
            await client.DisposeAsync();
        else
            client.Dispose();

        foreach (var call in queued)
            await Assert.ThrowsAsync<ObjectDisposedException>(() => call.WaitAsync(SafetyNet));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Call(client, "publishMessage").WaitAsync(SafetyNet));

        // The call in flight ends normally and still gives its slot back.
        handler.Finish();
        await Assert.ThrowsAsync<HttpSdkException>(() => first.WaitAsync(SafetyNet));
        Assert.Equal(1, handler.Requests);
        Assert.Equal(0, client.Initiation.InFlight);
    }

    /// <summary>
    /// A woken waiter must measure its wait under the admission lock: a value read before it could
    /// be stale once the lock is taken, and admit a call past its deadline.
    /// </summary>
    [Fact]
    public async Task WokenWaiter_ReadsTheClockUnderTheAdmissionLock()
    {
        var clock = new ProbingClock();
        var limiter = new InitiationLimiter(
            new InitiationConfig { MaxInFlight = 1, Overflow = InitiationOverflowMode.Block, MaxWaitMs = 600_000 }, clock);
        var holder = await limiter.AcquireAsync("op", CancellationToken.None);
        var waiter = limiter.AcquireAsync("op", CancellationToken.None).AsTask();
        Assert.False(waiter.IsCompleted);

        // From here every clock read is the waiter's retry. Another thread can take the limiter's
        // lock during that read only if the read is outside it; the bound just ends the probe, so a
        // slow machine cannot fail this test.
        bool? lockWasFree = null;
        clock.OnRead = () => lockWasFree = Task.Run(() => limiter.InFlight).Wait(TimeSpan.FromMilliseconds(500));
        holder.Dispose();

        using var lease = await waiter.WaitAsync(SafetyNet);
        Assert.False(lockWasFree);
    }

    private sealed class ProbingClock : TimeProvider
    {
        public Action? OnRead { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            OnRead?.Invoke();
            return DateTimeOffset.UnixEpoch;
        }
    }

    [Fact]
    public async Task OnlyInitiatingCallsAreCapped_AndTheDefaultHasNoCap()
    {
        using var handler = new HoldingHandler();
        using var capped = CreateClient(handler, ("CAMUNDA_SDK_INITIATION_MAX_IN_FLIGHT", "1"));
        using var uncapped = CreateClient(handler);

        var calls = new List<Task>
        {
            Call(capped, "publishMessage"),
            capped.GetTopologyAsync(),
            Call(uncapped, "publishMessage"),
            Call(uncapped, "publishMessage"),
        };
        for (var i = 0; i < calls.Count; i++)
            await handler.ArrivedAsync();

        handler.Finish();
        foreach (var call in calls)
            await Assert.ThrowsAsync<HttpSdkException>(() => call);
    }

    /// <summary>Every contract key the SDK exposes hydrates to the contract's default, on both routes.</summary>
    [Fact]
    public void ConfigurationDefaults_AreTheContracts()
    {
        foreach (var c in new[] { ConfigurationHydrator.Hydrate(env: new Dictionary<string, string?>()), new CamundaConfig() })
        {
            Assert.Equal(ContractConfig.Default("call.maxAttempts"), c.HttpRetry.MaxAttempts);
            Assert.Equal(ContractConfig.Default("call.retryBaseMs"), c.HttpRetry.BaseDelayMs);
            Assert.Equal(ContractConfig.Default("call.retryMaxMs"), c.HttpRetry.MaxDelayMs);
            Assert.Equal(ContractConfig.Default("call.retryUnknownOutcome"), c.HttpRetry.RetryUnknownOutcome);
            Assert.Equal(ContractConfig.Default("initiation.retryBackpressure"), c.HttpRetry.RetryInitiationBackpressure);
            Assert.Equal(ContractConfig.Default("initiation.maxInFlight"), c.Initiation.MaxInFlight);
            Assert.Equal(ContractConfig.Default("initiation.maxWaitMs"), c.Initiation.MaxWaitMs);
            Assert.Equal(
                ContractConfig.Default("initiation.overflow"),
                c.Initiation.Overflow == InitiationOverflowMode.Block ? "Block" : "Fail_Fast");
        }
    }
}
