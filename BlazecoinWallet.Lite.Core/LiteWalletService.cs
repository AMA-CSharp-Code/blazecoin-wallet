using BlazecoinWallet.Lite.Data;
using NBitcoin;

namespace BlazecoinWallet.Lite;

/// <summary>Outcome of a send attempt, ready for the UI.</summary>
/// <param name="Via">"gateway" normally; "p2p" when the broadcast rode the last-resort
/// peer-to-peer fallback because every gateway was down.</param>
/// <param name="Unconfirmed">True when the only evidence of delivery is ONE gateway's word: no
/// second gateway could be asked (bug-bounty report 2026-11-09). The wallet also pushes the
/// transaction to network nodes itself, but a node reading it is not a node accepting it, so that
/// push never clears this flag (bug-bounty report 2026-12-03). The send may well have worked — but
/// the receipt must say it is not confirmed yet instead of reading as delivered.</param>
public sealed record LiteSendResult(bool Success, string? TxId, string? Error, string Via = "gateway", bool Unconfirmed = false)
{
    /// <summary>Set when a "send everything" was NOT sent because what the wallet can spend is no
    /// longer the amount the user reviewed: the amount it is now, for the review screen to show
    /// before asking again (bug-bounty report 2026-11-30).</summary>
    public long? SpendableNow { get; init; }

    /// <summary>True when nothing was sent because the amount is no longer the one reviewed (<see cref="SpendableNow"/> has the new one).</summary>
    public bool AmountChanged => SpendableNow is not null;

    /// <summary>What a receipt adds when <see cref="Unconfirmed"/> — one wording for every page.</summary>
    public const string UnconfirmedNote =
        "Only one gateway answered, and no second source could confirm it passed the transaction on. " +
        "Do not treat this payment as made until it shows as confirmed in your history or on the block explorer. " +
        "If it never appears, your coins have not moved and you can send again.";
}

/// <summary>Outcome of "Move everything to post-quantum": how many legacy coins (and satoshis) went
/// to the BQ… address, and how many legacy coins are still waiting (a move takes at most
/// <see cref="LiteWalletService.MaxInputsPerMove"/>; run it again for the rest once it confirms).</summary>
/// <param name="Unconfirmed">As <see cref="LiteSendResult.Unconfirmed"/>: only one gateway's word says the move went out.</param>
public sealed record LiteMoveResult(bool Success, string? TxId, int MovedCoins, long MovedSatoshis, int RemainingLegacyCoins, string? Error, bool Unconfirmed = false);

/// <summary>A spendable output together with the wallet address that owns it.</summary>
/// <param name="Verified">True when the coin's existence and value are PROVEN: the funding
/// transaction hashes to its id, pays this address this amount, and is mined on the chain — or
/// the data comes from the user's own node, whose chainstate is authoritative. False for a
/// coin the gateway lists that the wallet has not (yet) proven, and for every unconfirmed coin
/// (nothing to prove until it is mined). Only verified coins are spendable balance
/// (bug-bounty report 2026-11-06). A coin proven to exist is still NOT verified while the
/// question "has it been spent since?" is open or answered yes (sixth round).</param>
/// <param name="ProvenSpent">The gateway lists this coin, and a second gateway has PROVEN it was
/// already spent (the mined spending transaction, checked by the wallet). Never verified, never
/// counted — and a sign that the listing gateway is wrong or lying.</param>
public sealed record LiteOwnedUtxo(string Address, LiteChainUtxo Utxo, bool Verified = true, bool ProvenSpent = false);

/// <summary>The Balance card's split: what can be spent now, coinbases still ripening,
/// and unconfirmed incoming. Coins leaving in an in-flight send are the remainder
/// against the confirmed on-chain summary (they vanish from the utxo list while the
/// summary still counts them until the spend confirms).</summary>
/// <param name="SpendableLegacy">The part of <paramref name="Spendable"/> on legacy (ECDSA) B… addresses —
/// what "Move everything to post-quantum" would move (2026-09-28).</param>
/// <param name="Unverified">Confirmed coins the gateway lists that the wallet has NOT proven on
/// the chain — being checked, or failing the check. Never part of <paramref name="Spendable"/>
/// or <paramref name="ImmatureCoinbase"/>; shown on its own line so the user sees a claim, not
/// money (bug-bounty report 2026-11-06).</param>
/// <param name="ProvenSpent">Coins the gateway still lists that a second gateway has PROVEN were
/// already spent (bug-bounty report 2026-11-06, sixth round). Not part of any other figure;
/// shown on its own line, because it says the gateway in use cannot be relied on.</param>
public sealed record LiteBalanceBreakdown(long Spendable, long ImmatureCoinbase, long UnconfirmedIncoming,
    long SpendableLegacy = 0, long Unverified = 0, long ProvenSpent = 0)
{
    /// <summary>True when the coins of at least one address could not be read: the figures cover
    /// what WAS read and may be short. A read that failed used to show as a balance of 0, with
    /// nothing to tell it from an empty wallet (bug-bounty report 2026-12-23).</summary>
    public bool Incomplete { get; init; }
}

/// <summary>What a WIF key holds on-chain — shown before the user commits to a sweep.</summary>
/// <param name="SpendableSatoshis">Coins PROVEN on the chain and mature — what a sweep moves now.</param>
/// <param name="ImmatureSatoshis">Proven mined coins still short of coinbase maturity.</param>
/// <param name="UnverifiedSatoshis">Confirmed coins the gateway lists for the key that the wallet
/// could NOT prove on the chain (bug-bounty report 2026-11-06, third round: this screen summed the
/// gateway's rows as served). A claim, never counted and never swept.</param>
/// <param name="UnconfirmedSatoshis">Coins the gateway lists with no confirmation yet — nothing to
/// prove until they are mined, so not recoverable yet.</param>
/// <param name="UnverifiedReason">Why the last unproven coin failed its check.</param>
public sealed record LiteWifCheck(bool Valid, string? Error, string? Address,
    long SpendableSatoshis, long ImmatureSatoshis, int UtxoCount,
    long UnverifiedSatoshis = 0, long UnconfirmedSatoshis = 0, string? UnverifiedReason = null)
{
    /// <summary>Confirmed coins listed for the key beyond what ONE sweep can carry (bug-bounty report 2026-12-23).
    /// They wait for the next sweep and were NOT examined: from a gateway the figure is what is listed, not
    /// what is proven. Its own figure, not part of <see cref="UnverifiedSatoshis"/>: it used to be added there,
    /// so the page said of coins that merely did not fit that they "could not be verified against the chain".</summary>
    public long BeyondOneSweepSatoshis { get; init; }

    /// <summary>True when the key is good and its coins could NOT be read: nobody answered, or not with a
    /// listing (review of 2026-12-23). Every figure here is then zero for want of an answer, not because the
    /// key holds nothing, and <see cref="Error"/> says so — the page used to read "Recoverable now 0 … This
    /// key holds no spendable coins right now" with every gateway down.</summary>
    public bool CoinsNotRead { get; init; }
}

/// <summary>A transaction fetched by id for display.</summary>
/// <param name="Details">The decoded transaction; null when it could not be fetched or decoded,
/// or when <paramref name="Mismatch"/> is set.</param>
/// <param name="Mismatch">The source answered with a transaction that does NOT hash to the id that
/// was asked for (bug-bounty report 2026-11-06, third round). Nothing from it may be shown.</param>
public sealed record LiteTxLookup(LiteTxDetails? Details, bool Mismatch);

/// <summary>A transaction checked against the wallet's own PoW-verified header chain.</summary>
/// <param name="ProofValid">The merkle+PoW inclusion proof is well-formed against its own header
/// (not a trust signal alone — see <see cref="LiteTxVerifier.ChainInclusion"/>).</param>
/// <param name="OnVerifiedChain">The proof's block sits on the verified header chain (trustless).</param>
/// <param name="Height">Trustless block height from the proof (null when outside the verified window).</param>
/// <param name="Confirmations">verifiedTip − Height + 1 when on-chain; null otherwise.</param>
/// <param name="Error">Why no proof could be established, when applicable.</param>
/// <param name="OffChain">The proof's block was proven NOT to be the chain's block — the gateway's data is wrong.</param>
public sealed record LiteChainProof(bool ProofValid, bool OnVerifiedChain, long? Height, int? Confirmations, string? Error, bool OffChain = false);

/// <summary>The wallet view the payment watcher needs — nothing more (2026-07-25 audit F2:
/// the watcher must not depend on the whole wallet service).</summary>
public interface IWalletUtxoSource
{
    bool IsUnlocked { get; }
    /// <summary>Txids this session broadcast itself — how a watcher tells our own change
    /// landing back from a genuine incoming payment.</summary>
    IReadOnlyCollection<string> SessionSentTxIds { get; }
    /// <summary>Every unspent output across every revealed address, immature included — and
    /// whether every address could be read (<see cref="LiteCoinRead.Complete"/>).</summary>
    Task<LiteCoinRead> ReadAllUtxosAsync(CancellationToken ct = default);
    /// <summary>Which unlocked wallet this is: a number that changes whenever the wallet is locked,
    /// forgotten, unlocked again or replaced by another. What a watcher has seen belongs to ONE such
    /// session (review of 2026-12-23).</summary>
    int WalletSession { get; }
    /// <summary>True while the wallet is reading its coins for something the user is waiting on
    /// ("send everything", the move to post-quantum). A watcher's poll would spend the same read
    /// allowance at the gateway, so it stands aside for that moment (second review of 2026-12-23).</summary>
    bool ReadingForUser { get; }
}

/// <summary>What one read of the wallet's coins came to.</summary>
/// <param name="Coins">The coins of the addresses that could be read.</param>
/// <param name="Complete">False when the coins of at least one address could NOT be read: the
/// source did not answer, or not with a listing. <paramref name="Coins"/> is then part of the
/// wallet at most, and a coin's absence from it says nothing — a failed read is not an empty
/// wallet (bug-bounty report 2026-12-23).</param>
public sealed record LiteCoinRead(IReadOnlyList<LiteOwnedUtxo> Coins, bool Complete)
{
    /// <summary>The addresses whose coins could not be read, when the source can name them; empty for
    /// a whole read. A watcher uses it to tell an address it has never read from one it has (review of
    /// 2026-12-23).</summary>
    public IReadOnlyCollection<string> UnreadAddresses { get; init; } = [];

    /// <summary>The addresses this read DID reach, whether or not they hold a coin. A watcher takes
    /// an address's baseline the first time a read reaches it, so it has to know which those are:
    /// addresses join a wallet while it is being watched (second review of 2026-12-23).</summary>
    public IReadOnlyCollection<string> ReadAddresses { get; init; } = [];

