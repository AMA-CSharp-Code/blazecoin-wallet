using System.Text;
using BlazecoinWallet.Maui.Services;
using BlazecoinWallet.Maui.Services.Ownership;
using Microsoft.Extensions.Configuration;
using NSubstitute;

namespace BlazecoinWallet.Desktop.Tests;

/// <summary>The gate by itself: closed until told otherwise, open only for the node address,
/// and asking its claim again for every request (bug-bounty report 2026-12-23).</summary>
public class DaemonGateTests
{
    private static readonly DaemonEndpoint Endpoint = new("127.0.0.1", 18443);
    private static readonly Uri Node = new("http://127.0.0.1:18443/");
    private static readonly Uri NodeWallet = new("http://127.0.0.1:18443/wallet/Primary");

    [Fact]
    public void A_gate_nobody_has_set_is_closed()
    {
        var gate = new DaemonGate(Endpoint);

        var refused = Assert.Throws<DaemonNotOursException>(() => gate.Admit(Node));

        Assert.Equal(DaemonRefusalReason.NotEstablished, refused.Refusal.Reason);
        Assert.Contains("has not sent it anything", refused.Message);
    }

    [Fact]
    public void The_refusal_is_a_transport_failure_by_type_so_pages_that_catch_those_need_no_change()
    {
        Assert.IsAssignableFrom<HttpRequestException>(new DaemonNotOursException(DaemonRefusal.ForeignListener(Endpoint)));
        Assert.IsAssignableFrom<HttpRequestException>(new DaemonNotReadyException(Endpoint));
    }

    [Fact]
    public void A_claim_that_holds_opens_it_for_the_node_address_and_its_wallet_paths()
    {
        var gate = new DaemonGate(Endpoint);
        gate.Hold(new ScriptedClaim(ClaimCheck.Holds));

        Assert.NotNull(gate.Admit(Node));
        Assert.NotNull(gate.Admit(NodeWallet));
    }

    [Theory]
    [InlineData("http://127.0.0.1:18444/")]          // another port
    [InlineData("http://127.0.0.2:18443/")]          // another address
    [InlineData("http://example.invalid:18443/")]    // another host
    [InlineData("http://localhost:18443/")]          // a name that is not the configured one
    public void No_other_address_is_let_through_whether_the_node_is_ours_or_vouched_for(string other)
    {
        var ours = new DaemonGate(Endpoint);
        ours.Hold(new ScriptedClaim(ClaimCheck.Holds));
        var vouched = new DaemonGate(Endpoint);
        vouched.Vouch();

        Assert.Equal(DaemonRefusalReason.WrongEndpoint, Assert.Throws<DaemonNotOursException>(() => ours.Admit(new Uri(other))).Refusal.Reason);
        Assert.Equal(DaemonRefusalReason.WrongEndpoint, Assert.Throws<DaemonNotOursException>(() => vouched.Admit(new Uri(other))).Refusal.Reason);
        Assert.Equal(DaemonRefusalReason.WrongEndpoint, Assert.Throws<DaemonNotOursException>(() => vouched.Admit(null)).Refusal.Reason);
    }

    [Fact]
    public void The_claim_is_asked_again_for_every_request()
    {
        var claim = new ScriptedClaim(ClaimCheck.Holds);
        var gate = new DaemonGate(Endpoint);
        gate.Hold(claim);

        gate.Admit(Node);
        gate.Admit(Node);
        gate.Admit(NodeWallet);

        Assert.Equal(3, claim.Asked);
    }

    [Fact]
    public void While_the_node_has_not_opened_its_port_the_request_waits_as_a_transport_failure_not_a_refusal()
    {
        var claim = new ScriptedClaim(ClaimCheck.NotYet);
        var gate = new DaemonGate(Endpoint);
        gate.Hold(claim);

        Assert.Throws<DaemonNotReadyException>(() => gate.Admit(Node));
        Assert.Throws<DaemonNotReadyException>(() => gate.Admit(Node));

        claim.Answer = ClaimCheck.Holds;
        Assert.NotNull(gate.Admit(Node));
    }

    [Fact]
    public void A_broken_claim_closes_the_gate_for_good_with_the_claims_reason()
    {
        var claim = new ScriptedClaim(ClaimCheck.Holds);
        var gate = new DaemonGate(Endpoint);
        gate.Hold(claim);
        gate.Admit(Node);

        claim.Answer = ClaimCheck.Broken(DaemonRefusal.NodeStopped(Endpoint));
        Assert.Equal(DaemonRefusalReason.NodeStopped, Assert.Throws<DaemonNotOursException>(() => gate.Admit(Node)).Refusal.Reason);

        // Whatever now answers on the port is not what the claim was about: it is not asked again.
        claim.Answer = ClaimCheck.Holds;
        var asked = claim.Asked;
        Assert.Equal(DaemonRefusalReason.NodeStopped, Assert.Throws<DaemonNotOursException>(() => gate.Admit(Node)).Refusal.Reason);
        Assert.Equal(asked, claim.Asked);
    }

