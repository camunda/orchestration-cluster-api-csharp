using System.Text.RegularExpressions;
using Camunda.Orchestration.Sdk.Generator;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// WaitUpToMs bounds the whole call, including an in-flight attempt (#415).
/// </summary>
public class EventualPollerAttemptDeadlineTests
{
    // An EngineTimeProvider advances engine time when a timer is armed on it, so the attempt
    // deadline must be observed passively, not via a timer that consumes the whole budget.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EngineTimeProvider_ImmediateResponse_SucceedsWithoutConsumingBudget(bool boundAttempts)
    {
        var engine = new FakeEngine();
        using var provider = new EngineTimeProvider(engine, DateTimeOffset.UnixEpoch);
        var options = new ConsistencyOptions<string> { WaitUpToMs = 10_000, PollIntervalMs = 500 };

        var result = boundAttempts
            ? await EventualPoller.PollAsync<string>("op", true, ct =>
                {
                    Assert.False(ct.IsCancellationRequested);
                    return Task.FromResult("ready");
                }, options, NullLogger.Instance, provider)
            : await EventualPoller.PollAsync<string>("op", true, () => Task.FromResult("ready"),
                options, NullLogger.Instance, provider);

        Assert.Equal("ready", result);
        Assert.Equal(DateTimeOffset.UnixEpoch, provider.GetUtcNow());
        Assert.Empty(engine.Pins);
    }

    [Fact]
    public async Task SlowAttempt_IsCancelledAtDeadline_OnInjectedClock()
    {
        var clock = new FakeTimeProvider();
        var attemptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken seen = default;

        var poll = EventualPoller.PollAsync<string>(
            "slowOp",
            isGet: true,
            invoke: async attemptCt =>
            {
                seen = attemptCt;
                attemptStarted.TrySetResult();
                // A request that never completes on its own; it only honours its token.
                await Task.Delay(Timeout.InfiniteTimeSpan, attemptCt);
                return "never";
            },
            new ConsistencyOptions<string> { WaitUpToMs = 10_000, PollIntervalMs = 500 },
            NullLogger.Instance,
            clock);

        await attemptStarted.Task;
        clock.Advance(TimeSpan.FromMilliseconds(9_999));
        Assert.False(poll.IsCompleted);
        Assert.False(seen.IsCancellationRequested);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        var ex = await Assert.ThrowsAsync<EventualConsistencyTimeoutException>(() => poll);
        Assert.Equal(10_000, ex.WaitedMs);
    }

    [Fact]
    public async Task AttemptIgnoringToken_IsStillBoundedByDeadline()
    {
        var clock = new FakeTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var poll = EventualPoller.PollAsync<string>(
            "op", true,
            _ => { started.TrySetResult(); return never.Task; },
            new ConsistencyOptions<string> { WaitUpToMs = 10_000 },
            NullLogger.Instance, clock);

        await started.Task;
        clock.Advance(TimeSpan.FromMilliseconds(10_000));
        await Assert.ThrowsAsync<EventualConsistencyTimeoutException>(() => poll);
        never.SetResult("late"); // a late success must not resurrect the call
    }

    [Fact]
    public async Task WrappedCancellation_AtDeadline_IsReportedAsTimeout()
    {
        var clock = new FakeTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var poll = EventualPoller.PollAsync<string>(
            "op", true,
            async t =>
            {
                started.TrySetResult();
                try
                { await Task.Delay(Timeout.InfiniteTimeSpan, t); }
                catch (OperationCanceledException oce)
                {
                    // Mirrors OAuthManager wrapping a cancelled token fetch.
                    throw new CamundaAuthException(CamundaAuthErrorCode.TokenFetchFailed, "token fetch failed", oce);
                }
                return "";
            },
            new ConsistencyOptions<string> { WaitUpToMs = 10_000 },
            NullLogger.Instance, clock);

        await started.Task;
        clock.Advance(TimeSpan.FromMilliseconds(10_000));
        await Assert.ThrowsAsync<EventualConsistencyTimeoutException>(() => poll);
    }

    [Fact]
    public async Task CallerCancellation_DuringAttempt_IsNotReportedAsTimeout()
    {
        var clock = new FakeTimeProvider();
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var poll = EventualPoller.PollAsync<string>(
            "op", true,
            async t => { started.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, t); return ""; },
            new ConsistencyOptions<string> { WaitUpToMs = 10_000 },
            NullLogger.Instance, clock, cts.Token);

        await started.Task;
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll);
    }

    /// <summary>
    /// Class-scoped guard: every generated eventual-consistency call site must hand the
    /// poller's per-attempt token to the request, never the caller's <c>ct</c> captured
    /// by closure (which the poller cannot narrow).
    /// </summary>
    [Fact]
    public void Generator_EveryPollAsyncCallSite_PassesAttemptTokenToRequest()
    {
        var root = FindRepoRoot();
        var outDir = Path.Combine(Path.GetTempPath(), "poll-deadline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outDir);
        try
        {
            CSharpClientGenerator.Generate(
                Path.Combine(root, "external-spec", "bundled", "rest-api.bundle.json"),
                Path.Combine(root, "external-spec", "bundled", "spec-metadata.json"),
                outDir);
            var client = File.ReadAllText(Path.Combine(outDir, "CamundaClient.Generated.cs"));

            var sites = Regex.Matches(client, @"EventualPoller\.PollAsync\((?<args>.*?)consistency!", RegexOptions.Singleline);
            Assert.NotEmpty(sites);
            foreach (Match m in sites)
            {
                var args = m.Groups["args"].Value;
                Assert.Contains("attemptCt =>", args);
                Assert.DoesNotMatch(@"\bct\b", args);
            }
        }
        finally
        {
            Directory.Delete(outDir, recursive: true);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = Directory.GetCurrentDirectory();
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir, "Camunda.Orchestration.Sdk.sln")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new InvalidOperationException("Cannot find repo root");
    }
}
