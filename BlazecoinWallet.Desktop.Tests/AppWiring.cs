using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Maui.Services;
using BlazecoinWallet.Maui.Services.Ownership;
using Microsoft.Extensions.Configuration;
using NSubstitute;

namespace BlazecoinWallet.Desktop.Tests;

/// <summary>
/// One wallet window's real wiring towards the daemon, as MauiProgram builds it: RpcCredentials
/// (cookie from the datadir, or rpcuser/rpcpassword) -> RpcAuthHandler -> the gate -> HttpClient ->
/// BlazecoindRpcService, plus the real DaemonOwnership and DaemonProcessManager. The datadir and
/// the folder for owner records are ALWAYS throwaway folders made here (or handed in by a test
/// that plays two windows of one user): the real ones on this machine are never read or written.
/// By default the operating system is asked for real who owns a port and what a process is.
/// </summary>
internal sealed class AppWiring : IDisposable
{
    private readonly bool _ownsDataDir;
    private readonly bool _ownsRecordDir;

    public string DataDir { get; }
    public string RecordDir { get; }
    public IConfiguration Config { get; }
    public TestWalletContext Wallets { get; } = new(null);
    public WalletSwitchNotice Notice { get; } = new();
    public RpcCredentials Credentials { get; }
    public DaemonEndpoint Endpoint { get; }
    public DaemonGate Gate { get; }
    public DaemonOwnerRecordStore Records { get; }
    public CountingProbe Probe { get; } = new();
    public WireCounter Wire { get; } = new();
    public IHttpClientFactory ClientFactory { get; }
    public DaemonOwnership Ownership { get; }
    public BlazecoindRpcService Rpc { get; }
    public ListLogger<DaemonProcessManager> Log { get; } = new();
    public ListLogger<DaemonOwnership> OwnershipLog { get; } = new();
    public DaemonProcessManager Daemon { get; }

    public AppWiring(
        string rpcUrl,
        string? cookie,
        string rpcUser = "",
        string rpcPassword = "",
        string externalDaemon = "",
        string exePath = "",
        string? dataDir = null,
        string? recordDir = null,
        IListeningPortInspector? ports = null,
        IProcessInspector? processes = null,
        TimeSpan? lockWait = null,
        TimeProvider? clock = null)
    {
        _ownsDataDir = dataDir is null;
        _ownsRecordDir = recordDir is null;
        DataDir = dataDir ?? NewFolder("r23-datadir-");
        RecordDir = recordDir ?? NewFolder("r23-records-");
        if (cookie is not null) File.WriteAllText(Path.Combine(DataDir, ".cookie"), cookie);

        Config = Substitute.For<IConfiguration>();
        Config["Blazecoind:RpcUrl"].Returns(rpcUrl);
        Config["Blazecoind:RpcUser"].Returns(rpcUser);
        Config["Blazecoind:RpcPassword"].Returns(rpcPassword);
        Config["Blazecoind:DataDir"].Returns(DataDir);
        Config["Blazecoind:ExePath"].Returns(exePath);
        Config[DaemonOwnership.ExternalDaemonKey].Returns(externalDaemon);

        Credentials = new RpcCredentials(Config);
        Endpoint = DaemonEndpoint.FromConfig(Config);
        Gate = new DaemonGate(Endpoint);
        Records = new DaemonOwnerRecordStore(RecordDir);
        Ownership = new DaemonOwnership(Config, Endpoint, Gate, Records,
            processes ?? new SystemProcessInspector(), ports ?? ListeningPortInspectors.ForThisPlatform(), Credentials,
            new FileDaemonLaunchLock(RecordDir, lockWait ?? TimeSpan.FromSeconds(90)), Probe, OwnershipLog, clock);

        // RpcAuthHandler (the gate) -> a counter of what was handed on towards the wire -> the app's transport.
        Wire.InnerHandler = DaemonAccess.NewTransport();
        var client = new HttpClient(new RpcAuthHandler(Credentials, Gate) { InnerHandler = Wire })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        // The factory hands this client out under the RPC service's own name ONLY. It used to
        // answer any name, so a service asking under another name (and so, in the app, getting
        // a client with no gate) would have gone unnoticed here (review of 2026-12-23).
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(call =>
            call.Arg<string>() == BlazecoindRpcService.HttpClientName
                ? client
                : throw new InvalidOperationException($"no HttpClient is registered here under \"{call.Arg<string>()}\""));

        ClientFactory = factory;

        Rpc = new BlazecoindRpcService(Config, Wallets, factory, Notice);
        Daemon = new DaemonProcessManager(Rpc, Config, Ownership, Log);
    }

