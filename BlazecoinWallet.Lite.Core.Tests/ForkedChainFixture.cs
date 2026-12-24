using BlazecoinWallet.Lite.Data;
using NBitcoin;
using NBitcoin.DataEncoders;

namespace BlazecoinWallet.Lite.Core.Tests;

/// <summary>
/// A small chain with forks in it, MINED at the chain's minimum difficulty — what the real mainnet
/// run in <see cref="HeaderChainFixture"/> cannot show: two valid chains from one block (bug-bounty
/// report 2026-12-23, where the wallet took a gateway's word that its tip had been replaced).
/// <code>
///   S0 (4) ← X1 (5, holds a real coinbase) ← X2 (6) ← X3 (7)
///      └──── B1 (5) ← B2 (6) ← B3 (7) ← B4 (8)  └──── C3 (7) ← C4 (8)
///      └──── D1 (5, holds a transaction that SPENDS a coin)
/// </code>
/// The headers are built deterministically; only the ten nonces were found by work, once (about
/// a million scrypt hashes each), and are pinned. Changing any header needs new ones: set
/// HEADER_FORK_GRIND=1 and run <see cref="HeaderRollbackTests.Regrind_the_forked_chain"/>, which prints them.
/// </summary>
internal sealed class ForkedChainFixture
{
    public const uint Bits = 0x1e0fffff;   // powLimit — the easiest target the chain allows
    private const long T0 = 1_790_000_000;

    /// <summary>X1, X2, X3, B1, B2, B3, C3, C4, B4, D1.</summary>
    public static readonly uint[] PinnedNonces =
        [2538953747u, 2796203614u, 1901417904u, 3232411569u, 2661984992u, 279626150u, 1174407476u, 2460659406u, 1577063280u, 3456107424u];

    private static readonly Lazy<ForkedChainFixture> _pinned = new(() => new ForkedChainFixture(PinnedNonces));
    public static ForkedChainFixture Pinned => _pinned.Value;

    public readonly BlockHeader S0, X1, X2, X3, B1, B2, B3, C3, C4, B4, D1;

    /// <summary>The coin D1's transaction spends (an outpoint of no real transaction: only the
    /// spend is looked at), and that transaction with its proof in D1.</summary>
    public static readonly string SpentTxId = new('5', 64);
    public readonly Transaction Spender;
    public readonly string SpenderProofHex;
    public readonly Transaction Coinbase;
    public readonly string CoinTxId, CoinAddress, CoinProofHex;
    public readonly long CoinSatoshis;

    public ForkedChainFixture(uint[] nonces)
    {
        var net = BlazecoinNetwork.Instance;
        Coinbase = Transaction.Parse(HeaderChainFixture.ProofRawTx, net);   // a real mainnet coinbase, re-housed in X1
        CoinTxId = Coinbase.GetHash().ToString();
        CoinSatoshis = Coinbase.Outputs[0].Value.Satoshi;
        CoinAddress = Coinbase.Outputs[0].ScriptPubKey.GetDestinationAddress(net)!.ToString();

        S0 = Header(new uint256(4UL), new uint256(0x50UL), T0, 0);

        var block = net.Consensus.ConsensusFactory.CreateBlock();
        block.Transactions.Add(Coinbase);
        block.UpdateMerkleRoot();
        Fill(block.Header, S0.GetHash(), block.Header.HashMerkleRoot, T0 + 30, nonces[0]);
        X1 = block.Header;
        CoinProofHex = Encoders.Hex.EncodeData(new MerkleBlock(block, [Coinbase.GetHash()]).ToBytes());

        X2 = Header(X1.GetHash(), new uint256(0x62UL), T0 + 60, nonces[1]);
        X3 = Header(X2.GetHash(), new uint256(0x73UL), T0 + 90, nonces[2]);
        B1 = Header(S0.GetHash(), new uint256(0xB1UL), T0 + 31, nonces[3]);
        B2 = Header(B1.GetHash(), new uint256(0xB2UL), T0 + 61, nonces[4]);
        B3 = Header(B2.GetHash(), new uint256(0xB3UL), T0 + 91, nonces[5]);
        C3 = Header(X2.GetHash(), new uint256(0xC3UL), T0 + 92, nonces[6]);
        C4 = Header(C3.GetHash(), new uint256(0xC4UL), T0 + 122, nonces[7]);
        B4 = Header(B3.GetHash(), new uint256(0xB4UL), T0 + 121, nonces[8]);

        Spender = net.CreateTransaction();
        Spender.Inputs.Add(new TxIn(new OutPoint(uint256.Parse(SpentTxId), 0)));
        Spender.Outputs.Add(new TxOut(Money.Satoshis(1_000), Coinbase.Outputs[0].ScriptPubKey));
        var spending = net.Consensus.ConsensusFactory.CreateBlock();
        spending.Transactions.Add(Spender);
        spending.UpdateMerkleRoot();
        Fill(spending.Header, S0.GetHash(), spending.Header.HashMerkleRoot, T0 + 33, nonces[9]);
        D1 = spending.Header;
        SpenderProofHex = Encoders.Hex.EncodeData(new MerkleBlock(spending, [Spender.GetHash()]).ToBytes());
    }

