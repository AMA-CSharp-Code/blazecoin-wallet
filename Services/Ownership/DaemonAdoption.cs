namespace BlazecoinWallet.Maui.Services.Ownership;

public enum AdoptionVerdict
{
    /// <summary>The record describes a live node of this wallet's. (Who owns the port is asked separately.)</summary>
    Ours,
    /// <summary>The process it names is gone, or its id now belongs to another process: the record is rubbish.</summary>
    Stale,
    /// <summary>The process is there but is not shown to be this wallet's node.</summary>
    NotOurs,
}

/// <summary>The rule for trusting an owner record: every field against the live process. Pure,
/// so each way of being wrong has its own test.</summary>
public static class DaemonAdoption
{
    /// <summary>The start time is read twice, by two windows; on some platforms the two
    /// readings of one process differ by a fraction of a second.</summary>
    public static readonly TimeSpan StartTimeSlack = TimeSpan.FromSeconds(2);

    /// <param name="live">The process with the record's id now, or null if there is none.</param>
    /// <param name="daemonExe">The node program THIS window would launch.</param>
    /// <param name="dataDir">The data folder THIS window reads its RPC cookie from.</param>
    public static (AdoptionVerdict Verdict, string Why) Judge(DaemonOwnerRecord record, ProcessFacts? live, string? daemonExe, string dataDir)
    {
        if (live is null) return (AdoptionVerdict.Stale, "the process it names is no longer running");
        if (live.StartedUtc is not { } started || live.ImagePath is null)
            return (AdoptionVerdict.NotOurs, "the process it names cannot be examined");
        if ((started - new DateTime(record.StartedUtcTicks, DateTimeKind.Utc)).Duration() > StartTimeSlack)
            return (AdoptionVerdict.Stale, "its process id now belongs to a process started at another time");
        if (daemonExe is null)
            return (AdoptionVerdict.NotOurs, "this wallet has no blazecoind of its own to compare the process with");
        if (!SamePath(live.ImagePath, daemonExe))
            return (AdoptionVerdict.NotOurs, "the process it names is not this wallet's blazecoind");
        if (!SamePath(record.DataDir, dataDir))
            return (AdoptionVerdict.NotOurs, "it is for another data folder");
        return (AdoptionVerdict.Ours, "the process it names is this wallet's blazecoind, started when the record says");
    }

    /// <summary>True when <paramref name="live"/> is the very process the record was written
    /// for: it is running and was started when the record says. (Whether it is this wallet's
    /// node is <see cref="Judge"/>'s question.) False when the start time cannot be read: an old
    /// record's id can come to belong to a process of the system's, and that is not a node to
    /// wait for.</summary>
    public static bool IsTheRecordedProcess(DaemonOwnerRecord record, ProcessFacts? live) =>
        live?.StartedUtc is { } started
        && (started - new DateTime(record.StartedUtcTicks, DateTimeKind.Utc)).Duration() <= StartTimeSlack;

    internal static bool SamePath(string a, string b)
    {
        // Windows and macOS file systems do not tell upper case from lower.
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        try { return string.Equals(Normal(a), Normal(b), comparison); }
        catch { return false; }
    }

    private static string Normal(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
