namespace BlazecoinWallet.Lite.Data;

/// <summary>
/// The rollback decision of <see cref="HeaderChainSync"/>: when the tip may be given up for a chain
/// a feed offers in its place, and when a hold against such a claim ends. It stays in the class
/// that owns the tip, the index and the learned anchors, because taking a replacement changes all
/// three as one step; what it decides WITH lives apart — <see cref="ReplacementChainReader"/> reads
/// the evidence, <see cref="HeaderRunVerifier"/> verifies it, <see cref="RollbackBudget"/> limits it.
/// </summary>
public sealed partial class HeaderChainSync
{
    /// <summary>
    /// Reorg recovery, on EVIDENCE (bug-bounty report 2026-12-23; the steps are the parts named in
    /// the class summary). The feed's first header did not build on our tip. That alone decides
    /// nothing, and neither does a different header at the tip's height — it only makes the claim
    /// that the tip was replaced. The tip moves when, and only when:
    /// <list type="number">
    /// <item>a block the wallet trusts lies below the tip, at or above the shipped checkpoint and
    /// within reach (<see cref="TrustedPointsBelow"/>, <see cref="HeaderRollbackLimits.MaxDepth"/>),
    /// and the feed's chain contains it (<see cref="ReplacementChainReader.ForkPointAsync"/>);</item>
    /// <item>the feed's chain from that block verifies header by header — link, date, difficulty,
    /// proof of work, shipped anchors — and reaches ABOVE the tip;</item>
    /// <item>what it gives up fits what the session may still give up
    /// (<see cref="HeaderRollbackLimits.MaxSessionDepth"/>; a spent session says so in a state of
    /// its own, <see cref="HeaderCorroboration.RollbackSessionSpent"/>, because a restart is what clears it);</item>
    /// <item>a second gateway, where one is configured, reproduces its top
    /// (<see cref="CommitRunAsync"/>). With one gateway it stands on its own work, exactly as a
    /// forward run does and for the same reason — there is nobody else to ask, and refusing would
    /// leave a one-gateway wallet stalled at every orphaned block. That is no wider than what one
    /// gateway can already do forwards: it must mine, from a trusted block, more headers than it
    /// replaces.</item>
    /// </list>
    /// Until all four hold, nothing is forgotten, nothing is written and the tip stands; the reason
    /// is in <see cref="LastCorroboration"/>. Returns true when the tip moved to the replacement.
    /// </summary>
    /// <param name="firstAbove">The header the feed served as the next one: with its header at the
    /// tip's height, what makes one claim the same as another (<see cref="RollbackClaims"/>).</param>
    private async Task<bool> TryFollowReorgAsync(string firstAbove, CancellationToken ct)
    {
        if (_replacements == null) return false;
        var old = _tip;
        var (standing, theirs) = await _replacements.TipStandingAsync(old, ct);
        if (standing != TipStanding.Disputed)
        {
            EndRollbackHold(standing); // our tip stands: a bad next header, nothing claimed
            return false;
        }

        // A claim just refused is not gone into again at once (review of 2026-12-23: every sync read
        // and verified up to some 2,250 headers for as long as a gateway kept disputing the tip).
        var claim = RollbackClaims.Identify(theirs, firstAbove);
        if (!_rollbackClaims.IsDue(claim, Clock())) return false;   // the hold stands as it is; no work, no news

        // Evidence that was good and only lacked the second gateway's word is kept, not read again.
        var replacement = _rollbackClaims.ProvenFor(claim) ?? await ReadReplacementAsync(old, claim, ct);
        if (replacement == null) return false;

        var givenUp = replacement.GivesUp(old.Height, VerifiedHashAt);
        // A chain that keeps every block the wallet has replaces nothing (second review of
        // 2026-12-23): it is a forward run from the tip and is committed as one — put to the second
        // gateway like any other, nobody told that blocks were replaced, nothing counted against
        // the session. It used to go through as a "replacement" that gave up nothing.
        if (givenUp == 0) return await CommitRunAsync(replacement.Run, replacement.TopServedBy, ct);
        if (!_rollbackBudget.Affords(givenUp))
        {
            Refuse(claim, HeaderCorroboration.RollbackSessionSpent);
            return false;
        }
        var replacing = new ReplacedBlocks(replacement.ForkPoint.Height, old.Height - givenUp);
        if (!await CommitRunAsync(replacement.Run, replacement.TopServedBy, ct, replacing))
        {
            _rollbackClaims.Unconfirmed(claim, replacement);
            return false;
        }
        _rollbackBudget.Spend(givenUp);
        return true;
    }

