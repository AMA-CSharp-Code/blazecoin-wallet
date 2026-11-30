using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Core.Services.Consolidation;
using BlazecoinWallet.Core.Services.Mining;
using BlazecoinWallet.Core.Services.Provenance;
using BlazecoinWallet.Core.Services.Quantum;

namespace BlazecoinWallet.Core.Tests;

/// <summary>
/// The fee rate a sweep or a consolidation is planned at (bug-bounty report 2026-11-30). The field
/// took any number a long can hold, the fee was bytes x rate in unchecked arithmetic, and a rate
/// of 9,000,000,000,000,000,000 wrapped it to a NEGATIVE fee: the planner then returned a "balanced"
/// plan whose one output was larger than all of its inputs. A rate above 1 BLZ per kB is now
/// refused by both planners, the multiplication is checked, and no plan pays out more than it takes in.
/// </summary>
public class FeeRateBoundTests
{
    private const string LegacyA = "BnKVYKojUkgynKnD43ZHzSfGTw3apinDMM";
    private const string LegacyB = "BTt1goArr9xPyiJmuCVqZ3DpTVMKkBT1dL";

    private static UnspentOutput U(string txid, long sats, int vout = 0) => new(txid, vout, sats, LegacyA, 10);

    [Theory]
    [InlineData(9_000_000_000_000_000_000L)]                // the reported value: fee -5,993,942,928,697,850
    [InlineData(200_000_000_000_000L)]                      // the reported second case
    [InlineData(QuantumSweepPlanner.MaxFeeRateSatPerKb + 1)]
    [InlineData(long.MaxValue)]
    public void A_sweep_is_not_planned_at_a_fee_rate_above_the_limit(long rate)
    {
        var r = QuantumSweepPlanner.Plan(new[] { U("a", 1_000_000) }, LegacyB, rate);

        Assert.Null(r.Plan);                                                        // was a plan paying out more than its input
        Assert.Contains("cannot be more than", r.Problem);
    }

    [Theory]
    [InlineData(9_000_000_000_000_000_000L)]
    [InlineData(QuantumSweepPlanner.MaxFeeRateSatPerKb + 1)]
    public void A_consolidation_is_not_planned_at_a_fee_rate_above_the_limit(long rate)
    {
        var coins = new[] { U("a", 1_000_000), U("b", 1_000_000, 1), U("c", 1_000_000, 2) };

        var r = ConsolidationPlanner.Plan(coins, LegacyB, rate);

        Assert.Null(r.Plan);
        Assert.Contains("cannot be more than", r.Problem);
        Assert.Empty(ConsolidationPlanner.Select(coins, rate).Coins);               // and counting the coins in play does not throw
    }

    [Fact]
    public void The_highest_rate_allowed_still_plans_and_never_pays_out_more_than_it_takes_in()
    {
        var r = QuantumSweepPlanner.Plan(new[] { U("a", 100_000_000) }, LegacyB, QuantumSweepPlanner.MaxFeeRateSatPerKb);

        var tx = Assert.Single(r.Plan!.Transactions);
        Assert.Equal(19_200_000, tx.FeeSatoshis);                                   // 192 bytes at 1 BLZ per kB
        Assert.True(tx.FeeSatoshis > 0 && tx.OutputSatoshis < 100_000_000);
        Assert.True(r.Plan.Balances);
    }

    [Fact]
    public void The_fee_arithmetic_throws_instead_of_wrapping()
    {
        Assert.Equal(19_200, QuantumSweepPlanner.FeeFor(192, QuantumSweepPlanner.DefaultFeeRateSatPerKb));
        Assert.Throws<OverflowException>(() => QuantumSweepPlanner.FeeFor(192, 9_000_000_000_000_000_000L));   // was -5,993,942,928,697,850
        Assert.Null(QuantumSweepPlanner.FeeRateProblem(0));
        Assert.Null(QuantumSweepPlanner.FeeRateProblem(QuantumSweepPlanner.MaxFeeRateSatPerKb));
        Assert.Equal("The fee rate cannot be negative.", QuantumSweepPlanner.FeeRateProblem(-1));
    }
}
