using System.Security.Cryptography;
using System.Text;
using NBitcoin;

namespace BlazecoinWallet.Lite.Data;

/// <summary>
/// How far the verified chain may be taken back when a feed shows a competing chain (bug-bounty
/// report 2026-12-23: there was no limit — each sync could rewind another anchor interval,
/// through the shipped checkpoint and down to height 1,000). Apart from these two numbers the
/// floor is fixed: never below the shipped checkpoint.
/// <para>A LIMIT THAT FOLLOWS FROM THESE (review of 2026-12-23), for the documents: a wallet whose
/// stored chain stands more than <paramref name="MaxDepth"/> blocks above every block it trusts
/// that the real chain also has cannot be brought back by any gateway. That needs a chain forged
/// that far and stored — one gateway configured and no second to contradict it, which is the
/// configuration already described as seeing "one gateway's chain". The wallet then holds its tip
/// (<see cref="HeaderCorroboration.RollbackUnproven"/> or <see cref="HeaderCorroboration.RollbackTooDeep"/>)
/// and proves no new coin. The ways out that exist: an update of the app whose checkpoint is above
/// the stored tip (the stored tip is then not adopted), or wiping the device's stored state —
/// "Forget this wallet" clears the stored tip and the learned anchors with everything else — then
/// starting the app again and restoring from the recovery phrase. No lighter "start again from the
/// shipped checkpoint" action was added: discarding the verified chain on request is the very
/// thing the report was about, and it would need its own confirmation flow.</para>
/// </summary>
/// <param name="MaxDepth">The furthest below the tip a replacement chain may leave the wallet's
/// own. Two mainnet anchor intervals: the nearest trusted anchor is at most one interval below a
/// tip, and when a reorganisation has orphaned that anchor itself, the one beneath it is at most
/// two (about seventeen hours of blocks). Anything deeper is a chain emergency, not something a
/// lite wallet follows on a gateway's word.</param>
/// <param name="MaxSessionDepth">The most verified blocks one session may give up, all rollbacks
/// together. Room for the one worst case (a stored tip orphaned while the app was closed counts
/// the whole distance to its trusted block, because nothing else of that chain is in memory) and
/// then for any number of ordinary one- and two-block reorganisations; a feed that needs more
/// than this is rewriting history, and the session holds its tip.</param>
public sealed record HeaderRollbackLimits(int MaxDepth = 2 * HeaderAnchors.MainnetInterval, int MaxSessionDepth = 3 * HeaderAnchors.MainnetInterval)
{
    public static readonly HeaderRollbackLimits Default = new();
}

/// <summary>What this session has already given up, against <see cref="HeaderRollbackLimits"/>.
/// Kept in memory only: a restart starts a new count, on the stored tip.</summary>
internal sealed class RollbackBudget
{
    private long _givenUp;

    public HeaderRollbackLimits Limits { get; set; } = HeaderRollbackLimits.Default;

    /// <summary>Whether a block this far below the tip may be the start of a replacement at all.</summary>
    public bool Reaches(long blocksBelowTip) => blocksBelowTip <= Limits.MaxDepth;

    /// <summary>Whether the session can still give up this many verified blocks.</summary>
    public bool Affords(long blocks) => _givenUp + blocks <= Limits.MaxSessionDepth;

    /// <summary>Counts blocks given up — called once a replacement has been taken, never for one refused.
    /// Nothing gives them back: the count is the session's, and a new session starts a new one.</summary>
    public void Spend(long blocks) => _givenUp += blocks;
}

/// <summary>What a followed replacement did to the chain: the index was rebuilt above
/// <paramref name="ForkHeight"/> (the trusted block the replacement was read from), and up to
/// <paramref name="StillSharedUpTo"/> — at or above it — the new chain is block for block the old.</summary>
internal readonly record struct ReplacedBlocks(long ForkHeight, long StillSharedUpTo);

