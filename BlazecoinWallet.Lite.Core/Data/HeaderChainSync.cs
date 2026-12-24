using NBitcoin;
using NBitcoin.DataEncoders;
using BlazecoinWallet.Lite;

namespace BlazecoinWallet.Lite.Data;

/// <summary>A verified point on the header chain — everything needed to extend from here:
/// the block's height, its id (SHA256d), the nBits the NEXT header's difficulty is
/// verified against, its timestamp (<paramref name="Time"/> — the parent-time input of the
/// Era-3 Phoenix-413 rule), and the Phoenix anchor once the chain has crossed H_A
/// (<paramref name="AnchorBits"/> = block H_A's nBits, <paramref name="AnchorParentTime"/> =
/// block H_A−1's timestamp; both 0 until captured). The anchor rides in the record so the
/// persisted tip stays self-sufficient across restarts after the fork.</summary>
public sealed record HeaderCheckpoint(long Height, string Hash, uint Bits,
    long Time = 0, uint AnchorBits = 0, long AnchorParentTime = 0)
{
    /// <summary>Compact "height:hash:bits:time:anchorBits:anchorParentTime" wire form for the
    /// state store (the legacy 3-part form parses too — it can only describe a pre-fork tip,
    /// where the extra fields are refilled by the next forward sync).</summary>
    public string Serialize() => $"{Height}:{Hash}:{Bits}:{Time}:{AnchorBits}:{AnchorParentTime}";

    public static HeaderCheckpoint? TryParse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var parts = s.Split(':');
        if (parts.Length != 3 && parts.Length != 6) return null;
        if (!long.TryParse(parts[0], out var h) || parts[1].Length != 64 || !uint.TryParse(parts[2], out var b))
            return null;
        if (parts.Length == 3)
            return new HeaderCheckpoint(h, parts[1], b);
        if (long.TryParse(parts[3], out var t) && uint.TryParse(parts[4], out var ab) && long.TryParse(parts[5], out var apt))
            return new HeaderCheckpoint(h, parts[1], b, t, ab, apt);
        return null;
    }
}

/// <summary>Where a block stands against the wallet's verified chain (see
/// <see cref="HeaderChainSync.LocateAsync"/>).</summary>
public enum ChainMembership
{
    /// <summary>Proven to be the chain's block at its height.</summary>
    OnChain,
    /// <summary>Proven NOT to be the chain's block at the claimed height — the data source lied.</summary>
    NotOnChain,
    /// <summary>The claimed height is above everything verified so far; retry after the header sync.</summary>
    NotYetVerified,
    /// <summary>No verdict: no header feed, no usable height claim, or the feed failed mid-check.</summary>
    CannotCheck,
}

/// <summary>A <see cref="ChainMembership"/> verdict plus the block's trustless height when on-chain.</summary>
public sealed record BlockLocation(ChainMembership Membership, long? Height = null);

/// <summary>
/// Optional header feed: a source that serves raw 80-byte block headers by height range. The
/// gateway implements it (a daemon passthrough); a bare personal node need not, so it lives
/// apart from <see cref="IChainReader"/> (ISP — only <see cref="HeaderChainSync"/> depends on it).
/// </summary>
public interface IHeaderReader
{
    /// <summary>Raw header hexes for heights [fromHeight, fromHeight+count), in order. Returns
    /// fewer than requested (or empty) at the tip, and empty on any failure — never throws.</summary>
    Task<IReadOnlyList<string>> GetHeadersAsync(long fromHeight, int count, CancellationToken ct = default);

    /// <summary>
    /// The same read, saying WHO served it (audit 2026-11-09: who served a batch is a fact of the
    /// batch — it used to be remembered beside the feed, where a later read overwrote it). With
    /// <paramref name="notFrom"/> the read is steered away from those gateways' servers, and
    /// comes back EMPTY when it cannot be: headers that place a block must not come from the
    /// party whose word is being checked. The default is a feed with one source — nobody to name,
    /// and nobody else to ask.
    /// </summary>
    async Task<HeaderBatch> GetHeaderBatchAsync(long fromHeight, int count,
        IReadOnlyCollection<Uri>? notFrom = null, CancellationToken ct = default) =>
        notFrom is { Count: > 0 } ? HeaderBatch.Nothing : new(await GetHeadersAsync(fromHeight, count, ct));
}

/// <summary>Headers and the gateway that served them (<see cref="Source"/> is null when the feed
/// cannot tell gateways apart: a single gateway, a client with no failover list).</summary>
public sealed record HeaderBatch(IReadOnlyList<string> Headers, Uri? Source = null)
{
    public static readonly HeaderBatch Nothing = new([]);
}

/// <summary>Whether a gateway other than the one that served a header run could be asked.</summary>
public enum SecondGateway
{
    /// <summary>Another gateway answered; <see cref="HeaderSecondOpinion.RawHeader"/> is its header at
    /// that height, or null when it has not seen that height yet.</summary>
    Answered,
    /// <summary>Another gateway is configured but did not answer (unreachable, timed out, error).</summary>
    Unavailable,
    /// <summary>No other gateway is configured — there is nobody else to ask.</summary>
    None,
}

/// <summary>A second gateway's word on the header at a height (see <see cref="IHeaderCrossCheck"/>).</summary>
public sealed record HeaderSecondOpinion(SecondGateway Status, string? RawHeader);

/// <summary>
/// Optional capability of an <see cref="IHeaderReader"/> (the <see cref="ISpendCrossCheck"/> pattern):
/// the raw header at a height from a gateway OTHER than the ones the caller names — the gateway
/// that served the run being checked. The sync puts every run of verified headers to it before the
/// verified tip moves (bug-bounty report 2026-11-07: with the two-hour clock rule alone, one gateway
/// could still forge the chain cheaply — see <see cref="HeaderChainValidator"/>).
/// </summary>
public interface IHeaderCrossCheck
{
    /// <param name="servedBy">Who served the headers in question (<see cref="HeaderBatch.Source"/>);
    /// no server of theirs is asked. Empty = unknown, so there is nobody to ask instead
    /// (<see cref="SecondGateway.None"/>). Passed by the caller, never remembered here (audit 2026-11-09).</param>
    Task<HeaderSecondOpinion> HeaderFromAnotherGatewayAsync(long height, IReadOnlyCollection<Uri> servedBy, CancellationToken ct = default);
}

