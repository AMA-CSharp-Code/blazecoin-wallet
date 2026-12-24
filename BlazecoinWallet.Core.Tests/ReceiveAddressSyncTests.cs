using BlazecoinWallet.Core.Services.Receive;

namespace BlazecoinWallet.Core.Tests;

/// <summary>
/// The Receive page lists a LOCAL list of addresses (localStorage), not the wallet — so an address the
/// wallet owns but that was created outside the GUI (RPC, a rebuild script, another machine) was
/// invisible on the page even though it is perfectly good to receive on. Found 2026-09-04 when the
/// payout hot wallet's fixed pay-in address, created by the 08-17 rebuild, could not be seen on the
/// Payout window's Receive page. "Sync from wallet" merges the wallet's labelled receive addresses
/// into the local list: unknown addresses are added with the wallet's label, known ones keep the
/// local label (the user may have renamed it here), and the count added is reported.
/// <para>Since bug-bounty round 23 (2026-12-23) the local list is kept PER WALLET: a sync is for one
/// named wallet, adds only what that wallet confirms as its own, files it under that wallet, and
/// neither shows nor changes another wallet's rows. These tests used to merge into one list shared
/// by every wallet (<c>AddressBookStore.MergeReceiveAddressesAsync</c>, which no longer exists);
/// the four rules they stated are kept, each now for the wallet named.</para>
/// </summary>
public class ReceiveAddressSyncTests
{
    private const string PayIn = "Bs5A1PkZqhUWg3VWS57bmtxucYjy2oYGkE";
    private const string FaucetReturn = "BrHvf9oBBGYzWXgqFNALfqMJrNxYQbWMBV";

    private static ReceiveAddressBook Book(CountingStore store, FakeReceiveNode node) =>
        new(new ReceiveAddressStore(store), node);

    [Fact]
    public async Task Unknown_wallet_addresses_are_added_with_their_wallet_label()
    {
        var store = new CountingStore().WithList(("made here", "B-gui-1", "Payout"));
        var node = new FakeReceiveNode().Wallet("Payout", "B-gui-1")
            .Lists("Payout", PayIn, "payout-hot-main")
            .Lists("Payout", FaucetReturn, "faucet-return");

        var list = await Book(store, node).SyncFromWalletAsync("Payout");

        Assert.Equal(2, list.Added);
        Assert.Equal(3, list.Addresses.Count);
        Assert.Equal("made here", list.Addresses.Single(e => e.Address == "B-gui-1").Label);
        Assert.Equal("payout-hot-main", list.Addresses.Single(e => e.Address == PayIn).Label);
        Assert.Equal(
            new[] { ("made here", "B-gui-1", (string?)"Payout"), ("payout-hot-main", PayIn, "Payout"), ("faucet-return", FaucetReturn, "Payout") },
            store.Saved());
    }

    [Fact]
    public async Task Known_addresses_keep_their_local_label_and_are_not_duplicated()
    {
        var store = new CountingStore().WithList(("my rename", "B-1", "Payout"));
        var node = new FakeReceiveNode().Wallet("Payout").Lists("Payout", "B-1", "wallet label");

        var list = await Book(store, node).SyncFromWalletAsync("Payout");

        Assert.Equal(0, list.Added);
        Assert.Equal("my rename", Assert.Single(list.Addresses).Label);
        Assert.Equal(new[] { ("my rename", "B-1", (string?)"Payout") }, store.Saved());
    }

    [Fact]
    public async Task Blank_and_duplicate_incoming_addresses_are_ignored()
    {
        var store = new CountingStore();
        var node = new FakeReceiveNode().Wallet("Payout", "B-2")
            .Lists("Payout", "", "x", owned: false)
            .Lists("Payout", "  ", "y", owned: false)
            .Lists("Payout", "B-2", "a")
            .Lists("Payout", "B-2", "b");

        var list = await Book(store, node).SyncFromWalletAsync("Payout");

        Assert.Equal(1, list.Added);
        Assert.Equal(new[] { ("a", "B-2", (string?)"Payout") }, store.Saved());
    }

    [Fact]
    public async Task Merging_nothing_leaves_the_store_untouched()
    {
        var store = new CountingStore();
        var node = new FakeReceiveNode().Wallet("Payout");

        var list = await Book(store, node).SyncFromWalletAsync("Payout");

        Assert.Equal(0, list.Added);
        Assert.Empty(list.Addresses);
        Assert.Equal(0, store.Writes);
        Assert.Null(store.Json);
    }

    [Fact]
    public async Task An_address_the_wallet_lists_but_does_not_confirm_as_its_own_is_not_added()
    {
        // getaddressesbylabel can list an address the wallet only watches; it is not one to receive on.
        var store = new CountingStore();
        var node = new FakeReceiveNode().Wallet("Payout")
            .Lists("Payout", PayIn, "payout-hot-main")
            .Lists("Payout", FaucetReturn, "watched", owned: false);

        var list = await Book(store, node).SyncFromWalletAsync("Payout");

        Assert.Equal(1, list.Added);
        Assert.Equal(new[] { PayIn }, list.Addresses.Select(a => a.Address));
        Assert.Equal(new[] { ("payout-hot-main", PayIn, (string?)"Payout") }, store.Saved());
    }

    [Fact]
    public async Task A_sync_for_one_wallet_neither_shows_nor_changes_another_wallets_rows()
    {
        var store = new CountingStore().WithList(("pool", "B-pool-1", "Pool"));
        var node = new FakeReceiveNode().Wallet("Pool", "B-pool-1").Wallet("Payout").Lists("Payout", PayIn, "payout-hot-main");

        var list = await Book(store, node).SyncFromWalletAsync("Payout");

        Assert.Equal(new[] { PayIn }, list.Addresses.Select(a => a.Address));
        Assert.Equal(new[] { ("pool", "B-pool-1", (string?)"Pool"), ("payout-hot-main", PayIn, "Payout") }, store.Saved());
        Assert.All(node.Calls.Where(c => c.Method != "listwalletdir"), c => Assert.Equal("Payout", c.Wallet));
        Assert.DoesNotContain(node.Calls, c => c.Address == "B-pool-1");
    }
}
