using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Blazecoin.AtomicSwap;

/// <summary>
/// The swap journal on disk: one JSON file per swap in one folder. A save writes a new file,
/// flushes it to the disk, and only then puts it in place of the old one, so a crash leaves
/// either the old entry or the new one, never half of one. Nothing is ever deleted: a finished
/// swap stays as its record. The folder holds private keys and secrets: it is part of the
/// wallet's backup, and a swap's coins cannot be recovered from the wallet seed without it.
/// </summary>
public sealed class FileSwapJournal : ISwapJournal
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _folder;

    public FileSwapJournal(string folder)
    {
        _folder = folder;
        Directory.CreateDirectory(folder);
    }

    public IReadOnlyList<string> ListIds() =>
        Directory.EnumerateFiles(_folder, "*.swap.json").Select(f => Path.GetFileName(f)[..^".swap.json".Length]).Order().ToList();

    public SwapEntry? Load(string id)
    {
        var path = PathOf(id);
        return File.Exists(path) ? JsonSerializer.Deserialize<SwapEntry>(File.ReadAllText(path, Encoding.UTF8), Json) : null;
    }

    public void Save(SwapEntry entry)
    {
        var path = PathOf(entry.Record.Id);
        var temp = path + ".new";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(JsonSerializer.SerializeToUtf8Bytes(entry, Json));
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    public IDisposable? TryOwn(string id)
    {
        try
        {
            // An exclusive handle is released by the operating system when the process dies, so a
            // crash never leaves a swap locked.
            return new FileStream(PathOf(id) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private string PathOf(string id)
    {
        if (id.Length == 0 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new ArgumentException("A swap id is letters, digits and dashes.", nameof(id));
        return Path.Combine(_folder, id + ".swap.json");
    }
}
