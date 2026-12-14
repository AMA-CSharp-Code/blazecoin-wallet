namespace Blazecoin.AtomicSwap;

/// <summary>A chain's numbers the swap rules need. A new coin is a new profile and a chain client; nothing else changes.</summary>
/// <param name="Name">The name both sides use for the chain ("BLZ", "LTC").</param>
/// <param name="BlockSpacingSeconds">Target block time: Blazecoin 30, Litecoin 150. Used to turn <paramref name="ClaimSafetyBlocks"/> into time.</param>
/// <param name="MinConfirmations">How deep a contract must be before we act on it (Blazecoin 20, ATOMIC_SWAPS.md s3).</param>
/// <param name="SpendFeeSatoshis">The fee a claim or refund pays.</param>
/// <param name="ClaimSafetyBlocks">The secret is not revealed with fewer blocks than this left before the other side's refund opens.</param>
public sealed record ChainProfile(string Name, int BlockSpacingSeconds, int MinConfirmations, long SpendFeeSatoshis, int ClaimSafetyBlocks)
{
    public static ChainProfile Blazecoin { get; } = new("BLZ", 30, 20, 10_000, 240);
    public static ChainProfile Litecoin { get; } = new("LTC", 150, 6, 10_000, 48);
    public static ChainProfile Bitcoin { get; } = new("BTC", 600, 2, 10_000, 12);
    /// <summary>Dogecoin's relay fee is far higher per byte than Bitcoin's: a claim or refund pays 0.01 DOGE.</summary>
    public static ChainProfile Dogecoin { get; } = new("DOGE", 60, 20, 1_000_000, 120);

    /// <summary>The time a claim is given to confirm: <see cref="ClaimSafetyBlocks"/> blocks at the target spacing.</summary>
    public long ClaimSafetySeconds => (long)ClaimSafetyBlocks * BlockSpacingSeconds;
}

/// <summary>The time rules of a swap. The side that reveals the secret (the initiator) has the longer lock.</summary>
/// <param name="InitiatorLockSeconds">How long the initiator's coins stay locked before the refund opens (48 h).</param>
/// <param name="ParticipantLockSeconds">The same for the participant (24 h).</param>
/// <param name="MarginSeconds">The participant funds only if the initiator's lock outlasts its own by at least this (12 h).</param>
/// <param name="MaxRejections">A claim or refund the network refuses this many times running is parked for a person to look at.</param>
/// <param name="MaxClockLagSeconds">
/// A chain whose median time is further than this behind this machine's clock is not funded on and
/// no secret is revealed against it: its node is still syncing, or cut off, or the chain has
/// stopped, and what it shows is not the present (4 h; Bitcoin's median time runs about 1 h behind).
/// </param>
public sealed record SwapPolicy(int InitiatorLockSeconds = 48 * 3600, int ParticipantLockSeconds = 24 * 3600, int MarginSeconds = 12 * 3600, int MaxRejections = 3,
    int MaxClockLagSeconds = 4 * 3600)
{
    /// <summary>
    /// A policy under which no swap could ever happen is refused at start-up, not found out when
    /// every participant silently declines: the participant funds only if the initiator's lock
    /// outlasts its own by the margin.
    /// </summary>
    public void Validate()
    {
        if (ParticipantLockSeconds <= 0 || MarginSeconds < 0 || MaxRejections < 1 || MaxClockLagSeconds < 1)
            throw new ArgumentException("The swap policy's times must be positive.");
        if (InitiatorLockSeconds < ParticipantLockSeconds + MarginSeconds)
            throw new ArgumentException("The initiator's lock must be at least the participant's lock plus the margin.");
    }
}

public enum SwapRole { Initiator, Participant }

/// <summary>Where a swap stands. Each value names what is ALREADY in the journal, so a restart knows what may have happened.</summary>
public enum SwapStep
{
    /// <summary>Nothing of ours is at risk: the initiator waits for the acceptance, the participant for the initiator's contract.</summary>
    Negotiating,
    /// <summary>Our signed funding transaction is in the journal. It may or may not have reached the network.</summary>
    FundingPrepared,
    /// <summary>Our funding transaction has been seen on the chain.</summary>
    Funded,
    /// <summary>Our signed claim is in the journal. It carries the secret and may or may not have reached the network.</summary>
    ClaimPrepared,
    /// <summary>Our signed refund is in the journal. It may or may not have reached the network.</summary>
    RefundPrepared,
    Completed,
}

public enum SwapOutcome { None, Claimed, Refunded, Abandoned }

/// <summary>One side's contract as the journal knows it.</summary>
public sealed record SwapLeg
{
    public required string Chain { get; init; }
    public required long AmountSat { get; init; }
    /// <summary>The chain's height when the swap began: the earliest block a spend of this contract can be in. (Only for finding spends: locks are clock times.)</summary>
    public long StartHeight { get; init; }
    public string? ContractHex { get; init; }
    public string? FundingTxId { get; init; }
    public int FundingVout { get; init; }
    /// <summary>Our own contract only: the signed funding transaction.</summary>
    public string? FundingTxHex { get; init; }
    /// <summary>The script our claim (their leg) or our refund (our leg) pays to.</summary>
    public string? PayoutScriptHex { get; init; }
    /// <summary>The transaction of ours that spends this contract: the refund on our leg, the claim on theirs.</summary>
    public string? SpendTxHex { get; init; }
    public string? SpendTxId { get; init; }
    /// <summary>The fee <see cref="SpendTxHex"/> pays; null on entries written before fees could be raised (then it is the chain profile's fee).</summary>
    public long? SpendFeeSat { get; init; }
    /// <summary>The spend this one was signed to replace with a higher fee. While that one sits unconfirmed, ours is sent again.</summary>
    public string? ReplacedSpendTxId { get; init; }

