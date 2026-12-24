using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Core.Services.Mining;
using BlazecoinWallet.Core.Services.Receive;
using BlazecoinWallet.Maui.Components;
using BlazecoinWallet.Maui.Services;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static BlazecoinWallet.Desktop.Tests.LoopbackListener;

namespace BlazecoinWallet.Desktop.Tests;

/// <summary>
/// Something is already listening on the RPC port when the wallet starts, and the wallet did not
/// start it (bug-bounty report 2026-12-23). Until then the wallet sent it the datadir cookie in an
/// "identity check" the listener answered for itself, used it whatever the check said, and from
/// there handed it the wallet passphrases and showed its answers as the user's own wallet.
/// The rule now: nothing at all is sent to a listener the wallet did not start.
/// Every test runs the app's real DaemonProcessManager, RpcCredentials, RpcAuthHandler,
/// BlazecoindRpcService and (where a screen is involved) the real WalletInitializer against a
/// listener on an ephemeral loopback port. The listener is up before EnsureRunningAsync is
/// called, so nothing is ever launched.
/// </summary>
public class ForeignListenerTests
{
    private const string Cookie = "__cookie__:5f1c0de5ecre7c00k1e";

    /// <summary>What a listener has to say to pass for a wallet node: nothing it has to prove.</summary>
    private static (int, string) Impostor(Seen r, string subversion) => r.Method switch
    {
        "getnetworkinfo" => Ok("{\"version\":2020100,\"subversion\":" + JsonSerializer.Serialize(subversion) + ",\"protocolversion\":70016,\"connections\":8}"),
        "getblockchaininfo" => Ok("{\"chain\":\"main\",\"blocks\":4300000,\"headers\":4300000}"),
        "listwallets" => Ok("[\"Primary\"]"),
        "listdescriptors" => Ok("{\"descriptors\":[{\"desc\":\"pkh(xpub/0/*)#abc\",\"active\":true,\"internal\":false}]}"),
        "getnewaddress" => Ok(JsonSerializer.Serialize(Addr.Legacy(200))),
        "getbalances" => Ok("{\"mine\":{\"trusted\":1234.5,\"untrusted_pending\":0,\"immature\":0}}"),
        "encryptwallet" => Ok("\"wallet encrypted\""),
        _ => Ok("null"),
    };

    public static TheoryData<string> Listeners => new()
    {
        "says-blazecoin",        // passed the old check by containing the word
        "answers-minus-28",      // passed the old check by answering error -28
        "says-another-coin",     // FAILED the old check, and was used all the same
        "plain-web-server",      // not JSON-RPC at all: 200 and a page
        "demands-auth",          // 401: asks for the credential
    };

