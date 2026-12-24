using System.Diagnostics;
using System.Globalization;
using System.Net;

namespace BlazecoinWallet.Maui.Services.Ownership;

/// <summary>macOS and Linux: asks <c>lsof</c>, which is part of the system, for the listening
/// TCP sockets on one port, in its machine-readable form (<c>-F pn</c>). Without root it lists
/// this user's processes only, which is why <see cref="PortOwnership"/> wants a listener of the
/// wallet's own node on the very address the wallet connects to, not merely "no stranger seen".
/// Anything unexpected (a line it cannot read, a slow answer) is "not known".
/// <para>Running a program takes a moment, so it is run on a pool thread and awaited, never on
/// the thread that asks (review of 2026-12-23), and one answer serves every request of the next
/// <see cref="MaxAge"/>. No older answer is ever given out (second review of 2026-12-23: answers
/// were kept for up to twenty seconds, long enough to go on saying "ours" for a port the
/// wallet's node had closed on its way out and another program had taken). A request that finds
/// the answer too old waits for a new look instead; a look that fails is "not known".</para></summary>
public sealed class LsofListeningPortInspector : IListeningPortInspector
{
    /// <summary>How old an answer may be, counted from when its look was STARTED.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(2);

    private static readonly string[] Locations = ["/usr/sbin/lsof", "/usr/bin/lsof"];

    private readonly Func<int, string?> _run;
    private readonly TimeProvider _clock;
    private readonly object _lock = new();
    private readonly Dictionary<int, Known> _known = new();

    private sealed class Known
    {
        public IReadOnlyList<PortListener>? Listeners;     // the last look's answer; null if it failed
        public long AskedAt;
        public Task<IReadOnlyList<PortListener>?>? Looking;
    }

    /// <summary>True when this computer has an lsof to ask.</summary>
    public static bool IsInstalled => Locations.Any(File.Exists);

    public LsofListeningPortInspector() : this(Run) { }

    /// <param name="run">Returns lsof's output for a port, or null if it could not be had.</param>
    public LsofListeningPortInspector(Func<int, string?> run, TimeProvider? clock = null)
    {
        _run = run;
        _clock = clock ?? TimeProvider.System;
    }

    public bool CanInspect => true;

    public Task<IReadOnlyList<PortListener>?> ListenersOnAsync(int port)
    {
        lock (_lock)
        {
            if (!_known.TryGetValue(port, out var known)) _known[port] = known = new Known();
            if (known.Listeners is not null && _clock.GetElapsedTime(known.AskedAt) <= MaxAge)
                return Task.FromResult<IReadOnlyList<PortListener>?>(known.Listeners);

            // Too old, or none: a look on a pool thread, shared by everyone who asks meanwhile.
            if (known.Looking is { IsCompleted: false } underWay) return underWay;
            return known.Looking = Task.Run(() =>
            {
                var askedAt = _clock.GetTimestamp();
                IReadOnlyList<PortListener>? answer;
                try { answer = _run(port) is { } output ? Parse(output, port) : null; }
                catch { answer = null; }
                lock (_lock) { known.Listeners = answer; known.AskedAt = askedAt; }
                return answer;
            });
        }
    }

    /// <summary>Reads <c>-F pn</c> output: a <c>p</c> line names a process, each <c>n</c> line
    /// after it one of that process's sockets ("127.0.0.1:55413", "[::1]:55413", "*:55413").</summary>
    public static IReadOnlyList<PortListener>? Parse(string output, int port)
    {
        var found = new List<PortListener>();
        int? pid = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length < 2) continue;
            if (line[0] == 'p')
            {
                if (!int.TryParse(line.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var p)) return null;
                pid = p;
            }
            else if (line[0] == 'n')
            {
                if (pid is null) return null;
                var name = line[1..];
                var colon = name.LastIndexOf(':');
                if (colon <= 0 || !int.TryParse(name.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var linePort)) return null;
                if (linePort != port) continue;
                var host = name[..colon];
                IPAddress? address;
                if (host == "*") address = IPAddress.Any;
                else if (!IPAddress.TryParse(host.Trim('[', ']'), out address)) return null;
                found.Add(new PortListener(pid.Value, address));
            }
        }
        return found;
    }

    private static string? Run(int port)
    {
        var lsof = Locations.FirstOrDefault(File.Exists);
        if (lsof is null) return null;
        var start = new ProcessStartInfo(lsof) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("-nP");
        start.ArgumentList.Add("-iTCP:" + port.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("-sTCP:LISTEN");
        start.ArgumentList.Add("-Fpn");
        using var process = Process.Start(start);
        if (process is null) return null;
        var reading = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(3000))
        {
            try { process.Kill(); } catch { /* already gone */ }
            return null;
        }
        if (!reading.Wait(1000)) return null;
        var output = reading.Result;
        // lsof exits 1 when nothing matched; with no output that means "nobody listens".
        if (process.ExitCode == 0) return output;
        return process.ExitCode == 1 && string.IsNullOrWhiteSpace(output) ? "" : null;
    }
}
