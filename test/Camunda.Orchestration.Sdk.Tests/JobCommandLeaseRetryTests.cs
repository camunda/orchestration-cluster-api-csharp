using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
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

    private sealed class ShiftableClock : TimeProvider
    {
        private long _offsetTicks;
        public void Shift(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddTicks(Interlocked.Read(ref _offsetTicks));
    }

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
                // With a known deadline every unfenced retry, also after a not-applied response,
                // stops at deadline - margin: after it another worker may hold the job.
                Assert.False(JobCommandRetryPolicy.AllowRetryAfter(notApplied, cmd, false, scope, 20_000, TimeSpan.Zero));
                Assert.False(JobCommandRetryPolicy.AllowRetryAfter(notApplied, cmd, false, scope, 8_000, TimeSpan.Zero));
                Assert.True(JobCommandRetryPolicy.AllowRetryAfter(notApplied, cmd, false, scope, 7_000, TimeSpan.Zero));
                Assert.False(JobCommandRetryPolicy.AllowRetryAfter(notApplied, cmd, false, scope, 20_000, TimeSpan.Zero, earlierUnknown: true));
                // Without a known deadline, a not-applied response is still retried.
                Assert.True(JobCommandRetryPolicy.AllowRetryAfter(notApplied, cmd, false, null, 20_000, TimeSpan.Zero));
                Assert.True(JobCommandRetryPolicy.AllowRetryAfter(notApplied, cmd, false, scope, 7_000, TimeSpan.Zero, earlierUnknown: true));
            }
        }
    }

    [Fact]
    public void Within_lease_cutoff_is_deadline_minus_margin()
    {
        var settings = new JobCommandRetrySettings(UnfencedJobCommandRetry.WithinLease, 2000);
        using var _ = JobCommandScope.Enter(10_000, settings);
        var scope = JobCommandScope.Ambient;
        var unknown = new HttpSdkException("x", 504);

        Assert.True(JobCommandRetryPolicy.Classify(unknown, "failJob", fenced: false, scope).Retryable);
        // Next attempt starts at now + delay; it must start strictly before 10_000 - 2_000.
        Assert.True(JobCommandRetryPolicy.AllowRetryAfter(unknown, "failJob", false, scope, 7_000, TimeSpan.FromMilliseconds(999)));
        Assert.False(JobCommandRetryPolicy.AllowRetryAfter(unknown, "failJob", false, scope, 7_000, TimeSpan.FromMilliseconds(1000)));
        Assert.False(JobCommandRetryPolicy.AllowRetryAfter(unknown, "throwJobError", false, scope, 8_500, TimeSpan.Zero));
        // Fenced commands and completeJob are not bound by the cutoff.
        Assert.True(JobCommandRetryPolicy.AllowRetryAfter(unknown, "failJob", true, scope, 20_000, TimeSpan.Zero));
        Assert.True(JobCommandRetryPolicy.AllowRetryAfter(unknown, "completeJob", false, scope, 20_000, TimeSpan.Zero));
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
        var checks = new List<TimeSpan>();
        var config = new HttpRetryConfig { MaxAttempts = 3, BaseDelayMs = 1, MaxDelayMs = 2 };

        await Assert.ThrowsAsync<HttpSdkException>(() => HttpRetryExecutor.ExecuteWithRetryAsync<int>(
            () => { attempts++; throw new HttpSdkException("x", 504); },
            config,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            TimeProvider.System,
            new SeededRandomSource(1),
            _ => new RetryDecision(true, "test"),
            (_, delay) => { checks.Add(delay); return delay > TimeSpan.Zero; }));

        Assert.Equal(1, attempts);
        Assert.Equal(2, checks.Count);
        Assert.Equal(TimeSpan.Zero, checks[1]);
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

    public static IEnumerable<object[]> CommandsAndSignalExceptions()
    {
        foreach (var command in Commands)
        {
            yield return new object[] { command, "bpmn" };
            yield return new object[] { command, "fail" };
        }
    }

    [Theory]
    [MemberData(nameof(CommandsAndSignalExceptions))]
    public async Task Handler_command_whose_serialization_throws_a_signal_exception_sends_no_follow_up(string command, string signal)
    {
        // A handler-issued command can fail before transport with an exception type the worker
        // otherwise treats as a handler signal (e.g. a custom converter or getter throwing
        // BpmnErrorException / JobFailureException). It is still a job-command failure: no
        // throwError / failJob follow-up may be sent (#584).
        var handler = new StubHandler(_ => NoContent());
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });
        var bad = new Dictionary<string, object> { ["t"] = new ThrowingGetter(signal) };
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

    private sealed class ThrowingGetter(string signal)
    {
        public string Value => signal == "bpmn"
            ? throw new BpmnErrorException("FROM_SERIALIZER")
            : throw new JobFailureException("from serializer");
    }

    [Theory]
    [MemberData(nameof(AllCommands))]
    public async Task Handler_exception_after_its_command_was_sent_is_logged_as_an_error(string command)
    {
        // The worker suppresses follow-up commands once one was sent, but an unrelated handler
        // defect thrown afterwards must still be visible at normal logging levels.
        var handler = new StubHandler(_ => NoContent());
        var logs = new LogCapture();
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler, LoggerFactory = logs });
        var calls = 0;

        await using var worker = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "t", JobTimeoutMs = 30_000, MaxConcurrentJobs = 1, AutoStart = false },
            async (job, ct) =>
            {
                Interlocked.Increment(ref calls);
                await (command switch
                {
                    "completion" => client.CompleteJobAsync(job, new JobCompletionRequest(), ct),
                    "failure" => client.FailJobAsync(job, new JobFailRequest { Retries = 1 }, ct),
                    _ => client.ThrowJobErrorAsync(job, new JobErrorRequest { ErrorCode = "E" }, ct),
                });
                throw new InvalidOperationException("handler defect");
            });
        worker.Start();

        await WaitUntilAsync(() => Volatile.Read(ref calls) == 1 && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.HasException && e.Message.Contains("job 222", StringComparison.Ordinal));
        Assert.Equal(1, handler.Count($"/v2/jobs/222/{command}"));
    }

    [Theory]
    [MemberData(nameof(AllCommands))]
    public async Task Handler_command_failing_to_serialize_is_logged_as_an_error(string command)
    {
        // The worker suppresses its own handler-failure path for job-command failures, so the
        // client must report a non-HTTP command failure itself at Error level (#584).
        var handler = new StubHandler(_ => NoContent());
        var logs = new LogCapture();
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler, LoggerFactory = logs });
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

        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("job 222", StringComparison.Ordinal));
    }

    public static IEnumerable<object[]> HandlerCommandThenReturns()
    {
        foreach (var command in Commands)
        {
            foreach (var status in new[] { 204, 504 })
                yield return new object[] { command, status };
        }
    }

    [Theory]
    [MemberData(nameof(HandlerCommandThenReturns))]
    public async Task No_automatic_completion_after_handler_sent_a_command_and_returned(string command, int status)
    {
        // A handler that sends its own command (succeeded, or caught an unknown-outcome error)
        // and then returns normally must not get an automatic completion on top (#584).
        var handler = new StubHandler(p => p.EndsWith($"/{command}", StringComparison.Ordinal)
            ? (status == 204 ? NoContent() : Status(status)) : NoContent());
        using var client = new CamundaClient(new CamundaOptions { Config = Config(), HttpMessageHandler = handler });
        var calls = 0;

        await using var worker = client.CreateJobWorker(
            new JobWorkerConfig { JobType = "t", JobTimeoutMs = 30_000, MaxConcurrentJobs = 1, AutoStart = false },
            async (job, ct) =>
            {
                Interlocked.Increment(ref calls);
                try
                {
                    await (command switch
                    {
                        "completion" => client.CompleteJobAsync(job, null, ct),
                        "failure" => client.FailJobAsync(job, new JobFailRequest { Retries = 1 }, ct),
                        _ => client.ThrowJobErrorAsync(job, new JobErrorRequest { ErrorCode = "E" }, ct),
                    });
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // Swallow the command error and return normally.
                }
                return null;
            });
        worker.Start();

        await WaitUntilAsync(() => Volatile.Read(ref calls) == 1 && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        foreach (var other in Commands.Where(c => c != command))
            Assert.Equal(0, handler.Count($"/v2/jobs/222/{other}"));
        Assert.Equal(status == 504 && command == "completion" ? 3 : 1, handler.Count($"/v2/jobs/222/{command}"));
    }

    [Fact]
    public void Default_lease_token_does_not_count_as_fenced()
    {
        // default(JobLeaseToken) is a non-null nullable struct whose Value is null (JSON null).
        Assert.False(JobCommandAttempt.HasLeaseToken(new JobCompletionRequest { JobLeaseToken = default(JobLeaseToken) }));
        Assert.False(JobCommandAttempt.HasLeaseToken(new JobFailRequest { JobLeaseToken = default(JobLeaseToken) }));
        Assert.False(JobCommandAttempt.HasLeaseToken(new JobErrorRequest { ErrorCode = "E", JobLeaseToken = default(JobLeaseToken) }));
        Assert.True(JobCommandAttempt.HasLeaseToken(new JobFailRequest { JobLeaseToken = JobLeaseToken.AssumeExists(Lease) }));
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

    // ── unfenced retries stop at deadline - margin, checked right before each send ──

    public static IEnumerable<object[]> UnfencedRetryFirstFailures()
    {
        foreach (var command in Commands.Where(c => c != "completion"))
        {
            foreach (var first in new[] { 504, 503, 429 })
                yield return new object[] { command, first };
        }
    }

    [Theory]
    [MemberData(nameof(UnfencedRetryFirstFailures))]
    public async Task Unfenced_retry_is_not_sent_when_the_cutoff_passes_after_the_backoff(string command, int first)
    {
        // The retry is approved before and after the backoff, then the cutoff passes in the
        // pre-send pipeline (e.g. token acquisition). The guard must run at the send and stop it.
        var clock = new ShiftableClock();
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var job = UnleasedJob(now + 10 * 60 * 1000);
        var guardFired = 0;
        var n = 0;
        var handler = new StubHandler(_ => Status(500));
        var pipeline = new PreSendHook(handler, request =>
        {
            if (Interlocked.Increment(ref n) == 1)
                return;
            // The cutoff (deadline - 5 min) passes before this retry reaches the network.
            clock.Shift(TimeSpan.FromMinutes(6));
            try
            {
                JobCommandCutoffException.Check(request);
            }
            catch (JobCommandCutoffException)
            {
                Interlocked.Increment(ref guardFired);
                throw;
            }
        }, first);
        using var client = new CamundaClient(new CamundaOptions
        {
            Config = Config(c => c["CAMUNDA_JOB_COMMAND_RETRY_UNFENCED"] = "within-lease"),
            HttpMessageHandler = pipeline,
            TimeProvider = clock,
        });
        var settings = new JobCommandRetrySettings(UnfencedJobCommandRetry.WithinLease, 5 * 60 * 1000);
        var unrelated = new ActivatedJob(job, clock) { CommandRetrySettings = settings };

        var ex = await Assert.ThrowsAsync<HttpSdkException>(() => command == "failure"
            ? client.FailJobAsync(unrelated, new JobFailRequest { Retries = 1 })
            : client.ThrowJobErrorAsync(unrelated, new JobErrorRequest { ErrorCode = "E" }));

        // The first attempt's outcome is what the caller sees; the retry never left.
        Assert.Equal(first, ex.Status);
        Assert.Equal(1, guardFired);
        Assert.Equal(1, handler.Count($"/v2/jobs/222/{command}"));
        // The abandoned retry replays the first response; it is one backpressure signal, not two.
        Assert.Equal(first == 429 ? 1 : 0, client.GetBackpressureState().Consecutive);
    }

    [Theory]
    [MemberData(nameof(UnfencedRetryFirstFailures))]
    public async Task Supplied_http_client_cannot_hold_an_unfenced_retry_past_the_cutoff(string command, int first)
    {
        // A supplied HttpClient bypasses the SDK's AuthHandler. A handler in it that holds the
        // retry (e.g. slow custom auth) must be cancelled at the cutoff, not forward it late.
        // Time is fake and advanced explicitly, so no wall-clock window decides the outcome.
        var clock = new InstrumentedFakeTimeProvider(DateTimeOffset.UnixEpoch);
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        // Cutoff = deadline - 5 min, so it falls 1 h after the start: far past any backoff.
        var job = UnleasedJob(now + 5 * 60 * 1000 + 60 * 60 * 1000);
        var n = 0;
        var forwardedLate = 0;
        var holder = new HoldingHandler(async (request, ct) =>
        {
            if (Interlocked.Increment(ref n) == 1)
                return Status(first);
            // Real-time safety net only: the test cancels this by advancing fake time.
            await Task.Delay(TimeSpan.FromSeconds(60), ct);
            Interlocked.Increment(ref forwardedLate);
            return Status(204);
        });
        using var http = new HttpClient(holder) { BaseAddress = new Uri("https://mock.local/v2/") };
        using var client = new CamundaClient(new CamundaOptions
        {
            Config = Config(c => c["CAMUNDA_JOB_COMMAND_RETRY_UNFENCED"] = "within-lease"),
            HttpClient = http,
            TimeProvider = clock,
        });
        var settings = new JobCommandRetrySettings(UnfencedJobCommandRetry.WithinLease, 5 * 60 * 1000);
        var activated = new ActivatedJob(job, clock) { CommandRetrySettings = settings };

        var pending = command == "failure"
            ? client.FailJobAsync(activated, new JobFailRequest { Retries = 1 })
            : client.ThrowJobErrorAsync(activated, new JobErrorRequest { ErrorCode = "E" });

        // Step through the backoff until the retry is in the holder. Each step is far smaller
        // than the hour left before the cutoff, so the retry is always still eligible.
        var safety = Environment.TickCount64 + 10_000;
        while (Volatile.Read(ref n) < 2)
        {
            Assert.True(Environment.TickCount64 < safety, "retry never reached the supplied client");
            clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(5);
        }
        // The cutoff watchdog is registered before SendAsync is called; jump past the cutoff.
        clock.Advance(TimeSpan.FromHours(2));

        // The retry was in flight when cancelled: report an unknown outcome, never the first
        // attempt's not-applied (e.g. 429) failure.
        var ex = await Assert.ThrowsAsync<JobCommandInFlightCutoffException>(() => pending);

        Assert.True(HttpRetryExecutor.IsOutcomeUnknown(ex));
        Assert.False(HttpRetryExecutor.IsNotApplied(ex));
        Assert.Equal(2, n);
        Assert.Equal(0, forwardedLate);
        Assert.Equal(first == 429 ? 1 : 0, client.GetBackpressureState().Consecutive);
    }

    [Theory]
    [MemberData(nameof(UnfencedRetryFirstFailures))]
    public async Task Send_cutoff_watchdog_does_not_advance_an_engine_clock(string command, int first)
    {
        // EngineTimeProvider timers advance engine time instead of waiting for it. A cutoff
        // watchdog built on one would pin the engine to the cutoff and cancel an eligible retry.
        var engine = new FakeEngine();
        using var clock = new EngineTimeProvider(engine, DateTimeOffset.UnixEpoch);
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var deadline = now + 10 * 60 * 1000;
        var cutoff = deadline - 5 * 60 * 1000;
        var job = UnleasedJob(deadline);
        var n = 0;
        var holder = new HoldingHandler((request, ct) =>
            Task.FromResult(Interlocked.Increment(ref n) == 1 ? Status(first) : Status(204)));
        using var http = new HttpClient(holder) { BaseAddress = new Uri("https://mock.local/v2/") };
        using var client = new CamundaClient(new CamundaOptions
        {
            Config = Config(c => c["CAMUNDA_JOB_COMMAND_RETRY_UNFENCED"] = "within-lease"),
            HttpClient = http,
            TimeProvider = clock,
        });
        var settings = new JobCommandRetrySettings(UnfencedJobCommandRetry.WithinLease, 5 * 60 * 1000);
        var activated = new ActivatedJob(job, clock) { CommandRetrySettings = settings };

        await (command == "failure"
            ? client.FailJobAsync(activated, new JobFailRequest { Retries = 1 })
            : client.ThrowJobErrorAsync(activated, new JobErrorRequest { ErrorCode = "E" }));

        Assert.Equal(2, n);
        lock (engine.Pins)
            Assert.All(engine.Pins, pin => Assert.True(pin < cutoff, $"engine pinned to {pin}, cutoff {cutoff}"));
    }

    [Theory]
    [MemberData(nameof(UnfencedRetryFirstFailures))]
    public async Task Supplied_http_client_retry_is_cancelled_when_another_caller_advances_engine_time(string command, int first)
    {
        // On EngineTimeProvider the watchdog cannot be a timer (it would advance the clock).
        // It must still cancel a held retry once another caller moves engine time past the cutoff.
        var engine = new FakeEngine();
        using var clock = new EngineTimeProvider(engine, DateTimeOffset.UnixEpoch);
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var deadline = now + 5 * 60 * 1000 + 60 * 60 * 1000;
        var cutoff = deadline - 5 * 60 * 1000;
        var job = UnleasedJob(deadline);
        var n = 0;
        var forwardedLate = 0;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = new HoldingHandler(async (request, ct) =>
        {
            if (Interlocked.Increment(ref n) == 1)
                return Status(first);
            held.TrySetResult();
            // Real-time safety net only: the test cancels this by advancing engine time.
            await Task.Delay(TimeSpan.FromSeconds(60), ct);
            Interlocked.Increment(ref forwardedLate);
            return Status(204);
        });
        using var http = new HttpClient(holder) { BaseAddress = new Uri("https://mock.local/v2/") };
        using var client = new CamundaClient(new CamundaOptions
        {
            Config = Config(c => c["CAMUNDA_JOB_COMMAND_RETRY_UNFENCED"] = "within-lease"),
            HttpClient = http,
            TimeProvider = clock,
        });
        var settings = new JobCommandRetrySettings(UnfencedJobCommandRetry.WithinLease, 5 * 60 * 1000);
        var activated = new ActivatedJob(job, clock) { CommandRetrySettings = settings };

        var pending = command == "failure"
            ? client.FailJobAsync(activated, new JobFailRequest { Retries = 1 })
            : client.ThrowJobErrorAsync(activated, new JobErrorRequest { ErrorCode = "E" });

        await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        lock (engine.Pins)
            Assert.All(engine.Pins, pin => Assert.True(pin < cutoff, $"engine pinned to {pin}, cutoff {cutoff}"));
        // Another caller moves the shared engine clock past the cutoff.
        await clock.AdvanceAsync(TimeSpan.FromHours(2));

        var ex = await Assert.ThrowsAsync<JobCommandInFlightCutoffException>(() => pending).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(HttpRetryExecutor.IsOutcomeUnknown(ex));
        Assert.False(HttpRetryExecutor.IsNotApplied(ex));
        Assert.Equal(2, n);
        Assert.Equal(0, forwardedLate);
    }

    private sealed class HoldingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    [Fact]
    public async Task Auth_handler_runs_the_send_guard_after_it_set_credentials()
    {
        var config = ConfigurationHydrator.Hydrate(env: new Dictionary<string, string?>
        {
            ["CAMUNDA_REST_ADDRESS"] = "https://mock.local",
            ["CAMUNDA_AUTH_STRATEGY"] = "BASIC",
            ["CAMUNDA_BASIC_AUTH_USERNAME"] = "u",
            ["CAMUNDA_BASIC_AUTH_PASSWORD"] = "p",
        });
        var inner = new StubHandler(_ => NoContent());
        using var auth = new AuthHandler(config, inner, null, TimeProvider.System, new SeededRandomSource(1));
        using var invoker = new HttpMessageInvoker(auth);
        bool? hadCredentials = null;
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://mock.local/v2/jobs/1/failure");
        request.Options.Set(JobCommandCutoffException.GuardKey, () =>
        {
            hadCredentials = request.Headers.Contains("Authorization");
            throw new JobCommandCutoffException();
        });

        await Assert.ThrowsAsync<JobCommandCutoffException>(() => invoker.SendAsync(request, CancellationToken.None));

        Assert.True(hadCredentials);
        Assert.Equal(0, inner.Count("/v2/jobs/1/failure"));
    }

    [Theory]
    [MemberData(nameof(UnfencedFailAndError))]
    public async Task Unfenced_retry_after_not_applied_stops_at_the_cutoff(string command)
    {
        // 503 (not applied) every time, but the cutoff has already passed: no retry, since after
        // the deadline another worker may hold the job.
        var deadline = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds();
        var handler = new StubHandler(p => p.EndsWith($"/{command}", StringComparison.Ordinal) ? Status(503) : NoContent(), deadline);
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

    // ── the command ledger and failure tags are keyed by client, job key and activation ──

    [Theory]
    [MemberData(nameof(AllCommands))]
    public async Task Command_for_the_same_job_key_on_another_client_does_not_suppress_the_failure_path(string command)
    {
        // Worker on cluster A; the handler sends a command for key 222 on cluster B, which is
        // another job. Its failure escapes the handler: job 222 on A must still be failed.
        var handlerA = new StubHandler(_ => NoContent());
        var handlerB = new StubHandler(_ => Status(400));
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

        await WaitUntilAsync(() => handlerA.Count("/v2/jobs/222/failure") == 1 && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(1, handlerB.Count($"/v2/jobs/222/{command}"));
        Assert.Equal(0, handlerA.Count("/v2/jobs/222/completion"));
    }

    [Fact]
    public void Ledger_matches_only_the_same_client_job_and_activation()
    {
        var a = new object();
        var b = new object();
        using (JobCommandLedger.Enter(a, "222", "lease-1", 1000, out var leased))
        {
            Assert.False(leased.Matches(b, "222", "lease-1", 1000));
            Assert.False(leased.Matches(a, "223", "lease-1", 1000));
            Assert.False(leased.Matches(a, "222", "lease-2", 1000));
            Assert.False(leased.Matches(a, "222", null, 2000));
            Assert.True(leased.Matches(a, "222", "lease-1", 2000));
            Assert.True(leased.Matches(a, "222", null, 1000));
            // A raw by-key call carries no activation: attributed conservatively.
            Assert.True(leased.Matches(a, "222", null, null));

            JobCommandLedger.RecordSent(b, "222", "lease-1", 1000);
            JobCommandLedger.RecordSent(a, "222", "lease-2", 1000);
            Assert.False(leased.CommandSent);
            JobCommandLedger.RecordSent(a, "222", "lease-1", 1000);
            Assert.True(leased.CommandSent);
        }
        using (JobCommandLedger.Enter(a, "222", null, 1000, out var unleased))
        {
            Assert.False(unleased.Matches(a, "222", null, 2000));
            Assert.True(unleased.Matches(a, "222", "any", 1000));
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

    // ── attribution is set before the transport call ──

    public static IEnumerable<object[]> PreTransportFailures()
    {
        foreach (var command in Commands)
        {
            foreach (var kind in new[] { "dns", "auth", "cancelled" })
                yield return new object[] { command, kind };
        }
    }

    [Theory]
    [MemberData(nameof(PreTransportFailures))]
    public async Task Pre_transport_failure_is_attributed_to_the_job_command(string command, string kind)
    {
        using var cts = new CancellationTokenSource();
        var handler = new StubHandler(_ => kind switch
        {
            "dns" => throw new HttpRequestException(HttpRequestError.NameResolutionError, "no such host"),
            "auth" => throw new InvalidOperationException("token endpoint unreachable"),
            _ => throw new OperationCanceledException(cts.Token),
        });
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
        var handler = new StubHandler(p =>
        {
            if (!p.EndsWith($"/{command}", StringComparison.Ordinal))
                return NoContent();
            return kind switch
            {
                "dns" => throw new HttpRequestException(HttpRequestError.NameResolutionError, "no such host"),
                "auth" => throw new InvalidOperationException("token endpoint unreachable"),
                _ => throw new OperationCanceledException(cts.Token),
            };
        });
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

        await WaitUntilAsync(() => Volatile.Read(ref done) == 1 && worker.ActiveJobs == 0);
        await worker.StopAsync(TimeSpan.FromSeconds(1));

        foreach (var other in Commands.Where(c => c != command))
            Assert.Equal(0, handler.Count($"/v2/jobs/222/{other}"));
    }

    private static ActivatedJobResult UnleasedJob(long deadline) =>
        JsonSerializer.Deserialize<ActivatedJobResult>(JobJson(deadline, null), JobJsonOptions)!;

    /// <summary>Runs <paramref name="beforeSend"/> as the last pipeline step, then answers with <paramref name="firstStatus"/> once.</summary>
    private sealed class PreSendHook(StubHandler inner, Action<HttpRequestMessage> beforeSend, int firstStatus) : DelegatingHandler(inner)
    {
        private int _sent;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            beforeSend(request);
            var response = await base.SendAsync(request, ct);
            return Interlocked.Increment(ref _sent) == 1 ? Status(firstStatus) : response;
        }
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