    [Fact]
    public void Refuse_closes_a_gate_that_was_open_either_way()
    {
        var gate = new DaemonGate(Endpoint);
        gate.Vouch();
        gate.Refuse(DaemonRefusal.ForeignListener(Endpoint));
        Assert.Equal(DaemonRefusalReason.ForeignListener, Assert.Throws<DaemonNotOursException>(() => gate.Admit(Node)).Refusal.Reason);

        gate.Hold(new ScriptedClaim(ClaimCheck.Holds));
        gate.Refuse(DaemonRefusal.PortTaken(Endpoint));
        Assert.Equal(DaemonRefusalReason.PortTaken, Assert.Throws<DaemonNotOursException>(() => gate.Admit(Node)).Refusal.Reason);
    }

    [Fact]
    public void Holding_a_claim_withdraws_an_earlier_vouch()
    {
        var gate = new DaemonGate(Endpoint);
        gate.Vouch();
        gate.Hold(new ScriptedClaim(ClaimCheck.NotYet));

        Assert.Throws<DaemonNotReadyException>(() => gate.Admit(Node));
    }

    // ---- the node address ----

    [Theory]
    [InlineData("http://127.0.0.1:55415", "127.0.0.1", 55415, true)]
    [InlineData("http://localhost:18443/", "localhost", 18443, true)]
    [InlineData("http://[::1]:18443", "::1", 18443, true)]
    [InlineData("http://192.0.2.10:18443", "192.0.2.10", 18443, false)]
    [InlineData("http://node.example.invalid:18443", "node.example.invalid", 18443, false)]
    [InlineData("", "127.0.0.1", 55413, true)]            // unreadable: the default, as before
    [InlineData("not a url", "127.0.0.1", 55413, true)]
    public void The_node_address_is_read_from_the_configured_url(string url, string host, int port, bool onThisComputer)
    {
        var endpoint = DaemonEndpoint.Parse(url);

        Assert.Equal(host, endpoint.Host);
        Assert.Equal(port, endpoint.Port);
        Assert.Equal(onThisComputer, endpoint.IsOnThisComputer);
    }

    [Fact]
    public void Every_refusal_says_that_nothing_was_sent_and_only_the_ones_with_a_way_out_name_the_switch()
    {
        var all = new[]
        {
            DaemonRefusal.NotEstablished(Endpoint), DaemonRefusal.ForeignListener(Endpoint), DaemonRefusal.PortTaken(Endpoint),
            DaemonRefusal.NoNodeToStart(Endpoint), DaemonRefusal.NotOnThisComputer(Endpoint), DaemonRefusal.CannotVerify(Endpoint),
        };

        Assert.All(all, r => Assert.Contains("127.0.0.1:18443", r.Message));
        Assert.All(all, r => Assert.Matches("has not sent it anything|has sent nothing", r.Message));
        Assert.All(all.Where(r => r.Hint is not null), r => Assert.Contains("--externaldaemon=1", r.Hint));
        Assert.Null(DaemonRefusal.PortTaken(Endpoint).Hint);
        Assert.Null(DaemonRefusal.NodeStopped(Endpoint).Hint);
    }
}