    public void WriteCookie(string cookie) => File.WriteAllText(Path.Combine(DataDir, ".cookie"), cookie);

    public static string Basic(string userColonPassword) =>
        "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes(userColonPassword));

    public static string NewFolder(string prefix)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public void Dispose()
    {
        // A stand-in node this window launched is ended here, by its own id, whatever the test did.
        FakeNode.Kill(DataDir);
        if (_ownsDataDir) try { Directory.Delete(DataDir, recursive: true); } catch { /* best effort */ }
        if (_ownsRecordDir) try { Directory.Delete(RecordDir, recursive: true); } catch { /* best effort */ }
    }
}

/// <summary>
/// The stand-in for blazecoind (FakeDaemon\): a real process the wallet's own launch code starts
/// from Blazecoind:ExePath, which really listens on a loopback port the test picked (never
/// 55413). It is told what to do through a file in its datadir and writes down what it was sent.
/// </summary>
internal static class FakeNode
{
    public sealed record Request(string Method, string? Authorization, string Body);

    /// <summary>FakeDaemon.exe, built beside this test project.</summary>
    public static string Exe
    {
        get
        {
            // ...\BlazecoinWallet.Desktop.Tests\bin\<Configuration>\net10.0\
            var bin = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
            var configuration = bin.Parent!.Name;
            var project = bin.Parent.Parent!.Parent!.FullName;
            var name = OperatingSystem.IsWindows() ? "FakeDaemon.exe" : "FakeDaemon";
            var exe = Path.Combine(project, "FakeDaemon", "bin", configuration, bin.Name, name);
            Assert.True(File.Exists(exe), "the stand-in node was not built: " + exe);
            return exe;
        }
    }

    public static void Configure(string dataDir, int port, string? cookie, int bindDelayMs = 0, string onBindFail = "exit") =>
        File.WriteAllText(Path.Combine(dataDir, "fake-daemon.json"), JsonSerializer.Serialize(new { port, bindDelayMs, onBindFail, cookie }));

    public static int? Pid(string dataDir)
    {
        var file = Path.Combine(dataDir, "fake-daemon.pid");
        return File.Exists(file) && int.TryParse(File.ReadAllText(file), out var pid) ? pid : null;
    }

    public static bool BindFailed(string dataDir) => File.Exists(Path.Combine(dataDir, "fake-daemon.bindfailed"));

    public static IReadOnlyList<Request> Requests(string dataDir)
    {
        var file = Path.Combine(dataDir, "fake-daemon.requests.log");
        if (!File.Exists(file)) return [];
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<Request>(line, options)!).ToList();
    }

    /// <summary>Ends the stand-in node of this datadir if it is running. Only ever a process
    /// this test run started: the id comes from the file the stand-in wrote there itself.</summary>
    public static void Kill(string dataDir)
    {
        if (Pid(dataDir) is not { } pid) return;
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.ProcessName.Contains("FakeDaemon", StringComparison.OrdinalIgnoreCase)) return;
            process.Kill();
            process.WaitForExit(5000);
        }
        catch { /* already gone */ }
    }

    public static async Task WaitUntilAsync(Func<bool> condition, string what, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "timed out waiting for " + what);
            await Task.Delay(50);
        }
    }
}

/// <summary>
/// Loopback ports for the tests that must name a port before anything listens on it (the node's
/// address is configuration, read before the node starts). They used to be taken by binding port
/// 0, closing it and using the number, which any other program could be handed in between by the
/// system (review of 2026-12-23). These come from a band BELOW the range the system hands out by
/// itself (49152 and up), never 55413, each number given out once per run, a different stretch of
/// the band per test process, and checked free at the moment of handing out.
/// </summary>
internal static class TestPorts
{
    private const int First = 21000, Last = 39999, Stretch = 400;
    private static int _given = -1;

    public static int Next()
    {
        var start = First + Environment.ProcessId % ((Last - First + 1) / Stretch) * Stretch;
        for (var tries = 0; tries < Stretch; tries++)
        {
            var port = start + Interlocked.Increment(ref _given) % Stretch;
            try
            {
                var probe = new TcpListener(IPAddress.Loopback, port);
                probe.Start();
                probe.Stop();
                return port;
            }
            catch (SocketException) { /* in use: the next one */ }
        }
        throw new InvalidOperationException("no free test port");
    }
}

/// <summary>A test that asks Windows' own table who owns a port. Elsewhere it is reported as
/// skipped, with the reason, instead of passing without having run.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public const string PortTable = "asks the operating system which process owns a port; only the Windows table is exercised here";
    public WindowsFactAttribute(string because = PortTable) { if (!OperatingSystem.IsWindows()) Skip = "Windows only: " + because; }
}