/// <summary>
/// What the wallet remembers of the rollback claim it last looked into, so that the look is not
/// repeated at every sync (review of 2026-12-23: while a gateway disputed the tip, each sync — every
/// coin read, the 30-second watcher — fetched and verified the same replacement again, up to some
/// 2,250 scrypt headers; bounded, but without end, and slowest in the browser).
/// <para>A claim is what the feed serves at the tip's height and directly above it
/// (<see cref="Identify"/>); a feed whose chain has moved on serves something else there, so a new
/// claim means something changed. The rules:
/// <list type="bullet">
/// <item>The claim just REFUSED is left alone for <see cref="WaitForSameClaim"/>: a minute, then
/// two, four … sixteen. Nothing about it can have changed but the clock and the session.</item>
/// <item>A DIFFERENT claim is looked into after <see cref="WaitForNewClaim"/>: one block interval
/// after a first refusal, two from the second on. An honest reorganisation whose first showing was
/// refused (the gateway was in the middle of it) is therefore followed a block or two later, and
/// a gateway that serves a new invention at every sync buys one look a minute, not one a sync.</item>
/// <item>A claim whose evidence was GOOD and only lacked the second gateway's word is not a
/// refusal: it is asked about again at every sync, and its verified chain is kept so that asking
/// costs one request and no work.</item>
/// </list>
/// Kept in memory; a commit of any kind, or the feed serving the wallet's own tip again, forgets it.</para>
/// </summary>
internal sealed class RollbackClaims
{
    /// <summary>One block interval: the soonest a different claim is looked into after a refusal.</summary>
    internal static readonly TimeSpan BlockInterval = TimeSpan.FromSeconds(BlazecoinDifficulty.PhoenixTargetSpacing);

    /// <summary>How long nothing is read again after the feed failed to SERVE what a claim needed (an
    /// empty answer: a timeout, a 429). Not a wait on the claim — nothing was learned about it — only
    /// enough that a dead gateway is not asked at every sync (second review of 2026-12-23).</summary>
    internal static readonly TimeSpan ReadRetryPause = TimeSpan.FromSeconds(10);

    private string? _claim;
    private DateTimeOffset? _notReadAt;
    private int _refusals;        // in a row, of any claim
    private int _sameRefusals;    // in a row, of _claim
    private DateTimeOffset _refusedAt;
    private ReplacementChain? _proven;

    /// <summary>One name for a claim: the hash of the feed's header at the tip's height, and a digest
    /// of the header it served as the next one (which need not parse).</summary>
    public static string Identify(string? atTipHash, string firstAbove) =>
        $"{atTipHash}/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(firstAbove)))}";

    internal static TimeSpan WaitForSameClaim(int refusals) =>
        TimeSpan.FromMinutes(Math.Pow(2, Math.Clamp(refusals, 1, 5) - 1));

    internal static TimeSpan WaitForNewClaim(int refusals) => refusals <= 1 ? BlockInterval : 2 * BlockInterval;

    /// <summary>Whether <paramref name="claim"/> is to be looked into now.</summary>
    public bool IsDue(string claim, DateTimeOffset now)
    {
        if (_notReadAt is { } at && now >= at && now - at < ReadRetryPause) return false;
        if (_refusals == 0) return true;
        var waited = now - _refusedAt;
        if (waited < TimeSpan.Zero) return true;   // the clock was set back: no telling how long it has been
        return waited >= (claim == _claim ? WaitForSameClaim(_sameRefusals) : WaitForNewClaim(_refusals));
    }

    public void Refused(string claim, DateTimeOffset now)
    {
        _sameRefusals = claim == _claim ? _sameRefusals + 1 : 1;
        _refusals++;
        _claim = claim;
        _refusedAt = now;
        _proven = null;
    }

    /// <summary>
    /// The evidence for a claim could not be READ: the feed served nothing where headers were needed.
    /// That is not a verdict on the claim (second review of 2026-12-23: one lost request during an
    /// honest reorganisation was booked as a refusal, and the wallet then sat out a minute, two,
    /// four … beside a healthy gateway). No refusal is counted; the read is tried again once
    /// <see cref="ReadRetryPause"/> has passed.
    /// </summary>
    public void NotRead(DateTimeOffset now) => _notReadAt = now;

    /// <summary>The claim's replacement was verified and a second gateway did not confirm it (yet).</summary>
    public void Unconfirmed(string claim, ReplacementChain proven)
    {
        Forget();
        _claim = claim;
        _proven = proven;
    }

