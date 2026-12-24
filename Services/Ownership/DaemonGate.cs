namespace BlazecoinWallet.Maui.Services.Ownership;

/// <summary>The default <see cref="IDaemonGate"/>. Closed until told otherwise: a wallet that has
/// not looked yet, or whose look failed, sends nothing. A claim that breaks closes it for good
/// (until the startup screen's Retry has the app look again), so a node that died and whose
/// port was then taken by something else is not sent to either.</summary>
public sealed class DaemonGate(DaemonEndpoint endpoint) : IDaemonGate, IDaemonGateSwitch
{
    private readonly object _lock = new();
    private IDaemonClaim? _claim;
    private bool _vouched;
    private DaemonRefusal _refusal = DaemonRefusal.NotEstablished(endpoint);

    public async Task<DaemonPass> AdmitAsync(Uri? requestUri)
    {
        while (true)
        {
            IDaemonClaim claim;
            lock (_lock)
            {
                // Whatever is established is established for one host and port only.
                if (!endpoint.Covers(requestUri)) throw new DaemonNotOursException(DaemonRefusal.WrongEndpoint(endpoint));
                if (_vouched) return new DaemonPass();
                if (_claim is null) throw new DaemonNotOursException(_refusal);
                claim = _claim;
            }

            // Asked outside the lock: it may take a moment, and other requests must not queue behind it.
            var check = await claim.CheckAsync();

            lock (_lock)
            {
                // The gate was set anew while the claim was being asked: judge by what it is now.
                if (!ReferenceEquals(_claim, claim)) continue;
                switch (check.State)
                {
                    case ClaimState.Holds:
                        return new DaemonPass();
                    case ClaimState.NotYet:
                        throw new DaemonNotReadyException(endpoint, check.Waiting);
                    default:
                        _claim = null;
                        _refusal = check.Refusal ?? DaemonRefusal.NotEstablished(endpoint);
                        throw new DaemonNotOursException(_refusal);
                }
            }
        }
    }

    public DaemonRefusal? Refusal
    {
        get { lock (_lock) return _vouched || _claim is not null ? null : _refusal; }
    }

    public void Hold(IDaemonClaim claim)
    {
        ArgumentNullException.ThrowIfNull(claim);
        lock (_lock) { _claim = claim; _vouched = false; }
    }

    public void Vouch()
    {
        lock (_lock) { _vouched = true; _claim = null; }
    }

    public void Refuse(DaemonRefusal why)
    {
        ArgumentNullException.ThrowIfNull(why);
        lock (_lock) { _vouched = false; _claim = null; _refusal = why; }
    }
}
