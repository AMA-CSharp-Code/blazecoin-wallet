using NBitcoin;

namespace Blazecoin.AtomicSwap;

public enum BroadcastStatus
{
    Accepted,
    /// <summary>The network already has it (mempool or a block): the step had happened.</summary>
    AlreadyKnown,
    Rejected,
    /// <summary>No answer (timeout, connection lost). The transaction may or may not be out: read the chain, never assume.</summary>
    Unknown,
}

public sealed record BroadcastResult(BroadcastStatus Status, string? Detail = null);

/// <summary>The chain client: one per coin. It reads and it broadcasts; it holds no swap state and no keys.</summary>
public interface IChainClient
{
    /// <summary>
    /// What the chain shows about an output: unspent (with depth; 0 = mempool), spent (with the
    /// spending transaction), or not seen. <paramref name="scanFromHeight"/> is the earliest block
    /// a spend can be in.
    /// </summary>
    Task<LegView> ObserveAsync(string txId, int vout, long scanFromHeight, CancellationToken ct = default);

    /// <summary>The chain's height and its median time past.</summary>
    Task<ChainTip> GetTipAsync(CancellationToken ct = default);

    /// <summary>
    /// Whether this chain refuses, as a block rule, a refund made before its lock time
    /// (CHECKLOCKTIMEVERIFY in consensus). Where it is only mempool policy, a miner can put an
    /// early refund in a block and take both coins, so no swap is started on such a chain.
    /// </summary>
    Task<bool> EnforcesTimelocksAsync(CancellationToken ct = default);

    /// <summary>Never throws for a network failure: that is <see cref="BroadcastStatus.Unknown"/>.</summary>
    Task<BroadcastResult> BroadcastAsync(string rawTxHex, CancellationToken ct = default);
}

/// <summary>The wallet that pays into a contract and receives what a claim or refund pays out.</summary>
public interface IFundingWallet
{
    /// <summary>
    /// Builds and signs a transaction paying <paramref name="amountSat"/> to the contract, and
    /// locks the coins it spends so nothing else can take them. It is NOT broadcast: the caller
    /// writes it to the journal first.
    /// </summary>
    Task<string> PrepareFundingAsync(string contractHex, long amountSat, CancellationToken ct = default);

    /// <summary>
    /// Gives back the coins <see cref="PrepareFundingAsync"/> locked for a funding transaction that
    /// will never be sent. Never throws: if the wallet cannot be reached the coins stay locked
    /// until its node restarts, and false is returned.
    /// </summary>
    Task<bool> ReleaseFundingAsync(string rawTxHex, CancellationToken ct = default);

    /// <summary>A fresh script of this wallet (hex) for a claim or refund to pay.</summary>
    Task<string> NewPayoutScriptAsync(CancellationToken ct = default);
}

/// <summary>One chain as the engine uses it.</summary>
public sealed record ChainAccess(ChainProfile Profile, IChainClient Client, IFundingWallet Wallet);

public enum SwapKey { Claim, Refund }

/// <summary>The signer. The engine hands it a swap's secrets and a hash; nothing else in the tool touches a private key.</summary>
public interface ISwapSigner
{
    /// <summary>New keys for one swap and, for the side that starts it, a new 32-byte secret.</summary>
    SwapSecrets CreateSecrets(bool withSecret);
    PubKey PublicKey(SwapSecrets secrets, SwapKey key);
    /// <summary>A DER signature, low-S, without the hash-type byte.</summary>
    byte[] Sign(SwapSecrets secrets, SwapKey key, uint256 hash);
}

/// <summary>Starting swaps and taking in the other side's messages, as a caller (a command line, a wallet page) sees it.</summary>
public interface ISwapNegotiator
{
    Task<SwapProposal> ProposeAsync(string giveChain, long giveSat, string getChain, long getSat, CancellationToken ct = default);
    Task<SwapAcceptance> AcceptAsync(SwapProposal proposal, CancellationToken ct = default);
    void Deliver(SwapAcceptance acceptance);
    void Deliver(ContractNotice notice);
    /// <summary>Where our contract is, to send to the other side; null until it is funded.</summary>
    ContractNotice? OurContractNotice(string swapId);
}

/// <summary>Carrying swaps out, as a caller sees it.</summary>
public interface ISwapEngine
{
    /// <summary>One step of one swap.</summary>
    Task<StepReport> StepAsync(string swapId, CancellationToken ct = default);
    /// <summary>Steps a swap until there is nothing more to do right now.</summary>
    Task<StepReport> AdvanceAsync(string swapId, CancellationToken ct = default);
    /// <summary>Lets the tool act again on a swap it had parked.</summary>
    void Resume(string swapId);
    /// <summary>
    /// Gives up a swap whose funding transaction has never left this machine, and gives the coins
    /// reserved for it back to the wallet. Refused once the funding may be on the network: from
    /// there a swap ends by its claim or its refund.
    /// </summary>
    Task<StepReport> AbandonAsync(string swapId, CancellationToken ct = default);
    /// <summary>Signs the swap's waiting claim or refund again with a higher fee (satoshis); the next step sends it.</summary>
    Task<StepReport> RaiseFeeAsync(string swapId, long feeSat, CancellationToken ct = default);
}

/// <summary>The swap journal: the only part that writes to disk.</summary>
public interface ISwapJournal
{
    IReadOnlyList<string> ListIds();
    SwapEntry? Load(string id);
    /// <summary>Returns only when the entry is on disk and flushed.</summary>
    void Save(SwapEntry entry);
    /// <summary>Takes the swap for this process, or returns null when another process has it.</summary>
    IDisposable? TryOwn(string id);
}
