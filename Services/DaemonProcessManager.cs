using System.Diagnostics;
using System.Runtime.InteropServices;
using BlazecoinWallet.Core.Services;          // INodeRpc
using BlazecoinWallet.Maui.Services.Ownership;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BlazecoinWallet.Maui.Services;

/// <summary>Default <see cref="IDaemonProcessManager"/>: starts the wallet's node and stops
/// it again. Whether something already on the RPC port may be used, and whether the node it
/// started is what answers there, is not decided here: that is
/// <see cref="IDaemonOwnership"/>'s one job, and this class does what it says (bug-bounty
/// report 2026-12-23: the check that used to sit here asked the listener what it was, sent it
/// the RPC credential to do so, and stopped nothing when the answer was wrong).</summary>
public sealed class DaemonProcessManager : IDaemonProcessManager
{
    private readonly INodeRpc _node;
    private readonly IConfiguration _config;
    private readonly IDaemonOwnership _ownership;
    private readonly ILogger<DaemonProcessManager>? _log;
    private readonly object _flightLock = new();
    private Task? _flight;                 // the look-and-launch under way, if any
    private Process? _proc;                // the node this window launched
    private DaemonLaunchTicket? _launch;   // and the ticket it was launched under

    // Read off the process itself, never a flag that some later look could clear (second review
    // of 2026-12-23: a second Retry beside the first "found" the node the first had just launched
    // and set the flag to false, so the node was left running when the wallet closed).
    public bool WeStartedIt => _proc is { } launched && !HasExited(launched);

    public DaemonProcessManager(INodeRpc node, IConfiguration config, IDaemonOwnership ownership, ILogger<DaemonProcessManager>? log = null)
    {
        _node = node;
        _config = config;
        _ownership = ownership;
        _log = log;
    }

    // One look-and-launch at a time in a window (second review of 2026-12-23). The startup
    // screen and a page's Retry, or two Retries, can ask at the same moment; whoever asks while
    // one is under way is given that one, not a second beside it.
    public Task EnsureRunningAsync()
    {
        lock (_flightLock)
        {
            if (_flight is { IsCompleted: false } underWay) return underWay;
            return _flight = LookAndLaunchAsync();
        }
    }

    private async Task LookAndLaunchAsync()
    {
        // The node this window launched is still running (the startup screen's Retry): nothing
        // to start; have its hold on the port looked at afresh.
        if (_proc is { } running && _launch is { } under && !HasExited(running))
        {
            ReportLaunched(running, under);
            return;
        }

        var exe = ResolveExePath();
        var decision = await _ownership.BeforeLaunchAsync(exe);
        if (decision.Kind != DaemonStartKind.Launch)
        {
            if (decision.Kind == DaemonStartKind.Refuse) _log?.LogWarning("{Why}", decision.Why);
            else _log?.LogInformation("{Why}", decision.Why);
            return;
        }

        // Whatever happens below, the ticket is given up at the end: the next look must not wait
        // on a launch that is over.
        using var ticket = decision.Ticket ?? new DaemonLaunchTicket(null, exe, null);
        Launch(exe, ticket);
    }

    private void Launch(string? exe, DaemonLaunchTicket ticket)
    {
        if (exe is null)
        {
            // No bundled/configured daemon to launch (e.g. the dev box runs it from a
            // script, with --externaldaemon=1: the startup screen then waits for it to appear).
            _log?.LogInformation("No {Exe} configured or found beside the app — not auto-launching.", DaemonPaths.DaemonFileName);
            _ownership.NothingLaunched(ticket);
            return;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            var dataDir = _config["Blazecoind:DataDir"];
            if (!string.IsNullOrWhiteSpace(dataDir)) psi.ArgumentList.Add($"-datadir={dataDir}");

            // Provenance walks a coin's ancestry through FOREIGN transactions, which
            // getrawtransaction can only serve with a transaction index; without one the
            // Provenance page traces nothing past a coin's own wallet tx (first Mac run,
            // 2026-09-24: every received coin came back unreadable, and the shipped conf
            // template never set it). Core builds the index in the background from genesis
            // the first time — minutes on this chain. A conf that says txindex=0 loses to
            // this argument, deliberately: the wallet's features depend on it.
            psi.ArgumentList.Add("-txindex=1");

            // macOS/Linux parity with the Windows installer, which lays the default
            // blazecoin.conf into the datadir and never overwrites one that exists; the
            // bundle carries the same template as Resources/blazecoin.conf.example.
            if (!OperatingSystem.IsWindows()) EnsureDefaultConf(dataDir);

            var started = Process.Start(psi);
            if (started is null)
            {
                _ownership.NothingLaunched(ticket);
                return;
            }
            _proc = started;
            _launch = ticket;
            _log?.LogInformation("Launched blazecoind ({Exe}) — pid {Pid}.", exe, started.Id);
            ReportLaunched(started, ticket);
        }
        catch (Exception ex)
        {
            _log?.LogError(ex, "Failed to launch blazecoind ({Exe}).", exe);
            _ownership.NothingLaunched(ticket);
        }
    }

