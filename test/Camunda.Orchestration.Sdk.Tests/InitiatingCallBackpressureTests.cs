using System.Net;
using Camunda.Orchestration.Sdk.Contract;
using Microsoft.Extensions.Configuration;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// #719 (Ada contract https://github.com/camunda/orchestration-cluster-api-ada/issues/99,
/// decisions <c>initiate.fail-fast</c> and <c>initiate.retry-backpressure</c>): an initiating call
/// (createProcessInstance, createDeployment, publishMessage, broadcastSignal) answered 429/503 is
/// sent once and raises <see cref="BackpressureException"/> by default. With
/// <c>CAMUNDA_SDK_INITIATION_RETRY_BACKPRESSURE</c> (or <c>HttpRetry:RetryInitiationBackpressure</c>)
/// it is retried with the ordinary backoff and budget, and still raises
/// <see cref="BackpressureException"/> once the budget is spent. Every initiating operation is
/// covered for every backpressure signal, so a new initiating call cannot slip back to retrying.
/// </summary>
public class InitiatingCallBackpressureTests
{
    private const string CreateOk = """{"processDefinitionId":"p","processDefinitionVersion":1,"tenantId":"<default>","variables":{},"processDefinitionKey":"1","processInstanceKey":"2","tags":[]}""";
    private const string ResourceExhausted500 = """{"type":"about:blank","title":"RESOURCE_EXHAUSTED","status":500,"detail":"busy"}""";

    private static readonly string[] InitiatingOps = ["createProcessInstance", "createDeployment", "publishMessage", "broadcastSignal"];
    private static readonly string[] UnknownKinds = ["504", "transport"];
    private static readonly string[] Signals = ["429", "503", "500-RESOURCE_EXHAUSTED"];

    public static IEnumerable<object[]> Operations() => InitiatingOps.Select(o => new object[] { o });

    public static IEnumerable<object[]> OperationsAndSignals() =>
        from op in InitiatingOps
        from signal in Signals
        select new object[] { op, signal };

    [Fact]
    public void EveryInitiatingOperationIsCovered() =>
        Assert.Equal(
            InitiatingOps.OrderBy(o => o, StringComparer.Ordinal),
            HttpRetryExecutor.InitiatingOperationIds.OrderBy(o => o, StringComparer.Ordinal));

    private static CamundaClient CreateClient(MockHttpMessageHandler handler, Dictionary<string, string>? extra = null)
    {
        var config = new Dictionary<string, string>
        {
            ["CAMUNDA_REST_ADDRESS"] = "http://mock.local/v2",
            ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
            ["CAMUNDA_SDK_HTTP_RETRY_MAX_ATTEMPTS"] = "4",
            ["CAMUNDA_SDK_HTTP_RETRY_BASE_DELAY_MS"] = "0",
            ["CAMUNDA_SDK_BACKPRESSURE_PROFILE"] = "LEGACY",
        };
        if (extra != null)
            foreach (var kv in extra)
                config[kv.Key] = kv.Value;
        return new CamundaClient(new CamundaOptions { Config = config, HttpMessageHandler = handler });
    }

    private static readonly Dictionary<string, string> OptIn = new() { ["CAMUNDA_SDK_INITIATION_RETRY_BACKPRESSURE"] = "true" };

    private static void Enqueue(MockHttpMessageHandler h, int n, string signal)
    {
        for (var i = 0; i < n; i++)
        {
            switch (signal)
            {
                case "429":
                    h.Enqueue(HttpStatusCode.TooManyRequests, """{"title":"Too Many Requests","status":429}""");
                    break;
                case "503":
                    h.Enqueue(HttpStatusCode.ServiceUnavailable, """{"title":"Service Unavailable","status":503}""");
                    break;
                default:
                    h.Enqueue(HttpStatusCode.InternalServerError, ResourceExhausted500);
                    break;
            }
        }
    }

