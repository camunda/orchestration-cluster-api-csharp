using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// The worker's job-command settle path goes through the contract kernel's settle machine
/// (<c>CommandSettle</c>): every job frees its slot exactly once, whatever the command's outcome,
/// and a job counts as completed only when its command was confirmed — never on a handler
/// return, a rejection, an unapplied command, or an unknown outcome (which is never resent).
/// </summary>
public class JobWorkerSettleTests
{
    private const string JobJson = """
        {"type":"t","processDefinitionId":"p","processDefinitionVersion":1,"elementId":"e",
         "customHeaders":{},"worker":"w","retries":3,"deadline":4102444800000,"variables":{},
         "tenantId":"<default>","jobKey":"222","processInstanceKey":"1","processDefinitionKey":"2",
         "elementInstanceKey":"3","kind":"BPMN_ELEMENT","listenerEventType":"UNSPECIFIED"}
        """;

    /// <summary>One job on the first activation, then none; job commands answer <paramref name="commandStatus"/>.</summary>
    private sealed class Server(HttpStatusCode commandStatus) : HttpMessageHandler
    {
        private int _activations;
        public ConcurrentQueue<string> Commands { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/jobs/activation", StringComparison.Ordinal))
            {
                var body = Interlocked.Increment(ref _activations) == 1 ? $$"""{"jobs":[{{JobJson}}]}""" : """{"jobs":[]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                });
            }
            Commands.Enqueue(path);
            if (commandStatus == HttpStatusCode.NoContent)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            return Task.FromResult(new HttpResponseMessage(commandStatus)
            {
                Content = new StringContent(
                    $$"""{"type":"about:blank","title":"x","status":{{(int)commandStatus}},"detail":"x"}""",
                    Encoding.UTF8, "application/problem+json"),
            });
        }
    }

    public enum HandlerBehaviour
    {
        Complete,
        Raise,
        Fail,
        ThrowBpmnError,
    }

    private static async Task<(JobWorker Worker, Server Server, CamundaClient Client)> RunOneJobAsync(
        HttpStatusCode commandStatus, HandlerBehaviour behaviour)
    {
        var server = new Server(commandStatus);
        var client = new CamundaClient(new CamundaOptions
        {
            Config = new Dictionary<string, string>
            {
                ["CAMUNDA_REST_ADDRESS"] = "https://mock.local",
                ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
                ["CAMUNDA_SDK_HTTP_RETRY_MAX_ATTEMPTS"] = "1",
            },
            HttpMessageHandler = server,
        });
        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "t", JobTimeoutMs = 30_000, MaxConcurrentJobs = 1, PollIntervalMs = 10, AutoStart = false },
            (_, _) =>
            {
                handled.TrySetResult();
                return behaviour switch
                {
                    HandlerBehaviour.Raise => throw new InvalidOperationException("boom"),
                    HandlerBehaviour.Fail => throw new JobFailureException("nope", retries: 1),
                    HandlerBehaviour.ThrowBpmnError => throw new BpmnErrorException("E1", "bpmn"),
                    _ => Task.FromResult<object?>(null),
                };
            });
        worker.Start();
        await handled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Safety-net deadline, not a correctness signal: the slot is freed when the command settles.
        var deadline = Environment.TickCount64 + 5000;
        while (worker.ActiveJobs != 0 || server.Commands.IsEmpty)
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("job did not settle within 5s");
            await Task.Delay(5);
        }
        await worker.StopAsync(TimeSpan.FromSeconds(1));
        return (worker, server, client);
    }

    public static IEnumerable<object[]> Outcomes()
    {
        var statuses = new[]
        {
            (HttpStatusCode.NoContent, true), // confirmed
            (HttpStatusCode.NotFound, false), // rejected
            (HttpStatusCode.Conflict, false), // rejected
            (HttpStatusCode.BadRequest, false), // rejected
            (HttpStatusCode.TooManyRequests, false), // not applied, given up
            (HttpStatusCode.ServiceUnavailable, false), // not applied, given up
            (HttpStatusCode.InternalServerError, false), // outcome unknown
            (HttpStatusCode.GatewayTimeout, false), // outcome unknown
        };
        foreach (var behaviour in Enum.GetValues<HandlerBehaviour>())
            foreach (var (status, confirmed) in statuses)
                yield return new object[] { behaviour, (int)status, confirmed };
    }

    [Theory]
    [MemberData(nameof(Outcomes))]
    public async Task Job_counts_as_completed_only_when_its_command_is_confirmed(
        HandlerBehaviour behaviour, int status, bool confirmed)
    {
        var (worker, server, client) = await RunOneJobAsync((HttpStatusCode)status, behaviour);
        await using (worker)
        using (client)
        {
            Assert.Equal(0, worker.ActiveJobs);
            Assert.Equal(confirmed ? 1 : 0, worker.CompletedJobs);
            // One command per job: an unknown, rejected or unapplied outcome is never followed up.
            Assert.Single(server.Commands);
        }
    }
}