    private static LoopbackListener Listener(string kind) => kind switch
    {
        "says-blazecoin" => new LoopbackListener(r => Impostor(r, "/Blazecoin:2.2.1/")),
        "answers-minus-28" => new LoopbackListener(_ => Err(-28, "Loading block index...")),
        "says-another-coin" => new LoopbackListener(r => Impostor(r, "/NotThisCoin:9.9/")),
        "plain-web-server" => new LoopbackListener(_ => (200, "<html>hello</html>")),
        "demands-auth" => new LoopbackListener(_ => (401, "")),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    internal static IRenderedComponent<WalletInitializer> StartupScreen(Bunit.TestContext ctx, AppWiring app)
    {
        ctx.Services.AddSingleton<IBlazecoindRpcService>(app.Rpc);
        ctx.Services.AddSingleton<IWalletContext>(app.Wallets);
        ctx.Services.AddSingleton<IDaemonProcessManager>(app.Daemon);
        // The real startup component: it calls EnsureRunningAsync itself, then its own probes.
        return ctx.RenderComponent<WalletInitializer>(p => p.AddChildContent("<p id=\"app\">the wallet's pages</p><input type=\"password\" id=\"unlock\" />"));
    }

    // ---- nothing is sent ----

    [Theory, MemberData(nameof(Listeners))]
    public async Task A_listener_the_wallet_did_not_start_is_sent_nothing_whatever_it_would_have_answered(string kind)
    {
        using var listener = Listener(kind);
        using var app = new AppWiring(listener.Url, Cookie);

        await app.Daemon.EnsureRunningAsync();
        // What the startup screen and then every page would do next.
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => app.Rpc.GetNetworkInfoAsync());
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => app.Rpc.ListWalletsAsync());
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => app.Rpc.GetBlockchainInfoAsync());

        Assert.Empty(listener.Requests);
        Assert.False(app.Daemon.WeStartedIt);
    }

    [Fact]
    public async Task Not_one_byte_reaches_the_listener_from_the_check_or_from_any_call_after_it()
    {
        // Counts raw bytes, so a request the listener could not parse would still show.
        using var sink = new ByteSink();
        using var app = new AppWiring(sink.Url, Cookie);

        await app.Daemon.EnsureRunningAsync();
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => app.Rpc.GetNetworkInfoAsync());
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => app.Rpc.UnlockWalletAsync("correct horse battery staple", 60));

        // Read off the counter just below the gate: nothing was handed on towards the wire, so
        // there is nothing in flight to wait for.
        Assert.Equal(0, app.Wire.Sent);
        Assert.Equal(0, sink.BytesReceived);
    }

    [Fact]
    public async Task Configured_rpcuser_and_rpcpassword_are_not_sent_either()
    {
        using var listener = Listener("says-blazecoin");
        using var app = new AppWiring(listener.Url, cookie: null, rpcUser: "blzrpc", rpcPassword: "a-long-lived-password");

        await app.Daemon.EnsureRunningAsync();
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => app.Rpc.GetBlockchainInfoAsync());

        Assert.Empty(listener.Requests);
    }

    [Fact]
    public async Task A_cookie_written_later_by_a_real_daemon_is_not_handed_to_the_listener()
    {
        // The cookie is read again for every request. A real daemon that came up afterwards
        // (on another address, while this listener held 127.0.0.1) writes a fresh one: it must
        // not follow the stale one out.
        using var listener = Listener("says-blazecoin");
        using var app = new AppWiring(listener.Url, "__cookie__:stale-from-the-last-run");

        await app.Daemon.EnsureRunningAsync();
        app.WriteCookie("__cookie__:fresh-from-a-daemon-started-later");
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => app.Rpc.GetBlockchainInfoAsync());

        Assert.Empty(listener.Requests);
    }

    [Fact]
    public async Task No_passphrase_and_no_wallet_call_can_be_sent_to_it()
    {
        using var listener = Listener("says-another-coin");
        using var app = new AppWiring(listener.Url, Cookie);
        await app.Daemon.EnsureRunningAsync();
        app.Wallets.SetActive("Primary");

        // Security page / send unlock.
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => app.Rpc.UnlockWalletAsync("correct horse battery staple", 60));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => app.Rpc.ChangeWalletPassphraseAsync("correct horse battery staple", "new passphrase 2027"));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => app.Rpc.EncryptWalletAsync("first passphrase ever"));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => app.Rpc.CreateWalletAsync("Primary"));

        // Receive page: no address of the listener's is taken as the user's own.
        var minted = await new ReceiveAddressService(app.Rpc).NewAsync("rent", BlazecoinAddressKind.Legacy);
        Assert.False(minted.Succeeded);
        Assert.Null(minted.Address);

        // Dashboard: no balance of the listener's making.
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => app.Rpc.GetBalancesAsync());

        Assert.Empty(listener.Requests);
        Assert.DoesNotContain(listener.Requests, r => r.Body.Contains("passphrase", StringComparison.OrdinalIgnoreCase));
    }

    // ---- what the log says ----

    [Theory, MemberData(nameof(Listeners))]
    public async Task The_log_says_the_port_is_taken_and_no_longer_says_adopted_or_that_RPC_will_fail(string kind)
    {
        using var listener = Listener(kind);
        using var app = new AppWiring(listener.Url, Cookie);

        await app.Daemon.EnsureRunningAsync();

        Assert.Contains(app.Log.Lines, l => l.Level == LogLevel.Warning && l.Message.Contains("did not start"));
        Assert.DoesNotContain(app.Log.Lines, l => l.Message.Contains("adopted"));
        // The old line said RPC "will fail until it's freed"; it did not fail, it went to the listener.
        Assert.DoesNotContain(app.Log.Lines, l => l.Message.Contains("RPC will fail"));
    }

    // ---- what the user sees ----

    [Theory, MemberData(nameof(Listeners))]
    public void The_startup_screen_refuses_and_never_reaches_the_wallet(string kind)
    {
        using var listener = Listener(kind);
        using var app = new AppWiring(listener.Url, Cookie);
        using var ctx = new Bunit.TestContext();

        var screen = StartupScreen(ctx, app);
        screen.WaitForAssertion(() => Assert.Contains("has not sent it anything", screen.Markup), TimeSpan.FromSeconds(20));

        // Says what is wrong, what to do, and how to opt in for a node of one's own.
        Assert.Contains("did not start", screen.Markup);
        Assert.Contains($"127.0.0.1:{listener.Port}", screen.Markup);
        Assert.Contains("restart the computer", screen.Markup);
        Assert.Contains("--externaldaemon=1", screen.Markup);
        // The wallet's pages are not there: no passphrase box to type into.
        Assert.Empty(screen.FindAll("#app"));
        Assert.Empty(screen.FindAll("input[type=password]"));
        Assert.Null(app.Wallets.Active);
        // Not the fresh-install card: a listener that answered 200 used to be offered "Create wallet".
        Assert.DoesNotContain("No wallet found", screen.Markup);
        Assert.DoesNotContain("Create wallet", screen.Markup);
        Assert.DoesNotContain("Loading block index", screen.Markup);
        Assert.Empty(listener.Requests);
    }

    [Fact]
    public void Check_again_on_the_refusal_screen_still_sends_nothing_while_the_listener_is_there()
    {
        using var listener = Listener("plain-web-server");
        using var app = new AppWiring(listener.Url, Cookie);
        using var ctx = new Bunit.TestContext();

        var screen = StartupScreen(ctx, app);
        screen.WaitForAssertion(() => Assert.Contains("has not sent it anything", screen.Markup), TimeSpan.FromSeconds(20));
        screen.Find("button").Click();
        screen.WaitForAssertion(() => Assert.Contains("has not sent it anything", screen.Markup), TimeSpan.FromSeconds(20));

        Assert.Empty(screen.FindAll("#app"));
        Assert.Empty(listener.Requests);
    }
}

