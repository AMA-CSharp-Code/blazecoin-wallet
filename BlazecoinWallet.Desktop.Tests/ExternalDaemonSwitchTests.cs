using System.Net;
using System.Net.Sockets;
using System.Text;
using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Maui.Services;
using BlazecoinWallet.Maui.Services.Ownership;
using Bunit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using static BlazecoinWallet.Desktop.Tests.LoopbackListener;

namespace BlazecoinWallet.Desktop.Tests;

/// <summary>
/// --externaldaemon=1: for someone who runs their own blazecoind outside the wallet. It is off
/// unless given, and when given the wallet uses whatever is listening, on the user's word, with
/// no pretence of checking it (bug-bounty report 2026-12-23: the check that was there asked the
/// listener what it was).
/// </summary>
public class ExternalDaemonSwitchTests
{
    private const string Cookie = "__cookie__:5f1c0de5ecre7c00k1e";

    private static (int, string) Node(Seen r) => r.Method switch
    {
        "getnetworkinfo" => Ok("{\"version\":2020100,\"subversion\":\"/Blazecoin:2.2.1/\",\"protocolversion\":70016,\"connections\":8}"),
        "listwallets" => Ok("[\"Primary\"]"),
        _ => Ok("null"),
    };

    [Theory]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("TRUE")]
    [InlineData("yes")]
    [InlineData("on")]
    [InlineData(" 1 ")]
    public void The_switch_is_on_only_for_a_plain_yes(string value) => Assert.True(DaemonOwnership.IsOn(value));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("false")]
    [InlineData("no")]
    [InlineData("off")]
    [InlineData("2")]
    [InlineData("maybe")]
    public void Anything_else_and_nothing_at_all_is_off(string? value) => Assert.False(DaemonOwnership.IsOn(value));

    [Theory]
    [InlineData("0")]
    [InlineData("false")]
    [InlineData("")]
    public async Task Switched_off_a_listener_the_wallet_did_not_start_is_refused(string value)
    {
        using var listener = new LoopbackListener(Node);
        using var app = new AppWiring(listener.Url, Cookie, externalDaemon: value);

        await app.Daemon.EnsureRunningAsync();

        await Assert.ThrowsAsync<DaemonNotOursException>(() => app.Rpc.GetNetworkInfoAsync());
        Assert.Empty(listener.Requests);
    }

    [Fact]
    public async Task Switched_on_the_wallet_talks_to_what_is_listening_and_sends_it_the_credential()
    {
        using var listener = new LoopbackListener(Node);
        using var app = new AppWiring(listener.Url, Cookie, externalDaemon: "1");

        await app.Daemon.EnsureRunningAsync();

        // No identity question is put to it: looking sends nothing.
        Assert.Empty(listener.Requests);
        Assert.False(app.Daemon.WeStartedIt);   // not the wallet's to stop
        Assert.Contains(app.Log.Lines, l => l.Level == LogLevel.Information && l.Message.Contains("on the user's word"));
        Assert.DoesNotContain(app.Log.Lines, l => l.Level == LogLevel.Warning);

        var info = await app.Rpc.GetNetworkInfoAsync();
        app.Wallets.SetActive("Primary");
        await app.Rpc.UnlockWalletAsync("correct horse battery staple", 60);

        Assert.Equal("/Blazecoin:2.2.1/", info!.SubVersion);
        Assert.All(listener.Requests, r => Assert.Equal(AppWiring.Basic(Cookie), r.Authorization));
        Assert.Contains("correct horse battery staple", Assert.Single(listener.Of("walletpassphrase")).Body);
        Assert.Null(app.Records.Read(listener.Port));   // it launched nothing, so it records nothing
    }

    [Fact]
    public void Switched_on_the_startup_screen_goes_to_the_wallet()
    {
        using var listener = new LoopbackListener(Node);
        using var app = new AppWiring(listener.Url, Cookie, externalDaemon: "1");
        using var ctx = new Bunit.TestContext();

        var screen = ForeignListenerTests.StartupScreen(ctx, app);
        screen.WaitForAssertion(() => Assert.NotEmpty(screen.FindAll("#app")), TimeSpan.FromSeconds(20));

        Assert.Equal("Primary", app.Wallets.Active);
        Assert.Equal(["getnetworkinfo", "listwallets"], listener.Requests.Select(r => r.Method));
    }

    [Fact]
    public async Task Switched_on_with_nothing_listening_and_no_blazecoind_to_start_the_wallet_waits_for_the_users_node()
    {
        var port = TestPorts.Next();
        using var app = new AppWiring($"http://127.0.0.1:{port}", Cookie, externalDaemon: "1");

        await app.Daemon.EnsureRunningAsync();

        // A plain refused connection, which the startup screen waits on; not a refusal by the wallet.
        var failure = await Assert.ThrowsAnyAsync<HttpRequestException>(() => app.Rpc.GetNetworkInfoAsync());
        Assert.IsNotType<DaemonNotOursException>(failure);
        Assert.IsNotType<DaemonNotReadyException>(failure);

        // The user's node comes up: it is used.
        const string body = "{\"result\":{\"version\":2020100,\"subversion\":\"/Blazecoin:2.2.1/\"},\"error\":null,\"id\":1}";
        using var node = new RawReplyListener($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n{body}", port);
        Assert.Equal("/Blazecoin:2.2.1/", (await app.Rpc.GetNetworkInfoAsync())!.SubVersion);
    }

    [Fact]
    public async Task Switched_on_a_node_address_on_another_computer_is_allowed_too()
    {
        // A documentation address. The wiring's probe makes no connection that leaves this
        // computer (it answers "nothing accepts" and counts), and no request is made here: what
        // is shown is that the gate is open for that address on the user's word.
        using var app = new AppWiring("http://192.0.2.10:18443", Cookie, externalDaemon: "1");

        await app.Daemon.EnsureRunningAsync();

        Assert.NotNull(app.Gate.Admit(new Uri("http://192.0.2.10:18443/")));
        Assert.Equal(1, app.Probe.AskedOffMachine);
        Assert.Equal(0, app.Wire.Sent);
    }

    // ---- the transport under the gate ----

    [Fact]
    public async Task A_reply_that_redirects_is_not_followed_so_no_request_body_goes_to_another_address()
    {
        // Even a node the user vouched for cannot send the wallet's next request, passphrase and all, elsewhere.
        using var elsewhere = new LoopbackListener(_ => Ok("null"));
        using var redirector = new RawReplyListener($"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:{elsewhere.Port}/\r\nContent-Length: 0\r\n\r\n");
        using var app = new AppWiring(redirector.Url, Cookie, externalDaemon: "1");
        await app.Daemon.EnsureRunningAsync();

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => app.Rpc.UnlockWalletAsync("correct horse battery staple", 60));

        Assert.Equal(1, redirector.Served);
        Assert.Empty(elsewhere.Requests);
    }

    [Fact]
    public void The_transport_follows_no_redirects_and_uses_no_proxy()
    {
        // The managed transport, by name. HttpClientHandler is a different handler on each platform: on a Mac
        // it is the system's own, which refuses "no proxy" outright, and the wallet did not start at all
        // (first Mac run, 2026-12-23). These tests run on plain .NET, where it never is that one, so the type
        // is what can be held here: the handler that takes both settings wherever the wallet runs.
        var transport = Assert.IsType<SocketsHttpHandler>(DaemonAccess.NewTransport());

        Assert.False(transport.AllowAutoRedirect);
        Assert.False(transport.UseProxy);
    }

    // ---- the app's own registration ----

    private static (ServiceProvider Services, string RecordDir) AppServices(string rpcUrl, string dataDir)
    {
        var config = Substitute.For<IConfiguration>();
        config["Blazecoind:RpcUrl"].Returns(rpcUrl);
        config["Blazecoind:DataDir"].Returns(dataDir);
        var recordDir = AppWiring.NewFolder("r23-di-records-");
        var services = new ServiceCollection();
        services.AddSingleton(config);
        services.AddDaemonAccess();
        // The two things replaced: the test must not write in the real per-user folder.
        services.AddSingleton<IDaemonOwnerRecordStore>(new DaemonOwnerRecordStore(recordDir));
        services.AddSingleton<IDaemonLaunchLock>(new FileDaemonLaunchLock(recordDir));
        // And the RPC service and process manager, as MauiProgram registers them beside it.
        services.AddSingleton<IWalletContext>(new TestWalletContext(null));
        services.AddSingleton<IWalletSwitchNotice>(new WalletSwitchNotice());
        services.AddSingleton<BlazecoindRpcService>();
        services.AddSingleton<INodeRpc>(sp => sp.GetRequiredService<BlazecoindRpcService>());
        services.AddSingleton<IDaemonProcessManager, DaemonProcessManager>();
        return (services.BuildServiceProvider(), recordDir);
    }

    [Fact]
    public async Task The_client_the_app_registers_is_closed_until_the_gate_is_set_and_then_carries_the_credential()
    {
        using var listener = new LoopbackListener(Node);
        var dataDir = AppWiring.NewFolder("r23-di-datadir-");
        File.WriteAllText(Path.Combine(dataDir, ".cookie"), Cookie);
        var (services, recordDir) = AppServices(listener.Url, dataDir);
        try
        {
            var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(BlazecoindRpcService.HttpClientName);
            Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);

            StringContent Body() => new("{\"method\":\"getnetworkinfo\",\"params\":[]}", Encoding.UTF8, "application/json");
            await Assert.ThrowsAsync<DaemonNotOursException>(() => client.PostAsync(listener.Url, Body()));
            Assert.Empty(listener.Requests);

            // One gate behind both of its faces, and the ownership part is built with the app's own pieces.
            Assert.Same(services.GetRequiredService<IDaemonGate>(), services.GetRequiredService<IDaemonGateSwitch>());
            Assert.IsType<DaemonOwnership>(services.GetRequiredService<IDaemonOwnership>());
            Assert.IsType<SystemProcessInspector>(services.GetRequiredService<IProcessInspector>());
            Assert.Equal(new DaemonEndpoint("127.0.0.1", listener.Port), services.GetRequiredService<DaemonEndpoint>());

            services.GetRequiredService<IDaemonGateSwitch>().Vouch();
            using var reply = await client.PostAsync(listener.Url, Body());
            Assert.Equal(AppWiring.Basic(Cookie), Assert.Single(listener.Requests).Authorization);
        }
        finally
        {
            services.Dispose();
            try { Directory.Delete(dataDir, recursive: true); } catch { /* best effort */ }
            try { Directory.Delete(recordDir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task The_client_the_RPC_service_really_uses_is_the_one_behind_the_gate()
    {
        // The service asks the factory for a client BY NAME. Under any other name than the one
        // the gated client is registered under, the factory hands out its default client, which
        // has no gate and no complaint to make (review of 2026-12-23: the name was spelt out
        // twice, and the test wiring answered every name).
        using var listener = new LoopbackListener(Node);
        var dataDir = AppWiring.NewFolder("r23-di-datadir-");
        File.WriteAllText(Path.Combine(dataDir, ".cookie"), Cookie);
        var (services, recordDir) = AppServices(listener.Url, dataDir);
        try
        {
            var rpc = services.GetRequiredService<BlazecoindRpcService>();

            await Assert.ThrowsAsync<DaemonNotOursException>(() => rpc.GetNetworkInfoAsync());
            await Assert.ThrowsAsync<DaemonNotOursException>(() => rpc.UnlockWalletAsync("correct horse battery staple", 60));
            Assert.Empty(listener.Requests);

            services.GetRequiredService<IDaemonGateSwitch>().Vouch();
            Assert.NotNull(await rpc.GetNetworkInfoAsync());
            Assert.Equal(AppWiring.Basic(Cookie), Assert.Single(listener.Requests).Authorization);

            // What a page's Retry asks for is registered too, over the same gate.
            Assert.IsType<DaemonRecovery>(services.GetRequiredService<IDaemonRecovery>());
            Assert.IsType<TcpProbe>(services.GetRequiredService<ITcpProbe>());
        }
        finally
        {
            services.Dispose();
            try { Directory.Delete(dataDir, recursive: true); } catch { /* best effort */ }
            try { Directory.Delete(recordDir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void The_test_wiring_hands_its_client_out_under_the_RPC_services_name_only()
    {
        using var app = new AppWiring("http://127.0.0.1:18443", Cookie);

        Assert.Equal("blazecoind", BlazecoindRpcService.HttpClientName);
        Assert.NotNull(app.ClientFactory.CreateClient(BlazecoindRpcService.HttpClientName));
        // Asked under any other name, it has nothing: a service that asked so would fail here, loudly.
        Assert.Throws<InvalidOperationException>(() => app.ClientFactory.CreateClient("Blazecoind"));
        Assert.Throws<InvalidOperationException>(() => app.ClientFactory.CreateClient(""));
    }

    [Fact]
    public async Task The_ownership_part_the_app_registers_refuses_a_listener_it_did_not_start()
    {
        using var listener = new LoopbackListener(Node);
        var dataDir = AppWiring.NewFolder("r23-di-datadir-");
        File.WriteAllText(Path.Combine(dataDir, ".cookie"), Cookie);
        var (services, recordDir) = AppServices(listener.Url, dataDir);
        try
        {
            var decision = await services.GetRequiredService<IDaemonOwnership>().BeforeLaunchAsync(daemonExe: null);

            Assert.Equal(DaemonStartKind.Refuse, decision.Kind);
            var gate = services.GetRequiredService<IDaemonGate>();
            Assert.Equal(DaemonRefusalReason.ForeignListener, Assert.Throws<DaemonNotOursException>(() => gate.Admit(new Uri(listener.Url))).Refusal.Reason);
            Assert.Empty(listener.Requests);
        }
        finally
        {
            services.Dispose();
            try { Directory.Delete(dataDir, recursive: true); } catch { /* best effort */ }
            try { Directory.Delete(recordDir, recursive: true); } catch { /* best effort */ }
        }
    }
}

/// <summary>Sends one fixed reply to every request, whatever it was, and counts them.</summary>
internal sealed class RawReplyListener : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _reply;
    private int _served;

    public int Port { get; }
    public string Url => $"http://127.0.0.1:{Port}";
    public int Served => Volatile.Read(ref _served);

    /// <param name="port">0 for any free port; a number to sit on that very port.</param>
    public RawReplyListener(string reply, int port = 0)
    {
        _reply = Encoding.ASCII.GetBytes(reply);
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using (client)
                        {
                            var stream = client.GetStream();
                            var buf = new byte[16384];
                            var text = new StringBuilder();
                            // One request: read to the end of the headers and of the body they announce.
                            while (true)
                            {
                                var n = await stream.ReadAsync(buf, _cts.Token);
                                if (n == 0) return;
                                text.Append(Encoding.ASCII.GetString(buf, 0, n));
                                var all = text.ToString();
                                var head = all.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                                if (head < 0) continue;
                                var length = 0;
                                foreach (var line in all[..head].Split("\r\n"))
                                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line["Content-Length:".Length..].Trim());
                                if (all.Length >= head + 4 + length) break;
                            }
                            Interlocked.Increment(ref _served);
                            await stream.WriteAsync(_reply, _cts.Token);
                        }
                    }
                    catch { /* dropped or stopping */ }
                });
            }
        }
        catch { /* stopping */ }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
    }
}
