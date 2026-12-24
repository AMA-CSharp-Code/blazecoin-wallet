using BlazecoinWallet.Lite.Data;

namespace BlazecoinWallet.Lite;

/// <param name="Satoshis">The balance; null when it could not be read.</param>
/// <param name="Unproven">One gateway's word, not checked against the chain. False for the user's own node.</param>
/// <param name="StoppedAtLimit">An xpub still in use at the scan limit: there may be more past it.</param>
public sealed record WatchBalance(long? Satoshis, bool Unproven, bool StoppedAtLimit = false);

/// <summary>Reads the balance of a watch-only entry: one address, or an account's receive addresses
/// found from its xpub.</summary>
public interface IWatchBalances
{
    Task<WatchBalance> ReadAsync(WatchEntry entry, CancellationToken ct = default);
}

/// <summary>
/// A watched balance is what the source SAYS, and is marked so where the source is a gateway
/// (bug-bounty report 2026-12-19: the Watch page showed a gateway's figure as plain fact). A read
/// that fails is no balance at all; it used to show as 0.
/// </summary>
/// <param name="lookup">Tells a failed read from an unused address; null → the reader alone, which cannot.</param>
public sealed class WatchBalances(IChainReader reader, IAddressLookup? lookup = null) : IWatchBalances
{
    public const int GapLimit = AddressRotation.GapLimit;

    /// <summary>The most addresses of one xpub that are looked at: as many as a wallet of ours ever
    /// reveals. It was 1,000, and a gateway that called every address "used" drove each opening of
    /// the page that far.</summary>
    public const int MaxAddresses = AddressRotation.MaxRevealed;

    private bool Unproven => reader.SupportsChainVerification;

    public async Task<WatchBalance> ReadAsync(WatchEntry entry, CancellationToken ct = default)
    {
        if (entry.IsXpub) return await ReadXpubAsync(entry.Address, ct);
        var answer = await AskAsync(entry.Address, ct);
        return new(answer.Answered ? answer.Summary?.Balance ?? 0 : null, Unproven);
    }

    private async Task<WatchBalance> ReadXpubAsync(string xpub, CancellationToken ct)
    {
        long total = 0;
        var unused = 0;
        foreach (var address in WatchXpub.ExternalAddresses(xpub, MaxAddresses))
        {
            var answer = await AskAsync(address, ct);
            if (!answer.Answered) return new(null, Unproven);   // part of a total is not the total
            if (answer.Summary is { TxCount: > 0 } used) { total = Satoshis.Add(total, used.Balance); unused = 0; }
            else if (++unused == GapLimit) return new(total, Unproven);
        }
        return new(total, Unproven, StoppedAtLimit: true);
    }

    private async Task<AddressLookup> AskAsync(string address, CancellationToken ct) =>
        lookup != null
            ? await lookup.LookUpAddressAsync(address, ct)
            : new(true, await reader.GetAddressAsync(address, ct));
}
