using BlazecoinWallet.Lite;
using BlazecoinWallet.Lite.Data;

namespace BlazecoinWallet.Lite.Tests;

/// <summary>
/// Bug-bounty round nineteen (2026-11-30), the change chain's ceiling: the count of used change
/// addresses went up without limit when change was paid, and was cut back to 1,000 when the wallet
/// was next unlocked. After the 1,001st change payment the wallet therefore paid change to an
/// address it stopped counting as its own on the next start, and kept paying that same address.
/// The count now stops at the ceiling, and at the ceiling change goes to the last address inside it.
/// </summary>
public class BountyRound19LiteTests
{
    private const string TestMnemonic =
        "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";

    /// <summary>These tests never read the network: any read is a failure.</summary>
    private sealed class NoNetwork : IChainReader
    {
        public bool SupportsHistory => false;
        public bool SupportsChainVerification => true;
        public Task<LiteAddressSummary?> GetAddressAsync(string address, CancellationToken ct = default) => throw new InvalidOperationException("network read");
        public Task<IReadOnlyList<LiteChainUtxo>> GetUtxosAsync(string address, CancellationToken ct = default) => throw new InvalidOperationException("network read");
        public Task<IReadOnlyList<LiteHistoryEntry>> GetHistoryAsync(string address, int page = 1, int pageSize = 25, CancellationToken ct = default) => throw new InvalidOperationException("network read");
        public Task<string?> GetRawTransactionHexAsync(string txId, CancellationToken ct = default) => throw new InvalidOperationException("network read");
        public Task<string?> GetTxOutProofAsync(string txId, CancellationToken ct = default) => throw new InvalidOperationException("network read");
    }

    [Fact]
    public async Task Paying_change_more_than_a_thousand_times_never_leaves_an_address_the_wallet_stops_owning()
    {
        var wallet = LiteHdWallet.Restore(TestMnemonic);
        var state = new InMemoryWalletStateStore();
        var rotation = new AddressRotation(new NoNetwork(), state);
        await rotation.InitializeNewAsync();

        var paid = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < 1005; i++)
        {
            paid.Add(rotation.NextChangeAddress(wallet));   // where this send's change goes
            await rotation.AdvanceChangeAsync();
        }

        Assert.Equal(1000, rotation.ChangeCount);                                   // was 1,005
        Assert.Equal(1000, await state.GetChangeAddressCountAsync());
        Assert.Equal(1000, paid.Count);                                             // indexes 0..999 and nothing past them
        Assert.DoesNotContain(wallet.GetChangeAddress(1000), paid);                 // was paid, then dropped at the next unlock

        // The next start sees the same wallet: every address that was ever paid change is still owned.
        var restarted = new AddressRotation(new NoNetwork(), state);
        await restarted.LoadAsync();
        Assert.Equal(1000, restarted.ChangeCount);
        Assert.Superset(paid, restarted.UsedChangeAddresses(wallet).ToHashSet(StringComparer.Ordinal));
        Assert.Equal(wallet.GetChangeAddress(999), restarted.NextChangeAddress(wallet));
        Assert.Contains(restarted.NextChangeAddress(wallet), restarted.UsedChangeAddresses(wallet));
    }

    [Fact]
    public async Task Below_the_ceiling_every_change_payment_still_gets_a_fresh_address()
    {
        var wallet = LiteHdWallet.Restore(TestMnemonic);
        var rotation = new AddressRotation(new NoNetwork(), new InMemoryWalletStateStore());
        await rotation.InitializeNewAsync();

        Assert.Equal(wallet.GetChangeAddress(0), rotation.NextChangeAddress(wallet));
        await rotation.AdvanceChangeAsync();
        Assert.Equal(wallet.GetChangeAddress(1), rotation.NextChangeAddress(wallet));
        Assert.Equal(1, rotation.ChangeCount);
    }

    [Fact]
    public async Task A_count_an_older_build_stored_past_the_ceiling_pays_change_inside_it_after_unlock()
    {
        var wallet = LiteHdWallet.Restore(TestMnemonic);
        var state = new InMemoryWalletStateStore();
        await state.SetChangeAddressCountAsync(1001);                               // what 1.3.9 stored after 1,001 change payments
        var rotation = new AddressRotation(new NoNetwork(), state);

        await rotation.LoadAsync();

        Assert.Equal(1000, rotation.ChangeCount);
        Assert.Equal(wallet.GetChangeAddress(999), rotation.NextChangeAddress(wallet));   // was index 1,000: outside what the wallet counts
        Assert.Contains(rotation.NextChangeAddress(wallet), rotation.UsedChangeAddresses(wallet));
        await rotation.AdvanceChangeAsync();
        Assert.Equal(1000, await state.GetChangeAddressCountAsync());               // and it stays there
    }
}
