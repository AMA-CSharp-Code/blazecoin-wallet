using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Blazecoin.AtomicSwap.Rpc;

namespace Blazecoin.AtomicSwap.Tests;

/// <summary>
/// No swap on a chain that does not refuse an early refund as a block rule. On such a chain the
/// refund is held back by mempool policy alone, and one miner can take both coins
/// (ATOMIC_SWAPS.md s0). Blazecoin mainnet is such a chain until its timelock fork.
/// </summary>
public class TimelockRuleTests
{
    [Theory]
    [InlineData(false, true, "BLZ")]    // the chain we give on
    [InlineData(true, false, "LTC")]    // the chain we get on
    [InlineData(false, false, "BLZ")]
    public async Task A_swap_is_not_proposed_when_a_chain_lacks_the_rule(bool ruleOnA, bool ruleOnB, string named)
    {
        using var w = new SwapWorld();
        w.A.TimelocksAreConsensus = ruleOnA;
        w.B.TimelocksAreConsensus = ruleOnB;

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => w.Alice.Negotiator.ProposeAsync("BLZ", SwapWorld.GiveSat, "LTC", SwapWorld.GetSat));

        Assert.StartsWith(named + " does not enforce timelocks", refused.Message);
        Assert.Contains("No swap was started", refused.Message);
        Assert.Empty(w.Alice.Journal.ListIds());   // nothing written: no secret, no keys, no record
        Assert.Empty(w.A.Accepted);
        Assert.Empty(w.B.Accepted);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_proposal_is_not_accepted_when_a_chain_lacks_the_rule(bool ruleOnA, bool ruleOnB)
    {
        using var w = new SwapWorld();
        var proposal = await w.Alice.Negotiator.ProposeAsync("BLZ", SwapWorld.GiveSat, "LTC", SwapWorld.GetSat);

        // The rule is asked of the node each time: here it is gone by the time Bob looks.
        w.A.TimelocksAreConsensus = ruleOnA;
        w.B.TimelocksAreConsensus = ruleOnB;

        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Bob.Negotiator.AcceptAsync(proposal));

        Assert.Empty(w.Bob.Journal.ListIds());
        Assert.Empty(w.A.Accepted);
        Assert.Empty(w.B.Accepted);
    }

    [Fact]
    public async Task With_the_rule_on_both_chains_a_swap_starts_as_before()
    {
        using var w = new SwapWorld();
        Assert.True(w.A.TimelocksAreConsensus && w.B.TimelocksAreConsensus);

        var id = await w.AgreeAsync();

        Assert.Single(w.Alice.Journal.ListIds());
        Assert.Single(w.Bob.Journal.ListIds());
        Assert.Equal(id, w.Bob.Journal.ListIds()[0]);
    }

    // ---- what the node client reads ----

    /// <summary>A node that answers each method from a table: a result, or an error code.</summary>
    private sealed class Node(Dictionary<string, object> answers) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var method = (string)JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!["method"]!;
            Asked.Add(method);
            var body = answers.TryGetValue(method, out var answer)
                ? answer is int code
                    ? new JsonObject { ["result"] = null, ["error"] = new JsonObject { ["code"] = code, ["message"] = "Method not found" } }
                    : new JsonObject { ["result"] = JsonNode.Parse((string)answer), ["error"] = null }
                : new JsonObject { ["result"] = null, ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" } };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        }
    }

    private static (RpcChainClient Client, Node Node) ClientFor(Dictionary<string, object> answers)
    {
        var node = new Node(answers);
        var rpc = new JsonRpcConnection(new HttpClient(node), new RpcSettings("http://127.0.0.1:1", User: "u", Password: "p"));
        return (new RpcChainClient(rpc), node);
    }

    [Theory]
    // A current node: getdeploymentinfo.
    [InlineData("""{"deployments":{"bip65":{"type":"buried","active":true,"height":1}}}""", true)]
    [InlineData("""{"deployments":{"bip65":{"type":"buried","active":false,"height":2147483647}}}""", false)]   // Blazecoin mainnet before the fork
    // Not said, or said in a form we do not know: a no.
    [InlineData("""{"deployments":{"csv":{"type":"buried","active":true,"height":1}}}""", false)]
    [InlineData("""{"deployments":{"bip65":{"type":"buried","height":1}}}""", false)]
    [InlineData("""{"deployments":{"bip65":{"active":"true"}}}""", false)]
    [InlineData("""{"deployments":{"bip65":true}}""", false)]
    [InlineData("""{}""", false)]
    [InlineData("""null""", false)]
    public async Task The_rule_is_read_from_getdeploymentinfo(string answer, bool expected)
    {
        var (client, node) = ClientFor(new() { ["getdeploymentinfo"] = answer });

        Assert.Equal(expected, await client.EnforcesTimelocksAsync());
        Assert.Equal(["getdeploymentinfo"], node.Asked);
    }

    [Theory]
    // Litecoin Core 0.21: no getdeploymentinfo, the same table under getblockchaininfo.softforks.
    [InlineData("""{"chain":"regtest","softforks":{"bip65":{"type":"buried","active":true,"height":1351}}}""", true)]
    [InlineData("""{"chain":"regtest","softforks":{"bip65":{"type":"buried","active":false,"height":1351}}}""", false)]
    // Older still (Dogecoin Core 1.14): softforks as a list; "reject" says blocks without the rule are refused.
    [InlineData("""{"chain":"regtest","softforks":[{"id":"bip34","version":2,"reject":{"status":true}},{"id":"bip65","version":4,"reject":{"status":true}}]}""", true)]
    [InlineData("""{"chain":"regtest","softforks":[{"id":"bip34","version":2,"reject":{"status":true}},{"id":"bip65","version":4,"reject":{"status":false}}]}""", false)]
    [InlineData("""{"chain":"regtest","softforks":[{"id":"bip66","version":3,"reject":{"status":true}}]}""", false)]
    [InlineData("""{"chain":"regtest","softforks":[{"id":"bip65","version":4,"enforce":{"status":true}}]}""", false)]
    [InlineData("""{"chain":"regtest","softforks":["bip65", 4, null]}""", false)]
    [InlineData("""{"chain":"main"}""", false)]
    public async Task An_older_node_is_asked_through_getblockchaininfo(string answer, bool expected)
    {
        var (client, node) = ClientFor(new() { ["getdeploymentinfo"] = -32601, ["getblockchaininfo"] = answer });

        Assert.Equal(expected, await client.EnforcesTimelocksAsync());
        Assert.Equal(["getdeploymentinfo", "getblockchaininfo"], node.Asked);
    }

    [Fact]
    public async Task A_node_error_other_than_no_such_method_is_not_read_as_a_yes()
    {
        // -28: the node is still starting. The caller sees the error; it never gets "true".
        var (client, _) = ClientFor(new() { ["getdeploymentinfo"] = -28 });

        await Assert.ThrowsAsync<RpcException>(() => client.EnforcesTimelocksAsync());
    }
}
