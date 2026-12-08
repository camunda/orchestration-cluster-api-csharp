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
    private sealed class Server(params HttpStatusCode[] commandStatuses) : HttpMessageHandler
    {
        private int _activations;
        private int _commands;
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
            // Each command attempt answers the next status; the last one repeats.
            var n = Interlocked.Increment(ref _commands) - 1;
            var commandStatus = commandStatuses[Math.Min(n, commandStatuses.Length - 1)];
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
        SendOwnComplete,
        // The handler completes its job from a task that does not flow its async context.
        SendOwnCompleteOutOfContext,
    }

    private static Task<(JobWorker Worker, Server Server, CamundaClient Client)> RunOneJobAsync(
        HttpStatusCode commandStatus, HandlerBehaviour behaviour) =>
        RunOneJobAsync(new[] { commandStatus }, behaviour, maxAttempts: 1);

    private static async Task<(JobWorker Worker, Server Server, CamundaClient Client)> RunOneJobAsync(
        HttpStatusCode[] commandStatuses, HandlerBehaviour behaviour, int maxAttempts)
    {
        var server = new Server(commandStatuses);
        var client = new CamundaClient(new CamundaOptions
        {
            Config = new Dictionary<string, string>
            {
                ["CAMUNDA_REST_ADDRESS"] = "https://mock.local",
                ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
                ["CAMUNDA_SDK_HTTP_RETRY_MAX_ATTEMPTS"] = maxAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["CAMUNDA_SDK_HTTP_RETRY_BASE_DELAY_MS"] = "1",
                ["CAMUNDA_SDK_HTTP_RETRY_MAX_DELAY_MS"] = "2",
            },
            HttpMessageHandler = server,
        });
        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "t", JobTimeoutMs = 30_000, MaxConcurrentJobs = 1, PollIntervalMs = 10, AutoStart = false },
            async (job, jobCt) =>
            {
                handled.TrySetResult();
                if (behaviour is HandlerBehaviour.SendOwnComplete or HandlerBehaviour.SendOwnCompleteOutOfContext)
                {
                    try
                    {
                        if (behaviour == HandlerBehaviour.SendOwnComplete)
                        {
                            await client.CompleteJobAsync(job.JobKey, new JobCompletionRequest(), ct: jobCt);
                        }
                        else
                        {
                            Task send;
                            using (ExecutionContext.SuppressFlow())
                                send = Task.Run(() => client.CompleteJobAsync(job.JobKey, new JobCompletionRequest(), ct: jobCt), jobCt);
                            await send;
                        }
                    }
                    catch (Exception)
                    {
                        // The worker sees the handler's own command through the job's ledger.
                    }
                    return null;
                }
                return await (behaviour switch
                {
                    HandlerBehaviour.Raise => throw new InvalidOperationException("boom"),
                    HandlerBehaviour.Fail => throw new JobFailureException("nope", retries: 1),
                    HandlerBehaviour.ThrowBpmnError => throw new BpmnErrorException("E1", "bpmn"),
                    _ => Task.FromResult<object?>(null),
                });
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

    public static IEnumerable<object[]> RetrySequences()
    {
        // A retry the kernel calls done is a confirmation only when an earlier attempt may have
        // landed (an unknown outcome, then 404). After attempts proven not applied a 404 means the
        // job is gone; a 409 is superseded.
        var sequences = new (HttpStatusCode[] Statuses, bool Confirmed)[]
        {
            (new[] { HttpStatusCode.TooManyRequests, HttpStatusCode.NoContent }, true),
            (new[] { HttpStatusCode.TooManyRequests, HttpStatusCode.NotFound }, false),
            (new[] { HttpStatusCode.ServiceUnavailable, HttpStatusCode.NotFound }, false),
            (new[] { HttpStatusCode.GatewayTimeout, HttpStatusCode.NotFound }, true),
            (new[] { HttpStatusCode.InternalServerError, HttpStatusCode.NotFound }, true),
        };
        foreach (var behaviour in new[] { HandlerBehaviour.Complete, HandlerBehaviour.SendOwnComplete, HandlerBehaviour.SendOwnCompleteOutOfContext })
            foreach (var (statuses, confirmed) in sequences)
                yield return new object[] { behaviour, statuses.Select(s => (int)s).ToArray(), confirmed };
    }

    [Theory]
    [MemberData(nameof(RetrySequences))]
    public async Task Retried_complete_counts_only_when_the_terminal_response_confirms_it(
        HandlerBehaviour behaviour, int[] statuses, bool confirmed)
    {
        var (worker, server, client) = await RunOneJobAsync(
            statuses.Select(s => (HttpStatusCode)s).ToArray(), behaviour, maxAttempts: 3);
        await using (worker)
        using (client)
        {
            Assert.Equal(0, worker.ActiveJobs);
            Assert.Equal(confirmed ? 1 : 0, worker.CompletedJobs);
            Assert.Equal(statuses.Length, server.Commands.Count);
        }
    }
}
