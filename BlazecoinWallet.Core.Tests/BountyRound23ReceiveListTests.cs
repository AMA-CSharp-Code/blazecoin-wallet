using System.Text.Json;
using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Core.Services.Receive;

namespace BlazecoinWallet.Core.Tests;

/// <summary>
/// Bug-bounty round twenty-three (2026-12-23): the saved receive-address list belonged to no
/// wallet. One list, one key, rows of label and address; whichever wallet was active was shown all
/// of it, a label edit for any row went to the active wallet, and a wallet deleted from disk left
/// its addresses behind for Copy to hand out.
/// <para>The rules, each tested below: a row is filed under a wallet's name; it reaches a wallet
/// only when that wallet's own daemon answers that the address is its own, asked every time the
/// list is opened; a list saved by an earlier version has no owners and is shared out by those
/// answers and by nothing else; a row never loses its label without the user asking.</para>
/// </summary>
public class BountyRound23ReceiveListTests
{
    private static readonly string P1 = TestAddr.Legacy(11), P2 = TestAddr.Legacy(12);
    private static readonly string S1 = TestAddr.Legacy(21), S2 = TestAddr.Legacy(22);
    private static readonly string Gone = TestAddr.Legacy(99);

    private static ReceiveAddressBook Book(CountingStore store, FakeReceiveNode node) =>
        new(new ReceiveAddressStore(store), node);

    private static FakeReceiveNode TwoWallets() => new FakeReceiveNode().Wallet("Primary", P1, P2).Wallet("Savings", S1, S2);

    // ---- what a wallet is shown ----