/// <summary>How the last attempt to move the verified tip fared: with a second gateway, or — the
/// last three — with the wallet's own rules for giving up blocks it has verified.</summary>
public enum HeaderCorroboration
{
    /// <summary>A second gateway served the same header hash at the run's top height; the tip moved.</summary>
    Confirmed,
    /// <summary>A second gateway served a DIFFERENT header at that height; the run was discarded and the tip held.</summary>
    Contradicted,
    /// <summary>A second gateway exists but gave no usable answer (unreachable, or not yet at that height); the tip held.</summary>
    Unavailable,
    /// <summary>Only one gateway is configured, so the run stood on its own proof-of-work; the tip moved.</summary>
    NoSecondGateway,
    /// <summary>The feed said the wallet's newest block was replaced, but did not show a valid longer
    /// chain from a block the wallet trusts; nothing was changed and the tip held (bug-bounty report 2026-12-23).</summary>
    RollbackUnproven,
    /// <summary>The chain the feed offers leaves the wallet's below the shipped checkpoint, or further
    /// back than one rollback may go (<see cref="HeaderRollbackLimits.MaxDepth"/>); the tip held.</summary>
    RollbackTooDeep,
    /// <summary>This session has given up as many verified blocks as it may
    /// (<see cref="HeaderRollbackLimits.MaxSessionDepth"/>); the tip held until the app is started
    /// again. Apart from <see cref="RollbackTooDeep"/> because what the user can do about it differs
    /// (review of 2026-12-23).</summary>
    RollbackSessionSpent,
    /// <summary>The feed served a header at a shipped anchor height that is not the shipped anchor's
    /// block; everything it served with it was discarded and the tip held.</summary>
    AnchorContradicted,
}

/// <summary>
/// Trustless verification of a forward run of block headers (the M3 residual: the maturity /
/// confirmation display previously trusted the gateway's tip scalar outright). Anchored at a
/// shipped checkpoint, each header is checked for (1) scrypt proof-of-work meeting its own
/// target, (2) that target being in range, (3) linkage to the prior header, (4) the difficulty
/// the retarget rule requires (a ±10% band before Phoenix-413, the exact value after it), and
/// (5) a timestamp no more than two hours ahead of this device's clock. Forging a chain that
/// passes all five requires real mining work bounded by the retarget rule, so the verified tip
/// cannot be inflated by a lying gateway — which is exactly what the maturity gate needs.
/// <para>Rule 5 is what makes rule 4 mean anything after Phoenix-413, where the required target
/// is computed from the PARENT's timestamp: without it (bug-bounty report 2026-11-06) a gateway
/// could date its headers days ahead, which drives the required target to the easiest the chain
/// allows — every forged header after the first then cost about 2^20 scrypt hashes instead of
/// the ~2^34 the real chain demands, and a run of them became "the verified chain".</para>
/// <para>Rule 5 is necessary, not sufficient (bug-bounty report 2026-11-07, Juan Alfonsus): the
/// Phoenix anchor is frozen at the fork while the clock keeps moving, so the LATEST time a header
/// may claim drifts away from the anchor at one second per second. One header stamped now+2h on top
/// of a checkpoint that is a day old eases every header after it by 2^((1 day + 2 h) / 3.44 h) ≈ 190×,
/// and the shipped checkpoint reaches powLimit within two days of its harvest. No per-header rule can
/// close that: a genuine stall and a forged one look the same header by header, and a bound on the
/// gap to the parent is defeated by chaining gaps (the whole forged chain then costs about three real
/// blocks). What closes it is the rule the rest of the lite wallet lives by — one gateway's word is not
/// enough: <see cref="HeaderChainSync"/> moves the verified tip only when a second gateway reproduces
/// the run's top header hash (<see cref="IHeaderCrossCheck"/>). Forging the verified chain then takes
/// every configured gateway, not one.</para>
/// </summary>
public static class HeaderChainValidator
{
    /// <summary>How far ahead of the clock a block's timestamp may be — the node's
    /// MAX_FUTURE_BLOCK_TIME (2 hours).</summary>
    public const long MaxFutureBlockTimeSeconds = 2 * 60 * 60;

