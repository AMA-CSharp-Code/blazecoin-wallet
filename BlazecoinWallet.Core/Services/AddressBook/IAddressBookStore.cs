namespace BlazecoinWallet.Core.Services.AddressBook;

/// <summary>Persistence for the shared Address Book the wallet keeps in localStorage
/// (SOLID audit #5): <c>blz_addressbook</c>, used by Address Book / Send / Transactions —
/// addresses of OTHER people, the same whichever wallet is active.
/// <para>The saved receive addresses were kept here too, as a second list with no owner. They are
/// a wallet's own addresses and now live behind <see cref="Receive.IReceiveAddressBook"/>, which
/// hands a wallet only what that wallet confirms as its own (bug-bounty report 2026-12-23).
/// Nothing here can read or write that list.</para>
///
/// All methods are best-effort: a missing/corrupt store reads back as an empty
/// list and a failed write is swallowed — matching how the pages always treated
/// localStorage directly. Backed by <see cref="Storage.IKeyValueStore"/>.</summary>
public interface IAddressBookStore
{
    /// <summary>The shared Address Book list (<c>blz_addressbook</c>).</summary>
    Task<List<AddressBookEntry>> GetEntriesAsync();
    Task SaveEntriesAsync(IEnumerable<AddressBookEntry> entries);

    /// <summary>Add an entry to the Address Book unless its address is already
    /// saved (regardless of label). Returns true if it was added. Mirrors Send's
    /// dedup-on-save behaviour.</summary>
    Task<bool> AddEntryIfNewAsync(AddressBookEntry entry);
}
