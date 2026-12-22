using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// A call the transport pool rejects locally was never sent (contract decision
/// transport.pool-rejected-command, #796). A terminal job command (complete, fail, throw
/// error) is retried with the contract backoff while the retry is still sent before the job's
/// lease deadline, so a pending activation long poll holding the pool cannot make a finished
/// handler's command fail unsent; an ordinary request keeps fail-fast semantics.
/// </summary>
public class TransportPoolRejectedJobCommandTests
{
    private const int BaseDelayMs = 100;

    /// <summary>The first request is held until released (a pending long poll); later ones answer at once.</summary>
    private sealed class HoldFirstHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _seen;

        public int Seen => Volatile.Read(ref _seen);
        public Task FirstSeen => _firstSeen.Task;
        public void Release() => _release.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _seen) == 1)
            {
                _firstSeen.TrySetResult();
                await _release.Task.WaitAsync(ct);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>Counts the retries the executor schedules (its debug log line).</summary>
    private sealed class RetrySignal : ILoggerFactory, ILoggerProvider, ILogger
    {
        private readonly object _lock = new();
        private readonly List<(int Count, TaskCompletionSource Done)> _waiters = [];
        private int _retries;

        public int Retries
        {
            get
            {
                lock (_lock)
                    return _retries;
            }
        }

        /// <summary>Completes once at least <paramref name="count"/> retries were scheduled.</summary>
        public Task Reached(int count)
        {
            lock (_lock)
            {
                if (_retries >= count)
                    return Task.CompletedTask;
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((count, done));
                return done.Task;
            }
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!formatter(state, exception).StartsWith("Retry attempt", StringComparison.Ordinal))
                return;
            lock (_lock)
            {
                _retries++;
                foreach (var w in _waiters.Where(w => w.Count <= _retries).ToList())
                {
                    _waiters.Remove(w);
                    w.Done.TrySetResult();
                }
            }
        }

        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;
        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
    }

    private static CamundaClient Client(HttpMessageHandler handler, FakeTimeProvider clock, RetrySignal log) =>
        new(new CamundaOptions
        {
            Config = new Dictionary<string, string>
            {
                ["CAMUNDA_REST_ADDRESS"] = "https://mock.local",
                ["CAMUNDA_SDK_BACKPRESSURE_PROFILE"] = "LEGACY",
                ["CAMUNDA_SDK_HTTP_RETRY_MAX_ATTEMPTS"] = "1",
                ["CAMUNDA_SDK_HTTP_RETRY_BASE_DELAY_MS"] = BaseDelayMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["CAMUNDA_SDK_HTTP_RETRY_MAX_DELAY_MS"] = "2000",
                ["CAMUNDA_SDK_HTTP_MAX_IN_FLIGHT"] = "1",
                ["CAMUNDA_SDK_HTTP_OVERFLOW"] = "FAIL_FAST",
            },
            HttpMessageHandler = handler,
            TimeProvider = clock,
            LoggerFactory = log,
            RandomSource = new FixedRandom(),
        });

    private sealed class FixedRandom : IRandomSource
    {
        public double NextDouble() => 0.5; // no jitter
    }

    public static IEnumerable<object[]> Commands() => [["completion"], ["failure"], ["error"]];

    private static Task Invoke(CamundaClient client, string command) => command switch
    {
        "completion" => client.CompleteJobAsync(JobKey.AssumeExists("1"), new JobCompletionRequest()),
        "failure" => client.FailJobAsync(JobKey.AssumeExists("1"), new JobFailRequest { Retries = 1 }),
        "error" => client.ThrowJobErrorAsync(JobKey.AssumeExists("1"), new JobErrorRequest { ErrorCode = "E" }),
        _ => throw new ArgumentOutOfRangeException(nameof(command)),
    };

    private static IDisposable Lease(FakeTimeProvider clock, long remainingMs) =>
        JobCommandScope.Enter(clock.GetUtcNow().ToUnixTimeMilliseconds() + remainingMs,
            new JobCommandRetrySettings(UnfencedJobCommandRetry.Off, 0));

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task Job_command_rejected_by_full_pool_is_retried_and_sent_once_a_slot_frees(string command)
    {
        var clock = new FakeTimeProvider();
        var log = new RetrySignal();
        var handler = new HoldFirstHandler();
        using var client = Client(handler, clock, log);
        var longPoll = client.GetTopologyAsync();
        await handler.FirstSeen;

        Task call;
        using (Lease(clock, 60_000))
            call = Invoke(client, command);

        // Rejected (never sent), retry scheduled; still rejected after the first backoff.
        await log.Reached(1).WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromMilliseconds(BaseDelayMs));
        await log.Reached(2).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, handler.Seen);
        Assert.False(call.IsCompleted);

        handler.Release();
        await longPoll;
        clock.Advance(TimeSpan.FromMilliseconds(2 * BaseDelayMs));
        await call.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, handler.Seen);
        Assert.Equal(0, client.Pool.InFlight);
    }

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task Job_command_rejected_until_its_lease_deadline_fails_unsent(string command)
    {
        var clock = new FakeTimeProvider();
        var log = new RetrySignal();
        var handler = new HoldFirstHandler();
        using var client = Client(handler, clock, log);
        var longPoll = client.GetTopologyAsync();
        await handler.FirstSeen;

        // 250 ms of lease: retries after 100 and 200 ms (cumulative 100, 300 would be past it).
        Task call;
        using (Lease(clock, 250))
            call = Invoke(client, command);
        await log.Reached(1).WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromMilliseconds(BaseDelayMs));

        await Assert.ThrowsAsync<TransportPoolExhaustedException>(() => call.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, log.Retries);
        Assert.Equal(1, handler.Seen);

        handler.Release();
        await longPoll;
    }

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task Job_command_without_a_known_lease_deadline_is_not_retried(string command)
    {
        var clock = new FakeTimeProvider();
        var log = new RetrySignal();
        var handler = new HoldFirstHandler();
        using var client = Client(handler, clock, log);
        var longPoll = client.GetTopologyAsync();
        await handler.FirstSeen;

        await Assert.ThrowsAsync<TransportPoolExhaustedException>(() => Invoke(client, command));
        Assert.Equal(0, log.Retries);

        handler.Release();
        await longPoll;
    }

    [Fact]
    public async Task Ordinary_request_rejected_by_full_pool_fails_fast()
    {
        var clock = new FakeTimeProvider();
        var log = new RetrySignal();
        var handler = new HoldFirstHandler();
        using var client = Client(handler, clock, log);
        var longPoll = client.GetTopologyAsync();
        await handler.FirstSeen;

        // Even inside a job's lease scope, an ordinary request is not retried.
        using (Lease(clock, 60_000))
            await Assert.ThrowsAsync<TransportPoolExhaustedException>(() => client.GetTopologyAsync());
        Assert.Equal(0, log.Retries);
        Assert.Equal(1, handler.Seen);

        handler.Release();
        await longPoll;
    }
}