    public bool HasOutpoint => FundingTxId is not null && ContractHex is not null;
}

/// <summary>
/// A swap's record: everything public about it. It holds no private key and, for the initiator,
/// not the secret (those are <see cref="SwapSecrets"/>), so the state machine can read all of it.
/// </summary>
public sealed record SwapRecord
{
    public required string Id { get; init; }
    public required SwapRole Role { get; init; }
    public required string SecretHashHex { get; init; }
    /// <summary>The contract we fund and can refund.</summary>
    public required SwapLeg Ours { get; init; }
    /// <summary>The contract the other side funds and we claim.</summary>
    public required SwapLeg Theirs { get; init; }
    /// <summary>HASH160 of our key that claims their contract.</summary>
    public required string OurClaimKeyHashHex { get; init; }
    /// <summary>HASH160 of our key that refunds our contract.</summary>
    public required string OurRefundKeyHashHex { get; init; }
    /// <summary>HASH160 of the other side's key that claims our contract; null until they send it.</summary>
    public string? TheirClaimKeyHashHex { get; init; }
    /// <summary>The secret once it is public: read from the chain (participant) or revealed by our claim (initiator).</summary>
    public string? RevealedSecretHex { get; init; }
    /// <summary>
    /// True from the moment our claim may have left this machine: it is written BEFORE the first
    /// attempt to send it. While it is false the secret is known to us alone, and a claim that has
    /// become too late to be safe is simply not sent. Once true the secret may be public, and the
    /// only thing left to do with the claim is to keep sending it.
    /// </summary>
    public bool SecretMayBePublic { get; init; }
    /// <summary>
    /// True from the moment our funding transaction may have left this machine: written BEFORE the
    /// first attempt to send it, and taken back only when the node refused that first attempt
    /// outright (it then never had it). While it is false our coins have gone nowhere, and the swap
    /// can simply be abandoned and the coins reserved for it given back to the wallet. Once true
    /// the contract may be on the chain, and the only ways out are the claim and the refund.
    /// </summary>
    public bool FundingMayHaveLeft { get; init; }
    public SwapStep Step { get; init; }
    public SwapOutcome Outcome { get; init; }
    /// <summary>Set when the tool has stopped acting on this swap and a person must look.</summary>
    public string? ParkedReason { get; init; }
    public int Rejections { get; init; }
    public string? LastNote { get; init; }

    public bool IsOpen => Step != SwapStep.Completed;
}

/// <summary>What must never leave the journal: the secret (initiator only) and the swap's two private keys.</summary>
public sealed record SwapSecrets(string? SecretHex, string ClaimKeyHex, string RefundKeyHex);

/// <summary>A journal entry: the record and its secrets, written together.</summary>
public sealed record SwapEntry(SwapRecord Record, SwapSecrets Secrets);

// ---- what the chain shows --------------------------------------------------------------------

public enum OutputStatus
{
    /// <summary>We have no outpoint to look for yet.</summary>
    Unknown,
    /// <summary>The outpoint is neither unspent nor found spent: not broadcast, dropped, or reorganised away.</summary>
    NotSeen,
    Unspent,
    Spent,
}

/// <summary>
/// The transaction that spent a contract output. Zero confirmations = still in the mempool.
/// <paramref name="ScriptSigHex"/> (the input that spends our output) and
/// <paramref name="OutputScriptsHex"/> are as the node itself decoded them, when the chain client
/// can give them: the tool then does not depend on reading another coin's transaction format.
/// </summary>
public sealed record SpendView(string TxId, string RawHex, int Confirmations, string? ScriptSigHex = null, IReadOnlyList<string>? OutputScriptsHex = null)
{
    // A list is compared by reference: two readings of the same spend must still be equal.
    public bool Equals(SpendView? other) =>
        other is not null && TxId == other.TxId && RawHex == other.RawHex && Confirmations == other.Confirmations && ScriptSigHex == other.ScriptSigHex
        && (OutputScriptsHex ?? []).SequenceEqual(other.OutputScriptsHex ?? []);
    public override int GetHashCode() => HashCode.Combine(TxId, Confirmations);
}

/// <summary>A chain's tip: its height and its median time past (seconds since 1970), the clock that lock times are held to.</summary>
public sealed record ChainTip(long Height, long MedianTime);

/// <summary>
/// What one chain shows about one contract output, read in one pass. <paramref name="MedianTime"/>
/// is the chain's median time past at that moment: the clock its lock times are compared with.
/// </summary>
public sealed record LegView(long Height, OutputStatus Status, int Confirmations = 0, long ValueSat = 0, string? ScriptPubKeyHex = null, SpendView? Spend = null, long MedianTime = 0);

public sealed record SwapView(LegView Ours, LegView Theirs);

// ---- the messages the two sides pass each other (by any channel; every one is checked against the chain) ----

public sealed record SwapProposal(string SwapId, string GiveChain, long GiveSat, string GetChain, long GetSat, string SecretHashHex, string InitiatorClaimKeyHashHex);

public sealed record SwapAcceptance(string SwapId, string ParticipantClaimKeyHashHex);

public sealed record ContractNotice(string SwapId, string ContractHex, string FundingTxId, int FundingVout);