    // Hands the process this window started to the ownership part, which opens the gate once
    // that process, and no other, is what listens on the RPC port.
    private void ReportLaunched(Process daemon, DaemonLaunchTicket ticket)
    {
        DateTime? startedUtc = null;
        try { startedUtc = daemon.StartTime.ToUniversalTime(); } catch { /* not readable: no record is written */ }
        _ownership.Launched(ticket, daemon.Id, startedUtc, () => !HasExited(daemon));
    }

    private static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch { return true; }   // cannot tell is not "running"
    }

    public async Task StopIfOwnedAsync()
    {
        if (!WeStartedIt)
        {
            // A node this window launched that has already exited: only its record is left to take away.
            if (_proc is not null) _ownership.Stopped();
            return;
        }
        try { await StopLaunchedAsync(); }
        finally { if (_proc is null || HasExited(_proc)) _ownership.Stopped(); }
    }

    private async Task StopLaunchedAsync()
    {
        // 1. Graceful via RPC — flushes LevelDB cleanly. IMPORTANT: 'stop' is REJECTED
        //    while the daemon is loading the block index (RPC error -28); it only takes
        //    once the node is warmed.
        try { await _node.ExecuteNodeCommandAsync("stop"); }
        catch (Exception ex) { _log?.LogWarning(ex, "RPC stop failed/rejected (likely -28 warmup)."); }
        if (await WaitForExitAsync(TimeSpan.FromSeconds(12))) return;

        // 2. Still running — almost certainly mid-warmup, where RPC 'stop' can't reach it.
        //    A console CTRL_BREAK (Windows) or SIGTERM (macOS) triggers a GRACEFUL shutdown
        //    even during the load (the load loop checks ShutdownRequested()), so the node
        //    still flushes cleanly.
        var signalled = OperatingSystem.IsWindows() ? TrySendCtrlBreak() : TrySendSigTerm();
        if (signalled && await WaitForExitAsync(TimeSpan.FromSeconds(15))) return;

        // 3. Last resort — force-kill so we never orphan a daemon holding the datadir
        //    lock + ports. During warmup little is loaded, so next start just re-reads.
        try
        {
            _log?.LogInformation("Graceful stop + break signal didn't complete — terminating the daemon we started.");
            _proc?.Kill(entireProcessTree: true);
            await WaitForExitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) { _log?.LogWarning(ex, "Force-stopping blazecoind failed."); }
    }

    // Sends a console CTRL_BREAK to the daemon we launched — a graceful shutdown even mid
    // block-index load, unlike RPC 'stop'. The daemon has its own (hidden) console from
    // CreateNoWindow; we briefly attach to it, mute our own ctrl handler so the signal
    // doesn't quit the GUI too, then broadcast to that console. Windows-only.
    private bool TrySendCtrlBreak()
    {
        if (_proc is null || _proc.HasExited || !OperatingSystem.IsWindows()) return false;
        bool muted = false, attached = false;
        try
        {
            // Mute OUR ctrl handler FIRST, before touching any console. The mute is a
            // process-wide setting independent of which console is attached, so doing it
            // up front closes the window where a CTRL_BREAK could land between
            // AttachConsole and the mute and quit the GUI too.
            SetConsoleCtrlHandler(IntPtr.Zero, true);
            muted = true;

            FreeConsole();
            if (!AttachConsole((uint)_proc.Id)) return false;
            attached = true;

            // Group 0 = "every process sharing the calling process's console". The daemon
            // was launched with CreateNoWindow, so it owns a PRIVATE hidden console with
            // only itself in it; once we attach to that console, group 0 reaches the
            // daemon and nothing else. (Targeting its PID as an explicit process group
            // would require launching it with CREATE_NEW_PROCESS_GROUP, which .NET's
            // ProcessStartInfo can't request without a full CreateProcess P/Invoke — not
            // worth it when the private-console scoping already isolates the signal.)
            return GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT, 0);
        }
        catch (Exception ex) { _log?.LogWarning(ex, "CTRL_BREAK to blazecoind failed."); return false; }
        finally
        {
            if (attached) FreeConsole();
            if (muted) SetConsoleCtrlHandler(IntPtr.Zero, false); // restore our handler
        }
    }

    private const uint CTRL_BREAK_EVENT = 1;
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool FreeConsole();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(uint dwProcessId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetConsoleCtrlHandler(IntPtr HandlerRoutine, bool Add);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);

    // Unix twin of the CTRL_BREAK path (macOS / Mac Catalyst head, 2026-09-22): SIGTERM is
    // the daemon's graceful-stop signal and, like CTRL_BREAK, is honoured even mid
    // block-index load. Never reached on Windows.
    private bool TrySendSigTerm()
    {
        if (_proc is null || _proc.HasExited || OperatingSystem.IsWindows()) return false;
        try { return kill(_proc.Id, SIGTERM) == 0; }
        catch (Exception ex) { _log?.LogWarning(ex, "SIGTERM to blazecoind failed."); return false; }
    }

    private const int SIGTERM = 15;
    [DllImport("libc", SetLastError = true)] private static extern int kill(int pid, int sig);

    private async Task<bool> WaitForExitAsync(TimeSpan timeout)
    {
        if (_proc is null || _proc.HasExited) return true;
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            await _proc.WaitForExitAsync(cts.Token);
            return true;
        }
        catch { return _proc.HasExited; }
    }

    // Daemon executable path: explicit config wins; otherwise look where a bundled
    // install ships it (see the end of the method). Null → nothing to launch.
    // First run on macOS/Linux: copy the bundled conf template beside the node's data so the
    // node runs with the same defaults a Windows install gets (seed addnodes, fee floors,
    // dbcache, wallet=Primary autoload). Never touches an existing conf; best effort.
    private void EnsureDefaultConf(string? configuredDataDir)
    {
        try
        {
            var dir = string.IsNullOrWhiteSpace(configuredDataDir) ? DaemonPaths.DefaultDataDir() : configuredDataDir;
            var conf = Path.Combine(dir, "blazecoin.conf");
            if (File.Exists(conf)) return;
            var template = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources", "blazecoin.conf.example"));
            if (!File.Exists(template)) return;
            Directory.CreateDirectory(dir);
            File.Copy(template, conf);
            _log?.LogInformation("Laid the default blazecoin.conf into {Dir} (first run).", dir);
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Could not lay the default blazecoin.conf — the node runs on built-in defaults.");
        }
    }

    private string? ResolveExePath()
    {
        var configured = _config["Blazecoind:ExePath"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            // Only honour an absolute LOCAL path. Reject relative paths and UNC
            // (\\server\share) so a tampered/odd config can't point the launch at a
            // remote share or a path resolved relative to the working directory.
            if (!Path.IsPathFullyQualified(configured)
                || configured.StartsWith(@"\\", StringComparison.Ordinal)
                || configured.StartsWith("//", StringComparison.Ordinal))
            {
                _log?.LogWarning("Ignoring non-absolute/UNC Blazecoind:ExePath: {Path}", configured);
                return null;
            }
            if (File.Exists(configured)) return configured;
            // Configured path missing (e.g. a dev path baked into config running on a
            // user machine) — fall through to the bundled-daemon lookup instead of
            // silently refusing to launch anything.
            _log?.LogWarning("Configured Blazecoind:ExePath does not exist ({Path}) — falling back to the app directory.", configured);
        }

        // Bundled daemon: beside the app on Windows (the installer lays it there); inside
        // the .app on macOS, where AppContext.BaseDirectory is the managed-code folder
        // and installer/Build-MacRelease.sh puts the node in Contents/MacOS. The extra
        // candidates simply don't exist on Windows.
        var name = DaemonPaths.DaemonFileName;
        var baseDir = AppContext.BaseDirectory;
        foreach (var dir in new[] { baseDir, Path.Combine(baseDir, "..", "MacOS"), Path.Combine(baseDir, "..", "Resources") })
        {
            var candidate = Path.GetFullPath(Path.Combine(dir, name));
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