    /// <summary>Extends <paramref name="from"/> by the given ordered raw headers. Returns the new
    /// verified tip and a null error on success; on the first bad header returns the last GOOD
    /// tip reached plus the reason (so a partially-valid batch still advances honestly).
    /// <paramref name="onAccepted"/> fires once per verified header (height + hash), so a caller
    /// can index the chain for per-tx height lookups.</summary>
    /// <param name="now">The device's clock (null = the system clock). A header dated more than
    /// <see cref="MaxFutureBlockTimeSeconds"/> past it is refused.</param>
    public static (HeaderCheckpoint Tip, string? Error) Extend(
        HeaderCheckpoint from, IReadOnlyList<string> rawHeaders, Network network,
        Action<HeaderCheckpoint>? onAccepted = null, DateTimeOffset? now = null)
    {
        var factory = network.Consensus.ConsensusFactory;
        var tip = from;
        var latestAllowed = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() + MaxFutureBlockTimeSeconds;

        for (var i = 0; i < rawHeaders.Count; i++)
        {
            var height = from.Height + i + 1;

            BlockHeader header;
            try
            {
                header = factory.CreateBlockHeader();
                var stream = new BitcoinStream(Encoders.Hex.DecodeData(rawHeaders[i])) { ConsensusFactory = factory };
                header.ReadWrite(stream);
            }
            catch { return (tip, $"Header at height {height} was malformed."); }

            // Linkage first — a header that doesn't build on the verified tip is off-chain.
            if (!string.Equals(header.HashPrevBlock.ToString(), tip.Hash, StringComparison.OrdinalIgnoreCase))
                return (tip, $"Header at height {height} does not link to the verified chain.");

            // Then its date: no block may claim a time more than two hours ahead of the clock (the
            // node's own rule). Only a LATER time eases the Phoenix-413 target, so this is the bound
            // that matters; an earlier one only makes a forger's work harder. Checked before the
            // proof-of-work — a header from the future is refused whatever work it carries.
            if (header.BlockTime.ToUnixTimeSeconds() > latestAllowed)
                return (tip, $"Header at height {height} is dated more than two hours ahead of this device's clock, so it is not accepted (if this persists, check the device's date and time).");

            var bits = header.Bits.ToCompact();

            if (height > BlazecoinDifficulty.PhoenixActivationHeight)
            {
                // Era 3 (Phoenix-413): the target is an EXACT function of the anchor and the
                // parent's timestamp, both of which this verified chain supplies — so the
                // lite client checks it bit-for-bit (stronger than the old ±10% band).
                if (tip.AnchorBits == 0 || tip.Time == 0)
                    return (tip, $"Header at height {height} cannot be verified: Phoenix anchor unavailable (re-sync from the shipped checkpoint).");
                var expected = BlazecoinDifficulty.PhoenixNextBits(tip.AnchorBits, tip.AnchorParentTime,
                    BlazecoinDifficulty.PhoenixActivationHeight, height, tip.Time);
                if (bits != expected)
                    return (tip, $"Header at height {height} has nBits {bits:x8}; Phoenix-413 requires {expected:x8}.");
            }
            // Eras 1–2: difficulty must be a permitted transition from the prior header's —
            // this is what stops a gateway fabricating cheap low-difficulty headers.
            else if (!BlazecoinDifficulty.PermittedTransition(height, tip.Bits, bits))
                return (tip, $"Header at height {height} has a disallowed difficulty transition.");

            // Range + scrypt PoW: the header's own hash must clear its own (in-range) target.
            if (!BlazecoinPoW.MeetsTarget(header))
                return (tip, $"Header at height {height} does not satisfy its proof-of-work.");

            // Carry the Phoenix anchor forward, capturing it as the chain crosses the fork:
            // block H_A−1 contributes its timestamp, block H_A its (last Era-2) nBits.
            var time = header.BlockTime.ToUnixTimeSeconds();
            var anchorBits = tip.AnchorBits;
            var anchorParentTime = tip.AnchorParentTime;
            if (height == BlazecoinDifficulty.PhoenixActivationHeight - 1) anchorParentTime = time;
            if (height == BlazecoinDifficulty.PhoenixActivationHeight) anchorBits = bits;

            tip = new HeaderCheckpoint(height, header.GetHash().ToString(), bits, time, anchorBits, anchorParentTime);
            onAccepted?.Invoke(tip);
        }

        return (tip, null);
    }
}

/// <summary>
/// Drives header sync: holds the current verified tip (starting from a persisted rolling
/// checkpoint, or the shipped one on a fresh install), fetches headers forward from an
/// <see cref="IHeaderReader"/> in batches, validates each batch, and advances + persists the
/// tip. The verified height then bounds the maturity/confirmation display so a gateway can
/// never make coins look MORE confirmed than real proof-of-work supports. A no-op when no
/// header feed is available (personal-node / tests) — the wallet falls back to gateway data.
/// <para>The tip moves BACK only for a chain, never for a contradiction (bug-bounty report
/// 2026-12-23): the parts are <see cref="HeaderRunVerifier"/> (what makes a header acceptable,
/// forward or in a replacement), <see cref="ReplacementChainReader"/> (the evidence a rollback
/// needs), <see cref="RollbackBudget"/> (how far one may go) and, in this class, the decision
/// (its methods are in HeaderChainSync.Rollback.cs) and the one commit path both directions share.</para>
/// </summary>
public sealed partial class HeaderChainSync
{
    /// <summary>The shipped anchor — a real mainnet block, refreshed at every lite release so a
    /// fresh install's forward sync stays short (harvested 2026-11-10 from the live daemon at tip
    /// 4,411,363; it is also an entry of the shipped <see cref="HeaderAnchors"/> table). Being
    /// past H_A, it BAKES the Phoenix-413 anchor the per-block rule needs: AnchorBits = block
    /// 4,194,000's nBits, AnchorParentTime = block 4,193,999's timestamp (both constant since
    /// the fork). Trusting it is the same assumption Core's checkpoints/assumevalid make.
    /// (The 2026-08-26 → 10-25 anchor was 4,193,880, deliberately below the fork so the sync
    /// captured those two values from the header stream; Phoenix413Tests pins them.)</summary>
    public static readonly HeaderCheckpoint MainnetCheckpoint =
        new(4_411_000, "485ddf39ad6860640d9f471394e28734e73e82c5259daa1ef2538902f77b1eb8", 0x1c049db9, 1794228127,
            AnchorBits: 0x1c404193, AnchorParentTime: 1787765193);

    private const int BatchSize = 250;   // headers per gateway call (~40 KB)
    private const int MaxBatchesPerSync = 400; // ≥ 100k headers per call — plenty; a backstop
    private const int MaxIndexedHeaders = 100_000; // rolling hash↔height window (~5 weeks of blocks)

    /// <summary>Verified headers are committed — and first put to a second gateway — in runs of at
    /// most this many batches (2,500 headers): a long first catch-up asks the other gateway ~40
    /// times for 100k headers and loses at most one run to a crash; an incremental sync asks once.</summary>
    public const int BatchesPerCorroboration = 10;

    private readonly IHeaderReader? _headers;
    private readonly IHeaderCrossCheck? _crossCheck;
    private readonly IWalletStateStore _state;
    private readonly Network _network;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Hash↔height for verified headers in the current session's window — lets a merkle proof's
    // block be located in the chain, giving a tx a trustless height with no gateway trust.
    private readonly Dictionary<string, long> _hashToHeight = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, string> _heightToHash = [];
    private HeaderCheckpoint _tip;
    // The shipped checkpoint this chain stands on: the floor no rollback goes below.
    private readonly HeaderCheckpoint _checkpoint;
    private readonly HeaderRunVerifier _verifier;
    private readonly ReplacementChainReader? _replacements;   // null with no feed to read one from
    private readonly RollbackBudget _rollbackBudget = new();
    private readonly RollbackClaims _rollbackClaims = new();
    private bool _loaded;
    private readonly SemaphoreSlim _loadGate = new(1, 1);

