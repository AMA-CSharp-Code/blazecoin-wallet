namespace BlazecoinWallet.Lite;

/// <summary>A payment the watcher noticed arriving at one of the wallet's addresses.</summary>
public sealed record IncomingPayment(string TxId, string Address, long AmountSatoshis, int Confirmations);

/// <summary>
/// Foreground incoming-payment detector: polls the wallet's UTXO set (all revealed
/// addresses, immature included — a fresh payment should announce itself at 0–1
/// confirmations, not after maturity) and raises <see cref="PaymentReceived"/> for every
/// NEW output that this session didn't create itself (change from our own sends and sweep
/// landings are excluded via <see cref="IWalletUtxoSource.SessionSentTxIds"/>).
/// A CONFIRMED coin is announced only once the wallet has proven it on the chain
/// (<see cref="LiteOwnedUtxo.Verified"/>; bug-bounty report 2026-11-06 — a gateway row claiming
/// confirmations used to raise a confident "Received"). Until then it is neither announced nor
/// remembered, so it is announced the moment it verifies, and never if it never does. An
/// unconfirmed coin cannot be proven and is still announced — as unconfirmed.
/// What a poll's rows amount to is <see cref="PaymentSightings"/>'s rule, and what has been seen
/// of the unlocked wallet is a <see cref="WatchSession"/>: a memory that only grows — so no coin
/// is announced twice, whatever the polls in between listed — with a baseline taken address by
/// address, so that a read which did not reach every address (<see cref="LiteCoinRead.Complete"/>)
/// is never taken for an empty wallet. Before (bug-bounty report 2026-12-23) one failed or empty
/// poll made the next announce every old coin again as received. This class keeps the timer,
/// lets nothing end its loop, and starts afresh whenever the wallet is locked or changed.
/// Depends only on the narrow <see cref="IWalletUtxoSource"/> slice (audit F2).
/// Polling is the honest v1 on a 30-second chain; the public SignalR hub planned for the
/// VPS appliance can replace the timer later without touching subscribers.
/// Runs only while the app is open — background/push notification is a platform feature
/// deliberately out of scope here.
/// </summary>
public sealed class IncomingPaymentWatcher : IDisposable
{
    /// <summary>Default poll cadence — matches the chain's block spacing.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(30);

    private readonly IWalletUtxoSource _wallet;
    private readonly TimeSpan _interval;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private WatchSession? _session;   // what has been seen of the wallet now unlocked; null until it is first read

    /// <summary>The clock the poll timer runs on; a test hands in one it turns by hand.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>The most coins one session remembers (<see cref="SeenOutpoints.Capacity"/>).</summary>
    internal int MaxRemembered { get; init; } = SeenOutpoints.DefaultCapacity;

    /// <summary>Raised on a worker thread for each newly seen incoming transaction
    /// (one event per txid and poll; several proven outputs in one tx are summed). A throwing
    /// subscriber never kills the poll loop.</summary>
    public event Action<IncomingPayment>? PaymentReceived;

    public IncomingPaymentWatcher(IWalletUtxoSource wallet, TimeSpan? interval = null)
    {
        _wallet = wallet;
        _interval = interval ?? DefaultInterval;
    }

    public bool IsRunning => _cts != null;

    /// <summary>Starts polling (idempotent). The first read of each address only records the
    /// baseline — pre-existing coins never fire an event.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_cts != null) return;
            _cts = new CancellationTokenSource();
            _ = LoopAsync(_cts);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            _session = null;
        }
    }

    private async Task LoopAsync(CancellationTokenSource run)
    {
        var ct = run.Token;
        try
        {
            using var timer = new PeriodicTimer(_interval, Time);
            do await PollOnceAsync(ct); // the first establishes the baseline immediately
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) { /* Stop() */ }
        catch { /* audit C2: the last net — PollOnce contains every cycle's failure itself */ }
        finally
        {
            // However the loop ended, a watcher whose loop is gone is not running, and says so:
            // it used to go on reporting IsRunning, so Start() did nothing for the rest of the
            // session (review of 2026-12-23).
            lock (_gate)
            {
                if (ReferenceEquals(_cts, run)) { _cts = null; _session = null; run.Dispose(); }
            }
        }
    }

    /// <summary>
    /// One poll cycle — internal so tests can drive it deterministically. NOTHING gets out of it:
    /// a read that throws, rows nobody foresaw, a subscriber that fails — each costs this one
    /// cycle and the next tick tries again. Before (review of 2026-12-23) only the read was
    /// guarded: two rows whose amounts overflowed when added threw from the middle of the cycle,
    /// out of the loop, and the watcher was dead until the app restarted.
    /// </summary>
    internal async Task PollOnceAsync(CancellationToken ct = default)
    {
        try { await PollAsync(ct); }
        catch { /* one missed cycle, never the end of the loop */ }
    }

    private async Task PollAsync(CancellationToken ct)
    {
        // What has been seen belongs to ONE unlocked wallet (review of 2026-12-23: it outlived
        // "Forget wallet", so a wallet restored afterwards was held against the last one's coins).
        var walletSession = _wallet.WalletSession;
        if (!_wallet.IsUnlocked) { lock (_gate) _session = null; return; }
        // The wallet is reading for something the user is waiting on: this poll would spend the
        // same read allowance at the gateway, and nothing is lost by its waiting for the next tick.
        if (_wallet.ReadingForUser) return;

        var read = await _wallet.ReadAllUtxosAsync(ct);

        var sent = _wallet.SessionSentTxIds;
        IReadOnlyList<IncomingPayment> payments;
        // Under the gate (audit C4) so a concurrent Stop/Start can't interleave a stale
        // session's memory with a fresh one.
        lock (_gate)
        {
            // The wallet changed while it was being read: these rows are nobody's now.
            if (!_wallet.IsUnlocked || _wallet.WalletSession != walletSession) { _session = null; return; }
            if (_session?.WalletSession != walletSession) _session = new WatchSession(walletSession, MaxRemembered);
            payments = _session.Take(read, sent);
        }

        foreach (var payment in payments)
        {
            try { PaymentReceived?.Invoke(payment); }
            catch { /* audit C2: a broken subscriber must not stop future notifications */ }
        }
    }

    public void Dispose() => Stop();
}
