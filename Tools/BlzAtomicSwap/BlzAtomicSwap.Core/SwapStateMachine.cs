using NBitcoin;

namespace Blazecoin.AtomicSwap;

public enum SwapTx { Funding, Claim, Refund }

/// <summary>What to do next. One decision is one step: write the intent, act, write the result.</summary>
public abstract record SwapDecision
{
    /// <summary>Nothing to do now; look again later.</summary>
    public sealed record Wait(string Reason) : SwapDecision;
    /// <summary>Build and sign our funding transaction and write it to the journal (no broadcast).</summary>
    public sealed record PrepareFunding : SwapDecision;
    /// <summary>The chain shows our funding: record it.</summary>
    public sealed record MarkFunded : SwapDecision;
    /// <summary>Build and sign our claim and write it to the journal. <paramref name="SecretHex"/> is set when the chain revealed it.</summary>
    public sealed record PrepareClaim(string? SecretHex) : SwapDecision;
    /// <summary>Build and sign our refund and write it to the journal.</summary>
    public sealed record PrepareRefund : SwapDecision;
    /// <summary>Send a transaction the journal already holds. Safe to repeat.</summary>
    public sealed record Broadcast(SwapTx Tx) : SwapDecision;
    public sealed record Complete(SwapOutcome Outcome, string Reason) : SwapDecision;
    /// <summary>Stop acting on this swap and report: a person must look.</summary>
    public sealed record Park(string Reason) : SwapDecision;
}

/// <summary>
/// The swap state machine: given a swap's record and what the two chains show, it names the next
/// step. Pure: no network, no disk, no clock, no private key. Every decision starts from what the
/// chain shows, so a step that already happened (before a crash, or through a broadcast whose
/// answer was lost) is seen and not done twice.
/// </summary>
public static class SwapStateMachine
{
    /// <param name="ours">The profile of the chain our contract is on.</param>
    /// <param name="theirs">The profile of the chain their contract is on.</param>
    public static SwapDecision Decide(SwapRecord record, SwapView view, ChainProfile ours, ChainProfile theirs, SwapPolicy policy)
    {
        if (record.ParkedReason is not null) return new SwapDecision.Wait("parked: " + record.ParkedReason);
        // A contract of ours that this version cannot read (one locked by block height, made before
        // locks became clock times) is not guessed at.
        if (record.IsOpen && record.Ours.ContractHex is not null && record.Ours.Terms() is null)
            return new SwapDecision.Park("our contract is not one this version makes (an older version locked it by block height): finish the swap with the version that started it");

        return record.Step switch
        {
            SwapStep.Negotiating => Negotiating(record, view, theirs, policy),
            SwapStep.FundingPrepared => view.Ours.Status is OutputStatus.Unspent or OutputStatus.Spent
                ? new SwapDecision.MarkFunded()
                : new SwapDecision.Broadcast(SwapTx.Funding),
            SwapStep.Funded => Funded(record, view, theirs, policy),
            SwapStep.ClaimPrepared => ClaimPrepared(record, view, theirs),
            SwapStep.RefundPrepared => RefundPrepared(record, view, ours),
            _ => new SwapDecision.Wait("the swap is finished"),
        };
    }

    private static SwapDecision Negotiating(SwapRecord record, SwapView view, ChainProfile theirs, SwapPolicy policy)
    {
        if (record.Role == SwapRole.Initiator)
        {
            return record.TheirClaimKeyHashHex is null
                ? new SwapDecision.Wait("waiting for the other side to accept")
                : new SwapDecision.PrepareFunding();
        }

        // The participant funds second, and only against a contract that checks out.
        var audit = ContractAudit.Check(record, view, theirs, policy);
        return audit.Verdict switch
        {
            AuditVerdict.Ok => new SwapDecision.PrepareFunding(),
            AuditVerdict.Refused => new SwapDecision.Complete(SwapOutcome.Abandoned, "not funded: " + audit.Reason),
            _ => new SwapDecision.Wait(audit.Reason),
        };
    }