    // Trusted hashes every Interval blocks: the shipped table, plus the ones this wallet has
    // verified above it (persisted). A merkle proof's block is proven on-chain by linking it
    // forward to the next of these (LocateAsync).
    private readonly HeaderAnchors _anchors;
    private readonly SortedDictionary<long, string> _learnedAnchors = [];
    private bool _anchorsDirty;
    // Blocks proven on-chain by such a link, kept apart from the sync's own window.
    private readonly Dictionary<string, long> _linkedHashToHeight = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, string> _linkedHeightToHash = [];
    private const int MaxLinkedBlocks = 20_000;        // cache cap (~3 MB); cleared when full
    private const int MaxLinkWalk = MaxIndexedHeaders; // backstop on one link's length
    // Every index/anchor/link map is read by proof checks while a sync writes it.
    private readonly object _indexLock = new();

    /// <param name="crossCheck">Where a second gateway's header comes from. Handed in — it used to
    /// default to the feed itself when the feed happened to be one, so a wrapped feed lost it
    /// silently (audit 2026-11-09). Null ⇒ none: a run then stands on its own proof-of-work, as
    /// before the 2026-11-07 report.</param>
    public HeaderChainSync(IHeaderReader? headers = null, IWalletStateStore? state = null,
        Network? network = null, HeaderCheckpoint? checkpoint = null, HeaderAnchors? anchors = null,
        IHeaderCrossCheck? crossCheck = null)
    {
        _headers = headers;
        _crossCheck = crossCheck;
        _state = state ?? new InMemoryWalletStateStore();
        _network = network ?? BlazecoinNetwork.Instance;
        _anchors = anchors ?? HeaderAnchors.Mainnet;
        _checkpoint = checkpoint ?? MainnetCheckpoint;
        _tip = _checkpoint;
        _verifier = new HeaderRunVerifier(_network, _anchors, () => Clock());
        _replacements = headers == null ? null : new ReplacementChainReader(headers, _verifier, ParseHeader, _checkpoint, BatchSize);
        Index(_tip);
    }

    /// <summary>True when a second gateway is asked before the verified tip moves (the composition
    /// root hands one in for every gateway-mode head that syncs headers).</summary>
    public bool HasCrossCheck => _crossCheck != null;

    /// <summary>This device's clock, for the rule that no header may be dated more than two hours
    /// ahead of it (tests move it).</summary>
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>How far a rollback may go, each time and over the session (tests tighten it).</summary>
    public HeaderRollbackLimits RollbackLimits
    {
        get => _rollbackBudget.Limits;
        init => _rollbackBudget.Limits = value;
    }

    /// <summary>The <see cref="LiteHdWallet.DeriveStateKey"/> purpose that seals the stored tip.</summary>
    public const string CheckpointSealPurpose = "header-checkpoint/v1";
    /// <summary>The <see cref="LiteHdWallet.DeriveStateKey"/> purpose that seals the stored anchors.</summary>
    public const string AnchorsSealPurpose = "header-anchors/v1";

    /// <summary>
    /// Where the keys that seal this chain's stored state come from: a purpose in, the wallet's key
    /// for it out — or null while no wallet is unlocked (audit 2026-11-09). The verified tip and the
    /// learned anchors live in ordinary app storage and are what a proof's block is linked to; they
    /// used to be adopted from there on their format alone. They are read and written only under a
    /// <see cref="SealedValue"/> seal: with no key to be had (locked, or nobody attached) nothing
    /// stored is adopted and nothing is written — the chain stands on the shipped checkpoint and
    /// on what this session verifies — and adoption is tried again at the next sync. The wallet
    /// service attaches itself here when it is built.
    /// </summary>
    public Func<string, byte[]?>? StateKeys { get; set; }

    private byte[]? StateKey(string purpose)
    {
        try { return StateKeys?.Invoke(purpose); }
        catch { return null; }   // no key to be had is the same as locked
    }

    private void Index(HeaderCheckpoint c)
    {
        lock (_indexLock)
        {
            _hashToHeight[c.Hash] = c.Height;
            _heightToHash[c.Height] = c.Hash;
            LearnAnchor(c.Height, c.Hash);
            // Trim the oldest heights once the window is full — recent coins are what get verified.
            if (_heightToHash.Count > MaxIndexedHeaders)
            {
                var cutoff = _tip.Height - MaxIndexedHeaders;
                foreach (var h in _heightToHash.Keys.Where(k => k <= cutoff).ToList())
                {
                    if (_heightToHash.Remove(h, out var hash)) _hashToHeight.Remove(hash);
                }
            }
        }
    }

    /// <summary>Records a verified block as an anchor when it sits on an Interval boundary above
    /// the shipped table. Caller holds <see cref="_indexLock"/>.</summary>
    private void LearnAnchor(long height, string hash)
    {
        if (height <= _anchors.MaxHeight || height % _anchors.Interval != 0) return;
        if (_learnedAnchors.ContainsKey(height)) return;
        _learnedAnchors[height] = hash.ToLowerInvariant();
        _anchorsDirty = true;
    }

    /// <summary>The verified height of a block by its hash, or null when the wallet hasn't placed
    /// it — the trustless per-tx height a merkle proof resolves to.</summary>
    public long? VerifiedHeightOf(string blockHash)
    {
        lock (_indexLock)
        {
            if (_hashToHeight.TryGetValue(blockHash, out var h)) return h;
            return _linkedHashToHeight.TryGetValue(blockHash, out var l) ? l : null;
        }
    }

    /// <summary>The verified block hash at a height, or null when the wallet hasn't placed it.</summary>
    public string? VerifiedHashAt(long height)
    {
        lock (_indexLock)
        {
            if (_heightToHash.TryGetValue(height, out var hash)) return hash;
            return _linkedHeightToHash.TryGetValue(height, out var l) ? l : null;
        }
    }

    /// <summary>Confirmations for a block KNOWN to be on the verified chain at <paramref name="height"/>
    /// (verifiedTip − height + 1, ≥ 1). Caller supplies a height from <see cref="VerifiedHeightOf"/>.</summary>
    public int ConfirmationsForVerifiedHeight(long height) =>
        (int)Math.Max(1, _tip.Height - height + 1);

    /// <summary>Raised (off the sync's own thread) whenever the verified tip advances — the UI
    /// subscribes so a "verified to N" display updates live even when a DIFFERENT caller's
    /// background sync is what moved it (this sync is skip-if-busy, so an awaited SyncAsync can
    /// return before an in-flight one finishes).</summary>
    public event Action? TipAdvanced;

