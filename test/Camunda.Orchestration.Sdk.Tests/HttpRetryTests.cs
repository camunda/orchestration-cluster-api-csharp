using System.Net;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Tests for HTTP retry logic, mirroring the JS SDK's http-retry.test.ts.
/// </summary>
public class HttpRetryTests
{
    [Fact]
    public async Task RetriesOnTransientFailureThenSucceeds()
    {
        var attempt = 0;
        var config = new HttpRetryConfig { MaxAttempts = 3, BaseDelayMs = 10, MaxDelayMs = 50 };

        var result = await HttpRetryExecutor.ExecuteWithRetryAsync(
            () =>
            {
                attempt++;
                if (attempt < 3)
                    throw new HttpRequestException("transient", null, HttpStatusCode.TooManyRequests);
                return Task.FromResult(42);
            },
            config,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            TimeProvider.System,
            CamundaRandomSource.Live);

        Assert.Equal(42, result);
        Assert.Equal(3, attempt);
    }

    [Fact]
    public async Task ThrowsAfterMaxRetries()
    {
        var config = new HttpRetryConfig { MaxAttempts = 2, BaseDelayMs = 10, MaxDelayMs = 50 };

        var act = async () => await HttpRetryExecutor.ExecuteWithRetryAsync(
            () =>
            {
                throw new HttpRequestException("always fail", null, HttpStatusCode.TooManyRequests);
#pragma warning disable CS0162
                return Task.FromResult(0);
#pragma warning restore CS0162
            },
            config,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            TimeProvider.System,
            CamundaRandomSource.Live);

        await Assert.ThrowsAsync<HttpRequestException>(act);
    }

    [Fact]
    public async Task DoesNotRetryNonRetryableErrors()
    {
        var attempt = 0;
        var config = new HttpRetryConfig { MaxAttempts = 3, BaseDelayMs = 10, MaxDelayMs = 50 };

        var act = async () => await HttpRetryExecutor.ExecuteWithRetryAsync(
            () =>
            {
                attempt++;
                throw new HttpRequestException("not found", null, HttpStatusCode.NotFound);
#pragma warning disable CS0162
                return Task.FromResult(0);
#pragma warning restore CS0162
            },
            config,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            TimeProvider.System,
            CamundaRandomSource.Live);

        await Assert.ThrowsAsync<HttpRequestException>(act);
        Assert.Equal(1, attempt); // No retry for 404
    }

    [Fact]
    public void DefaultClassifierMarks429AsRetryable()
    {
        var ex = new HttpRequestException("rate limited", null, HttpStatusCode.TooManyRequests);
        var decision = HttpRetryExecutor.DefaultClassify(ex);

        Assert.True(decision.Retryable);
        Assert.Contains("429", decision.Reason);
    }

    [Fact]
    public void DefaultClassifierMarks404AsNonRetryable()
    {
        var ex = new HttpRequestException("not found", null, HttpStatusCode.NotFound);
        var decision = HttpRetryExecutor.DefaultClassify(ex);

        Assert.False(decision.Retryable);
    }
}

public class UnknownOutcomeCancellationTests
{
    private static readonly HttpRetryConfig Config = new() { MaxAttempts = 4, BaseDelayMs = 60_000, MaxDelayMs = 60_000, RetryUnknownOutcome = true };

