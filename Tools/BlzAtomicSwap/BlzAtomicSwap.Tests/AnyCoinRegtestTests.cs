namespace Blazecoin.AtomicSwap.Tests;

/// <summary>
/// Runs only when <c>SWAP_REGTEST_COIN_DAEMON</c> names another coin's daemon (and
/// <c>BLZ_SWAP_REGTEST_DAEMON</c> the Blazecoin one). <c>SWAP_REGTEST_COIN_NAME</c> is the name
/// used for it ("PEP"); it defaults to "COIN".
/// </summary>
public sealed class AnyCoinRegtestFactAttribute : FactAttribute
{
    public const string Daemon = "SWAP_REGTEST_COIN_DAEMON";
    public const string Name = "SWAP_REGTEST_COIN_NAME";

    public AnyCoinRegtestFactAttribute()
    {
        if (!RegtestDaemons.Has(RegtestDaemons.Blazecoin) || !RegtestDaemons.Has(Daemon))
            Skip = $"Set {RegtestDaemons.Blazecoin} and {Daemon} to run Blazecoin against any other coin's daemon on regtest.";
    }
}

/// <summary>
/// The swap proof against a coin the tool has never been told about. Nothing about the coin is
/// written here: its daemon is started on regtest and asked what kind of node it is
/// (<see cref="RegtestNode.StartAnyAsync"/>). A coin passes when a swap completes in both
/// directions and, on the coin's own chain, an early refund is refused and the refund after
/// the lock is made from the journal alone.
/// </summary>
public class AnyCoinRegtestTests
{
    private static string Daemon => Environment.GetEnvironmentVariable(AnyCoinRegtestFactAttribute.Daemon)!;
    private static string CoinName => Environment.GetEnvironmentVariable(AnyCoinRegtestFactAttribute.Name) is { Length: > 0 } name ? name : "COIN";

    /// <summary>The spacing is the test's: blocks are mined on demand. The fee is what the node's own relay fee asks for.</summary>
    private static ChainProfile Profile(RegtestNode node) => new(CoinName, 60, MinConfirmations: 2, SpendFeeSatoshis: node.SuggestedSpendFeeSatoshis, ClaimSafetyBlocks: 3);

    /// <summary>
    /// How much of the coin is swapped: the usual test amount, or 200 times the fee where the coin's
    /// fees are large (some Dogecoin descendants ask whole coins per 1,000 bytes).
    /// </summary>
    private static long Amount(RegtestNode node, long usual) => Math.Max(usual, node.SuggestedSpendFeeSatoshis * 200);

    [AnyCoinRegtestFact]
    public async Task The_node_reports_the_timelock_rule_as_a_block_rule()
    {
        await using var coin = await RegtestNode.StartAnyAsync(Daemon);
        Assert.True(await coin.Client.EnforcesTimelocksAsync());
    }

    [AnyCoinRegtestFact]
    public async Task Blazecoin_given_and_the_coin_received_ends_with_both_claims_confirmed()
    {
        await using var blz = await RegtestNode.StartBlazecoinAsync();
        await using var coin = await RegtestNode.StartAnyAsync(Daemon);
        await RegtestSwapTests.SwapAndAssertBothClaimedAsync(blz, RegtestSwapTests.Blz, coin, Profile(coin), getSat: Amount(coin, RegtestSwapTests.GetSat));
    }

    [AnyCoinRegtestFact]
    public async Task The_coin_given_and_Blazecoin_received_ends_with_both_claims_confirmed()
    {
        await using var blz = await RegtestNode.StartBlazecoinAsync();
        await using var coin = await RegtestNode.StartAnyAsync(Daemon);
        await RegtestSwapTests.SwapAndAssertBothClaimedAsync(coin, Profile(coin), blz, RegtestSwapTests.Blz, giveSat: Amount(coin, RegtestSwapTests.GiveSat));
    }

    [AnyCoinRegtestFact]
    public async Task On_the_coins_chain_an_early_refund_is_refused_and_after_the_lock_the_journal_alone_refunds()
    {
        await using var blz = await RegtestNode.StartBlazecoinAsync();
        await using var coin = await RegtestNode.StartAnyAsync(Daemon);
        await RegtestSwapTests.RefundAndAssertAsync(coin, Profile(coin), blz, RegtestSwapTests.Blz, giveSat: Amount(coin, RegtestSwapTests.GiveSat));
    }
}