    /// <summary>True while a sync is pulling/verifying headers — the layout shows a quiet
    /// "verifying chain" strip so a long first catch-up reads as work in progress, not a hang.
    /// Raised through <see cref="SyncStateChanged"/> at start and end.</summary>
    public bool IsSyncing { get; private set; }

    /// <summary>Raised when <see cref="IsSyncing"/> flips (start/end of a sync run).</summary>
    public event Action? SyncStateChanged;

    /// <summary>True when a header feed is wired — the only mode where the verified tip means
    /// anything. False ⇒ every confirmation query falls straight back to the gateway value.</summary>
    public bool Available => _headers != null;

    /// <summary>The highest height verified by proof-of-work so far (≥ the shipped checkpoint).</summary>
    public long VerifiedTipHeight => _tip.Height;

    /// <summary>
    /// Confirmations for a coin at <paramref name="blockHeight"/>: the gateway's figure, never
    /// more than the wallet can COUNT for that height (<see cref="CountableConfirmations"/>). A
    /// gateway inflating confirmations to fake maturity is cut to what the wallet's own chain
    /// supports. Without a header feed (the user's own node) the source's figure is returned as it is.
    /// <para>It used to hand the gateway's figure back untouched whenever the verified tip was
    /// below the block (bug-bounty report 2026-12-23): with the tip below a PROVEN coinbase — after
    /// a rewind then, or at a start that has not caught up yet — a gateway saying "999" made a
    /// coinbase with three confirmations mature, and it was picked for a spend.</para>
    /// </summary>
    public int EffectiveConfirmations(int gatewayConfirmations, long blockHeight) =>
        Available ? (int)Math.Min(gatewayConfirmations, CountableConfirmations(blockHeight)) : gatewayConfirmations;

    /// <summary>
    /// How many confirmations the wallet can vouch for at a height. Under the verified tip: tip −
    /// height + 1. Above the tip but under the top of the shipped anchor table: the table is itself
    /// proof that the chain reaches its top, so top − height + 1 (a deep block placed through a
    /// shipped anchor really is that deep). Above both, or with no height at all, the wallet cannot
    /// count: ONE, the least a block gives — enough for an ordinary coin, which needs one and must
    /// still be proven to be spent, and never enough to ripen a coinbase. The caller takes the
    /// smaller of this and the gateway's figure, so nothing is ever raised (0 stays unconfirmed).
    /// </summary>
    private long CountableConfirmations(long blockHeight)
    {
        if (blockHeight <= 0) return 1;
        var tip = _tip.Height;
        if (blockHeight <= tip) return tip - blockHeight + 1;
        return blockHeight <= _anchors.MaxHeight ? _anchors.MaxHeight - blockHeight + 1 : 1;
    }

