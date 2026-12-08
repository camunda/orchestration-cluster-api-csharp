using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Camunda.Orchestration.Sdk.Contract;
using Microsoft.Extensions.Logging;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// The job-command retry rule with lease-token fencing and the unfenced switch
/// (https://github.com/camunda/orchestration-cluster-api-csharp/issues/584).
///
/// <para>Class-of-defect scope: the fencing rows are checked for every job command, and the
/// switch for both unfenced commands (fail and throwError).</para>
/// </summary>
public class JobCommandLeaseRetryTests
{
    private const string Lease = "lease-abc";

    private static Dictionary<string, string> Config(Action<Dictionary<string, string>>? extra = null)
    {
        var c = new Dictionary<string, string>
        {
            ["CAMUNDA_REST_ADDRESS"] = "https://mock.local",
            ["CAMUNDA_AUTH_STRATEGY"] = "NONE",
            ["CAMUNDA_SDK_HTTP_RETRY_MAX_ATTEMPTS"] = "3",
            ["CAMUNDA_SDK_HTTP_RETRY_BASE_DELAY_MS"] = "1",
            ["CAMUNDA_SDK_HTTP_RETRY_MAX_DELAY_MS"] = "2",
        };
        extra?.Invoke(c);
        return c;
    }

    private static Task Invoke(CamundaClient client, string command, bool leased) => command switch
    {
        "completion" => client.CompleteJobAsync(JobKey.AssumeExists("1"), new JobCompletionRequest
        { JobLeaseToken = leased ? JobLeaseToken.AssumeExists(Lease) : null }),
        "failure" => client.FailJobAsync(JobKey.AssumeExists("1"), new JobFailRequest
        { Retries = 1, JobLeaseToken = leased ? JobLeaseToken.AssumeExists(Lease) : null }),
        "error" => client.ThrowJobErrorAsync(JobKey.AssumeExists("1"), new JobErrorRequest
        { ErrorCode = "E", JobLeaseToken = leased ? JobLeaseToken.AssumeExists(Lease) : null }),
        _ => throw new ArgumentOutOfRangeException(nameof(command)),
    };

