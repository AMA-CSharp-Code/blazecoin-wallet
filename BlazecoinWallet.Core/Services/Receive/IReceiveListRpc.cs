namespace BlazecoinWallet.Core.Services.Receive;

/// <summary>
/// The daemon calls the saved receive-address list needs, each against a wallet NAMED by the
/// caller — never "whichever wallet is active by the time the call goes out". A wallet that is
/// not loaded is an error (<see cref="WalletNotLoadedException"/>), never a reason to ask another
/// one: the list of one wallet must not be filled, checked or labelled through a different wallet
/// (bug-bounty report 2026-12-23).
/// </summary>
public interface IReceiveListRpc
{
    /// <summary><c>getaddressinfo</c> → <c>ismine</c> in <paramref name="wallet"/>. Null when the daemon could not say.</summary>
    Task<bool?> OwnsAddressAsync(string wallet, string address, CancellationToken ct = default);

    /// <summary>Every RECEIVE-purpose address <paramref name="wallet"/> has a label for
    /// (<c>listlabels</c> → <c>getaddressesbylabel</c>), as address and label.</summary>
    Task<List<AddressBook.AddressBookEntry>> ListLabelledAddressesInAsync(string wallet, CancellationToken ct = default);

    /// <summary><c>setlabel</c> in <paramref name="wallet"/>. A write: refused with
    /// <see cref="WalletSwitchPendingException"/> while a wallet switch is unacknowledged.</summary>
    Task SetLabelInAsync(string wallet, string address, string label, CancellationToken ct = default);

    /// <summary>The names of the wallets in the node's wallet directory (<c>listwalletdir</c>).</summary>
    Task<List<string>> ListWalletDirAsync();
}