    private static SwapDecision Funded(SwapRecord record, SwapView view, ChainProfile theirs, SwapPolicy policy)
    {
        switch (view.Ours.Status)
        {
            case OutputStatus.Spent:
                // Somebody spent our contract. Only the claim branch can before the lock, and it shows the secret.
                return RevealedSecret(record, view) is { } secret
                    ? new SwapDecision.PrepareClaim(secret)
                    : new SwapDecision.Park("our contract was spent by a transaction that is not a claim and not our refund");
            case OutputStatus.NotSeen:
                // Dropped from the mempool or reorganised away: the journal still holds it.
                return new SwapDecision.Broadcast(SwapTx.Funding);
        }

        if (RefundIsOpen(record, view)) return new SwapDecision.PrepareRefund();

        if (record.Role == SwapRole.Participant)
            return new SwapDecision.Wait("waiting for the other side to claim (that shows the secret)");

        var audit = ContractAudit.Check(record, view, theirs, policy);
        return audit.Verdict switch
        {
            AuditVerdict.Ok => new SwapDecision.PrepareClaim(null),
            AuditVerdict.Refused => new SwapDecision.Wait($"not claiming: {audit.Reason}; our refund opens {OurRefundOpens(record)}"),
            _ => new SwapDecision.Wait(audit.Reason),
        };
    }

    private static SwapDecision ClaimPrepared(SwapRecord record, SwapView view, ChainProfile theirs)
    {
        var leg = view.Theirs;
        switch (leg.Status)
        {
            case OutputStatus.Unspent:
                return ClaimMayStillBeSent(record, view, theirs);
            case OutputStatus.Spent when leg.Spend!.Confirmations == 0 && leg.Spend.TxId == record.Theirs.ReplacedSpendTxId:
                // The claim we signed a higher fee over is still waiting: send the one that replaces it.
                return new SwapDecision.Broadcast(SwapTx.Claim);
            case OutputStatus.Spent when IsOurSpend(leg.Spend!, record.Theirs):
                return leg.Spend.Confirmations >= theirs.MinConfirmations
                    ? new SwapDecision.Complete(SwapOutcome.Claimed, "our claim is confirmed")
                    : new SwapDecision.Wait($"our claim has {leg.Spend.Confirmations} of {theirs.MinConfirmations} confirmations");
            case OutputStatus.Spent:
                // Their contract went elsewhere (their refund). If ours is still there, take it back.
                return view.Ours.Status switch
                {
                    OutputStatus.Unspent when RefundIsOpen(record, view) => new SwapDecision.PrepareRefund(),
                    OutputStatus.Unspent => new SwapDecision.Wait($"their contract was spent by someone else; our refund opens {OurRefundOpens(record)}"),
                    _ => new SwapDecision.Park("their contract was spent by someone else and ours is not refundable"),
                };
            default:
                return new SwapDecision.Wait("their contract is not on the chain at the moment (reorganisation?)");
        }
    }

    private static SwapDecision RefundPrepared(SwapRecord record, SwapView view, ChainProfile ours)
    {
        var leg = view.Ours;
        switch (leg.Status)
        {
            case OutputStatus.Unspent:
                return new SwapDecision.Broadcast(SwapTx.Refund);
            case OutputStatus.Spent when leg.Spend!.Confirmations == 0 && leg.Spend.TxId == record.Ours.ReplacedSpendTxId:
                return new SwapDecision.Broadcast(SwapTx.Refund);
            case OutputStatus.Spent when IsOurSpend(leg.Spend!, record.Ours):
                return leg.Spend.Confirmations >= ours.MinConfirmations
                    ? new SwapDecision.Complete(SwapOutcome.Refunded, "our refund is confirmed")
                    : new SwapDecision.Wait($"our refund has {leg.Spend.Confirmations} of {ours.MinConfirmations} confirmations");
            case OutputStatus.Spent:
                // The other side claimed first. That shows the secret, so we claim theirs.
                return RevealedSecret(record, view) is { } secret
                    ? new SwapDecision.PrepareClaim(secret)
                    : new SwapDecision.Park("our contract was spent by a transaction that is not a claim and not our refund");
            default:
                return new SwapDecision.Wait("our contract is not on the chain at the moment (reorganisation?)");
        }
    }

