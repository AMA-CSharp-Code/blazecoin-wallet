namespace BlazecoinWallet.Core.Services.Wallets;

/// <summary>Default <see cref="IWalletManager"/>. Logic is a faithful extraction
/// of the wallet load/unload/remove code that used to live in Dashboard.razor.</summary>
public sealed class WalletManager : IWalletManager
{
    private readonly IWalletRpc _rpc;
    private readonly IWalletContext _ctx;
    private readonly IWalletSwitchNotice? _switchNotice;
    private readonly IWalletFolders? _folders;
    private readonly IRemovedWalletCleanup? _cleanup;

    /// <param name="switchNotice">Told when unloading or removing the active wallet moves the window
    /// to another one (bug-bounty report 2026-11-20). Null only where nothing shows a notice.</param>
    /// <param name="folders">The wallet folders of the node this window talks to. Without it nothing
    /// can be removed: there is no default place to delete from (see <see cref="RemoveAsync"/>).</param>
    /// <param name="cleanup">What else the app keeps for a wallet, dropped once its folder is gone
    /// (the saved receive addresses). Null where nothing is kept.</param>
    public WalletManager(IWalletRpc rpc, IWalletContext ctx, IWalletSwitchNotice? switchNotice = null,
        IWalletFolders? folders = null, IRemovedWalletCleanup? cleanup = null)
    {
        _rpc = rpc;
        _ctx = ctx;
        _switchNotice = switchNotice;
        _folders = folders;
        _cleanup = cleanup;
    }

    // The auto-loaded default wallet (conf `wallet=Primary`). Removing it would
    // break daemon startup, so Remove is refused for it.
    private const string ProtectedWallet = "Primary";

    public bool IsProtected(string name) =>
        string.Equals(name, ProtectedWallet, StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<string>> ListLoadedAsync() => await _rpc.ListWalletsAsync();

    public async Task<IReadOnlyList<string>> ListOnDiskAsync() => await _rpc.ListWalletDirAsync();

    public async Task ActivateAsync(string name)
    {
        try
        {
            var loaded = await _rpc.ListWalletsAsync();
            if (!loaded.Contains(name))
                await _rpc.LoadWalletAsync(name);
            _ctx.SetActive(name);
        }
        catch (RpcException ex) when (ex.Code == -4) // already loaded — just switch
        {
            _ctx.SetActive(name);
        }
    }

    public async Task<WalletOpResult> UnloadAsync(string name)
    {
        var wasActive = name == _ctx.Active;
        try
        {
            await _rpc.UnloadWalletAsync(name);
        }
        catch (RpcException ex) when (ex.Code == -18) // already not loaded
        {
            return WalletOpResult.AlreadyUnloaded;
        }

        if (wasActive)
        {
            await ReassignActiveAsync(name);
            return WalletOpResult.ActiveReassigned;
        }
        return WalletOpResult.Completed;
    }

    public async Task<WalletOpResult> RemoveAsync(string name)
    {
        if (string.IsNullOrEmpty(name) || IsProtected(name))
            throw new InvalidOperationException($"\"{name}\" cannot be removed.");

        // The folder is found and checked BEFORE anything is unloaded, and the node must list the
        // wallet among its own: a removal that cannot be completed is not started. The folder used
        // to be looked for under the platform's default data folder whatever node the window had
        // been started for (found in the triage of bug-bounty round 23, 2026-12-23), so a window
        // on a second node could delete a same-named wallet of the first.
        if (_folders is null)
            throw new InvalidOperationException("This window was not told where its node keeps its wallets, so nothing was removed.");
        await _folders.FindAsync(name);
        if (!(await _rpc.ListWalletDirAsync()).Contains(name))
            throw new InvalidOperationException($"The node does not list \"{name}\" among the wallets in its wallet directory, so nothing was removed.");

        var wasActive = name == _ctx.Active;

        // Unload first so the daemon releases its file locks; otherwise the
        // directory delete fails (files in use).
        var loaded = await _rpc.ListWalletsAsync();
        if (loaded.Contains(name))
        {
            try { await _rpc.UnloadWalletAsync(name); }
            catch (RpcException ex) when (ex.Code == -18) { /* already unloaded */ }
        }

        await _folders.DeleteAsync(name);

        // The keys are gone: whatever else was kept for this wallet goes with them. After the
        // delete, never before it — a removal that failed must not have cost the user anything.
        // Best effort: the wallet IS removed whatever happens here, and what was kept for it is
        // unusable without it (a saved address is only ever offered after its wallet confirms it).
        if (_cleanup is not null)
        {
            try { await _cleanup.ForgetWalletAsync(name); }
            catch (Exception) { /* the window still has to move off the removed wallet below */ }
        }

        if (wasActive)
        {
            await ReassignActiveAsync(name);
            return WalletOpResult.ActiveReassigned;
        }
        return WalletOpResult.Completed;
    }

    /// <summary>After the active wallet goes away, point the context at another
    /// loaded wallet (or null if none remain).</summary>
    /// <remarks>The user asked for the wallet to go, not for the window to move to another one:
    /// which wallet it lands on is the app's choice, so it is announced like the switch a failed
    /// read makes, and nothing that changes a wallet runs until the notice is acknowledged
    /// (bug-bounty report 2026-11-20: this path raised no notice, so a new passphrase or a fresh
    /// address could go to the wallet the window had moved to). Raised BEFORE the context moves,
    /// as there: whatever sees the new wallet also sees the notice.</remarks>
    private async Task ReassignActiveAsync(string from)
    {
        var loaded = await _rpc.ListWalletsAsync();
        var next = loaded.FirstOrDefault();
        if (!string.IsNullOrEmpty(next)) _switchNotice?.Record(from, next);
        _ctx.SetActive(next);
    }
}
