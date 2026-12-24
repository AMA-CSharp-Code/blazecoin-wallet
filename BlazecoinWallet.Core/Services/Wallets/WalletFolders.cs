namespace BlazecoinWallet.Core.Services.Wallets;

/// <summary>The wallet folders on disk of the node this window talks to: finding one, and deleting it.</summary>
public interface IWalletFolders
{
    /// <summary>The full path of the folder of <paramref name="walletName"/>, checked to be what
    /// a delete may be aimed at. Changes nothing. Throws, with a message fit to show, when it is not.</summary>
    Task<string> FindAsync(string walletName, CancellationToken ct = default);

    /// <summary>Deletes the folder of <paramref name="walletName"/>, after finding and checking it
    /// afresh: the checks are made at the moment of deleting, not carried over from an earlier look.</summary>
    Task DeleteAsync(string walletName, CancellationToken ct = default);
}

/// <summary>
/// The irreversible half of removing a wallet, with every check it needs in one place. A folder is
/// deleted only when all of these hold:
/// <list type="bullet">
/// <item>the name is one plain folder name — no separator, no <c>..</c>, nothing the file system
///       would quietly turn into another name (a trailing dot or space on Windows);</item>
/// <item>the folder is a direct child of the node's wallet directory
///       (<see cref="IWalletDirectory"/>), under exactly the wallet's name;</item>
/// <item>it is a real folder, not a link to one somewhere else;</item>
/// <item>it holds a <c>wallet.dat</c>.</item>
/// </list>
/// </summary>
public sealed class WalletFolders : IWalletFolders
{
    private const string WalletFile = "wallet.dat";

    private readonly IWalletDirectory _directory;

    public WalletFolders(IWalletDirectory directory) => _directory = directory ?? throw new ArgumentNullException(nameof(directory));

    public async Task<string> FindAsync(string walletName, CancellationToken ct = default)
    {
        RequirePlainName(walletName);
        var walletsDir = PathRules.Normalise(await _directory.ResolveAsync(ct));
        if (!Directory.Exists(walletsDir))
            throw new DirectoryNotFoundException($"Wallet directory not found: {walletsDir}");

        var folder = Path.GetFullPath(Path.Combine(walletsDir, walletName));
        RequireWalletFolderOf(walletsDir, walletName, folder);
        return folder;
    }

    public async Task DeleteAsync(string walletName, CancellationToken ct = default)
        => Directory.Delete(await FindAsync(walletName, ct), recursive: true);

    private static void RequirePlainName(string walletName)
    {
        if (string.IsNullOrWhiteSpace(walletName)
            || walletName.Contains('/') || walletName.Contains('\\') || walletName.Contains("..")
            || walletName == "."
            || walletName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || walletName != walletName.Trim() || walletName.EndsWith('.')
            || Path.IsPathRooted(walletName))
            throw new InvalidOperationException("Unsafe wallet name.");
    }

    /// <summary>Throws unless <paramref name="folder"/> is the folder of the wallet
    /// <paramref name="walletName"/> directly inside <paramref name="walletsDir"/>. Its own check,
    /// not a consequence of the name being plain: each of the two refuses on its own.</summary>
    public static void RequireWalletFolderOf(string walletsDir, string walletName, string folder)
    {
        var full = Path.GetFullPath(folder);
        walletsDir = PathRules.Normalise(walletsDir);
        // Inside the wallet directory, one level down, under the wallet's own name — said three
        // ways on purpose: by the path's parent, by its last part, and by what the directory lists.
        if (!PathRules.Same(Path.GetDirectoryName(full), walletsDir)
            || !string.Equals(Path.GetFileName(full), walletName, StringComparison.Ordinal))
            throw new InvalidOperationException($"\"{walletName}\" is not a folder of this node's wallet directory; not deleting.");

        if (!Directory.Exists(full))
            throw new DirectoryNotFoundException($"Wallet folder not found: {full}");
        var listed = Directory.EnumerateDirectories(walletsDir, walletName, SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName).ToList();
        if (!listed.Contains(walletName, StringComparer.Ordinal))
            throw new InvalidOperationException($"\"{walletName}\" is not the name of a folder in this node's wallet directory; not deleting.");

        if (new DirectoryInfo(full).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"\"{walletName}\" is a link to another folder, not a wallet folder; not deleting.");
        if (!File.Exists(Path.Combine(full, WalletFile)))
            throw new InvalidOperationException(
                $"\"{walletName}\" doesn't look like a wallet folder (no wallet.dat); not deleting.");
    }
}
