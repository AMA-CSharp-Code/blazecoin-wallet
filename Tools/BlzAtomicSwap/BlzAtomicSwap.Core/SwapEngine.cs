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

    public SwapEngine(ISwapJournal journal, IReadOnlyDictionary<string, ChainAccess> chains, ISwapSigner signer, SwapPolicy policy)
    {
        policy.Validate();
        _journal = journal;
        _chains = chains;
        _transactions = new SwapTransactions(signer);
        _policy = policy;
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

        switch (SwapStateMachine.Decide(record, view, ours.Profile, theirs.Profile, _policy))
        {
            case SwapDecision.Wait wait:
                return Report(record, wait.Reason, resting: true);

            case SwapDecision.PrepareFunding:
                return Saved(entry, await PrepareFundingAsync(entry, ours, view.Ours.Height, ct), "funding transaction signed and written down");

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

    // ---- the steps: each returns the record to write; nothing here has touched the network yet ----

    private async Task<SwapRecord> PrepareFundingAsync(SwapEntry entry, ChainAccess ours, long height, CancellationToken ct)
    {
        var record = entry.Record;
        var lockSeconds = record.Role == SwapRole.Initiator ? _policy.InitiatorLockSeconds : _policy.ParticipantLockSeconds;
        var contract = _transactions.NewContract(record, entry.Secrets, height, ours.Profile.BlocksFor(lockSeconds));
        var contractHex = Hex.Encode(contract.ToBytes());

        // The wallet signs and locks the coins; nothing is on the network yet. If we stop before
        // the journal write, the only trace is a coin lock the node forgets on restart.
        var rawHex = await ours.Wallet.PrepareFundingAsync(contractHex, record.Ours.AmountSat, ct);
        var funding = Transaction.Parse(rawHex, Network.Main);
        var vout = HtlcContract.FindFundingOutput(funding, contract);
        if (vout < 0 || funding.Outputs[vout].Value.Satoshi != record.Ours.AmountSat)
            throw new InvalidOperationException("The wallet's funding transaction does not pay the contract the agreed amount.");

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
        var secretHex = secretFromChain ?? record.RevealedSecretHex ?? entry.Secrets.SecretHex
            ?? throw new InvalidOperationException("No secret to claim with.");
        // The amount comes from the chain when it shows the output, else from the agreement
        // (the chain refuses a claim whose amount does not match, so a wrong one cannot pay out).
        var value = theirView.Status == OutputStatus.Unspent ? theirView.ValueSat : record.Theirs.AmountSat;
        var claim = _transactions.Claim(record, entry.Secrets, value, theirs.Profile.SpendFeeSatoshis, secretHex);

        return record with
        {
            Step = SwapStep.ClaimPrepared,
            Rejections = 0,
            RevealedSecretHex = secretHex,
            Theirs = record.Theirs with { SpendTxHex = claim.ToHex(), SpendTxId = claim.GetHash().ToString() },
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
            Ours = record.Ours with { SpendTxHex = refund.ToHex(), SpendTxId = refund.GetHash().ToString() },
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
            : new LegView(await chain.Client.GetHeightAsync(ct), OutputStatus.Unknown);

    private StepReport Saved(SwapEntry entry, SwapRecord next, string what, bool resting = false)
    {
        _journal.Save(entry with { Record = next });
        return Report(next, what, resting);
    }

    private static StepReport Report(SwapRecord record, string what, bool resting) =>
        new(record.Id, record.Step, record.Outcome, what, resting);
}
