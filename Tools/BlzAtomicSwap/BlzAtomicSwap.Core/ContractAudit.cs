namespace Blazecoin.AtomicSwap;

public enum AuditVerdict
{
    Ok,
    /// <summary>Nothing wrong yet, but not safe to act on: not seen, or not deep enough.</summary>
    NotReady,
    /// <summary>The contract will never be acceptable: wrong hash, wrong key, too little, too late, already spent.</summary>
    Refused,
}

public sealed record AuditResult(AuditVerdict Verdict, string Reason)
{
    public static AuditResult Ok { get; } = new(AuditVerdict.Ok, "the other side's contract checks out");
}

/// <summary>
/// The checks on the OTHER side's contract, made before we fund (participant) or reveal the
/// secret (initiator). Everything is read from the script and from what the chain shows; nothing
/// the other side said about it is taken on trust. Pure.
/// </summary>
public static class ContractAudit
{
    public static AuditResult Check(SwapRecord record, LegView leg, ChainProfile theirs, SwapPolicy policy)
    {
        if (!record.Theirs.HasOutpoint) return new(AuditVerdict.NotReady, "waiting for the other side's contract");

        var terms = record.Theirs.Terms();
        if (terms is null) return Refused("their script is not the swap contract");
        if (!Hex.Same(Hex.Encode(terms.SecretHash), record.SecretHashHex))
            return Refused("their contract is locked to a different secret");
        if (!Hex.Same(Hex.Encode(terms.Claimer.ToBytes()), record.OurClaimKeyHashHex))
            return Refused("their contract does not pay our key");

        switch (leg.Status)
        {
            case OutputStatus.Spent: return Refused("their contract is already spent");
            case OutputStatus.Unspent: break;
            default: return new(AuditVerdict.NotReady, "their funding transaction is not on the chain yet");
        }

        var wantScript = Hex.Encode(HtlcContract.FundingScript(record.Theirs.ContractScript()).ToBytes());
        if (!Hex.Same(wantScript, leg.ScriptPubKeyHex))
            return Refused("that output does not pay their contract");
        if (leg.ValueSat < record.Theirs.AmountSat)
            return Refused($"their contract holds {leg.ValueSat} satoshis, less than the {record.Theirs.AmountSat} agreed");

        var blocksLeft = terms.LockHeight - leg.Height;
        if (record.Role == SwapRole.Participant)
        {
            // We are about to lock our coins for ParticipantLockSeconds. The initiator's lock must
            // outlast ours by the margin, or they could take the refund AND claim ours.
            var secondsLeft = blocksLeft * theirs.BlockSpacingSeconds;
            if (secondsLeft < policy.ParticipantLockSeconds + policy.MarginSeconds)
                return Refused($"their lock opens in about {secondsLeft / 3600} h; we need {(policy.ParticipantLockSeconds + policy.MarginSeconds) / 3600} h");
        }
        else if (blocksLeft < theirs.ClaimSafetyBlocks)
        {
            // We are about to reveal the secret. Our claim must confirm before their refund opens.
            return Refused($"only {blocksLeft} blocks before their refund opens; a claim needs {theirs.ClaimSafetyBlocks}");
        }

        if (leg.Confirmations < theirs.MinConfirmations)
            return new(AuditVerdict.NotReady, $"their contract has {leg.Confirmations} of {theirs.MinConfirmations} confirmations");

        return AuditResult.Ok;
    }

    private static AuditResult Refused(string reason) => new(AuditVerdict.Refused, reason);
}