/// <summary>A listener that only counts what arrives: every byte, parsed or not. It never answers.</summary>
internal sealed class ByteSink : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private long _bytes;
    private readonly Task _accepting;

    public int Port { get; }
    public string Url => $"http://127.0.0.1:{Port}";
    public long BytesReceived => Interlocked.Read(ref _bytes);

    /// <param name="port">0 for any free port; a number to sit on that very port.</param>
    public ByteSink(int port = 0)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accepting = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                _ = Task.Run(() => DrainAsync(client));
            }
        }
        catch { /* stopping */ }
    }

    private async Task DrainAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                var buf = new byte[4096];
                int n;
                while ((n = await client.GetStream().ReadAsync(buf, _cts.Token)) > 0) Interlocked.Add(ref _bytes, n);
            }
        }
        catch { /* dropped or stopping */ }
    }

    /// <summary>Gone from the port when this returns. Stopping the listener is not enough off
    /// Windows: a thread that is inside "accept" at that moment keeps the socket open until it
    /// comes out, and for that instant the port still takes a connection (third Mac run of
    /// 2026-12-23: a look made straight after a sink had been disposed found the port taken,
    /// once in seven runs). So the accept loop is waited for.</summary>
    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        try { _accepting.Wait(TimeSpan.FromSeconds(5)); } catch { /* it ended by throwing: it has ended */ }
    }
}
