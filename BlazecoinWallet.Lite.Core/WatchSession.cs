namespace BlazecoinWallet.Lite;

/// <summary>
/// What a payment watcher knows of ONE unlocked wallet, and what each read of that wallet's coins
/// adds to it (review of 2026-12-23; taken out of the watcher, which keeps the timer). It belongs
/// to one <see cref="IWalletUtxoSource.WalletSession"/>: the watcher throws it away when the
/// wallet is locked, forgotten or replaced, so nothing seen of one wallet is ever held against
/// another.
/// <para><b>The baseline is per address, and taken when the address is first READ.</b> Whatever
/// an address holds the first time a read reaches it was there already, and is recorded without
/// a word — whenever that is: the watcher's first read, a later one that reaches an address an
/// earlier one could not (a gateway allows 240 reads a minute), or the first read of an address
/// that has JOINED the wallet since. Addresses join all the time: a restore's discovery finds
/// them while the watcher is already polling, an unlock loads their count a moment after the
/// wallet is "unlocked", the look-ahead adds one whenever it proves a coin further out. Their
/// coins are old. Before (second review of 2026-12-23) only the addresses missed by the very
/// first read were treated so: anything that joined later counted as already read, and every
/// old coin on it was announced as received.</para>
/// <para><b>One kind of address has no baseline to take:</b> an address the wallet has just
/// revealed for the user as new, and has itself seen empty
/// (<see cref="LiteCoinRead.FreshAddresses"/>). The user shows it, the payer pays within
/// seconds, and the next poll is the first read of it: that payment is what the notice is for,
/// and it is announced. Only the wallet knows why an address joined, so the wallet says; an
/// address it called fresh before this memory began is not taken on that word (the payment may
/// have been announced, or simply made, before).</para>
/// After its baseline an address counts in every read that reaches it: the memory only grows, so
/// a coin missing from one read is not forgotten, and a new coin is announced by the first read
/// that lists it.
/// Not thread-safe: the watcher uses it under its own gate.
/// </summary>
internal sealed class WatchSession
{
    private readonly SeenOutpoints _seen;
    // The addresses whose baseline has been taken; null until this memory's first read.
    private HashSet<string>? _baselined;
    // What the wallet already called fresh at that first read: not new to THIS memory.
    private HashSet<string> _freshBefore = [];

    public WatchSession(int walletSession, int maxRemembered = SeenOutpoints.DefaultCapacity)
    {
        WalletSession = walletSession;
        _seen = new SeenOutpoints(maxRemembered);
    }

    /// <summary>The unlocked wallet this memory is of.</summary>
    public int WalletSession { get; }

    /// <summary>Takes one read in and returns the payments it shows for the first time.</summary>
    /// <param name="sentTxIds">Transactions this session broadcast itself: seen, never announced.</param>
    public IReadOnlyList<IncomingPayment> Take(LiteCoinRead read, IReadOnlyCollection<string> sentTxIds)
    {
        // An address was reached when the read says so — and when it lists a coin on it.
        var reached = new HashSet<string>(read.ReadAddresses, StringComparer.Ordinal);
        foreach (var coin in read.Coins) reached.Add(coin.Address);

        if (_baselined == null)
        {
            // First sight — never notify for what was already there.
            _baselined = reached;
            _freshBefore = new HashSet<string>(read.FreshAddresses, StringComparer.Ordinal);
            _seen.TryAddAll(PaymentSightings.AllOutpoints(read.Coins));
            return [];
        }

        var joining = reached.Where(address => !_baselined.Contains(address)).ToList();
        if (joining.Count > 0)
        {
            var fresh = new HashSet<string>(read.FreshAddresses, StringComparer.Ordinal);
            fresh.ExceptWith(_freshBefore);
            // Joined with possible history: what is there now was there before.
            var withHistory = joining.Where(address => !fresh.Contains(address)).ToHashSet(StringComparer.Ordinal);
            _seen.TryAddAll(PaymentSightings.AllOutpoints(read.Coins.Where(u => withHistory.Contains(u.Address))));
            _baselined.UnionWith(joining);
        }

        var payments = new List<IncomingPayment>();
        foreach (var sighting in PaymentSightings.Read(read.Coins, _seen.Contains))
        {
            // What cannot be remembered is not announced: it would be announced every poll.
            if (!_seen.TryAddAll(sighting.Outpoints)) continue;
            // Our own change and sweep landings are seen, and are nobody's incoming payment.
            if (!sentTxIds.Contains(sighting.Payment.TxId, StringComparer.OrdinalIgnoreCase)) payments.Add(sighting.Payment);
        }
        return payments;
    }
}
