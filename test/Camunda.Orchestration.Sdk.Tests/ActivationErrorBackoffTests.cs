using System.Net;
using System.Text;
using Microsoft.Extensions.Time.Testing;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Poll contract rules <c>activate.error-backoff</c> and <c>activate.backoff-reset</c>
/// (Ada spec/traces/poll.json).
/// </summary>
public class ActivationErrorBackoffTests
{
    private sealed class FixedRandom(double value) : IRandomSource
    {
        public double NextDouble() => value;
    }

    // [streak, pollIntervalMs, expectedLo, expectedHi] — the windows from poll.json.
    [Theory]
    [InlineData(1, 500, 1000, 2000)]     // poll:transient-errors-then-success, gap 0
    [InlineData(2, 500, 2000, 4000)]     // streak of 2
    [InlineData(3, 500, 4000, 8000)]
    [InlineData(1, 5000, 5000, 5000)]    // poll:floor-above-backoff
    [InlineData(1, 0, 1000, 2000)]       // no poll interval: still never 0
    [InlineData(10, 500, 30000, 60000)]  // capped at 60 s
    [InlineData(100, 500, 30000, 60000)] // no overflow on long streaks
    public void DelayFallsInTheContractWindow(int streak, int poll, int lo, int hi)
    {
        Assert.Equal(lo, ActivationErrorBackoff.ComputeDelayMs(streak, poll, 2000, 60000, 0.0));
        Assert.Equal(hi, ActivationErrorBackoff.ComputeDelayMs(streak, poll, 2000, 60000, 1.0));
        var mid = ActivationErrorBackoff.ComputeDelayMs(streak, poll, 2000, 60000, 0.5);
        Assert.InRange(mid, lo, hi);
        Assert.True(mid > 0);
    }

    [Fact]
    public void SuccessResetsTheStreak()
    {
        var backoff = new ActivationErrorBackoff();
        var rnd = new FixedRandom(0);
        Assert.Equal(1000, backoff.OnTransientError(500, rnd));
        Assert.Equal(2000, backoff.OnTransientError(500, rnd));
        backoff.Reset();
        Assert.Equal(0, backoff.Streak);
        Assert.Equal(1000, backoff.OnTransientError(500, rnd));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(503, true)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(404, false)]
    public void ClassifiesTransientStatuses(int status, bool transient)
    {
        Assert.Equal(transient, ActivationErrorBackoff.IsTransient(new HttpSdkException("x", status)));
    }

    [Fact]
    public void TransportFailureIsTransient()
    {
        Assert.True(ActivationErrorBackoff.IsTransient(new HttpRequestException("connection refused")));
    }

    private static HttpResponseMessage Status(HttpStatusCode code, string body) => new(code)
    {
        Content = new StringContent(body, Encoding.UTF8,
            code == HttpStatusCode.OK ? "application/json" : "application/problem+json"),
    };

    private static readonly string Problem503 = """{"type":"about:blank","title":"Unavailable","status":503,"detail":"down"}""";
    private static readonly string Problem401 = """{"type":"about:blank","title":"Unauthorized","status":401,"detail":"no"}""";

    private sealed class ScriptHandler(FakeTimeProvider clock, Func<int, HttpResponseMessage> script) : HttpMessageHandler
    {
        private int _n;
        public List<DateTimeOffset> Activations { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/jobs/activation", StringComparison.Ordinal))
                return Task.FromResult(Status(HttpStatusCode.NoContent, ""));
            int i;
            lock (Activations)
            {
                Activations.Add(clock.GetUtcNow());
                i = _n++;
            }
            return Task.FromResult(script(i));
        }

        public int Count { get { lock (Activations) return Activations.Count; } }
    }

    private static async Task<bool> WaitFor(Func<bool> condition, int timeoutMs = 5_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
                return true;
            await Task.Delay(5);
        }
        return condition();
    }

    /// <summary>
    /// Replays the gaps of poll:errors-success-empty-polls and
    /// poll:auth-rejection-holds-transient-streak through a real worker on a fake clock
    /// (jitter pinned to the low end of the window).
    /// </summary>
    [Theory]
    // errors, success (empty) resets, error again starts at base
    [InlineData(new[] { 503, 503, 200, 503 }, new[] { 1000, 2000, 500, 1000 })]
    // auth rejection holds (does not reset) the transient streak
    [InlineData(new[] { 503, 401, 503 }, new[] { 1000, 500, 2000 })]
    public async Task WorkerGapsFollowTheErrorBackoff(int[] statuses, int[] expectedGaps)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var handler = new ScriptHandler(clock, i => i < statuses.Length
            ? statuses[i] switch
            {
                200 => Status(HttpStatusCode.OK, """{"jobs":[]}"""),
                401 => Status(HttpStatusCode.Unauthorized, Problem401),
                _ => Status((HttpStatusCode)statuses[i], Problem503),
            }
            : Status(HttpStatusCode.OK, """{"jobs":[]}"""));

        using var client = CamundaClient.Create(new CamundaOptions
        {
            Config = new Dictionary<string, string>
            {
                ["CAMUNDA_REST_ADDRESS"] = "http://localhost:8080/v2",
                ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
                ["CAMUNDA_SDK_HTTP_RETRY_MAX_ATTEMPTS"] = "1",
            },
            HttpMessageHandler = handler,
            TimeProvider = clock,
            RandomSource = new FixedRandom(0),
        });
        await using var worker = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "backoff-test", JobTimeoutMs = 60_000, PollIntervalMs = 500, StartupJitterMaxSeconds = 0 },
            (job, ct) => Task.FromResult<object?>(null));

        Assert.True(await WaitFor(() => handler.Count >= 1), "first activation");
        for (var g = 0; g < expectedGaps.Length; g++)
        {
            var before = handler.Count;
            // Let the loop reach its delay, then step to just before the expected gap.
            await Task.Delay(50);
            clock.Advance(TimeSpan.FromMilliseconds(expectedGaps[g] - 1));
            await Task.Delay(100);
            Assert.True(handler.Count == before, $"gap {g}: activation came before {expectedGaps[g]} ms");
            clock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.True(await WaitFor(() => handler.Count > before), $"gap {g}: no activation at {expectedGaps[g]} ms");
        }

        await worker.StopAsync();
    }
}