    /// <summary>
    /// Best-effort: load the persisted tip once, then pull + verify headers forward to the
    /// chain tip. Never throws — a fetch failure, an unreachable feed, or an invalid header
    /// just stops the advance at the last verified height. Safe to call opportunistically
    /// (e.g. whenever balances refresh); serialized so overlapping calls don't double-fetch.
    /// </summary>
    public async Task SyncAsync(CancellationToken ct = default)
    {
        if (_headers == null) return;

        // Non-blocking: if a sync is already in flight, skip rather than queue — the frequent
        // fire-and-forget kicks from balance refreshes must not stack up behind each other.
        if (!await _gate.WaitAsync(0, ct)) return;
        IsSyncing = true;
        SyncStateChanged?.Invoke();
        try
        {
            await EnsureLoadedAsync();
            RetellBlocksReplaced();

            var rolledBack = false;
            // Headers verified by proof-of-work but not yet committed: the run grows across batches
            // and is committed — after a second gateway has confirmed its top — every
            // BatchesPerCorroboration batches and when the feed runs dry. Until then nothing below
            // reads it: the tip, the index and the store all stay where the last run left them.
            var run = new List<HeaderCheckpoint>();
            var runTip = _tip;
            var batchesInRun = 0;
            // Who served the run's TOP header — the gateway the second opinion must not come from.
            // Carried with the run (audit 2026-11-09): it used to be whoever answered the feed's
            // most recent header request, which a proof check's own fetch could change mid-run.
            // The headers beneath the top are bound to it by hash, so its source is the one that matters.
            Uri? topServedBy = null;
            for (var batch = 0; batch < MaxBatchesPerSync; batch++)
            {
                ct.ThrowIfCancellationRequested();
                var served = await _headers.GetHeaderBatchAsync(runTip.Height + 1, BatchSize, null, ct);
                var raw = served.Headers;
                if (raw.Count == 0)
                {
                    // Caught up to the tip (or the feed had nothing new): commit what the run holds.
                    if (run.Count > 0) await CommitRunAsync(run, topServedBy, ct);
                    else await ReviewRollbackHoldAsync(ct);
                    break;
                }

                // The next header not building on our tip means one of two things: the feed is
                // serving junk, or OUR tip block was orphaned in a reorg. Only the second can be
                // fixed here — by following the chain that replaced it, once the feed has shown
                // one (TryFollowReorgAsync) — and without it the verified chain would stall at the
                // orphan for ever. A feed that contradicts the run IT JUST SERVED is the first
                // kind: the run is dropped unspent.
                if (!rolledBack && !LinksTo(raw[0], runTip.Hash))
                {
                    rolledBack = true; // once per sync: a feed that keeps contradicting itself gets no second look
                    if (run.Count > 0) break;
                    if (await TryFollowReorgAsync(raw[0], ct)) { runTip = _tip; continue; }
                    break;
                }

                var before = run.Count;
                var step = await _verifier.ExtendAsync(runTip, raw, run, ct);
                if (step.ContradictsShippedAnchor)
                {
                    // A block that is not the shipped one at a shipped anchor's height: this is not
                    // the chain the app was built on, with or without a second gateway to say so.
                    // Nothing of the run is kept, not even what came before that block.
                    Hold(HeaderCorroboration.AnchorContradicted);
                    break;
                }
                var error = step.Error;
                runTip = step.Tip;
                batchesInRun++;
                if (run.Count > before) topServedBy = served.Source;   // this batch supplied the run's top

                var feedDone = error != null || raw.Count < BatchSize; // a bad header, or a short batch ⇒ the tip
                if (run.Count > 0 && (feedDone || batchesInRun >= BatchesPerCorroboration))
                {
                    var committed = await CommitRunAsync(run, topServedBy, ct);
                    run.Clear();
                    topServedBy = null;
                    batchesInRun = 0;
                    if (!committed) break; // held — the tip stays; the next sync asks again
                    runTip = _tip;
                }
                if (feedDone) break;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* never-throw: leave the verified tip where it is */ }
        finally
        {
            IsSyncing = false;
            _gate.Release();
            SyncStateChanged?.Invoke();
        }
    }

    /// <summary>How the most recent attempt to move the verified tip fared (null until one has been
    /// judged this session, and again once a rollback claim the tip was held against is no longer
    /// made). <see cref="HeaderCorroboration.Confirmed"/> and
    /// <see cref="HeaderCorroboration.NoSecondGateway"/> mean it moved; every other value means the
    /// verified tip is being HELD where it was — below what the feed served, or against the feed's
    /// word that its newest blocks were replaced. The wallet keeps working on that tip (confirmations
    /// read lower, never higher) and looks again on the next sync.</summary>
    public HeaderCorroboration? LastCorroboration { get; private set; }

    /// <summary>True while the verified tip is being held against what the feed served (see
    /// <see cref="LastCorroboration"/>).</summary>
    public bool TipHeld => LastCorroboration is { } state
        && state is not (HeaderCorroboration.Confirmed or HeaderCorroboration.NoSecondGateway);

    /// <summary>Words for <see cref="TipHeld"/>, or null when the tip is not held.</summary>
    public string? TipHeldMessage => LastCorroboration switch
    {
        HeaderCorroboration.Contradicted => "The newest headers from the gateway in use are not confirmed by a second gateway (it knows a different block at that height), so the verified chain is held where it was. If this persists, the gateway in use is serving a chain of its own: switch gateway in Settings.",
        HeaderCorroboration.Unavailable => "The newest headers from the gateway in use could not be confirmed by a second gateway (none answered, or it has not seen those blocks yet), so the verified chain is held where it was until one does.",
        HeaderCorroboration.RollbackUnproven => "The gateway in use says the newest block of the verified chain has been replaced, but it has not shown a valid longer chain to put in its place, so the verified chain is held where it is and nothing was discarded. A real reorganisation is followed as soon as its chain is the longer one. If this persists, the gateway in use is not serving the chain this wallet verified: switch gateway in Settings.",
        HeaderCorroboration.RollbackTooDeep => "The gateway in use is serving a chain that leaves the verified chain further back than this wallet follows on a gateway's word (below the checkpoint built into the app, or too far below the newest verified block), so the verified chain is held where it is. Restarting the app does not change this. Switch gateway in Settings; if other gateways serve the same chain, update the app, which brings a newer checkpoint.",
        HeaderCorroboration.RollbackSessionSpent => "Since the app was started the verified chain has given way to replacement chains as far as it does on a gateway's word, so it is held where it is and no further replacement is followed. Restart the app to carry on. If this happens again, the gateway in use keeps rewriting its chain: switch gateway in Settings.",
        HeaderCorroboration.AnchorContradicted => "The gateway in use served a block that is not the one built into this app for its height, so none of its newest headers were accepted and the verified chain is held where it is. If this persists, the gateway in use is serving a chain of its own: switch gateway in Settings.",
        _ => null,
    };

    /// <summary>Records why the tip is being held and says so (the hold is news even though the tip
    /// did not move). Always false, so a refusal reads <c>return Hold(why);</c>.</summary>
    private bool Hold(HeaderCorroboration why)
    {
        LastCorroboration = why;
        SyncStateChanged?.Invoke();
        return false;
    }

    /// <summary>
    /// Commits a run of verified headers: the tip moves to the run's top, every header is indexed
    /// and the tip persisted — but only after a second gateway has reproduced the top header's hash
    /// (bug-bounty report 2026-11-07). With no second gateway configured the run stands on its own
    /// proof-of-work, which is where it stood before the report; with one that disagrees or is
    /// silent, nothing is committed and the caller stops — the run is re-fetched and re-asked on the
    /// next sync. Returns true when the tip moved.
    /// <para>A chain that REPLACES the wallet's newest blocks goes through here too
    /// (<paramref name="replacing"/> says from where), so it is put to the second gateway on
    /// the same terms as a forward run and nothing is forgotten before the verdict (bug-bounty
    /// report 2026-12-23). What the orphaned branch placed above the fork point is then dropped and
    /// the replacement indexed as ONE step for readers. On disk the order is the forward one,
    /// anchors then tip, and each stopping point is a state the next start can stand on: before
    /// both, the old chain whole; between them, the OLD tip — at its own height, never rewound —
    /// beside the anchors of the chain that was accepted, and the next sync follows the
    /// reorganisation again from the evidence; after both, the new chain. The other order could
    /// leave a new tip over the orphaned branch's anchors, which nothing would ever correct.</para>
    /// <para>Whoever keeps PROOFS made against the replaced blocks is told inside that one step
    /// (<see cref="BlocksReplaced"/>, review of 2026-12-23), so that no reader ever finds the new
    /// chain beside a proof of the old one.</para>
    /// </summary>
    private async Task<bool> CommitRunAsync(List<HeaderCheckpoint> run, Uri? topServedBy, CancellationToken ct,
        ReplacedBlocks? replacing = null)
    {
        var verdict = await CorroborateAsync(run[^1], topServedBy, ct);
        if (verdict is HeaderCorroboration.Contradicted or HeaderCorroboration.Unavailable) return Hold(verdict);
        LastCorroboration = verdict;
        _rollbackClaims.Forget();   // the tip moves: whatever was claimed about the old one is history

        if (replacing is { } replaced)
            lock (_indexLock)
            {
                ForgetAbove(replaced.ForkHeight);
                Adopt(run);
                TellBlocksReplaced(replaced.StillSharedUpTo);
            }
        else
            Adopt(run);
        await PersistAnchorsAsync(); // before the tip, so a crash never leaves the tip ahead of its anchors
        await PersistTipAsync();
        TipAdvanced?.Invoke();
        return true;
    }

    /// <summary>Indexes a committed run and moves the tip to its top.</summary>
    private void Adopt(List<HeaderCheckpoint> run)
    {
        foreach (var verified in run) Index(verified);
        _tip = run[^1];
    }

    private async Task<HeaderCorroboration> CorroborateAsync(HeaderCheckpoint top, Uri? topServedBy, CancellationToken ct)
    {
        if (_crossCheck == null) return HeaderCorroboration.NoSecondGateway;
        HeaderSecondOpinion opinion;
        try { opinion = await _crossCheck.HeaderFromAnotherGatewayAsync(top.Height, topServedBy == null ? [] : [topServedBy], ct); }
        catch (OperationCanceledException) { throw; }
        catch { return HeaderCorroboration.Unavailable; }

        switch (opinion.Status)
        {
            case SecondGateway.None: return HeaderCorroboration.NoSecondGateway;
            case SecondGateway.Unavailable: return HeaderCorroboration.Unavailable;
        }
        // Answered. No header at that height yet = it is behind the gateway in use; a header that
        // does not parse is no answer either. Only the same hash confirms the run.
        if (opinion.RawHeader == null || ParseHeader(opinion.RawHeader) is not { } theirs) return HeaderCorroboration.Unavailable;
        return Same(theirs.GetHash().ToString(), top.Hash) ? HeaderCorroboration.Confirmed : HeaderCorroboration.Contradicted;
    }

    private static HeaderCheckpoint? TryLoadPersisted(string? serialized) => HeaderCheckpoint.TryParse(serialized);

    /// <summary>Adopts the persisted tip and learned anchors once (idempotent, concurrency-safe) —
    /// each only if its seal opens (<see cref="StateKeys"/>). A value that does not open is ignored,
    /// never an error: the chain re-syncs from where it stands. With no key to be had yet nothing
    /// is adopted and this is tried again on the next call.</summary>
    private async Task EnsureLoadedAsync()
    {
        if (_loaded) return;
        await _loadGate.WaitAsync();
        try
        {
            if (_loaded) return;
            var tipKey = StateKey(CheckpointSealPurpose);
            var anchorsKey = StateKey(AnchorsSealPurpose);
            if (tipKey == null || anchorsKey == null) return;

            var persisted = SealedValue.TryOpen(tipKey, await _state.GetVerifiedCheckpointAsync(), out var tipText)
                ? TryLoadPersisted(tipText)
                : null;
            // Only adopt a persisted tip AHEAD of the shipped one — never let a stale/rolled
            // store drag verification backwards below the baked-in anchor.
            if (persisted != null && persisted.Height > _tip.Height) { _tip = persisted; Index(_tip); TipAdvanced?.Invoke(); }

            var learned = SealedValue.TryOpen(anchorsKey, await _state.GetHeaderAnchorsAsync(), out var anchorsText)
                ? ParseAnchors(anchorsText).ToList()
                : [];
            lock (_indexLock)
            {
                var dirty = _anchorsDirty; // loading what is already persisted dirties nothing
                foreach (var (height, hash) in learned)
                    if (height <= _tip.Height) LearnAnchor(height, hash); // never one above the tip it came with
                _anchorsDirty = dirty;
            }
            _loaded = true;
        }
        finally { _loadGate.Release(); }
    }

    /// <summary>Writes the tip under its seal. Skipped while there is no key to seal it with, and
    /// until the stored state has been adopted — what was not read is not written over. Losing a
    /// write is safe: the next commit with a key writes the tip of the day.</summary>
    private async Task PersistTipAsync()
    {
        if (!_loaded || StateKey(CheckpointSealPurpose) is not { } key) return;
        await _state.SetVerifiedCheckpointAsync(SealedValue.Seal(key, _tip.Serialize()));
    }

    /// <summary>Writes the learned anchors under their seal, on the same terms as the tip (they stay
    /// marked for writing until they are).</summary>
    private async Task PersistAnchorsAsync()
    {
        if (!_loaded || StateKey(AnchorsSealPurpose) is not { } key) return;
        string serialized;
        lock (_indexLock)
        {
            if (!_anchorsDirty) return;
            serialized = string.Join(",", _learnedAnchors.Select(a => $"{a.Key}:{a.Value}"));
            _anchorsDirty = false;
        }
        try { await _state.SetHeaderAnchorsAsync(SealedValue.Seal(key, serialized)); }
        catch
        {
            // Not written, so still owed — and owed BEFORE any later tip: the flag used to stay
            // cleared, and the next commit then wrote its tip over anchors that were never stored
            // (after a reorganisation: over the orphaned branch's).
            lock (_indexLock) _anchorsDirty = true;
            throw;
        }
    }

    private static IEnumerable<(long Height, string Hash)> ParseAnchors(string? serialized)
    {
        if (string.IsNullOrWhiteSpace(serialized)) yield break;
        foreach (var entry in serialized.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Split(':');
            if (parts.Length == 2 && long.TryParse(parts[0], out var h) && parts[1].Length == 64)
                yield return (h, parts[1]);
        }
    }

    /// <summary>
    /// Proves whether <paramref name="blockHash"/> is the chain's block at
    /// <paramref name="claimedHeight"/> (the gateway's untrusted claim). A block already placed
    /// by the sync or an earlier check answers at once. Otherwise the headers from the claimed
    /// height up to the next trusted hash — a shipped or learned anchor, or the verified tip —
    /// are fetched and their prev-hash links checked: a SHA256d chain from the block to a trusted
    /// hash cannot be forged, so a match proves membership whatever the headers' difficulty, and
    /// a broken link or a different end hash proves the claim false. At most one anchor interval
    /// of headers (~80 KB) in the normal case; proven blocks are cached, and anchors passed on
    /// the way above the shipped table are learned (backfilling after an upgrade).
    /// </summary>
    /// <param name="notFrom">Gateways the linking headers must NOT be fetched from — the party whose
    /// word the block is being used to check (audit 2026-11-09: a gateway asked for the headers that
    /// would prove it wrong can answer with none, or with junk that breaks the link). When no other
    /// server can serve them the verdict is <see cref="ChainMembership.CannotCheck"/>.</param>
    public async Task<BlockLocation> LocateAsync(string blockHash, long claimedHeight, CancellationToken ct = default,
        IReadOnlyCollection<Uri>? notFrom = null)
    {
        if (_headers == null) return new(ChainMembership.CannotCheck);
        // Stored state is adopted between syncs, never under a running one: its run was built on
        // the tip it started from (a sync tries the adoption itself as it starts).
        if (!_loaded && await _gate.WaitAsync(0, ct))
        {
            try { await EnsureLoadedAsync(); }
            finally { _gate.Release(); }
        }

        if (VerifiedHeightOf(blockHash) is long placed) return new(ChainMembership.OnChain, placed);
        if (claimedHeight <= 0) return new(ChainMembership.CannotCheck);

        // Above everything trusted: a short catch-up is worth waiting for; a long one is the
        // background sync's job (it may take minutes on a fresh install).
        if (claimedHeight > _tip.Height && claimedHeight > _anchors.MaxHeight)
        {
            if (claimedHeight - _tip.Height <= 2 * BatchSize) await SyncAsync(ct);
            if (VerifiedHeightOf(blockHash) is long synced) return new(ChainMembership.OnChain, synced);
            if (claimedHeight > _tip.Height) return new(ChainMembership.NotYetVerified);
        }

        if (VerifiedHashAt(claimedHeight) is { } known)
        {
            if (Same(known, blockHash)) return new(ChainMembership.OnChain, claimedHeight);
            // Our block at that height may be a stale orphan rather than the gateway's lie: a sync
            // (which rolls back a reorged tip) settles it before the claim is called false.
            await SyncAsync(ct);
            if (VerifiedHashAt(claimedHeight) is { } settled)
                return Same(settled, blockHash) ? new(ChainMembership.OnChain, claimedHeight) : new(ChainMembership.NotOnChain);
        }

        var (anchorHeight, anchorHash) = NextTrustedAtOrAbove(claimedHeight);
        if (anchorHeight == claimedHeight)
            return Same(anchorHash, blockHash) ? Linked(claimedHeight, blockHash, []) : new(ChainMembership.NotOnChain);
        if (anchorHeight - claimedHeight > MaxLinkWalk) return new(ChainMembership.CannotCheck);

        var factory = _network.Consensus.ConsensusFactory;
        var walked = new List<(long Height, string Hash)>();
        var prev = blockHash;
        var height = claimedHeight;
        while (height < anchorHeight)
        {
            var served = await _headers.GetHeaderBatchAsync(height + 1, (int)Math.Min(BatchSize, anchorHeight - height), notFrom, ct);
            // Asked to stay away from someone, a batch that does not say it came from another
            // server is not used — whatever the feed made of the request.
            if (notFrom is { Count: > 0 } && (served.Source == null || GatewaySite.SameAsAny(served.Source, notFrom)))
                return new(ChainMembership.CannotCheck);
            var raw = served.Headers;
            if (raw.Count == 0) return new(ChainMembership.CannotCheck);
            foreach (var hex in raw)
            {
                BlockHeader header;
                try
                {
                    header = factory.CreateBlockHeader();
                    header.ReadWrite(new BitcoinStream(Encoders.Hex.DecodeData(hex)) { ConsensusFactory = factory });
                }
                catch { return new(ChainMembership.CannotCheck); }

                if (!Same(header.HashPrevBlock.ToString(), prev)) return new(ChainMembership.NotOnChain);
                prev = header.GetHash().ToString();
                height++;
                // Reached a block the wallet already trusts — the link is settled here.
                if (VerifiedHashAt(height) is { } trusted)
                    return Same(trusted, prev) ? Linked(claimedHeight, blockHash, walked) : new(ChainMembership.NotOnChain);
                walked.Add((height, prev));
                if (height == anchorHeight) break;
            }
        }
        return Same(prev, anchorHash) ? Linked(claimedHeight, blockHash, walked) : new(ChainMembership.NotOnChain);
    }

    private bool LinksTo(string rawHeaderHex, string prevHash)
    {
        try
        {
            var factory = _network.Consensus.ConsensusFactory;
            var header = factory.CreateBlockHeader();
            header.ReadWrite(new BitcoinStream(Encoders.Hex.DecodeData(rawHeaderHex)) { ConsensusFactory = factory });
            return Same(header.HashPrevBlock.ToString(), prevHash);
        }
        catch { return false; }
    }

    private BlockHeader? ParseHeader(string rawHeaderHex)
    {
        try
        {
            var factory = _network.Consensus.ConsensusFactory;
            var header = factory.CreateBlockHeader();
            header.ReadWrite(new BitcoinStream(Encoders.Hex.DecodeData(rawHeaderHex)) { ConsensusFactory = factory });
            return header;
        }
        catch { return null; }
    }

    /// <summary>The nearest trusted hash at or above <paramref name="height"/>: a shipped anchor,
    /// a learned one, or the verified tip (always ≥ height when this is called).</summary>
    private (long Height, string Hash) NextTrustedAtOrAbove(long height)
    {
        if (_anchors.NextAtOrAbove(height) is long shipped)
            return (shipped, _anchors.HashAt(shipped)!);
        lock (_indexLock)
        {
            foreach (var (h, hash) in _learnedAnchors)
                if (h >= height) return (h, hash);
        }
        var tip = _tip;
        return (tip.Height, tip.Hash);
    }

    /// <summary>Caches a proven link and learns any anchors it passed; returns OnChain.</summary>
    private BlockLocation Linked(long height, string blockHash, List<(long Height, string Hash)> walked)
    {
        lock (_indexLock)
        {
            if (_linkedHashToHeight.Count + walked.Count + 1 > MaxLinkedBlocks)
            {
                _linkedHashToHeight.Clear();
                _linkedHeightToHash.Clear();
            }
            foreach (var (h, hash) in walked.Prepend((height, blockHash)))
            {
                _linkedHashToHeight[hash] = h;
                _linkedHeightToHash[h] = hash;
                if (h <= _tip.Height) LearnAnchor(h, hash);
            }
        }
        _ = PersistAnchorsQuietlyAsync(); // best-effort; a lost write is re-learned
        return new(ChainMembership.OnChain, height);
    }

    private async Task PersistAnchorsQuietlyAsync()
    {
        try { await PersistAnchorsAsync(); }
        catch { /* a store that can't write (quota, private mode) only costs re-learning */ }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
