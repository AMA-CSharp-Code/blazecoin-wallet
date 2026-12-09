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
        var audit = ContractAudit.Check(record, view.Theirs, theirs, policy);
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

        var audit = ContractAudit.Check(record, view.Theirs, theirs, policy);
        return audit.Verdict switch
        {
            AuditVerdict.Ok => new SwapDecision.PrepareClaim(null),
            AuditVerdict.Refused => new SwapDecision.Wait($"not claiming: {audit.Reason}; our refund opens at block {LockHeight(record)}"),
            _ => new SwapDecision.Wait(audit.Reason),
        };
    }

    private static SwapDecision ClaimPrepared(SwapRecord record, SwapView view, ChainProfile theirs)
    {
        var leg = view.Theirs;
        switch (leg.Status)
        {
            case OutputStatus.Unspent:
                return new SwapDecision.Broadcast(SwapTx.Claim);
            case OutputStatus.Spent when leg.Spend!.TxId == record.Theirs.SpendTxId:
                return leg.Spend.Confirmations >= theirs.MinConfirmations
                    ? new SwapDecision.Complete(SwapOutcome.Claimed, "our claim is confirmed")
                    : new SwapDecision.Wait($"our claim has {leg.Spend.Confirmations} of {theirs.MinConfirmations} confirmations");
            case OutputStatus.Spent:
                // Their contract went elsewhere (their refund). If ours is still there, take it back.
                return view.Ours.Status switch
                {
                    OutputStatus.Unspent when RefundIsOpen(record, view) => new SwapDecision.PrepareRefund(),
                    OutputStatus.Unspent => new SwapDecision.Wait($"their contract was spent by someone else; our refund opens at block {LockHeight(record)}"),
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
            case OutputStatus.Spent when leg.Spend!.TxId == record.Ours.SpendTxId:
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

    /// <summary>The refund can be broadcast once the tip is at the lock height: it is valid in the next block.</summary>
    private static bool RefundIsOpen(SwapRecord record, SwapView view) => view.Ours.Height >= LockHeight(record);

    private static uint LockHeight(SwapRecord record) => record.Ours.Terms()!.LockHeight;

    private static string? RevealedSecret(SwapRecord record, SwapView view)
    {
        if (view.Ours.Spend is null) return null;
        Transaction spend;
        try { spend = Transaction.Parse(view.Ours.Spend.RawHex, Network.Main); }
        // A spending transaction we cannot read shows us no secret; the caller parks the swap.
        catch (Exception e) when (e is FormatException or EndOfStreamException or ArgumentException) { return null; }
        var secret = HtlcContract.ExtractSecret(spend, record.Ours.Outpoint(), record.Ours.ContractScript());
        return secret is null ? null : Hex.Encode(secret);
    }
}
