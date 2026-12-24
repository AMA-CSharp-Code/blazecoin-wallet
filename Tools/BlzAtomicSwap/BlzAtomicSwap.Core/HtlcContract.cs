using NBitcoin;
using NBitcoin.Crypto;

namespace Blazecoin.AtomicSwap;

/// <summary>What a contract says: who can claim with the secret, who gets the coin back, and from when.</summary>
/// <param name="SecretHash">SHA-256 of the 32-byte secret.</param>
/// <param name="Claimer">HASH160 of the key that claims with the secret.</param>
/// <param name="Refunder">HASH160 of the key that takes the refund.</param>
/// <param name="LockTime">
/// A clock time (seconds since 1970, UTC). The refund is valid once the chain's median time past
/// is AFTER it. A clock time, not a block height, because a swap spans two chains and only time is
/// the same on both: a chain that slows down does not move its lock relative to the other's.
/// </param>
public sealed record HtlcTerms(byte[] SecretHash, KeyId Claimer, KeyId Refunder, uint LockTime);

/// <summary>
/// The contract builder: builds and parses the redeem script, the claim and the refund. Pure
/// functions only: no network, no disk, no keys (a signature is handed in). The script is the
/// Decred <c>atomicswap</c> contract, which also fixes the secret's size at 32 bytes so a
/// secret that one chain can push and the other cannot is never accepted:
/// <code>
/// OP_IF
///     OP_SIZE 32 OP_EQUALVERIFY OP_SHA256 &lt;H&gt; OP_EQUALVERIFY OP_DUP OP_HASH160 &lt;claimer&gt;
/// OP_ELSE
///     &lt;lock time&gt; OP_CHECKLOCKTIMEVERIFY OP_DROP OP_DUP OP_HASH160 &lt;refunder&gt;
/// OP_ENDIF
/// OP_EQUALVERIFY OP_CHECKSIG
/// </code>
/// It is paid to as P2SH. Signatures are classical ECDSA (ATOMIC_SWAPS.md s3).
/// </summary>
public static class HtlcContract
{
    public const int SecretSize = 32;

    /// <summary>
    /// Lock times at or above this are clock times, below it block heights (consensus rule). The
    /// tool uses clock times only: a contract locked by height is not one it makes or accepts.
    /// </summary>
    public const uint LockTimeThreshold = 500_000_000;

    /// <summary>
    /// The input sequence of a claim and of a refund: not final, so a refund's lock time is
    /// enforced, and it signals that the transaction may be replaced (BIP125), so a claim or
    /// refund whose fee turns out too low can be sent again with a higher one.
    /// </summary>
    public const uint SpendSequence = 0xFFFFFFFD;

    public static byte[] HashSecret(byte[] secret) => Hashes.SHA256(secret);

    public static Script Build(HtlcTerms terms)
    {
        if (terms.SecretHash.Length != 32) throw new ArgumentException("The secret hash is 32 bytes.", nameof(terms));
        if (terms.LockTime < LockTimeThreshold)
            throw new ArgumentException("The lock is a clock time (seconds since 1970), not a block height.", nameof(terms));

        return new Script(
            OpcodeType.OP_IF,
            OpcodeType.OP_SIZE, Op.GetPushOp(SecretSize), OpcodeType.OP_EQUALVERIFY,
            OpcodeType.OP_SHA256, Op.GetPushOp(terms.SecretHash), OpcodeType.OP_EQUALVERIFY,
            OpcodeType.OP_DUP, OpcodeType.OP_HASH160, Op.GetPushOp(terms.Claimer.ToBytes()),
            OpcodeType.OP_ELSE,
            Op.GetPushOp((long)terms.LockTime), OpcodeType.OP_CHECKLOCKTIMEVERIFY, OpcodeType.OP_DROP,
            OpcodeType.OP_DUP, OpcodeType.OP_HASH160, Op.GetPushOp(terms.Refunder.ToBytes()),
            OpcodeType.OP_ENDIF,
            OpcodeType.OP_EQUALVERIFY, OpcodeType.OP_CHECKSIG);
    }

    /// <summary>
    /// Reads a contract's terms, or null when the script is not EXACTLY this contract. A script
    /// from the other side is never trusted: it is parsed, then rebuilt from the parsed terms
    /// and compared byte for byte, so nothing extra can hide in it.
    /// </summary>
    public static HtlcTerms? TryParse(Script script)
    {
        try
        {
            var ops = script.ToOps().ToList();
            if (ops.Count != 20) return null;
            var hash = ops[5].PushData;
            var claimer = ops[9].PushData;
            var lockTime = ops[11].GetLong();
            var refunder = ops[16].PushData;
            if (hash is not { Length: 32 } || claimer is not { Length: 20 } || refunder is not { Length: 20 }) return null;
            if (lockTime is null or < LockTimeThreshold or > uint.MaxValue) return null;

            var terms = new HtlcTerms(hash, new KeyId(claimer), new KeyId(refunder), (uint)lockTime.Value);
            return Build(terms).ToBytes().AsSpan().SequenceEqual(script.ToBytes()) ? terms : null;
        }
        catch (Exception e) when (e is FormatException or ArgumentException or InvalidOperationException or EndOfStreamException)
        {
            return null;
        }
    }

