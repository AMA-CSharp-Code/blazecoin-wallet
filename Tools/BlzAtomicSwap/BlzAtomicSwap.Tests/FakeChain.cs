using NBitcoin;
using NBitcoin.DataEncoders;

namespace Blazecoin.AtomicSwap.Tests;

/// <summary>What the fake node does with the next broadcast.</summary>
public enum Fault
{
    None,
    /// <summary>The transaction is taken, but the caller gets no answer (a timeout after the node accepted it).</summary>
    LandsButNoAnswer,
    /// <summary>The transaction never arrives and the caller gets no answer.</summary>
    LostAndNoAnswer,
    /// <summary>The node refuses it.</summary>
    Refuse,
}

/// <summary>
/// An in-memory chain that enforces what matters to a swap: an output is spent once, scripts are
/// run by NBitcoin's interpreter (P2SH, strict DER, low S, CHECKLOCKTIMEVERIFY), and a
/// transaction with a lock time is refused until the chain's clock is past it. The clock moves
/// with the blocks: each one adds the chain's spacing, unless a test says otherwise (a chain
/// that slows down or stops). It is both the chain client and the funding wallet of one coin.
/// </summary>
public sealed class FakeChain(int spacingSeconds = 30, long? startTime = null) : IChainClient, IFundingWallet
{
    private const ScriptVerify Rules = ScriptVerify.P2SH | ScriptVerify.DerSig | ScriptVerify.StrictEnc | ScriptVerify.LowS
        | ScriptVerify.NullFail | ScriptVerify.CheckLockTimeVerify | ScriptVerify.MinimalData | ScriptVerify.SigPushOnly;

    private static readonly Script AnyoneCanSpend = new(OpcodeType.OP_TRUE);

    private readonly Dictionary<OutPoint, (TxOut Out, long Height)> _unspent = [];
    private readonly Dictionary<OutPoint, Transaction> _spentBy = [];
    private readonly Dictionary<OutPoint, (TxOut Out, long Height)> _spentCoins = [];
    private readonly Dictionary<uint256, long> _txHeight = [];   // 0 = mempool
    private int _coinCounter;

    public long Height { get; private set; } = 1000;
    /// <summary>The chain's median time past: the clock lock times are held to. It starts at this machine's present.</summary>
    public long MedianTime { get; private set; } = startTime ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    /// <summary>Seconds the clock moves per block. A test changes it to make the chain run slow (large) or fast (small).</summary>
    public int SecondsPerBlock { get; set; } = spacingSeconds;
    /// <summary>Moves the clock with no block: the node's view going stale, or a test placing the chain in time.</summary>
    public void SetMedianTime(long unixSeconds) => MedianTime = unixSeconds;
    public Queue<Fault> Faults { get; } = new();
    /// <summary>When set, every broadcast is refused (a node that will not take our transaction).</summary>
    public bool RefuseAll { get; set; }
    /// <summary>What the node says about CHECKLOCKTIMEVERIFY being a block rule. False = a chain before its timelock fork.</summary>
    public bool TimelocksAreConsensus { get; set; } = true;
    /// <summary>Transactions the network took, in order (the wallet's source coins are not transactions).</summary>
    public List<Transaction> Accepted { get; } = [];
    public int BroadcastCalls { get; private set; }
    /// <summary>Unconfirmed transactions that gave way to one paying a higher fee.</summary>
    public List<Transaction> Replaced { get; } = [];
    /// <summary>
    /// Puts a transaction on the chain as a miner would, with no relay rules asked: for a copy of
    /// somebody's transaction with its signature re-encoded (same effect, different id).
    /// </summary>
    public void MineDirectly(Transaction tx)
    {
        foreach (var input in tx.Inputs)
        {
            if (_spentBy.TryGetValue(input.PrevOut, out var waiting))
            {
                foreach (var old in waiting.Inputs) { _unspent[old.PrevOut] = _spentCoins[old.PrevOut]; _spentBy.Remove(old.PrevOut); _spentCoins.Remove(old.PrevOut); }
                for (var n = 0; n < waiting.Outputs.Count; n++) _unspent.Remove(new OutPoint(waiting.GetHash(), n));
                _txHeight.Remove(waiting.GetHash());
                Accepted.Remove(waiting);
            }
            _spentCoins[input.PrevOut] = _unspent[input.PrevOut];
            _unspent.Remove(input.PrevOut);
            _spentBy[input.PrevOut] = tx;
        }
        for (var n = 0; n < tx.Outputs.Count; n++) _unspent[new OutPoint(tx.GetHash(), n)] = (tx.Outputs[n], 0);
        _txHeight[tx.GetHash()] = 0;
        Accepted.Add(tx);
        Mine();
    }

