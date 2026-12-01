namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Cross-client timeout changes vs. local deadline ordering (#611). Another client may shorten a
/// job's timeout; the server then re-activates the job with an earlier deadline than the one this
/// client still holds locally for the previous activation. Local deadline ordering must defer to
/// the server: a command carrying the current lease token is never blocked locally.
///
/// <para>Class-of-defect scope: for every settling command shape, an activation ordered behind
/// a live one by deadline alone is never refused locally when its command carries its own lease
/// token; and once the server is sent such a command, the stale local ordering is refreshed so it
/// no longer outranks later activations.</para>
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

        // Refresh: the stale local deadline no longer outranks a later activation.
        var third = JobCommandLedger.Register("1", Start + 200_000, registry, Start + 150_000, "lease-3");
        Assert.False(third.Lost);
        Assert.Same(third, registry["1"]);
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
}
