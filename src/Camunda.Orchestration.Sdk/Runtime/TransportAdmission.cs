namespace Camunda.Orchestration.Sdk;

/// <summary>
/// A one-shot admission check run at the transport boundary: after authentication (which can
/// wait on a shared token refresh) and immediately before the request reaches the wire.
/// Checking any earlier lets callers that were delayed by the same refresh claim admission in
/// successive windows and then send together once it completes (activate.auth-backoff).
/// </summary>
internal static class TransportAdmission
{
    private sealed class Gate(Func<bool> admit)
    {
        public Func<bool>? Admit = admit;
    }

    private static readonly AsyncLocal<Gate?> Current = new();

    /// <summary>
    /// Installs <paramref name="admit"/> for the current async flow; the returned handle removes it.
    /// </summary>
    public static IDisposable Install(Func<bool> admit)
    {
        var previous = Current.Value;
        Current.Value = new Gate(admit);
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

    private sealed class Restore(Gate? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