    public void Mine(int blocks = 1)
    {
        Height++;
        foreach (var id in _txHeight.Where(t => t.Value == 0).Select(t => t.Key).ToList()) _txHeight[id] = Height;
        foreach (var op in _unspent.Where(u => u.Value.Height == 0).Select(u => u.Key).ToList())
            _unspent[op] = (_unspent[op].Out, Height);
        Height += blocks - 1;
        MedianTime += (long)blocks * SecondsPerBlock;
    }

    /// <summary>Satoshis sitting unspent at a script.</summary>
    public long BalanceOf(string scriptHex) =>
        _unspent.Values.Where(u => Encoders.Hex.EncodeData(u.Out.ScriptPubKey.ToBytes()) == scriptHex).Sum(u => u.Out.Value.Satoshi);

    // ---- IChainClient ----

    public Task<bool> EnforcesTimelocksAsync(CancellationToken ct = default) => Task.FromResult(TimelocksAreConsensus);

    public Task<ChainTip> GetTipAsync(CancellationToken ct = default) => Task.FromResult(new ChainTip(Height, MedianTime));

    public Task<LegView> ObserveAsync(string txId, int vout, long scanFromHeight, CancellationToken ct = default)
    {
        var op = new OutPoint(uint256.Parse(txId), vout);
        if (_unspent.TryGetValue(op, out var coin))
            return Task.FromResult(new LegView(Height, OutputStatus.Unspent, Depth(coin.Height), coin.Out.Value.Satoshi,
                Encoders.Hex.EncodeData(coin.Out.ScriptPubKey.ToBytes()), MedianTime: MedianTime));
        if (_spentBy.TryGetValue(op, out var spender))
            return Task.FromResult(new LegView(Height, OutputStatus.Spent,
                Spend: new SpendView(spender.GetHash().ToString(), spender.ToHex(), Depth(_txHeight[spender.GetHash()])), MedianTime: MedianTime));
        return Task.FromResult(new LegView(Height, OutputStatus.NotSeen, MedianTime: MedianTime));
    }

    public Task<BroadcastResult> BroadcastAsync(string rawTxHex, CancellationToken ct = default)
    {
        BroadcastCalls++;
        var fault = Faults.Count > 0 ? Faults.Dequeue() : Fault.None;
        if (fault == Fault.LostAndNoAnswer) return Task.FromResult(new BroadcastResult(BroadcastStatus.Unknown, "timeout"));
        if (fault == Fault.Refuse || RefuseAll) return Task.FromResult(new BroadcastResult(BroadcastStatus.Rejected, "refused by the test"));

        var result = Take(Transaction.Parse(rawTxHex, Network.Main));
        return Task.FromResult(fault == Fault.LandsButNoAnswer ? new BroadcastResult(BroadcastStatus.Unknown, "timeout") : result);
    }