    /// <summary>The addresses this wallet session revealed FOR THE USER as new — "show me a new
    /// address" — and itself saw empty at that moment. Nothing on one of them can be older than
    /// the reveal, so the first read of it has no baseline to take: what it holds is a payment
    /// arriving. Every other address that joins (found by a restore, loaded at unlock, reached
    /// by the look-ahead, first used for change) may have history, and is not here.</summary>
    public IReadOnlyCollection<string> FreshAddresses { get; init; } = [];
}

/// <summary>
/// The lite wallet's facade: session key state (unlocked from the <see cref="ISeedVault"/>),
/// chain reads aggregated across the rotating address set, and the spend entry points.
/// The HOW lives in focused collaborators (2026-07-25 audit F1): <see cref="AddressRotation"/>
/// owns the BIP44 reveal/gap/discovery policy, <see cref="LiteSendPipeline"/> owns
/// verify→sign→relay. Change always returns to a REVEALED receive address so a
/// mnemonic-only restore can never strand funds.
/// </summary>
public sealed class LiteWalletService : IWalletUtxoSource
{
    /// <summary>Coinbase outputs are spendable after this many confirmations (daemon COINBASE_MATURITY).</summary>
    public const int CoinbaseMaturity = ReadPathVerification.CoinbaseMaturity;

    /// <summary>See <see cref="AddressRotation.GapLimit"/>.</summary>
    public const int GapLimit = AddressRotation.GapLimit;

    private readonly ISeedVault _vault;
    private readonly IChainReader _reader;
    private readonly AddressRotation _rotation;
    private readonly LiteSendPipeline _pipeline;
    private readonly HeaderChainSync? _headerSync;
    private readonly LiteTxVerifier? _verifier;
    private readonly IWalletStateStore _stateStore;
    private readonly ChainCheckQueue? _checks;   // null when the source is authoritative (no verifier)
    private readonly SpentCoinGuard? _spends;    // null when there is no verifier, or no way to ask a second gateway
    // What is made of the rows a gateway lists — the checks, the one "can be spent" rule, maturity,
    // and the remembered proven coins (audit 2026-11-09: this class only orchestrates them).
    private readonly ReadPathVerification _readPath;
    private readonly IUtxoLookup? _utxoLookup;   // null → the reader alone, which cannot tell a failed read from no coins
    private LiteHdWallet? _unlocked;
    private int _walletSession;

    /// <summary>The unlocked wallet. EVERY change of it — locked, forgotten, unlocked again, another
    /// restored over it — starts a new <see cref="WalletSession"/>, here in the one place it is set, so
    /// no path that swaps the wallet can leave what was seen of the last one standing (review of
    /// 2026-12-23: after "Forget wallet" and a restore, the payment watcher still held the forgotten
    /// wallet's coins as its baseline).</summary>
    private LiteHdWallet? _wallet
    {
        get => _unlocked;
        set { _unlocked = value; Interlocked.Increment(ref _walletSession); _fresh.Clear(); }
    }

    // Addresses this wallet session revealed for the user as new and saw empty (LiteCoinRead.FreshAddresses).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _fresh = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public int WalletSession => Volatile.Read(ref _walletSession);

    /// <summary>The words shown for a coin a second gateway proved was already spent.</summary>
    internal const string SpentElsewhereMessage = ReadPathVerification.SpentElsewhereMessage;

    /// <summary>ISP ctor — reads and relay may come from different sources.</summary>
    /// <param name="p2pFallback">Optional last-resort broadcaster: when the relay is
    /// UNREACHABLE (not rejecting), the signed tx is pushed straight to listening full nodes.</param>
    /// <param name="p2pNodes">Node endpoints for the fallback; null → the chain's seed nodes.</param>
    /// <param name="verifier">Optional trustless input verifier (C1/M3): when present, every
    /// input's real value is confirmed against the chain before signing and the wallet builds
    /// with the VERIFIED value — a lying indexer can no longer inflate the fee. Null for a
    /// trusted source (personal node) or tests.</param>
    /// <param name="stateStore">Rotation-position persistence; null → volatile in-memory
    /// (tests / dev). Losing it is safe — restore rescans the chain.</param>
    /// <param name="headerSync">Optional trustless header-chain sync (M3 residual): when present
    /// AND its feed is live, coinbase maturity / confirmations are capped to the PoW-verified
    /// tip so a gateway can't make coins look more confirmed than real work supports. Null (or
    /// an unavailable feed) → the gateway's confirmation count is used as-is.</param>
    /// <param name="spendCrossCheck">Who a second opinion on "has this coin been spent?" is asked of
    /// (<see cref="SpentCoinGuard"/>). Passed in — it used to be discovered by testing what the
    /// reader happened to be, so a wrapper around the reader silently switched the guard off
    /// (audit 2026-11-09). Null where there is nobody to ask: a personal node, whose word is
    /// authoritative (and which has no verifier either).</param>
    /// <param name="addressUsage">Who restore discovery's "has this address been used?" is put to
    /// besides the reader (<see cref="IAddressUsageCrossCheck"/>); null on the same terms.</param>
    /// <param name="utxoLookup">Who the wallet's own coins are read from when a read that FAILED
    /// must be told from one that found nothing (<see cref="IUtxoLookup"/>; bug-bounty report
    /// 2026-12-23). Null → the reader alone, whose every answer is then taken as an answer.</param>
    public LiteWalletService(ISeedVault vault, IChainReader reader, ITxRelay relay,
        IP2PBroadcaster? p2pFallback = null, IReadOnlyList<string>? p2pNodes = null,
        LiteTxVerifier? verifier = null, IWalletStateStore? stateStore = null,
        HeaderChainSync? headerSync = null,
        ISpendCrossCheck? spendCrossCheck = null, IAddressUsageCrossCheck? addressUsage = null,
        IUtxoLookup? utxoLookup = null)
        : this(vault, reader, relay, p2pFallback, p2pNodes, verifier, stateStore, headerSync, addressUsage,
            verifier == null ? null : new ChainCheckQueue(),
            verifier == null || spendCrossCheck == null ? null : new SpentCoinGuard(spendCrossCheck, verifier),
            utxoLookup)
    { }

    /// <summary>The same, with the read-path collaborators handed in already built — how a test
    /// supplies a paced queue and a guard on its own clock instead of reaching in for them.
    /// <paramref name="checks"/> is null for a source whose word is authoritative (no verifier);
    /// <paramref name="spends"/> is null when there is no verifier or nobody else to ask.</summary>
    internal LiteWalletService(ISeedVault vault, IChainReader reader, ITxRelay relay,
        IP2PBroadcaster? p2pFallback, IReadOnlyList<string>? p2pNodes,
        LiteTxVerifier? verifier, IWalletStateStore? stateStore, HeaderChainSync? headerSync,
        IAddressUsageCrossCheck? addressUsage, ChainCheckQueue? checks, SpentCoinGuard? spends,
        IUtxoLookup? utxoLookup = null)
    {
        _vault = vault;
        _reader = reader;
        _utxoLookup = utxoLookup;
        _stateStore = stateStore ?? new InMemoryWalletStateStore();
        _rotation = new AddressRotation(reader, _stateStore, verifier, addressUsage);
        _pipeline = new LiteSendPipeline(relay, p2pFallback, p2pNodes, verifier);
        _headerSync = headerSync;
        // The header chain's stored tip and anchors are sealed with this wallet's keys, like the
        // remembered coins (audit 2026-11-09): adopted and written only while it is unlocked.
        if (headerSync != null) headerSync.StateKeys = purpose => _wallet?.DeriveStateKey(purpose);
        _verifier = verifier;
        _checks = verifier == null ? null : checks;
        _spends = verifier == null ? null : spends;
        _readPath = new ReadPathVerification(verifier, _checks, _spends, new VerifiedCoinLedger(_stateStore), headerSync);
        if (_checks != null) _checks.Changed += () => VerificationChanged?.Invoke();
        if (_spends != null) _spends.Changed += () => VerificationChanged?.Invoke();
    }

    /// <summary>Raised (on a worker thread) when background chain checks have settled more coins
    /// or history rows — a page showing balances re-reads them. Never raised for a source whose
    /// word is authoritative (personal node).</summary>
    public event Action? VerificationChanged;

    /// <summary>The read-path chain-check queue; null for a source whose word is authoritative.
    /// Read-only: a test that needs its own pace or clock hands one in (the internal constructor).</summary>
    internal ChainCheckQueue? Checks => _checks;

    /// <summary>The spent-coin guard; null with no verifier or nobody else to ask. Read-only, as above.</summary>
    internal SpentCoinGuard? Spends => _spends;

    /// <summary>Completes when no chain check is running or queued.</summary>
    internal async Task WhenVerificationIdleAsync()
    {
        if (_checks != null) await _checks.WhenIdleAsync();
        if (_spends != null) await _spends.WhenIdleAsync();
    }

    /// <summary>Convenience ctor for the common case of one full data source.</summary>
    public LiteWalletService(ISeedVault vault, ILiteWalletData data,
        IP2PBroadcaster? p2pFallback = null, IReadOnlyList<string>? p2pNodes = null,
        LiteTxVerifier? verifier = null, IWalletStateStore? stateStore = null,
        HeaderChainSync? headerSync = null,
        ISpendCrossCheck? spendCrossCheck = null, IAddressUsageCrossCheck? addressUsage = null,
        IUtxoLookup? utxoLookup = null)
        : this(vault, data, data, p2pFallback, p2pNodes, verifier, stateStore, headerSync, spendCrossCheck, addressUsage, utxoLookup) { }

    /// <summary>The height verified by proof-of-work header sync (0 when unavailable) — the UI
    /// can surface "verified to N" so a user sees the maturity gate isn't just gateway-trusted.</summary>
    public long VerifiedTipHeight => _headerSync?.Available == true ? _headerSync.VerifiedTipHeight : 0;

    // ── Post-quantum activation gate (PQ_SIGNATURES.md §3.6, §7, §13 decision 8) ────────
    // Until H_Q is chosen AND reached, a BQ address must not be paid (the coin would park
    // until the fork), a P2PQH coin must not be spent (every node rejects it), and no BQ
    // receive address is offered. The gate is a wallet-side courtesy — the daemon enforces
    // the real rule. What opens it is what the wallet KNOWS of the tip (KnownTipHeight): never
    // a gateway's unproven figure.

    /// <summary>H_Q as this wallet knows it (the chain constant; settable so the test suite
    /// can exercise the post-activation paths before the height is chosen).</summary>
    internal long? PqActivationHeight { get; set; } = BlazecoinChain.PqSigActivationHeight;

    private long _observedTip; // best tip the user's OWN NODE has shown in the coins it lists (blockHeight + confirmations − 1)

