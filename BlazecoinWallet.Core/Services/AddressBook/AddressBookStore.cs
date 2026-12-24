using System.Text.Json;
using BlazecoinWallet.Core.Services.Storage;

namespace BlazecoinWallet.Core.Services.AddressBook;

/// <summary>Default <see cref="IAddressBookStore"/> — a JSON list over the key/value
/// store, using the same key and serialization the pages used inline so existing
/// saved data is read/written unchanged.</summary>
public sealed class AddressBookStore : IAddressBookStore
{
    private readonly IKeyValueStore _store;

    public AddressBookStore(IKeyValueStore store) => _store = store;

    private const string AddressBookKey = "blz_addressbook";

    private async Task<List<AddressBookEntry>> LoadAsync(string key)
    {
        try
        {
            var json = await _store.GetAsync(key);
            if (!string.IsNullOrEmpty(json))
                return JsonSerializer.Deserialize<List<AddressBookEntry>>(json) ?? new();
        }
        catch { /* corrupt/missing — start empty */ }
        return new();
    }

    private Task SaveAsync(string key, IEnumerable<AddressBookEntry> entries)
        => _store.SetAsync(key, JsonSerializer.Serialize(entries.ToList()));

    public Task<List<AddressBookEntry>> GetEntriesAsync() => LoadAsync(AddressBookKey);
    public Task SaveEntriesAsync(IEnumerable<AddressBookEntry> entries) => SaveAsync(AddressBookKey, entries);

    public async Task<bool> AddEntryIfNewAsync(AddressBookEntry entry)
    {
        var entries = await GetEntriesAsync();
        if (entries.Any(e => e.Address == entry.Address)) return false;
        entries.Add(entry);
        await SaveEntriesAsync(entries);
        return true;
    }
}