    private static Task Call(CamundaClient c, string op) => op switch
    {
        "createProcessInstance" => c.CreateProcessInstanceAsync(
            new ProcessInstanceCreationInstructionById { ProcessDefinitionId = ProcessDefinitionId.AssumeExists("p") }),
        "createDeployment" => c.CreateDeploymentAsync(Multipart()),
        "publishMessage" => c.PublishMessageAsync(new MessagePublicationRequest { Name = "m" }),
        "broadcastSignal" => c.BroadcastSignalAsync(new SignalBroadcastRequest { SignalName = "s" }),
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };

    private static MultipartFormDataContent Multipart()
    {
        var content = new MultipartFormDataContent();
        content.Add(new StringContent("<definitions/>"), "resources", "p.bpmn");
        return content;
    }

    [Theory]
    [MemberData(nameof(OperationsAndSignals))]
    public async Task Default_OneAttempt_BackpressureError(string op, string signal)
    {
        var h = new MockHttpMessageHandler();
        Enqueue(h, 4, signal);
        using var client = CreateClient(h);

        var ex = await Assert.ThrowsAsync<BackpressureException>(() => Call(client, op));

        Assert.Single(h.Requests);
        Assert.Equal(1, ex.Attempts);
        Assert.Equal(op, ex.OperationId);
        Assert.Equal(signal == "429" ? 429 : signal == "503" ? 503 : 500, ex.Status);
        Assert.IsType<HttpSdkException>(ex.InnerException);
    }

    [Theory]
    [MemberData(nameof(OperationsAndSignals))]
    public async Task OptIn_RetriesToBudget_ThenBackpressureError(string op, string signal)
    {
        var h = new MockHttpMessageHandler();
        Enqueue(h, 4, signal);
        using var client = CreateClient(h, OptIn);

        var ex = await Assert.ThrowsAsync<BackpressureException>(() => Call(client, op));

        Assert.Equal(4, h.Requests.Count);
        Assert.Equal(4, ex.Attempts);
        Assert.Equal(op, ex.OperationId);
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task PerCallOverride_EnablesRetry_WhenConfigOff(string op)
    {
        var h = new MockHttpMessageHandler();
        Enqueue(h, 4, "429");
        using var client = CreateClient(h);

        BackpressureException ex;
        using (CamundaClient.OverrideInitiationBackpressureRetry(true))
            ex = await Assert.ThrowsAsync<BackpressureException>(() => Call(client, op));

        Assert.Equal(4, h.Requests.Count);
        Assert.Equal(4, ex.Attempts);
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task PerCallOverride_DisablesRetry_WhenConfigOn_AndIsScoped(string op)
    {
        var h = new MockHttpMessageHandler();
        Enqueue(h, 5, "503");
        using var client = CreateClient(h, OptIn);

        using (CamundaClient.OverrideInitiationBackpressureRetry(false))
            await Assert.ThrowsAsync<BackpressureException>(() => Call(client, op));
        Assert.Single(h.Requests);

        // Disposed: the configured value applies again.
        await Assert.ThrowsAsync<BackpressureException>(() => Call(client, op));
        Assert.Equal(5, h.Requests.Count);
    }

    [Theory]
    [InlineData(429L)]
    [InlineData(503L)]
    public void Kernel_UnknownThenBackpressureExhausted_IsOutcomeUnknown_AnyIdempotency(long status)
    {
        foreach (var idempotent in new[] { true, false })
        {
            var d = Kernel.InitiationStep(4, status, true, 4, 0, 0,
                sawUnknown: true, idempotent: idempotent, retryUnknownOutcome: true, retryBackpressure: true);
            Assert.Equal(RetryAction.GiveUp, d.Action);
            Assert.Equal(GiveUpReason.OutcomeUnknown, d.Reason);
        }
    }

    [Theory]
    [InlineData("429")]
    [InlineData("503")]
    public async Task OptIn_CreateProcessInstance_SucceedsWhenServerRecovers(string signal)
    {
        var h = new MockHttpMessageHandler();
        Enqueue(h, 2, signal);
        h.Enqueue(HttpStatusCode.OK, CreateOk);
        using var client = CreateClient(h, OptIn);

        var result = await client.CreateProcessInstanceAsync(
            new ProcessInstanceCreationInstructionById { ProcessDefinitionId = ProcessDefinitionId.AssumeExists("p") });

        Assert.NotNull(result);
        Assert.Equal(3, h.Requests.Count);
    }

    [Fact]
    public async Task OptIn_ViaClientSetting()
    {
        var h = new MockHttpMessageHandler();
        Enqueue(h, 4, "503");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RestAddress"] = "http://mock.local/v2",
                ["Auth:Strategy"] = "NONE",
                ["HttpRetry:MaxAttempts"] = "4",
                ["HttpRetry:BaseDelayMs"] = "0",
                ["HttpRetry:RetryInitiationBackpressure"] = "true",
            })
            .Build();
        using var client = new CamundaClient(new CamundaOptions { Configuration = configuration, HttpMessageHandler = h });
        Assert.True(client.Config.HttpRetry.RetryInitiationBackpressure);

        await Assert.ThrowsAsync<BackpressureException>(() => Call(client, "publishMessage"));

        Assert.Equal(4, h.Requests.Count);
    }