    /// <summary>
    /// A height the chain is known to have reached because the app itself ships proof of it: the
    /// header checkpoint built into this version (<see cref="HeaderChainSync.MainnetCheckpoint"/>).
    /// It is a fact of the build, not anybody's answer, so it holds in every mode — a gateway, the
    /// user's own node, a head that syncs no headers — and before anything has been read. On
    /// mainnet it is above the post-quantum fork's height, so the fork is known to be active with
    /// no question put to anyone (review of 2026-12-23: a new wallet used to have to ask its node,
    /// waiting up to a minute on one that was not there, and took a gateway's unproven heights as
    /// evidence of the tip). The composition root sets it for every head (<c>AddLiteWallet</c>); a
    /// service built by hand has none, as for a chain that ships no checkpoint.
    /// </summary>
    public long ShippedCheckpointHeight { get; init; }

    /// <summary>The highest chain tip this wallet knows of: the checkpoint the app ships, the
    /// PoW-verified header tip when header sync runs, and — on the user's own node, whose word is
    /// authoritative — the tip implied by the newest confirmed coin it has listed (the wallet's
    /// own, or an old key's being recovered).</summary>
    public long KnownTipHeight =>
        Math.Max(ShippedCheckpointHeight, Math.Max(VerifiedTipHeight, Interlocked.Read(ref _observedTip)));

    /// <summary>True once the post-quantum fork has an activation height AND the known tip has reached it.</summary>
    public bool PqActivated => PqActivationHeight is long h && KnownTipHeight >= h;

    /// <summary>Why post-quantum addresses can't be used right now (activation not chosen /
    /// not reached) — the text the Receive and Send surfaces show.</summary>
    public string PqUnavailableReason => PqActivationHeight is long h
        ? $"Post-quantum (BQ…) addresses become available after the post-quantum fork activates at block {h:N0}."
        : "Post-quantum (BQ…) addresses become available after the post-quantum fork; its activation height hasn't been set yet.";

    /// <summary>Activation check that first learns the tip if it hasn't yet (one utxo sweep of
    /// the user's own node) — for pages that ask before any balance read has happened. With the
    /// shipped checkpoint above the fork it answers at once, and nobody is asked.</summary>
    public async Task<bool> IsPqActivatedAsync(CancellationToken ct = default)
    {
        if (PqActivationHeight == null) return false;
        if (PqActivated || !SourceIsAuthoritative) return PqActivated;   // a gateway's rows would say nothing
        await ReadOwnedUtxosAsync(ct);   // tip evidence only — nothing here counts a coin
        return PqActivated;
    }

    /// <summary>True for the user's own node (no verifier): what it lists is not a claim to be checked.</summary>
    private bool SourceIsAuthoritative => _verifier == null;

    /// <summary>
    /// Learns the tip from confirmed coins the user's OWN NODE lists. A gateway's rows teach
    /// nothing (review of 2026-12-23): their heights and confirmation counts are unproven, and one
    /// row saying "height 9,000,000" used to move the wallet's idea of the tip.
    /// The tip only ever rises — evidence of a lower one is not evidence against a higher — and
    /// that holds when two reads finish at once.
    /// </summary>
    private void ObserveTip(IEnumerable<LiteChainUtxo> utxos)
    {
        if (!SourceIsAuthoritative) return;
        long tip = 0;
        foreach (var u in utxos)
            if (u.Confirmations > 0 && u.BlockHeight > 0)
                tip = Math.Max(tip, u.BlockHeight + u.Confirmations - 1);
        long seen;
        while (tip > (seen = Interlocked.Read(ref _observedTip)))
            if (Interlocked.CompareExchange(ref _observedTip, tip, seen) == seen) break;
    }

    /// <summary>The newest revealed post-quantum (BQ…) receive address, or null when none has
    /// been revealed. Never offered before activation (<see cref="RevealNextPqAddressAsync"/>).</summary>
    public string? PqAddress => _rotation.CurrentPqAddress(RequireWallet());

    /// <summary>Every revealed BQ address, oldest first.</summary>
    public IReadOnlyList<string> PqAddresses => _rotation.PqAddresses(RequireWallet()).ToList();

    /// <summary>How many BQ addresses have been revealed (0 until the user asks after the fork).</summary>
    public int PqRevealedCount => _rotation.PqRevealedCount;

    /// <summary>Reveals the next BQ receive address — refused with <see cref="PqUnavailableReason"/>
    /// before activation, then under the same gap-limit discipline as legacy slots.</summary>
    public async Task<(bool Ok, string? Error)> RevealNextPqAddressAsync(CancellationToken ct = default)
    {
        var wallet = RequireWallet();
        if (!await IsPqActivatedAsync(ct)) return (false, PqUnavailableReason);
        var revealed = await _rotation.RevealNextPqAsync(wallet, ct);
        if (revealed.Ok && PqAddress is { } address) await NoteRevealedAsNewAsync(address, ct);
        return revealed;
    }

    /// <summary>
    /// Records an address the USER has just asked for as fresh — if the wallet, looking now, sees
    /// it empty (second review of 2026-12-23). Whatever turns up on such an address is a payment
    /// arriving, and the payment watcher announces it on the first read; every other address that
    /// joins the wallet is taken to have history, and its first read is silent. Looked at, not
    /// assumed: the same phrase in another wallet may have used the "next" address already, and
    /// an address that could not be read is not called fresh.
    /// </summary>
    private async Task NoteRevealedAsNewAsync(string address, CancellationToken ct)
    {
        var session = WalletSession;
        var listing = await LookUpUtxosAsync(address, ct);
        if (listing.Answered && listing.Coins.Count == 0 && session == WalletSession) _fresh[address] = 0;
    }

    /// <summary>
    /// Confirms a transaction against the wallet's OWN verified header chain (the per-tx M3
    /// polish): its merkle proof is verified, then the proof's block is located in the verified
    /// chain, yielding a TRUSTLESS block height and confirmation count that trust no gateway
    /// claim. The tx-detail view surfaces this. Available only in gateway mode (a personal node's
    /// own chainstate is already authoritative). <paramref name="claimedBlockHeight"/> is the
    /// gateway's height for the tx (from history; checked, never trusted) — it lets a block the
    /// sync hasn't placed be linked to a trusted anchor. When the chain can't place the block,
    /// <see cref="LiteChainProof.OnVerifiedChain"/> is false and the tx is NOT independently
    /// confirmed — a standalone proof is cheap to forge, so never present ProofValid alone as verified.
    /// </summary>
    public async Task<LiteChainProof> VerifyTransactionOnChainAsync(string txId, long claimedBlockHeight = 0, CancellationToken ct = default)
    {
        if (_verifier == null)
            return new LiteChainProof(false, false, null, null, "This wallet trusts its own node here, so no proof is needed.");

        // Make sure the verified window is as current as it can be before we look the block up.
        if (_headerSync != null) await _headerSync.SyncAsync(ct);

        var inc = await _verifier.VerifyChainInclusionAsync(txId, claimedBlockHeight, ct);
        int? confs = inc.Height is long h && _headerSync != null
            ? _headerSync.ConfirmationsForVerifiedHeight(h)
            : null;
        return new LiteChainProof(inc.ProofValid, inc.OnVerifiedChain, inc.Height, confs, inc.Error, inc.OffChain);
    }

