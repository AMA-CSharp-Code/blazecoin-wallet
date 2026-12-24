namespace BlazecoinWallet.Lite;

/// <summary>
/// Amounts as the wallet checks and adds them (review of 2026-12-23). The rows a gateway lists
/// carry any number it likes, and totals of them were added as plain 64-bit sums: two unconfirmed
/// rows of 9,223,372,036,854,775,807 satoshis threw inside the payment watcher and ended it for
/// the session, and the same rows on the balance card wrapped round to a negative figure.
/// <para>Two rules, each written here once. A single amount is one a coin can have: from nothing
/// to all the money there is (<see cref="IsAmount"/>) — a row outside that is refused where it is
/// parsed. A total never leaves that range either (<see cref="Add"/>): it stops at the most there
/// is instead of overflowing, since a total above it is a gateway's invention whatever its
/// figure, and no sum of rows can throw or change sign.</para>
/// </summary>
internal static class Satoshis
{
    /// <summary>All the money there is (<see cref="BlazecoinChain.MaxMoney"/>).</summary>
    public const long Most = BlazecoinChain.MaxMoney;

    /// <summary>True for an amount one coin, or one balance, can be.</summary>
    public static bool IsAmount(long satoshis) => satoshis is >= 0 and <= Most;

    /// <summary>a + b, held between −<see cref="Most"/> and +<see cref="Most"/> (history nets
    /// what was spent against what was received, so a total can be negative).</summary>
    public static long Add(long a, long b) => (long)Int128.Clamp((Int128)a + b, -Most, Most);

    /// <summary>a + b for figures that are not held to the money there is — what an address has
    /// received over the years can be many times that — stopping at the largest number instead of
    /// wrapping round.</summary>
    public static long AddUncapped(long a, long b) => (long)Int128.Clamp((Int128)a + b, long.MinValue, long.MaxValue);

    /// <summary>The total of the amounts, held the same way at every step.</summary>
    public static long Sum(IEnumerable<long> amounts)
    {
        long total = 0;
        foreach (var amount in amounts) total = Add(total, amount);
        return total;
    }
}
