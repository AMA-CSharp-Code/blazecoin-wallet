using System.Net;
using System.Text.Json;
using AngleSharp.Dom;
using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Core.Services.Receive;
using BlazecoinWallet.Core.Services.Wallets;
using BlazecoinWallet.Maui;
using BlazecoinWallet.Maui.Components.Pages;
using Bunit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace BlazecoinWallet.Desktop.Tests;

/// <summary>Sits in front of the in-memory node and makes chosen calls fail the way a node that is
/// busy or gone does (HTTP 500, no JSON-RPC body), so "the daemon could not say" can be shown.</summary>
internal sealed class FaultyLine : DelegatingHandler
{
    /// <summary>(method, wallet) → true to fail the call.</summary>
    public Func<string, string, bool>? Fail { get; set; }

    /// <summary>(method, wallet) → a task the call waits for before it is passed on (null = no wait).</summary>
    public Func<string, string, Task?>? Hold { get; set; }

    public FaultyLine(HttpMessageHandler node) : base(node) { }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if ((Fail is not null || Hold is not null) && request.Content is not null)
        {
            var body = await request.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var method = doc.RootElement.GetProperty("method").GetString() ?? "";
            var path = request.RequestUri!.AbsolutePath;
            var wallet = path.StartsWith("/wallet/") ? Uri.UnescapeDataString(path["/wallet/".Length..]) : "";
            if (Hold?.Invoke(method, wallet) is { } held) await held;
            if (Fail?.Invoke(method, wallet) == true) return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("") };
        }
        return await base.SendAsync(request, ct);
    }
}

/// <summary>An active-wallet holder that can be moved WITHOUT telling anyone, to show what a page
/// does in the instant between the wallet changing and the page hearing of it.</summary>
internal sealed class QuietWalletContext(string? active) : IWalletContext
{
    public string? Active { get; private set; } = active;
    public event Action? Changed;
    public void SetActive(string? name) { Active = string.IsNullOrEmpty(name) ? null : name; Changed?.Invoke(); }
    public void MoveWithoutNotice(string? name) => Active = name;
}

/// <summary>
/// A node with two wallets, "Primary" and "Savings", each with its own keys; the WebView's
/// localStorage; and the app's real classes wired as MauiProgram wires them: BlazecoindRpcService,
/// ReceiveAddressService, ReceiveAddressBook over ReceiveAddressStore, and WalletManager with its
/// wallet folders in a throwaway data folder made here (the real one is never looked at).
/// The REAL Receive page (Components/Pages/Receive.razor, linked into this project) is rendered over them.
/// </summary>
internal sealed class ReceiveWorld : IDisposable
{
    public ModelNode Node { get; } = new();
    public FaultyLine Line { get; }
    public ModelNode.Wallet Primary { get; }
    public ModelNode.Wallet Savings { get; private set; }
    public QuietWalletContext Wallets { get; }
    public WalletSwitchNotice Notice { get; } = new();
    public BlazecoindRpcService Rpc { get; }
    public MemoryStore Storage { get; } = new();
    public string DataDir { get; }
    public WalletManager Manager { get; }
    /// <summary>Stands in for the address service when a test needs the node to hand back a chosen address.</summary>
    public IReceiveAddressService? AddressService { get; set; }
    private readonly List<Bunit.TestContext> _pages = [];

