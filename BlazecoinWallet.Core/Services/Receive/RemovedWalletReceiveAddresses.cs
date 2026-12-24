using BlazecoinWallet.Core.Services.Wallets;

namespace BlazecoinWallet.Core.Services.Receive;

/// <summary>
/// Removes a deleted wallet's saved receive addresses with it. They used to stay in the list
/// (bug-bounty report 2026-12-23): Copy went on handing out addresses whose keys had been deleted
/// with the wallet's folder. Rows that were never filed under the wallet (saved before the list
/// was kept per wallet) cannot be told apart here and stay unowned, where nothing offers them.
/// </summary>
public sealed class RemovedWalletReceiveAddresses : IRemovedWalletCleanup
{
    private readonly IReceiveAddressStore _store;

    public RemovedWalletReceiveAddresses(IReceiveAddressStore store) => _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task ForgetWalletAsync(string wallet)
        => _store.UpdateAsync(list => ReceiveListRules.RemoveWallet(list, wallet) > 0);
}
