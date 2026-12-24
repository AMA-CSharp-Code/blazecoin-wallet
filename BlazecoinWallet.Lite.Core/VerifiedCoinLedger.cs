using System.Collections.Concurrent;
using BlazecoinWallet.Lite.Data;

namespace BlazecoinWallet.Lite;

/// <summary>What a proven coin IS, read from the proof and not from the gateway's row: whether
/// its funding transaction is a coinbase, and the height the header chain placed its block at
/// (0 = no header feed) (bug-bounty report 2026-11-06, fourth round).</summary>
internal readonly record struct CoinFacts(bool IsCoinbase, long Height);

/// <summary>
/// One proven coin as it is remembered across restarts. The stored line is
/// <c>txid:vout:address:sats:coinbase(0|1):height</c>; a line in any other shape — the
/// four-field form 1.3.3 wrote says nothing about the coin's kind — is not a remembered coin,
/// and the coin is simply proven again.
/// </summary>
internal sealed record RememberedCoin(string TxId, int Vout, string Address, long Satoshis, bool IsCoinbase, long Height)
{
    public string Serialize() => $"{TxId}:{Vout}:{Address}:{Satoshis}:{(IsCoinbase ? 1 : 0)}:{Height}";

    public static RememberedCoin? TryParse(string? line)
    {
        if (string.IsNullOrEmpty(line)) return null;
        var p = line.Split(':');
        return p.Length == 6 && p[0].Length == 64 && int.TryParse(p[1], out var vout) && vout >= 0 &&
               long.TryParse(p[3], out var sats) && sats > 0 &&
               (p[4] == "0" || p[4] == "1") && long.TryParse(p[5], out var height) && height >= 0
            ? new RememberedCoin(p[0], vout, p[2], sats, p[4] == "1", height)
            : null;
    }
}

/// <summary>
/// The wallet's memory of the coins it has PROVEN (audit 2026-11-09: taken out of the wallet
/// service, which had come to own a stored format). Two things live here: what each proven coin
/// is (<see cref="CoinFacts"/>, for this session), and the set that survives a restart so the
/// balance need not wait for every coin to be proven again — coins joined by ';', sealed with a
/// key from the wallet's seed (<see cref="SealedValue"/>, purpose <see cref="RememberedCoinsSeal.Purpose"/>).
/// The store is ordinary app storage: a set this wallet did not seal is ignored, never an error
/// (bug-bounty report 2026-11-09), and losing it only costs re-verification.
/// <para>A proof is a statement about a BLOCK, and blocks can be replaced (review of 2026-12-23: a
/// coin proven in a block that a reorganisation then orphaned stayed remembered, here and on disk,
/// and a gateway that went on listing it had it counted). Where the wallet verifies a header chain
/// (<see cref="RestOn"/>) the stored set therefore begins with the block it rests on,
/// <c>@height:hash</c> — the chain's highest trusted anchor when the set was written — and holds
/// only coins at or below it. It is adopted only while the chain still has that block there:
/// every coin in it lies in an ancestor of the anchor, so the one comparison vouches for all of
/// them. That is checked when the set is USED, not kept true by writing things in some order, so
/// no crash, lock or lost write can leave a remembered proof standing on a block the chain no
/// longer has. What it costs is that coins above the newest anchor — the last few hours, the part
/// a reorganisation can reach — are proven again after a restart.</para>
/// </summary>
internal sealed class VerifiedCoinLedger
{
    /// <summary>Most proven coins remembered across restarts (largest first) — bounds the store.</summary>
    public const int MaxPersisted = 2000;

    private readonly IWalletStateStore _store;
    private readonly ConcurrentDictionary<string, CoinFacts> _facts = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;
    private string? _saved;
    private HeaderChainSync? _chain;   // null: no header chain is verified, so there is no block to rest on

    public VerifiedCoinLedger(IWalletStateStore store) => _store = store;

    /// <summary>Binds what is remembered across restarts to the header chain the proofs were made
    /// against (see the class summary). A chain with no header feed verifies nothing and binds nothing.</summary>
    public void RestOn(HeaderChainSync? chain) => _chain = chain is { Available: true } ? chain : null;

    /// <summary>The first entry of a stored set that rests on a block.</summary>
    private static string Anchored(long height, string hash) => $"@{height}:{hash}";

    private static (long Height, string Hash)? AnchorOf(string text)
    {
        if (!text.StartsWith('@')) return null;
        var end = text.IndexOf(';');
        var parts = (end < 0 ? text[1..] : text[1..end]).Split(':');
        return parts.Length == 2 && long.TryParse(parts[0], out var height) && height > 0 && parts[1].Length == 64
            ? (height, parts[1])
            : null;
    }

    /// <summary>True when a coin at this identity is known here (its facts were noted and not forgotten).</summary>
    public bool Knows(string coinIdentity) => _facts.ContainsKey(coinIdentity);

