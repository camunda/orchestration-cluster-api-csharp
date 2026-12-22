using System.Net;
using System.Text;
using Camunda.Orchestration.Sdk.Contract;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// The worker's activation pacing comes from the contract kernel: the poll machine
/// (<c>activate.error-backoff</c>, <c>activate.backoff-reset</c>) and the client-scoped auth
/// machine (<c>activate.auth-backoff</c>). The machines themselves are replayed against the Ada
/// traces in <see cref="ContractTraceReplayTests"/>.
/// </summary>
public class WorkerActivationPacingTests
{
    private sealed class FixedRandom(double value) : IRandomSource
    {
        public double NextDouble() => value;
    }

    [Fact]
    public void SharedAuthBackoffAllowsOneProbePerWindowAcrossWorkers()
    {
        var clock = new InstrumentedFakeTimeProvider(DateTimeOffset.UnixEpoch);
        var auth = new ClientAuthBackoff(clock);
        Assert.True(auth.TryProbe(out _));
        auth.NoteRequestOutcome(401);
        // Every worker of the client is held for the window, not just the one rejected.
        Assert.False(auth.TryProbe(out var wait));
        Assert.Equal(2000, wait);
        clock.Advance(TimeSpan.FromMilliseconds(2000));
        Assert.True(auth.TryProbe(out _));
        Assert.False(auth.TryProbe(out _));
        auth.NoteRequestOutcome(403);
        Assert.Equal(4000, auth.RemainingWaitMs());
        // Any successful request clears it for every worker.
        auth.NoteRequestOutcome(204);
        Assert.False(auth.IsRejected);
        Assert.True(auth.TryProbe(out _));
        Assert.True(auth.TryProbe(out _));
    }

    private static HttpResponseMessage Status(HttpStatusCode code, string body) => new(code)
    {
        Content = new StringContent(body, Encoding.UTF8,
            code == HttpStatusCode.OK ? "application/json" : "application/problem+json"),
    };

