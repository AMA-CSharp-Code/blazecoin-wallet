using BlazecoinWallet.Core.Services.AddressBook;

namespace BlazecoinWallet.Core.Services.Receive;

/// <summary>What one pass over the saved list did.</summary>
/// <param name="Changed">The list is different and has to be written.</param>
/// <param name="Added">Rows added because the wallet listed an address this list did not have.</param>
/// <param name="Claimed">Rows that had no owner and were confirmed by the wallet in this pass.</param>
public readonly record struct ReconcileOutcome(bool Changed, int Added, int Claimed);

/// <summary>
/// The rules of the saved receive-address list, on the list alone: no daemon, no storage. What
/// the daemon said arrives as <c>verdicts</c> — address → the wallet's own answer to "is this
/// yours?" (true, false, or null when it could not say).
/// <list type="bullet">
/// <item>A row is filed under a wallet's NAME, the way the miner's remembered payout address is
///       (<see cref="Mining.MinerPayoutMemory"/>). A name can be given to a different wallet
///       later; a key cannot. So a name alone never shows a row: the wallet's answer does.</item>
/// <item>A row with no owner is given one only by a wallet that answers "mine".</item>
/// <item>A row filed under a wallet that answers "not mine" loses its owner: a wallet removed
///       and made again under the same name has other keys.</item>
/// <item>A row never loses its label by a rule here. A row no wallet owns is kept as it is.</item>
/// </list>
/// </summary>
public static class ReceiveListRules
{
    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.Ordinal);

    /// <summary>The owner is known to be gone: the node listed its wallets, the list is plainly
    /// this node's (it holds the active wallet), and the row's wallet is not on it.</summary>
    private static bool OwnerIsGone(SavedReceiveAddress row, string wallet, IReadOnlySet<string>? onDisk) =>
        row.Wallet is not null && !Same(row.Wallet, wallet) && onDisk is not null && onDisk.Contains(wallet) && !onDisk.Contains(row.Wallet);

    /// <summary>The addresses <paramref name="wallet"/> has to be asked about: its own rows, the
    /// rows nobody owns, and the rows of wallets that are no longer on the node. A row of another
    /// wallet that still exists is not this wallet's business.</summary>
    public static IReadOnlyList<string> AddressesToCheck(IEnumerable<SavedReceiveAddress> list, string wallet, IReadOnlySet<string>? onDisk)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ask = new List<string>();
        foreach (var row in list)
        {
            if (string.IsNullOrWhiteSpace(row.Address)) continue;
            var concerns = row.Wallet is null || Same(row.Wallet, wallet) || OwnerIsGone(row, wallet, onDisk);
            if (concerns && seen.Add(row.Address)) ask.Add(row.Address);
        }
        return ask;
    }

    /// <summary>
    /// Brings <paramref name="list"/> into line with what <paramref name="wallet"/> answered, and
    /// with the addresses it listed as its own (<paramref name="fromWallet"/>, null when it was
    /// not asked to list any).
    /// </summary>
    public static ReconcileOutcome Apply(
        List<SavedReceiveAddress> list, string wallet, IReadOnlyDictionary<string, bool?> verdicts,
        IReadOnlySet<string>? onDisk, IEnumerable<AddressBookEntry>? fromWallet)
    {
        var changed = false;
        var claimed = 0;

        // A wallet that is no longer on the node cannot own anything. Its rows are kept, unowned:
        // if the wallet was only renamed, it gets them back by answering for them.
        foreach (var row in list.Where(r => OwnerIsGone(r, wallet, onDisk)))
        {
            row.Wallet = null;
            changed = true;
        }

        foreach (var row in list.ToList())
        {
            // A row with no address is nobody's: there is nothing to ask a wallet about.
            var verdict = string.IsNullOrWhiteSpace(row.Address) ? (bool?)false : verdicts.GetValueOrDefault(row.Address);
            if (row.Wallet is null && verdict == true)
            {
                var before = list.Count;
                if (!Claim(list, row, wallet)) continue;
                changed = true;
                if (list.Count == before) claimed++;        // a row the wallet did not list before; a folded-in duplicate is not news
            }
            else if (Same(row.Wallet, wallet) && verdict == false)
            {
                // Filed under this name, and the wallet of this name says it is not its own:
                // it belonged to an earlier wallet of the same name. It must not be offered.
                row.Wallet = null;
                changed = true;
            }
        }

        var added = 0;
        var offered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in fromWallet ?? [])
        {
            var address = (entry.Address ?? "").Trim();
            if (address.Length == 0 || !offered.Add(address)) continue;
            if (Find(list, wallet, address) is not null) continue;            // already listed: the label saved here stands
            if (verdicts.GetValueOrDefault(address) != true) continue;         // listed by the wallet but not confirmed as its own
            list.Add(new SavedReceiveAddress { Address = address, Label = (entry.Label ?? "").Trim(), Wallet = wallet });
            added++;
            changed = true;
        }

        return new ReconcileOutcome(changed, added, claimed);
    }

    /// <summary>Gives an unowned row to <paramref name="wallet"/>. True when the list changed.</summary>
    private static bool Claim(List<SavedReceiveAddress> list, SavedReceiveAddress row, string wallet)
    {
        var listed = Find(list, wallet, row.Address);
        if (listed is null)
        {
            row.Wallet = wallet;
            return true;
        }
        // The wallet already lists this address. One row is enough when nothing is lost by it.
        if (row.Label.Length == 0 || Same(row.Label, listed.Label))
        {
            list.Remove(row);
            return true;
        }
        if (listed.Label.Length == 0)
        {
            listed.Label = row.Label;
            list.Remove(row);
            return true;
        }
        return false;   // two different labels for one address: the unowned row is kept for the user to see
    }

    /// <summary>The row filed under <paramref name="wallet"/> for <paramref name="address"/>, or null.</summary>
    public static SavedReceiveAddress? Find(IEnumerable<SavedReceiveAddress> list, string wallet, string address) =>
        list.FirstOrDefault(r => Same(r.Wallet, wallet) && Same(r.Address, address));

    /// <summary>Files a newly made address under <paramref name="wallet"/>, first in the list.
    /// True when the list changed (false when the wallet already lists it).</summary>
    public static bool AddNew(List<SavedReceiveAddress> list, string wallet, string address, string label)
    {
        if (Find(list, wallet, address) is not null) return false;
        list.Insert(0, new SavedReceiveAddress { Address = address, Label = label, Wallet = wallet });
        return true;
    }

    /// <summary>Removes every row filed under <paramref name="wallet"/>. Returns how many.</summary>
    public static int RemoveWallet(List<SavedReceiveAddress> list, string wallet) =>
        list.RemoveAll(r => Same(r.Wallet, wallet));

    /// <summary>The rows no wallet owns.</summary>
    public static IEnumerable<SavedReceiveAddress> Unowned(IEnumerable<SavedReceiveAddress> list) =>
        list.Where(r => r.Wallet is null);

    /// <summary>
    /// What <paramref name="wallet"/> may be shown of <paramref name="list"/>: its own rows that it
    /// confirmed in this pass, and counts of the rest. A row is never shown on the strength of the
    /// name it is filed under.
    /// </summary>
    public static ReceiveAddressList View(
        IReadOnlyList<SavedReceiveAddress> list, string wallet, IReadOnlyDictionary<string, bool?> verdicts, ReconcileOutcome outcome)
    {
        var own = list.Where(r => Same(r.Wallet, wallet)).ToList();
        var confirmed = own.Where(r => verdicts.GetValueOrDefault(r.Address) == true)
            .Select(r => new SavedReceiveAddress { Address = r.Address, Label = r.Label, Wallet = r.Wallet })
            .ToList();
        return new ReceiveAddressList(wallet, confirmed, own.Count - confirmed.Count, Unowned(list).Count(), outcome.Added, outcome.Claimed);
    }
}
