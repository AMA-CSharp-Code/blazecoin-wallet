using Microsoft.Extensions.Configuration;

namespace BlazecoinWallet.Core.Services.Wallets;

/// <summary>The node's own word on where it is running.</summary>
public interface INodeLogPathRpc
{
    /// <summary>The full path of the node's debug log (<c>getrpcinfo</c> → <c>logpath</c>), which it
    /// keeps in its data folder. Null only when the node ANSWERED and named no log file; when it
    /// did not answer at all, this throws (review of 2026-12-23).</summary>
    Task<string?> GetLogPathAsync(CancellationToken ct = default);
}

/// <summary>Where the node THIS window talks to keeps its wallets.</summary>
public interface IWalletDirectory
{
    /// <summary>The folder that holds one sub-folder per wallet. Throws
    /// <see cref="InvalidOperationException"/>, with a message fit to show, when it cannot be
    /// established beyond doubt.</summary>
    Task<string> ResolveAsync(CancellationToken ct = default);
}

/// <summary>
/// The wallet directory of the node this window was started for. Remove used to look under the
/// platform's DEFAULT data folder whatever the window had been told (found in the triage of
/// bug-bounty round 23, 2026-12-23): a window started with <c>--datadir</c> for a second node
/// unloaded the wallet there and then deleted the folder of a same-named wallet under the default
/// data folder — another node's wallet, keys and all.
/// <list type="bullet">
/// <item>The data folder is the one the window was given (<c>Blazecoind:DataDir</c>, the same
///       setting the node is launched with and the RPC cookie is read from), else the platform
///       default (<see cref="DaemonPaths"/>).</item>
/// <item>The node has to be on this computer (a loopback RPC address): the folders of a node
///       somewhere else are not on this disk, whatever is here under the same name.</item>
/// <item>The node is asked where it writes its log. When it answers and that is a different
///       folder — or not a path of this computer at all — nothing is resolved: the window and
///       the node disagree about where the node lives, and a delete must not be aimed by a
///       guess. The node's answer is only ever a reason to refuse; the folder itself always
///       comes from what the window was started with, never from what a node says.</item>
/// <item>A node that does not answer that question (busy, starting, unreachable) has not agreed:
///       nothing is resolved. Only an answer that names no log file leaves the window's folder
///       standing unchecked (review of 2026-12-23: no answer used to count as no objection).</item>
/// <item>The node's conf in that data folder must not set <c>walletdir</c>: the node would then
///       list and load its wallets from there, and a folder of the same name under the data
///       folder would be some other, left-over wallet (review of 2026-12-23). Not seen from here:
///       a <c>-walletdir</c> given on the command line of a node started outside the wallet.</item>
/// <item>Inside the data folder the wallets are in <c>wallets</c> when that folder exists and in
///       the data folder itself otherwise — the node's own rule (<c>GetWalletDir</c>,
///       <c>src/wallet/walletutil.cpp</c>).</item>
/// </list>
/// </summary>
public sealed class DaemonWalletDirectory : IWalletDirectory
{
    public const string DataDirSetting = "Blazecoind:DataDir";
    public const string RpcUrlSetting = "Blazecoind:RpcUrl";
    public const string WalletsFolderName = "wallets";
    public const string WalletDirSettingName = "walletdir";

    private readonly IConfiguration _config;
    private readonly INodeLogPathRpc _node;
    private readonly Func<string> _defaultDataDir;

    /// <param name="defaultDataDir">The platform default; tests give a folder of their own.</param>
    public DaemonWalletDirectory(IConfiguration config, INodeLogPathRpc node, Func<string>? defaultDataDir = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _node = node ?? throw new ArgumentNullException(nameof(node));
        _defaultDataDir = defaultDataDir ?? DaemonPaths.DefaultDataDir;
    }

    public async Task<string> ResolveAsync(CancellationToken ct = default)
    {
        RequireNodeOnThisComputer();
        var dataDir = PathRules.Normalise(ConfiguredDataDir());
        RequireNoWalletDirSetting(dataDir);

        var logPath = await AskNodeWhereItLogsAsync(ct);
        if (!string.IsNullOrWhiteSpace(logPath))
        {
            var nodeDir = Path.IsPathFullyQualified(logPath)
                ? PathRules.Normalise(Path.GetDirectoryName(Path.GetFullPath(logPath)) ?? "")
                : null;     // a path of another kind of computer, or no real path: not this data folder either way
            if (!PathRules.Same(nodeDir, dataDir))
                throw new InvalidOperationException(
                    $"This window's node keeps its data in \"{nodeDir ?? logPath}\", but the window was started for \"{dataDir}\". " +
                    "Its wallet folders cannot be located safely from here, so nothing was done.");
        }

        var wallets = Path.Combine(dataDir, WalletsFolderName);
        return Directory.Exists(wallets) ? wallets : dataDir;
    }

    // No answer is not "no objection": the check below exists to stop a delete aimed at the
    // wrong node's folder, and a node that is busy or starting has not confirmed anything.
    private async Task<string?> AskNodeWhereItLogsAsync(CancellationToken ct)
    {
        try
        {
            return await _node.GetLogPathAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"This window's node did not answer when asked where it keeps its data ({ex.Message}), " +
                "so its wallet folders cannot be located safely from here and nothing was done. Try again once the node is up and not busy.", ex);
        }
    }

    private static void RequireNoWalletDirSetting(string dataDir)
    {
        NodeConfSetting? walletDir;
        try
        {
            walletDir = NodeConfFile.Find(dataDir, WalletDirSettingName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"The node's {NodeConfFile.FileName} in \"{dataDir}\" could not be read ({ex.Message}), so it is not known where the node keeps its wallets and nothing was done.", ex);
        }
        if (walletDir is not null)
            throw new InvalidOperationException(
                $"This window's node is told to keep its wallets somewhere else (\"{walletDir.Line}\" in {walletDir.File}). " +
                $"A folder under \"{dataDir}\" may not be the wallet the node has loaded, so nothing was done. " +
                "Unload the wallet here, then delete its folder by hand from the walletdir.");
    }

    // The same setting the RPC client reads; unset means the node on this computer.
    private void RequireNodeOnThisComputer()
    {
        var url = _config[RpcUrlSetting];
        if (string.IsNullOrWhiteSpace(url)) return;
        if (Uri.TryCreate(url, UriKind.Absolute, out var node) && node.IsLoopback) return;
        throw new InvalidOperationException(
            $"This window's node ({url}) is not on this computer, so its wallet folders cannot be reached from here and nothing was done.");
    }

    private string ConfiguredDataDir()
    {
        var configured = _config[DataDirSetting];
        return string.IsNullOrWhiteSpace(configured) ? _defaultDataDir() : configured;
    }
}

/// <summary>How two folder paths are compared: as full paths, without a trailing separator, and
/// without regard to case where the file system has none (Windows, macOS).</summary>
public static class PathRules
{
    public static string Normalise(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    public static bool Same(string? a, string? b) =>
        a is not null && b is not null &&
        string.Equals(a, b, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
}