    /// <summary>
    /// Forgets every coin whose proof rests on a block above <paramref name="height"/>, and every
    /// coin whose block is not known: the blocks above that height were replaced, and only what
    /// lies at or below it is certainly still on the chain. In memory only — the stored set needs
    /// no rewriting, since it is not adopted once its anchor is gone and never holds a coin above it.
    /// </summary>
    public void ForgetAbove(long height)
    {
        foreach (var (identity, facts) in _facts)
            if (facts.Height <= 0 || facts.Height > height) _facts.TryRemove(identity, out _);
    }

    // The owning address is part of a coin's identity here: the proof is "this output pays THIS address".
    private static string Key(string txId, int vout, string address) => $"{txId}:{vout}:{address}";

    /// <summary>Records what a coin just proven is.</summary>
    public void Note(string txId, int vout, string address, CoinFacts facts) => _facts[Key(txId, vout, address)] = facts;

    public bool TryGetFacts(string txId, int vout, string address, out CoinFacts facts) =>
        _facts.TryGetValue(Key(txId, vout, address), out facts);

    /// <summary>
    /// The coins proven in an earlier session, once per unlock of the store — but only a set this
    /// wallet sealed itself. Empty when it was already read, the wallet is locked (nothing to
    /// open a seal with), or the seal does not open: those coins are proven again and written
    /// back sealed. The caller adopts what comes back; their facts are already noted.
    /// <para>Where a header chain is verified, the set must also still rest on that chain
    /// (<see cref="StillStanding"/>): one written before sets carried their anchor, one whose anchor
    /// the chain no longer has, and any coin above the anchor are not adopted. While the chain
    /// cannot say yet — it has not adopted its own stored state — nothing is adopted and the store
    /// is read again at the next call.</para>
    /// </summary>
    public async Task<IReadOnlyList<RememberedCoin>> LoadAsync(LiteHdWallet? wallet)
    {
        if (_loaded || wallet == null) return [];
        _loaded = true;
        try
        {
            var stored = await _store.GetVerifiedCoinsAsync();
            if (!SealedValue.TryOpen(wallet.DeriveStateKey(RememberedCoinsSeal.Purpose), stored, out var text))
                return [];
            var standing = StillStanding(text);
            if (standing == null) { _loaded = false; return []; }
            _saved = text;
            var coins = text.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(RememberedCoin.TryParse).OfType<RememberedCoin>().Where(standing).ToList();
            foreach (var coin in coins)
                Note(coin.TxId, coin.Vout, coin.Address, new CoinFacts(coin.IsCoinbase, coin.Height));
            return coins;
        }
        catch { return []; /* losing the remembered set only costs a re-verification */ }
    }

    /// <summary>
    /// Which coins of a stored set may be adopted: all of them where no header chain is verified
    /// (nothing there places a block at all); otherwise those at or below the set's anchor, and
    /// only if the chain still has the anchor's block at its height. Null = the chain cannot say yet.
    /// </summary>
    private Func<RememberedCoin, bool>? StillStanding(string text)
    {
        if (_chain == null) return _ => true;
        if (AnchorOf(text) is not { } anchor) return _ => false;   // written before sets carried one: proven again
        return _chain.StillHolds(anchor.Height, anchor.Hash) switch
        {
            null => null,
            false => _ => false,
            true => coin => coin.Height > 0 && coin.Height <= anchor.Height,
        };
    }

    /// <summary>Remembers the proven coins the gateway still lists (those whose facts are known).
    /// An empty view is not saved — a failed read returns no coins, and must not forget the
    /// proofs — and nothing is written while the wallet is locked or when nothing changed.
    /// Where a header chain is verified, only coins at or below its newest trusted anchor are
    /// written, behind that anchor (see the class summary).</summary>
    public async Task SaveAsync(LiteHdWallet? wallet, IEnumerable<(string TxId, int Vout, string Address, long Satoshis)> proven)
    {
        // The anchor is read BEFORE the facts: if a reorganisation lands between the two, the set is
        // written behind the older block, and a set is never bound to a block newer than its proofs.
        var anchor = _chain?.ProofAnchor();
        var coins = new List<RememberedCoin>();
        foreach (var (txId, vout, address, satoshis) in proven)
            if (TryGetFacts(txId, vout, address, out var facts) &&
                (anchor is not { } a || (facts.Height > 0 && facts.Height <= a.Height)))
                coins.Add(new RememberedCoin(txId, vout, address, satoshis, facts.IsCoinbase, facts.Height));
        if (coins.Count == 0) return;

        var text = string.Join(';', coins
            .OrderByDescending(c => c.Satoshis)
            .Take(MaxPersisted)
            .OrderBy(c => c.TxId, StringComparer.Ordinal).ThenBy(c => c.Vout)
            .Select(c => c.Serialize())
            .Prepend(anchor is { } at ? Anchored(at.Height, at.Hash) : null).OfType<string>());
        if (text == _saved || wallet == null) return;
        _saved = text;
        try { await _store.SetVerifiedCoinsAsync(SealedValue.Seal(wallet.DeriveStateKey(RememberedCoinsSeal.Purpose), text)); }
        catch { /* best effort */ }
    }

    /// <summary>Forgets everything (wallet reset): the next unlock reads the store afresh.</summary>
    public void Clear()
    {
        _facts.Clear();
        _loaded = false;
        _saved = null;
    }
}
