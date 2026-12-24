using System.Text.Json;
using BlazecoinWallet.Core.Services.Storage;

namespace BlazecoinWallet.Core.Services.Receive;

/// <summary>
/// Where the saved receive-address list is kept. Storage only: which rows a wallet may see is
/// decided by <see cref="ReceiveAddressBook"/>, never here, and nothing outside this folder reads
/// the list whole.
/// </summary>
public interface IReceiveAddressStore
{
    /// <summary>Every saved row, of every wallet and of none. Missing or unreadable data reads as empty.</summary>
    Task<List<SavedReceiveAddress>> ReadAsync();

    /// <summary>
    /// One change to the list: reads it, hands it to <paramref name="change"/>, and writes it back
    /// in a single write when <paramref name="change"/> returns true. Changes run one at a time,
    /// so two of them cannot each write a list that lacks the other's rows. Returns the list as it
    /// now stands.
    /// </summary>
    Task<List<SavedReceiveAddress>> UpdateAsync(Func<List<SavedReceiveAddress>, bool> change);
}

/// <summary>
/// The list as one JSON array under the key released versions used (<c>receive_addresses</c>).
/// The whole list is one value, so a change is either written entirely or not at all: there is no
/// state in which some rows have an owner recorded and the rest of the same change is missing.
/// </summary>
public sealed class ReceiveAddressStore : IReceiveAddressStore
{
    public const string Key = "receive_addresses";

    // One gate for every instance: the pages and the wallet manager each get their own store
    // object over the same saved value.
    private static readonly SemaphoreSlim OneChangeAtATime = new(1, 1);

    private readonly IKeyValueStore _store;

    public ReceiveAddressStore(IKeyValueStore store) => _store = store ?? throw new ArgumentNullException(nameof(store));

    public async Task<List<SavedReceiveAddress>> ReadAsync()
    {
        try
        {
            var json = await _store.GetAsync(Key);
            if (!string.IsNullOrEmpty(json))
                return Tidy(JsonSerializer.Deserialize<List<SavedReceiveAddress?>>(json));
        }
        catch (JsonException) { /* unreadable: start empty, as the list always has */ }
        return new();
    }

    public async Task<List<SavedReceiveAddress>> UpdateAsync(Func<List<SavedReceiveAddress>, bool> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        await OneChangeAtATime.WaitAsync();
        try
        {
            var list = await ReadAsync();
            if (change(list)) await _store.SetAsync(Key, JsonSerializer.Serialize(list));
            return list;
        }
        finally
        {
            OneChangeAtATime.Release();
        }
    }

    // What an older or hand-edited value may hold: null rows, null fields, an empty wallet name.
    private static List<SavedReceiveAddress> Tidy(List<SavedReceiveAddress?>? raw)
    {
        var list = new List<SavedReceiveAddress>();
        foreach (var row in raw ?? [])
        {
            if (row is null) continue;
            row.Label ??= "";
            row.Address ??= "";
            if (string.IsNullOrEmpty(row.Wallet)) row.Wallet = null;
            list.Add(row);
        }
        return list;
    }
}
