using NBitcoin;

namespace Blazecoin.AtomicSwap;

/// <summary>Signs with the swap's own keys, which live in its journal entry (ATOMIC_SWAPS.md s6a: the journal is the backup).</summary>
public sealed class LocalKeySigner : ISwapSigner
{
    public PubKey PublicKey(SwapSecrets secrets, SwapKey key) => KeyOf(secrets, key).PubKey;

    public byte[] Sign(SwapSecrets secrets, SwapKey key, uint256 hash) => KeyOf(secrets, key).Sign(hash).ToDER();

    public SwapSecrets CreateSecrets(bool withSecret) => new(
        withSecret ? Hex.Encode(RandomUtils.GetBytes(HtlcContract.SecretSize)) : null,
        Hex.Encode(new Key().ToBytes()),
        Hex.Encode(new Key().ToBytes()));

    private static Key KeyOf(SwapSecrets secrets, SwapKey key) =>
        new(Hex.Decode(key == SwapKey.Claim ? secrets.ClaimKeyHex : secrets.RefundKeyHex));
}
