using BlazecoinWallet.Lite.Data;
using NBitcoin;
using NBitcoin.DataEncoders;

namespace BlazecoinWallet.Lite.Tests;

/// <summary>
/// One old key with MANY coins, in a block MINED at the chain's minimum difficulty, so the wallet's
/// real verifier proves each coin with no test seam (the old-key sweep of bug-bounty report
/// 2026-12-23 needs hundreds of coins that actually verify). The same secret is paid twice: 700
/// coins to the address of its compressed key and 700 to the address of its UNCOMPRESSED key, the
/// kind a 2014 paper wallet may hold, whose inputs are larger.
/// <para>The transaction and header are built deterministically; only the nonce was found by work
/// (about a million scrypt hashes) and is pinned here. Changing the transaction needs a new nonce:
/// the fixture finds one itself and <see cref="NonceIsPinned"/> turns false, so the test that
/// checks it fails and prints the nonce to pin.</para>
/// </summary>
internal static class ManyCoinBlockFixture
{
    public const int CoinsPerKey = 700;
    public const long BlockHeight = 4_300_000;
    public const uint Bits = 0x1e0fffff;                  // powLimit: the easiest target the chain allows

    /// <summary>The nonce that makes this block's scrypt hash meet <see cref="Bits"/>.</summary>
    public const uint PinnedNonce = 1_107_296_250;

    private static readonly Network Net = BlazecoinNetwork.Instance;
    private static readonly byte[] OldSecret = Encoders.Hex.DecodeData(new string('3', 64));

    /// <summary>A fresh copy of the old key (the wallet disposes the one it parses).</summary>
    public static Key OldKey(bool compressed) => new(OldSecret, fCompressedIn: compressed);
    public static string AddressOf(bool compressed) => OldKey(compressed).GetAddress(ScriptPubKeyType.Legacy, Net).ToString();
    public static string WifOf(bool compressed) => OldKey(compressed).GetWif(Net).ToString();

    /// <summary>Coin <paramref name="i"/> of either key is worth 0.01 BLZ + i satoshis: every coin a different value,
    /// so "largest first" has one answer.</summary>
    public static long ValueOf(int i) => 1_000_000L + i;

    /// <summary>The value of coins <paramref name="from"/> … <paramref name="from"/> + <paramref name="count"/> − 1.</summary>
    public static long Sum(int from, int count) => Enumerable.Range(from, count).Sum(ValueOf);

    /// <summary>Where coin <paramref name="i"/> of the key sits in the block's transaction: the compressed key's
    /// coins first, then the uncompressed key's.</summary>
    public static int VoutOf(bool compressed, int i) => compressed ? i : CoinsPerKey + i;

    private static readonly Lazy<(Block Block, Transaction Tx, bool Pinned)> Built = new(Build);

    public static Block Block => Built.Value.Block;
    public static Transaction Tx => Built.Value.Tx;
    public static string TxId => Tx.GetHash().ToString();
    /// <summary>False when the pinned nonce no longer fits the block and one had to be found by work.</summary>
    public static bool NonceIsPinned => Built.Value.Pinned;

    private static (Block, Transaction, bool) Build()
    {
        var tx = Transaction.Create(Net);
        tx.Inputs.Add(new TxIn(new OutPoint(new uint256(23UL), 0)));
        foreach (var compressed in new[] { true, false })
        {
            var script = new Script(LiteTxVerifier.ScriptForAddress(AddressOf(compressed))!);
            for (var i = 0; i < CoinsPerKey; i++) tx.Outputs.Add(new TxOut(Money.Satoshis(ValueOf(i)), script));
        }

        var block = Net.Consensus.ConsensusFactory.CreateBlock();
        block.Transactions.Add(tx);
        block.UpdateMerkleRoot();
        block.Header.Bits = new Target(Bits);
        block.Header.BlockTime = DateTimeOffset.FromUnixTimeSeconds(1_798_000_000);
        block.Header.Nonce = PinnedNonce;
        if (BlazecoinPoW.MeetsTarget(block.Header)) return (block, tx, true);

        block.Header.Nonce = Grind(block.Header);
        return (block, tx, false);
    }

    private static uint Grind(BlockHeader blockHeader)
    {
        var template = blockHeader.ToBytes();
        var target = BlazecoinDifficulty.CompactToTarget(Bits);
        long found = -1;
        Parallel.For(0L, uint.MaxValue, (nonce, loop) =>
        {
            var header = (byte[])template.Clone();
            BitConverter.TryWriteBytes(header.AsSpan(76, 4), (uint)nonce);
            var scrypt = Org.BouncyCastle.Crypto.Generators.SCrypt.Generate(header, header, N: 1024, r: 1, p: 1, dkLen: 32);
            if (new System.Numerics.BigInteger(scrypt, isUnsigned: true, isBigEndian: false) <= target)
            {
                Interlocked.CompareExchange(ref found, nonce, -1);
                loop.Stop();
            }
        });
        return (uint)found;
    }

    /// <summary>
    /// A gateway as the wallet sees one: it LISTS coins (whatever the test puts in <see cref="Utxos"/>)
    /// and serves the block's transaction and its merkle proof, so the wallet wires and uses the real
    /// verifier. <see cref="List"/> lists the first coins of a key as this block holds them.
    /// </summary>
    public sealed class GatewayReader : IChainReader
    {
        public readonly Dictionary<string, List<LiteChainUtxo>> Utxos = new(StringComparer.Ordinal);
        public int RawCalls, ProofCalls;
        public bool SupportsHistory => true;
        public bool SupportsChainVerification => true;

        public void List(bool compressed, int coins) =>
            Utxos[AddressOf(compressed)] = Enumerable.Range(0, coins)
                .Select(i => new LiteChainUtxo(TxId, VoutOf(compressed, i), ValueOf(i), 25, BlockHeight, false)).ToList();

        public Task<LiteAddressSummary?> GetAddressAsync(string a, CancellationToken ct = default) => Task.FromResult<LiteAddressSummary?>(null);
        public Task<IReadOnlyList<LiteChainUtxo>> GetUtxosAsync(string a, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LiteChainUtxo>>(Utxos.TryGetValue(a, out var l) ? l.ToList() : []);
        public Task<IReadOnlyList<LiteHistoryEntry>> GetHistoryAsync(string a, int p = 1, int ps = 25, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LiteHistoryEntry>>([]);
        public Task<string?> GetRawTransactionHexAsync(string txId, CancellationToken ct = default)
        {
            Interlocked.Increment(ref RawCalls);
            return Task.FromResult(string.Equals(txId, TxId, StringComparison.OrdinalIgnoreCase) ? Tx.ToHex() : null);
        }
        public Task<string?> GetTxOutProofAsync(string txId, CancellationToken ct = default)
        {
            Interlocked.Increment(ref ProofCalls);
            return Task.FromResult(string.Equals(txId, TxId, StringComparison.OrdinalIgnoreCase)
                ? Encoders.Hex.EncodeData(new MerkleBlock(Block, [Tx.GetHash()]).ToBytes()) : null);
        }
    }
}
