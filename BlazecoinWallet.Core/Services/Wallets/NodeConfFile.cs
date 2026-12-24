using System.Text;

namespace BlazecoinWallet.Core.Services.Wallets;

/// <summary>A setting found in the node's conf: the line as written, and the file it is in.</summary>
public sealed record NodeConfSetting(string Line, string File);

/// <summary>
/// Reads the node's own configuration file in a data folder, to see whether it sets one option.
/// Its one use is a refusal (review of 2026-12-23: Remove assumed the wallets are under the data
/// folder, which <c>walletdir=</c> changes), so it errs towards finding the option: any section,
/// any network prefix (<c>main.walletdir</c>), any case, and the files named by
/// <c>includeconf</c> (one level, as the node reads them).
/// <para>It runs on the window's own thread, in the middle of Remove, so it reads only what a
/// conf can sensibly be (second review of 2026-12-23): a file of at most
/// <see cref="MaxBytes"/>, and an included file only when it is a plain file of this computer.
/// One that is enormous, on another computer or a device is not opened; it is reported as a conf
/// that could not be read, which is a refusal.</para>
/// </summary>
public static class NodeConfFile
{
    public const string FileName = "blazecoin.conf";

    /// <summary>Far more than any conf holds; little enough to read at once.</summary>
    public const int MaxBytes = 1024 * 1024;

    private const string Include = "includeconf";

    /// <summary>The first line that sets <paramref name="option"/>, or null when none does or
    /// there is no conf. A conf that exists and cannot be read as one throws
    /// (<see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>): not having been
    /// able to look is not "it is not set".</summary>
    public static NodeConfSetting? Find(string dataDir, string option)
    {
        var main = Path.Combine(dataDir, FileName);
        if (!File.Exists(main)) return null;

        var included = new List<string>();
        if (FindIn(main, option, included) is { } found) return found;
        foreach (var name in included)
        {
            var file = PlainLocalFile(name, dataDir);
            if (File.Exists(file) && FindIn(file, option, null) is { } inInclude) return inInclude;
        }
        return null;
    }

    // The node resolves a relative includeconf against the data folder. Anything that is not a
    // plain path on a disk of this computer is refused BEFORE the file system is asked about it:
    // a share on another computer can take a long time to say no, and a device never ends.
    private static string PlainLocalFile(string name, string dataDir)
    {
        string? file = null;
        try { file = Path.GetFullPath(name, dataDir); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { /* not a path */ }

        // "\\server\share", "//server/share", and the device forms "\\.\NUL" and "\\?\C:\..."
        // (which is also what a bare device name such as NUL or CON resolves to on Windows).
        static bool Remote(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);
        if (file is null || Remote(name) || Remote(file) || !Path.IsPathFullyQualified(file) || IsDeviceName(file))
            throw new IOException($"{Include}={name} does not name a plain file on this computer");
        return file;
    }

    // Windows' reserved names (CON, NUL, COM1 ...), with or without an extension, open a device
    // wherever the path says they are. Which of them a given Windows version still treats so
    // varies; none of them is a conf.
    private static bool IsDeviceName(string file)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var name = Path.GetFileName(file);
        var dot = name.IndexOf('.');
        name = (dot < 0 ? name : name[..dot]).TrimEnd(' ', ':').ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) && char.IsDigit(name[3]));
    }

    private static NodeConfSetting? FindIn(string file, string option, List<string>? includes)
    {
        foreach (var raw in ReadLines(file))
        {
            var hash = raw.IndexOf('#');
            var line = (hash < 0 ? raw : raw[..hash]).Trim();
            if (line.Length == 0 || line[0] == '[') continue;

            var equals = line.IndexOf('=');
            var name = (equals < 0 ? line : line[..equals]).Trim();
            if (Names(name, option)) return new NodeConfSetting(line, file);
            if (includes is not null && equals >= 0 && Names(name, Include))
            {
                var value = line[(equals + 1)..].Trim();
                if (value.Length > 0) includes.Add(value);
            }
        }
        return null;
    }

    // Never more than MaxBytes are read, whatever the file's length claims to be.
    private static string[] ReadLines(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buffer = new byte[MaxBytes + 1];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = stream.Read(buffer, read, buffer.Length - read);
            if (n == 0) break;
            read += n;
        }
        if (read > MaxBytes)
            throw new IOException($"{Path.GetFileName(file)} is too large to be a node conf (over {MaxBytes / 1024} KB)");
        return Encoding.UTF8.GetString(buffer, 0, read).Split('\n');
    }

    // "walletdir", or with a network in front of it: "main.walletdir".
    private static bool Names(string name, string option) =>
        name.Equals(option, StringComparison.OrdinalIgnoreCase) || name.EndsWith("." + option, StringComparison.OrdinalIgnoreCase);
}
