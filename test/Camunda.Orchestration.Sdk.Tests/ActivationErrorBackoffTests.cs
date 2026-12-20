using System.Net;
using System.Text;
using Camunda.Orchestration.Sdk.Contract;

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

    // Ada Classify_Activate_Error: 401/403 auth, 429 or 503 RESOURCE_EXHAUSTED backpressure,
    // everything else (including other 4xx/5xx) transient.
    [Theory]
    [InlineData(0, null, "Transient")]
    [InlineData(429, null, "Backpressure")]
    [InlineData(429, "Too Many Requests", "Backpressure")]
    [InlineData(503, "RESOURCE_EXHAUSTED", "Backpressure")]
    [InlineData(503, "Service Unavailable", "Transient")]
    [InlineData(503, null, "Transient")]
    [InlineData(500, "RESOURCE_EXHAUSTED", "Transient")]
    [InlineData(500, null, "Transient")]
    [InlineData(400, null, "Transient")]
    [InlineData(404, null, "Transient")]
    [InlineData(401, null, "Auth")]
    [InlineData(403, null, "Auth")]
    public void ClassifiesLikeTheContractKernel(int status, string? title, string expected)
    {
        var cls = ActivationErrorBackoff.Classify(new HttpSdkException("x", status) { Title = title });
        Assert.Equal(expected, cls.ToString());
        Assert.Equal(cls, PollState.Classify(status, title == "RESOURCE_EXHAUSTED"));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "Backpressure")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Transient")]
    [InlineData(HttpStatusCode.Unauthorized, "Auth")]
    public void ClassifiesBareTransportStatuses(HttpStatusCode code, string expected)
    {
        Assert.Equal(expected, ActivationErrorBackoff.Classify(new HttpRequestException("x", null, code)).ToString());
    }

    [Fact]
    public void TransportCancellationIsTransient()
    {
        Assert.Equal("Transient", ActivationErrorBackoff.Classify(new OperationCanceledException("timeout")).ToString());
        Assert.Equal("Transient", ActivationErrorBackoff.Classify(new TaskCanceledException("timeout")).ToString());
    }

    [Fact]
    public void TransportFailureIsTransient()
    {
        Assert.Equal("Transient", ActivationErrorBackoff.Classify(new HttpRequestException("connection refused")).ToString());
    }

    private static HttpResponseMessage Status(HttpStatusCode code, string body) => new(code)
    {
        Content = new StringContent(body, Encoding.UTF8,
            code == HttpStatusCode.OK ? "application/json" : "application/problem+json"),
    };

    private static readonly string Problem503 = """{"type":"about:blank","title":"Unavailable","status":503,"detail":"down"}""";
    private static readonly string ProblemExhausted = """{"type":"about:blank","title":"RESOURCE_EXHAUSTED","status":503,"detail":"busy"}""";
    private static readonly string Problem429 = """{"type":"about:blank","title":"Too Many Requests","status":429,"detail":"busy"}""";
    private static readonly string Problem401 = """{"type":"about:blank","title":"Unauthorized","status":401,"detail":"no"}""";

    private sealed class ScriptHandler(Func<int, HttpResponseMessage> script) : HttpMessageHandler
    {
        private int _n;
        private readonly object _lock = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/jobs/activation", StringComparison.Ordinal))
                return Task.FromResult(Status(HttpStatusCode.NoContent, ""));
            int i;
            lock (_lock)
                i = _n++;
            return Task.FromResult(script(i));
        }

        public int Count { get { lock (_lock) return _n; } }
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
    // poll:resource-exhausted-run-keeps-streak-zero: backpressure backs off on its own clock
    // (ceilings 500, 1000; low end floored at the 500 ms poll interval)
    [InlineData(new[] { 5030, 5030, 200, 503 }, new[] { 500, 500, 500, 1000 })]
    // poll:transient-then-backpressure-holds-streak: backpressure neither advances nor resets
    [InlineData(new[] { 503, 5030, 503 }, new[] { 1000, 500, 2000 })]
    // poll:429-is-backpressure
    // (backpressure ceilings 500, 1000, 2000: the transient error between them keeps the clock)
    [InlineData(new[] { 429, 429, 503, 429, 503 }, new[] { 500, 500, 1000, 1000, 2000 })]
    // a successful (empty) activation resets the backpressure clock too
    [InlineData(new[] { 429, 429, 429, 200, 429 }, new[] { 500, 500, 1000, 500, 500 })]
    public async Task WorkerGapsFollowTheErrorBackoff(int[] statuses, int[] expectedGaps) =>
        await AssertWorkerGaps(statuses, expectedGaps, pollIntervalMs: 500);

    /// <summary>
    /// activate.backpressure-pacing (Ada PR 118): every class of backpressure (429 and 503
    /// RESOURCE_EXHAUSTED) backs off independently, ceiling 500 ms doubling to the error cap,
    /// each wait in [C/2, C] floored at max(pollIntervalMs, 100 ms). Covers
    /// poll:backpressure-floor-with-zero-interval and poll:backpressure-above-floor-uses-interval.
    /// </summary>
    private static readonly int[] BackpressureStatuses = [429, 5030, 429, 5030];

    [Theory]
    [InlineData(0, new[] { 250, 500, 1000, 2000 })]
    [InlineData(50, new[] { 250, 500, 1000, 2000 })]
    [InlineData(250, new[] { 250, 500, 1000, 2000 })]
    [InlineData(1000, new[] { 1000, 1000, 1000, 2000 })]
    public async Task BackpressureBacksOffIndependentlyAboveTheFloor(int pollIntervalMs, int[] gaps)
    {
        await AssertWorkerGaps(BackpressureStatuses, gaps, pollIntervalMs);
    }

    [Theory]
    [InlineData(1, 0, 0.0, 250)]
    [InlineData(1, 0, 1.0, 500)]
    [InlineData(10, 0, 0.0, 30000)]   // capped at 60 s
    [InlineData(10, 0, 1.0, 60000)]
    [InlineData(1, 700, 0.0, 700)]    // floor above the low end
    [InlineData(1, 700, 1.0, 700)]    // floor above the ceiling
    public void BackpressureDelayFollowsTheContractWindow(int rejections, int poll, double u, int expected)
    {
        var backoff = new ActivationErrorBackoff();
        var rnd = new FixedRandom(u);
        var delay = 0;
        for (var i = 0; i < rejections; i++)
            delay = backoff.OnBackpressure(poll, rnd);
        Assert.Equal(expected, delay);
        Assert.Equal(0, backoff.Streak);
        backoff.Reset();
        Assert.Equal(0, backoff.PressureBackoffMs);
    }

    private static async Task AssertWorkerGaps(int[] statuses, int[] expectedGaps, int pollIntervalMs)
    {
        var clock = new InstrumentedFakeTimeProvider(DateTimeOffset.UnixEpoch);
        var handler = new ScriptHandler(i => i < statuses.Length
            ? statuses[i] switch
            {
                200 => Status(HttpStatusCode.OK, """{"jobs":[]}"""),
                401 => Status(HttpStatusCode.Unauthorized, Problem401),
                429 => Status(HttpStatusCode.TooManyRequests, Problem429),
                // 5030: a 503 whose problem title is RESOURCE_EXHAUSTED (broker backpressure).
                5030 => Status(HttpStatusCode.ServiceUnavailable, ProblemExhausted),
                _ => Status((HttpStatusCode)statuses[i], Problem503),
            }
            // After the script, a transient error parks the loop on the (unadvanced) fake
            // clock; an empty success would spin with a zero poll interval.
            : Status(HttpStatusCode.ServiceUnavailable, Problem503));

        // Default HTTP retry settings: the worker's activation must not retry inside the
        // client, so every retry is one of the poll loop's backoff gaps.
        using var client = CamundaClient.Create(new CamundaOptions
        {
            Config = new Dictionary<string, string>
            {
                ["CAMUNDA_REST_ADDRESS"] = "http://localhost:8080/v2",
                ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
            },
            HttpMessageHandler = handler,
            TimeProvider = clock,
            RandomSource = new FixedRandom(0),
        });
        await using var worker = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "backoff-test", JobTimeoutMs = 60_000, PollIntervalMs = pollIntervalMs, StartupJitterMaxSeconds = 0 },
            (job, ct) => Task.FromResult<object?>(null));

        var timers = 0;
        Assert.True(await WaitFor(() => handler.Count >= 1), "first activation");
        for (var g = 0; g < expectedGaps.Length; g++)
        {
            var before = handler.Count;
            // Readiness signal: the loop has registered the timer for this gap.
            await clock.WaitForTimersAsync(timers + 1);
            timers = clock.TimersCreated;
            Assert.Equal(TimeSpan.FromMilliseconds(expectedGaps[g]), clock.DueTimes[timers - 1]);
            Assert.Equal(before, handler.Count);
            clock.Advance(TimeSpan.FromMilliseconds(expectedGaps[g]));
            Assert.True(await WaitFor(() => handler.Count > before), $"gap {g}: no activation at {expectedGaps[g]} ms");
            Assert.Equal(before + 1, handler.Count);
        }

        await worker.StopAsync();
    }
}