/// <summary>The handler every node request passes last: it asks the gate, and only then reads
/// the credential (bug-bounty report 2026-12-23).</summary>
public class RpcAuthHandlerTests : IDisposable
{
    private static readonly DaemonEndpoint Endpoint = new("127.0.0.1", 18443);
    private const string Url = "http://127.0.0.1:18443/";
    private readonly string _dataDir = AppWiring.NewFolder("r23-auth-");

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); } catch { /* best effort */ }
    }

    private sealed class Wire : HttpMessageHandler
    {
        public List<(Uri? Uri, string? Authorization, string Body)> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sent.Add((request.RequestUri, request.Headers.Authorization?.ToString(), request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }

    private RpcCredentials Credentials(string? cookie, string user = "", string password = "")
    {
        if (cookie is not null) File.WriteAllText(Path.Combine(_dataDir, ".cookie"), cookie);
        var config = Substitute.For<IConfiguration>();
        config["Blazecoind:DataDir"].Returns(_dataDir);
        config["Blazecoind:RpcUser"].Returns(user);
        config["Blazecoind:RpcPassword"].Returns(password);
        return new RpcCredentials(config);
    }

    private static HttpRequestMessage Unlock(string url = Url) => new(HttpMethod.Post, url)
    {
        Content = new StringContent("{\"method\":\"walletpassphrase\",\"params\":[\"correct horse battery staple\",60]}", Encoding.UTF8, "application/json"),
    };

    private static string Basic(string s) => "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes(s));

    [Fact]
    public async Task While_the_gate_is_closed_nothing_goes_down_the_wire_and_no_header_is_put_on_the_request()
    {
        var wire = new Wire();
        var gate = new DaemonGate(Endpoint);
        gate.Refuse(DaemonRefusal.ForeignListener(Endpoint));
        using var invoker = new HttpMessageInvoker(new RpcAuthHandler(Credentials("__cookie__:secret"), gate) { InnerHandler = wire });
        using var request = Unlock();

        await Assert.ThrowsAsync<DaemonNotOursException>(() => invoker.SendAsync(request, CancellationToken.None));

        Assert.Empty(wire.Sent);
        Assert.Null(request.Headers.Authorization);
    }

    [Fact]
    public async Task While_the_node_is_still_opening_its_port_nothing_goes_down_the_wire_either()
    {
        var wire = new Wire();
        var gate = new DaemonGate(Endpoint);
        gate.Hold(new ScriptedClaim(ClaimCheck.NotYet));
        using var invoker = new HttpMessageInvoker(new RpcAuthHandler(Credentials("__cookie__:secret"), gate) { InnerHandler = wire });
        using var request = Unlock();

        await Assert.ThrowsAsync<DaemonNotReadyException>(() => invoker.SendAsync(request, CancellationToken.None));

        Assert.Empty(wire.Sent);
        Assert.Null(request.Headers.Authorization);
    }

    [Fact]
    public async Task A_request_for_another_address_is_stopped_even_while_the_node_is_ours()
    {
        var wire = new Wire();
        var gate = new DaemonGate(Endpoint);
        gate.Hold(new ScriptedClaim(ClaimCheck.Holds));
        using var invoker = new HttpMessageInvoker(new RpcAuthHandler(Credentials("__cookie__:secret"), gate) { InnerHandler = wire });
        using var request = Unlock("http://127.0.0.1:18444/");

        await Assert.ThrowsAsync<DaemonNotOursException>(() => invoker.SendAsync(request, CancellationToken.None));

        Assert.Empty(wire.Sent);
        Assert.Null(request.Headers.Authorization);
    }

    [Fact]
    public async Task Once_the_node_is_ours_the_cookie_rides_on_each_request_and_is_read_again_each_time()
    {
        var wire = new Wire();
        var gate = new DaemonGate(Endpoint);
        gate.Hold(new ScriptedClaim(ClaimCheck.Holds));
        using var invoker = new HttpMessageInvoker(new RpcAuthHandler(Credentials("__cookie__:first"), gate) { InnerHandler = wire });

        await invoker.SendAsync(Unlock(), CancellationToken.None);
        File.WriteAllText(Path.Combine(_dataDir, ".cookie"), "__cookie__:after-a-restart");
        await invoker.SendAsync(Unlock(), CancellationToken.None);

        Assert.Equal([Basic("__cookie__:first"), Basic("__cookie__:after-a-restart")], wire.Sent.Select(s => s.Authorization));
    }

    [Fact]
    public async Task Configured_rpcuser_and_rpcpassword_ride_only_once_the_node_is_ours()
    {
        var wire = new Wire();
        var gate = new DaemonGate(Endpoint);
        using var invoker = new HttpMessageInvoker(new RpcAuthHandler(Credentials(null, "blzrpc", "a-long-lived-password"), gate) { InnerHandler = wire });

        await Assert.ThrowsAsync<DaemonNotOursException>(() => invoker.SendAsync(Unlock(), CancellationToken.None));
        Assert.Empty(wire.Sent);

        gate.Hold(new ScriptedClaim(ClaimCheck.Holds));
        await invoker.SendAsync(Unlock(), CancellationToken.None);
        Assert.Equal(Basic("blzrpc:a-long-lived-password"), Assert.Single(wire.Sent).Authorization);
    }

    [Fact]
    public async Task With_no_cookie_file_yet_a_request_to_our_own_node_still_goes_out_without_a_header()
    {
        // A first start: the node has not written its cookie when the wallet first asks.
        var wire = new Wire();
        var gate = new DaemonGate(Endpoint);
        gate.Hold(new ScriptedClaim(ClaimCheck.Holds));
        using var invoker = new HttpMessageInvoker(new RpcAuthHandler(Credentials(null), gate) { InnerHandler = wire });

        await invoker.SendAsync(Unlock(), CancellationToken.None);

        Assert.Null(Assert.Single(wire.Sent).Authorization);
    }

    [Fact]
    public void The_credential_cannot_be_read_without_the_gates_pass()
    {
        var credentials = Credentials("__cookie__:secret");

        Assert.Throws<ArgumentNullException>(() => credentials.GetBasicAuth(null!));

        var gate = new DaemonGate(Endpoint);
        gate.Vouch();
        Assert.Equal(Convert.ToBase64String(Encoding.ASCII.GetBytes("__cookie__:secret")), credentials.GetBasicAuth(gate.Admit(new Uri(Url))));
    }

    [Fact]
    public void The_cookie_path_is_the_datadirs_and_there_is_none_with_configured_credentials()
    {
        Assert.Equal(Path.Combine(_dataDir, ".cookie"), Credentials(null).CookiePath);
        Assert.Null(Credentials(null, "blzrpc", "pw").CookiePath);
    }
}
