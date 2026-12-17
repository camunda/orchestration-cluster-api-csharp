using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// The worker's activation sizing goes through the contract kernel: a batch never asks for more
/// jobs than the AIMD limit's headroom over the jobs already in flight.
/// </summary>
public class JobWorkerKernelTests
{
    private static string Job(int key) => $$"""
        {"type":"t","processDefinitionId":"p","processDefinitionVersion":1,"elementId":"e",
         "customHeaders":{},"worker":"w","retries":3,"deadline":4102444800000,"variables":{},
         "tenantId":"<default>","jobKey":"{{key}}","processInstanceKey":"1","processDefinitionKey":"2",
         "elementInstanceKey":"3","kind":"BPMN_ELEMENT","listenerEventType":"UNSPECIFIED"}
        """;

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage TooManyRequests() => new(HttpStatusCode.TooManyRequests)
    {
        Content = new StringContent(
            """{"type":"about:blank","title":"RESOURCE_EXHAUSTED","status":429,"detail":"x"}""",
            Encoding.UTF8, "application/problem+json"),
    };

    /// <summary>Scripted activation responses; records each request's maxJobsToActivate.</summary>
    private sealed class ActivationHandler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public ConcurrentQueue<int> Requested { get; } = new();
        private int _calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (!path.EndsWith("/jobs/activation", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Requested.Enqueue(doc.RootElement.GetProperty("maxJobsToActivate").GetInt32());
            return respond(Interlocked.Increment(ref _calls));
        }
    }

    private static HttpResponseMessage ServiceUnavailable() => new(HttpStatusCode.ServiceUnavailable)
    {
        Content = new StringContent(
            """{"type":"about:blank","title":"RESOURCE_EXHAUSTED","status":503,"detail":"x"}""",
            Encoding.UTF8, "application/problem+json"),
    };

    private static CamundaClient Client(HttpMessageHandler handler, string profile = "BALANCED") => new(new CamundaOptions
    {
        Config = new Dictionary<string, string>
        {
            ["CAMUNDA_REST_ADDRESS"] = "https://mock.local",
            ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
            ["CAMUNDA_SDK_HTTP_RETRY_MAX_ATTEMPTS"] = "1",
            ["CAMUNDA_SDK_BACKPRESSURE_PROFILE"] = profile,
        },
        HttpMessageHandler = handler,
        TimeProvider = new CompressedTimeProvider(),
    });

    /// <summary>
    /// Shrinks every timer delay 1000x. These tests assert batch sizing, not pacing; without
    /// this, the activation error backoff (activate.error-backoff, seconds per error) would
    /// make them wait on wall-clock time.
    /// </summary>
    private sealed class CompressedTimeProvider : TimeProvider
    {
        private static TimeSpan Shrink(TimeSpan t) =>
            t <= TimeSpan.Zero || t == Timeout.InfiniteTimeSpan ? t : TimeSpan.FromTicks(Math.Max(1, t.Ticks / 1000));

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            System.CreateTimer(callback, state, Shrink(dueTime), Shrink(period));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        // Safety-net deadline, not a correctness signal.
        var deadline = Environment.TickCount64 + 5000;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("Condition not met within 5s.");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task Batch_after_backpressure_is_capped_by_headroom_over_jobs_in_flight()
    {
        // Capacity 8: the first poll gets a partial batch of 2 (both stay running), the second
        // is rejected (limit 8 -> 7). With 2 in flight the next poll may ask for at most 5.
        var handler = new ActivationHandler(call => call switch
        {
            1 => Json($$"""{"jobs":[{{Job(1)}},{{Job(2)}}]}"""),
            2 => TooManyRequests(),
            _ => Json("""{"jobs":[]}"""),
        });
        using var client = Client(handler);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var worker = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "t", JobTimeoutMs = 30_000, MaxConcurrentJobs = 8, PollIntervalMs = 10, AutoStart = false },
            async (_, _) =>
            {
                await release.Task;
                return null;
            });
        worker.Start();

        await WaitUntilAsync(() => handler.Requested.Count >= 3);
        release.SetResult();
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        var requested = handler.Requested.ToArray();
        Assert.Equal(8, requested[0]);
        Assert.Equal(6, requested[1]);
        // Only the immediate post-backpressure batch is pinned: later empty polls may let the
        // limit recover, so subsequent requests can legitimately ask for more.
        Assert.InRange(requested[2], 1, 5);
    }

    [Fact]
    public async Task Legacy_profile_does_not_gate_activation_on_the_limit()
    {
        // Under LEGACY the activation limit is observe-only: after backpressure the worker still
        // requests every free slot (capacity - in flight), as the D SDK does.
        var handler = new ActivationHandler(call => call switch
        {
            1 => Json($$"""{"jobs":[{{Job(1)}},{{Job(2)}}]}"""),
            <= 6 => TooManyRequests(),
            _ => Json("""{"jobs":[]}"""),
        });
        using var client = Client(handler, "LEGACY");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var worker = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "t", JobTimeoutMs = 30_000, MaxConcurrentJobs = 8, PollIntervalMs = 10, AutoStart = false },
            async (_, _) =>
            {
                await release.Task;
                return null;
            });
        worker.Start();

        await WaitUntilAsync(() => handler.Requested.Count >= 8);
        release.SetResult();
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        var requested = handler.Requested.ToArray();
        Assert.Equal(8, requested[0]);
        // Every poll while 2 jobs are held asks for all 6 free slots, despite 5 rejections.
        Assert.All(requested[1..8], r => Assert.Equal(6, r));
    }

    [Fact]
    public async Task Routine_backpressure_keeps_activation_batches_within_10_percent_of_capacity()
    {
        // A gateway that rejects 1 in 10 activations with 503 (C8's routine flow signal). No jobs
        // are held, so without an activation limit every poll asks for full capacity; the
        // limit must not collapse and cost more than 10% of that.
        const int capacity = 32;
        var handler = new ActivationHandler(call => call % 10 == 0 ? ServiceUnavailable() : Json("""{"jobs":[]}"""));
        using var client = Client(handler);

        await using var worker = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "t", JobTimeoutMs = 30_000, MaxConcurrentJobs = capacity, PollIntervalMs = 1, AutoStart = false },
            (_, _) => Task.FromResult<object?>(null));
        worker.Start();

        await WaitUntilAsync(() => handler.Requested.Count >= 200);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        var requested = handler.Requested.ToArray()[..200];
        Assert.True(requested.Average() >= 0.9 * capacity,
            $"average batch {requested.Average():F1} fell below 90% of capacity {capacity}");
    }
}