    private static readonly string Problem503 = """{"type":"about:blank","title":"Unavailable","status":503,"detail":"down"}""";
    private static string ProblemExhausted(int status) =>
        $$"""{"type":"about:blank","title":"RESOURCE_EXHAUSTED","status":{{status}},"detail":"backpressure"}""";
    private static readonly string Problem401 = """{"type":"about:blank","title":"Unauthorized","status":401,"detail":"no"}""";
    private static readonly string Problem403 = """{"type":"about:blank","title":"Forbidden","status":403,"detail":"no"}""";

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
    /// poll:auth-rejection-holds-transient-streak (with the auth machine) through a real worker on a fake clock
    /// (jitter pinned to the low end of the window).
    /// </summary>
    [Theory]
    // errors, success (empty) resets, error again starts at base
    [InlineData(new[] { 503, 503, 200, 503 }, new[] { 1000, 2000, 500, 1000 })]
    // auth rejection holds (does not reset) the transient streak, and waits the auth window
    [InlineData(new[] { 503, 401, 503 }, new[] { 1000, 2000, 2000 })]
    // conformance poll:auth-rejection-holds-transient-streak: 401 waits the 2 s auth window,
    // 403 doubles it, a transient error while rejected waits out the window, success clears it
    [InlineData(new[] { 401, 403, 503, 200, 503 }, new[] { 2000, 4000, 4000, 500, 1000 })]
    // backpressure (429, 500/503 RESOURCE_EXHAUSTED; 1500/1503 = RESOURCE_EXHAUSTED body) is a
    // transient error: consecutive responses back off exponentially and success resets the base
    [InlineData(new[] { 429, 429, 429, 200, 429 }, new[] { 1000, 2000, 4000, 500, 1000 })]
    [InlineData(new[] { 1503, 1503, 1503, 200, 1503 }, new[] { 1000, 2000, 4000, 500, 1000 })]
    [InlineData(new[] { 1500, 1500, 1500, 200, 1500 }, new[] { 1000, 2000, 4000, 500, 1000 })]
    // mixed backpressure and other transient failures share one streak
    [InlineData(new[] { 429, 503, 1500, 1503, 200, 429 }, new[] { 1000, 2000, 4000, 8000, 500, 1000 })]
    public async Task WorkerGapsFollowTheKernelMachines(int[] statuses, int[] expectedGaps)
    {
        var clock = new InstrumentedFakeTimeProvider(DateTimeOffset.UnixEpoch);
        var handler = new ScriptHandler(i => i < statuses.Length
            ? statuses[i] switch
            {
                200 => Status(HttpStatusCode.OK, """{"jobs":[]}"""),
                401 => Status(HttpStatusCode.Unauthorized, Problem401),
                403 => Status(HttpStatusCode.Forbidden, Problem403),
                429 => Status(HttpStatusCode.TooManyRequests, ProblemExhausted(429)),
                1500 => Status(HttpStatusCode.InternalServerError, ProblemExhausted(500)),
                1503 => Status(HttpStatusCode.ServiceUnavailable, ProblemExhausted(503)),
                _ => Status((HttpStatusCode)statuses[i], Problem503),
            }
            : Status(HttpStatusCode.OK, """{"jobs":[]}"""));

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
            new JobWorkerConfig { JobType = "backoff-test", JobTimeoutMs = 60_000, PollIntervalMs = 500, StartupJitterMaxSeconds = 0 },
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

    /// <summary>
    /// Every send path feeds the shared auth machine, including a rejection that never yields a
    /// response: a 401/403 from the OAuth token endpoint surfaces as a CamundaAuthException.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task TokenEndpointRejectionIsRecordedInTheSharedAuthMachine(HttpStatusCode code)
    {
        using var tokenEndpoint = new SecretLeakageTests.LoopbackTokenEndpoint(_ => (code, "{}"));
        var resource = new MockHttpMessageHandler();
        using var client = new CamundaClient(new CamundaOptions
        {
            Config = new Dictionary<string, string>
            {
                [ConfigKeys.RestAddress] = "https://mock.local",
                [ConfigKeys.AuthStrategy] = "OAUTH",
                [ConfigKeys.ClientId] = "id",
                [ConfigKeys.ClientSecret] = "secret",
                [ConfigKeys.OAuthUrl] = tokenEndpoint.Url,
                [ConfigKeys.TokenAudience] = "aud",
                [ConfigKeys.OAuthRetryMax] = "1",
                [ConfigKeys.OAuthRetryBaseDelayMs] = "1",
                [ConfigKeys.OAuthTimeoutMs] = "5000",
                [ConfigKeys.HttpRetryMaxAttempts] = "1",
            },
            HttpMessageHandler = resource,
            TimeProvider = new InstrumentedFakeTimeProvider(DateTimeOffset.UnixEpoch),
        });

        await Assert.ThrowsAnyAsync<Exception>(() => client.ActivateJobsSingleAttemptAsync(
            new JobActivationRequest { Type = "t", Timeout = 1000, MaxJobsToActivate = 1 }));
        Assert.True(client.AuthBackoff.IsRejected);
        // Recorded once: the window is the base window, not a doubled one.
        Assert.Equal(2000, client.AuthBackoff.RemainingWaitMs());
    }

    private static CamundaClient OAuthClient(string tokenUrl, InstrumentedFakeTimeProvider clock) => new(new CamundaOptions
    {
        Config = new Dictionary<string, string>
        {
            [ConfigKeys.RestAddress] = "https://mock.local",
            [ConfigKeys.AuthStrategy] = "OAUTH",
            [ConfigKeys.ClientId] = "id",
            [ConfigKeys.ClientSecret] = "secret",
            [ConfigKeys.OAuthUrl] = tokenUrl,
            [ConfigKeys.TokenAudience] = "aud",
            [ConfigKeys.OAuthRetryMax] = "1",
            [ConfigKeys.OAuthRetryBaseDelayMs] = "1",
            [ConfigKeys.OAuthTimeoutMs] = "5000",
            [ConfigKeys.HttpRetryMaxAttempts] = "1",
        },
        HttpMessageHandler = new MockHttpMessageHandler(),
        TimeProvider = clock,
    });

    /// <summary>A gated activation as the worker sends it: probe claimed late, peeked early.</summary>
    private static Task<JobActivationResult> Probe(CamundaClient client) => client.ActivateJobsSingleAttemptAsync(
        new JobActivationRequest { Type = "t", Timeout = 1000, MaxJobsToActivate = 1 },
        admit: () => client.AuthBackoff.TryProbe(out _),
        admitAvailable: () => client.AuthBackoff.ProbeAvailable(out _));

    /// <summary>
    /// While the shared auth hold is active, no worker's gated send reaches the token endpoint.
    /// </summary>
    [Fact]
    public async Task TokenAcquisitionIsGatedByTheSharedAuthHold()
    {
        using var tokenEndpoint = new SecretLeakageTests.LoopbackTokenEndpoint(_ => (HttpStatusCode.Unauthorized, "{}"));
        var clock = new InstrumentedFakeTimeProvider(DateTimeOffset.UnixEpoch);
        using var client = OAuthClient(tokenEndpoint.Url, clock);

        await Assert.ThrowsAnyAsync<Exception>(() => Probe(client));
        Assert.True(client.AuthBackoff.IsRejected);
        var fetches = tokenEndpoint.RequestBodies.Count;

        // Several workers try during the hold: none is admitted, none fetches a token.
        var held = Enumerable.Range(0, 4).Select(_ => Probe(client)).ToArray();
        foreach (var t in held)
            await Assert.ThrowsAsync<CamundaClient.SendNotAdmittedException>(() => t);
        Assert.Equal(fetches, tokenEndpoint.RequestBodies.Count);
    }

    /// <summary>
    /// A probe whose token acquisition fails for any reason (here 401 then 503) still spends the
    /// window, so the next probe waits a full window rather than following immediately.
    /// </summary>
    [Fact]
    public async Task FailedTokenProbeAdvancesTheAuthWindow()
    {
        var n = 0;
        using var tokenEndpoint = new SecretLeakageTests.LoopbackTokenEndpoint(_ =>
            Interlocked.Increment(ref n) == 1 ? (HttpStatusCode.Unauthorized, "{}") : (HttpStatusCode.ServiceUnavailable, "{}"));
        var clock = new InstrumentedFakeTimeProvider(DateTimeOffset.UnixEpoch);
        using var client = OAuthClient(tokenEndpoint.Url, clock);

        await Assert.ThrowsAnyAsync<Exception>(() => Probe(client));
        Assert.Equal(2000, client.AuthBackoff.RemainingWaitMs());

        clock.Advance(TimeSpan.FromMilliseconds(2000));
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Probe(client));
        Assert.IsNotType<CamundaClient.SendNotAdmittedException>(ex);
        Assert.True(client.AuthBackoff.IsRejected);
        Assert.Equal(2000, client.AuthBackoff.RemainingWaitMs());

        clock.Advance(TimeSpan.FromMilliseconds(1000));
        var fetches = tokenEndpoint.RequestBodies.Count;
        await Assert.ThrowsAsync<CamundaClient.SendNotAdmittedException>(() => Probe(client));
        Assert.Equal(fetches, tokenEndpoint.RequestBodies.Count);
    }