    /// <summary>Steps 1 and 2 of <see cref="TryFollowReorgAsync"/>: the feed's replacement for the
    /// blocks above a trusted one, verified — or null. Null is a REFUSAL, held and remembered, only
    /// when the feed served something that did not stand up; when it served nothing, nothing was
    /// learned, nothing is held and the read is simply made again (second review of 2026-12-23).</summary>
    private async Task<ReplacementChain?> ReadReplacementAsync(HeaderCheckpoint old, string claim, CancellationToken ct)
    {
        // A session with nothing left to give up cannot take any replacement: said before reading one.
        if (!_rollbackBudget.Affords(1)) return Refuse(claim, HeaderCorroboration.RollbackSessionSpent);

        var inReach = TrustedPointsBelow(old.Height).TakeWhile(p => _rollbackBudget.Reaches(old.Height - p.Height)).ToList();
        if (inReach.Count == 0) return Refuse(claim, HeaderCorroboration.RollbackTooDeep);
        var (forkPoint, anchorNotRead) = await _replacements!.ForkPointAsync(inReach, old, ct);
        if (anchorNotRead) return NotRead();
        if (forkPoint == null) return Refuse(claim, HeaderCorroboration.RollbackUnproven);

        var read = await _replacements.ReadAsync(forkPoint, old, ct);
        return read.Outcome switch
        {
            ReplacementReading.NotRead => NotRead(),
            ReplacementReading.Failed => Refuse(claim, HeaderCorroboration.RollbackUnproven),
            ReplacementReading.ContradictsShippedAnchor => Refuse(claim, HeaderCorroboration.AnchorContradicted),
            _ => read.Chain,
        };
    }

    /// <summary>The feed did not serve what the claim needed. No verdict and no words: whatever was
    /// being said before stays said, and the read is made again after a short pause.</summary>
    private ReplacementChain? NotRead()
    {
        _rollbackClaims.NotRead(Clock());
        return null;
    }

    /// <summary>Holds the tip against a claim and remembers the claim as refused, so that it is not
    /// examined again at once. Always null: there is no replacement.</summary>
    private ReplacementChain? Refuse(string claim, HeaderCorroboration why)
    {
        _rollbackClaims.Refused(claim, Clock());
        Hold(why);
        return null;
    }

    /// <summary>With nothing new from the feed, looks whether a hold against a rollback claim still has
    /// a claim behind it (one question, asked only while such a hold stands).</summary>
    private async Task ReviewRollbackHoldAsync(CancellationToken ct)
    {
        if (_replacements != null && HeldAgainstRollbackClaim)
            EndRollbackHold((await _replacements.TipStandingAsync(_tip, ct)).Standing);
    }

    private bool HeldAgainstRollbackClaim =>
        LastCorroboration is HeaderCorroboration.RollbackUnproven or HeaderCorroboration.RollbackTooDeep
            or HeaderCorroboration.RollbackSessionSpent;

    /// <summary>A hold against a rollback claim ends when the feed serves the wallet's own block at
    /// the tip again: it no longer says the tip was replaced, so there is nothing to hold against.
    /// Silence ends nothing. (The other holds end with the next run that commits.)</summary>
    private void EndRollbackHold(TipStanding standing)
    {
        if (standing != TipStanding.Agreed) return;
        _rollbackClaims.Forget();
        if (!HeldAgainstRollbackClaim) return;
        LastCorroboration = null;
        SyncStateChanged?.Invoke();
    }

    /// <summary>
    /// The blocks a replacement chain may start from: everything the wallet trusts strictly below
    /// <paramref name="height"/>, nearest first — anchors it learned, shipped anchors, and last the
    /// shipped checkpoint. Nothing below the checkpoint is ever offered: that is the floor (the
    /// walk used to go on down the shipped table to height 1,000), and a tip standing ON the
    /// checkpoint has nothing beneath it to give up.
    /// </summary>
    private List<(long Height, string Hash)> TrustedPointsBelow(long height)
    {
        var floor = _checkpoint.Height;
        if (height <= floor) return [];
        var points = new SortedDictionary<long, string> { [floor] = _checkpoint.Hash };
        for (var h = (floor / _anchors.Interval + 1) * _anchors.Interval; h < height && _anchors.HashAt(h) is { } shipped; h += _anchors.Interval)
            points[h] = shipped;
        lock (_indexLock)
        {
            foreach (var (h, hash) in _learnedAnchors)
                if (h > floor && h < height) points[h] = hash;
        }
        return points.Reverse().Select(p => (p.Key, p.Value)).ToList();
    }

