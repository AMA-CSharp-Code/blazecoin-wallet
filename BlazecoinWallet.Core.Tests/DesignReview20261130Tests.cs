using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Core.Services.Send;

namespace BlazecoinWallet.Core.Tests;

/// <summary>
/// The pieces the 2026-11-30 design review moved out of where they could not be tested or were kept twice: the
/// Send Max second look (it was code inside the Send page) and the fee rules (they were on the sweep planner, and
/// the consolidation planner reached into it).
/// </summary>
public class DesignReview20261130Tests
{
    [Fact]
    public void A_send_max_whose_balance_is_unchanged_goes_out_as_reviewed()
    {
        var r = SendMaxRecheck.Of(reviewed: 12.5m, spendableNow: 12.5m);

        Assert.Equal(SendMaxRecheckOutcome.Unchanged, r.Outcome);
        Assert.Equal(12.5m, r.Amount);
    }

    [Theory]
    [InlineData("12.5", "17.5")]            // a payment arrived, a reward matured: the reported case
    [InlineData("12.5", "9")]               // another send went out meanwhile
    public void A_send_max_whose_balance_changed_is_not_sent_and_carries_the_new_amount(string reviewed, string now)
    {
        var r = SendMaxRecheck.Of(decimal.Parse(reviewed, System.Globalization.CultureInfo.InvariantCulture), decimal.Parse(now, System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(SendMaxRecheckOutcome.Changed, r.Outcome);
        Assert.Equal(decimal.Parse(now, System.Globalization.CultureInfo.InvariantCulture), r.Amount);
        var words = SendMaxRecheck.ChangedMessage("12.5 BLZ", "17.5 BLZ");
        Assert.Contains("it was 12.5 BLZ and is now 17.5 BLZ", words);
        Assert.Contains("Nothing was sent", words);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-0.00000001")]
    public void A_send_max_with_nothing_left_says_so(string now)
    {
        var r = SendMaxRecheck.Of(12.5m, decimal.Parse(now, System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(SendMaxRecheckOutcome.NothingToSend, r.Outcome);
        Assert.Equal(0m, r.Amount);
    }

    [Fact]
    public void The_fee_rules_are_one_set_and_both_planners_use_them()
    {
        Assert.Equal(19_200, FeePolicy.FeeFor(192, FeePolicy.DefaultFeeRateSatPerKb));
        Assert.Equal(1, FeePolicy.FeeFor(1, 1));                                    // rounded up to the satoshi
        Assert.Throws<OverflowException>(() => FeePolicy.FeeFor(192, 9_000_000_000_000_000_000L));
        Assert.Null(FeePolicy.RateProblem(FeePolicy.MaxFeeRateSatPerKb));
        Assert.NotNull(FeePolicy.RateProblem(FeePolicy.MaxFeeRateSatPerKb + 1));
        Assert.NotNull(FeePolicy.RateProblem(-1));
        Assert.Equal(FeePolicy.MaxFeeRateSatPerKb, FeePolicy.Clamp(long.MaxValue));
        Assert.Equal(0, FeePolicy.Clamp(-5));
        Assert.True(FeePolicy.IsSane(1_000_000, 19_200));
        Assert.False(FeePolicy.IsSane(1_000_000, -1));                              // a negative fee would pay out more than came in

        // the planners' own names still answer, and answer the same
        Assert.Equal(FeePolicy.MaxFeeRateSatPerKb, Services.Quantum.QuantumSweepPlanner.MaxFeeRateSatPerKb);
        Assert.Equal(FeePolicy.FeeFor(192, 100_000), Services.Quantum.QuantumSweepPlanner.FeeFor(192, 100_000));
        Assert.Equal(FeePolicy.DefaultFeeRateSatPerKb, Services.Consolidation.ConsolidationPlanner.DefaultFeeRateSatPerKb);
    }
}