    /// <summary>
    /// A transaction for the detail page, bound to the id that was asked for: the id IS the hash
    /// of the transaction, so whatever the source returns must hash to it. Before (bug-bounty
    /// report 2026-11-06, third round) the page decoded whatever came back and showed its outputs,
    /// while the "verified on your own chain" badge was earned separately by the REQUESTED id —
    /// a gateway could put any other transaction's outputs under a genuine badge.
    /// </summary>
    public async Task<LiteTxLookup> GetTransactionAsync(string txId, CancellationToken ct = default)
    {
        var details = LiteTxDecoder.Decode(await _reader.GetRawTransactionHexAsync(txId, ct));
        if (details == null) return new LiteTxLookup(null, false);
        return string.Equals(details.TxId, (txId ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase)
            ? new LiteTxLookup(details, false)
            : new LiteTxLookup(null, true);
    }

    /// <summary>Confirmations to trust for maturity (<see cref="ReadPathVerification.TrustedConfirmations"/>).</summary>
    private int TrustedConfirmations(LiteChainUtxo u) => _readPath.TrustedConfirmations(u);

    /// <summary>False when the data source can't serve history (bare personal node) —
    /// the UI must say "unsupported here", never "no activity".</summary>
    public bool SupportsHistory => _reader.SupportsHistory;

    /// <summary>True once a wallet is unlocked in this session.</summary>
    public bool IsUnlocked => _wallet != null;

    /// <summary>The CURRENT receive address (latest revealed rotation slot). Throws when locked.</summary>
    public string Address => RequireWallet().GetReceiveAddress(_rotation.RevealedCount - 1);

    /// <summary>How many receive addresses have been revealed (always ≥ 1 once unlocked).</summary>
    public int RevealedCount => _rotation.RevealedCount;

    /// <summary>Every revealed receive address, oldest first. All of them stay live —
    /// coins sent to an older address are still found and spent.</summary>
    public IReadOnlyList<string> Addresses
    {
        get
        {
            var wallet = RequireWallet();
            return Enumerable.Range(0, _rotation.RevealedCount).Select(i => wallet.GetReceiveAddress(i)).ToList();
        }
    }

    /// <summary>Every address the wallet OWNS coins on: the revealed receive addresses plus
    /// the used internal-chain change addresses. This is the set to aggregate balances,
    /// resolve keys, and select spendable coins over — receive-only <see cref="Addresses"/>
    /// is the public share/receive view.</summary>
    private IReadOnlyList<string> OwnedAddresses
    {
        get
        {
            var wallet = RequireWallet();
            // Post-quantum addresses join the owned set only once the fork is active: before
            // that a P2PQH coin is unspendable by every node, so counting it would show a
            // balance the wallet cannot move.
            var pq = PqActivated ? _rotation.PqAddresses(wallet) : [];
            return Addresses.Concat(_rotation.UsedChangeAddresses(wallet)).Concat(pq).ToList();
        }
    }

    /// <inheritdoc />
    public IReadOnlyCollection<string> SessionSentTxIds => _pipeline.SessionSentTxIds;

    private LiteHdWallet RequireWallet() =>
        _wallet ?? throw new InvalidOperationException("No wallet is unlocked.");

    public Task<bool> HasWalletAsync() => _vault.HasWalletAsync();

    /// <summary>Creates a brand-new wallet, stores it in the vault, and unlocks it.
    /// Returns the mnemonic for the one-time backup ceremony.</summary>
    /// <summary>Creates a new wallet with an optional BIP39 passphrase ("25th word" — an
    /// extra factor beyond the paper seed; empty = none).</summary>
    public async Task<string> CreateNewWalletAsync(int words = 12, string passphrase = "")
    {
        var wallet = LiteHdWallet.CreateNew(words, passphrase);
        await _vault.SaveMnemonicAsync(wallet.MnemonicWords);
        await _vault.SavePassphraseAsync(passphrase);
        // Unverified from the instant the seed exists — set BEFORE the backup ceremony so
        // killing the app mid-quiz still lands on the Home warning chip, not silence.
        await _stateStore.SetBackupVerifiedAsync(false);
        _wallet = wallet;
        await _rotation.InitializeNewAsync();
        _lookAhead = Task.CompletedTask;   // a brand-new seed has nothing further out to find
        return wallet.MnemonicWords;
    }

    /// <summary>Restores from a user-entered mnemonic (BIP39 checksum enforced) with an
    /// optional passphrase, stores + unlocks, then GAP-SCANS the chain to rediscover every
    /// used receive address. A wrong passphrase silently restores a DIFFERENT wallet.</summary>
    public async Task RestoreWalletAsync(string mnemonicWords, string passphrase = "")
    {
        var wallet = LiteHdWallet.Restore(mnemonicWords.Trim(), passphrase);
        await _vault.SaveMnemonicAsync(wallet.MnemonicWords);
        await _vault.SavePassphraseAsync(passphrase);
        // Typing the phrase IS proof of backup possession — restored wallets are verified.
        await _stateStore.SetBackupVerifiedAsync(true);
        _wallet = wallet;
        // The PQ chain is only worth scanning once the fork has a height — before that this
        // wallet can never have revealed a BQ address.
        await _rotation.DiscoverFromChainAsync(wallet, discoverPq: PqActivationHeight != null);
        _lookAhead = Task.CompletedTask;   // the scan above just looked; the next session looks again
    }

    /// <summary>False until the recovery-phrase backup is PROVEN (quiz passed / restored
    /// from phrase). Drives the Home warning chip and the verify-backup flow.</summary>
    public Task<bool> IsBackupVerifiedAsync() => _stateStore.GetBackupVerifiedAsync();

    /// <summary>Records a passed backup check (the Setup or verify-backup quiz).</summary>
    public Task MarkBackupVerifiedAsync() => _stateStore.SetBackupVerifiedAsync(true);

    /// <summary>The stored mnemonic. Only while unlocked — and only for <see cref="ISecretRevealGate"/>,
    /// which asks for the password or the PIN first: a page never holds the words itself
    /// (audit 2026-11-09). The quiz checks its answers through <see cref="VerifyBackupWordsAsync"/>.</summary>
    public async Task<string> RevealMnemonicAsync()
    {
        RequireWallet();
        return await _vault.LoadMnemonicAsync() ?? throw new InvalidOperationException("No mnemonic stored.");
    }

    /// <summary>How many words the recovery phrase has — all the backup quiz needs to choose
    /// which to ask for, without the words themselves (audit 2026-11-09).</summary>
    public async Task<int> RecoveryWordCountAsync() => (await RevealMnemonicAsync()).Split(' ').Length;

    /// <summary>The backup quiz: true — and the backup marked verified — when every answer is the
    /// word at that position (0-based; case and surrounding spaces do not matter). The words stay
    /// here; the page only hands in what was typed.</summary>
    public async Task<bool> VerifyBackupWordsAsync(IReadOnlyDictionary<int, string> answers)
    {
        var words = (await RevealMnemonicAsync()).Split(' ');
        if (answers.Count == 0) return false;
        foreach (var (index, answer) in answers)
        {
            if (index < 0 || index >= words.Length) return false;
            if (!string.Equals(answer.Trim(), words[index], StringComparison.OrdinalIgnoreCase)) return false;
        }
        await MarkBackupVerifiedAsync();
        return true;
    }

    /// <summary>Unlocks from the vault; false when no wallet is stored on this device.</summary>
    public async Task<bool> UnlockAsync()
    {
        if (_wallet != null) return true;
        var words = await _vault.LoadMnemonicAsync();
        if (string.IsNullOrWhiteSpace(words)) return false;
        _wallet = LiteHdWallet.Restore(words, await _vault.LoadPassphraseAsync());
        await _rotation.LoadAsync();
        return true;
    }

    /// <summary>Drops the in-memory keys WITHOUT touching the stored wallet — the re-lock
    /// primitive for heads whose vault can be re-locked (the web head's password vault on
    /// idle/manual lock). The next <see cref="UnlockAsync"/> re-reads the vault, so a vault
    /// that has been re-locked forces the unlock ceremony again. Rotation state is persisted
    /// and reloaded on unlock, so nothing is lost.</summary>
    /// <para>The keys are WIPED, not just let go of (bug-bounty report 2026-12-03): the wallet object
    /// is disposed, so anything still holding it (a look-ahead or a send that was in flight) gets
    /// <see cref="ObjectDisposedException"/> from then on instead of a key. See
    /// <see cref="LiteHdWallet.Dispose"/> for what can and cannot be wiped.</para>
    public void Lock()
    {
        var wallet = _wallet;
        _wallet = null;
        _lookAhead = null;
        wallet?.Dispose();
    }

    /// <summary>Wipes the device wallet (the mnemonic backup remains the only recovery).</summary>
    public async Task ResetAsync()
    {
        await _vault.ClearAsync();
        await _rotation.ResetAsync();
        var wallet = _wallet;
        _wallet = null;
        _lookAhead = null;
        wallet?.Dispose();
        _pipeline.Reset();
        _pendingSpent.Clear();
        _readPath.Clear();   // the checks, the spent-coin guard and the remembered coins
    }

    /// <summary>
    /// "Forget this wallet" — everything this device holds about it: the seed, the saved state
    /// (address positions, proven coins, the backup flag) and the app-lock PIN that guarded it.
    /// The web wallet's Forget used to clear the vault alone (bug-bounty report 2026-11-06, fourth
    /// round): the PIN stayed, so the lock screen came up over the setup page — and it has no
    /// "forgot PIN" path, because until now a PIN could not outlive its wallet — and the next
    /// wallet inherited the last one's saved state.
    /// </summary>
    /// <param name="keptForThisWallet">Whatever else the device keeps FOR this wallet
    /// (<see cref="IForgottenWithWallet"/>): its app-lock PIN, and the guessing count that guarded
    /// that PIN and the wallet's phrase. The count was the part left behind (bug-bounty report
    /// 2026-11-30): the next wallet made on the device started inside the last one's wait, and
    /// further up its ladder. Any number of them, so the next such thing is passed in here and
    /// this method does not change.</param>
    public async Task ForgetDeviceWalletAsync(params IForgottenWithWallet?[]? keptForThisWallet)
    {
        await ResetAsync();
        foreach (var kept in keptForThisWallet ?? [])
            kept?.ForgetWithWallet();
    }

    /// <summary>Reveals the next fresh receive address (rotation). See
    /// <see cref="AddressRotation.RevealNextAsync"/> for the gap-limit discipline.</summary>
    public async Task<(bool Ok, string? Error)> RevealNextAddressAsync(CancellationToken ct = default)
    {
        var revealed = await _rotation.RevealNextAsync(RequireWallet(), ct);
        if (revealed.Ok) await NoteRevealedAsNewAsync(Address, ct);
        return revealed;
    }

    /// <summary>Aggregated on-chain summary across every revealed address; null when none
    /// has ever been seen on-chain.</summary>
    public async Task<LiteAddressSummary?> GetSummaryAsync(CancellationToken ct = default)
    {
        LiteAddressSummary? total = null;
        foreach (var address in Addresses)
        {
            var s = await _reader.GetAddressAsync(address, ct);
            if (s == null) continue;
            // The source's own figures, added so that no set of them can wrap round (review of 2026-12-23).
            total = total == null ? s : new LiteAddressSummary(
                Satoshis.Add(total.Balance, s.Balance),
                Satoshis.AddUncapped(total.TotalReceived, s.TotalReceived),
                Satoshis.AddUncapped(total.TotalSent, s.TotalSent),
                (int)Math.Min((long)total.TxCount + s.TxCount, int.MaxValue));
        }
        return total;
    }

    /// <summary>
    /// Wallet history: each address's ledger merged into one wallet-level view, netted
    /// by txid. The gateway ledger is per-UTXO — a send that consumes N coins emits N
    /// "spent" rows sharing the spending txid — so netting is required even for a
    /// SINGLE-address wallet (2026-07-27: a 6 BLZ send rendered as −3/−2/−1 rows through
    /// the old single-address raw pass-through), and a transaction touching several of
    /// our addresses (rotation change, self-transfers) collapses the same way. Paging
    /// OVER-FETCHES from every address and windows the merged result (2026-07-25 audit
    /// C1: per-address page boundaries don't line up, so fetching "page N of each" both
    /// drops rows and mis-nets straddling transactions).
    /// </summary>
    public async Task<IReadOnlyList<LiteHistoryEntry>> GetHistoryAsync(int page = 1, CancellationToken ct = default)
    {
        const int pageSize = 25;
        // OWNED addresses — receive AND used change — or the netting above cannot work: a
        // send's change lands on an internal-chain address, and without that +change row the
        // "sent" entry shows the whole consumed input total (an aggregate of the coins the
        // selection happened to grab) instead of the amount actually sent, and any later
        // send FUNDED by change is invisible entirely (its spend rows live on the change
        // address). Found 2026-08-17 on the web wallet; receive-only is the share view, not
        // the ledger view.
        var addresses = OwnedAddresses;

        // Enough rows from EACH address to fill the merged window even if one address
        // supplied everything (100 = the endpoint's pageSize cap; beyond ~4 pages of
        // multi-address history a wallet-level endpoint is the real fix).
        var fetch = Math.Min(100, page * pageSize + pageSize);
        var merged = new Dictionary<string, LiteHistoryEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var address in addresses)
        {
            foreach (var e in await _reader.GetHistoryAsync(address, 1, fetch, ct))
            {
                merged[e.TxId] = merged.TryGetValue(e.TxId, out var prior)
                    ? prior with { Amount = Satoshis.Add(prior.Amount, e.Amount) }
                    : e;
            }
        }
        var window = merged.Values
            .Select(e => e with { Type = e.Amount >= 0 ? "received" : "sent" })
            .OrderByDescending(e => e.BlockHeight)
            .ThenByDescending(e => e.TxId, StringComparer.OrdinalIgnoreCase)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToList();
        // Each received row is stamped with where it stands against the chain (ReadPathVerification).
        return await _readPath.MarkHistoryAsync(window, addresses, ct);
    }

    /// <summary>Spendable satoshis right now: unspent, and past maturity if coinbase.</summary>
    public async Task<long> GetSpendableAsync(CancellationToken ct = default)
        => Satoshis.Sum((await GetSpendableUtxosAsync(ct)).Select(u => u.Utxo.Amount));

