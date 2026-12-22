using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Guards the class of defect from issue #641: a hand-written job worker surface (an exception a
/// handler throws, or a value it returns) that copies request fields by hand and drops some of
/// them, e.g. <see cref="JobFailureException"/> silently losing <c>variables</c>.
///
/// <para>For every worker surface (fail, BPMN error, complete) the property list comes from the
/// bundled spec's request schema, minus <c>jobLeaseToken</c>, which the runtime injects. A
/// property added to the spec later makes these tests fail until the surface forwards it. The
/// worker only supports the REST transport, so that is the only transport exercised.</para>
/// </summary>
public class JobCommandSurfaceCompletenessTests
{
    private const string RuntimeOwned = "jobLeaseToken";

    // A populated value for every spec property of each request schema (except jobLeaseToken).
    // A spec property with no entry here fails Sample_covers_every_spec_property.
    private static readonly Dictionary<string, Dictionary<string, Action<object>>> Samples = new()
    {
        ["JobFailRequest"] = new()
        {
            ["errorMessage"] = r => ((JobFailRequest)r).ErrorMessage = "boom",
            ["retries"] = r => ((JobFailRequest)r).Retries = 2,
            ["retryBackOff"] = r => ((JobFailRequest)r).RetryBackOff = 5000,
            ["variables"] = r => ((JobFailRequest)r).Variables = new { reason = "x" },
        },
        ["JobErrorRequest"] = new()
        {
            ["errorCode"] = r => ((JobErrorRequest)r).ErrorCode = "ERR",
            ["errorMessage"] = r => ((JobErrorRequest)r).ErrorMessage = "nope",
            ["variables"] = r => ((JobErrorRequest)r).Variables = new { reason = "x" },
        },
        ["JobCompletionRequest"] = new()
        {
            ["variables"] = r => ((JobCompletionRequest)r).Variables = new { ok = true },
            ["result"] = r => ((JobCompletionRequest)r).Result = new JobResultUserTask { Denied = true },
            ["businessId"] = r => ((JobCompletionRequest)r).BusinessId = BusinessId.AssumeExists("biz-1"),
        },
    };

    public static TheoryData<string> Schemas => new() { "JobFailRequest", "JobErrorRequest", "JobCompletionRequest" };

    [Theory]
    [MemberData(nameof(Schemas))]
    public void Sample_covers_every_spec_property(string schema)
    {
        var expected = SpecProperties(schema).ToHashSet();
        Assert.Equal(expected.OrderBy(x => x), Samples[schema].Keys.OrderBy(x => x));
    }

