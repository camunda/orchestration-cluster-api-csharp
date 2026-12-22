using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Lease-expiry fencing (#606): once an activation's lease has expired (its deadline passed) or
/// been superseded (the same job was activated again), a settlement command from that stale
/// activation is refused locally and never reaches the wire, so it cannot settle another
/// worker's activation of the job.
///
/// <para>Class-of-defect scope: every settlement path (the worker's automatic complete, a
/// handler-issued complete, the worker's failJob after a handler error, and throwError after a
/// BPMN error) crossed with both ways a lease is lost (expiry, supersession). For each, the only
/// settlement on the wire must be the new activation's.</para>
/// </summary>
public class JobLeaseFencingTests
{
    private const long Start = 1_000_000_000_000;
    private const long StaleDeadline = Start + 10_000;
    private const long FreshDeadline = Start + 600_000;

    /// <summary>Advances the clock while the request is on the wire (response latency).</summary>
    private sealed class AdvanceClock(FakeTimeProvider clock, long ms, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            clock.Advance(TimeSpan.FromMilliseconds(ms));
            return base.SendAsync(request, ct);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request, body);
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private static string Jobs(string jobKey, long deadline, string token) => $$"""
        {"jobs":[{
            "type":"fence-test","processDefinitionId":"p","processDefinitionVersion":1,
            "elementId":"e","customHeaders":{},"worker":"w","retries":3,
            "deadline":{{deadline}},"variables":{},"tenantId":"<default>",
            "jobKey":"{{jobKey}}","processInstanceKey":"789012","processDefinitionKey":"345678",
            "elementInstanceKey":"901234","kind":"BPMN_ELEMENT","listenerEventType":"UNSPECIFIED",
            "jobLeaseToken":"{{token}}"
        }]}
        """;

    private static async Task<bool> WaitFor(Func<bool> condition, int timeoutMs = 10_000)
    {
        // Safety net only: every condition is driven by a deterministic signal from the test.
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
                return true;
            await Task.Delay(5);
        }
        return condition();
    }

    [Theory]
    [InlineData("auto-complete", "expired")]
    [InlineData("handler-complete", "expired")]
    [InlineData("fail", "expired")]
    [InlineData("throw-error", "expired")]
    [InlineData("auto-complete", "superseded")]
    [InlineData("handler-complete", "superseded")]
    [InlineData("fail", "superseded")]
    [InlineData("throw-error", "superseded")]
    public async Task Stale_settlement_is_not_sent_after_reactivation_on_another_worker(string action, string cause)
    {
        const string jobKey = "2251799813685249";
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(Start));
        var servedA = 0;
        var serveB = 0; // 1 once B may activate the job
        var servedB = 0;
        var settlements = new ConcurrentQueue<(string Path, string? Token)>();

        var http = new StubHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/jobs/activation", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(body);
                var worker = doc.RootElement.GetProperty("worker").GetString();
                if (worker == "worker-a" && Interlocked.Exchange(ref servedA, 1) == 0)
                    return Json(Jobs(jobKey, cause == "expired" ? StaleDeadline : FreshDeadline, "lease-a"));
                if (worker == "worker-b" && Volatile.Read(ref serveB) == 1 && Interlocked.Exchange(ref servedB, 1) == 0)
                    return Json(Jobs(jobKey, FreshDeadline, "lease-b"));
                return Json("""{"jobs":[]}""");
            }
            string? token = null;
            if (body.Length > 0)
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("jobLeaseToken", out var t))
                    token = t.GetString();
            }
            settlements.Enqueue((path, token));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });

        var logs = new LogCapture();
        using var client = CamundaClient.Create(new CamundaOptions
        {
            Config = new Dictionary<string, string>
            {
                ["CAMUNDA_REST_ADDRESS"] = "http://localhost:8080/v2",
                ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
            },
            HttpMessageHandler = http,
            TimeProvider = clock,
            LoggerFactory = logs,
        });

        // Expired cases re-activate the job through a separate client, so only A's deadline fences
        // it; superseded cases share the client, so supersession does.
        using var clientB = cause == "expired"
            ? CamundaClient.Create(new CamundaOptions
            {
                Config = new Dictionary<string, string>
                {
                    ["CAMUNDA_REST_ADDRESS"] = "http://localhost:8080/v2",
                    ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
                },
                HttpMessageHandler = http,
                TimeProvider = clock,
            })
            : null;

        var aStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? handlerCommandError = null;

        await using var workerA = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "fence-test", WorkerName = "worker-a", JobTimeoutMs = 10_000, PollIntervalMs = 1_000, WithLease = true },
            async (job, ct) =>
            {
                aStarted.TrySetResult();
                await releaseA.Task;
                switch (action)
                {
                    case "handler-complete":
                        try
                        {
                            await client.CompleteJobAsync(job, new JobCompletionRequest(), ct);
                        }
                        catch (Exception ex)
                        {
                            handlerCommandError = ex;
                        }
                        return null;
                    case "fail":
                        throw new InvalidOperationException("boom");
                    case "throw-error":
                        throw new BpmnErrorException("ERR", "bpmn");
                    default:
                        return null;
                }
            });

        await aStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        if (cause == "expired")
            clock.Advance(TimeSpan.FromSeconds(20)); // past A's deadline: the job times out

        // The job is re-activated on another worker, which completes it with its own lease.
        Volatile.Write(ref serveB, 1);
        await using var workerB = (clientB ?? client).CreateJobWorker(
            new JobWorkerConfig { JobType = "fence-test", WorkerName = "worker-b", JobTimeoutMs = 10_000, PollIntervalMs = 1_000, WithLease = true },
            (_, _) => Task.FromResult<object?>(null));

        Assert.True(await WaitFor(() => settlements.Any(s => s.Token == "lease-b")), "worker B never completed the job");
        Assert.True(await WaitFor(() => workerB.ActiveJobs == 0), "worker B never finished the job");

        // Now the stale activation on worker A tries to settle the job.
        releaseA.TrySetResult();
        Assert.True(await WaitFor(() => workerA.ActiveJobs == 0), "worker A never finished the job");

        var single = Assert.Single(settlements);
        Assert.Equal($"/v2/jobs/{jobKey}/completion", single.Path);
        Assert.Equal("lease-b", single.Token);
        if (action == "handler-complete")
            Assert.IsAssignableFrom<InvalidOperationException>(handlerCommandError);

        // The refusal is the intended fencing outcome: every worker settlement path logs it as a
        // warning without a stack trace, never as an error.
        Assert.DoesNotContain(logs.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
        Assert.DoesNotContain(logs.Entries, e => e.Exception is JobLeaseLostException);
        if (action != "handler-complete")
            Assert.Contains(logs.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                && e.Message.Contains("expired or was superseded", StringComparison.Ordinal));
    }

    private static JobCommandAttempt Attempt(string jobKey, bool fenced) => new() { JobKey = jobKey, Fenced = fenced };

    [Fact]
    public void Superseding_publishes_the_replacement_only_after_the_old_lease_is_lost()
    {
        var registry = JobCommandLedger.NewRegistry();
        var a = JobCommandLedger.Register("1", null, registry);
        var b = JobCommandLedger.Register("1", null, registry);
        Assert.True(a.Lost);
        Assert.Same(b, registry["1"]);
        using (JobCommandLedger.Enter(a))
            Assert.Throws<JobLeaseLostException>(() => JobCommandLedger.RecordSent("1", Attempt("1", false), Start));
    }

    [Fact]
    public void Older_activation_entered_late_does_not_supersede_a_newer_one()
    {
        // The worker registers in activation order; entering an older ledger later must not
        // invalidate the newer activation.
        var registry = JobCommandLedger.NewRegistry();
        var a = JobCommandLedger.Register("1", null, registry);
        var b = JobCommandLedger.Register("1", null, registry);
        using (JobCommandLedger.Enter(b, registry))
        using (JobCommandLedger.Enter(a))
        {
        }
        Assert.False(b.Lost);
        using (JobCommandLedger.Enter(b))
            JobCommandLedger.RecordSent("1", Attempt("1", true), Start);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("superseded")]
    public void Unfenced_retry_is_refused_once_the_lease_is_lost(string cause)
    {
        var registry = JobCommandLedger.NewRegistry();
        var a = JobCommandLedger.Register("1", StaleDeadline, registry);
        var attempt = Attempt("1", false);
        using var _ = JobCommandLedger.Enter(a);
        JobCommandLedger.RecordSent("1", attempt, Start); // first attempt, e.g. answered 503
        var now = Start;
        if (cause == "expired")
            now = StaleDeadline;
        else
            JobCommandLedger.Register("1", FreshDeadline, registry);
        Assert.Throws<JobLeaseLostException>(() => JobCommandLedger.RecordSent("1", attempt, now));
        // A fenced retry is left to the server's lease token check.
        attempt.Fenced = true;
        JobCommandLedger.RecordSent("1", attempt, now);
    }

    [Fact]
    public void Extended_timeout_moves_the_deadline()
    {
        var a = JobCommandLedger.Register("1", StaleDeadline, null);
        a.ExtendDeadline(StaleDeadline - 1, 60_000);
        using var _ = JobCommandLedger.Enter(a);
        JobCommandLedger.RecordSent("1", Attempt("1", false), StaleDeadline + 1);
        Assert.False(a.Lost);
    }

    [Fact]
    public void Expired_activation_arriving_late_does_not_supersede_a_fresh_one()
    {
        var registry = JobCommandLedger.NewRegistry();
        var fresh = JobCommandLedger.Register("1", FreshDeadline, registry, Start);
        var late = JobCommandLedger.Register("1", StaleDeadline, registry, StaleDeadline);
        Assert.True(late.Lost);
        Assert.False(fresh.Lost);
        Assert.Same(fresh, registry["1"]);
    }

    [Fact]
    public void Timeout_update_started_after_expiry_does_not_restore_settlement()
    {
        var a = JobCommandLedger.Register("1", StaleDeadline, null);
        a.ExtendDeadline(StaleDeadline, 60_000); // update dispatched at the deadline
        using var _ = JobCommandLedger.Enter(a);
        Assert.Throws<JobLeaseLostException>(() => JobCommandLedger.RecordSent("1", Attempt("1", false), StaleDeadline + 1));
    }

    [Fact]
    public void Timeout_update_deadline_is_anchored_to_request_start()
    {
        var a = JobCommandLedger.Register("1", StaleDeadline, null);
        a.ExtendDeadline(Start, 60_000); // request started at Start; response may arrive later
        Assert.Equal(Start + 60_000, a.DeadlineMs);
    }

    [Theory]
    [InlineData(false, false)] // long update answered first, short one late
    [InlineData(true, false)]  // short update answered first, long one late
    [InlineData(false, true)]  // equal send timestamps
    [InlineData(true, true)]
    public void Overlapping_timeout_updates_keep_the_shortest_candidate(bool shortFirst, bool sameStart)
    {
        // The server may apply overlapping updates in any order: only the shortest is safe.
        var a = JobCommandLedger.Register("1", StaleDeadline, null);
        var longer = a.BeginUpdate(60_000);
        var shorter = a.BeginUpdate(5_000);
        longer.StartMs = Start + 1_000;
        shorter.StartMs = sameStart ? Start + 1_000 : Start + 2_000;
        var (first, second) = shortFirst ? (shorter, longer) : (longer, shorter);
        a.CompleteUpdate(first, applied: true);
        Assert.True(a.DeadlineMs <= shorter.StartMs + 5_000 || a.DeadlineMs <= StaleDeadline);
        a.CompleteUpdate(second, applied: true);
        Assert.Equal(shorter.StartMs + 5_000, a.DeadlineMs);
        using var _ = JobCommandLedger.Enter(a);
        Assert.Throws<JobLeaseLostException>(() => JobCommandLedger.RecordSent("1", Attempt("1", false), Start + 30_000));
    }

    [Fact]
    public void Sequential_timeout_updates_apply_in_order()
    {
        var a = JobCommandLedger.Register("1", StaleDeadline, null);
        a.ExtendDeadline(Start, 60_000);
        a.ExtendDeadline(Start + 1_000, 5_000);
        Assert.Equal(Start + 6_000, a.DeadlineMs);
        a.ExtendDeadline(Start + 2_000, 60_000);
        Assert.Equal(Start + 62_000, a.DeadlineMs);
    }

    [Fact]
    public void Failed_timeout_update_may_only_shorten_the_deadline()
    {
        var a = JobCommandLedger.Register("1", Start + 10_000, null);
        var longer = a.BeginUpdate(60_000);
        longer.StartMs = Start;
        a.CompleteUpdate(longer, applied: false);
        Assert.Equal(Start + 10_000, a.DeadlineMs);
        var shorter = a.BeginUpdate(1_000);
        shorter.StartMs = Start;
        a.CompleteUpdate(shorter, applied: false); // unknown outcome: may have been applied
        Assert.Equal(Start + 1_000, a.DeadlineMs);
    }

    [Theory]
    [InlineData("expired", false)]
    [InlineData("expired", true)]
    [InlineData("superseded", false)]
    [InlineData("superseded", true)]
    public void Timeout_update_whose_lease_lapsed_during_auth_is_detached(string cause, bool fenced)
    {
        var registry = JobCommandLedger.NewRegistry();
        var a = JobCommandLedger.Register("1", StaleDeadline, registry, Start);
        var update = a.BeginUpdate(600_000, fenced); // issued before expiry, waiting for a token
        var now = Start;
        if (cause == "expired")
            now = StaleDeadline;
        else
            JobCommandLedger.Register("1", FreshDeadline, registry, Start);
        JobCommandLedger.TimeoutUpdate.Ambient = update;
        try
        {
            if (fenced)
                JobCommandLedger.EnsureHeldAtTransport(now); // the server's lease token fences it
            else
                Assert.Throws<JobLeaseLostException>(() => JobCommandLedger.EnsureHeldAtTransport(now));
        }
        finally
        {
            JobCommandLedger.TimeoutUpdate.Ambient = null;
        }
        a.CompleteUpdate(update, applied: true);
        Assert.True(a.Lost);
        Assert.Equal(StaleDeadline, a.DeadlineMs);
    }

    [Fact]
    public async Task Timeout_update_deadline_is_anchored_at_transport_not_response()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(Start));
        var http = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var client = CamundaClient.Create(new CamundaOptions
        {
            Config = new Dictionary<string, string>
            {
                ["CAMUNDA_REST_ADDRESS"] = "http://localhost:8080/v2",
                ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
            },
            HttpMessageHandler = new AdvanceClock(clock, 3_000, http),
            TimeProvider = clock,
        });
        var ledger = JobCommandLedger.Register("1", Start + 600_000, client.LiveActivations, Start, "lease-a");
        await client.UpdateJobAsync(JobKey.AssumeExists("1"), new JobUpdateRequest
        {
            Changeset = new JobChangeset { Timeout = 60_000 },
            JobLeaseToken = JobLeaseToken.AssumeExists("lease-a"),
        });
        Assert.Equal(Start + 60_000, ledger.DeadlineMs); // not latency-extended
    }

    [Theory]
    [InlineData(false)] // supplied HttpMessageHandler (AuthHandler in the pipeline)
    [InlineData(true)]  // supplied HttpClient (no AuthHandler)
    public async Task Timeout_update_is_anchored_whatever_the_http_pipeline(bool suppliedClient)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(Start));
        var http = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NoContent));
        var config = new Dictionary<string, string>
        {
            ["CAMUNDA_REST_ADDRESS"] = "http://localhost:8080/v2",
            ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
        };
        using var httpClient = new HttpClient(http) { BaseAddress = new Uri("http://localhost:8080/v2/") };
        using var client = CamundaClient.Create(suppliedClient
            ? new CamundaOptions { Config = config, HttpClient = httpClient, TimeProvider = clock }
            : new CamundaOptions { Config = config, HttpMessageHandler = http, TimeProvider = clock });
        var ledger = JobCommandLedger.Register("1", Start + 10_000, client.LiveActivations, Start, "lease-a");
        await client.UpdateJobAsync(JobKey.AssumeExists("1"), new JobUpdateRequest
        {
            Changeset = new JobChangeset { Timeout = 60_000 },
            JobLeaseToken = JobLeaseToken.AssumeExists("lease-a"),
        });
        Assert.Equal(Start + 60_000, ledger.DeadlineMs);
    }

    [Theory]
    [InlineData(false)] // supplied HttpMessageHandler (AuthHandler in the pipeline)
    [InlineData(true)]  // supplied HttpClient (no AuthHandler)
    public async Task Lease_expiring_while_queued_for_the_transport_pool_is_never_sent(bool suppliedClient)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(Start));
        var sent = 0;
        var http = new StubHandler((_, _) =>
        {
            Interlocked.Increment(ref sent);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var config = new Dictionary<string, string>
        {
            ["CAMUNDA_REST_ADDRESS"] = "http://localhost:8080/v2",
            ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
            ["CAMUNDA_SDK_HTTP_MAX_IN_FLIGHT"] = "1",
            ["CAMUNDA_SDK_HTTP_MAX_WAIT_MS"] = "600000",
        };
        using var httpClient = new HttpClient(http) { BaseAddress = new Uri("http://localhost:8080/v2/") };
        using var client = CamundaClient.Create(suppliedClient
            ? new CamundaOptions { Config = config, HttpClient = httpClient, TimeProvider = clock }
            : new CamundaOptions { Config = config, HttpMessageHandler = http, TimeProvider = clock });
        var ledger = JobCommandLedger.Register("1", StaleDeadline, client.LiveActivations);
        var holder = await client.Pool.AcquireAsync(CancellationToken.None);
        Task update;
        using (JobCommandLedger.Enter(ledger))
        {
            // An unfenced completion: only the client-side lease check can stop it.
            JobCommandAttempt.Ambient = new JobCommandAttempt();
            try
            {
                update = client.CompleteJobAsync(JobKey.AssumeExists("1"), new JobCompletionRequest());
            }
            finally
            {
                JobCommandAttempt.Ambient = null;
            }
        }
        Assert.True(await WaitFor(() => !update.IsCompleted));
        await Task.Delay(50);
        // The lease expires while the command waits for a slot.
        clock.Advance(TimeSpan.FromMilliseconds(StaleDeadline - Start + 1));
        holder.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => update);
        Assert.Equal(0, Volatile.Read(ref sent));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Overlapping_failed_timeout_updates_never_extend_the_deadline(bool longerFirst)
    {
        var a = JobCommandLedger.Register("1", Start + 10_000, null);
        var u60 = a.BeginUpdate(60_000);
        var u90 = a.BeginUpdate(90_000);
        u60.StartMs = Start;
        u90.StartMs = Start;
        var (first, second) = longerFirst ? (u90, u60) : (u60, u90);
        a.CompleteUpdate(first, applied: false);
        a.CompleteUpdate(second, applied: false);
        Assert.Equal(Start + 10_000, a.DeadlineMs);
        using var _ = JobCommandLedger.Enter(a);
        Assert.Throws<JobLeaseLostException>(() => JobCommandLedger.RecordSent("1", Attempt("1", false), Start + 20_000));
    }

    [Fact]
    public void Heartbeat_from_a_previous_activation_does_not_move_the_current_lease()
    {
        var registry = JobCommandLedger.NewRegistry();
        var old = JobCommandLedger.Register("1", StaleDeadline, registry, Start, "lease-a");
        var current = JobCommandLedger.Register("1", StaleDeadline, registry, Start, "lease-b");
        // Out of context (no ambient ledger): resolved by job key and lease token.
        Assert.Null(JobCommandLedger.ForUpdate("1", "lease-a", registry));
        Assert.Same(current, JobCommandLedger.ForUpdate("1", "lease-b", registry));
        // In the old activation's own context, a heartbeat for the new lease is out of context too.
        using (JobCommandLedger.Enter(old))
            Assert.Null(JobCommandLedger.ForUpdate("1", "lease-b", null));
        // An update for a superseded activation never restores it.
        old.ExtendDeadline(Start, 600_000);
        Assert.True(old.Lost);
        Assert.Equal(StaleDeadline, current.DeadlineMs);
    }

    [Fact]
    public async Task Out_of_context_heartbeat_extends_the_lease_so_a_valid_completion_is_sent()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(Start));
        var http = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var client = CamundaClient.Create(new CamundaOptions
        {
            Config = new Dictionary<string, string>
            {
                ["CAMUNDA_REST_ADDRESS"] = "http://localhost:8080/v2",
                ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
            },
            HttpMessageHandler = http,
            TimeProvider = clock,
        });
        var ledger = JobCommandLedger.Register("1", StaleDeadline, client.LiveActivations, Start, "lease-a");
        // Heartbeat sent from a task outside the handler's async context.
        await Task.Run(() => client.UpdateJobAsync(JobKey.AssumeExists("1"), new JobUpdateRequest
        {
            Changeset = new JobChangeset { Timeout = 60_000 },
            JobLeaseToken = JobLeaseToken.AssumeExists("lease-a"),
        }));
        Assert.Equal(Start + 60_000, ledger.DeadlineMs);
        // A heartbeat carrying another activation's token is ignored.
        await Task.Run(() => client.UpdateJobAsync(JobKey.AssumeExists("1"), new JobUpdateRequest
        {
            Changeset = new JobChangeset { Timeout = 1 },
            JobLeaseToken = JobLeaseToken.AssumeExists("lease-z"),
        }));
        Assert.Equal(Start + 60_000, ledger.DeadlineMs);
    }

    [Fact]
    public void Unfenced_command_is_refused_at_transport_when_lease_lapsed_during_auth()
    {
        var a = JobCommandLedger.Register("1", StaleDeadline, null);
        var attempt = Attempt("1", false);
        using var _ = JobCommandLedger.Enter(a);
        JobCommandAttempt.Ambient = attempt;
        try
        {
            JobCommandLedger.RecordSent("1", attempt, Start); // admitted before expiry
            Assert.Throws<JobLeaseLostException>(() => JobCommandLedger.EnsureHeldAtTransport(StaleDeadline));
            attempt.Fenced = true; // the server's lease token fences it
            JobCommandLedger.EnsureHeldAtTransport(StaleDeadline);
        }
        finally
        {
            JobCommandAttempt.Ambient = null;
        }
    }

    private sealed class LogCapture : Microsoft.Extensions.Logging.ILoggerFactory
    {
        private readonly ConcurrentQueue<(Microsoft.Extensions.Logging.LogLevel Level, Exception? Exception, string Message)> _entries = new();

        public IReadOnlyList<(Microsoft.Extensions.Logging.LogLevel Level, Exception? Exception, string Message)> Entries => _entries.ToList();

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Logger(_entries);

        public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider) { }

        public void Dispose() { }

        private sealed class Logger(ConcurrentQueue<(Microsoft.Extensions.Logging.LogLevel, Exception?, string)> sink) : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
                TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => sink.Enqueue((logLevel, exception, formatter(state, exception)));
        }
    }
}