    /// <summary>The script a funding transaction pays to (P2SH of the contract).</summary>
    public static Script FundingScript(Script contract) => contract.Hash.ScriptPubKey;

    /// <summary>The output of a funding transaction that pays the contract, or -1.</summary>
    public static int FindFundingOutput(Transaction funding, Script contract)
    {
        var want = FundingScript(contract);
        for (var i = 0; i < funding.Outputs.Count; i++)
            if (funding.Outputs[i].ScriptPubKey == want) return i;
        return -1;
    }

    /// <summary>An unsigned claim: spends the contract output to <paramref name="payTo"/>, valid at once.</summary>
    public static Transaction BuildClaim(OutPoint funding, long valueSat, Script payTo, long feeSat) =>
        BuildSpend(funding, valueSat, payTo, feeSat, lockTime: 0, sequence: SpendSequence);

    /// <summary>An unsigned refund: the same spend, carrying the contract's lock time so it is valid only after it.</summary>
    public static Transaction BuildRefund(OutPoint funding, long valueSat, Script payTo, long feeSat, uint lockTime) =>
        BuildSpend(funding, valueSat, payTo, feeSat, lockTime, SpendSequence);

    private static Transaction BuildSpend(OutPoint funding, long valueSat, Script payTo, long feeSat, uint lockTime, uint sequence)
    {
        if (feeSat < 0 || feeSat >= valueSat) throw new ArgumentException("The fee must be less than the locked amount.", nameof(feeSat));
        var tx = SwapFormat.Network.CreateTransaction();
        tx.Version = 1;
        tx.Inputs.Add(new TxIn(funding) { Sequence = sequence });
        tx.Outputs.Add(new TxOut(Money.Satoshis(valueSat - feeSat), payTo));
        tx.LockTime = new LockTime(lockTime);
        return tx;
    }

    /// <summary>The hash a claim or refund signs (legacy SIGHASH_ALL over the contract).</summary>
    public static uint256 SignatureHash(Transaction spend, Script contract) =>
        spend.GetSignatureHash(contract, 0, SigHash.All, null, HashVersion.Original);

    /// <summary>Completes a claim: signature, key, the secret, and the branch selector for the claim side.</summary>
    public static void AttachClaim(Transaction spend, Script contract, byte[] derSignature, PubKey key, byte[] secret)
    {
        if (secret.Length != SecretSize) throw new ArgumentException("The secret is 32 bytes.", nameof(secret));
        spend.Inputs[0].ScriptSig = new Script(
            Op.GetPushOp(WithHashType(derSignature)), Op.GetPushOp(key.ToBytes()), Op.GetPushOp(secret),
            OpcodeType.OP_1, Op.GetPushOp(contract.ToBytes()));
    }

    /// <summary>Completes a refund: signature, key, and the branch selector for the refund side.</summary>
    public static void AttachRefund(Transaction spend, Script contract, byte[] derSignature, PubKey key)
    {
        spend.Inputs[0].ScriptSig = new Script(
            Op.GetPushOp(WithHashType(derSignature)), Op.GetPushOp(key.ToBytes()),
            OpcodeType.OP_0, Op.GetPushOp(contract.ToBytes()));
    }

    /// <summary>
    /// The secret a transaction revealed when it claimed this contract's output, or null when the
    /// transaction does not spend it by the claim branch (a refund reveals nothing).
    /// </summary>
    public static byte[]? ExtractSecret(Transaction spend, OutPoint funding, Script contract)
    {
        foreach (var input in spend.Inputs)
            if (input.PrevOut == funding) return ExtractSecret(input.ScriptSig, contract);
        return null;
    }

    /// <summary>The same, from the script of the input that spends the contract's output.</summary>
    public static byte[]? ExtractSecret(Script scriptSig, Script contract) =>
        TryParse(contract) is { } terms ? FindPreimage(scriptSig, terms.SecretHash) : null;

    /// <summary>
    /// The 32 bytes pushed anywhere in <paramref name="scriptSig"/> whose SHA-256 is <paramref name="secretHash"/>,
    /// or null. It does not ask the script to have the shape this tool gives its own claims: a block accepts a
    /// P2SH claim with other pushes in front of them or with the secret pushed another way, and whoever claims
    /// first chooses the shape. The secret is public the moment such a claim is in a block, so it must be read
    /// from it whatever its shape (audit 2026-12-17). A script that cannot be read gives null.
    /// </summary>
    public static byte[]? FindPreimage(Script scriptSig, byte[] secretHash)
    {
        try
        {
            foreach (var op in scriptSig.ToOps())
                if (op.PushData is { Length: SecretSize } pushed && HashSecret(pushed).AsSpan().SequenceEqual(secretHash))
                    return pushed;
        }
        catch (Exception e) when (e is FormatException or EndOfStreamException or ArgumentException or IndexOutOfRangeException) { }
        return null;
    }

    private static byte[] WithHashType(byte[] derSignature) => [.. derSignature, (byte)SigHash.All];
}