    [Fact]
    public async Task CancelDuringBackoff_AfterUnknownOutcome_IsOutcomeUnknown()
    {
        using var cts = new CancellationTokenSource();
        var clock = new InstrumentedFakeTimeProvider(DateTimeOffset.UnixEpoch);
        var attempts = 0;
        var task = HttpRetryExecutor.ExecuteWithRetryAsync<int>(
            () => { attempts++; throw new HttpSdkException("gw", 504); },
            Config, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, clock,
            CamundaRandomSource.Live, unknownOutcome: new UnknownOutcomePolicy("createProcessInstance", true), ct: cts.Token);
        await clock.WaitForTimersAsync(1);
        cts.Cancel();

        var ex = await Assert.ThrowsAsync<OutcomeUnknownException>(() => task);
        Assert.Equal(1, attempts);
        Assert.Equal(504, ex.Status);
        Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException);
    }

    [Fact]
    public async Task CancelDuringNextAttempt_AfterUnknownOutcome_IsOutcomeUnknown()
    {
        using var cts = new CancellationTokenSource();
        var attempts = 0;
        var task = HttpRetryExecutor.ExecuteWithRetryAsync<int>(
            async () =>
            {
                attempts++;
                if (attempts == 1)
                    throw new HttpSdkException("gw", 504);
                cts.Cancel();
                await Task.Delay(Timeout.Infinite, cts.Token);
                return 0;
            },
            new HttpRetryConfig { MaxAttempts = 4, BaseDelayMs = 0, MaxDelayMs = 0, RetryUnknownOutcome = true }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, TimeProvider.System,
            CamundaRandomSource.Live, unknownOutcome: new UnknownOutcomePolicy("createProcessInstance", true), ct: cts.Token);

        var ex = await Assert.ThrowsAsync<OutcomeUnknownException>(() => task);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task CancelWithoutUnknownOutcome_StaysCancellation()
    {
        using var cts = new CancellationTokenSource();
        var clock = new InstrumentedFakeTimeProvider(DateTimeOffset.UnixEpoch);
        var task = HttpRetryExecutor.ExecuteWithRetryAsync<int>(
            () => throw new HttpSdkException("busy", 503),
            Config, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, clock,
            CamundaRandomSource.Live, unknownOutcome: new UnknownOutcomePolicy("createProcessInstance", true), ct: cts.Token);
        await clock.WaitForTimersAsync(1);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Theory]
    [InlineData(504)]
    [InlineData(500)]
    public async Task CancelRacingFirstUnknownOutcome_IsOutcomeUnknown(int status)
    {
        using var cts = new CancellationTokenSource();
        var task = HttpRetryExecutor.ExecuteWithRetryAsync<int>(
            () => { cts.Cancel(); throw new HttpSdkException("err", status); },
            Config, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, TimeProvider.System,
            CamundaRandomSource.Live, unknownOutcome: new UnknownOutcomePolicy("createProcessInstance", false), ct: cts.Token);

        var ex = await Assert.ThrowsAsync<OutcomeUnknownException>(() => task);
        Assert.Equal(status, ex.Status);
    }

    [Fact]
    public async Task OptedInRetries_StopAtKernelHardLimit()
    {
        var attempts = 0;
        var task = HttpRetryExecutor.ExecuteWithRetryAsync<int>(
            () => { attempts++; throw new HttpSdkException("err", 500); },
            new HttpRetryConfig { MaxAttempts = 150, BaseDelayMs = 0, MaxDelayMs = 0, RetryUnknownOutcome = true },
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, TimeProvider.System,
            CamundaRandomSource.Live, unknownOutcome: new UnknownOutcomePolicy("createProcessInstance", true));

        await Assert.ThrowsAsync<OutcomeUnknownException>(() => task);
        Assert.Equal(100, attempts);
    }
}

/// <summary>
/// #717: what a failure tells the unknown-outcome classification — a failure raised before the
/// send stays retryable, and a status carried by any exception type reaches OutcomeUnknownException.
/// </summary>
public class UnknownOutcomeClassificationTests
{
    private static readonly HttpRetryConfig Config = new() { MaxAttempts = 3, BaseDelayMs = 0, MaxDelayMs = 0 };

    private static Task<int> Run(Func<Exception> fail, int failures, out Func<int> attempts)
    {
        var n = 0;
        attempts = () => n;
        return HttpRetryExecutor.ExecuteWithRetryAsync<int>(
            () => ++n <= failures ? throw fail() : Task.FromResult(42),
            Config, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, TimeProvider.System,
            CamundaRandomSource.Live, unknownOutcome: new UnknownOutcomePolicy("createProcessInstance", false));
    }

    private static Exception Marked(Exception ex)
    {
        ex.Data["Camunda.Sdk.RequestNotSent"] = true;
        return ex;
    }

    public static TheoryData<string> PreSendFailures => new() { "timeout", "wrapped-timeout", "transport" };

    private static Exception PreSend(string kind) => kind switch
    {
        "timeout" => Marked(new OperationCanceledException("lock wait")),
        // HttpClient's own timeout wraps the handler's exception: TaskCanceled -> Timeout -> original.
        "wrapped-timeout" => new TaskCanceledException("timeout",
            new TimeoutException("t", Marked(new OperationCanceledException("lock wait")))),
        _ => Marked(new HttpRequestException("token fetch failed")),
    };

    [Theory]
    [MemberData(nameof(PreSendFailures))]
    public async Task FailureMarkedBeforeSend_IsRetried(string kind)
    {
        var result = await Run(() => PreSend(kind), 1, out var attempts);
        Assert.Equal(42, result);
        Assert.Equal(2, attempts());
    }

    [Fact]
    public async Task UnmarkedTimeout_IsOutcomeUnknown()
    {
        var task = Run(() => new OperationCanceledException("timeout"), 1, out var attempts);
        await Assert.ThrowsAsync<OutcomeUnknownException>(() => task);
        Assert.Equal(1, attempts());
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task HttpRequestExceptionStatus_ReachesOutcomeUnknown(HttpStatusCode status)
    {
        var task = Run(() => new HttpRequestException("bad", null, status), 1, out _);
        var ex = await Assert.ThrowsAsync<OutcomeUnknownException>(() => task);
        Assert.Equal((int)status, ex.Status);
    }
}