    /// <summary>
    /// The split behind the Balance card, from ONE utxo sweep — so the card can say WHY
    /// on-chain and spendable differ instead of guessing. The gap has three distinct
    /// causes with different user meanings: coinbases still ripening, incoming coins at
    /// 0-conf, and (by subtraction against the confirmed summary, which still counts
    /// outpoints the gateway has hidden as mempool-spent) coins leaving in an in-flight
    /// send. Same maturity rule as <see cref="GetSpendableUtxosAsync"/> — one source of truth.
    /// </summary>
    public async Task<LiteBalanceBreakdown> GetBalanceBreakdownAsync(CancellationToken ct = default)
    {
        long spendable = 0, immature = 0, incoming = 0, legacy = 0, unverified = 0, provenSpent = 0;
        var read = await ReadAllUtxosAsync(ct);
        foreach (var u in read.Coins)
        {
            var conf = TrustedConfirmations(u.Utxo);
            // Each total is held to the money there is (Satoshis.Add): the rows not proven are a
            // gateway's figures, and a plain sum of them wrapped round (review of 2026-12-23).
            if (conf == 0) incoming = Satoshis.Add(incoming, u.Utxo.Amount);           // nothing to prove until it is mined
            else if (u.ProvenSpent) provenSpent = Satoshis.Add(provenSpent, u.Utxo.Amount);   // listed, and proven gone
            else if (!u.Verified) unverified = Satoshis.Add(unverified, u.Utxo.Amount);  // the gateway's claim, not money
            else if (IsMature(u))
            {
                spendable = Satoshis.Add(spendable, u.Utxo.Amount);
                if (!Pq.PqAddress.IsValid(u.Address)) legacy = Satoshis.Add(legacy, u.Utxo.Amount);
            }
            else immature = Satoshis.Add(immature, u.Utxo.Amount);   // a confirmed coinbase still ripening
        }
        // Says when some address could not be read: the figures are then what was read, not
        // the wallet (bug-bounty report 2026-12-23).
        return new LiteBalanceBreakdown(spendable, immature, incoming, legacy, unverified, provenSpent) { Incomplete = !read.Complete };
    }

    // ── Address look-ahead ───────────────────────────────────────────────────────────────
    // A restore saves how many addresses it found in use, and the gateway it asked could have
    // under-reported (bug-bounty report 2026-11-06, third round): the saved count then hid every
    // coin further out, even after switching to an honest gateway, until the user restored again
    // — and nothing told them to. So once per unlocked session (a gateway change needs a restart,
    // so that is also once per gateway) the wallet looks one gap past each saved count for coins
    // it can PROVE and moves the count forward. It only ever moves forward, and only on proof, so
    // a lying gateway can neither shrink the view nor inflate it. Gateway mode only: the user's
    // own node is authoritative, and asking a bare node per address is expensive.
    private Task? _lookAhead;

    /// <summary>Whether the first coin read of a session starts the address look-ahead. The
    /// composition root switches it ON for every head (<c>AddLiteWallet</c>); a service built by
    /// hand leaves it off, so a caller that scripts its own data source is never read from a
    /// second flow it did not ask for.</summary>
    public bool LookAheadOnFirstRead { get; set; }

    private void StartLookAhead()
    {
        if (!LookAheadOnFirstRead || _verifier == null || _lookAhead != null || _wallet == null) return;
        _lookAhead = LookAheadAsync(_wallet);
    }

    private async Task LookAheadAsync(LiteHdWallet wallet)
    {
        try
        {
            await Task.Yield();   // never on the caller's read
            if (await _rotation.ExtendFromChainAsync(wallet, includePq: PqActivationHeight != null, CancellationToken.None))
                VerificationChanged?.Invoke();   // more addresses are owned now: pages re-read
        }
        catch { /* best effort — the next session looks again */ }
    }

    /// <summary>Completes when this session's address look-ahead has finished (tests await it).</summary>
    internal Task WhenLookAheadIdleAsync() => _lookAhead ?? Task.CompletedTask;

    // ── Pending-spent overlay ────────────────────────────────────────────────────────────
    // Outpoints THIS session just spent, kept out of every UTXO read until the gateway's own
    // view reflects the spend. The gateway folds a new mempool tx into its UTXO answers on a
    // ~2 s poll, so for a moment after a successful broadcast it still returns the consumed
    // coins — which froze the Send page's "spendable" label at the pre-send value and, worse,
    // let a rapid second send re-select the just-spent inputs (a guaranteed conflict at
    // broadcast). Same idea as SessionSentTxIds, applied to inputs instead of txids.
    //
    // Self-cleaning: when a WHOLE fetch no longer contains a tracked outpoint the gateway has
    // caught up and the entry is dropped (PendingSpentLapsed; a read that failed proves no
    // such thing). TTL backstop: if a "successful" broadcast in fact never
    // propagated, the coins would otherwise be hidden forever — after PendingSpentTtl we stop
    // filtering and let the gateway's answer stand (blocks are 30 s; 2 min is generous).
    internal static readonly TimeSpan PendingSpentTtl = TimeSpan.FromMinutes(2);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _pendingSpent =
        new(StringComparer.OrdinalIgnoreCase);

    private static string OutpointKey(string txId, int vout) => LiteOutpoint.Key(txId, vout);

    private void MarkPendingSpent(IEnumerable<LiteUtxo> inputs)
    {
        var now = DateTime.UtcNow;
        foreach (var u in inputs)
        {
            _pendingSpent[OutpointKey(u.TxId, u.Vout)] = now;
            // What a second gateway said about the coin before is void now: if a gateway lists it
            // again once this overlay lapses, it is asked about afresh before it can count.
            _spends?.NoteOwnSpend(u.TxId, u.Vout);
        }
    }

    /// <summary>
    /// Every unspent output across every revealed address, immature included, each marked with
    /// whether the wallet has PROVEN it (<see cref="LiteOwnedUtxo.Verified"/>). In gateway mode
    /// the rows are a claim until checked: a confirmed coin is verified against the chain exactly
    /// as the spend path verifies an input (funding tx hashes to its id, pays this address, is
    /// mined on the chain), a few inside this read and the rest in the background, and a proven
    /// coin carries the value the chain commits to, whatever the gateway said.
    /// <para>That proves the coin was created. Whether it has been SPENT since is a separate
    /// question no proof of the coin can answer (bug-bounty report 2026-11-06, sixth round: a
    /// gateway that went on listing a spent coin had it counted and announced, every proof
    /// genuine), so each proven coin is also put to a second gateway (<see cref="SpentCoinGuard"/>):
    /// it counts once nobody has shown a spend, and a coin whose spend is proven is marked
    /// <see cref="LiteOwnedUtxo.ProvenSpent"/>.</para>
    /// </summary>
    public async Task<IReadOnlyList<LiteOwnedUtxo>> GetAllUtxosAsync(CancellationToken ct = default)
        => (await ReadAllUtxosAsync(ct)).Coins;

    /// <summary>
    /// <see cref="GetAllUtxosAsync"/> for a caller that must know whether the read was WHOLE
    /// (<see cref="LiteCoinRead.Complete"/>; bug-bounty report 2026-12-23): the payment watcher,
    /// the balance card and a send, for which "that address could not be read" and "that address
    /// holds nothing" are different facts.
    /// </summary>
    public async Task<LiteCoinRead> ReadAllUtxosAsync(CancellationToken ct = default)
        => (await ReadAsync(forUser: false, ct)).Read;

    private async Task<(LiteCoinRead Read, bool SlowedDown)> ReadAsync(bool forUser, CancellationToken ct)
    {
        StartLookAhead();
        var owned = await ReadOwnedUtxosAsync(ct, forUser);
        // Proven, put to a second gateway, and remembered: ReadPathVerification (a pass-through
        // for the user's own node, whose word is authoritative).
        var read = new LiteCoinRead(await _readPath.MarkCoinsAsync(owned.Rows, _wallet, ct, owned.Unread), owned.Unread.Count == 0)
        {
            UnreadAddresses = owned.Unread,
            ReadAddresses = owned.Reached,
            FreshAddresses = _fresh.Keys.ToList(),
        };
        return (read, owned.SlowedDown);
    }

    // ── A read the user is waiting on ─────────────────────────────────────────────────────
    // "Send everything" and the move to post-quantum speak of EVERYTHING the wallet holds, so they
    // need every address read. They used to refuse whenever one could not be (review of
    // 2026-12-23), and a wallet of many addresses meets that all the time: the gateway allows 240
    // reads a minute, its "slow down" is not taken to another gateway, and each refusal asked the
    // user to "try again in a moment", which spent the same allowance again (second review). So
    // such a read goes back for the addresses it missed, and ONLY those, waiting as long as the
    // gateway says (PacedReread), and the payment watcher's own polls stand aside meanwhile.
    private readonly PacedReread _reread = new();
    private int _userReads;

    /// <inheritdoc />
    public bool ReadingForUser => Volatile.Read(ref _userReads) > 0;

    /// <summary>How a paced re-read waits — a test hands in its own clock.</summary>
    internal Func<TimeSpan, CancellationToken, Task> RereadPause { get => _reread.Pause; set => _reread.Pause = value; }

