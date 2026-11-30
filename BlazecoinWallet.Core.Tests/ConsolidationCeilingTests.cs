using BlazecoinWallet.Core.Services.Consolidation;

namespace BlazecoinWallet.Core.Tests;

/// <summary>
/// <see cref="ConsolidationPlanner.CeilingFromBlz"/> (bug-bounty report 2026-11-30): the Consolidate
/// card's "only coins smaller than" box takes any number, and one above about 92 billion BLZ made
/// the conversion to satoshis overflow. The exception was thrown outside any handler and took the
/// page down. A ceiling above every possible coin now means "no ceiling".
/// </summary>
public class ConsolidationCeilingTests
{
    [Theory]
    [InlineData("1", 100_000_000L)]
    [InlineData("0.00000001", 1L)]
    [InlineData("0.000000005", 1L)]                       // rounds away from zero, as before
    [InlineData("92233720368", 9_223_372_036_800_000_000L)]   // the largest that still fits
    [InlineData("0", 0L)]
    [InlineData("-5", 0L)]
    public void An_ordinary_ceiling_converts_to_satoshis(string blz, long satoshis) =>
        Assert.Equal(satoshis, ConsolidationPlanner.CeilingFromBlz(decimal.Parse(blz, System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData("99999999999")]                           // the reported value: threw OverflowException
    [InlineData("92233720368.5")]
    [InlineData("79228162514264337593543950335")]         // decimal.MaxValue: the multiplication itself overflowed
    public void A_ceiling_above_every_possible_coin_is_no_ceiling(string blz) =>
        Assert.Null(ConsolidationPlanner.CeilingFromBlz(decimal.Parse(blz, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void An_empty_box_is_no_ceiling() => Assert.Null(ConsolidationPlanner.CeilingFromBlz(null));
}
