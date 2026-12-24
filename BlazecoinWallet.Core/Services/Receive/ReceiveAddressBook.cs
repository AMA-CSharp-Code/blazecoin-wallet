using BlazecoinWallet.Core.Services.AddressBook;

namespace BlazecoinWallet.Core.Services.Receive;

/// <summary>What the Receive page may show for one wallet.</summary>
/// <param name="Wallet">The wallet these rows were checked against.</param>
/// <param name="Addresses">The saved addresses the wallet confirmed as its own in this pass — the
/// only rows a QR code or a Copy button may be made for.</param>
/// <param name="Unconfirmed">Rows filed under this wallet that the daemon could not answer for just now. Not shown.</param>
/// <param name="Unclaimed">Rows no wallet owns (see <see cref="IUnclaimedReceiveAddresses"/>). Not shown as receive addresses.</param>
/// <param name="Added">Rows added by a sync from the wallet.</param>
/// <param name="Claimed">Unowned rows this wallet confirmed and took in this pass.</param>
public sealed record ReceiveAddressList(
    string Wallet, IReadOnlyList<SavedReceiveAddress> Addresses, int Unconfirmed, int Unclaimed, int Added, int Claimed);

/// <summary>
/// The saved receive addresses of ONE wallet. Every method names the wallet; none of them can
/// return, label or add to another wallet's rows.
/// </summary>
public interface IReceiveAddressBook
{
    /// <summary>The saved addresses <paramref name="wallet"/> confirms as its own right now. Rows
    /// saved before the list was kept per wallet are taken in when the wallet confirms them.</summary>
    Task<ReceiveAddressList> OpenAsync(string wallet, CancellationToken ct = default);

    /// <summary><see cref="OpenAsync"/>, after adding every labelled receive address the wallet
    /// itself lists that this list does not have yet ("Sync from wallet").</summary>
    Task<ReceiveAddressList> SyncFromWalletAsync(string wallet, CancellationToken ct = default);

    /// <summary>Files an address the wallet has just made. False — and nothing is saved — when
    /// <paramref name="wallet"/> does not confirm the address as its own.</summary>
    Task<bool> AddAsync(string wallet, string address, string label, CancellationToken ct = default);

    /// <summary>Changes the label of one of <paramref name="wallet"/>'s rows, in the wallet first
    /// and then here. Throws, with a message fit to show, when the row is not this wallet's or the
    /// wallet does not confirm the address; nothing is changed then.</summary>
    Task SetLabelAsync(string wallet, string address, string label, CancellationToken ct = default);
}

/// <summary>
/// The one gate between the saved list and a wallet (bug-bounty report 2026-12-23). The list used
/// to be handed to the Receive page whole, whatever wallet was active: the page offered the
/// previous wallet's addresses after a switch, sent label edits for them to the active wallet, and
/// went on offering the addresses of a wallet that had been deleted. Here a row reaches a wallet
/// only when that wallet's own daemon answers that the address is its own
/// (<c>getaddressinfo</c> → <c>ismine</c>), asked afresh every time the list is opened — so a row
/// cannot outlive the keys behind it, whatever name it is filed under.
/// <para>Split: this class asks the daemon and calls the store; what the answers mean for the
/// list is <see cref="ReceiveListRules"/> (pure); how the list is kept is
/// <see cref="IReceiveAddressStore"/>.</para>
/// </summary>
public sealed class ReceiveAddressBook : IReceiveAddressBook
{
    private readonly IReceiveAddressStore _store;
    private readonly IReceiveListRpc _rpc;

    public ReceiveAddressBook(IReceiveAddressStore store, IReceiveListRpc rpc)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
    }

    public Task<ReceiveAddressList> OpenAsync(string wallet, CancellationToken ct = default)
        => ReconcileAsync(Named(wallet), null, ct);

    public async Task<ReceiveAddressList> SyncFromWalletAsync(string wallet, CancellationToken ct = default)
        => await ReconcileAsync(Named(wallet), await _rpc.ListLabelledAddressesInAsync(wallet, ct), ct);

    public async Task<bool> AddAsync(string wallet, string address, string label, CancellationToken ct = default)
    {
        Named(wallet);
        address = (address ?? "").Trim();
        if (address.Length == 0) return false;
        // The same question as for every other row: the address was asked of "the active wallet",
        // and only this wallet's answer says it is this wallet's.
        if (await _rpc.OwnsAddressAsync(wallet, address, ct) != true) return false;
        await _store.UpdateAsync(list => ReceiveListRules.AddNew(list, wallet, address, (label ?? "").Trim()));
        return true;
    }

    public async Task SetLabelAsync(string wallet, string address, string label, CancellationToken ct = default)
    {
        Named(wallet);
        label = (label ?? "").Trim();
        if (ReceiveListRules.Find(await _store.ReadAsync(), wallet, address) is null)
            throw new InvalidOperationException($"That address is not in the saved list of the wallet \"{wallet}\", so its label was not changed.");
        // setlabel files an address the wallet has no key for in the wallet's address book, without
        // an error. Asked first, so that can only ever happen to an address the wallet owns.
        if (await _rpc.OwnsAddressAsync(wallet, address, ct) != true)
            throw new InvalidOperationException($"The wallet \"{wallet}\" did not confirm that address as its own, so its label was not changed.");

        await _rpc.SetLabelInAsync(wallet, address, label, ct);   // the wallet first: a failure here leaves the saved label as it was
        await _store.UpdateAsync(list =>
        {
            if (ReceiveListRules.Find(list, wallet, address) is not { } row || row.Label == label) return false;
            row.Label = label;
            return true;
        });
    }

    private async Task<ReceiveAddressList> ReconcileAsync(string wallet, IReadOnlyList<AddressBookEntry>? fromWallet, CancellationToken ct)
    {
        var onDisk = await WalletsOnDiskAsync();
        var saved = await _store.ReadAsync();

        // Ask first, change afterwards: the answers take as long as the daemon takes, and nothing
        // is written until all of them are in.
        var verdicts = new Dictionary<string, bool?>(StringComparer.Ordinal);
        var listed = (fromWallet ?? []).Select(e => (e.Address ?? "").Trim()).Where(a => a.Length > 0);
        foreach (var address in ReceiveListRules.AddressesToCheck(saved, wallet, onDisk).Concat(listed))
        {
            if (verdicts.ContainsKey(address)) continue;
            ct.ThrowIfCancellationRequested();
            verdicts[address] = await _rpc.OwnsAddressAsync(wallet, address, ct);
        }

        // One write for the whole pass, applied to the list as it is NOW (it may have gained a row
        // while the daemon was answering).
        ReconcileOutcome outcome = default;
        var list = await _store.UpdateAsync(current =>
        {
            outcome = ReceiveListRules.Apply(current, wallet, verdicts, onDisk, fromWallet);
            return outcome.Changed;
        });
        return ReceiveListRules.View(list, wallet, verdicts, outcome);
    }

    /// <summary>The wallets in the node's wallet directory, or null when the node did not say.</summary>
    private async Task<IReadOnlySet<string>?> WalletsOnDiskAsync()
    {
        try { return new HashSet<string>(await _rpc.ListWalletDirAsync(), StringComparer.Ordinal); }
        catch (Exception ex) when (ex is RpcException or HttpRequestException or TimeoutException or OperationCanceledException) { return null; }
    }

    // No wallet chosen is not a wallet: rows are never filed under "whichever wallet the node answers with".
    private static string Named(string wallet) =>
        string.IsNullOrEmpty(wallet) ? throw new ArgumentException("A wallet must be named.", nameof(wallet)) : wallet;
}
