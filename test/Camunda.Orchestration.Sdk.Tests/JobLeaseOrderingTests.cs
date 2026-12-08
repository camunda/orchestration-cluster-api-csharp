using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Time.Testing;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Timeout-update ordering and lease races (#609). Timeout and heartbeat updates are keyed to
/// one activation (job key + lease token), and activations are ordered by their lease epoch (the
/// deadline the server issued at activation), never by the order their responses arrive in.
///
/// <para>Class-of-defect scope: a stale activation (older epoch) never supersedes a newer one,
/// whatever its token or arrival order; and a timeout update never extends a lease once the
/// lease is settled, whether its response interleaves with the settlement or it is sent after
/// it, fenced or not.</para>
/// </summary>
public class JobLeaseOrderingTests
{
    private const long Start = 1_000_000_000_000;

    private static JobCommandAttempt Attempt(string jobKey, bool fenced) => new() { JobKey = jobKey, Fenced = fenced };

    [Theory]
    [InlineData("lease-old", "lease-new")]
    [InlineData(null, null)]
    public void Older_epoch_activation_arriving_late_does_not_supersede_the_newer_one(string? oldToken, string? newToken)
    {
        var registry = JobCommandLedger.NewRegistry();
        // The newer activation (later epoch) is processed first; the delayed response of the
        // older activation, still within its local deadline, is processed after it.
        var newer = JobCommandLedger.Register("1", Start + 600_000, registry, Start, newToken);
        var older = JobCommandLedger.Register("1", Start + 300_000, registry, Start, oldToken);

        // With its own distinct lease token the older one is deferred to the server (#611):
        // not lost, but only its own token-fenced commands may be sent.
        var deferred = oldToken is not null && oldToken != newToken;
        Assert.Equal(!deferred, older.Lost);
        Assert.Equal(deferred, older.DeferredToServer(Start));
        Assert.False(newer.Lost);
        Assert.Same(newer, registry["1"]);
        if (newToken is not null)
            Assert.Same(newer, JobCommandLedger.ForUpdate("1", newToken, registry));
        if (oldToken is not null)
            Assert.NotSame(newer, JobCommandLedger.ForUpdate("1", oldToken, registry));
        using (JobCommandLedger.Enter(older))
            Assert.Throws<JobLeaseLostException>(() => JobCommandLedger.RecordSent("1", Attempt("1", false), Start));
        using (JobCommandLedger.Enter(newer))
            JobCommandLedger.RecordSent("1", Attempt("1", true), Start);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Timeout_update_in_flight_that_extends_keeps_stale_activation_protection(bool sent)
    {
        var registry = JobCommandLedger.NewRegistry();
        var newer = JobCommandLedger.Register("1", Start + 600_000, registry, Start, "lease-new");
        // A heartbeat extending the newer lease is in flight (sent or not yet sent).
        var update = newer.BeginUpdate(900_000);
        if (sent)
            update.MarkSent(Start);
        var older = JobCommandLedger.Register("1", Start + 300_000, registry, Start, "lease-old");
        Assert.True(older.DeferredToServer(Start));
        Assert.False(newer.Lost);
        Assert.Same(newer, registry["1"]);
        newer.CompleteUpdate(update, applied: true);
    }

    [Fact]
    public void Out_of_context_fenced_settlement_releases_the_activation_for_reactivation()
    {
        var registry = JobCommandLedger.NewRegistry();
        var a = JobCommandLedger.Register("1", Start + 600_000, registry, Start, "lease-a");
        // Sent from outside A's ambient context, carrying A's lease token.
        JobCommandLedger.RecordSent("1", Attempt("1", true), Start, "lease-a", registry);
        Assert.True(a.CommandSent);
        var now = Start + 20_000;
        var b = JobCommandLedger.Register("1", now + 30_000, registry, now, "lease-b");
        Assert.False(b.Lost);
        Assert.Same(b, registry["1"]);
    }

    [Theory]
    [InlineData("lease-a")]
    [InlineData(null)]
    public void Out_of_context_command_targets_only_an_activation_it_actually_settles(string? token)
    {
        // A ledger that this command does not settle (already settled, or lost) must not be
        // returned as its confirmation target, or a later command would confirm it.
        var registry = JobCommandLedger.NewRegistry();
        var a = JobCommandLedger.Register("1", Start + 600_000, registry, Start, token);
        Assert.Same(a, JobCommandLedger.RecordSent("1", Attempt("1", token is not null), Start, token, registry));
        Assert.Null(JobCommandLedger.RecordSent("1", Attempt("1", token is not null), Start, token, registry));
    }

    [Fact]
    public void Lease_token_is_read_from_every_settling_command()
    {
        var token = JobLeaseToken.AssumeExists("lease-a");
        Assert.Equal("lease-a", JobCommandAttempt.LeaseToken(new JobCompletionRequest { JobLeaseToken = token }));
        Assert.Equal("lease-a", JobCommandAttempt.LeaseToken(new JobFailRequest { JobLeaseToken = token }));
        Assert.Equal("lease-a", JobCommandAttempt.LeaseToken(new JobErrorRequest { ErrorCode = "e", JobLeaseToken = token }));
        Assert.Null(JobCommandAttempt.LeaseToken(new JobCompletionRequest()));
    }

    [Fact]
    public void Out_of_context_settlement_with_another_token_does_not_touch_the_activation()
    {
        var registry = JobCommandLedger.NewRegistry();
        var a = JobCommandLedger.Register("1", Start + 600_000, registry, Start, "lease-a");
        JobCommandLedger.RecordSent("1", Attempt("1", true), Start, "lease-other", registry);
        Assert.False(a.CommandSent);
    }

    [Fact]
    public void Out_of_context_tokenless_command_does_not_settle_a_token_bearing_activation()
    {
        // The server rejects a tokenless command against a leased activation.
        var registry = JobCommandLedger.NewRegistry();
        var a = JobCommandLedger.Register("1", Start + 600_000, registry, Start, "lease-a");
        JobCommandLedger.RecordSent("1", Attempt("1", false), Start, null, registry);
        Assert.False(a.CommandSent);
        using (JobCommandLedger.Enter(a))
            JobCommandLedger.RecordSent("1", Attempt("1", true), Start, "lease-a", registry);
        Assert.True(a.CommandSent);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "lease-a")]
    [InlineData(true, null)]
    public void Tokenless_failure_releases_the_activation_so_a_reactivation_can_complete(bool inContext, string? activationToken)
    {
        var registry = JobCommandLedger.NewRegistry();
        var a = JobCommandLedger.Register("1", Start + 600_000, registry, Start, activationToken);
        // A tokenless fail (retries left): the server may make the job activatable again.
        if (inContext)
        {
            using (JobCommandLedger.Enter(a))
                JobCommandLedger.RecordSent("1", Attempt("1", false), Start, null, registry);
        }
        else
        {
            JobCommandLedger.RecordSent("1", Attempt("1", false), Start, null, registry);
        }
        Assert.True(a.CommandSent);
        // Re-activation with a shorter timeout (earlier epoch than A's).
        var now = Start + 20_000;
        var b = JobCommandLedger.Register("1", now + 30_000, registry, now, "lease-b");
        Assert.False(b.Lost);
        Assert.Same(b, registry["1"]);
        using (JobCommandLedger.Enter(b))
            JobCommandLedger.RecordSent("1", Attempt("1", true), now, "lease-b", registry);
        Assert.True(b.CommandSent);
    }

    [Fact]
    public void Newer_epoch_activation_supersedes_the_older_one()
    {
        var registry = JobCommandLedger.NewRegistry();
        var older = JobCommandLedger.Register("1", Start + 300_000, registry, Start, "lease-old");
        var newer = JobCommandLedger.Register("1", Start + 600_000, registry, Start, "lease-new");
        Assert.Same(newer, registry["1"]);
        // Deadline order alone cannot prove the older lease lost (#611: another client may have
        // changed a timeout), so a leased older activation is deferred to the server: only
        // commands fenced by its own token may still be sent.
        Assert.True(older.DeferredToServer(Start));
        using (JobCommandLedger.Enter(older))
            Assert.Throws<JobLeaseLostException>(() => JobCommandLedger.RecordSent("1",
                new JobCommandAttempt { JobKey = "1", Fenced = false }, Start + 1, null, registry));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shorter_timeout_reactivation_supersedes_a_live_activation_whose_timeout_was_shortened(bool responsePending)
    {
        var registry = JobCommandLedger.NewRegistry();
        var a = JobCommandLedger.Register("1", Start + 600_000, registry, Start, "lease-a");
        // A shortens its timeout to 10s; the server recomputes the deadline as now + timeout.
        var update = a.BeginUpdate(10_000);
        update.MarkSent(Start);
        if (!responsePending)
            a.CompleteUpdate(update, applied: true);
        var now = Start + 20_000;
        var b = JobCommandLedger.Register("1", now + 30_000, registry, now, "lease-b");
        Assert.False(b.Lost);
        // With its shortening confirmed, A's lease is known lost; while the response is
        // pending it is deferred to the server instead (#611).
        Assert.Equal(!responsePending, a.Lost);
        Assert.Equal(responsePending, a.DeferredToServer(now));
        Assert.Same(b, registry["1"]);
        if (responsePending)
            a.CompleteUpdate(update, applied: true);
        using (JobCommandLedger.Enter(b))
            JobCommandLedger.RecordSent("1", Attempt("1", true), now);
    }

    [Theory]
    [InlineData("settled")]
    [InlineData("expired")]
    [InlineData("superseded")]
    public void Shorter_timeout_reactivation_supersedes_a_live_activation_that_no_longer_holds_the_lease(string oldState)
    {
        var registry = JobCommandLedger.NewRegistry();
        // Worker A activates with a long timeout; worker B re-activates later with a short one,
        // so B's epoch (deadline) is earlier than A's although B is the newer activation.
        var a = JobCommandLedger.Register("1", Start + 600_000, registry, Start, "lease-a");
        var now = Start + 60_000;
        switch (oldState)
        {
            case "settled":
                using (JobCommandLedger.Enter(a))
                    JobCommandLedger.RecordSent("1", Attempt("1", true), Start + 1);
                break;
            case "expired":
                a.Expire();
                break;
            case "superseded":
                a.Supersede();
                break;
        }
        var b = JobCommandLedger.Register("1", now + 30_000, registry, now, "lease-b");

        Assert.False(b.Lost);
        Assert.Same(b, registry["1"]);
        Assert.Same(b, JobCommandLedger.ForUpdate("1", "lease-b", registry));
        using (JobCommandLedger.Enter(b))
            JobCommandLedger.RecordSent("1", Attempt("1", true), now);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Timeout_response_after_settlement_does_not_extend_the_lease(bool applied, bool overlapping)
    {
        var a = JobCommandLedger.Register("1", Start + 10_000, null, Start, "lease-a");
        using var _ = JobCommandLedger.Enter(a);
        var update = a.BeginUpdate(600_000, fenced: true);
        var other = overlapping ? a.BeginUpdate(900_000, fenced: true) : null;
        update.MarkSent(Start);
        other?.MarkSent(Start);
        // The settlement is sent while the update is on the wire.
        JobCommandLedger.RecordSent("1", Attempt("1", true), Start + 1);
        a.CompleteUpdate(update, applied);
        if (other is not null)
            a.CompleteUpdate(other, applied);
        Assert.Equal(Start + 10_000, a.DeadlineMs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Timeout_update_sent_after_settlement_is_detached(bool fenced)
    {
        var a = JobCommandLedger.Register("1", Start + 10_000, null, Start, "lease-a");
        using var _ = JobCommandLedger.Enter(a);
        JobCommandLedger.RecordSent("1", Attempt("1", true), Start);
        var update = a.BeginUpdate(600_000, fenced);
        if (fenced)
        {
            update.MarkSent(Start + 1);
            a.CompleteUpdate(update, applied: true);
        }
        else
        {
            Assert.Throws<JobLeaseLostException>(() => update.MarkSent(Start + 1));
        }
        Assert.Equal(Start + 10_000, a.DeadlineMs);
    }

    /// <summary>Holds PATCH responses until released; records every request path.</summary>
    private sealed class GatedHandler : HttpMessageHandler
    {
        public TaskCompletionSource PatchSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleasePatch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> Wire { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Wire.Enqueue($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (request.Method == HttpMethod.Patch)
            {
                PatchSent.TrySetResult();
                await ReleasePatch.Task.WaitAsync(ct);
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    [Fact]
    public async Task Interleaved_timeout_response_and_settlement_keep_the_activation_deadline()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(Start));
        var http = new GatedHandler();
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
        var ledger = JobCommandLedger.Register("1", Start + 10_000, client.LiveActivations, Start, "lease-a");
        using (JobCommandLedger.Enter(ledger, client.LiveActivations))
        {
            var update = client.UpdateJobAsync(JobKey.AssumeExists("1"), new JobUpdateRequest
            {
                Changeset = new JobChangeset { Timeout = 600_000 },
                JobLeaseToken = JobLeaseToken.AssumeExists("lease-a"),
            });
            // Deterministic interleaving: the update is on the wire before the settlement is sent,
            // and its response arrives only after the settlement completed.
            await http.PatchSent.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await client.CompleteJobAsync(JobKey.AssumeExists("1"), new JobCompletionRequest
            {
                JobLeaseToken = JobLeaseToken.AssumeExists("lease-a"),
            });
            http.ReleasePatch.TrySetResult();
            await update.WaitAsync(TimeSpan.FromSeconds(30));
        }
        Assert.Equal(Start + 10_000, ledger.DeadlineMs);
        Assert.Equal(["PATCH /v2/jobs/1", "POST /v2/jobs/1/completion"], http.Wire.ToArray());
    }
}