    private BroadcastResult Take(Transaction tx)
    {
        if (_txHeight.ContainsKey(tx.GetHash())) return new(BroadcastStatus.AlreadyKnown);

        // A transaction is final when its lock time is BELOW the clock it is held to: the height of
        // the next block for a height, the median time past for a clock time.
        if (tx.LockTime.Value != 0 && tx.Inputs.Any(i => i.Sequence != Sequence.Final)
            && (tx.LockTime.Value >= HtlcContract.LockTimeThreshold ? tx.LockTime.Value >= MedianTime : tx.LockTime.Value > Height))
            return new(BroadcastStatus.Rejected, "non-final");

        // Replacement (BIP125): an unconfirmed spend that signalled it gives way to one paying a higher fee.
        foreach (var input in tx.Inputs)
        {
            if (!_spentBy.TryGetValue(input.PrevOut, out var waiting) || _txHeight[waiting.GetHash()] != 0) continue;
            if (waiting.Inputs.All(i => i.Sequence >= 0xFFFFFFFE)) return new(BroadcastStatus.Rejected, "txn-mempool-conflict");
            var paidBefore = waiting.Inputs.Sum(i => _spentCoins[i.PrevOut].Out.Value.Satoshi) - waiting.Outputs.Sum(o => o.Value.Satoshi);
            var paysNow = tx.Inputs.Sum(i => (_spentCoins.TryGetValue(i.PrevOut, out var c) ? c : _unspent[i.PrevOut]).Out.Value.Satoshi) - tx.Outputs.Sum(o => o.Value.Satoshi);
            if (paysNow <= paidBefore) return new(BroadcastStatus.Rejected, "insufficient fee, rejecting replacement");
            foreach (var old in waiting.Inputs) { _unspent[old.PrevOut] = _spentCoins[old.PrevOut]; _spentBy.Remove(old.PrevOut); _spentCoins.Remove(old.PrevOut); }
            for (var n = 0; n < waiting.Outputs.Count; n++) _unspent.Remove(new OutPoint(waiting.GetHash(), n));
            _txHeight.Remove(waiting.GetHash());
            Accepted.Remove(waiting);
            Replaced.Add(waiting);
        }
        long inSum = 0;
        for (var i = 0; i < tx.Inputs.Count; i++)
        {
            if (!_unspent.TryGetValue(tx.Inputs[i].PrevOut, out var coin))
                return new(BroadcastStatus.Rejected, "bad-txns-inputs-missingorspent");
            inSum += coin.Out.Value.Satoshi;
            if (coin.Out.ScriptPubKey == AnyoneCanSpend) continue;
            if (!tx.Inputs.AsIndexedInputs().ElementAt(i).VerifyScript(coin.Out, Rules, out var error))
                return new(BroadcastStatus.Rejected, "script: " + error);
        }
        if (tx.Outputs.Sum(o => o.Value.Satoshi) > inSum) return new(BroadcastStatus.Rejected, "bad-txns-in-belowout");

        foreach (var input in tx.Inputs)
        {
            _spentCoins[input.PrevOut] = _unspent[input.PrevOut];
            _unspent.Remove(input.PrevOut);
            _spentBy[input.PrevOut] = tx;
        }
        for (var n = 0; n < tx.Outputs.Count; n++) _unspent[new OutPoint(tx.GetHash(), n)] = (tx.Outputs[n], 0);
        _txHeight[tx.GetHash()] = 0;
        Accepted.Add(tx);
        return new(BroadcastStatus.Accepted);
    }

    private int Depth(long height) => height == 0 ? 0 : (int)(Height - height + 1);

    // ---- IFundingWallet ----

    public int FundingsPrepared { get; private set; }

    public Task<string> PrepareFundingAsync(string contractHex, long amountSat, CancellationToken ct = default)
    {
        FundingsPrepared++;
        // A coin of the wallet's, a little larger than the amount so there is change.
        var source = new OutPoint(new uint256((ulong)++_coinCounter), 0);
        _unspent[source] = (new TxOut(Money.Satoshis(amountSat + 5_000), AnyoneCanSpend), Height);

        var tx = Network.Main.CreateTransaction();
        tx.Inputs.Add(new TxIn(source));
        tx.Outputs.Add(new TxOut(Money.Satoshis(4_000), new Key().PubKey.Hash.ScriptPubKey));   // change first: the contract is not always output 0
        tx.Outputs.Add(new TxOut(Money.Satoshis(amountSat), HtlcContract.FundingScript(new Script(Encoders.Hex.DecodeData(contractHex)))));
        return Task.FromResult(tx.ToHex());
    }

    /// <summary>Funding transactions whose coins were given back to the wallet.</summary>
    public List<string> FundingsReleased { get; } = [];
    /// <summary>When true the wallet cannot be reached for a release.</summary>
    public bool ReleaseFails { get; set; }
    public Task<bool> ReleaseFundingAsync(string rawTxHex, CancellationToken ct = default)
    {
        if (ReleaseFails) return Task.FromResult(false);
        FundingsReleased.Add(rawTxHex);
        return Task.FromResult(true);
    }

    public Task<string> NewPayoutScriptAsync(CancellationToken ct = default) =>
        Task.FromResult(Encoders.Hex.EncodeData(new Key().PubKey.Hash.ScriptPubKey.ToBytes()));
}