    /// <summary>Forgets every block placed above <paramref name="height"/> — the index, the proven
    /// links and the learned anchors of a branch that a replacement takes the place of. Caller holds
    /// <see cref="_indexLock"/> and indexes the replacement before letting go of it.</summary>
    private void ForgetAbove(long height)
    {
        foreach (var h in _heightToHash.Keys.Where(k => k > height).ToList())
            if (_heightToHash.Remove(h, out var gone)) _hashToHeight.Remove(gone);
        foreach (var h in _linkedHeightToHash.Keys.Where(k => k > height).ToList())
            if (_linkedHeightToHash.Remove(h, out var gone)) _linkedHashToHeight.Remove(gone);
        foreach (var h in _learnedAnchors.Keys.Where(k => k > height).ToList())
            _learnedAnchors.Remove(h);
        _anchorsDirty = true;
    }

    // ── what proofs made against this chain can hold on to (review of 2026-12-23) ───────────────

    /// <summary>
    /// Raised when blocks the wallet had verified have been replaced by a chain it followed. The
    /// argument is the height up to which the chain is still the one it was: a proof made against a
    /// block above it no longer says anything (the header index forgot those blocks; the proofs
    /// made in them used to stay). Raised INSIDE the step that swaps the chain, under the index
    /// lock, so a handler must be quick and must not call back into this chain. A handler may be
    /// told of the same replacement more than once (<see cref="TellBlocksReplaced"/>), so forgetting
    /// must be something it can do twice.
    /// </summary>
    public event Action<long>? BlocksReplaced;

    // The lowest height a listener was to be told of and did not take in (it threw); null = all heard.
    private long? _replacementNotHeard;

    /// <summary>
    /// Tells every listener, each on its own: one that throws stops neither the others nor the
    /// commit this is part of (second review of 2026-12-23: the event was invoked bare inside the
    /// swap, so a throwing listener would have left the index swapped with anchors and tip
    /// unwritten and the session's count unspent). What a listener did not take in is not dropped
    /// either: the height is kept and everyone is told again, lowest height owed, before the next
    /// sync does anything else — until it has been heard. Caller holds <see cref="_indexLock"/>.
    /// </summary>
    private void TellBlocksReplaced(long stillSharedUpTo)
    {
        var height = Math.Min(stillSharedUpTo, _replacementNotHeard ?? long.MaxValue);
        _replacementNotHeard = null;
        foreach (var listener in BlocksReplaced?.GetInvocationList() ?? [])
        {
            try { ((Action<long>)listener)(height); }
            catch { _replacementNotHeard = height; }
        }
    }

    /// <summary>Tells the listeners again of a replacement one of them did not take in.</summary>
    private void RetellBlocksReplaced()
    {
        if (_replacementNotHeard == null) return;
        lock (_indexLock)
        {
            if (_replacementNotHeard is { } owed) TellBlocksReplaced(owed);
        }
    }

    /// <summary>
    /// The block a proof kept across restarts should be bound to: the highest block at or below the
    /// tip that this chain will still be able to name after a restart — a learned or shipped anchor,
    /// or the shipped checkpoint. (The tip itself will not do: after a restart only the newest tip
    /// is in memory, and an older one could not be told from an orphan without fetching headers.)
    /// </summary>
    public (long Height, string Hash) ProofAnchor()
    {
        lock (_indexLock)   // not while a replacement is being swapped in
            return TrustedPointsBelow(_tip.Height + 1) is [var nearest, ..] ? nearest : (_checkpoint.Height, _checkpoint.Hash);
    }

    /// <summary>
    /// Whether this chain still has <paramref name="hash"/> at <paramref name="height"/>: true or
    /// false when it knows the block at that height (checkpoint, anchor, or a header verified this
    /// session); false too when it knows none and has adopted its stored state, since nothing more
    /// will be learned about that height; null when the stored state has not been adopted yet (no
    /// key so far) and the answer may still change.
    /// </summary>
    public bool? StillHolds(long height, string hash)
    {
        string? ours;
        lock (_indexLock)
        {
            ours = height == _checkpoint.Height ? _checkpoint.Hash
                : _anchors.HashAt(height)
                ?? (_learnedAnchors.TryGetValue(height, out var learned) ? learned : null)
                ?? (_heightToHash.TryGetValue(height, out var indexed) ? indexed : null);
        }
        if (ours != null) return Same(ours, hash);
        return _loaded ? false : null;
    }
}
