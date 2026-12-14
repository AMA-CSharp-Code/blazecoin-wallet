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
    /// <param name="view">Both chains as they stand: their contract's output, and each chain's clock.</param>
    public static AuditResult Check(SwapRecord record, SwapView view, ChainProfile theirs, SwapPolicy policy)
    {
        var leg = view.Theirs;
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

        // How long until their refund opens, on their chain's own clock (its median time past).
        var secondsLeft = (long)terms.LockTime - leg.MedianTime;
        if (record.Role == SwapRole.Participant)
        {
            // We are about to lock our coins until OUR chain's clock passes now + ParticipantLockSeconds.
            // Their lock must open later than ours by the margin, or they could take their refund AND
            // claim ours. Both locks are clock times, so the two are compared directly: neither chain
            // slowing down or speeding up moves one against the other.
            var need = (long)policy.ParticipantLockSeconds + policy.MarginSeconds;
            var ourLock = view.Ours.MedianTime + policy.ParticipantLockSeconds;
            if (terms.LockTime < ourLock + policy.MarginSeconds)
                return Refused($"their refund opens {When(terms.LockTime)}; ours would open {When(ourLock)}, and theirs must be at least {policy.MarginSeconds / 3600.0:0.#} h later");
            // The same on their chain's own clock: a node of ours that is behind must not make a near lock look far.
            if (secondsLeft < need)
                return Refused($"their refund opens in about {secondsLeft / 3600.0:0.#} h by their chain's clock; we need {need / 3600.0:0.#} h");
        }
        else if (secondsLeft < theirs.ClaimSafetySeconds)
        {
            // We are about to reveal the secret. Our claim must confirm before their refund opens.
            return Refused($"only {Math.Max(secondsLeft, 0) / 60} min before their refund opens ({When(terms.LockTime)}); a claim needs {theirs.ClaimSafetySeconds / 60} min");
        }

        if (leg.Confirmations < theirs.MinConfirmations)
            return new(AuditVerdict.NotReady, $"their contract has {leg.Confirmations} of {theirs.MinConfirmations} confirmations");

        return AuditResult.Ok;
    }

    private static AuditResult Refused(string reason) => new(AuditVerdict.Refused, reason);

    /// <summary>A lock time as a person reads it.</summary>
    public static string When(long unixSeconds) =>
        DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToString("yyyy-MM-dd HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture);
}