    /// <summary>The headers that carry work, in the order of <see cref="PinnedNonces"/>.</summary>
    public BlockHeader[] Mined => [X1, X2, X3, B1, B2, B3, C3, C4, B4, D1];

    /// <summary>A header at this chain's difficulty with whatever nonce it is given — no work unless the nonce was ground.</summary>
    public static BlockHeader Header(uint256 prev, uint256 merkleRoot, long time, uint nonce)
    {
        var header = BlazecoinNetwork.Instance.Consensus.ConsensusFactory.CreateBlockHeader();
        Fill(header, prev, merkleRoot, time, nonce);
        return header;
    }

    private static void Fill(BlockHeader header, uint256 prev, uint256 merkleRoot, long time, uint nonce)
    {
        header.Version = 0x20000000;
        header.HashPrevBlock = prev;
        header.HashMerkleRoot = merkleRoot;
        header.BlockTime = DateTimeOffset.FromUnixTimeSeconds(time);
        header.Bits = new Target(Bits);
        header.Nonce = nonce;
    }

    public static string Hex(BlockHeader header) => Encoders.Hex.EncodeData(header.ToBytes());
    public static string Hash(BlockHeader header) => header.GetHash().ToString();

    /// <summary>A feed's view of the chain: S0 at height 4, then these headers in order.</summary>
    public Func<long, string?> Chain(params BlockHeader[] above)
    {
        var hex = above.Prepend(S0).Select(Hex).ToArray();
        return height => height >= 4 && height - 4 < hex.Length ? hex[height - 4] : null;
    }

    /// <summary>S0 ← X1 ← X2 ← X3: the chain everyone else has.</summary>
    public Func<long, string?> ChainX => Chain(X1, X2, X3);
    /// <summary>S0 ← B1 ← B2 ← B3: a second chain from the same S0.</summary>
    public Func<long, string?> ChainB => Chain(B1, B2, B3);
    /// <summary>S0 ← B1 ← B2 ← B3 ← B4: chain B one block on, longer than X.</summary>
    public Func<long, string?> ChainB4 => Chain(B1, B2, B3, B4);
    /// <summary>S0 ← X1 ← X2 ← C3 ← C4: X3 orphaned, one block longer.</summary>
    public Func<long, string?> ChainC => Chain(X1, X2, C3, C4);

    public static HeaderCheckpoint CheckpointAt(long height, BlockHeader header) =>
        new(height, Hash(header), Bits, header.BlockTime.ToUnixTimeSeconds());

    public HeaderCheckpoint CheckpointS0 => CheckpointAt(4, S0);
    public HeaderCheckpoint CheckpointX2 => CheckpointAt(6, X2);

    /// <summary>A shipped anchor table spaced <paramref name="interval"/> (2 or 4) that knows S0 at 4
    /// and, spaced 2, X2 at 6 — cut off at <paramref name="maxHeight"/>. Heights below 4 are zeros, never reached.</summary>
    public HeaderAnchors Anchors(long maxHeight, int interval = 2)
    {
        var bytes = new byte[(8 / interval) * 32];
        Convert.FromHexString(Hash(S0)).CopyTo(bytes, 4 / interval * 32);
        if (interval == 2) Convert.FromHexString(Hash(X2)).CopyTo(bytes, 3 * 32);
        return HeaderAnchors.FromBytes(bytes, interval).UpTo(maxHeight);
    }
}