    [Fact]
    public void Default_IsOff()
    {
        using var client = CreateClient(new MockHttpMessageHandler());
        Assert.False(client.Config.HttpRetry.RetryInitiationBackpressure);
    }

    [Fact]
    public async Task UnknownOutcomeThenBackpressure_StaysOutcomeUnknown()
    {
        // An earlier attempt may have landed: a later 429 does not prove otherwise.
        var h = new MockHttpMessageHandler();
        h.Enqueue(HttpStatusCode.GatewayTimeout, """{"title":"x","status":504}""");
        Enqueue(h, 3, "429");
        using var client = CreateClient(h, new() { ["CAMUNDA_SDK_RETRY_UNKNOWN_OUTCOME"] = "true" });

        var ex = await Assert.ThrowsAsync<OutcomeUnknownException>(() => Call(client, "createProcessInstance"));

        Assert.Equal(2, h.Requests.Count);
        Assert.Equal(429, ex.Status);
    }

    public static IEnumerable<object[]> RetriedInitiatingOpsUnknownsAndSignals() =>
        from op in InitiatingOps.Where(o => o != "createProcessInstance")
        from unknown in UnknownKinds
        from signal in Signals
        select new object[] { op, unknown, signal };

    [Theory]
    [MemberData(nameof(RetriedInitiatingOpsUnknownsAndSignals))]
    public async Task UnknownOutcomeThenBackpressure_AnyInitiatingCall_IsOutcomeUnknown(string op, string unknown, string signal)
    {
        // Deployments, messages and signals are retried after an unknown outcome; a later
        // backpressure rejection must not claim the call was not applied.
        var h = new MockHttpMessageHandler();
        if (unknown == "504")
            h.Enqueue(HttpStatusCode.GatewayTimeout, """{"title":"x","status":504}""");
        else
            h.Enqueue(new Func<HttpRequestMessage, HttpResponseMessage>(_ => throw new HttpRequestException(HttpRequestError.ResponseEnded, "reset")));
        Enqueue(h, 3, signal);
        using var client = CreateClient(h);

        var ex = await Assert.ThrowsAsync<OutcomeUnknownException>(() => Call(client, op));

        Assert.Equal(2, h.Requests.Count);
        Assert.Equal(op, ex.OperationId);
        Assert.Equal(signal == "429" ? 429 : signal == "503" ? 503 : 500, ex.Status);
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task ConnectFailureBeforeSend_StillRetried(string op)
    {
        var h = new MockHttpMessageHandler();
        h.Enqueue(new Func<HttpRequestMessage, HttpResponseMessage>(_ => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused")));
        Enqueue(h, 3, "429");
        using var client = CreateClient(h);

        await Assert.ThrowsAsync<BackpressureException>(() => Call(client, op));

        Assert.Equal(2, h.Requests.Count);
    }

    [Fact]
    public async Task NonInitiatingCall_StillRetriedOn429()
    {
        var h = new MockHttpMessageHandler();
        Enqueue(h, 2, "429");
        h.Enqueue(HttpStatusCode.OK, """{"items":[],"page":{"totalItems":0}}""");
        using var client = CreateClient(h);

        await client.SearchProcessInstancesAsync(new ProcessInstanceSearchQuery());

        Assert.Equal(3, h.Requests.Count);
    }
}
