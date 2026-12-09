namespace BlazecoinWallet.Core.Services;

/// <summary>
/// The fee rules every planner shares: what a transaction of a given size costs at a given rate, and which rates a
/// plan may be made at. They lived on the Quantum sweep planner, and the consolidation planner reached into it for
/// them (design review 2026-11-30); a third planner would have done the same. Sizes are in
/// <see cref="TransactionSizes"/>; this is the money side.
/// </summary>
public static class FeePolicy
{
    /// <summary>The default rate: 0.001 BLZ per kB.</summary>
    public const long DefaultFeeRateSatPerKb = 100_000;

    /// <summary>The highest fee rate a plan takes: 1 BLZ per kB, a thousand times the default.
    /// Nothing sensible is above it, and below it no fee can overflow.</summary>
    public const long MaxFeeRateSatPerKb = 100_000_000;

    /// <summary>Fee for a transaction of <paramref name="bytes"/> at <paramref name="satPerKb"/>, rounded UP to the satoshi.</summary>
    /// <remarks>Checked: the product used to wrap silently on a very large rate and come out negative, and a negative
    /// fee made a plan whose output was larger than its inputs (bug-bounty report 2026-11-30). A planner refuses such
    /// a rate before it gets here (<see cref="RateProblem"/>); this is the second line.</remarks>
    public static long FeeFor(int bytes, long satPerKb) => checked((bytes * satPerKb + 999) / 1000);

    /// <summary>What is wrong with a typed fee rate, or null. One rule for every planner.</summary>
    public static string? RateProblem(long feeRateSatPerKb) =>
        feeRateSatPerKb < 0 ? "The fee rate cannot be negative."
        : feeRateSatPerKb > MaxFeeRateSatPerKb ? $"The fee rate cannot be more than {MaxFeeRateSatPerKb:N0} satoshis per kB (1 BLZ per kB)."
        : null;

    /// <summary>A rate brought inside the limits, for a count that must not fail on a bad rate (the plan itself refuses it).</summary>
    public static long Clamp(long feeRateSatPerKb) => Math.Clamp(feeRateSatPerKb, 0, MaxFeeRateSatPerKb);

    /// <summary>True when a fee and the output it leaves are ones a plan may carry: never a negative fee, never an
    /// output larger than the inputs, whatever the arithmetic before it did.</summary>
    public static bool IsSane(long totalSatoshis, long feeSatoshis) => feeSatoshis >= 0 && totalSatoshis - feeSatoshis <= totalSatoshis;
}
