using System.Text.Json;
using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Core.Services.AddressBook;
using BlazecoinWallet.Core.Services.Receive;
using BlazecoinWallet.Core.Services.Storage;

namespace BlazecoinWallet.Core.Tests;

/// <summary>
/// A node with several wallets, as the saved receive-address list sees it: which addresses each
/// wallet owns, which labelled receive addresses each lists, and which wallets are in the wallet
/// directory. Every call is recorded with the wallet it named.
/// </summary>
internal sealed class FakeReceiveNode : IReceiveListRpc
{
    public sealed record Call(string Method, string Wallet, string? Address = null, string? Label = null);

    private readonly Dictionary<string, HashSet<string>> _keys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<AddressBookEntry>> _labelled = new(StringComparer.Ordinal);

    public List<Call> Calls { get; } = [];
    /// <summary>What <c>listwalletdir</c> answers; null = the call fails.</summary>
    public List<string>? OnDisk { get; set; } = [];
    /// <summary>Addresses the node cannot answer for (the ownership answer is null).</summary>
    public HashSet<string> CannotSay { get; } = new(StringComparer.Ordinal);
    /// <summary>The node answers no ownership question at all.</summary>
    public bool Silent { get; set; }
    public Exception? SetLabelFails { get; set; }
    public Exception? ListLabelledFails { get; set; }
    /// <summary>Runs before each ownership answer - a test uses it to change something mid-pass.</summary>
    public Func<string, Task>? BeforeOwnershipAnswer { get; set; }

    /// <summary>A wallet in the wallet directory that owns <paramref name="addresses"/>.</summary>
    public FakeReceiveNode Wallet(string name, params string[] addresses)
    {
        _keys[name] = new HashSet<string>(addresses, StringComparer.Ordinal);
        _labelled.TryAdd(name, []);
        if (OnDisk is not null && !OnDisk.Contains(name)) OnDisk.Add(name);
        return this;
    }

    /// <summary>A labelled receive address the wallet lists (and owns, unless <paramref name="owned"/> is false).</summary>
    public FakeReceiveNode Lists(string wallet, string address, string label, bool owned = true)
    {
        _labelled[wallet].Add(new AddressBookEntry { Address = address, Label = label });
        if (owned) _keys[wallet].Add(address.Trim());
        return this;
    }

    public IEnumerable<Call> Of(string method) => Calls.Where(c => c.Method == method);

    public async Task<bool?> OwnsAddressAsync(string wallet, string address, CancellationToken ct = default)
    {
        Calls.Add(new Call("getaddressinfo", wallet, address));
        if (BeforeOwnershipAnswer is { } before) await before(address);
        if (Silent || CannotSay.Contains(address) || !_keys.TryGetValue(wallet, out var keys)) return null;
        return keys.Contains(address);
    }

    public Task<List<AddressBookEntry>> ListLabelledAddressesInAsync(string wallet, CancellationToken ct = default)
    {
        Calls.Add(new Call("listlabelled", wallet));
        if (ListLabelledFails is { } fails) throw fails;
        if (!_labelled.TryGetValue(wallet, out var listed)) throw new WalletNotLoadedException(wallet);
        return Task.FromResult(listed.Select(e => new AddressBookEntry { Address = e.Address, Label = e.Label }).ToList());
    }

    public Task SetLabelInAsync(string wallet, string address, string label, CancellationToken ct = default)
    {
        Calls.Add(new Call("setlabel", wallet, address, label));
        if (SetLabelFails is { } fails) throw fails;
        return Task.CompletedTask;
    }

    public Task<List<string>> ListWalletDirAsync()
    {
        Calls.Add(new Call("listwalletdir", ""));
        return OnDisk is null ? throw new HttpRequestException("the node is not answering") : Task.FromResult(OnDisk.ToList());
    }
}

/// <summary>The WebView's localStorage, counting writes and able to be slow about them.</summary>
internal sealed class CountingStore : IKeyValueStore
{
    public readonly Dictionary<string, string> Data = new();
    public int Writes { get; private set; }
    public List<string> Written { get; } = [];
    public TimeSpan WriteDelay { get; set; }

    public Task<string?> GetAsync(string key) => Task.FromResult(Data.TryGetValue(key, out var v) ? v : null);

    public async Task SetAsync(string key, string value)
    {
        if (WriteDelay > TimeSpan.Zero) await Task.Delay(WriteDelay);
        Data[key] = value;
        Written.Add(value);
        Writes++;
    }

    public Task RemoveAsync(string key) { Data.Remove(key); return Task.CompletedTask; }

    /// <summary>The saved receive list as released versions wrote it: label and address, no wallet.</summary>
    public CountingStore WithOldList(params (string Label, string Address)[] rows)
    {
        Data[ReceiveAddressStore.Key] = JsonSerializer.Serialize(rows.Select(r => new { r.Label, r.Address }));
        return this;
    }

    public CountingStore WithList(params (string Label, string Address, string? Wallet)[] rows)
    {
        Data[ReceiveAddressStore.Key] = JsonSerializer.Serialize(
            rows.Select(r => new SavedReceiveAddress { Label = r.Label, Address = r.Address, Wallet = r.Wallet }));
        return this;
    }

    public string? Json => Data.TryGetValue(ReceiveAddressStore.Key, out var v) ? v : null;

    /// <summary>The saved list as it is now: (label, address, wallet or null).</summary>
    public List<(string Label, string Address, string? Wallet)> Saved()
    {
        if (Json is not { } json) return [];
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray().Select(e => (
            e.GetProperty("Label").GetString() ?? "",
            e.GetProperty("Address").GetString() ?? "",
            e.TryGetProperty("Wallet", out var w) ? w.GetString() : null)).ToList();
    }
}
