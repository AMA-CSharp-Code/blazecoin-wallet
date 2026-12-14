using NBitcoin;

namespace Blazecoin.AtomicSwap;

/// <summary>
/// Puts a swap's transactions together from the journal record: the contract builder supplies
/// the scripts and the shape, the signer the signatures. It reads no chain and writes no journal.
/// </summary>
public sealed class SwapTransactions(ISwapSigner signer)
{
    /// <summary>Our contract, locked for <paramref name="lockSeconds"/> from the chain's median time <paramref name="medianTime"/>.</summary>
    public Script NewContract(SwapRecord record, SwapSecrets secrets, long medianTime, long lockSeconds) =>
        HtlcContract.Build(new HtlcTerms(
            Hex.Decode(record.SecretHashHex),
            new KeyId(Hex.Decode(record.TheirClaimKeyHashHex!)),
            signer.PublicKey(secrets, SwapKey.Refund).Hash,
            checked((uint)(medianTime + lockSeconds))));

    /// <summary>Our signed claim of their contract, carrying the secret.</summary>
    public Transaction Claim(SwapRecord record, SwapSecrets secrets, long valueSat, long feeSat, string secretHex)
    {
        var contract = record.Theirs.ContractScript();
        var claim = HtlcContract.BuildClaim(record.Theirs.Outpoint(), valueSat, record.Theirs.PayoutScript(), feeSat);
        var signature = signer.Sign(secrets, SwapKey.Claim, HtlcContract.SignatureHash(claim, contract));
        HtlcContract.AttachClaim(claim, contract, signature, signer.PublicKey(secrets, SwapKey.Claim), Hex.Decode(secretHex));
        return claim;
    }

    /// <summary>Our signed refund of our own contract, valid after its lock time.</summary>
    public Transaction Refund(SwapRecord record, SwapSecrets secrets, long valueSat, long feeSat)
    {
        var contract = record.Ours.ContractScript();
        var refund = HtlcContract.BuildRefund(record.Ours.Outpoint(), valueSat, record.Ours.PayoutScript(), feeSat, record.Ours.Terms()!.LockTime);
        var signature = signer.Sign(secrets, SwapKey.Refund, HtlcContract.SignatureHash(refund, contract));
        HtlcContract.AttachRefund(refund, contract, signature, signer.PublicKey(secrets, SwapKey.Refund));
        return refund;
    }
}
