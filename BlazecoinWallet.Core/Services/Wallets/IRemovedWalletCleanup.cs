namespace BlazecoinWallet.Core.Services.Wallets;

/// <summary>
/// Something the app keeps about a wallet OUTSIDE the wallet's own folder, to be dropped when the
/// wallet is removed from disk — so nothing saved for a wallet outlives its keys (bug-bounty
/// report 2026-12-23: the saved receive addresses did). <see cref="WalletManager"/> calls it after
/// the folder is gone; it knows nothing about what is being forgotten.
/// </summary>
public interface IRemovedWalletCleanup
{
    Task ForgetWalletAsync(string wallet);
}
