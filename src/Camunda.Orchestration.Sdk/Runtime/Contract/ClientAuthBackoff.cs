using Microsoft.Extensions.Logging;

namespace Camunda.Orchestration.Sdk.Contract;

/// <summary>
/// The client-scoped auth backoff (contract decision <c>activate.auth-backoff</c>): the kernel's
/// <see cref="AuthBackoffState"/> machine shared by every worker of one client, mirroring the Ada
/// <c>Camunda_Client.Shared_Auth_Backoff</c>, <c>Note_Request_Outcome</c> and <c>Auth_Probe</c>.
/// Every request outcome is fed in; workers ask it for a probe before each activation.
/// </summary>
internal sealed class ClientAuthBackoff
{
    private readonly object _lock = new();
    private readonly TimeProvider _timeProvider;
    private readonly ILogger? _logger;
    private AuthBackoffState _state;

    public ClientAuthBackoff(TimeProvider timeProvider, ILogger? logger = null,
        long baseMs = ContractDefaults.AuthBaseMs, long capMs = ContractDefaults.AuthCapMs)
    {
        _timeProvider = timeProvider;
        _logger = logger;
        _state = AuthBackoffState.Make(baseMs, capMs);
    }

    private long NowMs => _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>Whether the client's credentials are currently rejected.</summary>
    public bool IsRejected
    {
        get
        {
            lock (_lock)
                return _state.IsRejected;
        }
    }

    /// <summary>
    /// Feeds a request outcome (HTTP status, 0 for a transport failure) to the machine: a 2xx
    /// clears the backoff for every worker, a 401/403 rejects, anything else is transient.
    /// </summary>
    public void NoteRequestOutcome(int status)
    {
        AuthOutput o;
        lock (_lock)
        {
            AuthEvent ev;
            if (status is >= 200 and <= 299)
            {
                if (!_state.IsRejected)
                    return;
                ev = AuthEvent.RequestOk;
            }
            else if (status is 401 or 403)
            {
                ev = AuthEvent.Rejected;
            }
            else
            {
                if (!_state.IsRejected)
                    return;
                ev = AuthEvent.TransientError;
            }
            o = _state.Step(ev, NowMs);
        }
        if (o.LogRejected && _logger?.IsEnabled(LogLevel.Warning) == true)
            _logger.LogWarning("Credentials rejected (HTTP {Status}); job activation backs off, one probe per window", status);
        else if (o.LogRecovered && _logger?.IsEnabled(LogLevel.Information) == true)
            _logger.LogInformation("Credentials accepted again; job activation resumed");
    }

    /// <summary>
    /// Asks for an activation probe. Allowed when the credentials are not rejected, or once per
    /// backoff window across all workers; when denied, <paramref name="waitMs"/> is the time left
    /// in the current window.
    /// </summary>
    public bool TryProbe(out int waitMs)
    {
        lock (_lock)
        {
            waitMs = 0;
            if (!_state.IsRejected)
                return true;
            var o = _state.Step(AuthEvent.Probe, NowMs);
            waitMs = o.WaitMs;
            return o.ProbeAllowed;
        }
    }

    /// <summary>
    /// Whether a probe would be allowed now, without claiming it. Used to gate work that precedes
    /// the probe claim (OAuth token acquisition) so nothing reaches the token endpoint during an
    /// active hold; when false, <paramref name="waitMs"/> is the time left in the window.
    /// </summary>
    public bool ProbeAvailable(out int waitMs)
    {
        lock (_lock)
        {
            waitMs = 0;
            if (!_state.IsRejected)
                return true;
            if (!_state.ProbeTaken)
                return true;
            var elapsed = Kernel.ElapsedMs(NowMs, _state.WindowStartMs);
            if (elapsed >= _state.WindowMs)
                return true;
            waitMs = (int)(_state.WindowMs - elapsed);
            return false;
        }
    }

    /// <summary>The time left (ms) in the current auth backoff window; 0 when not rejected.</summary>
    public int RemainingWaitMs()
    {
        lock (_lock)
            return _state.IsRejected ? _state.Step(AuthEvent.Tick, NowMs).WaitMs : 0;
    }
}