    /// <summary>
    /// Two workers pass the pre-lock check at an expired window and queue on the token refresh
    /// lock. The first fetch fails and renews the hold; the queued worker must re-check
    /// admission under the lock and not reach the token endpoint during the renewed hold.
    /// </summary>
    [Fact]
    public async Task QueuedTokenFetchRechecksAdmissionAfterAFailedProbe()
    {
        var n = 0;
        using var firstFetchSeen = new ManualResetEventSlim();
        using var releaseFirstFetch = new ManualResetEventSlim();
        using var tokenEndpoint = new SecretLeakageTests.LoopbackTokenEndpoint(_ =>
        {
            var call = Interlocked.Increment(ref n);
            if (call == 1)
                return (HttpStatusCode.Unauthorized, "{}");
            if (call == 2)
            {
                firstFetchSeen.Set();
                releaseFirstFetch.Wait(TimeSpan.FromSeconds(10));
            }
            return (HttpStatusCode.ServiceUnavailable, "{}");
        });
        var clock = new InstrumentedFakeTimeProvider(DateTimeOffset.UnixEpoch);
        using var client = OAuthClient(tokenEndpoint.Url, clock);

        await Assert.ThrowsAnyAsync<Exception>(() => Probe(client));
        clock.Advance(TimeSpan.FromMilliseconds(2000));

        var first = Probe(client);
        Assert.True(firstFetchSeen.Wait(TimeSpan.FromSeconds(5)));
        var second = Probe(client); // passes the pre-lock check, queues on the refresh lock
        releaseFirstFetch.Set();

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => first);
        Assert.IsNotType<CamundaClient.SendNotAdmittedException>(ex);
        await Assert.ThrowsAsync<CamundaClient.SendNotAdmittedException>(() => second);
        Assert.Equal(2, Volatile.Read(ref n));
        Assert.True(client.AuthBackoff.IsRejected);
    }

    /// <summary>
    /// From healthy auth state, a worker queued on the token refresh lock behind a fetch that the
    /// token endpoint rejects (401/403) must see that rejection's hold under the lock: the
    /// rejection is published before the lock is released, and recorded only once.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task QueuedTokenFetchSeesARejectionFromHealthyState(HttpStatusCode code)
    {
        var n = 0;
        using var firstFetchSeen = new ManualResetEventSlim();
        using var releaseFirstFetch = new ManualResetEventSlim();
        using var tokenEndpoint = new SecretLeakageTests.LoopbackTokenEndpoint(_ =>
        {
            if (Interlocked.Increment(ref n) == 1)
            {
                firstFetchSeen.Set();
                releaseFirstFetch.Wait(TimeSpan.FromSeconds(10));
            }
            return (code, "{}");
        });
        var clock = new InstrumentedFakeTimeProvider(DateTimeOffset.UnixEpoch);
        using var client = OAuthClient(tokenEndpoint.Url, clock);
        Assert.False(client.AuthBackoff.IsRejected);

        var first = Probe(client);
        Assert.True(firstFetchSeen.Wait(TimeSpan.FromSeconds(5)));
        var second = Probe(client); // healthy: passes the pre-lock check, queues on the refresh lock
        releaseFirstFetch.Set();

        await Assert.ThrowsAnyAsync<Exception>(() => first);
        await Assert.ThrowsAsync<CamundaClient.SendNotAdmittedException>(() => second);
        Assert.Equal(1, Volatile.Read(ref n));
        Assert.True(client.AuthBackoff.IsRejected);
        // Recorded once: the base window, not a doubled one.
        Assert.Equal(2000, client.AuthBackoff.RemainingWaitMs());
    }

    /// <summary>
    /// The auth probe is claimed after the backpressure permit is acquired, so a denied claim
    /// sends nothing and gives the permit back.
    /// </summary>
    [Fact]
    public async Task ActivationAdmissionIsCheckedWhileHoldingThePermit()
    {
        var handler = new ScriptHandler(_ => Status(HttpStatusCode.OK, """{"jobs":[]}"""));
        using var client = CamundaClient.Create(new CamundaOptions
        {
            Config = new Dictionary<string, string>
            {
                ["CAMUNDA_REST_ADDRESS"] = "http://localhost:8080/v2",
                ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
                // An enabled gate counts permits even while unbounded.
                ["CAMUNDA_SDK_BACKPRESSURE_PROFILE"] = "BALANCED",
            },
            HttpMessageHandler = handler,
        });
        var request = new JobActivationRequest { Type = "t", Timeout = 1000, MaxJobsToActivate = 1 };
        var outstandingAtClaim = -1;
        await Assert.ThrowsAsync<CamundaClient.SendNotAdmittedException>(() =>
            client.ActivateJobsSingleAttemptAsync(request, admit: () =>
            {
                outstandingAtClaim = client.BackpressureOutstanding;
                return false;
            }));
        // Claimed while holding exactly this request's permit.
        Assert.Equal(1, outstandingAtClaim);
        Assert.Equal(0, handler.Count);
        Assert.Equal(0, client.BackpressureOutstanding);

        await client.ActivateJobsSingleAttemptAsync(request, admit: () => true);
        Assert.Equal(1, handler.Count);
    }

    /// <summary>
    /// The admission check (the worker's auth probe) runs only after token acquisition: two
    /// activations held up by one slow shared token refresh must not claim it while waiting,
    /// or probes claimed in successive windows would be sent together when the refresh ends.
    /// </summary>
    [Fact]
    public async Task ActivationAdmissionIsCheckedAfterTokenAcquisition()
    {
        using var release = new ManualResetEventSlim(false);
        var tokenIssued = 0;
        using var tokenEndpoint = new SecretLeakageTests.LoopbackTokenEndpoint(_ =>
        {
            // Safety net only, not a correctness signal: the test releases it explicitly.
            release.Wait(TimeSpan.FromSeconds(30));
            Interlocked.Exchange(ref tokenIssued, 1);
            return (HttpStatusCode.OK, """{"access_token":"tok","expires_in":3600}""");
        });
        var handler = new ScriptHandler(_ => Status(HttpStatusCode.OK, """{"jobs":[]}"""));
        using var client = new CamundaClient(new CamundaOptions
        {
            Config = new Dictionary<string, string>
            {
                [ConfigKeys.RestAddress] = "https://mock.local",
                [ConfigKeys.AuthStrategy] = "OAUTH",
                [ConfigKeys.ClientId] = "id",
                [ConfigKeys.ClientSecret] = "secret",
                [ConfigKeys.OAuthUrl] = tokenEndpoint.Url,
                [ConfigKeys.TokenAudience] = "aud",
                [ConfigKeys.OAuthTimeoutMs] = "30000",
            },
            HttpMessageHandler = handler,
        });
        var request = new JobActivationRequest { Type = "t", Timeout = 1000, MaxJobsToActivate = 1 };
        var claims = 0;
        var claimsBeforeToken = 0;
        bool Admit()
        {
            Interlocked.Increment(ref claims);
            if (Volatile.Read(ref tokenIssued) == 0)
                Interlocked.Increment(ref claimsBeforeToken);
            return true;
        }
        var a = client.ActivateJobsSingleAttemptAsync(request, admit: Admit);
        var b = client.ActivateJobsSingleAttemptAsync(request, admit: Admit);
        Assert.True(await WaitFor(() => tokenEndpoint.RequestBodies.Count >= 1));
        Assert.Equal(0, Volatile.Read(ref claims));
        release.Set();
        await Task.WhenAll(a, b);
        Assert.Equal(2, claims);
        Assert.Equal(0, claimsBeforeToken);
        Assert.Equal(2, handler.Count);
    }

    /// <summary>
    /// A caller-supplied handler that throws a 401/403 <see cref="HttpRequestException"/>
    /// (instead of returning a response) is still recorded in the shared auth machine.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ThrownAuthStatusHttpRequestExceptionIsRecorded(HttpStatusCode code)
    {
        var handler = new ScriptHandler(_ => throw new HttpRequestException("rejected", null, code));
        using var client = CamundaClient.Create(new CamundaOptions
        {
            Config = new Dictionary<string, string>
            {
                ["CAMUNDA_REST_ADDRESS"] = "http://localhost:8080/v2",
                ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
                [ConfigKeys.HttpRetryMaxAttempts] = "1",
            },
            HttpMessageHandler = handler,
        });
        await Assert.ThrowsAnyAsync<Exception>(() => client.ActivateJobsSingleAttemptAsync(
            new JobActivationRequest { Type = "t", Timeout = 1000, MaxJobsToActivate = 1 }));
        Assert.True(client.AuthBackoff.IsRejected);
    }
}