    /// <summary>The verified replacement of this very claim, when it is being held for a second gateway.</summary>
    public ReplacementChain? ProvenFor(string claim) => claim == _claim ? _proven : null;

    public void Forget()
    {
        _claim = null;
        _notReadAt = null;
        _refusals = _sameRefusals = 0;
        _proven = null;
    }
}

/// <summary>
/// A competing chain a feed offered in place of the wallet's newest blocks, already verified:
/// the trusted block it starts from, its headers from there (each one linked, dated, at the
/// required difficulty and mined), and who served its top.
/// </summary>
internal sealed record ReplacementChain(HeaderCheckpoint ForkPoint, List<HeaderCheckpoint> Run, Uri? TopServedBy)
{
    /// <summary>
    /// How many of the wallet's verified blocks taking this chain gives up: the tip's height less
    /// the highest block the two chains demonstrably share. A replacement is read from a trusted
    /// block that may be far below the real fork, so its first headers are usually the wallet's
    /// own; where the wallet still knows its own hash at a height (<paramref name="ownHashAt"/>)
    /// and it is this chain's too, nothing below is given up. Where it knows nothing (after a
    /// restart only the tip is in memory) the whole distance to the fork point counts.
    /// </summary>
    public long GivesUp(long tipHeight, Func<long, string?> ownHashAt)
    {
        for (var i = Run.Count - 1; i >= 0; i--)
        {
            var theirs = Run[i];
            if (theirs.Height <= tipHeight && string.Equals(ownHashAt(theirs.Height), theirs.Hash, StringComparison.OrdinalIgnoreCase))
                return tipHeight - theirs.Height;
        }
        return tipHeight - ForkPoint.Height;
    }
}

/// <summary>What a feed serves at the height of the wallet's tip.</summary>
internal enum TipStanding
{
    /// <summary>The wallet's own block.</summary>
    Agreed,
    /// <summary>Another block: the feed says the tip was replaced.</summary>
    Disputed,
    /// <summary>Nothing, or nothing readable. Neither a claim nor agreement.</summary>
    Unknown,
}

/// <summary>What reading the feed's chain for a rollback claim came to.</summary>
internal enum ReplacementReading
{
    /// <summary>A verified chain from the fork point that reaches above the tip and does not have the
    /// wallet's tip in it: it would REPLACE blocks.</summary>
    Replaces,
    /// <summary>The feed's chain has the wallet's own tip at its height: nothing is replaced. The
    /// chain returned is what was verified ABOVE the tip, starting at the tip — a forward run.</summary>
    KeepsTheTip,
    /// <summary>The feed served its chain and it is not a valid chain higher than the tip.</summary>
    Failed,
    /// <summary>The feed served a block that is not the shipped anchor at its height.</summary>
    ContradictsShippedAnchor,
    /// <summary>The feed did not serve the headers (nothing came back). Nothing was learned.</summary>
    NotRead,
}

/// <summary>The outcome of a read, with the chain when there is one to act on.</summary>
internal readonly record struct ReplacementRead(ReplacementReading Outcome, ReplacementChain? Chain = null);