    /// <summary>
    /// The refund can be sent once the chain's median time past is AFTER the lock time: it is then
    /// valid in the next block (a transaction is final when its lock time is below that clock). At
    /// the lock time itself it is not, and sending it would only be refused.
    /// </summary>
    private static bool RefundIsOpen(SwapRecord record, SwapView view) => view.Ours.MedianTime > LockTime(record);

    private static uint LockTime(SwapRecord record) => record.Ours.Terms()!.LockTime;

    private static string OurRefundOpens(SwapRecord record) => "after " + ContractAudit.When(LockTime(record));

    /// <summary>
    /// Our claim is signed and their contract is still there. Sending it shows the secret to
    /// everyone, so the rule that held when it was signed is asked again now: is there still time
    /// for it to confirm before their refund opens? If the tool was stopped between the signing and
    /// the sending and comes back too late, the claim stays unsent, the secret stays ours, and our
    /// own refund is the way out. That holds only while the claim has never left this machine
    /// (<see cref="SwapRecord.SecretMayBePublic"/>) and the secret is ours to keep (the initiator's:
    /// the participant's came off the chain and is public already).
    /// </summary>
    private static SwapDecision ClaimMayStillBeSent(SwapRecord record, SwapView view, ChainProfile theirs)
    {
        if (record.Role == SwapRole.Participant || record.SecretMayBePublic) return new SwapDecision.Broadcast(SwapTx.Claim);
        if (record.Theirs.Terms() is not { } terms) return new SwapDecision.Park("their contract can no longer be read from the journal");

        var secondsLeft = (long)terms.LockTime - view.Theirs.MedianTime;
        if (secondsLeft >= theirs.ClaimSafetySeconds) return new SwapDecision.Broadcast(SwapTx.Claim);

        return view.Ours.Status == OutputStatus.Unspent && RefundIsOpen(record, view)
            ? new SwapDecision.PrepareRefund()
            : new SwapDecision.Wait($"not sending the claim: only {Math.Max(secondsLeft, 0) / 60} min before their refund opens, a claim needs {theirs.ClaimSafetySeconds / 60}; "
                                    + $"the secret has not left this machine and our refund opens {OurRefundOpens(record)}");
    }

    /// <summary>
    /// Whether a spend of a contract is the one we made. Its id is the first sign, but an id can be
    /// changed by anyone who re-encodes the signature (and a spend replaced with a higher fee has a
    /// new one), so the second is what it does: it pays the script our claim or refund pays.
    /// </summary>
    private static bool IsOurSpend(SpendView spend, SwapLeg leg)
    {
        if (spend.TxId == leg.SpendTxId) return true;
        if (leg.PayoutScriptHex is not { Length: > 0 } payout) return false;
        if (spend.OutputScriptsHex is { } scripts) return scripts.Any(s => Hex.Same(s, payout));
        return SwapFormat.TryParseTransaction(spend.RawHex) is { } tx && tx.Outputs.Any(o => Hex.Same(Hex.Encode(o.ScriptPubKey.ToBytes()), payout));
    }

    /// <summary>
    /// The secret a claim of our contract showed. The spending input's script is taken as the node
    /// decoded it when the chain client gives it; otherwise the raw transaction is read here. A
    /// spend that shows no secret by either road gives null, and the caller parks the swap.
    /// </summary>
    private static string? RevealedSecret(SwapRecord record, SwapView view)
    {
        if (view.Ours.Spend is not { } spend) return null;
        byte[]? secret = null;
        if (spend.ScriptSigHex is { Length: > 0 } scriptSig)
        {
            try { secret = HtlcContract.ExtractSecret(new Script(Hex.Decode(scriptSig)), record.Ours.ContractScript()); }
            catch (FormatException) { secret = null; }
        }
        if (secret is null && SwapFormat.TryParseTransaction(spend.RawHex) is { } tx)
            secret = HtlcContract.ExtractSecret(tx, record.Ours.Outpoint(), record.Ours.ContractScript());
        return secret is null ? null : Hex.Encode(secret);
    }
}