    public ReceiveWorld(string? active, bool savingsLoaded = true)
    {
        Primary = Node.Add("Primary", 10, loaded: true);
        Savings = Node.Add("Savings", 120, loaded: savingsLoaded);
        Wallets = new QuietWalletContext(active);
        Line = new FaultyLine(Node);

        DataDir = Path.Combine(AppContext.BaseDirectory, "r23-receive-" + Guid.NewGuid().ToString("N"));
        foreach (var wallet in new[] { "Primary", "Savings" })
        {
            Directory.CreateDirectory(Path.Combine(DataDir, wallet));
            File.WriteAllText(Path.Combine(DataDir, wallet, "wallet.dat"), "not a real wallet");
        }

        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(Line, disposeHandler: false));
        var config = Substitute.For<IConfiguration>();
        config["Blazecoind:RpcUrl"].Returns(ModelNode.Url);
        config["Blazecoind:DataDir"].Returns(DataDir);
        Rpc = new BlazecoindRpcService(config, Wallets, factory, Notice);
        // What the window was started with, as the wallet folders see it: a node on this computer
        // (the address is only read, never dialled) and the throwaway data folder. "The platform
        // default" is given as a folder that does not exist: nothing in these tests, right or wrong,
        // can come to look in the real data folder of this machine.
        var started = Substitute.For<IConfiguration>();
        started["Blazecoind:RpcUrl"].Returns("http://127.0.0.1:1");
        started["Blazecoind:DataDir"].Returns(DataDir);
        Manager = new WalletManager(Rpc, Wallets, Notice,
            new WalletFolders(new DaemonWalletDirectory(started, Rpc, () => Path.Combine(DataDir, "no-default-here"))),
            new RemovedWalletReceiveAddresses(new ReceiveAddressStore(Storage)));
    }

    /// <summary>A list as released versions saved it: label and address, no wallet.</summary>
    public void SaveOldList(params (string Label, string Address)[] rows) =>
        Storage.Data[ReceiveAddressStore.Key] = JsonSerializer.Serialize(rows.Select(r => new { r.Label, r.Address }));

    /// <summary>The saved list as it is now: (label, address, wallet or null).</summary>
    public List<(string Label, string Address, string? Wallet)> Saved()
    {
        if (!Storage.Data.TryGetValue(ReceiveAddressStore.Key, out var json)) return [];
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray().Select(e => (
            e.GetProperty("Label").GetString() ?? "",
            e.GetProperty("Address").GetString() ?? "",
            e.TryGetProperty("Wallet", out var w) ? w.GetString() : null)).ToList();
    }

    /// <summary>A different wallet under the name "Savings": other keys, an empty address book.</summary>
    public ModelNode.Wallet MakeSavingsAgain(bool loaded = true)
    {
        Node.Loaded.Remove("Savings");
        Savings = Node.Add("Savings", 200, loaded);
        return Savings;
    }

    /// <summary>Opens the Receive page afresh, as navigating to it does, and waits until it has
    /// finished checking the saved list with the wallet.</summary>
    public IRenderedComponent<Receive> OpenReceive()
    {
        var ctx = new Bunit.TestContext();
        _pages.Add(ctx);
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<INodeRpc>(Rpc);
        ctx.Services.AddSingleton<BlazecoinWallet.Maui.Services.Ownership.IDaemonRecovery>(new NoRecovery());   // the page's Retry asks for it
        ctx.Services.AddSingleton<IWalletContext>(Wallets);
        ctx.Services.AddSingleton(AddressService ?? new ReceiveAddressService(Rpc));
        var store = new ReceiveAddressStore(Storage);
        ctx.Services.AddSingleton<IReceiveAddressBook>(new ReceiveAddressBook(store, Rpc));
        ctx.Services.AddSingleton<IUnclaimedReceiveAddresses>(new UnclaimedReceiveAddresses(store));
        var page = ctx.RenderComponent<Receive>();
        Settle(page);
        return page;
    }

    public static void Settle(IRenderedComponent<Receive> page) =>
        page.WaitForState(() => page.FindAll(".receive-checking").Count == 0 && page.FindAll(".receive-content").Count == 1, TimeSpan.FromSeconds(10));

    public void Dispose()
    {
        foreach (var p in _pages) p.Dispose();
        try { Directory.Delete(DataDir, recursive: true); } catch { /* best effort */ }
    }
}

/// <summary>Reading and driving the Receive page.</summary>
internal static class ReceivePageExtensions
{
    public static List<string> Rows(this IRenderedComponent<Receive> page) =>
        page.FindAll("table.addr-table tbody tr td.mono").Select(td => td.TextContent.Trim()).ToList();

    public static List<string> Labels(this IRenderedComponent<Receive> page) =>
        page.FindAll("table.addr-table tbody tr input.label-input").Select(i => i.GetAttribute("value") ?? "").ToList();

    public static string WalletNamed(this IRenderedComponent<Receive> page) =>
        page.Find(".receive-wallet strong").TextContent;

    public static IElement GenerateButton(this IRenderedComponent<Receive> page) => page.Find(".gen-row button.btn-primary");
    public static IElement SyncButton(this IRenderedComponent<Receive> page) => page.Find(".gen-row button.btn-secondary");

    public static void Generate(this IRenderedComponent<Receive> page, int rowsAfter)
    {
        page.GenerateButton().Click();
        page.WaitForAssertion(() => Assert.Equal(rowsAfter, page.Rows().Count), TimeSpan.FromSeconds(10));
    }

    /// <summary>What ends up on the clipboard when <paramref name="click"/> runs (nothing = an empty list).</summary>
    public static List<string> Copied(Action click)
    {
        Clipboard.Copied.Clear();
        click();
        return Clipboard.Copied.ToList();
    }
}
