using System.Text.Json;

namespace BlazecoinWallet.Maui.Services.Ownership;

/// <summary>What a wallet window writes down when it launches a node, so a second window of the
/// same user can tell that the node on the port is the wallet's: which process, started when,
/// for which port and data folder. The record proves nothing by itself; every field is checked
/// against the live process (<see cref="DaemonAdoption"/>) and the port's owner.</summary>
public sealed record DaemonOwnerRecord(int Pid, long StartedUtcTicks, int Port, string DataDir);

public interface IDaemonOwnerRecordStore
{
    /// <summary>The record for <paramref name="port"/>, or null when there is none that can be read.</summary>
    DaemonOwnerRecord? Read(int port);

    void Write(DaemonOwnerRecord record);

    /// <summary>Removes the record for that port if it is still this one (another window may
    /// have launched a newer node since and written its own).</summary>
    void Remove(DaemonOwnerRecord record);
}

/// <summary>One small file per port in a folder of the user's own. Who this keeps out: another
/// user of the computer, and a program of this user running with fewer rights, neither of which
/// can write there, so neither can plant a record pointing at a process of its own. A program
/// running as this user with this user's full rights can write it (and can read the wallet
/// files and the RPC cookie directly): no record, and nothing else in the wallet, defends
/// against that.</summary>
public sealed class DaemonOwnerRecordStore(string? directory) : IDaemonOwnerRecordStore
{
    private const int MaxBytes = 4096;

    /// <summary>The per-user folder: %LOCALAPPDATA%\BlazecoinWalletV2 on Windows,
    /// ~/Library/Application Support/BlazecoinWalletV2 on a Mac. Null when the platform names no
    /// such folder; the store then keeps nothing.
    /// <para>On a Mac the folder is named from the home folder, as the node's own data folder is
    /// (DaemonPaths): Mac Catalyst answers "local application data" with the user's DOCUMENTS
    /// folder, so the record turned up in Finder among the user's papers, and would be copied to
    /// iCloud where Documents is kept there (first Mac run, 2026-12-23). No released version
    /// wrote one there.</para></summary>
    public static string? DefaultDirectory() =>
        DefaultDirectory(OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst(), Environment.GetFolderPath);

    internal static string? DefaultDirectory(bool onAMac, Func<Environment.SpecialFolder, string> folder)
    {
        var root = onAMac ? UnderLibrary(folder(Environment.SpecialFolder.UserProfile)) : folder(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root) ? null : Path.Combine(root, "BlazecoinWalletV2");
    }

    private static string UnderLibrary(string home) =>
        string.IsNullOrEmpty(home) || !Path.IsPathFullyQualified(home) ? "" : Path.Combine(home, "Library", "Application Support");

    private string? FileFor(int port) => directory is null ? null : Path.Combine(directory, $"node-owner-{port}.json");

    /// <summary>Makes the folder if it is not there; on Unix for this user only.</summary>
    internal static void EnsureDirectory(string directory)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public DaemonOwnerRecord? Read(int port)
    {
        var file = FileFor(port);
        try
        {
            if (file is null || !File.Exists(file)) return null;
            DaemonOwnerRecord? record = null;
            if (new FileInfo(file).Length <= MaxBytes)
            {
                try { record = JsonSerializer.Deserialize<DaemonOwnerRecord>(File.ReadAllText(file)); }
                catch (JsonException) { /* not a record */ }
            }
            if (record is not null && record.Port == port && record.Pid > 0 && !string.IsNullOrEmpty(record.DataDir)) return record;
            File.Delete(file);   // unreadable, or about another port: it can never be used
            return null;
        }
        catch
        {
            return null;
        }
    }

    public void Write(DaemonOwnerRecord record)
    {
        var file = FileFor(record.Port);
        if (file is null) return;
        try
        {
            EnsureDirectory(directory!);

            // Written beside and moved into place, so a reader never sees half a record.
            var temp = file + "." + Environment.ProcessId + ".tmp";
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options))
                JsonSerializer.Serialize(stream, record);
            File.Move(temp, file, overwrite: true);
        }
        catch
        {
            // Best effort: without a record a second window is refused, which is the safe side.
        }
    }

    public void Remove(DaemonOwnerRecord record)
    {
        try
        {
            var file = FileFor(record.Port);
            if (file is not null && Read(record.Port) == record) File.Delete(file);
        }
        catch { /* best effort */ }
    }
}
