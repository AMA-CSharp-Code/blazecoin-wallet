using System.Net;
using System.Text;
using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Core.Services.Receive;
using BlazecoinWallet.Core.Services.Wallets;
using Microsoft.Extensions.Configuration;
using NSubstitute;

namespace BlazecoinWallet.Desktop.Tests;

/// <summary>
/// Bug-bounty round twenty-three (2026-12-23), on the wire: the calls the saved receive-address
/// list makes go to the wallet NAMED by the caller (<see cref="IReceiveListRpc"/>), and the node's
/// own word on where it runs (<see cref="INodeLogPathRpc"/>) is read as it is given. The real
/// BlazecoindRpcService over the in-memory node with two wallets.
/// </summary>
public class BountyRound23ReceiveRpcTests
{
    private sealed class World
    {
        public ModelNode Node { get; } = new();
        public ModelNode.Wallet Primary { get; }
        public ModelNode.Wallet Savings { get; }
        public TestWalletContext Wallets { get; }
        public WalletSwitchNotice Notice { get; } = new();
        public BlazecoindRpcService Rpc { get; }
        public IReceiveListRpc List => Rpc;

        public World(string active, bool savingsLoaded = true)
        {
            Primary = Node.Add("Primary", 10, loaded: true);
            Savings = Node.Add("Savings", 120, loaded: savingsLoaded);
            Wallets = new TestWalletContext(active);
            Rpc = Node.Rpc(Wallets, Notice);
        }
    }

    [Fact]
    public async Task The_labelled_addresses_listed_are_the_named_wallets_whatever_wallet_is_active()
    {
        var w = new World(active: "Primary");
        w.Primary.Mint("primary-main");
        var s1 = w.Savings.Mint("savings-main");
        var s2 = w.Savings.Mint("");
        w.Savings.Book[Addr.Legacy(77)] = ("someone I pay", "send");        // an address-book entry, not a receive address

        var listed = await w.List.ListLabelledAddressesInAsync("Savings");

        Assert.Equal(new[] { (s1, "savings-main"), (s2, "") }, listed.Select(e => (e.Address, e.Label)).OrderByDescending(e => e.Item2));
        Assert.All(w.Node.Calls, c => Assert.Equal("Savings", c.Wallet));
        Assert.Equal("Primary", w.Wallets.Active);
    }

    [Fact]
    public async Task A_named_wallet_that_is_not_loaded_is_an_error_and_no_other_wallet_is_asked_instead()
    {
        var w = new World(active: "Savings", savingsLoaded: false);
        w.Primary.Mint("primary-main");

        var refused = await Assert.ThrowsAsync<WalletNotLoadedException>(() => w.List.ListLabelledAddressesInAsync("Savings"));

        Assert.Equal("Savings", refused.Wallet);
        Assert.Equal("Savings", w.Wallets.Active);                  // the app was not moved to another wallet
        Assert.Null(w.Notice.Current);
        Assert.DoesNotContain(w.Node.Calls, c => c.Wallet == "Primary");

        // The call that FOLLOWS the active wallet does move the app, and answers with another wallet's
        // addresses - which is why the saved list no longer uses it.
        var followed = await w.Rpc.ListLabelledAddressesAsync();
        Assert.Equal("Primary", w.Wallets.Active);
        Assert.Contains(followed, e => e.Label == "primary-main");
    }

    [Fact]
    public async Task A_label_is_set_in_the_named_wallet()
    {
        var w = new World(active: "Savings");
        var address = w.Savings.Mint("");

        await w.List.SetLabelInAsync("Savings", address, "rent");

        var call = Assert.Single(w.Node.Of("setlabel"));
        Assert.Equal("Savings", call.Wallet);
        Assert.Equal(new[] { address, "rent" }, call.Params);
        Assert.Equal(("rent", "receive"), w.Savings.Book[address]);
    }

    [Fact]
    public async Task A_label_is_not_set_while_a_wallet_switch_is_unacknowledged()
    {
        var w = new World(active: "Primary");
        var address = w.Primary.Mint("");
        w.Notice.Record("Savings", "Primary");

        var refused = await Assert.ThrowsAsync<WalletSwitchPendingException>(() => w.List.SetLabelInAsync("Primary", address, "rent"));

        Assert.Contains("nothing was done", refused.Message);
        Assert.Empty(w.Node.Calls);

        w.Notice.Dismiss();
        await w.List.SetLabelInAsync("Primary", address, "rent");
        Assert.Single(w.Node.Of("setlabel"));
    }