    [Fact]
    public async Task A_wallet_is_shown_its_own_rows_only_and_is_not_even_asked_about_another_wallets()
    {
        var store = new CountingStore().WithList(("rent", P1, "Primary"), ("holiday", S1, "Savings"), ("", P2, "Primary"));
        var node = TwoWallets();

        var list = await Book(store, node).OpenAsync("Savings");

        Assert.Equal("Savings", list.Wallet);
        Assert.Equal(new[] { ("holiday", S1, (string?)"Savings") }, list.Addresses.Select(a => (a.Label, a.Address, a.Wallet)));
        Assert.Equal(new[] { new FakeReceiveNode.Call("getaddressinfo", "Savings", S1) }, node.Of("getaddressinfo"));
        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task A_row_is_shown_only_on_the_wallets_own_answer_never_on_the_name_it_is_filed_under()
    {
        // "Savings" was removed and a wallet of the same name made later: other keys. The rows of
        // the first one are still filed under the name.
        var store = new CountingStore().WithList(("rent", S1, "Savings"), ("", S2, "Savings"));
        var node = new FakeReceiveNode().Wallet("Primary", P1).Wallet("Savings", TestAddr.Legacy(31));

        var list = await Book(store, node).OpenAsync("Savings");

        Assert.Empty(list.Addresses);
        Assert.Equal(2, list.Unclaimed);
        // Kept with their labels, owned by nobody.
        Assert.Equal(new[] { ("rent", S1, (string?)null), ("", S2, null) }, store.Saved());
        Assert.Equal(1, store.Writes);
    }

    [Fact]
    public async Task A_row_the_node_cannot_answer_for_is_held_back_and_stays_filed_under_its_wallet()
    {
        var store = new CountingStore().WithList(("rent", S1, "Savings"), ("", S2, "Savings"));
        var node = TwoWallets();
        node.CannotSay.Add(S1);

        var list = await Book(store, node).OpenAsync("Savings");

        Assert.Equal(new[] { S2 }, list.Addresses.Select(a => a.Address));
        Assert.Equal(1, list.Unconfirmed);
        Assert.Equal(0, store.Writes);
        Assert.Equal(new[] { ("rent", S1, (string?)"Savings"), ("", S2, "Savings") }, store.Saved());
    }

    [Fact]
    public async Task A_wallet_that_is_not_loaded_is_shown_nothing_and_nothing_is_changed()
    {
        var store = new CountingStore().WithList(("rent", S1, "Savings"), ("old", P1, null));
        var node = new FakeReceiveNode().Wallet("Primary", P1);     // "Savings" answers nothing: it is not loaded
        node.OnDisk!.Add("Savings");

        var list = await Book(store, node).OpenAsync("Savings");

        Assert.Empty(list.Addresses);
        Assert.Equal(1, list.Unconfirmed);
        Assert.Equal(0, store.Writes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task No_wallet_named_is_refused_rows_are_never_filed_under_whichever_wallet_answers(string? wallet)
    {
        var store = new CountingStore().WithOldList(("rent", P1));
        var node = TwoWallets();
        var book = Book(store, node);

        await Assert.ThrowsAsync<ArgumentException>(() => book.OpenAsync(wallet!));
        await Assert.ThrowsAsync<ArgumentException>(() => book.SyncFromWalletAsync(wallet!));
        await Assert.ThrowsAsync<ArgumentException>(() => book.AddAsync(wallet!, P1, ""));
        await Assert.ThrowsAsync<ArgumentException>(() => book.SetLabelAsync(wallet!, P1, "x"));
        Assert.Empty(node.Calls);
        Assert.Equal(0, store.Writes);
    }

    // ---- a list saved by a released version: no owners ----

    [Fact]
    public async Task An_old_list_loads_as_it_is_and_each_row_goes_to_the_wallet_that_confirms_it()
    {
        // The exact text a released version wrote.
        var store = new CountingStore();
        store.Data["receive_addresses"] =
            "[{\"Label\":\"rent\",\"Address\":\"" + P1 + "\"},{\"Label\":\"holiday\",\"Address\":\"" + S1 + "\"},{\"Label\":\"old shop\",\"Address\":\"" + Gone + "\"}]";
        var node = TwoWallets();

        var primary = await Book(store, node).OpenAsync("Primary");

        Assert.Equal(new[] { ("rent", P1) }, primary.Addresses.Select(a => (a.Label, a.Address)));
        Assert.Equal(1, primary.Claimed);
        Assert.Equal(2, primary.Unclaimed);
        Assert.Equal(1, store.Writes);                                          // the whole pass is one write
        Assert.Equal(
            "[{\"Label\":\"rent\",\"Address\":\"" + P1 + "\",\"Wallet\":\"Primary\"},{\"Label\":\"holiday\",\"Address\":\"" + S1 + "\"},{\"Label\":\"old shop\",\"Address\":\"" + Gone + "\"}]",
            store.Json);                                                        // a row with no owner is stored exactly as before

        var savings = await Book(store, node).OpenAsync("Savings");

        Assert.Equal(new[] { ("holiday", S1) }, savings.Addresses.Select(a => (a.Label, a.Address)));
        Assert.Equal(1, savings.Unclaimed);
        Assert.Equal(new[] { ("rent", P1, (string?)"Primary"), ("holiday", S1, "Savings"), ("old shop", Gone, null) }, store.Saved());
    }

    [Fact]
    public async Task An_unowned_row_is_not_given_to_a_wallet_that_cannot_be_asked()
    {
        var store = new CountingStore().WithOldList(("rent", P1), ("holiday", S1));
        var before = store.Json;
        var node = TwoWallets();
        node.Silent = true;

        var list = await Book(store, node).OpenAsync("Primary");

        Assert.Empty(list.Addresses);
        Assert.Equal(0, list.Claimed);
        Assert.Equal(2, list.Unclaimed);
        Assert.Equal(0, store.Writes);
        Assert.Equal(before, store.Json);
    }

    [Fact]
    public async Task Opening_twice_changes_nothing_the_second_time()
    {
        var store = new CountingStore().WithOldList(("rent", P1), ("holiday", S1));
        var node = TwoWallets();
        await Book(store, node).OpenAsync("Primary");
        var after = store.Json;

        var again = await Book(store, node).OpenAsync("Primary");

        Assert.Equal(new[] { P1 }, again.Addresses.Select(a => a.Address));
        Assert.Equal(0, again.Claimed);
        Assert.Equal(1, store.Writes);
        Assert.Equal(after, store.Json);
    }

    [Fact]
    public async Task A_list_written_back_by_an_earlier_version_loses_its_owners_and_gets_them_again_by_proof()
    {
        // An earlier version reads the new list (it ignores "Wallet"), and saves label and address only.
        var store = new CountingStore().WithList(("rent", P1, "Primary"), ("holiday", S1, "Savings"));
        var asOldVersion = JsonSerializer.Deserialize<List<BlazecoinWallet.Core.Services.AddressBook.AddressBookEntry>>(store.Json!)!;
        Assert.Equal(new[] { P1, S1 }, asOldVersion.Select(e => e.Address));
        store.Data["receive_addresses"] = JsonSerializer.Serialize(asOldVersion);

        var list = await Book(store, TwoWallets()).OpenAsync("Savings");

        Assert.Equal(new[] { S1 }, list.Addresses.Select(a => a.Address));
        Assert.Equal(new[] { ("rent", P1, (string?)null), ("holiday", S1, "Savings") }, store.Saved());
    }

    [Fact]
    public async Task An_unowned_row_for_an_address_the_wallet_already_lists_is_folded_in_only_when_no_label_is_lost()
    {
        var store = new CountingStore().WithList(
            ("rent", P1, "Primary"), ("rent", P1, null),          // same label: one row is enough
            ("", P2, "Primary"), ("gift", P2, null),              // the listed row has no label: it takes the other's
            ("a", S1, "Savings"), ("b", S1, null));               // (not this wallet's business)
        var node = new FakeReceiveNode().Wallet("Primary", P1, P2, S1).Wallet("Savings", S1);

        await Book(store, node).OpenAsync("Primary");

        Assert.Equal(
            new[] { ("rent", P1, (string?)"Primary"), ("gift", P2, "Primary"), ("a", S1, "Savings"), ("b", S1, "Primary") },
            store.Saved());

        // Two different labels for one address in one wallet: nothing is merged away.
        store.WithList(("first", P1, "Primary"), ("second", P1, null));
        var list = await Book(store, node).OpenAsync("Primary");
        Assert.Equal(new[] { ("first", P1, (string?)"Primary"), ("second", P1, null) }, store.Saved());
        Assert.Equal(new[] { "first" }, list.Addresses.Select(a => a.Label));
        Assert.Equal(1, list.Unclaimed);
    }

    // ---- a wallet that is gone ----

    [Fact]
    public async Task Rows_of_a_wallet_that_is_no_longer_on_the_node_lose_their_owner_and_a_renamed_wallet_gets_them_back_by_proof()
    {
        // "Savings" was renamed to "Vault" on disk: the same keys under another name.
        var store = new CountingStore().WithList(("rent", P1, "Primary"), ("holiday", S1, "Savings"), ("", S2, "Savings"));
        var node = new FakeReceiveNode().Wallet("Primary", P1).Wallet("Vault", S1, S2);

        var primary = await Book(store, node).OpenAsync("Primary");

        Assert.Equal(new[] { P1 }, primary.Addresses.Select(a => a.Address));
        Assert.Equal(2, primary.Unclaimed);
        Assert.Equal(new[] { ("rent", P1, (string?)"Primary"), ("holiday", S1, null), ("", S2, null) }, store.Saved());

        var vault = await Book(store, node).OpenAsync("Vault");

        Assert.Equal(new[] { ("holiday", S1), ("", S2) }, vault.Addresses.Select(a => (a.Label, a.Address)));
        Assert.Equal(new[] { ("rent", P1, (string?)"Primary"), ("holiday", S1, "Vault"), ("", S2, "Vault") }, store.Saved());
    }

    [Fact]
    public async Task A_renamed_wallet_gets_its_rows_in_the_same_pass_when_it_is_the_one_that_is_active()
    {
        var store = new CountingStore().WithList(("holiday", S1, "Savings"));
        var node = new FakeReceiveNode().Wallet("Vault", S1);

        var vault = await Book(store, node).OpenAsync("Vault");

        Assert.Equal(new[] { S1 }, vault.Addresses.Select(a => a.Address));
        Assert.Equal(new[] { ("holiday", S1, (string?)"Vault") }, store.Saved());
        Assert.Equal(1, store.Writes);
    }

    [Theory]
    [InlineData("the node does not answer")]
    [InlineData("the node lists no wallets")]
    [InlineData("the node's list does not hold the active wallet")]
    public async Task A_wallet_is_not_taken_for_gone_on_a_listing_that_cannot_be_trusted(string listing)
    {
        var store = new CountingStore().WithList(("rent", P1, "Primary"), ("holiday", S1, "Savings"));
        var before = store.Json;
        var node = TwoWallets();
        node.OnDisk = listing switch
        {
            "the node does not answer" => null,
            "the node lists no wallets" => [],
            _ => ["SomethingElse"],
        };

        var list = await Book(store, node).OpenAsync("Primary");

        Assert.Equal(new[] { P1 }, list.Addresses.Select(a => a.Address));
        Assert.Equal(before, store.Json);                           // Savings' row keeps its owner
        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task Removing_a_wallet_removes_its_rows_and_only_its_rows()
    {
        var store = new CountingStore().WithList(
            ("rent", P1, "Primary"), ("holiday", S1, "Savings"), ("lower case", S2, "savings"), ("nobody's", Gone, null));

        await new RemovedWalletReceiveAddresses(new ReceiveAddressStore(store)).ForgetWalletAsync("Savings");

        Assert.Equal(new[] { ("rent", P1, (string?)"Primary"), ("lower case", S2, "savings"), ("nobody's", Gone, null) }, store.Saved());
        Assert.Equal(1, store.Writes);

        await new RemovedWalletReceiveAddresses(new ReceiveAddressStore(store)).ForgetWalletAsync("NeverHadAny");
        Assert.Equal(1, store.Writes);                              // nothing to remove: nothing written
    }

    // ---- unowned rows: seen and cleared by the user only ----

    [Fact]
    public async Task Unowned_rows_are_listed_with_their_labels_and_cleared_only_on_request()
    {
        var store = new CountingStore().WithList(("rent", P1, "Primary"), ("old shop", Gone, null), ("", S1, null));
        var unclaimed = new UnclaimedReceiveAddresses(new ReceiveAddressStore(store));

        Assert.Equal(new[] { ("old shop", Gone), ("", S1) }, (await unclaimed.ListAsync()).Select(r => (r.Label, r.Address)));
        Assert.Equal(0, store.Writes);

        Assert.Equal(2, await unclaimed.ClearAsync());

        Assert.Equal(new[] { ("rent", P1, (string?)"Primary") }, store.Saved());
        Assert.Empty(await unclaimed.ListAsync());
        Assert.Equal(1, store.Writes);
        Assert.Equal(0, await unclaimed.ClearAsync());
        Assert.Equal(1, store.Writes);
    }

    // ---- a new address ----

    [Fact]
    public async Task A_new_address_is_filed_first_under_the_wallet_that_confirms_it()
    {
        var store = new CountingStore().WithList(("older", S1, "Savings"), ("rent", P1, "Primary"));
        var node = TwoWallets();

        Assert.True(await Book(store, node).AddAsync("Savings", $" {S2} ", " gift "));

        Assert.Equal(new[] { ("gift", S2, (string?)"Savings"), ("older", S1, "Savings"), ("rent", P1, "Primary") }, store.Saved());
        Assert.Equal(new[] { new FakeReceiveNode.Call("getaddressinfo", "Savings", S2) }, node.Calls);
        Assert.Equal(1, store.Writes);

        Assert.True(await Book(store, node).AddAsync("Savings", S2, "again"));      // already listed: nothing changes
        Assert.Equal(1, store.Writes);
        Assert.Equal("gift", store.Saved()[0].Label);
    }

    [Theory]
    [InlineData("another wallet's")]
    [InlineData("the node cannot say")]
    [InlineData("blank")]
    public async Task An_address_the_wallet_does_not_confirm_is_not_filed_under_it(string what)
    {
        var store = new CountingStore();
        var node = TwoWallets();
        node.CannotSay.Add(S2);
        var address = what switch { "another wallet's" => P1, "the node cannot say" => S2, _ => "  " };

        Assert.False(await Book(store, node).AddAsync("Savings", address, "x"));

        Assert.Equal(0, store.Writes);
        Assert.Null(store.Json);
    }

    // ---- a label ----

    [Fact]
    public async Task A_label_goes_to_the_named_wallet_first_and_then_to_that_wallets_row_only()
    {
        // The same address filed under two wallets (a key held by both): only the named one changes.
        var store = new CountingStore().WithList(("old", S1, "Savings"), ("theirs", S1, "Primary"));
        var node = new FakeReceiveNode().Wallet("Primary", S1).Wallet("Savings", S1);

        await Book(store, node).SetLabelAsync("Savings", S1, "  rent ");

        Assert.Equal(
            new[] { new FakeReceiveNode.Call("getaddressinfo", "Savings", S1), new FakeReceiveNode.Call("setlabel", "Savings", S1, "rent") },
            node.Calls);
        Assert.Equal(new[] { ("rent", S1, (string?)"Savings"), ("theirs", S1, "Primary") }, store.Saved());
        Assert.Equal(1, store.Writes);
    }

    [Fact]
    public async Task A_label_for_a_row_that_is_not_the_named_wallets_is_refused_and_nothing_is_sent()
    {
        // What the page did: the row was Primary's, the active wallet Savings, and setlabel went to
        // Savings - which filed Primary's address in its address book without an error.
        var store = new CountingStore().WithList(("mine", P1, "Primary"), ("no owner", P2, null));
        var before = store.Json;
        var node = TwoWallets();
        var book = Book(store, node);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => book.SetLabelAsync("Savings", P1, "rent"));
        Assert.Contains("not in the saved list of the wallet \"Savings\"", refused.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => book.SetLabelAsync("Savings", P2, "rent"));

        Assert.Empty(node.Of("setlabel"));
        Assert.Equal(before, store.Json);
    }

    [Theory]
    [InlineData(false)]     // the wallet of this name says the address is not its own
    [InlineData(true)]      // the node cannot say
    public async Task A_label_is_not_sent_for_an_address_the_wallet_does_not_confirm(bool cannotSay)
    {
        var store = new CountingStore().WithList(("old", Gone, "Savings"));
        var before = store.Json;
        var node = TwoWallets();
        if (cannotSay) node.CannotSay.Add(Gone);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Book(store, node).SetLabelAsync("Savings", Gone, "rent"));

        Assert.Contains("did not confirm", refused.Message);
        Assert.Empty(node.Of("setlabel"));
        Assert.Equal(before, store.Json);
    }

    [Fact]
    public async Task A_label_the_wallet_refused_is_not_saved_here_either()
    {
        var store = new CountingStore().WithList(("old", S1, "Savings"));
        var node = TwoWallets();
        node.SetLabelFails = new WalletSwitchPendingException(new WalletSwitch("Savings", "Primary", DateTime.UtcNow));

        await Assert.ThrowsAsync<WalletSwitchPendingException>(() => Book(store, node).SetLabelAsync("Savings", S1, "rent"));

        Assert.Equal(new[] { ("old", S1, (string?)"Savings") }, store.Saved());
        Assert.Equal(0, store.Writes);
    }

    // ---- sync ----

    [Fact]
    public async Task A_sync_takes_in_an_unowned_row_for_an_address_the_wallet_lists_and_keeps_its_saved_label()
    {
        var store = new CountingStore().WithOldList(("my rename", S1));
        var node = new FakeReceiveNode().Wallet("Savings").Lists("Savings", S1, "wallet label").Lists("Savings", S2, "second");

        var list = await Book(store, node).SyncFromWalletAsync("Savings");

        Assert.Equal(1, list.Claimed);
        Assert.Equal(1, list.Added);
        Assert.Equal(new[] { ("my rename", S1, (string?)"Savings"), ("second", S2, "Savings") }, store.Saved());
        Assert.Equal(1, store.Writes);
        Assert.Equal(2, node.Of("getaddressinfo").Count());         // each address is asked about once
    }

    [Fact]
    public async Task A_sync_that_cannot_list_the_wallets_addresses_fails_and_changes_nothing()
    {
        var store = new CountingStore().WithList(("rent", S1, "Savings"));
        var node = TwoWallets();
        node.ListLabelledFails = new WalletNotLoadedException("Savings");

        await Assert.ThrowsAsync<WalletNotLoadedException>(() => Book(store, node).SyncFromWalletAsync("Savings"));

        Assert.Equal(0, store.Writes);
    }

    // ---- storage ----

    [Fact]
    public async Task A_row_saved_while_the_node_was_answering_is_not_written_over()
    {
        // The pass asks first and writes afterwards; the write is applied to the list as it is then.
        var store = new CountingStore().WithOldList(("rent", P1));
        var node = TwoWallets();
        var other = new ReceiveAddressStore(store);
        node.BeforeOwnershipAnswer = async _ =>
        {
            node.BeforeOwnershipAnswer = null;
            await other.UpdateAsync(list => ReceiveListRules.AddNew(list, "Savings", S1, "made meanwhile"));
        };

        await Book(store, node).OpenAsync("Primary");

        Assert.Equal(new[] { ("made meanwhile", S1, (string?)"Savings"), ("rent", P1, "Primary") }, store.Saved());
    }

    [Fact]
    public async Task Two_changes_at_once_both_land()
    {
        var store = new CountingStore { WriteDelay = TimeSpan.FromMilliseconds(40) };
        var a = new ReceiveAddressStore(store);
        var b = new ReceiveAddressStore(store);

        await Task.WhenAll(
            a.UpdateAsync(list => ReceiveListRules.AddNew(list, "Primary", P1, "one")),
            b.UpdateAsync(list => ReceiveListRules.AddNew(list, "Savings", S1, "two")));

        Assert.Equal(new[] { P1, S1 }, store.Saved().Select(r => r.Address).Order());
    }

    [Fact]
    public async Task A_cancelled_pass_writes_nothing()
    {
        var store = new CountingStore().WithOldList(("rent", P1), ("gift", P2));
        var node = TwoWallets();
        using var cts = new CancellationTokenSource();
        node.BeforeOwnershipAnswer = _ => { cts.Cancel(); return Task.CompletedTask; };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Book(store, node).OpenAsync("Primary", cts.Token));

        Assert.Equal(0, store.Writes);
        Assert.Single(node.Of("getaddressinfo"));
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{\"Label\":\"an object, not a list\"}")]
    [InlineData("")]
    public async Task Unreadable_saved_data_reads_as_an_empty_list(string saved)
    {
        var store = new CountingStore();
        store.Data["receive_addresses"] = saved;

        Assert.Empty(await new ReceiveAddressStore(store).ReadAsync());
        Assert.Empty((await Book(store, TwoWallets()).OpenAsync("Primary")).Addresses);
        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task Odd_saved_rows_are_read_without_failing_and_never_shown()
    {
        var store = new CountingStore();
        store.Data["receive_addresses"] =
            "[null,{\"Label\":null,\"Address\":null},{\"Label\":\"x\",\"Address\":\"\",\"Wallet\":\"Primary\"},{\"Label\":\"y\",\"Address\":\"" + P1 + "\",\"Wallet\":\"\"}]";
        var node = TwoWallets();

        var list = await Book(store, node).OpenAsync("Primary");

        Assert.Equal(new[] { ("y", P1) }, list.Addresses.Select(a => (a.Label, a.Address)));   // an empty wallet name is no owner: claimed by proof
        Assert.Equal(new[] { ("", "", (string?)null), ("x", "", null), ("y", P1, "Primary") }, store.Saved());
        Assert.Equal(new[] { P1 }, node.Of("getaddressinfo").Select(c => c.Address));           // a blank address is not asked about
    }

    [Fact]
    public async Task A_row_saved_with_an_empty_wallet_name_has_no_owner_and_is_not_filed_under_no_wallet()
    {
        var store = new CountingStore();
        store.Data["receive_addresses"] = "[{\"Label\":\"y\",\"Address\":\"" + P1 + "\",\"Wallet\":\"\"}]";
        var node = TwoWallets();
        node.OnDisk = null;                                         // nothing else can take the owner away

        Assert.Equal(new[] { ("y", P1, (string?)null) }, (await new ReceiveAddressStore(store).ReadAsync()).Select(r => (r.Label, r.Address, r.Wallet)));
        var list = await Book(store, node).OpenAsync("Primary");

        Assert.Equal(new[] { P1 }, list.Addresses.Select(a => a.Address));
        Assert.Equal(new[] { ("y", P1, (string?)"Primary") }, store.Saved());
    }

    [Fact]
    public void The_address_to_check_are_this_wallets_the_unowned_and_those_of_wallets_that_are_gone()
    {
        var rows = new List<SavedReceiveAddress>
        {
            new() { Address = P1, Wallet = "Primary" },
            new() { Address = S1, Wallet = "Savings" },
            new() { Address = Gone, Wallet = "Removed" },
            new() { Address = P2 },
            new() { Address = P2 },
            new() { Address = " " },
        };
        var onDisk = new HashSet<string> { "Primary", "Savings" };

        Assert.Equal(new[] { P1, Gone, P2 }, ReceiveListRules.AddressesToCheck(rows, "Primary", onDisk));
        Assert.Equal(new[] { P1, P2 }, ReceiveListRules.AddressesToCheck(rows, "Primary", onDisk: null));
    }
}
