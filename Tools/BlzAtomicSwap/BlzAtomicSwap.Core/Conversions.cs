using NBitcoin;
using NBitcoin.DataEncoders;

namespace Blazecoin.AtomicSwap;

/// <summary>Coins and satoshis: the one place the 100,000,000 lives.</summary>
public static class Coins
{
    public const long SatoshisPerCoin = 100_000_000;

    public static long ToSatoshis(decimal coins) => (long)decimal.Round(coins * SatoshisPerCoin);

    /// <summary>
    /// An amount a person typed ("100", "0.05") as satoshis. Refuses what would be rounded or
    /// misread: more than eight decimal places, a sign, an exponent, a thousands separator.
    /// </summary>
    public static long Parse(string coins)
    {
        const System.Globalization.NumberStyles Plain = System.Globalization.NumberStyles.AllowDecimalPoint;
        if (!decimal.TryParse(coins, Plain, System.Globalization.CultureInfo.InvariantCulture, out var value) || value <= 0)
            throw new FormatException($"'{coins}' is not an amount (use digits and a decimal point, like 0.05).");
        var satoshis = value * SatoshisPerCoin;
        if (satoshis != decimal.Truncate(satoshis)) throw new FormatException($"'{coins}' has more than eight decimal places.");
        return (long)satoshis;
    }
    public static decimal FromSatoshis(long satoshis) => (decimal)satoshis / SatoshisPerCoin;
}

/// <summary>
/// The one place that says how a raw transaction is read. Every chain here shares Bitcoin's
/// transaction format, and nothing address-shaped is ever taken from this network.
/// </summary>
public static class SwapFormat
{
    public static Network Network => Network.Main;
    public static Transaction ParseTransaction(string rawHex) => Transaction.Parse(rawHex, Network);
    /// <summary>The transaction, or null when it is not in a form this tool can read.</summary>
    public static Transaction? TryParseTransaction(string rawHex)
    {
        try { return ParseTransaction(rawHex); }
        catch (Exception e) when (e is FormatException or EndOfStreamException or ArgumentException) { return null; }
    }
}

internal static class Hex
{
    public static byte[] Decode(string hex) => Encoders.Hex.DecodeData(hex);
    public static string Encode(byte[] bytes) => Encoders.Hex.EncodeData(bytes);
    public static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A journal leg's hex fields as the objects the contract builder works with.</summary>
public static class SwapLegExtensions
{
    public static Script ContractScript(this SwapLeg leg) => new(Hex.Decode(leg.ContractHex!));
    public static Script PayoutScript(this SwapLeg leg) => new(Hex.Decode(leg.PayoutScriptHex!));
    public static OutPoint Outpoint(this SwapLeg leg) => new(uint256.Parse(leg.FundingTxId!), leg.FundingVout);
    /// <summary>The contract's terms, or null when the script is not the swap contract.</summary>
    public static HtlcTerms? Terms(this SwapLeg leg) => HtlcContract.TryParse(leg.ContractScript());
}

/// <summary>The three things every caller of the journal does the same way.</summary>
internal static class SwapJournalExtensions
{
    /// <summary>Takes the swap for this process or throws <see cref="SwapBusyException"/>.</summary>
    public static IDisposable Own(this ISwapJournal journal, string swapId) =>
        journal.TryOwn(swapId) ?? throw new SwapBusyException(swapId);

    public static SwapEntry LoadExisting(this ISwapJournal journal, string swapId) =>
        journal.Load(swapId) ?? throw new KeyNotFoundException($"No swap {swapId} in the journal.");

    public static SwapEntry LoadOpen(this ISwapJournal journal, string swapId)
    {
        var entry = journal.LoadExisting(swapId);
        return entry.Record.IsOpen ? entry : throw new InvalidOperationException($"Swap {swapId} is finished.");
    }

    public static ChainAccess Require(this IReadOnlyDictionary<string, ChainAccess> chains, string name) =>
        chains.TryGetValue(name, out var chain) ? chain : throw new ArgumentException($"No chain named {name} is configured.");
}

/// <summary>Another process is acting on this swap.</summary>
public sealed class SwapBusyException(string id) : Exception($"Swap {id} is owned by another process.");
