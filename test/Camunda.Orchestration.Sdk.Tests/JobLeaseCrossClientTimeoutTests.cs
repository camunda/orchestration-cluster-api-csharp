namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Cross-client timeout changes vs. local deadline ordering (#611). Another client may shorten a
/// job's timeout; the server then re-activates the job with an earlier deadline than the one this
/// client still holds locally for the previous activation. Local deadline ordering must defer to
/// the server: a command carrying the current lease token is never blocked locally.
///
/// <para>Class-of-defect scope: for every settling command shape, an activation ordered behind
/// a live one by deadline alone is never refused locally when its command carries its own lease
/// token, whatever lease mode the previous activation used; sending it never revokes the live
/// activation (only the server knows which token is current); and a deferred activation keeps
/// its own lease for timeout updates and out-of-context settlement.</para>
/// </summary>
public class JobLeaseCrossClientTimeoutTests
{
    private const long Start = 1_000_000_000_000;

    private static JobCommandAttempt Attempt(string jobKey, bool fenced) => new() { JobKey = jobKey, Fenced = fenced };

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Fenced_command_of_reactivation_after_cross_client_shortening_is_not_blocked(int retries)
    {
        var registry = JobCommandLedger.NewRegistry();
        // Activated with a 10-minute lease; another client shortened it to 1 minute, and the
        // server re-activated the job (new token, 5-minute lease, earlier than the stale local one).
        var original = JobCommandLedger.Register("1", Start + 600_000, registry, Start, "lease-1");
        var reactivation = JobCommandLedger.Register("1", Start + 300_000, registry, Start + 90_000, "lease-2");
        Assert.True(reactivation.DeferredToServer(Start + 90_000));

        var attempt = Attempt("1", fenced: true);
        using (JobCommandLedger.Enter(reactivation))
        {
            for (var i = 0; i < retries; i++)
                JobCommandLedger.RecordSent("1", attempt, Start + 100_000 + i, "lease-2", registry);
            // A different command after settlement is still refused (settle once).
            Assert.Throws<InvalidOperationException>(() =>
                JobCommandLedger.RecordSent("1", Attempt("1", true), Start + 100_000, "lease-2", registry));
        }
        Assert.True(reactivation.CommandSent);

        // The original activation is not revoked by an unconfirmed deferred command.
        Assert.Same(original, registry["1"]);
        Assert.False(original.IsLost(Start + 100_000));
    }

    [Fact]
    public void Deferred_command_does_not_revoke_live_activation_for_later_delayed_activations()
    {
        var registry = JobCommandLedger.NewRegistry();
        var current = JobCommandLedger.Register("1", Start + 600_000, registry, Start, "lease-a");
        var delayedB = JobCommandLedger.Register("1", Start + 300_000, registry, Start, "lease-b");
        using (JobCommandLedger.Enter(delayedB))
            JobCommandLedger.RecordSent("1", Attempt("1", true), Start + 1, "lease-b", registry);

        // Another delayed activation does not supersede the live one either.
        var delayedC = JobCommandLedger.Register("1", Start + 200_000, registry, Start + 2, "lease-c");
        Assert.True(delayedC.DeferredToServer(Start + 2));
        Assert.Same(current, registry["1"]);

        using (JobCommandLedger.Enter(current))
            JobCommandLedger.RecordSent("1", Attempt("1", true), Start + 3, "lease-a", registry);
        Assert.True(current.CommandSent);
    }

    [Theory]
    [InlineData("lease-1")]
    [InlineData(null)]
    public void Out_of_context_update_with_deferred_token_targets_deferred_activation(string? liveToken)
    {
        var registry = JobCommandLedger.NewRegistry();
        var live = JobCommandLedger.Register("1", Start + 600_000, registry, Start, liveToken);
        var reactivation = JobCommandLedger.Register("1", Start + 300_000, registry, Start, "lease-2");
        Assert.Same(reactivation, JobCommandLedger.ForUpdate("1", "lease-2", registry));
        Assert.Same(live, JobCommandLedger.ForUpdate("1", liveToken, registry));
    }

    [Fact]
    public void Leased_reactivation_after_tokenless_activation_is_deferred()
    {
        var registry = JobCommandLedger.NewRegistry();
        JobCommandLedger.Register("1", Start + 600_000, registry, Start);
        var reactivation = JobCommandLedger.Register("1", Start + 300_000, registry, Start, "lease-2");
        Assert.True(reactivation.DeferredToServer(Start));
        using (JobCommandLedger.Enter(reactivation))
            JobCommandLedger.RecordSent("1", Attempt("1", true), Start + 1, "lease-2", registry);
        Assert.True(reactivation.CommandSent);
    }

    [Fact]
    public void Deferred_activation_tracks_its_own_fenced_timeout_updates()
    {
        var registry = JobCommandLedger.NewRegistry();
        JobCommandLedger.Register("1", Start + 600_000, registry, Start, "lease-1");
        var reactivation = JobCommandLedger.Register("1", Start + 300_000, registry, Start, "lease-2");
        using (JobCommandLedger.Enter(reactivation))
        {
            Assert.Same(reactivation, JobCommandLedger.ForUpdate("1", "lease-2", registry));
            var update = reactivation.BeginUpdate(600_000, fenced: true);
            update.MarkSent(Start + 200_000);
            reactivation.CompleteUpdate(update, applied: true);
            Assert.Equal(Start + 800_000, reactivation.DeadlineMs);

            // Unfenced updates are still refused for a deferred activation.
            var unfenced = reactivation.BeginUpdate(600_000);
            Assert.Throws<JobLeaseLostException>(() => unfenced.MarkSent(Start + 200_000));

            // Complete after the original deadline, within the extended lease.
            JobCommandLedger.RecordSent("1", Attempt("1", true), Start + 400_000, "lease-2", registry);
        }
        Assert.True(reactivation.CommandSent);
    }

    [Theory]
    [InlineData("lease-1")]
    [InlineData(null)]
    public void Deferred_activation_is_settled_by_out_of_context_command_with_its_token(string? liveToken)
    {
        var registry = JobCommandLedger.NewRegistry();
        var original = JobCommandLedger.Register("1", Start + 600_000, registry, Start, liveToken);
        var reactivation = JobCommandLedger.Register("1", Start + 300_000, registry, Start, "lease-2");
        // Another async consumer, outside the ambient context.
        JobCommandLedger.RecordSent("1", Attempt("1", true), Start + 1, "lease-2", registry);
        Assert.True(reactivation.CommandSent);
        Assert.False(reactivation.DeferredToServer(Start + 2));
        Assert.False(original.CommandSent);
        using (JobCommandLedger.Enter(reactivation, registry))
            Assert.Equal(2, registry.Count);
        // Disposing unpublishes the deferred activation too.
        Assert.Single(registry);
    }

    [Fact]
    public void Deferred_activation_still_refuses_unfenced_or_foreign_token_or_expired_commands()
    {
        var registry = JobCommandLedger.NewRegistry();
        JobCommandLedger.Register("1", Start + 600_000, registry, Start, "lease-1");
        var reactivation = JobCommandLedger.Register("1", Start + 300_000, registry, Start, "lease-2");

        using (JobCommandLedger.Enter(reactivation))
        {
            Assert.Throws<JobLeaseLostException>(() =>
                JobCommandLedger.RecordSent("1", Attempt("1", false), Start, null, registry));
            Assert.Throws<JobLeaseLostException>(() =>
                JobCommandLedger.RecordSent("1", Attempt("1", true), Start, "lease-1", registry));
            Assert.Throws<JobLeaseLostException>(() =>
                JobCommandLedger.RecordSent("1", Attempt("1", true), Start + 300_000, "lease-2", registry));
        }
        Assert.False(reactivation.DeferredToServer(Start + 300_000));
    }

    [Fact]
    public void Tokenless_late_activation_is_not_deferred()
    {
        var registry = JobCommandLedger.NewRegistry();
        JobCommandLedger.Register("1", Start + 600_000, registry, Start);
        var older = JobCommandLedger.Register("1", Start + 300_000, registry, Start);
        Assert.True(older.Lost);
        Assert.False(older.DeferredToServer(Start));
    }

    [Theory]
    [InlineData("lease-2")]
    [InlineData(null)]
    public void Delayed_higher_deadline_activation_does_not_revoke_valid_reactivation(string? delayedToken)
    {
        var registry = JobCommandLedger.NewRegistry();
        // The valid re-activation (5-minute lease) registers first; the delayed response of the
        // original activation (10-minute lease) arrives afterwards with a later deadline.
        var reactivation = JobCommandLedger.Register("1", Start + 300_000, registry, Start + 90_000, "lease-3");
        var delayed = JobCommandLedger.Register("1", Start + 600_000, registry, Start + 90_001, delayedToken);
        Assert.Same(delayed, registry["1"]);
        Assert.True(reactivation.DeferredToServer(Start + 90_002));

        using (JobCommandLedger.Enter(reactivation, registry))
        {
            Assert.Throws<JobLeaseLostException>(() =>
                JobCommandLedger.RecordSent("1", Attempt("1", false), Start + 100_000, null, registry));
            JobCommandLedger.RecordSent("1", Attempt("1", true), Start + 100_000, "lease-3", registry);
        }
        Assert.True(reactivation.CommandSent);
        Assert.Single(registry);
    }

    [Fact]
    public void Tokenless_live_activation_is_still_superseded_by_newer_epoch()
    {
        var registry = JobCommandLedger.NewRegistry();
        var old = JobCommandLedger.Register("1", Start + 300_000, registry, Start);
        JobCommandLedger.Register("1", Start + 600_000, registry, Start + 1, "lease-2");
        Assert.True(old.IsLost(Start + 2));
        Assert.False(old.DeferredToServer(Start + 2));
    }

    [Fact]
    public void Refused_overlapping_update_does_not_leave_stale_group_minimum()
    {
        var registry = JobCommandLedger.NewRegistry();
        JobCommandLedger.Register("1", Start + 600_000, registry, Start, "lease-1");
        var reactivation = JobCommandLedger.Register("1", Start + 300_000, registry, Start, "lease-2");

        // A fenced shortening overlaps an unfenced update; the shortening finishes first, then
        // the unfenced one is refused at the transport and completed by the sender.
        var shorten = reactivation.BeginUpdate(60_000, fenced: true);
        var unfenced = reactivation.BeginUpdate(600_000);
        shorten.MarkSent(Start + 1_000);
        reactivation.CompleteUpdate(shorten, applied: true);
        Assert.Throws<JobLeaseLostException>(() => unfenced.MarkSent(Start + 2_000));
        reactivation.CompleteUpdate(unfenced, applied: false);
        Assert.Equal(Start + 61_000, reactivation.DeadlineMs);

        // A later, non-overlapping extension is not clamped to the old group minimum.
        var extend = reactivation.BeginUpdate(600_000, fenced: true);
        extend.MarkSent(Start + 10_000);
        reactivation.CompleteUpdate(extend, applied: true);
        Assert.Equal(Start + 610_000, reactivation.DeadlineMs);
    }

    /// <summary>
    /// Registration races a timeout extension (#611): an update carrying the lease token of an
    /// activation not registered yet must be a no-op locally (it must not move another
    /// activation's deadline, whatever that one's lease mode), and once the activation is
    /// registered its token-fenced extension and completion go through.
    /// </summary>
    [Theory]
    [InlineData(null, 300_000L)]
    [InlineData(null, 900_000L)]
    [InlineData("lease-1", 300_000L)]
    [InlineData("lease-1", 900_000L)]
    public void Extension_racing_registration_never_blocks_token_fenced_completion(string? liveToken, long newDeadline)
    {
        var registry = JobCommandLedger.NewRegistry();
        var live = JobCommandLedger.Register("1", Start + 600_000, registry, Start, liveToken);

        // The extension for the new lease arrives before its activation is registered.
        Assert.Null(JobCommandLedger.ForUpdate("1", "lease-2", registry));
        Assert.Equal(Start + 600_000, live.DeadlineMs);

        var reactivation = JobCommandLedger.Register("1", Start + newDeadline, registry, Start + 1, "lease-2");
        var target = JobCommandLedger.ForUpdate("1", "lease-2", registry);
        Assert.Same(reactivation, target);
        var update = target!.BeginUpdate(1_200_000, fenced: true);
        update.MarkSent(Start + 2);
        target.CompleteUpdate(update, applied: true);

        using (JobCommandLedger.Enter(reactivation))
            JobCommandLedger.RecordSent("1", Attempt("1", true), Start + 3, "lease-2", registry);
        Assert.True(reactivation.CommandSent);
        Assert.Equal(Start + 600_000, live.DeadlineMs);
    }
}
