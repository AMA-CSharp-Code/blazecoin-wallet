using NBitcoin;

namespace Blazecoin.AtomicSwap;

/// <summary>What one step did, for the caller to show.</summary>
public sealed record StepReport(string SwapId, SwapStep Step, SwapOutcome Outcome, string What, bool Resting);

/// <summary>
/// Carries out the state machine's decisions. It owns the ORDER of every step: read the chain,
/// decide, write the intent to the journal, act, and let the next reading of the chain confirm
/// the result. It never assumes a broadcast worked or failed. It makes no decision of its own
/// (the state machine does), builds no transaction (<see cref="SwapTransactions"/> does) and
/// starts no swap (<see cref="SwapNegotiator"/> does).
/// </summary>
public sealed class SwapEngine : ISwapEngine
{
    private readonly ISwapJournal _journal;
    private readonly IReadOnlyDictionary<string, ChainAccess> _chains;
    private readonly SwapTransactions _transactions;
    private readonly SwapPolicy _policy;
    private readonly TimeProvider _clock;

    public SwapEngine(ISwapJournal journal, IReadOnlyDictionary<string, ChainAccess> chains, ISwapSigner signer, SwapPolicy policy, TimeProvider? clock = null)
        : this(journal, chains, new SwapTransactions(signer), policy, clock) { }