    [Fact]
    public async Task A_label_is_not_set_in_a_wallet_that_is_no_longer_the_active_one()
    {
        var w = new World(active: "Primary");
        var address = w.Savings.Mint("");

        var refused = await Assert.ThrowsAsync<RpcException>(() => w.List.SetLabelInAsync("Savings", address, "rent"));

        Assert.Contains("the label was not changed", refused.Message);
        Assert.Empty(w.Node.Calls);
    }

    [Fact]
    public async Task Ownership_is_asked_of_the_named_wallet()
    {
        var w = new World(active: "Primary");
        var ofSavings = w.Savings.Mint("");

        Assert.True(await w.List.OwnsAddressAsync("Savings", ofSavings));
        Assert.False(await w.List.OwnsAddressAsync("Primary", ofSavings));
        Assert.Null(await w.List.OwnsAddressAsync("NotLoaded", ofSavings));
        Assert.Equal(new[] { "Savings", "Primary", "NotLoaded" }, w.Node.Of("getaddressinfo").Select(c => c.Wallet));
        Assert.Equal("Primary", w.Wallets.Active);
    }

    // ---- where the node says it runs ----

    private sealed class OneAnswer(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static (INodeLogPathRpc Rpc, OneAnswer Node) NodeAnswering(HttpStatusCode status, string body)
    {
        var node = new OneAnswer(status, body);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(node, disposeHandler: false));
        var config = Substitute.For<IConfiguration>();
        config["Blazecoind:RpcUrl"].Returns(ModelNode.Url);
        return (new BlazecoindRpcService(config, new TestWalletContext("Savings"), factory, new WalletSwitchNotice()), node);
    }

    private sealed class NeverAnswers : HttpMessageHandler
    {
        public int Asked { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked++;
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    [Fact]
    public async Task Asking_for_the_log_path_stops_when_the_caller_cancels()
    {
        // Second review of 2026-12-23: the token was accepted and ignored, so a Remove the user
        // had given up on still waited out the full call.
        var node = new NeverAnswers();
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(node, disposeHandler: false));
        var config = Substitute.For<IConfiguration>();
        config["Blazecoind:RpcUrl"].Returns(ModelNode.Url);
        var rpc = new BlazecoindRpcService(config, new TestWalletContext("Savings"), factory, new WalletSwitchNotice());
        using var cancel = new CancellationTokenSource();

        var asking = rpc.GetLogPathAsync(cancel.Token);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, node.Asked);

        // And a call made with a token already cancelled sends nothing.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rpc.GetLogPathAsync(cancel.Token).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, node.Asked);
    }

    [Fact]
    public async Task The_nodes_log_path_is_read_from_getrpcinfo_on_the_node_endpoint()
    {
        var (rpc, node) = NodeAnswering(HttpStatusCode.OK,
            """{"result":{"active_commands":[{"method":"getrpcinfo","duration":12}],"logpath":"D:\\Chains\\second\\debug.log"},"error":null,"id":1}""");

        Assert.Equal(@"D:\Chains\second\debug.log", await rpc.GetLogPathAsync());
        Assert.Contains("\"method\":\"getrpcinfo\"", Assert.Single(node.Bodies));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"result":{"active_commands":[]},"error":null,"id":1}""")]                      // an older node: no logpath
    [InlineData(HttpStatusCode.OK, """{"result":{"logpath":7},"error":null,"id":1}""")]
    [InlineData(HttpStatusCode.OK, """{"result":null,"error":null,"id":1}""")]
    public async Task A_node_that_answers_without_saying_where_it_logs_reads_as_not_known(HttpStatusCode status, string body)
    {
        var (rpc, _) = NodeAnswering(status, body);

        Assert.Null(await rpc.GetLogPathAsync());
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, """{"result":null,"error":{"code":-32601,"message":"Method not found"},"id":1}""")]
    [InlineData(HttpStatusCode.InternalServerError, """{"result":null,"error":{"code":-28,"message":"Loading block index"},"id":1}""")]
    [InlineData(HttpStatusCode.InternalServerError, "")]                                                               // not answering properly
    [InlineData(HttpStatusCode.ServiceUnavailable, "Work queue depth exceeded")]                                        // busy
    [InlineData(HttpStatusCode.Unauthorized, "")]
    public async Task A_question_the_node_did_not_answer_is_an_error_never_not_known(HttpStatusCode status, string body)
    {
        // "Not known" lets a delete go ahead on the window's own idea of the folder, so only a
        // real answer may read as that (review of 2026-12-23: a busy node read as "not known").
        var (rpc, _) = NodeAnswering(status, body);

        await Assert.ThrowsAnyAsync<Exception>(() => rpc.GetLogPathAsync());
    }
}
