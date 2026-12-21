namespace Camunda.Orchestration.Sdk;

/// <summary>
/// A one-shot admission check run at the transport boundary: after authentication (which can
/// wait on a shared token refresh) and immediately before the request reaches the wire.
/// Checking any earlier lets callers that were delayed by the same refresh claim admission in
/// successive windows and then send together once it completes (activate.auth-backoff).
/// </summary>
internal static class TransportAdmission
{
    private sealed class Gate(Func<bool> admit, Func<bool>? available)
    {
        public Func<bool>? Admit = admit;
        public readonly Func<bool>? Available = available;
    }

    private static readonly AsyncLocal<Gate?> Current = new();

    /// <summary>
    /// Installs <paramref name="admit"/> for the current async flow; the returned handle removes it.
    /// <paramref name="available"/>, when given, answers whether <paramref name="admit"/> would
    /// succeed now without claiming it; it gates credential acquisition (see
    /// <see cref="EnsureMayAcquireCredentials"/>).
    /// </summary>
    public static IDisposable Install(Func<bool> admit, Func<bool>? available = null)
    {
        var previous = Current.Value;
        Current.Value = new Gate(admit, available);
        return new Restore(previous);
    }

    /// <summary>
    /// Runs the installed check once (later sends in the same flow are not re-gated) and throws
    /// <see cref="CamundaClient.SendNotAdmittedException"/> when it refuses the send.
    /// </summary>
    public static void EnsureAdmittedAtTransport()
    {
        var gate = Current.Value;
        var admit = gate is null ? null : Interlocked.Exchange(ref gate.Admit, null);
        if (admit is not null && !admit())
            throw new CamundaClient.SendNotAdmittedException();
    }

    /// <summary>
    /// Refuses the send before credential acquisition (e.g. an OAuth token fetch) when the
    /// installed check would refuse it now, so a held caller does not reach the token endpoint.
    /// Does not claim admission.
    /// </summary>
    public static void EnsureMayAcquireCredentials()
    {
        var gate = Current.Value;
        if (gate is { Admit: not null, Available: { } available } && !available())
            throw new CamundaClient.SendNotAdmittedException();
    }

    /// <summary>
    /// Credential acquisition failed: the attempt still counts as the gated send (it reached the
    /// token endpoint), so claim admission once, ignoring the answer. A failed probe thereby
    /// advances the window instead of letting the next attempt follow immediately.
    /// </summary>
    public static void ClaimOnCredentialFailure()
    {
        var gate = Current.Value;
        var admit = gate is null ? null : Interlocked.Exchange(ref gate.Admit, null);
        admit?.Invoke();
    }

    private sealed class Restore(Gate? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
