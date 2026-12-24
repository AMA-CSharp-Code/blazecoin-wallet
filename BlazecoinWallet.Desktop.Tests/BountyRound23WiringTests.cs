using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Core.Services.Receive;
using BlazecoinWallet.Core.Services.Storage;
using BlazecoinWallet.Core.Services.Wallets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace BlazecoinWallet.Desktop.Tests;

/// <summary>
/// The service registrations MauiProgram makes for the saved receive-address list and for wallet
/// removal (bug-bounty round twenty-three, 2026-12-23), repeated here line for line and built by
/// the real container with its checks on. MauiProgram itself is not compiled by a test project;
/// this shows that those lines, as written, give a page a wallet manager that knows the node's
/// wallet folders and drops a removed wallet's saved addresses, and that nothing registered as a
/// singleton holds the WebView's storage (which lives in the page's scope).
/// </summary>
public sealed class BountyRound23WiringTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(AppContext.BaseDirectory, "r23-wiring-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>Stands in for the scoped IJSRuntime the real store is built on.</summary>
    private sealed class PageScope
    {
        public MemoryStore Storage { get; } = new();
    }

    private sealed class ScopedStore(PageScope scope) : IKeyValueStore
    {
        public Task<string?> GetAsync(string key) => scope.Storage.GetAsync(key);
        public Task SetAsync(string key, string value) => scope.Storage.SetAsync(key, value);
        public Task RemoveAsync(string key) => scope.Storage.RemoveAsync(key);
    }

    private ServiceProvider Build(ModelNode node, IWalletContext wallets)
    {
        var config = Substitute.For<IConfiguration>();
        config["Blazecoind:RpcUrl"].Returns("http://127.0.0.1:1");      // read by the wallet folders only, never dialled: the node here is in memory
        config["Blazecoind:DataDir"].Returns(_dataDir);
        var notice = new WalletSwitchNotice();
        var rpc = node.Rpc(wallets, notice);

        var services = new ServiceCollection();
        // What MauiProgram already had.
        services.AddSingleton(config);
        services.AddSingleton(wallets);
        services.AddSingleton<IWalletSwitchNotice>(notice);
        services.AddSingleton(rpc);
        services.AddSingleton<IWalletRpc>(sp => sp.GetRequiredService<BlazecoindRpcService>());
        services.AddScoped<PageScope>();
        services.AddTransient<IKeyValueStore, ScopedStore>();
        // Not in MauiProgram: "the platform default data folder" is replaced by a folder that does
        // not exist, so nothing here, right or wrong, can come to look in this machine's real one.
        services.AddSingleton<Func<string>>(() => Path.Combine(_dataDir, "no-default-here"));

        // The lines added on 2026-12-23, as they stand in MauiProgram.
        services.AddSingleton<INodeLogPathRpc>(sp => sp.GetRequiredService<BlazecoindRpcService>());
        services.AddSingleton<IWalletDirectory, DaemonWalletDirectory>();
        services.AddSingleton<IWalletFolders, WalletFolders>();
        services.AddTransient<IWalletManager, WalletManager>();
        services.AddSingleton<IReceiveListRpc>(sp => sp.GetRequiredService<BlazecoindRpcService>());
        services.AddTransient<IReceiveAddressStore, ReceiveAddressStore>();
        services.AddTransient<IReceiveAddressBook, ReceiveAddressBook>();
        services.AddTransient<IUnclaimedReceiveAddresses, UnclaimedReceiveAddresses>();
        services.AddTransient<IRemovedWalletCleanup, RemovedWalletReceiveAddresses>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    [Fact]
    public async Task A_page_gets_a_wallet_manager_that_deletes_under_the_windows_data_folder_and_drops_the_wallets_saved_addresses()
    {
        var node = new ModelNode();
        node.Add("Primary", 10, loaded: true);
        var savings = node.Add("Savings", 120, loaded: true);
        var address = savings.Mint("holiday");
        Directory.CreateDirectory(Path.Combine(_dataDir, "Savings"));
        File.WriteAllText(Path.Combine(_dataDir, "Savings", "wallet.dat"), "not a real wallet");
        var wallets = new TestWalletContext("Savings");

        using var provider = Build(node, wallets);
        using var page = provider.CreateScope();
        var book = page.ServiceProvider.GetRequiredService<IReceiveAddressBook>();
        Assert.Equal(new[] { address }, (await book.SyncFromWalletAsync("Savings")).Addresses.Select(a => a.Address));
        var storage = page.ServiceProvider.GetRequiredService<PageScope>().Storage;
        Assert.Contains(address, storage.Data[ReceiveAddressStore.Key]);

        var manager = page.ServiceProvider.GetRequiredService<IWalletManager>();
        Assert.Equal(WalletOpResult.ActiveReassigned, await manager.RemoveAsync("Savings"));

        Assert.False(Directory.Exists(Path.Combine(_dataDir, "Savings")));
        Assert.Equal("[]", storage.Data[ReceiveAddressStore.Key]);
        Assert.Equal("Primary", wallets.Active);
        Assert.Empty(await page.ServiceProvider.GetRequiredService<IUnclaimedReceiveAddresses>().ListAsync());
    }

    [Fact]
    public void The_storage_backed_services_cannot_be_taken_from_outside_a_page()
    {
        // The WebView's storage belongs to the page's scope: a wallet manager taken from the root
        // would hold a store with no page behind it. The container refuses, which is why
        // IWalletManager is transient and resolved by the page.
        using var provider = Build(new ModelNode(), new TestWalletContext(null));

        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IWalletManager>());
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IReceiveAddressBook>());
        Assert.NotNull(provider.GetRequiredService<IWalletFolders>());              // no storage behind these: singletons
        Assert.NotNull(provider.GetRequiredService<IWalletDirectory>());
    }
}