    private static readonly string[] Commands = ["completion", "failure", "error"];
    private static readonly JsonSerializerOptions JobJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters =
        {
            new TolerantEnumConverterFactory(),
            new CamundaKeyJsonConverterFactory(),
            new CamundaLongKeyJsonConverterFactory(),
        },
    };

    public static IEnumerable<object[]> AllCommands() => Commands.Select(c => new object[] { c });

    public static IEnumerable<object[]> UnfencedFailAndError() =>
        Commands.Where(c => c != "completion").Select(c => new object[] { c });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Complete_with_unknown_outcome_is_retried_with_and_without_token(bool leased)
    {
        var handler = new StubHandler(_ => Status(504));
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });

        await Assert.ThrowsAnyAsync<Exception>(() => Invoke(client, "completion", leased));

        Assert.Equal(3, handler.Count("/v2/jobs/1/completion"));
    }

    [Theory]
    [MemberData(nameof(AllCommands))]
    public async Task Retry_never_adopts_an_activation_registered_after_a_first_send_that_targeted_none(string command)
    {
        // The first send resolves no activation. A new activation of the same job registered
        // before the retry must not become the confirmation target, or the retry's success
        // would confirm a command that activation never sent.
        JobCommandLedger? late = null;
        CamundaClient? client = null;
        var calls = 0;
        var handler = new StubHandler(_ =>
        {
            if (++calls == 1)
            {
                late = JobCommandLedger.Register("1", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 600_000,
                    client!.LiveActivations, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                // 429 is retryable for every command even without a lease; a 504 is an
                // unknown outcome that unleased failure/error never retry.
                return Status(429);
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        using var c = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });
        client = c;

        await Invoke(c, command, leased: false);

        Assert.Equal(2, calls);
        Assert.NotNull(late);
        Assert.False(late!.CommandConfirmed);
    }

    [Theory]
    [MemberData(nameof(AllCommands))]
    public async Task Job_commands_never_feed_or_wait_on_the_backpressure_gate(string command)
    {
        // Contract kernel: job commands free capacity, so they bypass the HTTP gate. A 429
        // on one must not shrink the gate, and a closed gate must not hold one back.
        var handler = new StubHandler(_ => Status(429));
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });

        await Assert.ThrowsAnyAsync<Exception>(() => Invoke(client, command, leased: true));

        Assert.Equal(3, handler.Count($"/v2/jobs/1/{command}"));
        var state = client.GetBackpressureState();
        Assert.Equal(0, state.Consecutive);
        Assert.Null(state.PermitsMax);
    }

    [Theory]
    [MemberData(nameof(AllCommands))]
    public async Task Leased_command_with_unknown_outcome_is_retried(string command)
    {
        var handler = new StubHandler(_ => Status(504));
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });

        await Assert.ThrowsAnyAsync<Exception>(() => Invoke(client, command, leased: true));

        Assert.Equal(3, handler.Count($"/v2/jobs/1/{command}"));
    }

    [Theory]
    [MemberData(nameof(AllCommands))]
    public async Task Not_found_on_a_retry_counts_as_done(string command)
    {
        // 504 then 404: the first attempt landed, or the job is gone. Leased, so every command retries.
        var calls = 0;
        var handler = new StubHandler(_ => Interlocked.Increment(ref calls) == 1 ? Status(504) : Status(404));
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });

        await Invoke(client, command, leased: true);

        Assert.Equal(2, handler.Count($"/v2/jobs/1/{command}"));
    }

    [Fact]
    public async Task Not_found_on_a_retry_of_an_unfenced_complete_counts_as_done()
    {
        var calls = 0;
        var handler = new StubHandler(_ => Interlocked.Increment(ref calls) == 1 ? Status(504) : Status(404));
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });

        await Invoke(client, "completion", leased: false);

        Assert.Equal(2, handler.Count("/v2/jobs/1/completion"));
    }

    [Theory]
    [MemberData(nameof(AllCommands))]
    public async Task Conflict_on_a_retry_of_a_leased_command_counts_as_done(string command)
    {
        var calls = 0;
        var handler = new StubHandler(_ => Interlocked.Increment(ref calls) == 1 ? Status(504) : Status(409));
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });

        await Invoke(client, command, leased: true);

        Assert.Equal(2, handler.Count($"/v2/jobs/1/{command}"));
    }

    [Fact]
    public async Task Not_found_on_a_first_attempt_is_still_an_error()
    {
        var handler = new StubHandler(_ => Status(404));
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });

        await Assert.ThrowsAnyAsync<Exception>(() => Invoke(client, "completion", leased: true));

        Assert.Equal(1, handler.Count("/v2/jobs/1/completion"));
    }

    [Theory]
    [MemberData(nameof(UnfencedFailAndError))]
    public async Task Unfenced_command_with_unknown_outcome_is_not_retried_when_off(string command)
    {
        var handler = new StubHandler(_ => Status(504));
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });

        await Assert.ThrowsAnyAsync<Exception>(() => Invoke(client, command, leased: false));

        Assert.Equal(1, handler.Count($"/v2/jobs/1/{command}"));
    }

    [Theory]
    [MemberData(nameof(UnfencedFailAndError))]
    public async Task Unfenced_command_by_key_is_not_retried_within_lease_without_a_deadline(string command)
    {
        // Called by key, the client does not know the job's deadline: within-lease cannot apply.
        var handler = new StubHandler(_ => Status(504));
        using var client = new CamundaClient(new CamundaOptions
        {
            Config = Config(c => c["CAMUNDA_JOB_COMMAND_RETRY_UNFENCED"] = "within-lease"),
            HttpMessageHandler = handler,
        });

        await Assert.ThrowsAnyAsync<Exception>(() => Invoke(client, command, leased: false));

        Assert.Equal(1, handler.Count($"/v2/jobs/1/{command}"));
    }

    [Theory]
    [MemberData(nameof(UnfencedFailAndError))]
    public async Task Worker_retries_unfenced_command_within_lease(string command)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds();
        var handler = new StubHandler(p => p.EndsWith($"/{command}", StringComparison.Ordinal) ? Status(504) : NoContent(), deadline);
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });

        await using var worker = CreateWorker(client, command,
            new JobCommandRetryOptions { UnfencedFailAndError = UnfencedJobCommandRetry.WithinLease });

        await WaitUntilAsync(() => handler.Count($"/v2/jobs/222/{command}") == 3 && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(3, handler.Count($"/v2/jobs/222/{command}"));
    }

    [Theory]
    [MemberData(nameof(UnfencedFailAndError))]
    public async Task Worker_stops_unfenced_retries_at_deadline_minus_margin(string command)
    {
        // The deadline is 10 minutes out, but the margin is larger: deadline - margin has passed.
        var deadline = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds();
        var handler = new StubHandler(p => p.EndsWith($"/{command}", StringComparison.Ordinal) ? Status(504) : NoContent(), deadline);
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });

        await using var worker = CreateWorker(client, command, new JobCommandRetryOptions
        {
            UnfencedFailAndError = UnfencedJobCommandRetry.WithinLease,
            LeaseMarginMs = 11 * 60 * 1000,
        });

        await WaitUntilAsync(() => handler.Count($"/v2/jobs/222/{command}") == 1 && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(1, handler.Count($"/v2/jobs/222/{command}"));
    }

    [Theory]
    [MemberData(nameof(UnfencedFailAndError))]
    public async Task Worker_keeps_cutoff_after_unknown_then_not_applied(string command)
    {
        // 504 (unknown) inside the lease, then the clock passes deadline - margin and the retry
        // gets 503/429 (not applied): the earlier unknown outcome still binds the cutoff, so no
        // third attempt is sent.
        foreach (var second in new[] { 503, 429 })
        {
            var clock = new ShiftableClock();
            var deadline = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds();
            var n = 0;
            var handler = new StubHandler(p =>
            {
                if (!p.EndsWith($"/{command}", StringComparison.Ordinal))
                    return NoContent();
                switch (Interlocked.Increment(ref n))
                {
                    case 1:
                        return Status(504);
                    case 2:
                        clock.Shift(TimeSpan.FromMinutes(6));
                        return Status(second);
                    default:
                        return NoContent();
                }
            }, deadline);
            using var client = new CamundaClient(new CamundaOptions
            {
                Config = Config(),
                HttpMessageHandler = handler,
                TimeProvider = clock,
            });
            await using var worker = CreateWorker(client, command, new JobCommandRetryOptions
            {
                UnfencedFailAndError = UnfencedJobCommandRetry.WithinLease,
                LeaseMarginMs = 5 * 60 * 1000,
            });
            await WaitUntilAsync(() => handler.Count($"/v2/jobs/222/{command}") >= 2 && worker.ActiveJobs == 0);
            await worker.StopAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(2, handler.Count($"/v2/jobs/222/{command}"));
        }
    }

    // ── an unfenced retry is not sent at or after deadline - margin, checked right before the send ──

    public static IEnumerable<object[]> UnfencedNotAppliedRetries()
    {
        foreach (var command in new[] { "failure", "error" })
        {
            foreach (var first in new[] { 503, 429 })
            {
                foreach (var mode in new[] { UnfencedJobCommandRetry.Off, UnfencedJobCommandRetry.WithinLease })
                    yield return new object[] { command, first, mode };
            }
        }
    }

    [Theory]
    [MemberData(nameof(UnfencedNotAppliedRetries))]
    public async Task Unfenced_retry_is_not_sent_once_the_cutoff_passed(string command, int first, UnfencedJobCommandRetry mode)
    {
        // The first attempt is not applied (429/503) and, while it is in flight, the cutoff
        // (deadline - 5 min) passes. After the deadline another worker may hold the job, so the
        // retry must be dropped unsent and the first attempt's error reported.
        var clock = new ShiftableClock();
        var deadline = clock.GetUtcNow().AddMinutes(10).ToUnixTimeMilliseconds();
        var handler = new StubHandler(_ =>
        {
            clock.Shift(TimeSpan.FromMinutes(6));
            return Status(first);
        });
        using var client = new CamundaClient(new CamundaOptions
        {
            Config = Config(c => c["CAMUNDA_SDK_HTTP_RETRY_BASE_DELAY_MS"] = "1"),
            HttpMessageHandler = handler,
            TimeProvider = clock,
        });
        var raw = JsonSerializer.Deserialize<ActivatedJobResult>(JobJson(deadline, null), JobJsonOptions)!;
        var job = new ActivatedJob(raw, clock) { CommandRetrySettings = new JobCommandRetrySettings(mode, 5 * 60 * 1000) };

        var ex = await Assert.ThrowsAsync<HttpSdkException>(() => command == "failure"
            ? client.FailJobAsync(job, new JobFailRequest { Retries = 1 })
            : client.ThrowJobErrorAsync(job, new JobErrorRequest { ErrorCode = "E" }));

        Assert.Equal(first, ex.Status);
        Assert.Equal(1, handler.Count($"/v2/jobs/222/{command}"));
        Assert.True(JobCommandFailure.Targets(ex, client.InstanceId, "222"));
    }

    [Theory]
    [MemberData(nameof(UnfencedNotAppliedRetries))]
    public async Task Handler_command_by_key_is_bound_by_the_worker_cutoff(string command, int first, UnfencedJobCommandRetry mode)
    {
        // A handler sending failJob/throwError by job key has no JobCommandScope; the worker's
        // retry settings must still reach the retry, so it is dropped once the cutoff passed.
        var clock = new ShiftableClock();
        var deadline = clock.GetUtcNow().AddMinutes(10).ToUnixTimeMilliseconds();
        Exception? error = null;
        var handler = new StubHandler(p =>
        {
            if (p.EndsWith($"/{command}", StringComparison.Ordinal))
                clock.Shift(TimeSpan.FromMinutes(6));
            return p.EndsWith($"/{command}", StringComparison.Ordinal) ? Status(first) : Status(204);
        }, deadline);
        using var client = new CamundaClient(new CamundaOptions
        {
            Config = Config(),
            HttpMessageHandler = handler,
            TimeProvider = clock,
        });
        var done = 0;

        await using var worker = client.CreateJobWorker(
            new JobWorkerConfig
            {
                JobType = "t",
                JobTimeoutMs = 600_000,
                MaxConcurrentJobs = 1,
                AutoStart = false,
                JobCommandRetry = new JobCommandRetryOptions { UnfencedFailAndError = mode, LeaseMarginMs = 5 * 60 * 1000 },
            },
            async (job, ct) =>
            {
                try
                {
                    await (command == "failure"
                        ? client.FailJobAsync(job.JobKey, new JobFailRequest { Retries = 1 }, ct: ct)
                        : client.ThrowJobErrorAsync(job.JobKey, new JobErrorRequest { ErrorCode = "E" }, ct: ct));
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                finally
                {
                    Interlocked.Increment(ref done);
                }
                return null;
            });
        worker.Start();

        await WaitUntilAsync(() => Volatile.Read(ref done) >= 1 && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(1, handler.Count($"/v2/jobs/222/{command}"));
        Assert.Equal(first, Assert.IsType<HttpSdkException>(error).Status);
    }

    [Fact]
    public async Task Auth_handler_checks_the_send_cutoff_after_authentication()
    {
        var config = ConfigurationHydrator.Hydrate(env: new Dictionary<string, string?>
        {
            ["CAMUNDA_REST_ADDRESS"] = "https://mock.local",
            ["CAMUNDA_AUTH_STRATEGY"] = "BASIC",
            ["CAMUNDA_BASIC_AUTH_USERNAME"] = "u",
            ["CAMUNDA_BASIC_AUTH_PASSWORD"] = "p",
        });
        var inner = new StubHandler(_ => Status(204));
        using var auth = new AuthHandler(config, inner, null, TimeProvider.System, new SeededRandomSource(1));
        using var invoker = new HttpMessageInvoker(auth);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://mock.local/v2/jobs/1/failure");
        var previous = JobCommandAttempt.Ambient;
        JobCommandAttempt.Ambient = new JobCommandAttempt { JobKey = "1", SendCutoffMs = 0 };
        try
        {
            await Assert.ThrowsAsync<JobCommandCutoffException>(() => invoker.SendAsync(request, CancellationToken.None));
        }
        finally
        {
            JobCommandAttempt.Ambient = previous;
        }

        Assert.True(request.Headers.Contains("Authorization"));
        Assert.Equal(0, inner.Count("/v2/jobs/1/failure"));
    }

    [Fact]
    public async Task Auth_handler_recomputes_the_send_cutoff_after_authentication()
    {
        var config = ConfigurationHydrator.Hydrate(env: new Dictionary<string, string?>
        {
            ["CAMUNDA_REST_ADDRESS"] = "https://mock.local",
            ["CAMUNDA_AUTH_STRATEGY"] = "BASIC",
            ["CAMUNDA_BASIC_AUTH_USERNAME"] = "u",
            ["CAMUNDA_BASIC_AUTH_PASSWORD"] = "p",
        });
        var inner = new StubHandler(_ => Status(204));
        using var auth = new AuthHandler(config, inner, null, TimeProvider.System, new SeededRandomSource(1));
        using var invoker = new HttpMessageInvoker(auth);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://mock.local/v2/jobs/1/failure");
        long? cutoff = long.MaxValue;
        var attempt = new JobCommandAttempt { JobKey = "1", SendCutoffProvider = () => cutoff };
        // The pre-send check passes against the original deadline...
        attempt.EnsureBeforeCutoff(TimeProvider.System.GetUtcNow().ToUnixTimeMilliseconds());
        // ...then the deadline shortens while the retry is pending: the post-auth check must see it.
        cutoff = 0;
        var previous = JobCommandAttempt.Ambient;
        JobCommandAttempt.Ambient = attempt;
        try
        {
            await Assert.ThrowsAsync<JobCommandCutoffException>(() => invoker.SendAsync(request, CancellationToken.None));
        }
        finally
        {
            JobCommandAttempt.Ambient = previous;
        }

        Assert.Equal(0, inner.Count("/v2/jobs/1/failure"));
    }

    // ── the command ledger and failure tags are keyed by client instance ──

    [Theory]
    [MemberData(nameof(AllCommands))]
    public async Task Command_for_the_same_job_key_on_another_client_does_not_suppress_the_failure_path(string command)
    {
        // Worker on cluster A; the handler sends a command for key 222 on cluster B, which is
        // another job. Its failure escapes the handler: job 222 on A must still be failed.
        var deadline = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds();
        var handlerA = new StubHandler(_ => Status(204), deadline);
        var handlerB = new StubHandler(_ => Status(400), deadline);
        using var clientA = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handlerA });
        using var clientB = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handlerB });

        await using var worker = clientA.CreateJobWorker(
            new JobWorkerConfig { JobType = "t", JobTimeoutMs = 30_000, MaxConcurrentJobs = 1, AutoStart = false },
            async (job, ct) =>
            {
                await (command switch
                {
                    "completion" => clientB.CompleteJobAsync(job.JobKey, ct: ct),
                    "failure" => clientB.FailJobAsync(job.JobKey, new JobFailRequest { Retries = 1 }, ct: ct),
                    _ => clientB.ThrowJobErrorAsync(job.JobKey, new JobErrorRequest { ErrorCode = "E" }, ct: ct),
                });
                return null;
            });
        worker.Start();

        await WaitUntilAsync(() => handlerA.Count("/v2/jobs/222/failure") >= 1);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        Assert.True(handlerB.Count($"/v2/jobs/222/{command}") >= 1);
        Assert.Equal(0, handlerA.Count("/v2/jobs/222/completion"));
    }

    [Fact]
    public void Ledger_is_not_settled_by_a_command_sent_through_another_client()
    {
        var registryA = JobCommandLedger.NewRegistry();
        var registryB = JobCommandLedger.NewRegistry();
        var ledger = JobCommandLedger.Register("222", null, registryA);
        using (JobCommandLedger.Enter(ledger, registryA))
        {
            JobCommandLedger.RecordSent("222", new object(), 0, null, registryB);
            Assert.False(ledger.CommandSent);
            Assert.Null(JobCommandLedger.AmbientFor("222", registryB));
            JobCommandLedger.RecordSent("222", new object(), 0, null, registryA);
            Assert.True(ledger.CommandSent);
        }
    }

    [Fact]
    public void Failure_tag_is_keyed_by_client_and_job()
    {
        var ex = new InvalidOperationException("x");
        JobCommandFailure.Mark(ex, "client-a", "222");

        Assert.True(JobCommandFailure.Targets(ex, "client-a", "222"));
        Assert.False(JobCommandFailure.Targets(ex, "client-b", "222"));
        Assert.False(JobCommandFailure.Targets(ex, "client-a", "223"));
    }

    // ── a pre-transport failure (auth, DNS, cancellation) is attributed to the job command ──

    public static IEnumerable<object[]> PreTransportFailures()
    {
        foreach (var command in Commands)
        {
            foreach (var kind in new[] { "dns", "auth", "cancelled" })
                yield return new object[] { command, kind };
        }
    }

    private static HttpResponseMessage PreTransportFailure(string kind, CancellationToken ct) => kind switch
    {
        "dns" => throw new HttpRequestException(HttpRequestError.NameResolutionError, "no such host"),
        "auth" => throw new InvalidOperationException("token endpoint unreachable"),
        _ => throw new OperationCanceledException(ct),
    };

    [Theory]
    [MemberData(nameof(PreTransportFailures))]
    public async Task Pre_transport_failure_is_attributed_to_the_job_command(string command, string kind)
    {
        using var cts = new CancellationTokenSource();
        var handler = new StubHandler(_ => PreTransportFailure(kind, cts.Token));
        using var client = new CamundaClient(new CamundaOptions
        {
            Config = Config(c => c["CAMUNDA_SDK_HTTP_RETRY_MAX_ATTEMPTS"] = "1"),
            HttpMessageHandler = handler,
        });
        if (kind == "cancelled")
            cts.Cancel();

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => command switch
        {
            "completion" => client.CompleteJobAsync(JobKey.AssumeExists("1"), ct: cts.Token),
            "failure" => client.FailJobAsync(JobKey.AssumeExists("1"), new JobFailRequest { Retries = 1 }, ct: cts.Token),
            _ => client.ThrowJobErrorAsync(JobKey.AssumeExists("1"), new JobErrorRequest { ErrorCode = "E" }, ct: cts.Token),
        });

        Assert.True(JobCommandFailure.Targets(ex, client.InstanceId, "1"));
    }

    [Theory]
    [MemberData(nameof(PreTransportFailures))]
    public async Task Pre_transport_failure_of_a_handler_command_never_triggers_failJob(string command, string kind)
    {
        using var cts = new CancellationTokenSource();
        var deadline = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds();
        var handler = new StubHandler(p => p.EndsWith($"/{command}", StringComparison.Ordinal)
            ? PreTransportFailure(kind, cts.Token)
            : Status(204), deadline);
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });
        var done = 0;

        await using var worker = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "t", JobTimeoutMs = 30_000, MaxConcurrentJobs = 1, AutoStart = false },
            async (job, _) =>
            {
                try
                {
                    if (kind == "cancelled")
                        cts.Cancel();
                    await (command switch
                    {
                        "completion" => client.CompleteJobAsync(job.JobKey, ct: cts.Token),
                        "failure" => client.FailJobAsync(job.JobKey, new JobFailRequest { Retries = 1 }, ct: cts.Token),
                        _ => client.ThrowJobErrorAsync(job.JobKey, new JobErrorRequest { ErrorCode = "E" }, ct: cts.Token),
                    });
                    return null;
                }
                finally
                {
                    Interlocked.Increment(ref done);
                }
            });
        worker.Start();

        await WaitUntilAsync(() => Volatile.Read(ref done) >= 1 && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        foreach (var other in Commands.Where(c => c != command))
            Assert.Equal(0, handler.Count($"/v2/jobs/222/{other}"));
    }

    private sealed class ShiftableClock : TimeProvider
    {
        private long _offsetTicks;
        public void Shift(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddTicks(Interlocked.Read(ref _offsetTicks));
    }

    private static RetryAction Step(Exception ex, string cmd, bool fenced, bool earlierUnknown, bool withinCutoff) =>
        Kernel.Step(CallClass.Job, 1, HttpRetryExecutor.JobStatus(ex), HttpRetryExecutor.RequestSent(ex),
            3, 100, 1000, JobCommandRetryPolicy.KernelCommand(cmd), fenced, earlierUnknown, withinCutoff).Action;

    [Fact]
    public void Not_applied_after_unknown_stays_bound_by_cutoff()
    {
        var settings = new JobCommandRetrySettings(UnfencedJobCommandRetry.WithinLease, 2000);
        using var _ = JobCommandScope.Enter(10_000, settings);
        var scope = JobCommandScope.Ambient;
        foreach (var notApplied in new[] { new HttpSdkException("x", 503), new HttpSdkException("x", 429) })
        {
            foreach (var cmd in new[] { "failJob", "throwJobError" })
            {
                Assert.Equal(RetryAction.Retry, Step(notApplied, cmd, false, false, JobCommandRetryPolicy.WithinCutoff(scope, 20_000, 0)));
                Assert.Equal(RetryAction.GiveUp, Step(notApplied, cmd, false, true, JobCommandRetryPolicy.WithinCutoff(scope, 20_000, 0)));
                Assert.Equal(RetryAction.Retry, Step(notApplied, cmd, false, true, JobCommandRetryPolicy.WithinCutoff(scope, 7_000, 0)));
            }
        }
    }

    [Fact]
    public void Cutoff_follows_the_current_ledger_deadline_after_a_timeout_change()
    {
        // The scope carries the activation deadline; a successful timeout update moves only the
        // ledger's deadline. Both cutoffs (retry planning and send time) must use the ledger's.
        var registry = JobCommandLedger.NewRegistry();
        var settings = new JobCommandRetrySettings(UnfencedJobCommandRetry.WithinLease, 2000);
        using var _ = JobCommandScope.Enter(10_000, settings);
        var scope = JobCommandScope.Ambient;
        using var entered = JobCommandLedger.Enter("7", 10_000, registry, out var ledger);

        ledger.ExtendDeadline(5_000, 20_000); // extended: deadline 25_000
        var extended = JobCommandRetryPolicy.CurrentDeadline("7", registry);
        Assert.Equal(25_000, extended);
        Assert.True(JobCommandRetryPolicy.WithinCutoff(scope, 20_000, 0, extended));
        Assert.False(JobCommandRetryPolicy.WithinCutoff(scope, 20_000, 0));
        foreach (var cmd in new[] { "failJob", "throwJobError" })
            Assert.Equal(23_000, JobCommandRetryPolicy.SendCutoff(cmd, false, scope, extended));

        ledger.ExtendDeadline(6_000, 1_000); // shortened: deadline 7_000
        var shortened = JobCommandRetryPolicy.CurrentDeadline("7", registry);
        Assert.Equal(7_000, shortened);
        Assert.False(JobCommandRetryPolicy.WithinCutoff(scope, 5_500, 0, shortened));
        Assert.Equal(5_000, JobCommandRetryPolicy.SendCutoff("failJob", false, scope, shortened));

        // Another client's registry or another job key: no ledger, the scope's deadline applies.
        Assert.Null(JobCommandRetryPolicy.CurrentDeadline("7", JobCommandLedger.NewRegistry()));
        Assert.Null(JobCommandRetryPolicy.CurrentDeadline("8", registry));
    }

    [Fact]
    public void Within_lease_cutoff_is_deadline_minus_margin()
    {
        var settings = new JobCommandRetrySettings(UnfencedJobCommandRetry.WithinLease, 2000);
        using var _ = JobCommandScope.Enter(10_000, settings);
        var scope = JobCommandScope.Ambient;
        var unknown = new HttpSdkException("x", 504);

        // Next attempt starts at now + delay; it must start strictly before 10_000 - 2_000.
        Assert.True(JobCommandRetryPolicy.WithinCutoff(scope, 7_000, 999));
        Assert.False(JobCommandRetryPolicy.WithinCutoff(scope, 7_000, 1000));
        Assert.False(JobCommandRetryPolicy.WithinCutoff(scope, 8_500, 0));
        Assert.Equal(RetryAction.Retry, Step(unknown, "failJob", false, false, true));
        Assert.Equal(RetryAction.GiveUp, Step(unknown, "throwJobError", false, false, false));
        // Fenced commands and completeJob are not bound by the cutoff.
        Assert.Equal(RetryAction.Retry, Step(unknown, "failJob", true, false, false));
        Assert.Equal(RetryAction.Retry, Step(unknown, "completeJob", false, false, false));
        // Off (the default) never retries an unfenced unknown outcome.
        using var off = JobCommandScope.Enter(10_000, new JobCommandRetrySettings(UnfencedJobCommandRetry.Off, 2000));
        Assert.False(JobCommandRetryPolicy.WithinCutoff(JobCommandScope.Ambient, 0, 0));
    }

    [Theory]
    [MemberData(nameof(AllCommands))]
    public async Task Worker_sends_lease_token_on_every_command(string command)
    {
        var bodies = new ConcurrentQueue<string>();
        var handler = new StubHandler(_ => NoContent(), leaseToken: Lease, inspect: (p, body) =>
        {
            if (p.EndsWith($"/{command}", StringComparison.Ordinal))
                bodies.Enqueue(body);
        });
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });

        await using var worker = CreateWorker(client, command, null, withLease: true);

        await WaitUntilAsync(() => handler.Count($"/v2/jobs/222/{command}") == 1 && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        using var doc = JsonDocument.Parse(Assert.Single(bodies));
        Assert.Equal(Lease, doc.RootElement.GetProperty("jobLeaseToken").GetString());
    }

    [Theory]
    [MemberData(nameof(AllCommands))]
    public async Task Client_command_with_job_object_sends_lease_token(string command)
    {
        var bodies = new ConcurrentQueue<string>();
        var handler = new StubHandler(_ => NoContent(), inspect: (_, body) => bodies.Enqueue(body));
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });
        var job = LeasedJob();

        await (command switch
        {
            "completion" => client.CompleteJobAsync(job),
            "failure" => client.FailJobAsync(job, new JobFailRequest { Retries = 1 }),
            _ => client.ThrowJobErrorAsync(job, new JobErrorRequest { ErrorCode = "E" }),
        });

        using var doc = JsonDocument.Parse(Assert.Single(bodies));
        Assert.Equal(Lease, doc.RootElement.GetProperty("jobLeaseToken").GetString());
    }

    [Theory]
    [InlineData(429)]
    [InlineData(504)]
    public async Task Retries_exhausted_give_no_failJob_and_one_warning(int status)
    {
        var handler = new StubHandler(p => p.EndsWith("/completion", StringComparison.Ordinal) ? Status(status) : NoContent());
        var logs = new LogCapture();
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler, LoggerFactory = logs });

        await using var worker = CreateWorker(client, "completion", null);

        await WaitUntilAsync(() => handler.Count("/v2/jobs/222/completion") == 3 && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(0, handler.Count("/v2/jobs/222/failure"));
        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("job 222: completeJob outcome unknown after 3 attempts; the job will time out and be re-activated", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Handler_error_still_fails_the_job()
    {
        var handler = new StubHandler(_ => NoContent());
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });

        await using var worker = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "t", JobTimeoutMs = 30_000, MaxConcurrentJobs = 1, AutoStart = false },
            (_, _) => throw new InvalidOperationException("boom"));
        worker.Start();

        await WaitUntilAsync(() => handler.Count("/v2/jobs/222/failure") == 1 && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(0, handler.Count("/v2/jobs/222/completion"));
    }

    [Fact]
    public async Task Handler_awaiting_a_failed_command_for_another_job_takes_the_handler_failure_path()
    {
        // The handler for job 222 completes job 999, which is rejected permanently. That error
        // escapes the handler, so job 222 takes the normal handler-failure path (failJob).
        var handler = new StubHandler(p => p.Contains("/999/", StringComparison.Ordinal) ? Status(400) : NoContent());
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });

        await using var worker = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "t", JobTimeoutMs = 30_000, MaxConcurrentJobs = 1, AutoStart = false },
            async (_, ct) =>
            {
                await client.CompleteJobAsync(JobKey.AssumeExists("999"), ct: ct);
                return null;
            });
        worker.Start();

        await WaitUntilAsync(() => handler.Count("/v2/jobs/222/failure") == 1 && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(0, handler.Count("/v2/jobs/999/failure"));
        Assert.Equal(0, handler.Count("/v2/jobs/222/completion"));
    }

    public static IEnumerable<object[]> OwnJobCommandFailures()
    {
        foreach (var command in Commands)
        {
            foreach (var status in new[] { 400, 404, 409, 504 })
                yield return new object[] { command, status };
        }
    }

    [Theory]
    [MemberData(nameof(OwnJobCommandFailures))]
    public async Task Handler_awaiting_a_failed_command_for_its_own_job_does_not_fail_the_job(string command, int status)
    {
        // A job-command error is never turned into failJob (#584), also when the handler sends it.
        var handler = new StubHandler(p => p.EndsWith($"/{command}", StringComparison.Ordinal) ? Status(status) : NoContent());
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });
        var calls = 0;

        await using var worker = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "t", JobTimeoutMs = 30_000, MaxConcurrentJobs = 1, AutoStart = false },
            async (job, ct) =>
            {
                Interlocked.Increment(ref calls);
                await (command switch
                {
                    "completion" => client.CompleteJobAsync(job.JobKey, ct: ct),
                    "failure" => client.FailJobAsync(job.JobKey, new JobFailRequest { Retries = 1 }, ct: ct),
                    _ => client.ThrowJobErrorAsync(job.JobKey, new JobErrorRequest { ErrorCode = "E" }, ct: ct),
                });
                return null;
            });
        worker.Start();

        await WaitUntilAsync(() => Volatile.Read(ref calls) == 1 && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        if (command != "failure")
            Assert.Equal(0, handler.Count("/v2/jobs/222/failure"));
        else
            Assert.True(handler.Count("/v2/jobs/222/failure") >= 1);
        // Only the handler's own command(s) were sent; no follow-up command of another kind.
        foreach (var other in Commands.Where(c => c != command))
            Assert.Equal(0, handler.Count($"/v2/jobs/222/{other}"));
        Assert.Equal(status == 504 && command == "completion" ? 3 : 1, handler.Count($"/v2/jobs/222/{command}"));
    }

    public static IEnumerable<object[]> CommandSentThenHandlerThrows()
    {
        foreach (var command in Commands)
        {
            foreach (var inFlight in new[] { false, true })
            {
                foreach (var thrown in new[] { "cancelled", "error", "job-failure", "bpmn-error" })
                    yield return new object[] { command, inFlight, thrown };
            }
        }
    }

    [Theory]
    [MemberData(nameof(CommandSentThenHandlerThrows))]
    public async Task No_follow_up_command_after_a_command_for_the_job_was_sent(
        string command, bool inFlight, string thrown)
    {
        // Cancellation (or any handler error) racing a job command the handler already sent,
        // whether it succeeded or its outcome is unknown (cancelled in flight), must never be
        // followed by failJob or throwError (#584).
        using var cts = new CancellationTokenSource();
        var handler = new StubHandler(p =>
        {
            if (inFlight && p.EndsWith($"/{command}", StringComparison.Ordinal))
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }
            return NoContent();
        });
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });
        var done = 0;

        await using var worker = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "t", JobTimeoutMs = 30_000, MaxConcurrentJobs = 1, AutoStart = false },
            async (job, _) =>
            {
                try
                {
                    try
                    {
                        await (command switch
                        {
                            "completion" => client.CompleteJobAsync(job.JobKey, ct: cts.Token),
                            "failure" => client.FailJobAsync(job.JobKey, new JobFailRequest { Retries = 1 }, ct: cts.Token),
                            _ => client.ThrowJobErrorAsync(job.JobKey, new JobErrorRequest { ErrorCode = "E" }, ct: cts.Token),
                        });
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    cts.Cancel();
                    throw thrown switch
                    {
                        "cancelled" => new OperationCanceledException(cts.Token),
                        "job-failure" => new JobFailureException("late", 1),
                        "bpmn-error" => new BpmnErrorException("LATE"),
                        _ => new InvalidOperationException("late"),
                    };
                }
                finally
                {
                    Interlocked.Increment(ref done);
                }
            });
        worker.Start();

        await WaitUntilAsync(() => Volatile.Read(ref done) == 1 && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(1, handler.Count($"/v2/jobs/222/{command}"));
        foreach (var other in Commands.Where(c => c != command))
            Assert.Equal(0, handler.Count($"/v2/jobs/222/{other}"));
    }

    [Fact]
    public async Task Handler_error_without_a_sent_command_still_fails_the_job()
    {
        var handler = new StubHandler(_ => NoContent());
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });

        await using var worker = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "t", JobTimeoutMs = 30_000, MaxConcurrentJobs = 1, AutoStart = false },
            (_, _) => throw new InvalidOperationException("boom"));
        worker.Start();

        await WaitUntilAsync(() => handler.Count("/v2/jobs/222/failure") == 1 && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Cutoff_is_rechecked_after_the_backoff_delay()
    {
        // The pre-delay check approves the retry; the cutoff passes while sleeping, so the
        // next attempt must not start.
        var attempts = 0;
        var checks = new List<long>();
        var config = new HttpRetryConfig { MaxAttempts = 3, BaseDelayMs = 1, MaxDelayMs = 2 };

        var job = new JobRetryContext(
            RetryCommand.Fail,
            fenced: () => false,
            withinCutoff: delayMs => { checks.Add(delayMs); return delayMs > 0; },
            onDoneOnRetry: (_, _) => { });
        await Assert.ThrowsAsync<HttpSdkException>(() => HttpRetryExecutor.ExecuteWithRetryAsync<int>(
            () => { attempts++; throw new HttpSdkException("x", 504); },
            config,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            TimeProvider.System,
            new SeededRandomSource(1),
            job: job));

        Assert.Equal(1, attempts);
        Assert.Equal(2, checks.Count);
        Assert.Equal(0, checks[1]);
    }

    [Theory]
    [MemberData(nameof(AllCommands))]
    public async Task First_attempt_not_found_or_conflict_of_a_direct_command_logs_one_warning_without_exception(string command)
    {
        foreach (var status in new[] { 404, 409 })
        {
            var handler = new StubHandler(_ => Status(status));
            var logs = new LogCapture();
            using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler, LoggerFactory = logs });

            await Assert.ThrowsAnyAsync<Exception>(() => Invoke(client, command, leased: false));

            var warning = Assert.Single(logs.Entries, e => e.Level >= LogLevel.Warning);
            Assert.Contains("not found or not in an activatable state", warning.Message, StringComparison.Ordinal);
            Assert.False(warning.HasException);
        }
    }

    // ── Precedence: per-worker, then explicit client config, then environment, then default ──

    [Fact]
    public void Default_is_off_with_2000ms_margin()
    {
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), Env = new() });

        Assert.Equal(UnfencedJobCommandRetry.Off, client.Config.JobCommandRetry.UnfencedFailAndError);
        Assert.Equal(2000, client.Config.JobCommandRetry.LeaseMarginMs);
    }

    [Fact]
    public void Environment_sets_the_client_value()
    {
        var c = Config();
        c.Remove("CAMUNDA_REST_ADDRESS");
        using var client = new CamundaClient(new CamundaOptions
        {
            Env = new()
            {
                ["CAMUNDA_REST_ADDRESS"] = "https://mock.local",
                ["CAMUNDA_JOB_COMMAND_RETRY_UNFENCED"] = "within-lease",
                ["CAMUNDA_JOB_COMMAND_RETRY_LEASE_MARGIN_MS"] = "500",
            },
        });

        Assert.Equal(UnfencedJobCommandRetry.WithinLease, client.Config.JobCommandRetry.UnfencedFailAndError);
        Assert.Equal(500, client.Config.JobCommandRetry.LeaseMarginMs);
    }

    [Fact]
    public void Explicit_client_config_beats_environment()
    {
        using var client = new CamundaClient(new CamundaOptions
        {
            Config = Config(c =>
            {
                c["CAMUNDA_JOB_COMMAND_RETRY_UNFENCED"] = "off";
                c["CAMUNDA_JOB_COMMAND_RETRY_LEASE_MARGIN_MS"] = "100";
            }),
            Env = new()
            {
                ["CAMUNDA_JOB_COMMAND_RETRY_UNFENCED"] = "within-lease",
                ["CAMUNDA_JOB_COMMAND_RETRY_LEASE_MARGIN_MS"] = "500",
            },
        });

        Assert.Equal(UnfencedJobCommandRetry.Off, client.Config.JobCommandRetry.UnfencedFailAndError);
        Assert.Equal(100, client.Config.JobCommandRetry.LeaseMarginMs);
    }

    [Fact]
    public void Invalid_switch_value_is_rejected()
    {
        Assert.Throws<CamundaConfigurationException>(() => new CamundaClient(new CamundaOptions
        {
            Config = Config(c => c["CAMUNDA_JOB_COMMAND_RETRY_UNFENCED"] = "always"),
        }));
    }

    [Fact]
    public void Negative_lease_margin_in_config_is_rejected()
    {
        Assert.Throws<CamundaConfigurationException>(() => new CamundaClient(new CamundaOptions
        {
            Config = Config(c => c["CAMUNDA_JOB_COMMAND_RETRY_LEASE_MARGIN_MS"] = "-60000"),
        }));
    }

    [Fact]
    public void Negative_lease_margin_in_typed_options_is_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new JobCommandRetryConfig { LeaseMarginMs = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new JobCommandRetryOptions { LeaseMarginMs = -1 });
        Assert.Equal(0, new JobCommandRetryOptions { LeaseMarginMs = 0 }.LeaseMarginMs);
    }

    [Theory]
    [MemberData(nameof(AllCommands))]
    public async Task Permanent_rejection_of_a_direct_command_is_logged_once_at_warning(string command)
    {
        var handler = new StubHandler(_ => Status(400));
        var logs = new LogCapture();
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler, LoggerFactory = logs });

        await Assert.ThrowsAnyAsync<Exception>(() => Invoke(client, command, leased: false));

        Assert.Equal(1, handler.Count($"/v2/jobs/1/{command}"));
        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("failed after 1 attempt(s)", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Worker_option_beats_client_value_per_property()
    {
        var client = new JobCommandRetryConfig { UnfencedFailAndError = UnfencedJobCommandRetry.WithinLease, LeaseMarginMs = 500 };

        Assert.Equal(new JobCommandRetrySettings(UnfencedJobCommandRetry.WithinLease, 500),
            JobCommandRetrySettings.Resolve(null, client));
        Assert.Equal(new JobCommandRetrySettings(UnfencedJobCommandRetry.Off, 500),
            JobCommandRetrySettings.Resolve(new JobCommandRetryOptions { UnfencedFailAndError = UnfencedJobCommandRetry.Off }, client));
        Assert.Equal(new JobCommandRetrySettings(UnfencedJobCommandRetry.WithinLease, 9),
            JobCommandRetrySettings.Resolve(new JobCommandRetryOptions { LeaseMarginMs = 9 }, client));
    }

    [Theory]
    [MemberData(nameof(UnfencedFailAndError))]
    public async Task Worker_option_overrides_client_env_switch(string command)
    {
        // The environment enables within-lease; the worker turns it off.
        var deadline = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds();
        var handler = new StubHandler(p => p.EndsWith($"/{command}", StringComparison.Ordinal) ? Status(504) : NoContent(), deadline);
        using var client = new CamundaClient(new CamundaOptions
        {
            Config = Config(),
            Env = new() { ["CAMUNDA_JOB_COMMAND_RETRY_UNFENCED"] = "within-lease" },
            HttpMessageHandler = handler,
        });
        Assert.Equal(UnfencedJobCommandRetry.WithinLease, client.Config.JobCommandRetry.UnfencedFailAndError);

        await using var worker = CreateWorker(client, command,
            new JobCommandRetryOptions { UnfencedFailAndError = UnfencedJobCommandRetry.Off });

        await WaitUntilAsync(() => handler.Count($"/v2/jobs/222/{command}") == 1 && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(1, handler.Count($"/v2/jobs/222/{command}"));
    }

    [Theory]
    [MemberData(nameof(AllCommands))]
    public async Task Handler_command_for_its_own_job_failing_to_serialize_does_not_fail_the_job(string command)
    {
        // A non-HTTP failure of the handler's own command (here: unserializable variables) is
        // still a job-command failure, never turned into a failJob follow-up (#584).
        var handler = new StubHandler(_ => NoContent());
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });
        var bad = new Dictionary<string, object> { ["t"] = typeof(int) };
        var calls = 0;

        await using var worker = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "t", JobTimeoutMs = 30_000, MaxConcurrentJobs = 1, AutoStart = false },
            async (job, ct) =>
            {
                Interlocked.Increment(ref calls);
                await (command switch
                {
                    "completion" => client.CompleteJobAsync(job, new JobCompletionRequest { Variables = bad }, ct),
                    "failure" => client.FailJobAsync(job, new JobFailRequest { Retries = 1, Variables = bad }, ct),
                    _ => client.ThrowJobErrorAsync(job, new JobErrorRequest { ErrorCode = "E", Variables = bad }, ct),
                });
                return null;
            });
        worker.Start();

        await WaitUntilAsync(() => Volatile.Read(ref calls) == 1 && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        foreach (var c in Commands)
            Assert.Equal(0, handler.Count($"/v2/jobs/222/{c}"));
    }

    [Theory]
    [MemberData(nameof(UnfencedFailAndError))]
    public async Task Handler_command_through_job_overload_honours_worker_retry_override(string command)
    {
        // The client is Off; the worker overrides to WithinLease. A handler-issued command via the
        // ActivatedJob overload must follow the worker's settings, not the client's.
        var deadline = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds();
        var handler = new StubHandler(p => p.EndsWith($"/{command}", StringComparison.Ordinal) ? Status(504) : NoContent(), deadline);
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });
        var calls = 0;

        await using var worker = client.CreateJobWorker(
            new JobWorkerConfig
            {
                JobType = "t",
                JobTimeoutMs = 30_000,
                MaxConcurrentJobs = 1,
                AutoStart = false,
                JobCommandRetry = new JobCommandRetryOptions { UnfencedFailAndError = UnfencedJobCommandRetry.WithinLease },
            },
            async (job, ct) =>
            {
                Interlocked.Increment(ref calls);
                await (command == "failure"
                    ? client.FailJobAsync(job, new JobFailRequest { Retries = 1 }, ct)
                    : client.ThrowJobErrorAsync(job, new JobErrorRequest { ErrorCode = "E" }, ct));
                return null;
            });
        worker.Start();

        await WaitUntilAsync(() => Volatile.Read(ref calls) == 1 && handler.Count($"/v2/jobs/222/{command}") >= 3
            && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(3, handler.Count($"/v2/jobs/222/{command}"));
    }

    // ── helpers ──

    private static JobWorker CreateWorker(CamundaClient client, string command, JobCommandRetryOptions? retry, bool withLease = false)
    {
        var worker = client.CreateJobWorker(
            new JobWorkerConfig
            {
                JobType = "t",
                JobTimeoutMs = 30_000,
                MaxConcurrentJobs = 1,
                AutoStart = false,
                WithLease = withLease,
                JobCommandRetry = retry,
            },
            (_, _) => command switch
            {
                "completion" => Task.FromResult<object?>(null),
                "failure" => throw new JobFailureException("boom", 1),
                _ => throw new BpmnErrorException("E"),
            });
        worker.Start();
        return worker;
    }

    private static ActivatedJob LeasedJob()
    {
        var raw = JsonSerializer.Deserialize<ActivatedJobResult>(JobJson(DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(), Lease),
            JobJsonOptions)!;
        return new ActivatedJob(raw, TimeProvider.System);
    }

    private static string JobJson(long deadline, string? leaseToken) => $$"""
        {"type":"t","processDefinitionId":"p","processDefinitionVersion":1,"elementId":"e",
         "customHeaders":{},"worker":"w","retries":3,"deadline":{{deadline}},"variables":{},
         "tenantId":"<default>","jobKey":"222","processInstanceKey":"789012",
         "processDefinitionKey":"345678","elementInstanceKey":"901234","kind":"BPMN_ELEMENT",
         "listenerEventType":"UNSPECIFIED"{{(leaseToken is null ? "" : $",\"jobLeaseToken\":\"{leaseToken}\"")}}}
        """;

    private static HttpResponseMessage NoContent() => new(HttpStatusCode.NoContent);

    private static HttpResponseMessage Status(int status) => new((HttpStatusCode)status)
    {
        Content = new StringContent(
            $$"""{"type":"about:blank","title":"x","status":{{status}},"detail":"x"}""",
            Encoding.UTF8, "application/problem+json"),
    };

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

    private sealed class LogCapture : ILoggerFactory
    {
        private readonly ConcurrentQueue<(string Category, LogLevel Level, string Message, bool HasException)> _entries = new();

        public IReadOnlyList<(string Category, LogLevel Level, string Message, bool HasException)> Entries => _entries.ToList();

        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _entries);

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        private sealed class Logger(string category, ConcurrentQueue<(string, LogLevel, string, bool)> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
                => sink.Enqueue((category, logLevel, formatter(state, exception), exception is not null));
        }
    }

    private sealed class StubHandler(
        Func<string, HttpResponseMessage> respond,
        long? deadline = null,
        string? leaseToken = null,
        Action<string, string>? inspect = null) : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, int> _counts = new();
        private int _polls;

        public int Count(string path) => _counts.TryGetValue(path, out var n) ? n : 0;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/jobs/activation", StringComparison.Ordinal))
            {
                var first = Interlocked.Increment(ref _polls) == 1;
                var job = JobJson(deadline ?? DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds(), leaseToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(first ? $"{{\"jobs\":[{job}]}}" : "{\"jobs\":[]}",
                        Encoding.UTF8, "application/json"),
                };
            }
            _counts.AddOrUpdate(path, 1, (_, n) => n + 1);
            if (inspect is not null)
                inspect(path, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            return respond(path);
        }
    }
}