    /// <param name="clock">This machine's clock. It is used for one thing only: to notice a chain whose own clock is far behind it.</param>
    public SwapEngine(ISwapJournal journal, IReadOnlyDictionary<string, ChainAccess> chains, SwapTransactions transactions, SwapPolicy policy, TimeProvider? clock = null)
    {
        policy.Validate();
        _journal = journal;
        _chains = chains;
        _transactions = transactions;
        _policy = policy;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>One step of one swap: read both chains, decide, do that one thing.</summary>
    public async Task<StepReport> StepAsync(string swapId, CancellationToken ct = default)
    {
        using var owned = _journal.Own(swapId);
        var entry = _journal.LoadExisting(swapId);
        var record = entry.Record;
        if (!record.IsOpen) return Report(record, "finished", resting: true);

        var (ours, theirs) = (_chains.Require(record.Ours.Chain), _chains.Require(record.Theirs.Chain));
        var view = new SwapView(await ObserveAsync(ours, record.Ours, ct), await ObserveAsync(theirs, record.Theirs, ct));

        var decision = SwapStateMachine.Decide(record, view, ours.Profile, theirs.Profile, _policy);
        if (HeldForAStaleChain(record, decision, view, ours, theirs) is { } held) return Report(record, held, resting: true);

        switch (decision)
        {
            case SwapDecision.Wait wait:
                return Report(record, wait.Reason, resting: true);

            case SwapDecision.PrepareFunding:
                return Saved(entry, await PrepareFundingAsync(entry, ours, view.Ours.MedianTime, ct), "funding transaction signed and written down");

            case SwapDecision.MarkFunded:
                return Saved(entry, record with { Step = SwapStep.Funded, Rejections = 0 }, "our contract is on the chain");

            case SwapDecision.PrepareClaim claim:
                return Saved(entry, PrepareClaim(entry, theirs, view.Theirs, claim.SecretHex), "claim signed and written down");

            case SwapDecision.PrepareRefund:
                return Saved(entry, PrepareRefund(entry, ours, view.Ours), "refund signed and written down");

            case SwapDecision.Broadcast broadcast:
                return await BroadcastAsync(entry, broadcast.Tx, ours, theirs, ct);

            case SwapDecision.Complete complete:
                return Saved(entry, record with { Step = SwapStep.Completed, Outcome = complete.Outcome, LastNote = complete.Reason }, complete.Reason, resting: true);

            case SwapDecision.Park park:
                return Saved(entry, record with { ParkedReason = park.Reason }, "PARKED: " + park.Reason, resting: true);

            case var unknown:
                throw new InvalidOperationException($"No handler for {unknown.GetType().Name}.");
        }
    }

    /// <summary>Steps a swap until there is nothing more to do right now.</summary>
    public async Task<StepReport> AdvanceAsync(string swapId, CancellationToken ct = default)
    {
        var report = await StepAsync(swapId, ct);
        for (var i = 0; i < 8 && !report.Resting; i++) report = await StepAsync(swapId, ct);
        return report;
    }

    /// <summary>A person has looked at a parked swap and lets the tool act on it again.</summary>
    public void Resume(string swapId)
    {
        using var owned = _journal.Own(swapId);
        var entry = _journal.LoadOpen(swapId);
        _journal.Save(entry with { Record = entry.Record with { ParkedReason = null, Rejections = 0 } });
    }

    /// <summary>
    /// Gives up a swap that has put nothing on any chain: one still being agreed, or one whose
    /// funding transaction is signed and has never left this machine. The coins the wallet reserved
    /// for it are given back, and the swap is closed as abandoned. Once the funding may have left
    /// (<see cref="SwapRecord.FundingMayHaveLeft"/>) this is refused: the contract may be on the
    /// chain, and closing the record would walk away from coins only its refund can bring back.
    /// </summary>
    public async Task<StepReport> AbandonAsync(string swapId, CancellationToken ct = default)
    {
        using var owned = _journal.Own(swapId);
        var entry = _journal.LoadOpen(swapId);
        var record = entry.Record;
        var nothingSent = record.Step == SwapStep.Negotiating || (record.Step == SwapStep.FundingPrepared && !record.FundingMayHaveLeft);
        if (!nothingSent)
            throw new InvalidOperationException("This swap's funding transaction may be on the network: it cannot be abandoned. It ends with a claim or with its refund.");

        // Closed first, then the coins: if the tool stops in between, the swap is over and the only
        // trace is a coin lock the node forgets when it restarts.
        var closed = record with { Step = SwapStep.Completed, Outcome = SwapOutcome.Abandoned, ParkedReason = null, LastNote = "abandoned before anything was sent" };
        _journal.Save(entry with { Record = closed });
        var what = "abandoned: nothing had been sent";
        if (record.Ours.FundingTxHex is { } funding)
            what += await _chains.Require(record.Ours.Chain).Wallet.ReleaseFundingAsync(funding, ct)
                ? "; the coins reserved for it are back in the wallet"
                : "; the wallet could not be reached to release the coins reserved for it (its node releases them when it restarts)";
        return Report(closed, what, resting: true);
    }

    /// <summary>
    /// Signs our waiting claim or refund again with a higher fee, for when the first one's fee has
    /// turned out too low to confirm in time. Nothing is sent here: the new transaction is written
    /// to the journal, and the next step sends it in place of the old one. Whichever of the two
    /// confirms, the coins arrive at the same script.
    /// </summary>
    public async Task<StepReport> RaiseFeeAsync(string swapId, long feeSat, CancellationToken ct = default)
    {
        using var owned = _journal.Own(swapId);
        var entry = _journal.LoadOpen(swapId);
        var record = entry.Record;
        var claim = record.Step == SwapStep.ClaimPrepared;
        if (!claim && record.Step != SwapStep.RefundPrepared)
            throw new InvalidOperationException("There is no claim or refund waiting on this swap: nothing to raise the fee of.");

        var leg = claim ? record.Theirs : record.Ours;
        var chain = _chains.Require(leg.Chain);
        var oldFee = leg.SpendFeeSat ?? chain.Profile.SpendFeeSatoshis;
        if (feeSat <= oldFee) throw new ArgumentException($"The fee is {oldFee} satoshis now: a higher one is needed.");

        var view = await ObserveAsync(chain, leg, ct);
        long value;
        switch (view.Status)
        {
            case OutputStatus.Unspent:
                value = view.ValueSat;
                break;
            case OutputStatus.Spent when view.Spend!.Confirmations == 0 && (view.Spend.TxId == leg.SpendTxId || view.Spend.TxId == leg.ReplacedSpendTxId):
                // A spend of ours is waiting in the mempool. What the contract holds is what our
                // latest signed spend pays out plus its fee, whichever of ours is the one waiting.
                value = SwapFormat.ParseTransaction(leg.SpendTxHex!).Outputs.Sum(o => o.Value.Satoshi) + oldFee;
                break;
            default:
                throw new InvalidOperationException("The contract is not there to be spent (already spent in a block, or not on the chain): the fee cannot be raised.");
        }

        var replaced = view.Status == OutputStatus.Spent ? view.Spend!.TxId : null;
        var next = claim
            ? record with { Rejections = 0, Theirs = Respent(record.Theirs, _transactions.Claim(record, entry.Secrets, value, feeSat, SecretFor(entry, null)), feeSat, replaced) }
            : record with { Rejections = 0, Ours = Respent(record.Ours, _transactions.Refund(record, entry.Secrets, value, feeSat), feeSat, replaced) };
        return Saved(entry, next, $"{(claim ? "claim" : "refund")} signed again with a fee of {feeSat} satoshis and written down");
    }

    private static SwapLeg Respent(SwapLeg leg, Transaction spend, long feeSat, string? replaced) =>
        leg with { SpendTxHex = spend.ToHex(), SpendTxId = spend.GetHash().ToString(), SpendFeeSat = feeSat, ReplacedSpendTxId = replaced ?? leg.ReplacedSpendTxId };

    private static string SecretFor(SwapEntry entry, string? secretFromChain) =>
        secretFromChain ?? entry.Record.RevealedSecretHex ?? entry.Secrets.SecretHex
            ?? throw new InvalidOperationException("No secret to claim with.");

    // ---- the steps: each returns the record to write; nothing here has touched the network yet ----

    /// <summary>
    /// The two steps that put something at risk on the strength of what the chains show are funding
    /// a contract and letting our own secret out. Both rest on each chain's clock (its median time
    /// past) being the present. A node that is still syncing, or cut off, or on a chain that has
    /// stopped, shows the past: a lock that looks far off may already be open. So neither step is
    /// taken while either chain's clock is far behind this machine's. Everything else (taking a
    /// refund, claiming with a secret that is already public, watching) goes on regardless.
    /// </summary>
    private string? HeldForAStaleChain(SwapRecord record, SwapDecision decision, SwapView view, ChainAccess ours, ChainAccess theirs)
    {
        var atRisk = decision switch
        {
            SwapDecision.PrepareFunding => true,
            SwapDecision.PrepareClaim claim => claim.SecretHex is null && !record.SecretMayBePublic,
            SwapDecision.Broadcast { Tx: SwapTx.Claim } => record.Role == SwapRole.Initiator && !record.SecretMayBePublic,
            _ => false,
        };
        if (!atRisk) return null;

        var now = _clock.GetUtcNow().ToUnixTimeSeconds();
        foreach (var (chain, leg) in new[] { (ours, view.Ours), (theirs, view.Theirs) })
        {
            var behind = now - leg.MedianTime;
            if (behind > _policy.MaxClockLagSeconds)
                return $"not acting: the {chain.Profile.Name} chain's clock reads {ContractAudit.When(leg.MedianTime)}, {behind / 3600.0:0.#} h behind this machine's. "
                     + "Its node is still syncing or cut off, or the chain has stopped; nothing is funded and no secret is shown until it is current";
        }
        return null;
    }

    private async Task<SwapRecord> PrepareFundingAsync(SwapEntry entry, ChainAccess ours, long medianTime, CancellationToken ct)
    {
        var record = entry.Record;
        var lockSeconds = record.Role == SwapRole.Initiator ? _policy.InitiatorLockSeconds : _policy.ParticipantLockSeconds;
        var contract = _transactions.NewContract(record, entry.Secrets, medianTime, lockSeconds);
        var contractHex = Hex.Encode(contract.ToBytes());

        // The wallet signs and locks the coins; nothing is on the network yet. If we stop before
        // the journal write, the only trace is a coin lock the node forgets on restart.
        var rawHex = await ours.Wallet.PrepareFundingAsync(contractHex, record.Ours.AmountSat, ct);
        var funding = SwapFormat.ParseTransaction(rawHex);
        var vout = HtlcContract.FindFundingOutput(funding, contract);
        if (vout < 0 || funding.Outputs[vout].Value.Satoshi != record.Ours.AmountSat)
        {
            // It will never be sent: give the wallet its coins back before saying so.
            await ours.Wallet.ReleaseFundingAsync(rawHex, CancellationToken.None);
            throw new InvalidOperationException("The wallet's funding transaction does not pay the contract the agreed amount.");
        }

        return record with
        {
            Step = SwapStep.FundingPrepared,
            Rejections = 0,
            Ours = record.Ours with { ContractHex = contractHex, FundingTxHex = rawHex, FundingTxId = funding.GetHash().ToString(), FundingVout = vout },
        };
    }

    private SwapRecord PrepareClaim(SwapEntry entry, ChainAccess theirs, LegView theirView, string? secretFromChain)
    {
        var record = entry.Record;
        var secretHex = SecretFor(entry, secretFromChain);
        // The amount comes from the chain when it shows the output, else from the agreement
        // (the chain refuses a claim whose amount does not match, so a wrong one cannot pay out).
        var value = theirView.Status == OutputStatus.Unspent ? theirView.ValueSat : record.Theirs.AmountSat;
        var claim = _transactions.Claim(record, entry.Secrets, value, theirs.Profile.SpendFeeSatoshis, secretHex);

        return record with
        {
            Step = SwapStep.ClaimPrepared,
            Rejections = 0,
            RevealedSecretHex = secretHex,
            // A secret read off the chain is public already; our own is not until the claim is sent.
            SecretMayBePublic = record.SecretMayBePublic || secretFromChain is not null,
            Theirs = record.Theirs with { SpendTxHex = claim.ToHex(), SpendTxId = claim.GetHash().ToString(), SpendFeeSat = theirs.Profile.SpendFeeSatoshis, ReplacedSpendTxId = null },
        };
    }

    private SwapRecord PrepareRefund(SwapEntry entry, ChainAccess ours, LegView ourView)
    {
        var record = entry.Record;
        var refund = _transactions.Refund(record, entry.Secrets, ourView.ValueSat, ours.Profile.SpendFeeSatoshis);

        return record with
        {
            Step = SwapStep.RefundPrepared,
            Rejections = 0,
            Ours = record.Ours with { SpendTxHex = refund.ToHex(), SpendTxId = refund.GetHash().ToString(), SpendFeeSat = ours.Profile.SpendFeeSatoshis, ReplacedSpendTxId = null },
        };
    }

    private async Task<StepReport> BroadcastAsync(SwapEntry entry, SwapTx tx, ChainAccess ours, ChainAccess theirs, CancellationToken ct)
    {
        var record = entry.Record;
        var (client, rawHex) = tx switch
        {
            SwapTx.Funding => (ours.Client, record.Ours.FundingTxHex!),
            SwapTx.Refund => (ours.Client, record.Ours.SpendTxHex!),
            _ => (theirs.Client, record.Theirs.SpendTxHex!),
        };
        if (tx == SwapTx.Claim && !record.SecretMayBePublic)
        {
            // Written before the claim is sent, never after: from here on the secret may be out,
            // whatever becomes of this process or of the answer.
            record = record with { SecretMayBePublic = true };
            entry = entry with { Record = record };
            _journal.Save(entry);
        }
        // The same for our funding: once it may have left, the swap can no longer simply be abandoned.
        var firstFundingAttempt = tx == SwapTx.Funding && !record.FundingMayHaveLeft;
        if (firstFundingAttempt)
        {
            record = record with { FundingMayHaveLeft = true };
            entry = entry with { Record = record };
            _journal.Save(entry);
        }
        var result = await client.BroadcastAsync(rawHex, ct);
        var name = tx.ToString().ToLowerInvariant();

        switch (result.Status)
        {
            case BroadcastStatus.Accepted:
            case BroadcastStatus.AlreadyKnown:
                // Not written as "done": the next reading of the chain says whether it is there.
                if (record.Rejections != 0) _journal.Save(entry with { Record = record with { Rejections = 0 } });
                return Report(record, $"{name} transaction sent", resting: false);

            case BroadcastStatus.Unknown:
                // No answer is not a failure and not a success. Do nothing now; the chain will tell.
                return Report(record, $"{name} transaction: no answer from the node ({result.Detail}); will read the chain again", resting: true);

            default:
                // A node that refuses the very first attempt outright never had the transaction: it has not left.
                if (firstFundingAttempt) record = record with { FundingMayHaveLeft = false };
                var rejections = record.Rejections + 1;
                var note = $"{name} transaction refused: {result.Detail}";
                var next = rejections >= _policy.MaxRejections
                    ? record with { Rejections = rejections, LastNote = note, ParkedReason = $"{note} ({rejections} times)" }
                    : record with { Rejections = rejections, LastNote = note };
                return Saved(entry, next, next.ParkedReason is null ? note : "PARKED: " + next.ParkedReason, resting: true);
        }
    }

    // ---- helpers ----

    private static async Task<LegView> ObserveAsync(ChainAccess chain, SwapLeg leg, CancellationToken ct) =>
        leg.HasOutpoint
            ? await chain.Client.ObserveAsync(leg.FundingTxId!, leg.FundingVout, leg.StartHeight, ct)
            : await TipOnlyAsync(chain, ct);

    private static async Task<LegView> TipOnlyAsync(ChainAccess chain, CancellationToken ct)
    {
        var tip = await chain.Client.GetTipAsync(ct);
        return new LegView(tip.Height, OutputStatus.Unknown, MedianTime: tip.MedianTime);
    }

    private StepReport Saved(SwapEntry entry, SwapRecord next, string what, bool resting = false)
    {
        _journal.Save(entry with { Record = next });
        return Report(next, what, resting);
    }

    private static StepReport Report(SwapRecord record, string what, bool resting) =>
        new(record.Id, record.Step, record.Outcome, what, resting);
}