/// <summary>
/// Reads from a feed the EVIDENCE a rollback needs (bug-bounty report 2026-12-23). The wallet used
/// to take a contradiction for a reorganisation: any header at the tip's height that hashed
/// differently — 80 zero bytes did — and the tip was rewound. A contradiction only opens the
/// question here (<see cref="TipStandingAsync"/>); what answers it is a chain: headers from a block
/// the wallet trusts (<see cref="ForkPointAsync"/>), each verified exactly as a forward run is,
/// reaching ABOVE the tip they would replace (<see cref="ReadAsync"/>). This class only reads
/// and verifies; it changes nothing, and what is done with its findings is the sync's business.
/// </summary>
/// <param name="checkpoint">The shipped checkpoint: the one trusted block the wallet holds whole.</param>
internal sealed class ReplacementChainReader(IHeaderReader feed, HeaderRunVerifier verifier,
    Func<string, BlockHeader?> parse, HeaderCheckpoint checkpoint, int batchSize)
{
    /// <summary>Asks the feed for the header at the tip's height. Only another block there is a
    /// claim that the tip was replaced; the wallet's own block means the feed merely served a bad
    /// next header, and no answer or an unreadable one means nothing either way. With the standing
    /// comes the hash of what the feed has there (null when it has nothing readable).</summary>
    public async Task<(TipStanding Standing, string? TheirHash)> TipStandingAsync(HeaderCheckpoint tip, CancellationToken ct)
    {
        var atTip = (await feed.GetHeaderBatchAsync(tip.Height, 1, null, ct)).Headers;
        if (atTip.Count == 0 || parse(atTip[0]) is not { } theirs) return (TipStanding.Unknown, null);
        var theirHash = theirs.GetHash().ToString();
        return (Same(theirHash, tip.Hash) ? TipStanding.Agreed : TipStanding.Disputed, theirHash);
    }

    /// <summary>
    /// The nearest of <paramref name="trusted"/> (nearest first) that the feed's chain contains, as
    /// a point to verify forward from; null when it contains none of them. The shipped checkpoint
    /// is a whole record already and is taken as it is — a chain that does not build on it fails
    /// at its first header. An anchor is tried by <see cref="ReproduceAsync"/>, and when the feed
    /// has another block there the next one down is tried: an anchor the wallet LEARNED is a block
    /// it verified, no more, and a reorganisation can orphan it like any other. (The rollback used
    /// to give up at the first anchor the feed contradicted, so a reorganisation across an anchor
    /// height stalled the chain for good.)
    /// <para>NO ANSWER about an anchor is not "another block there" (second review of 2026-12-23):
    /// the search stops, and <paramref name="NotRead"/> says that nothing was learned.</para>
    /// </summary>
    public async Task<(HeaderCheckpoint? ForkPoint, bool NotRead)> ForkPointAsync(IEnumerable<(long Height, string Hash)> trusted,
        HeaderCheckpoint tip, CancellationToken ct)
    {
        foreach (var (height, hash) in trusted)
        {
            if (height == checkpoint.Height) return (checkpoint, false);
            var (reproduced, answered) = await ReproduceAsync(height, hash, tip, ct);
            if (!answered) return (null, true);
            if (reproduced != null) return (reproduced, false);
        }
        return (null, false);
    }

    /// <summary>
    /// A trusted anchor as a point to verify forward from. The wallet holds only its hash; its
    /// difficulty bits and time, which the next header is checked against, come from the header
    /// itself, so the feed must serve that header and it must hash to the trusted value. Null when
    /// it does not: the feed's chain does not contain this block — or, with
    /// <c>Answered</c> false, the feed said nothing at all.
    /// </summary>
    private async Task<(HeaderCheckpoint? Anchor, bool Answered)> ReproduceAsync(long height, string trustedHash, HeaderCheckpoint tip, CancellationToken ct)
    {
        var served = (await feed.GetHeaderBatchAsync(height, 1, null, ct)).Headers;
        if (served.Count == 0) return (null, false);
        if (parse(served[0]) is not { } header) return (null, true);
        var hash = header.GetHash().ToString();
        if (!Same(hash, trustedHash)) return (null, true);

        var time = header.BlockTime.ToUnixTimeSeconds();
        // Phoenix anchor fields: constants once the chain is past H_A (carried from the wallet's own
        // tip), recaptured by the verification that follows when the block lies before the fork.
        var (anchorBits, anchorParentTime) = height >= BlazecoinDifficulty.PhoenixActivationHeight
            ? (tip.AnchorBits, tip.AnchorParentTime)
            : (0u, height == BlazecoinDifficulty.PhoenixActivationHeight - 1 ? time : 0L);
        return (new HeaderCheckpoint(height, hash, header.Bits.ToCompact(), time, anchorBits, anchorParentTime), true);
    }

    /// <summary>
    /// Reads the feed's chain from <paramref name="forkPoint"/> until it has passed
    /// <paramref name="tip"/>, and verifies what has to be verified. A chain is returned only when
    /// its verified part reaches HIGHER than the tip: the wallet does not keep the difficulty of the
    /// blocks it would give up, so it cannot weigh work against work, and "longer" is the test it
    /// can make. It also means every rollback taken leaves the tip higher than it was — there is no
    /// sequence of them that walks it down. A real reorganisation passes within one block of happening.
    /// <para>In three steps, so that nothing is paid for before it is known to be needed (second
    /// review of 2026-12-23). (1) The headers are FETCHED, from the fork point to past the tip: an
    /// empty answer on the way is <see cref="ReplacementReading.NotRead"/>, a chain that ends at or
    /// below the tip has failed, and neither has cost any proof-of-work checking. (2) One
    /// comparison: is the header the feed has at the tip's height the wallet's own tip? Then its
    /// chain keeps every block the wallet has, whatever it said when asked for that one header:
    /// nothing is replaced, nothing below the tip is looked at — the wallet holds those blocks —
    /// and only the headers ABOVE the tip are verified, from the tip, exactly as a forward run is.
    /// (A gateway that "disputed" the tip and then served the wallet's own chain plus a block used
    /// to have the whole stretch verified again, up to some 2,250 scrypt headers, and had it taken
    /// as a replacement of nothing — at every new block if it liked.) (3) Otherwise the chain is
    /// verified from the fork point, as a replacement must be.</para>
    /// </summary>
    public async Task<ReplacementRead> ReadAsync(HeaderCheckpoint forkPoint, HeaderCheckpoint tip, CancellationToken ct)
    {
        var served = new List<HeaderBatch>();
        var reached = forkPoint.Height;
        while (reached <= tip.Height)
        {
            ct.ThrowIfCancellationRequested();
            var batch = await feed.GetHeaderBatchAsync(reached + 1, batchSize, null, ct);
            if (batch.Headers.Count == 0) return new(ReplacementReading.NotRead);
            served.Add(batch);
            reached += batch.Headers.Count;
            if (batch.Headers.Count < batchSize) break;   // the feed's chain ends here
        }
        if (reached <= tip.Height) return new(ReplacementReading.Failed);   // no higher than the tip: not worth verifying

        var atTip = served.SelectMany(b => b.Headers).ElementAt((int)(tip.Height - forkPoint.Height - 1));
        return parse(atTip) is { } theirs && Same(theirs.GetHash().ToString(), tip.Hash)
            ? await VerifyAsync(tip, HeadersAbove(served, forkPoint.Height, tip.Height), tip.Height, ReplacementReading.KeepsTheTip, ct)
            : await VerifyAsync(forkPoint, served, tip.Height, ReplacementReading.Replaces, ct);
    }

    /// <summary>The batches as served, without the headers at or below <paramref name="height"/>.</summary>
    private static List<HeaderBatch> HeadersAbove(List<HeaderBatch> served, long servedFrom, long height)
    {
        var above = new List<HeaderBatch>();
        var at = servedFrom;   // the height of the last header before the batch in hand
        foreach (var batch in served)
        {
            var skip = (int)Math.Clamp(height - at, 0, batch.Headers.Count);
            if (skip < batch.Headers.Count) above.Add(batch with { Headers = batch.Headers.Skip(skip).ToList() });
            at += batch.Headers.Count;
        }
        return above;
    }

    /// <summary>Verifies served headers on top of <paramref name="from"/>, every one as a forward run's
    /// are; a chain when what passed reaches above <paramref name="tipHeight"/>.</summary>
    private async Task<ReplacementRead> VerifyAsync(HeaderCheckpoint from, List<HeaderBatch> served, long tipHeight,
        ReplacementReading whenProven, CancellationToken ct)
    {
        var run = new List<HeaderCheckpoint>();
        var top = from;
        Uri? topServedBy = null;
        foreach (var batch in served)
        {
            var before = run.Count;
            var step = await verifier.ExtendAsync(top, batch.Headers, run, ct);
            if (step.ContradictsShippedAnchor) return new(ReplacementReading.ContradictsShippedAnchor);
            if (run.Count > before) topServedBy = batch.Source;   // this batch supplied the chain's top
            top = step.Tip;
            if (step.Error != null) break;
        }
        return top.Height > tipHeight
            ? new(whenProven, new ReplacementChain(from, run, topServedBy))
            : new(ReplacementReading.Failed);
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
