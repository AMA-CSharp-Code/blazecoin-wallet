namespace BlazecoinWallet.Core.Services.Receive;

/// <summary>
/// The saved rows no wallet owns: rows saved before the list was kept per wallet that no wallet
/// has confirmed yet, and rows whose wallet is gone or no longer holds the address. They are never
/// shown as receive addresses. They are kept, labels and all, until a wallet that owns them is
/// active or the user clears them — never dropped without the user asking.
/// </summary>
public interface IUnclaimedReceiveAddresses
{
    Task<IReadOnlyList<SavedReceiveAddress>> ListAsync();

    /// <summary>Deletes every unowned row. Returns how many were deleted.</summary>
    Task<int> ClearAsync();
}

public sealed class UnclaimedReceiveAddresses : IUnclaimedReceiveAddresses
{
    private readonly IReceiveAddressStore _store;

    public UnclaimedReceiveAddresses(IReceiveAddressStore store) => _store = store ?? throw new ArgumentNullException(nameof(store));

    public async Task<IReadOnlyList<SavedReceiveAddress>> ListAsync()
        => ReceiveListRules.Unowned(await _store.ReadAsync()).ToList();

    public async Task<int> ClearAsync()
    {
        var cleared = 0;
        await _store.UpdateAsync(list =>
        {
            cleared = list.RemoveAll(r => r.Wallet is null);
            return cleared > 0;
        });
        return cleared;
    }
}
