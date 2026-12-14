namespace Blazecoin.AtomicSwap;

/// <summary>
/// Starts swaps and takes in the other side's messages. It only ever writes what was agreed or
/// said into the journal: it moves no coins and decides nothing about them. (Carrying a swap out
/// is the <see cref="SwapEngine"/>'s job.)
/// </summary>
public sealed class SwapNegotiator(ISwapJournal journal, IReadOnlyDictionary<string, ChainAccess> chains, ISwapSigner signer) : ISwapNegotiator
{
    /// <summary>The initiator's first move: a new secret, new keys, a journal entry, and the proposal to send.</summary>
    public async Task<SwapProposal> ProposeAsync(string giveChain, long giveSat, string getChain, long getSat, CancellationToken ct = default)
    {
        var (ours, theirs) = (chains.Require(giveChain), chains.Require(getChain));
        await RequireTimelocksAsync(ours, theirs, ct);
        var secrets = signer.CreateSecrets(withSecret: true);
        var secretHash = Hex.Encode(HtlcContract.HashSecret(Hex.Decode(secrets.SecretHex!)));
        var record = new SwapRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            Role = SwapRole.Initiator,
            SecretHashHex = secretHash,
            Ours = await NewLegAsync(ours, giveSat, ct),
            Theirs = await NewLegAsync(theirs, getSat, ct),
            OurClaimKeyHashHex = KeyHash(secrets, SwapKey.Claim),
            OurRefundKeyHashHex = KeyHash(secrets, SwapKey.Refund),
            Step = SwapStep.Negotiating,
        };
        journal.Save(new SwapEntry(record, secrets));
        return new SwapProposal(record.Id, giveChain, giveSat, getChain, getSat, secretHash, record.OurClaimKeyHashHex);
    }

    /// <summary>The participant's first move: new keys, a journal entry, and the acceptance to send back.</summary>
    public async Task<SwapAcceptance> AcceptAsync(SwapProposal proposal, CancellationToken ct = default)
    {
        // What the initiator gives is what we get, and the other way round.
        var (ours, theirs) = (chains.Require(proposal.GetChain), chains.Require(proposal.GiveChain));
        await RequireTimelocksAsync(ours, theirs, ct);
        if (Hex.Decode(proposal.SecretHashHex).Length != 32 || Hex.Decode(proposal.InitiatorClaimKeyHashHex).Length != 20)
            throw new ArgumentException("The proposal's hash or key is the wrong size.");
        // Two runs of 'accept' on one proposal would each make keys and the later save would silently
        // replace the earlier, whose acceptance may already have been sent. So the swap is taken
        // first, and so is its secret hash, which closes the same gap for the one-secret-one-swap check.
        using var owned = journal.Own(proposal.SwapId);
        using var hashOwned = journal.Own("hash-" + proposal.SecretHashHex.ToLowerInvariant());
        if (journal.Load(proposal.SwapId) is not null)
            throw new InvalidOperationException($"Swap {proposal.SwapId} is already in the journal.");
        // One secret, one swap: a hash seen before would let its old secret open this contract.
        foreach (var id in journal.ListIds())
            if (Hex.Same(journal.Load(id)!.Record.SecretHashHex, proposal.SecretHashHex))
                throw new InvalidOperationException($"That secret hash was already used by swap {id}.");

        var secrets = signer.CreateSecrets(withSecret: false);
        var record = new SwapRecord
        {
            Id = proposal.SwapId,
            Role = SwapRole.Participant,
            SecretHashHex = proposal.SecretHashHex.ToLowerInvariant(),
            Ours = await NewLegAsync(ours, proposal.GetSat, ct),
            Theirs = await NewLegAsync(theirs, proposal.GiveSat, ct),
            OurClaimKeyHashHex = KeyHash(secrets, SwapKey.Claim),
            OurRefundKeyHashHex = KeyHash(secrets, SwapKey.Refund),
            TheirClaimKeyHashHex = proposal.InitiatorClaimKeyHashHex.ToLowerInvariant(),
            Step = SwapStep.Negotiating,
        };
        journal.Save(new SwapEntry(record, secrets));
        return new SwapAcceptance(record.Id, record.OurClaimKeyHashHex);
    }

    /// <summary>
    /// The initiator takes in the acceptance. The same one again changes nothing; a different one
    /// is refused, because the contract may already be locked to the first key.
    /// </summary>
    public void Deliver(SwapAcceptance acceptance)
    {
        using var owned = journal.Own(acceptance.SwapId);
        var entry = journal.LoadExisting(acceptance.SwapId);
        if (Hex.Decode(acceptance.ParticipantClaimKeyHashHex).Length != 20) throw new ArgumentException("The key hash is 20 bytes.");
        if (entry.Record.Role != SwapRole.Initiator) throw new InvalidOperationException("Only the side that proposed a swap takes in an acceptance.");
        if (entry.Record.TheirClaimKeyHashHex is { } known)
        {
            if (Hex.Same(known, acceptance.ParticipantClaimKeyHashHex)) return;   // also when the swap has since finished
            throw new InvalidOperationException("This swap was already accepted with a different key.");
        }
        RequireOpen(entry);
        journal.Save(entry with { Record = entry.Record with { TheirClaimKeyHashHex = acceptance.ParticipantClaimKeyHashHex.ToLowerInvariant() } });
    }

    /// <summary>
    /// Either side takes in where the other's contract is. It is only a pointer: the audit reads
    /// the contract from the chain before anything is done with it. The same notice again changes
    /// nothing; a different one is refused.
    /// </summary>
    public void Deliver(ContractNotice notice)
    {
        using var owned = journal.Own(notice.SwapId);
        var entry = journal.LoadExisting(notice.SwapId);
        if (notice.FundingVout < 0) throw new ArgumentException("The output number is negative.");
        var theirs = entry.Record.Theirs with
        {
            ContractHex = Hex.Encode(Hex.Decode(notice.ContractHex)),
            FundingTxId = NBitcoin.uint256.Parse(notice.FundingTxId).ToString(),
            FundingVout = notice.FundingVout,
        };
        if (entry.Record.Theirs.HasOutpoint)
        {
            if (entry.Record.Theirs == theirs) return;   // also when the swap has since finished
            throw new InvalidOperationException("This swap already has a different contract from the other side.");
        }
        RequireOpen(entry);
        journal.Save(entry with { Record = entry.Record with { Theirs = theirs } });
    }

    /// <summary>Where our contract is, to send to the other side; null until it is funded.</summary>
    public ContractNotice? OurContractNotice(string swapId)
    {
        var record = journal.Load(swapId)?.Record;
        return record is { Step: >= SwapStep.Funded } && record.Ours.HasOutpoint
            ? new ContractNotice(record.Id, record.Ours.ContractHex!, record.Ours.FundingTxId!, record.Ours.FundingVout)
            : null;
    }

    private static void RequireOpen(SwapEntry entry)
    {
        if (!entry.Record.IsOpen) throw new InvalidOperationException($"Swap {entry.Record.Id} is finished.");
    }

    /// <summary>
    /// Both chains must refuse an early refund as a block rule. Asked of the node each time a swap
    /// starts, before anything is written: a chain that has not activated the rule yet (Blazecoin
    /// mainnet before its timelock fork) gets no swap at all.
    /// </summary>
    private static async Task RequireTimelocksAsync(ChainAccess ours, ChainAccess theirs, CancellationToken ct)
    {
        foreach (var chain in new[] { ours, theirs })
            if (!await chain.Client.EnforcesTimelocksAsync(ct))
                throw new InvalidOperationException(
                    $"{chain.Profile.Name} does not enforce timelocks as a block rule on this network yet, " +
                    "so a swap contract on it could be refunded early by a miner. No swap was started.");
    }

    private static async Task<SwapLeg> NewLegAsync(ChainAccess chain, long amountSat, CancellationToken ct)
    {
        if (amountSat <= chain.Profile.SpendFeeSatoshis) throw new ArgumentException($"The {chain.Profile.Name} amount does not cover the fee.");
        return new SwapLeg
        {
            Chain = chain.Profile.Name,
            AmountSat = amountSat,
            StartHeight = (await chain.Client.GetTipAsync(ct)).Height,
            PayoutScriptHex = await chain.Wallet.NewPayoutScriptAsync(ct),
        };
    }

    private string KeyHash(SwapSecrets secrets, SwapKey key) => Hex.Encode(signer.PublicKey(secrets, key).Hash.ToBytes());
}