/// <summary>The same, for a theory.</summary>
public sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute(string because = WindowsFactAttribute.PortTable) { if (!OperatingSystem.IsWindows()) Skip = "Windows only: " + because; }
}

/// <summary>A port inspector a test scripts: who listens on the port, or null for "cannot tell".</summary>
internal sealed class ScriptedPorts : IListeningPortInspector
{
    private volatile IReadOnlyList<PortListener>? _listeners = [];
    private int _asked;

    public IReadOnlyList<PortListener>? Listeners { get => _listeners; set => _listeners = value; }
    public bool CanInspect => true;   // an inspector that is there; null from it is "cannot tell right now"
    public int Asked => Volatile.Read(ref _asked);

    public Task<IReadOnlyList<PortListener>?> ListenersOnAsync(int port)
    {
        Interlocked.Increment(ref _asked);
        return Task.FromResult(Listeners);
    }

    public void OwnedBy(int pid, string address = "127.0.0.1") => Listeners = [new PortListener(pid, IPAddress.Parse(address))];
}

/// <summary>
/// The app's own connect-and-close probe, for addresses on THIS computer only. For any other
/// address it answers "nothing accepts" without connecting: no test makes a connection that
/// leaves the machine (review of 2026-12-23). It counts what it was asked either way.
/// </summary>
internal sealed class CountingProbe : ITcpProbe
{
    private readonly TcpProbe _real = new();
    private int _asked, _offMachine;

    public int Asked => Volatile.Read(ref _asked);
    public int AskedOffMachine => Volatile.Read(ref _offMachine);

    public Task<bool> AcceptsAsync(string host, int port)
    {
        Interlocked.Increment(ref _asked);
        if (new DaemonEndpoint(host, port).IsOnThisComputer) return _real.AcceptsAsync(host, port);
        Interlocked.Increment(ref _offMachine);
        return Task.FromResult(false);
    }
}

/// <summary>
/// Sits just below the gate and counts the requests handed on towards the wire. "Nothing was
/// sent" is then a fact read off this counter the moment the call returns, with no waiting to
/// see whether something arrives at a listener (review of 2026-12-23).
/// </summary>
internal sealed class WireCounter : DelegatingHandler
{
    private int _sent;
    public int Sent => Volatile.Read(ref _sent);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _sent);
        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>For a page test whose node is never lost: there is nothing to re-establish.</summary>
internal sealed class NoRecovery : IDaemonRecovery
{
    public Task RecoverAsync() => Task.CompletedTask;
    public bool NodeExpected => true;
}

/// <summary>A process inspector a test scripts: the processes that "exist", by id.</summary>
internal sealed class ScriptedProcesses : IProcessInspector
{
    private readonly object _lock = new();
    private readonly Dictionary<int, ProcessFacts> _running = new();
    private readonly HashSet<int> _dead = [];

    public void Running(int pid, DateTime? startedUtc, string? imagePath)
    {
        lock (_lock) _running[pid] = new ProcessFacts(pid, startedUtc, imagePath, () => Alive(pid));
    }

    public void Dies(int pid)
    {
        lock (_lock) _dead.Add(pid);
    }

    public bool Alive(int pid)
    {
        lock (_lock) return _running.ContainsKey(pid) && !_dead.Contains(pid);
    }

    public ProcessFacts? Find(int pid)
    {
        lock (_lock) return _dead.Contains(pid) ? null : _running.GetValueOrDefault(pid);
    }
}

/// <summary>A claim a test scripts.</summary>
internal sealed class ScriptedClaim(ClaimCheck answer) : IDaemonClaim
{
    public ClaimCheck Answer { get; set; } = answer;
    public int Asked { get; private set; }

    public Task<ClaimCheck> CheckAsync()
    {
        Asked++;
        return Task.FromResult(Answer);
    }
}

/// <summary>The gate and the claims answer asynchronously (asking who holds a port can take a
/// moment on some platforms). In these tests every answer is ready at once, so a test may read
/// it in one step; an exception comes out as itself.</summary>
internal static class Synchronously
{
    public static DaemonPass Admit(this IDaemonGate gate, Uri? requestUri) => gate.AdmitAsync(requestUri).GetAwaiter().GetResult();
    public static ClaimCheck Check(this IDaemonClaim claim) => claim.CheckAsync().GetAwaiter().GetResult();

    /// <summary>A launch reported without a look before it: a ticket that holds no lock.</summary>
    public static DaemonLaunchTicket NoTicket(string? daemonExe = null) => new(null, daemonExe, null);
}