    [Theory]
    [InlineData("failure-exception-request", "JobFailRequest", "/failure")]
    [InlineData("error-exception-request", "JobErrorRequest", "/error")]
    [InlineData("completion-return", "JobCompletionRequest", "/completion")]
    [InlineData("client-fail-activated-job", "JobFailRequest", "/failure")]
    [InlineData("client-error-activated-job", "JobErrorRequest", "/error")]
    [InlineData("client-complete-activated-job", "JobCompletionRequest", "/completion")]
    public async Task Worker_forwards_every_spec_property(string surface, string schema, string path)
    {
        foreach (var withLease in new[] { false, true })
        {
            Func<CamundaClient, JobHandler> handler = surface switch
            {
                "failure-exception-request" => _ => (_, _) => throw new JobFailureException(Populate<JobFailRequest>(schema)),
                "error-exception-request" => _ => (_, _) => throw new BpmnErrorException(Populate<JobErrorRequest>(schema)),
                "completion-return" => _ => (_, _) => Task.FromResult<object?>(Populate<JobCompletionRequest>(schema)),
                // Handler-issued commands through the CamundaClient ActivatedJob overloads.
                "client-fail-activated-job" => client => Issue((job, ct) => client.FailJobAsync(job, Populate<JobFailRequest>(schema), ct)),
                "client-error-activated-job" => client => Issue((job, ct) => client.ThrowJobErrorAsync(job, Populate<JobErrorRequest>(schema), ct)),
                "client-complete-activated-job" => client => Issue((job, ct) => client.CompleteJobAsync(job, Populate<JobCompletionRequest>(schema), ct)),
                _ => throw new ArgumentOutOfRangeException(nameof(surface)),
            };

            var body = await RunOneJobAndCaptureAsync(handler, path, withLease);
            using var doc = JsonDocument.Parse(body);
            // Compare values, not just presence: serialize the populated request with the client's
            // own settings and require each spec property's JSON to match what was sent.
            using var expected = JsonDocument.Parse(SerializeWithClientOptions(PopulateBoxed(schema)));
            foreach (var prop in SpecProperties(schema))
            {
                Assert.True(doc.RootElement.TryGetProperty(prop, out var v) && v.ValueKind != JsonValueKind.Null,
                    $"{surface}: '{prop}' missing from the {schema} body: {body}");
                Assert.True(expected.RootElement.TryGetProperty(prop, out var e),
                    $"{surface}: sample for '{prop}' did not serialize");
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse(e.GetRawText()), JsonNode.Parse(v.GetRawText())),
                    $"{surface}: '{prop}' value changed: expected {e.GetRawText()}, sent {v.GetRawText()}");
            }
            Assert.Equal(withLease, doc.RootElement.TryGetProperty(RuntimeOwned, out _));
        }
    }

    [Fact]
    public async Task Positional_failure_and_error_constructors_forward_every_field_they_accept()
    {
        var fail = await RunOneJobAndCaptureAsync(
            (_, _) => throw new JobFailureException("boom", 2, 5000, new { reason = "x" }), "/failure", false);
        using (var doc = JsonDocument.Parse(fail))
        {
            Assert.Equal("boom", doc.RootElement.GetProperty("errorMessage").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("retries").GetInt32());
            Assert.Equal(5000, doc.RootElement.GetProperty("retryBackOff").GetInt64());
            Assert.Equal("x", doc.RootElement.GetProperty("variables").GetProperty("reason").GetString());
        }

        var err = await RunOneJobAndCaptureAsync(
            (_, _) => throw new BpmnErrorException("ERR", "nope", new { reason = "y" }), "/error", false);
        using (var doc = JsonDocument.Parse(err))
        {
            Assert.Equal("ERR", doc.RootElement.GetProperty("errorCode").GetString());
            Assert.Equal("nope", doc.RootElement.GetProperty("errorMessage").GetString());
            Assert.Equal("y", doc.RootElement.GetProperty("variables").GetProperty("reason").GetString());
        }
    }

    [Fact]
    public void Exception_request_is_a_copy_the_caller_cannot_mutate_through()
    {
        var req = new JobFailRequest { ErrorMessage = "m", Variables = new { a = 1 } };
        var ex = new JobFailureException(req);
        req.ErrorMessage = "changed";
        Assert.Equal("m", ex.Request.ErrorMessage);
        ex.Request.ErrorMessage = "changed";
        Assert.Equal("m", ex.Request.ErrorMessage);
        Assert.Equal("m", ex.Message);
        Assert.Same(req.Variables, ex.Variables);
    }

    private static JobHandler Issue(Func<ActivatedJob, CancellationToken, Task> command) =>
        async (job, ct) =>
        {
            await command(job, ct);
            return null;
        };

    private static object PopulateBoxed(string schema) => schema switch
    {
        "JobFailRequest" => Populate<JobFailRequest>(schema),
        "JobErrorRequest" => Populate<JobErrorRequest>(schema),
        _ => Populate<JobCompletionRequest>(schema),
    };

    private static string SerializeWithClientOptions(object value)
    {
        using var client = new CamundaClient(new CamundaOptions
        {
            Config = new Dictionary<string, string>
            {
                ["CAMUNDA_REST_ADDRESS"] = "https://mock.local",
                ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
            },
            HttpMessageHandler = new MockHttpMessageHandler(),
        });
        return JsonSerializer.Serialize(value, value.GetType(), client._jsonOptions);
    }

    private static T Populate<T>(string schema) where T : new()
    {
        var r = new T();
        foreach (var set in Samples[schema].Values)
            set(r!);
        return r;
    }

    private static List<string> SpecProperties(string schema)
    {
        var props = LoadBundledSpec()["components"]!["schemas"]![schema]!["properties"]!.AsObject();
        var names = props.Select(p => p.Key).Where(k => k != RuntimeOwned).ToList();
        Assert.NotEmpty(names);
        return names;
    }

    private static JsonNode LoadBundledSpec()
    {
        var dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            var candidate = Path.Combine(dir, "external-spec", "bundled", "rest-api.bundle.json");
            if (File.Exists(candidate))
                return JsonNode.Parse(File.ReadAllText(candidate))!;
            dir = Path.GetDirectoryName(dir);
        }
        throw new FileNotFoundException("Could not locate external-spec/bundled/rest-api.bundle.json");
    }

    private static Task<string> RunOneJobAndCaptureAsync(JobHandler handler, string pathSuffix, bool withLease) =>
        RunOneJobAndCaptureAsync(_ => handler, pathSuffix, withLease);

    private static async Task<string> RunOneJobAndCaptureAsync(Func<CamundaClient, JobHandler> handlerFactory, string pathSuffix, bool withLease)
    {
        var lease = withLease ? ",\"jobLeaseToken\":\"lease-abc\"" : "";
        var job = $$"""
            {"type":"t","processDefinitionId":"p","processDefinitionVersion":1,"elementId":"task-1",
             "customHeaders":{},"worker":"w","retries":3,"deadline":4102444800000,"variables":{},
             "tenantId":"<default>","jobKey":"222","processInstanceKey":"1","processDefinitionKey":"2",
             "elementInstanceKey":"3","kind":"BPMN_ELEMENT","listenerEventType":"UNSPECIFIED",
             "rootProcessInstanceKey":"1"{{lease}}}
            """;
        var mock = new MockHttpMessageHandler();
        var captured = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        mock.Enqueue(HttpStatusCode.OK, $"{{\"jobs\":[{job}]}}");
        mock.Enqueue(async req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith(pathSuffix, StringComparison.Ordinal))
                captured.TrySetResult(await req.Content!.ReadAsStringAsync());
            else
                captured.TrySetException(new InvalidOperationException($"unexpected call {req.RequestUri}"));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        for (var i = 0; i < 8; i++)
            mock.Enqueue(HttpStatusCode.OK, "{\"jobs\":[]}");

        using var client = new CamundaClient(new CamundaOptions
        {
            Config = new Dictionary<string, string>
            {
                ["CAMUNDA_REST_ADDRESS"] = "https://mock.local",
                ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
            },
            HttpMessageHandler = mock,
        });
        var worker = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "t", JobTimeoutMs = 30_000, MaxConcurrentJobs = 1, AutoStart = false, WithLease = withLease },
            handlerFactory(client));
        worker.Start();
        var body = await captured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync(TimeSpan.FromSeconds(1));
        return body;
    }
}
