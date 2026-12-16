using System.Net;
using Camunda.Orchestration.Sdk.Contract;
using Microsoft.Extensions.Configuration;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// #717: a non-idempotent call (createProcessInstance) is not resent after an unknown outcome
/// (500/502/504, timeout or reset after send) unless retryUnknownOutcome is enabled; failures
/// before the send are still retried, and 429/503 follow the initiating-call rule (#719, see
/// <see cref="InitiatingCallBackpressureTests"/>).
/// </summary>
public class CreateProcessInstanceUnknownOutcomeTests
{
    private const string Ok = """{"processDefinitionId":"p","processDefinitionVersion":1,"tenantId":"<default>","variables":{},"processDefinitionKey":"1","processInstanceKey":"2","tags":[]}""";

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

    private static ProcessInstanceCreationInstructionById Body() =>
        new() { ProcessDefinitionId = ProcessDefinitionId.AssumeExists("p") };

    private static void EnqueueMany(MockHttpMessageHandler h, int n, HttpStatusCode status)
    {
        for (var i = 0; i < n; i++)
            h.Enqueue(status, $$"""{"title":"x","status":{{(int)status}}}""");
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task UnknownOutcomeStatus_OneAttempt_OutcomeUnknownError(HttpStatusCode status)
    {
        var h = new MockHttpMessageHandler();
        EnqueueMany(h, 4, status);
        using var client = CreateClient(h);

        var ex = await Assert.ThrowsAsync<OutcomeUnknownException>(() => client.CreateProcessInstanceAsync(Body()));

        Assert.Single(h.Requests);
        Assert.Equal((int)status, ex.Status);
        Assert.Equal(1, ex.Attempts);
        Assert.Equal("createProcessInstance", ex.OperationId);
        Assert.IsType<HttpSdkException>(ex.InnerException);
    }

    [Fact]
    public async Task ResetAfterSend_OneAttempt_OutcomeUnknownError()
    {
        var h = new MockHttpMessageHandler();
        for (var i = 0; i < 4; i++)
            h.Enqueue(new Func<HttpRequestMessage, HttpResponseMessage>(_ => throw new HttpRequestException(HttpRequestError.ResponseEnded, "reset")));
        using var client = CreateClient(h);

        var ex = await Assert.ThrowsAsync<OutcomeUnknownException>(() => client.CreateProcessInstanceAsync(Body()));

        Assert.Single(h.Requests);
        Assert.Null(ex.Status);
        Assert.IsType<HttpRequestException>(ex.InnerException);
    }

    [Fact]
    public async Task ConnectFailureBeforeSend_IsRetried()
    {
        var h = new MockHttpMessageHandler();
        h.Enqueue(new Func<HttpRequestMessage, HttpResponseMessage>(_ => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused")));
        h.Enqueue(HttpStatusCode.OK, Ok);
        using var client = CreateClient(h);

        await client.CreateProcessInstanceAsync(Body());

        Assert.Equal(2, h.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task NotApplied_IsRetried_ThenSucceeds_WithBackpressureOptIn(HttpStatusCode status)
    {
        var h = new MockHttpMessageHandler();
        EnqueueMany(h, 2, status);
        h.Enqueue(HttpStatusCode.OK, Ok);
        using var client = CreateClient(h, new() { ["CAMUNDA_SDK_INITIATION_RETRY_BACKPRESSURE"] = "true" });

        var result = await client.CreateProcessInstanceAsync(Body());

        Assert.Equal(3, h.Requests.Count);
        Assert.NotNull(result);
    }

    [Fact]
    public async Task OptIn_ViaEnvVar_ResendsToBudget()
    {
        var h = new MockHttpMessageHandler();
        EnqueueMany(h, 4, HttpStatusCode.GatewayTimeout);
        using var client = CreateClient(h, new() { ["CAMUNDA_SDK_RETRY_UNKNOWN_OUTCOME"] = "true" });

        var ex = await Assert.ThrowsAsync<OutcomeUnknownException>(() => client.CreateProcessInstanceAsync(Body()));

        Assert.Equal(4, h.Requests.Count);
        Assert.Equal(4, ex.Attempts);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task OptIn_EveryUnknownOutcomeStatus_ResendsToBudget(HttpStatusCode status)
    {
        var h = new MockHttpMessageHandler();
        EnqueueMany(h, 4, status);
        using var client = CreateClient(h, new() { ["CAMUNDA_SDK_RETRY_UNKNOWN_OUTCOME"] = "true" });

        var ex = await Assert.ThrowsAsync<OutcomeUnknownException>(() => client.CreateProcessInstanceAsync(Body()));

        Assert.Equal(4, h.Requests.Count);
        Assert.Equal(4, ex.Attempts);
        Assert.Equal((int)status, ex.Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task OptIn_EarlierUnknownOutcome_IsRememberedWhenRetriesEnd(HttpStatusCode last)
    {
        // An earlier attempt may have landed: however the retries end, the caller must reconcile.
        // A later 503 fails fast (#719) but still reports the unknown outcome.
        var h = new MockHttpMessageHandler();
        EnqueueMany(h, 1, HttpStatusCode.GatewayTimeout);
        EnqueueMany(h, last == HttpStatusCode.BadRequest ? 1 : 3, last);
        using var client = CreateClient(h, new() { ["CAMUNDA_SDK_RETRY_UNKNOWN_OUTCOME"] = "true" });

        var ex = await Assert.ThrowsAsync<OutcomeUnknownException>(() => client.CreateProcessInstanceAsync(Body()));

        Assert.Equal(2, h.Requests.Count);
        Assert.Equal(h.Requests.Count, ex.Attempts);
        Assert.Equal((int)last, ex.Status);
    }

    [Fact]
    public async Task OptIn_ViaClientSetting_ResendsToBudget()
    {
        var h = new MockHttpMessageHandler();
        EnqueueMany(h, 4, HttpStatusCode.GatewayTimeout);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RestAddress"] = "http://mock.local/v2",
                ["Auth:Strategy"] = "NONE",
                ["HttpRetry:MaxAttempts"] = "4",
                ["HttpRetry:BaseDelayMs"] = "0",
                ["HttpRetry:RetryUnknownOutcome"] = "true",
            })
            .Build();
        using var client = new CamundaClient(new CamundaOptions { Configuration = configuration, HttpMessageHandler = h });
        Assert.True(client.Config.HttpRetry.RetryUnknownOutcome);

        await Assert.ThrowsAsync<OutcomeUnknownException>(() => client.CreateProcessInstanceAsync(Body()));

        Assert.Equal(4, h.Requests.Count);
    }

    [Fact]
    public void Default_IsOff()
    {
        using var client = CreateClient(new MockHttpMessageHandler());
        Assert.False(client.Config.HttpRetry.RetryUnknownOutcome);
    }

    [Theory]
    [InlineData("true", false, 1)]
    [InlineData("false", true, 4)]
    public async Task PerCallOverride_BeatsConfig(string configValue, bool perCall, int expectedAttempts)
    {
        var h = new MockHttpMessageHandler();
        EnqueueMany(h, 4, HttpStatusCode.GatewayTimeout);
        using var client = CreateClient(h, new() { ["CAMUNDA_SDK_RETRY_UNKNOWN_OUTCOME"] = configValue });

        await Assert.ThrowsAsync<OutcomeUnknownException>(() => client.CreateProcessInstanceWithUnknownOutcomeRetryAsync(Body(), retryUnknownOutcome: perCall));

        Assert.Equal(expectedAttempts, h.Requests.Count);
    }

    [Fact]
    public async Task IdempotentOperation_StillRetriedOn504()
    {
        var h = new MockHttpMessageHandler();
        EnqueueMany(h, 2, HttpStatusCode.GatewayTimeout);
        h.Enqueue(HttpStatusCode.OK, """{"items":[],"page":{"totalItems":0}}""");
        using var client = CreateClient(h);

        await client.SearchProcessInstancesAsync(new ProcessInstanceSearchQuery());

        Assert.Equal(3, h.Requests.Count);
    }

    [Fact]
    public async Task ExistingCallShapes_StillBindToOriginalOverload()
    {
        // Compile-time guard: these call forms were valid before the opt-in override existed
        // and must still compile unchanged (no ambiguity with the per-call override method).
        var h = new MockHttpMessageHandler();
        for (var i = 0; i < 4; i++)
            h.Enqueue(HttpStatusCode.OK, """{"processDefinitionKey":"1","processDefinitionId":"p","processDefinitionVersion":1,"processInstanceKey":"2","tenantId":"<default>","variables":{}}""");
        using var client = CreateClient(h);
        using var cts = new CancellationTokenSource();

        await client.CreateProcessInstanceAsync(Body());
        await client.CreateProcessInstanceAsync(Body(), default);
        await client.CreateProcessInstanceAsync(Body(), cts.Token);
        await client.CreateProcessInstanceAsync(Body(), ct: cts.Token);

        Assert.Equal(4, h.Requests.Count);
        // Exactly one public CreateProcessInstanceAsync: the override lives under its own name.
        Assert.Single(typeof(CamundaClient).GetMethods(), m => m.Name == nameof(CamundaClient.CreateProcessInstanceAsync));
    }

    [Theory]
    [InlineData(500, true)]
    [InlineData(502, true)]
    [InlineData(504, true)]
    [InlineData(0, true)]
    public void Kernel_OptedInUnknownOutcome_RetriesEveryUnknownStatus(int status, bool sent)
    {
        // The kernel must agree with the executor: once opted in, every unknown outcome (a plain
        // 500 included) may use the remaining budget.
        var d = Kernel.Step(
            CallClass.Ordinary, 1, status, sent, 3, 1, 10,
            idempotent: false, retryUnknownOutcome: true);
        Assert.Equal(RetryAction.Retry, d.Action);

        var off = Kernel.Step(
            CallClass.Ordinary, 1, status, sent, 3, 1, 10,
            idempotent: false, retryUnknownOutcome: false);
        Assert.NotEqual(RetryAction.Retry, off.Action);
    }
}