    private async Task<(LiteCoinRead Read, bool SlowedDown)> ReadForUserAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _userReads);
        try { return await ReadAsync(forUser: true, ct); }
        finally { Interlocked.Decrement(ref _userReads); }
    }

    /// <summary>What to say when addresses still could not be read after going back for them: the
    /// true reason, and what to do. A gateway holding the wallet back is not a bad connection, and
    /// trying again at once only uses the same allowance.</summary>
    private string StillUnreadMessage(LiteCoinRead read, bool slowedDown) => slowedDown
        ? $"The gateway limits how fast a wallet may read its coins, and {read.UnreadAddresses.Count} of this wallet's " +
          $"{read.UnreadAddresses.Count + read.ReadAddresses.Count} addresses could still not be read after waiting. Nothing was sent or moved. " +
          "Wait a minute before trying again (sooner only uses up the same allowance), or send a set amount, which needs only the coins that were read."
        : CoinReadFailedMessage;

    /// <summary>One address's coins as the source lists them, with a read that failed told apart
    /// from an address that holds nothing where the source can tell (<see cref="IUtxoLookup"/>).</summary>
    private async Task<UtxoLookup> LookUpUtxosAsync(string address, CancellationToken ct) =>
        _utxoLookup != null
            ? await _utxoLookup.LookUpUtxosAsync(address, ct)
            : new(true, await _reader.GetUtxosAsync(address, ct));

    /// <param name="Unread">The addresses whose listing could not be had (none: a whole read).</param>
    /// <param name="Reached">The addresses whose listing was had and whose coins are the wallet's.</param>
    /// <param name="SlowedDown">An address is unread because the source said "slow down".</param>
    private sealed record OwnedRows(List<LiteOwnedUtxo> Rows, List<string> Unread, List<string> Reached, bool SlowedDown);

    /// <summary>The gateway's rows as served — owned outputs minus this session's just-spent
    /// ones. NOTHING here is proven; callers that count coins go through
    /// <see cref="GetAllUtxosAsync"/>.</summary>
    /// <param name="forUser">The user is waiting on this read: go back, paced, for the addresses
    /// that could not be read (<see cref="PacedReread"/>).</param>
    private async Task<OwnedRows> ReadOwnedUtxosAsync(CancellationToken ct, bool forUser = false)
    {
        // Advance the PoW-verified tip in the background (self-throttled; no-op without a feed)
        // so the maturity clamp below sharpens over time without blocking the balance read.
        _ = _headerSync?.SyncAsync(CancellationToken.None);

        var wallet = RequireWallet();
        var legacy = Addresses.Concat(_rotation.UsedChangeAddresses(wallet)).ToList(); // receive + used change
        // The post-quantum addresses too once the fork has a height — their coins are tip evidence
        // as well (on the user's own node — see ObserveTip), which matters for a wallet whose coins
        // are ALL on BQ… (the state "Move to post-quantum" leads to): reading only legacy coins
        // first would never learn the tip, never open the gate, and hide the whole balance.
        // BQ coins are OWNED only once the gate is open.
        var postQuantum = PqActivationHeight != null && _rotation.PqRevealedCount > 0
            ? _rotation.PqAddresses(wallet).ToList()
            : [];

        var listings = new Dictionary<string, UtxoLookup>(StringComparer.Ordinal);
        foreach (var address in legacy.Concat(postQuantum))
            listings[address] = await LookUpUtxosAsync(address, ct);
        if (forUser) await _reread.RunAsync(listings, LookUpUtxosAsync, ct);

        List<LiteOwnedUtxo> RowsOf(List<string> addresses) =>
            addresses.SelectMany(address => listings[address].Coins.Select(u => new LiteOwnedUtxo(address, u))).ToList();
        var owned = RowsOf(legacy);
        ObserveTip(owned.Select(u => u.Utxo));
        var pqOwned = RowsOf(postQuantum);
        ObserveTip(pqOwned.Select(u => u.Utxo));
        var counted = PqActivated ? legacy.Concat(postQuantum).ToList() : legacy;
        if (PqActivated) owned.AddRange(pqOwned);

        // A post-quantum address that could not be read leaves the read short as well: its coins
        // may be owned, and they are the tip evidence that says whether they are.
        var unread = legacy.Concat(postQuantum).Where(address => !listings[address].Answered).ToList();
        var reached = counted.Where(address => listings[address].Answered).ToList();
        var slowedDown = unread.Any(address => listings[address].SlowDown);

        if (_pendingSpent.IsEmpty) return new(owned, unread, reached, slowedDown);

        // Reconcile the overlay against this fresh gateway view, then filter with what's left.
        var now = DateTime.UtcNow;
        var present = owned.Select(u => OutpointKey(u.Utxo.TxId, u.Utxo.OutputIndex))
                           .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, markedAt) in _pendingSpent)
        {
            if (PendingSpentLapsed(listed: present.Contains(key), readComplete: unread.Count == 0, age: now - markedAt))
                _pendingSpent.TryRemove(key, out _);
        }
        return new(_pendingSpent.IsEmpty
            ? owned
            : owned.Where(u => !_pendingSpent.ContainsKey(OutpointKey(u.Utxo.TxId, u.Utxo.OutputIndex))).ToList(), unread, reached, slowedDown);
    }

    /// <summary>
    /// When a just-spent coin stops being kept out of reads: the gateway's view has caught up
    /// with the spend — a WHOLE read that no longer lists the coin — or the backstop time is up.
    /// A read that failed for any address lists nothing for it, and that used to pass for
    /// "caught up" (found while checking bug-bounty report 2026-12-23): after one failed read the
    /// coins this session had just spent counted as spendable again while the gateway still
    /// listed them, were announced as received, and a second send could pick them as inputs.
    /// </summary>
    internal static bool PendingSpentLapsed(bool listed, bool readComplete, TimeSpan age) =>
        (readComplete && !listed) || age > PendingSpentTtl;

    private async Task<List<LiteOwnedUtxo>> GetSpendableUtxosAsync(CancellationToken ct)
        // Coinbase needs full maturity; everything else needs ≥1 confirmation. Confirmations are
        // capped to the PoW-verified tip (M3) so a gateway can't inflate them to make an immature
        // coinbase look spendable. Excluding 0-conf (security audit S7) keeps a gateway-fabricated
        // mempool output out of the spendable balance AND sidesteps unconfirmed-txid malleability
        // on this zero-fee chain — the verifier would reject a 0-conf input at spend time anyway.
        // And the coin must be PROVEN on the chain (2026-11-06): a row claiming confirmations is
        // still only a row.
        => Spendable(await ReadAllUtxosAsync(ct));

    /// <summary>The coins of a read that can be spent now: proven, and mature.</summary>
    private List<LiteOwnedUtxo> Spendable(LiteCoinRead read) => read.Coins.Where(u => u.Verified).Where(IsMature).ToList();

    /// <summary>THE maturity rule, written once (<see cref="ReadPathVerification.IsMature"/>).</summary>
    private bool IsMature(LiteOwnedUtxo u) => _readPath.IsMature(u.Utxo);

    /// <summary>Coins were listed and not one could be proven — the same words the send
    /// pipeline uses when an input fails its check.</summary>
    private static string NothingProvenMessage(SpendableCoins pick) =>
        $"Could not verify your coins against the chain: {pick.UnverifiedReason} Refresh and try again.";

    /// <summary>The coins did not cover the spend, and not every address could be read: the
    /// honest reason is the read, not the balance (bug-bounty report 2026-12-23 — it used to be
    /// "Insufficient spendable balance: 0 BLZ available").</summary>
    internal const string CoinReadFailedMessage =
        "Your coins could not all be read just now, so the wallet cannot tell what you have to spend. " +
        "Nothing was sent. Check your connection and try again in a moment.";

    private static string ShortfallMessage(SpendableCoins pick, long requested)
    {
        if (pick.ReadIncomplete) return CoinReadFailedMessage;
        if (pick.Spendable.Count == 0 && pick.UnverifiedSatoshis > 0) return NothingProvenMessage(pick);
        var text = $"Insufficient spendable balance: {AmountText(pick.Total)} BLZ available, {AmountText(requested)} BLZ requested.";
        return pick.UnverifiedSatoshis > 0
            ? text + $" ({AmountText(pick.UnverifiedSatoshis)} BLZ could not be verified against the chain.)"
            : text;
    }

    /// <summary>
    /// Picks the wallet's coins for a spend, largest first, under the one rule every spend's coins
    /// are held to (<see cref="ReadPathVerification.ProveSpendableAsync"/>): proven on the chain,
    /// not shown spent, mature. A coin that fails is passed over, so a row the gateway made up
    /// cannot be selected (it used to be picked first, being the largest, and failed the whole
    /// send at signing). Stops once <paramref name="needSatoshis"/> is covered (null = take
    /// everything) or <paramref name="maxCoins"/> are picked.
    /// </summary>
    /// <remarks>The pick is also held to what ONE transaction can carry (<see cref="LiteTxSize"/>):
    /// at most 26 post-quantum coins, fewer when legacy coins share the room.</remarks>
    private async Task<SpendableCoins> SelectProvenCoinsAsync(long? needSatoshis, Func<LiteOwnedUtxo, bool>? filter,
        int maxCoins, CancellationToken ct) =>
        await PickFromAsync(await ReadAllUtxosAsync(ct), needSatoshis, filter, maxCoins, ct);

    /// <summary>The same pick, from a read already in hand — so that a caller which had to read the
    /// wallet to know what to do does not read it a second time to do it.</summary>
    private async Task<SpendableCoins> PickFromAsync(LiteCoinRead read, long? needSatoshis, Func<LiteOwnedUtxo, bool>? filter,
        int maxCoins, CancellationToken ct)
    {
        var pick = await _readPath.ProveSpendableAsync(
            read.Coins.Where(u => filter == null || filter(u)), needSatoshis, maxCoins, ct,
            new TransactionRoom());
        // The pick says when it was made from part of the wallet, so a shortfall can name the read.
        return read.Complete ? pick : pick with { ReadIncomplete = true };
    }

    /// <summary>
    /// What "send everything" can move in one transaction right now, and what would stay for the
    /// next send (bug-bounty report 2026-11-30). For a wallet whose coins all fit one transaction
    /// this is the spendable balance and nothing left. Read from the same coins as
    /// <see cref="GetSpendableAsync"/>; the send itself re-checks against the coins it signs.
    /// </summary>
    /// <param name="waitForAll">The user has asked for "everything" and is waiting: go back, paced,
    /// for any address that could not be read before answering (second review of 2026-12-23).</param>
    public async Task<LiteMaxSend> GetMaxSendAsync(CancellationToken ct = default, bool waitForAll = false)
    {
        var read = waitForAll ? (await ReadForUserAsync(ct)).Read : await ReadAllUtxosAsync(ct);
        return LiteTxSize.Fit(Spendable(read).Select(u => (u.Address, u.Utxo.Amount))) with { Incomplete = !read.Complete };
    }

    /// <summary>The amount asked for is in the wallet, but not in coins one transaction can carry.</summary>
    private static string TooManyCoinsMessage(SpendableCoins pick, long requested) =>
        $"Sending {AmountText(requested)} BLZ would need more coins than one transaction can carry " +
        $"({MostCoinsText(pick.Spendable)}). " +
        $"The most you can send in one transaction right now is {AmountText(pick.Total)} BLZ: send that, then send the rest.";

    /// <summary>How many coins one transaction carries, said of the kinds of coin that filled this one. It read
    /// "at most 26 post-quantum coins" whatever the wallet held, so a wallet of legacy coins alone was told
    /// about coins it does not have (bug-bounty round 2026-12-23).</summary>
    private static string MostCoinsText(IReadOnlyCollection<LiteOwnedUtxo> picked)
    {
        var postQuantum = picked.Any(u => BlazecoinAddress.IsPostQuantum(u.Address));
        var legacy = picked.Any(u => !BlazecoinAddress.IsPostQuantum(u.Address));
        if (!postQuantum) return $"at most {TransactionRoom.MostLegacyInputs} legacy coins";
        if (!legacy) return $"at most {TransactionRoom.MostPostQuantumInputs} post-quantum coins";
        return $"at most {TransactionRoom.MostPostQuantumInputs} post-quantum coins or {TransactionRoom.MostLegacyInputs} legacy coins, " +
               "and fewer of each when both are spent together";
    }

    /// <summary>
    /// Send a specific amount: select mature coins (largest-first) to cover it, sign
    /// client-side at zero fee (the chain's normal case), relay through the gateway.
    /// </summary>
    public async Task<LiteSendResult> SendAsync(string destinationAddress, long amountSatoshis, CancellationToken ct = default)
    {
        if (NotAnAddress(destinationAddress) is string notAnAddress) return new LiteSendResult(false, null, notAnAddress);
        // Largest-first keeps input counts (and tx size) small on a zero-fee chain; only coins
        // proven on the chain are picked (see SelectProvenCoinsAsync).
        var pick = await SelectProvenCoinsAsync(amountSatoshis, filter: null, int.MaxValue, ct);
        if (pick.Total < amountSatoshis)
            return new LiteSendResult(false, null,
                pick.Total + pick.NoRoomSatoshis >= amountSatoshis
                    ? TooManyCoinsMessage(pick, amountSatoshis)       // the coins are there; they do not fit one transaction
                    : ShortfallMessage(pick, amountSatoshis));
        var inputs = pick.Spendable.Select(ToInput).ToList();

        if (PqSpendGate(destinationAddress, inputs) is string refused)
            return new LiteSendResult(false, null, refused);

        // Change: post-quantum once the fork is active (the wallet's current BQ… address), else a
        // FRESH internal-chain legacy address (BIP44 change chain) that only advances if change is
        // actually created — so a BQ change never leaves a gap in the legacy chain.
        var wallet = RequireWallet();
        var change = await ChangeTargetAsync(wallet);
        var result = await _pipeline.ExecuteAsync(destinationAddress, inputs, amountSatoshis,
            change.Address, WalletKeyResolver(), ct,
            onChangeUsed: change.IsPostQuantum ? null : () => _rotation.AdvanceChangeAsync(),
            pqKeyResolver: PqKeyResolver());
        if (result.Success) MarkPendingSpent(inputs); // keep the consumed coins out of reads until the gateway catches up
        return result;
    }

    /// <summary>Why <paramref name="destination"/> cannot be paid, or null when it is an address.
    /// Asked before any coin is counted or proven (audit 2026-11-09): a caller other than the Send
    /// page — which checks at Review — used to be answered about its balance instead.</summary>
    private static string? NotAnAddress(string? destination) =>
        BlazecoinAddress.IsValid(destination?.Trim())
            ? null
            : $"'{destination}' is not a valid Blazecoin address (B… or BQ…). Nothing was sent.";

    private static LiteUtxo ToInput(LiteOwnedUtxo u)
        => new(u.Utxo.TxId, u.Utxo.OutputIndex, u.Utxo.Amount, u.Address, u.Utxo.ScriptPubKey, u.Utxo.BlockHeight);

    /// <summary>Where a spend's change goes (2026-09-28: it was legacy-only, so every spend of a BQ…
    /// coin returned its change to an ECDSA address).</summary>
    internal sealed record ChangeTarget(string Address, bool IsPostQuantum);

    private async Task<ChangeTarget> ChangeTargetAsync(LiteHdWallet wallet)
        => PqActivated
            ? new ChangeTarget(await _rotation.EnsurePqAddressAsync(wallet), IsPostQuantum: true)
            : new ChangeTarget(_rotation.NextChangeAddress(wallet), IsPostQuantum: false);

    /// <summary>
    /// Where incoming coins that the WALLET routes (a legacy-key sweep, a move to post-quantum)
    /// land: the current BQ… address once the fork is active, else the current legacy receive
    /// address. Payers still get whichever kind the Receive page shows.
    /// </summary>
    public async Task<string> GetInternalDestinationAsync(CancellationToken ct = default)
    {
        var wallet = RequireWallet();
        return await IsPqActivatedAsync(ct) ? await _rotation.EnsurePqAddressAsync(wallet) : Address;
    }

    /// <summary>How many legacy inputs one move takes at most — a legacy input is ~148 bytes, so this
    /// stays far below the 100 KB standard size (the rest moves on the next run).</summary>
    public const int MaxInputsPerMove = 400;

    /// <summary>
    /// Moves every spendable LEGACY coin (up to <see cref="MaxInputsPerMove"/>, largest first) to the
    /// wallet's post-quantum address in ONE send with ONE output and no change — the lite wallet's
    /// "Move everything to post-quantum". Refused before the fork. Coins already on BQ… are left alone.
    /// The pipeline broadcasts once (its duplicate recovery and P2P fallback included); the caller
    /// must not repeat a move whose result it could not see — rescan instead.
    /// </summary>
    public async Task<LiteMoveResult> MoveLegacyToPostQuantumAsync(CancellationToken ct = default)
    {
        var wallet = RequireWallet();
        // ONE read serves the whole move (it was two, back to back, each of every address), and it
        // goes back for the addresses it missed before giving up on them.
        var (read, slowedDown) = await ReadForUserAsync(ct);
        var legacy = Spendable(read)
            .Where(u => !Pq.PqAddress.IsValid(u.Address))
            .OrderByDescending(u => u.Utxo.Amount)
            .ToList();
        if (!PqActivated)
            return new LiteMoveResult(false, null, 0, 0, legacy.Count, PqUnavailableReason);
        // "Everything" needs a whole read (review of 2026-12-23): with an address unread this said
        // "there are no legacy coins to move", or moved part and called the rest none.
        if (!read.Complete)
            return new LiteMoveResult(false, null, 0, 0, legacy.Count, StillUnreadMessage(read, slowedDown));
        if (legacy.Count == 0)
            return new LiteMoveResult(false, null, 0, 0, 0, "There are no legacy coins to move — everything spendable is already on a post-quantum address.");

        // Largest first, proven on the chain (a legacy row the gateway made up is passed over).
        var pick = await PickFromAsync(read, needSatoshis: null,
            u => !Pq.PqAddress.IsValid(u.Address), MaxInputsPerMove, ct);
        if (pick.Spendable.Count == 0)
            return new LiteMoveResult(false, null, 0, 0, legacy.Count, NothingProvenMessage(pick));
        var batch = pick.Spendable;
        var inputs = batch.Select(ToInput).ToList();
        var destination = await _rotation.EnsurePqAddressAsync(wallet);
        var result = await _pipeline.ExecuteAsync(destination, inputs, amountSatoshis: null, destination,
            WalletKeyResolver(), ct, pqKeyResolver: PqKeyResolver());
        if (!result.Success)
            return new LiteMoveResult(false, null, 0, 0, legacy.Count, result.Error);
        MarkPendingSpent(inputs);
        return new LiteMoveResult(true, result.TxId, batch.Count, Satoshis.Sum(batch.Select(u => u.Utxo.Amount)), legacy.Count - batch.Count, null, result.Unconfirmed);
    }

    /// <summary>The activation gate for a spend: a BQ destination or a P2PQH input before
    /// H_Q is refused with a plain reason (§3.6 — early payments park, early spends fail).
    /// Null = the spend may proceed.</summary>
    private string? PqSpendGate(string destinationAddress, IEnumerable<LiteUtxo> inputs)
    {
        if (PqActivated) return null;
        if (Pq.PqAddress.TryDecode(destinationAddress) != null)
            return "This wallet can't pay a post-quantum (BQ…) address yet — coins sent before the post-quantum fork " +
                   "would be parked until it activates. " + PqUnavailableReason;
        if (inputs.Any(u => u.IsPostQuantum))
            return "Post-quantum coins can't be spent before the post-quantum fork activates — the network would reject the transaction. " + PqUnavailableReason;
        return null;
    }

    /// <summary>
    /// Send the ENTIRE spendable balance to one address (no change output). Because the
    /// chain is zero-fee the whole verified input total lands at the destination. The exact
    /// amount is only known after chain-verification, so max always sweeps every mature coin
    /// that ONE transaction can carry (<see cref="GetMaxSendAsync"/>): a wallet with more coins
    /// than that sends the largest and keeps the rest for the next send, where it used to fail
    /// outright (bug-bounty report 2026-11-30).
    /// </summary>
    /// <param name="reviewedSatoshis">The amount the user was shown and approved. When given, the
    /// sweep goes ahead only if the coins picked at this moment add up to exactly that; otherwise
    /// nothing is sent and the result carries the new amount (<see cref="LiteSendResult.SpendableNow"/>).
    /// A payment that arrived after the review used to be swept out with the rest, so more moved
    /// than the figure approved (bug-bounty report 2026-11-30). The check is on the very coins about
    /// to be signed, so there is no gap between it and the send.</param>
    public async Task<LiteSendResult> SendMaxAsync(string destinationAddress, long? reviewedSatoshis = null, CancellationToken ct = default)
    {
        if (NotAnAddress(destinationAddress) is string notAnAddress) return new LiteSendResult(false, null, notAnAddress);
        // "Everything" needs a whole read (review of 2026-12-23). With an address unread this said
        // "there are no spendable coins", or "your spendable balance changed … it is now" a figure
        // that was only the part read, and offered that part to be confirmed as the whole. So the
        // read goes back for what it missed, and "max" of part of the wallet is still never sent.
        var (read, slowedDown) = await ReadForUserAsync(ct);
        if (!read.Complete) return new LiteSendResult(false, null, StillUnreadMessage(read, slowedDown));
        var pick = await PickFromAsync(read, needSatoshis: null, filter: null, int.MaxValue, ct);
        if (pick.Spendable.Count == 0)
            return new LiteSendResult(false, null,
                pick.UnverifiedSatoshis > 0 ? NothingProvenMessage(pick) : "There are no spendable coins to send.");
        if (reviewedSatoshis is long reviewed && pick.Total != reviewed)
            return new LiteSendResult(false, null,
                $"Your spendable balance changed since you reviewed this payment: it was {AmountText(reviewed)} BLZ and is now {AmountText(pick.Total)} BLZ. Nothing was sent. Check the new amount and confirm again.")
            { SpendableNow = pick.Total };

        var inputs = pick.Spendable.Select(ToInput).ToList();
        if (PqSpendGate(destinationAddress, inputs) is string refused)
            return new LiteSendResult(false, null, refused);

        var result = await _pipeline.ExecuteAsync(destinationAddress, inputs, amountSatoshis: null, Address, WalletKeyResolver(), ct,
            pqKeyResolver: PqKeyResolver());
        if (result.Success) MarkPendingSpent(inputs); // keep the swept coins out of reads until the gateway catches up
        return result;
    }

    /// <summary>
    /// What a legacy WIF private key (2014-era wallet export, prefix 154) holds on-chain —
    /// shown to the user BEFORE committing to a sweep.
    /// </summary>
    public async Task<LiteWifCheck> CheckWifAsync(string wif, CancellationToken ct = default)
    {
        var holding = await LoadWifHoldingAsync(wif, ct);
        if (holding == null)
            return new LiteWifCheck(false, "That doesn't look like a valid Blazecoin private key (WIF). Check for typos — keys are case-sensitive.", null, 0, 0, 0);

        try
        {
            if (holding.CoinsNotRead)
                return new LiteWifCheck(true, KeyCoinsNotReadMessage, holding.Address, 0, 0, 0) { CoinsNotRead = true };
            return new LiteWifCheck(true, null, holding.Address,
                Satoshis.Sum(holding.Spendable.Select(u => u.Amount)), holding.ImmatureSatoshis, holding.All.Count,
                holding.UnverifiedSatoshis, holding.UnconfirmedSatoshis, holding.UnverifiedReason)
            { BeyondOneSweepSatoshis = holding.BeyondOneSweepSatoshis };
        }
        finally { holding.Key.Dispose(); } // the check only needs the address; wipe the key now
    }

    /// <summary>
    /// Sweeps what a legacy WIF key PROVABLY holds into this wallet's current receive address:
    /// only coins already proven on the chain go in, so a row the gateway made up — or a genuine
    /// payment not yet mined — can no longer fail the whole sweep and strand the real coins
    /// (the pipeline verifies every input again before signing, C1/M3, and stops on any failure).
    /// Signed with the imported key on-device, then broadcast.
    /// The imported key is held only for the duration of the call — the mnemonic remains the
    /// wallet's single backup.
    /// </summary>
    public async Task<LiteSendResult> SweepWifAsync(string wif, CancellationToken ct = default)
    {
        RequireWallet();   // an unlocked wallet before any chain work
        var holding = await LoadWifHoldingAsync(wif, ct);
        if (holding == null)
            return new LiteSendResult(false, null, "That doesn't look like a valid Blazecoin private key (WIF).");

        try
        {
            if (holding.CoinsNotRead) return new LiteSendResult(false, null, KeyCoinsNotReadMessage);
            if (holding.Spendable.Count == 0)
                return new LiteSendResult(false, null,
                    holding.UnverifiedSatoshis > 0
                        ? $"Could not verify this key's coins against the chain: {holding.UnverifiedReason} Refresh and try again, or switch gateway in Settings."
                        : holding.UnconfirmedSatoshis > 0
                            ? "This key's coins are not confirmed yet — sweep them after their first confirmation (about 30 seconds)."
                            : "That key holds no spendable coins (freshly mined coins need 30 confirmations first).");

            // Post-quantum once the fork is active (the imported key's coins are ECDSA; the sweep is
            // the moment to put them behind ML-DSA), else the current legacy receive address. Chosen
            // after the key's coins were read: their heights are evidence of the tip as well.
            var destination = await GetInternalDestinationAsync(ct);
            var inputs = holding.Spendable.Select(u => new LiteUtxo(u.TxId, u.OutputIndex, u.Amount, holding.Address, BlockHeight: u.BlockHeight)).ToList();
            return await _pipeline.ExecuteAsync(destination, inputs, amountSatoshis: null, destination,
                keyResolver: _ => holding.Key, ct);
        }
        finally { holding.Key.Dispose(); } // wipe the imported key the moment the sweep is done
    }

    /// <param name="All">The coins the gateway lists for the key, each once; not proven.</param>
    /// <param name="Spendable">Proven on the chain and mature, largest first, each carrying the
    /// value the chain commits to.</param>
    /// <param name="BeyondOneSweepSatoshis">Confirmed coins listed that one sweep has no room for. Not examined:
    /// they wait for the next.</param>
    private sealed record WifHolding(Key Key, string Address, IReadOnlyList<LiteChainUtxo> All, List<LiteChainUtxo> Spendable,
        long ImmatureSatoshis, long UnverifiedSatoshis, long UnconfirmedSatoshis, string? UnverifiedReason, long BeyondOneSweepSatoshis)
    {
        /// <summary>The key's coins could not be read: nothing above says what it holds.</summary>
        public bool CoinsNotRead { get; init; }
    }

    /// <summary>The key is good and nobody could say what it holds (review of 2026-12-23): said, where the
    /// page used to read "This key holds no spendable coins right now".</summary>
    internal const string KeyCoinsNotReadMessage =
        "This key's coins could not be read just now, so the wallet cannot tell what it holds. " +
        "Nothing was swept. Check your connection and try again in a moment.";

    /// <summary>
    /// Shared WIF parse + chain lookup for check and sweep (one truth for both). In gateway mode
    /// the rows are a claim until checked, exactly as on the balance path: a coin counts only once
    /// its funding transaction hashes to its id, pays this key's address and is proven mined — and
    /// then at the value the chain commits to, whatever the gateway said (bug-bounty report
    /// 2026-11-06, third round: this flow summed the rows as served, so "Recoverable now" showed
    /// whatever a gateway listed, and one made-up row then failed the whole sweep). The checks run
    /// here, largest coin first — the user is waiting on exactly these.
    /// The caller OWNS the returned <see cref="WifHolding.Key"/> and must dispose it —
    /// NBitcoin's Key zeroizes its secret on Dispose (security audit S5).
    /// </summary>
    private async Task<WifHolding?> LoadWifHoldingAsync(string wif, CancellationToken ct)
    {
        Key key;
        try { key = new BitcoinSecret(wif.Trim(), BlazecoinNetwork.Instance).PrivateKey; }
        catch (FormatException) { return null; }

        var address = key.GetAddress(ScriptPubKeyType.Legacy, BlazecoinNetwork.Instance).ToString();
        // Read through the lookup that tells a read that failed from a key that holds nothing
        // (review of 2026-12-23): the plain reader answers both with an empty list.
        var listing = await LookUpUtxosAsync(address, ct);
        if (!listing.Answered)
            return new WifHolding(key, address, [], [], 0, 0, 0, null, 0) { CoinsNotRead = true };
        // Nothing here is taken as proven beforehand, and a coin listed twice is still one coin.
        var rows = ReadPathVerification.OncePerCoin(listing.Coins.Select(u => new LiteOwnedUtxo(address, u, Verified: false)));
        // On the user's own node the key's coins say how high the chain is, as the wallet's own do
        // (bug-bounty round 2026-12-23). A gateway's rows say nothing of it (ObserveTip).
        ObserveTip(rows.Select(u => u.Utxo));

        // The key's coins are held to the SAME rule as a send's (audit 2026-11-09: this flow used
        // to prove them its own way and read whatever the spent-coin guard had last been told):
        // proven now, a second gateway asked afresh, mature by what the proof says.
        var listed = rows.OrderByDescending(u => u.Utxo.Amount).ToList();
        var examined = listed;
        long beyondOneSweep = 0;
        if (_verifier != null)
        {
            // Each coin has to be proven with the user waiting, so no more than this many are examined in
            // one pass (fewer than a transaction has room for): the rest wait for the next.
            var confirmed = listed.Where(u => TrustedConfirmations(u.Utxo) > 0).ToList();
            var left = confirmed.Skip(MaxInputsPerMove).ToHashSet();
            beyondOneSweep = Satoshis.Sum(left.Select(u => u.Utxo.Amount));
            examined = listed.Where(u => !left.Contains(u)).ToList();
        }

        // And only what ONE standard transaction can carry, whoever lists the coins (bug-bounty report
        // 2026-12-23). The count above was the only limit, and it applies only where coins are proven: with
        // the user's own node a key with 700 coins was offered whole, and its sweep then failed every time as
        // above 100,000 bytes. The room is the one every other spend is picked to, sized for THIS key's inputs.
        var proved = await _readPath.ProveSpendableAsync(examined, needSatoshis: null, int.MaxValue, ct,
            TransactionRoom.ForLegacyKey(key.PubKey.IsCompressed));
        beyondOneSweep += proved.NoRoomSatoshis;
        return new WifHolding(key, address, rows.Select(u => u.Utxo).ToList(), proved.Spendable.Select(u => u.Utxo).ToList(),
            proved.ImmatureSatoshis, proved.UnverifiedSatoshis, proved.UnconfirmedSatoshis, proved.UnverifiedReason, beyondOneSweep);
    }

    /// <summary>Maps every owned address — revealed receive slots AND used internal-chain
    /// change slots — to its derivation key, so change coins are spendable too.</summary>
    private Func<string, Key> WalletKeyResolver()
    {
        var wallet = RequireWallet();
        var byAddress = new Dictionary<string, Key>(StringComparer.Ordinal);
        for (var i = 0; i < _rotation.RevealedCount; i++)
            byAddress[wallet.GetReceiveAddress(i)] = wallet.GetPrivateKey(i);
        for (var i = 0; i < _rotation.ChangeCount; i++)
            byAddress[wallet.GetChangeAddress(i)] = wallet.GetPrivateKey(i, change: true);
        return address => byAddress.TryGetValue(address, out var key)
            ? key
            : throw new InvalidOperationException($"No private key for input address {address}.");
    }

    /// <summary>The post-quantum twin of <see cref="WalletKeyResolver"/>: maps every revealed
    /// BQ address to its slot and derives the ML-DSA-44 key on demand (each derivation is a
    /// fresh KeyGen from the slot seed — nothing PQ-secret is cached between sends).</summary>
    private Func<string, Pq.PqKey> PqKeyResolver()
    {
        var wallet = RequireWallet();
        var slotByAddress = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < _rotation.PqRevealedCount; i++)
            slotByAddress[wallet.GetPqAddress(i)] = i;
        return address => slotByAddress.TryGetValue(address, out var slot)
            ? wallet.GetPqKey(slot)
            : throw new InvalidOperationException($"No post-quantum key for input address {address}.");
    }

    // ── Message signing (proof of address control) ──────────────────────────────────────

    /// <summary>
    /// Signs <paramref name="message"/> with the private key of one of the wallet's own
    /// receive addresses (defaults to the current one). The signature proves control of that
    /// address without revealing the key — for exchange listings, giveaways, disputes.
    /// Verification is the pure <see cref="BlazecoinMessage.Verify(string,string,string)"/>.
    /// </summary>
    public (string Address, string Signature) SignMessage(string message, string? withAddress = null)
    {
        var wallet = RequireWallet();
        var index = withAddress == null
            ? RevealedCount - 1
            : TryFindSlot(withAddress)
                ?? throw new InvalidOperationException("That address does not belong to this wallet.");
        return (wallet.GetReceiveAddress(index), wallet.SignMessage(index, message ?? string.Empty));
    }

    /// <summary>The revealed receive slot owning <paramref name="address"/>, or null — the
    /// ONE place address→slot resolution lives (audit round-3 F4).</summary>
    private int? TryFindSlot(string address)
    {
        var wallet = RequireWallet();
        for (var i = 0; i < RevealedCount; i++)
            if (wallet.GetReceiveAddress(i) == address) return i;
        return null;
    }

    private static string AmountText(long satoshis) => (satoshis / (decimal)BlazecoinChain.Coin).ToString("0.########");
}
