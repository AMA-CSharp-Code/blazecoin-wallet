using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Blazecoin.AtomicSwap.Rpc;

namespace Blazecoin.AtomicSwap.Tests;

/// <summary>
/// What the tool does with nodes of different ages, and with a funding that fails half way.
/// A node here is a script: for each call it gives a result or an error with a code and a
/// message. No real node, no network.
/// </summary>
public class NodeDialectTests
{
    private const string Hash = "00000000000000000000000000000000000000000000000000000000000000aa";
    private const string TxA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string TxB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    /// <summary>A node error: a code and the node's own words.</summary>
    private sealed record Refusal(int Code, string Message);

    /// <summary>One call as the node saw it: where it was sent, the method and its arguments.</summary>
    private sealed record Call(string Path, string Method, JsonArray Parameters)
    {
        public override string ToString() => $"{Method}{Parameters.ToJsonString()}";
    }

    /// <summary>Answers each call from a function: a JSON result as text, a <see cref="Refusal"/>, or an exception to throw (the node not answering).</summary>
    private sealed class Node(Func<Call, object> answer) : HttpMessageHandler
    {
        public List<Call> Calls { get; } = [];
        public IEnumerable<string> Methods => Calls.Select(c => c.Method);
        public int Count(string method) => Calls.Count(c => c.Method == method);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            var call = new Call(request.RequestUri!.AbsolutePath, (string)body["method"]!, (JsonArray)body["params"]!.DeepClone());
            Calls.Add(call);
            var reply = answer(call) switch
            {
                Exception e => throw e,
                Refusal r => new JsonObject { ["result"] = null, ["error"] = new JsonObject { ["code"] = r.Code, ["message"] = r.Message } },
                string json => new JsonObject { ["result"] = JsonNode.Parse(json), ["error"] = null },
                var other => throw new InvalidOperationException($"The test node has no answer of that kind: {other}"),
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply.ToJsonString(), Encoding.UTF8, "application/json") };
        }
    }

    private static readonly Refusal NoSuchMethod = new(RpcErrorCodes.MethodNotFound, "Method not found");

    private static JsonRpcConnection Connect(Node node) =>
        new(new HttpClient(node), new RpcSettings("http://127.0.0.1:1", User: "u", Password: "p"));

    private static string Tx(string id, string spendsTx, int spendsVout) =>
        new JsonObject
        {
            ["txid"] = id, ["hex"] = "00" + id[..4],
            ["vin"] = new JsonArray(
                new JsonObject { ["txid"] = Hash, ["vout"] = 9, ["scriptSig"] = new JsonObject { ["hex"] = "00" } },   // another input, not the one looked for
                new JsonObject { ["txid"] = spendsTx, ["vout"] = spendsVout, ["scriptSig"] = new JsonObject { ["asm"] = "1", ["hex"] = "51" } }),
            ["vout"] = new JsonArray(
                new JsonObject { ["value"] = 1.5, ["n"] = 0, ["scriptPubKey"] = new JsonObject { ["hex"] = "76a914aa88ac" } },
                new JsonObject { ["value"] = 0.1, ["n"] = 1, ["scriptPubKey"] = new JsonObject { ["hex"] = "a914bb87" } }),
        }.ToJsonString();

    // ---------------------------------------------------------------- a block's transactions

    [Fact]
    public async Task A_current_node_gives_a_block_with_its_transactions_in_one_call()
    {
        var node = new Node(c => $$"""{"tx":[{{Tx(TxA, TxB, 0)}}]}""");
        var dialect = new NodeDialect(Connect(node));

        var transactions = await dialect.TransactionsOfBlockAsync(Hash, default);

        Assert.Equal(TxA, (string)Assert.Single(transactions)!["txid"]!);
        Assert.Equal($"getblock[\"{Hash}\",2]", Assert.Single(node.Calls).ToString());
    }

    [Theory]
    // Dogecoin Core 1.14 (a Bitcoin Core 0.14 code base): the second argument is a yes/no, and the refusal is a general error.
    [InlineData(RpcErrorCodes.Misc, "JSON value is not a boolean as expected")]
    // The same refusal in other words, or another language: the code decides, never the text.
    [InlineData(RpcErrorCodes.Misc, "valeur inattendue")]
    [InlineData(RpcErrorCodes.WrongType, "Expected type bool, got number")]
    [InlineData(RpcErrorCodes.InvalidParameter, "Invalid parameter")]
    public async Task An_older_node_is_known_by_its_error_code_and_then_read_transaction_by_transaction(int code, string message)
    {
        var node = new Node(c => c.Method switch
        {
            "getblock" when c.Parameters[1]!.GetValueKind() == System.Text.Json.JsonValueKind.Number => new Refusal(code, message),
            "getblock" => $$"""{"tx":["{{TxA}}","{{TxB}}"]}""",
            "getrawtransaction" => Tx((string)c.Parameters[0]!, TxB, 1),
            _ => NoSuchMethod,
        });
        var dialect = new NodeDialect(Connect(node));

        var first = await dialect.TransactionsOfBlockAsync(Hash, default);
        var second = await dialect.TransactionsOfBlockAsync(Hash, default);

        Assert.Equal([TxA, TxB], first.Select(t => (string)t!["txid"]!));
        Assert.Equal([TxA, TxB], second.Select(t => (string)t!["txid"]!));
        // Asked the current way once; remembered after that.
        Assert.Equal(1, node.Calls.Count(c => c.Method == "getblock" && c.Parameters[1]!.GetValueKind() == System.Text.Json.JsonValueKind.Number));
        Assert.Equal(2, node.Calls.Count(c => c.Method == "getblock" && c.Parameters[1]!.GetValueKind() == System.Text.Json.JsonValueKind.True));
        Assert.Equal(4, node.Count("getrawtransaction"));
    }

    [Fact]
    public async Task A_block_that_cannot_be_read_either_way_is_an_error_and_does_not_put_the_node_on_the_slow_path()
    {
        // A pruned block on a current node: a general error both ways.
        var pruned = true;
        var node = new Node(c => c.Method switch
        {
            "getblock" when pruned => new Refusal(RpcErrorCodes.Misc, "Block not available (pruned data)"),
            "getblock" => $$"""{"tx":[{{Tx(TxA, TxB, 0)}}]}""",
            _ => NoSuchMethod,
        });
        var dialect = new NodeDialect(Connect(node));

        var error = await Assert.ThrowsAsync<RpcException>(() => dialect.TransactionsOfBlockAsync(Hash, default));
        Assert.Equal("Block not available (pruned data)", error.Message);

        pruned = false;
        Assert.Single(await dialect.TransactionsOfBlockAsync(Hash, default));
        // Still asked the current way: nothing wrong was remembered.
        Assert.Equal(2, node.Calls[^1].Parameters[1]!.GetValue<int>());
        Assert.Equal(0, node.Count("getrawtransaction"));
    }

    [Theory]
    [InlineData(-5)]     // no such block
    [InlineData(-28)]    // the node is still starting
    public async Task An_error_that_is_not_about_the_argument_is_reported_as_it_is(int code)
    {
        var node = new Node(c => new Refusal(code, "no"));
        var dialect = new NodeDialect(Connect(node));

        var error = await Assert.ThrowsAsync<RpcException>(() => dialect.TransactionsOfBlockAsync(Hash, default));

        Assert.Equal(code, error.Code);
        Assert.Single(node.Calls);
    }

    [Fact]
    public async Task On_an_older_node_a_transaction_it_cannot_give_is_an_error_never_skipped()
    {
        var node = new Node(c => c.Method switch
        {
            "getblock" when c.Parameters[1]!.GetValueKind() == System.Text.Json.JsonValueKind.Number => new Refusal(RpcErrorCodes.Misc, "JSON value is not a boolean as expected"),
            "getblock" => $$"""{"tx":["{{TxA}}"]}""",
            _ => new Refusal(-5, "No information available about transaction"),
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new NodeDialect(Connect(node)).TransactionsOfBlockAsync(Hash, default));

        Assert.Contains("txindex=1", error.Message);
        Assert.Contains(TxA, error.Message);
    }

    // ---------------------------------------------------------------- a spend in the mempool

    [Fact]
    public async Task A_current_node_names_the_spender_of_an_output()
    {
        var node = new Node(c => c.Method switch
        {
            "gettxspendingprevout" => $$"""[{"txid":"{{TxB}}","vout":1,"spendingtxid":"{{TxA}}"}]""",
            "getrawtransaction" => Tx(TxA, TxB, 1),
            _ => NoSuchMethod,
        });

        var spend = await new NodeDialect(Connect(node)).SpendInMempoolAsync(TxB, 1, default);

        Assert.Equal((TxA, "00aaaa"), (spend!.TxId, spend.Hex));
        // As the node decoded them: the script of the input that spends OUR output (not the other input's), and what it pays.
        Assert.Equal("51", spend.ScriptSigHex);
        Assert.Equal(["76a914aa88ac", "a914bb87"], spend.OutputScriptsHex);
        Assert.Equal(["gettxspendingprevout", "getrawtransaction"], node.Methods);
        Assert.Equal($"getrawtransaction[\"{TxA}\",true]", node.Calls[1].ToString());
    }

    [Fact]
    public async Task A_current_node_with_no_spender_says_none()
    {
        var node = new Node(c => $$"""[{"txid":"{{TxB}}","vout":1}]""");

        Assert.Null(await new NodeDialect(Connect(node)).SpendInMempoolAsync(TxB, 1, default));
        Assert.Equal(["gettxspendingprevout"], node.Methods);
    }

    [Fact]
    public async Task An_older_node_has_its_mempool_read_and_is_not_asked_the_new_way_again()
    {
        var node = new Node(c => c.Method switch
        {
            "getrawmempool" => $$"""["{{TxA}}","{{TxB}}"]""",
            // The first left the mempool between the two calls; the second is the spend.
            "getrawtransaction" when (string)c.Parameters[0]! == TxA => new Refusal(-5, "No such mempool transaction"),
            "getrawtransaction" => Tx(TxB, Hash, 3),
            _ => NoSuchMethod,
        });
        var dialect = new NodeDialect(Connect(node));

        var spend = await dialect.SpendInMempoolAsync(Hash, 3, default);
        var other = await dialect.SpendInMempoolAsync(Hash, 4, default);

        Assert.Equal(TxB, spend!.TxId);
        Assert.Null(other);
        Assert.Equal(1, node.Count("gettxspendingprevout"));
        Assert.Equal(2, node.Count("getrawmempool"));
    }

    [Fact]
    public async Task A_node_that_names_a_spender_which_does_not_spend_the_output_is_not_believed()
    {
        var node = new Node(c => c.Method switch
        {
            "gettxspendingprevout" => $$"""[{"txid":"{{TxB}}","vout":1,"spendingtxid":"{{TxA}}"}]""",
            "getrawtransaction" => Tx(TxA, TxB, 7),   // spends another output
            _ => NoSuchMethod,
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => new NodeDialect(Connect(node)).SpendInMempoolAsync(TxB, 1, default));
    }

    [Fact]
    public async Task The_chain_client_hands_on_what_the_node_decoded_of_a_spend_in_a_block()
    {
        var node = new Node(c => c.Method switch
        {
            "getblockchaininfo" => """{"blocks":5,"mediantime":1800000000,"bestblockhash":"ff"}""",
            "gettxout" => "null",
            "gettxspendingprevout" => $$"""[{"txid":"{{TxB}}","vout":1}]""",
            "getblockhash" => $"\"{Hash}\"",
            "getblock" => $$"""{"tx":[{{Tx(TxA, TxB, 1)}}]}""",
            _ => NoSuchMethod,
        });

        var view = await new RpcChainClient(Connect(node)).ObserveAsync(TxB, 1, scanFromHeight: 5);

        Assert.Equal(OutputStatus.Spent, view.Status);
        Assert.Equal((TxA, 1, "51"), (view.Spend!.TxId, view.Spend.Confirmations, view.Spend.ScriptSigHex));
        Assert.Equal(["76a914aa88ac", "a914bb87"], view.Spend.OutputScriptsHex);
        Assert.Equal((5, 1_800_000_000), (view.Height, view.MedianTime));
    }

    [Fact]
    public async Task The_tip_is_the_height_and_the_median_time_and_a_node_that_leaves_the_median_time_out_is_asked_for_the_header()
    {
        var current = new Node(c => """{"blocks":812,"mediantime":1797250000,"bestblockhash":"ab"}""");
        Assert.Equal(new ChainTip(812, 1_797_250_000), await new NodeDialect(Connect(current)).TipAsync(default));
        Assert.Equal(["getblockchaininfo"], current.Methods);

        var older = new Node(c => c.Method switch
        {
            "getblockchaininfo" => """{"blocks":812,"bestblockhash":"ab"}""",
            "getblockheader" => """{"hash":"ab","height":812,"time":1797250400,"mediantime":1797250000}""",
            _ => NoSuchMethod,
        });
        Assert.Equal(new ChainTip(812, 1_797_250_000), await new RpcChainClient(Connect(older)).GetTipAsync());
        Assert.Equal("""getblockheader["ab"]""", older.Calls[1].ToString());
    }

    // ---------------------------------------------------------------- "the node has it already"

    [Theory]
    [InlineData(-27, "Transaction already in block chain", true)]
    [InlineData(-27, "anything", true)]
    [InlineData(-26, "txn-already-in-mempool", true)]
    [InlineData(-26, "18: txn-already-known", true)]
    // A refusal that merely has the word in it is a refusal.
    [InlineData(-26, "bad-txns-inputs-missingorspent (already spent)", false)]
    [InlineData(-25, "Missing inputs, already spent", false)]
    [InlineData(-26, "insufficient fee, rejecting replacement", false)]
    [InlineData(-1, "txn-already-known", false)]
    public async Task Only_the_nodes_own_two_reasons_and_its_code_mean_it_has_the_transaction_already(int code, string message, bool known)
    {
        Assert.Equal(known, NodeDialect.IsAlreadyKnown(new RpcException(code, message)));

        var node = new Node(c => new Refusal(code, message));
        var result = await new RpcChainClient(Connect(node)).BroadcastAsync("00");
        Assert.Equal(known ? BroadcastStatus.AlreadyKnown : BroadcastStatus.Rejected, result.Status);
    }

    // ---------------------------------------------------------------- the wallet's calls

    /// <summary>A node that funds and signs. <paramref name="old"/>: it speaks as Dogecoin Core 1.14 does.</summary>
    private static Node WalletNode(bool old = false, Func<Call, object?>? over = null) => new(c =>
    {
        if (over?.Invoke(c) is { } special) return special;
        return c.Method switch
        {
            "decodescript" => """{"p2sh":"3ContractAddress"}""",
            "createrawtransaction" when old && c.Parameters[1] is JsonArray => new Refusal(RpcErrorCodes.WrongType, "Expected type object, got array"),
            "createrawtransaction" => "\"0200unfunded\"",
            "fundrawtransaction" => """{"hex":"0200funded","fee":0.0001,"changepos":1}""",
            "signrawtransactionwithwallet" when old => NoSuchMethod,
            "signrawtransactionwithwallet" or "signrawtransaction" => """{"hex":"0200signed","complete":true}""",
            "decoderawtransaction" => $$"""{"vin":[{"txid":"{{TxA}}","vout":0},{"txid":"{{TxB}}","vout":2}]}""",
            "lockunspent" => "true",
            "getnewaddress" => "\"BNewAddress\"",
            "getaddressinfo" when old => NoSuchMethod,
            "getaddressinfo" or "validateaddress" => """{"scriptPubKey":"76a914aa88ac"}""",
            _ => NoSuchMethod,
        };
    });

    [Fact]
    public async Task A_current_node_funds_and_signs_with_the_current_calls_and_keeps_the_coins_reserved()
    {
        var node = WalletNode();
        var wallet = new RpcFundingWallet(Connect(node), "swap", fundingFeeRate: 10m);

        Assert.Equal("0200signed", await wallet.PrepareFundingAsync("51", 150_000_000));

        Assert.Equal(["decodescript", "createrawtransaction", "fundrawtransaction", "signrawtransactionwithwallet"], node.Methods);
        Assert.Equal("""createrawtransaction[[],[{"3ContractAddress":1.5}]]""", node.Calls[1].ToString());
        Assert.Equal("""fundrawtransaction["0200unfunded",{"lockUnspents":true,"feeRate":0.00010}]""", node.Calls[2].ToString());
        // The wallet's calls go to the wallet; the others to the node.
        Assert.Equal("/wallet/swap", node.Calls[2].Path);
        Assert.Equal("/wallet/swap", node.Calls[3].Path);
        Assert.Equal("/", node.Calls[1].Path);
        // Signed and handed over: the coins stay reserved for the swap.
        Assert.Equal(0, node.Count("lockunspent"));
    }

    [Fact]
    public async Task An_older_node_is_asked_the_older_way_once_and_the_answer_is_remembered()
    {
        var node = WalletNode(old: true);
        var wallet = new RpcFundingWallet(Connect(node), JsonRpcConnection.OnlyWallet);

        Assert.Equal("0200signed", await wallet.PrepareFundingAsync("51", 100_000_000));
        Assert.Equal("0200signed", await wallet.PrepareFundingAsync("51", 100_000_000));
        Assert.Equal("76a914aa88ac", await wallet.NewPayoutScriptAsync());
        Assert.Equal("76a914aa88ac", await wallet.NewPayoutScriptAsync());

        // Each current call was refused once, and not tried again.
        Assert.Equal(1, node.Calls.Count(c => c.Method == "createrawtransaction" && c.Parameters[1] is JsonArray));
        Assert.Equal(2, node.Calls.Count(c => c.Method == "createrawtransaction" && c.Parameters[1] is JsonObject));
        Assert.Equal(1, node.Count("signrawtransactionwithwallet"));
        Assert.Equal(2, node.Count("signrawtransaction"));
        Assert.Equal(1, node.Count("getaddressinfo"));
        Assert.Equal(2, node.Count("validateaddress"));
        // One unnamed wallet: everything goes to the node's own address.
        Assert.All(node.Calls, c => Assert.Equal("/", c.Path));
    }

    [Fact]
    public async Task A_dialect_shared_by_the_chain_client_and_the_wallet_is_learnt_once()
    {
        var node = WalletNode(old: true);
        var rpc = Connect(node);
        var dialect = new NodeDialect(rpc);
        var first = new RpcFundingWallet(rpc, "swap", dialect: dialect);
        var second = new RpcFundingWallet(rpc, "swap", dialect: dialect);

        await first.NewPayoutScriptAsync();
        await second.NewPayoutScriptAsync();

        Assert.Equal(1, node.Count("getaddressinfo"));
    }

    // ---------------------------------------------------------------- coins reserved for a funding that fails

    private static void AssertReleased(Node node)
    {
        var unlock = Assert.Single(node.Calls, c => c.Method == "lockunspent");
        Assert.Equal($$"""lockunspent[true,[{"txid":"{{TxA}}","vout":0},{"txid":"{{TxB}}","vout":2}]]""", unlock.ToString());
        Assert.Equal("/wallet/swap", unlock.Path);
        Assert.Equal("""decoderawtransaction["0200funded"]""", node.Calls.Single(c => c.Method == "decoderawtransaction").ToString());
    }

    [Fact]
    public async Task When_the_wallet_refuses_to_sign_the_coins_it_reserved_are_released()
    {
        // -13: the wallet is locked with a passphrase.
        var node = WalletNode(over: c => c.Method == "signrawtransactionwithwallet" ? new Refusal(-13, "Please enter the wallet passphrase with walletpassphrase first.") : null);
        var wallet = new RpcFundingWallet(Connect(node), "swap");

        var error = await Assert.ThrowsAsync<RpcException>(() => wallet.PrepareFundingAsync("51", 100_000_000));

        Assert.Equal(-13, error.Code);
        AssertReleased(node);
    }

    [Fact]
    public async Task When_the_signature_is_not_complete_the_coins_are_released()
    {
        var node = WalletNode(over: c => c.Method == "signrawtransactionwithwallet" ? """{"hex":"0200funded","complete":false}""" : null);
        var wallet = new RpcFundingWallet(Connect(node), "swap");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => wallet.PrepareFundingAsync("51", 100_000_000));

        Assert.Contains("could not sign", error.Message);
        AssertReleased(node);
    }

    [Fact]
    public async Task When_the_node_stops_answering_at_the_signing_the_release_is_still_tried()
    {
        var node = WalletNode(over: c => c.Method == "signrawtransactionwithwallet" ? new HttpRequestException("connection reset") : null);
        var wallet = new RpcFundingWallet(Connect(node), "swap");

        await Assert.ThrowsAsync<HttpRequestException>(() => wallet.PrepareFundingAsync("51", 100_000_000));

        AssertReleased(node);
    }

    [Fact]
    public async Task When_the_caller_gives_up_during_the_signing_the_coins_are_still_released()
    {
        using var caller = new CancellationTokenSource();
        var node = WalletNode(over: c =>
        {
            if (c.Method != "signrawtransactionwithwallet") return null;
            caller.Cancel();
            return new OperationCanceledException(caller.Token);
        });
        var wallet = new RpcFundingWallet(Connect(node), "swap");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wallet.PrepareFundingAsync("51", 100_000_000, caller.Token));

        // The release has a time limit of its own: the caller's cancelled token does not stop it.
        AssertReleased(node);
    }

    [Theory]
    [InlineData("decoderawtransaction")]
    [InlineData("lockunspent")]
    public async Task A_release_that_fails_does_not_hide_why_the_funding_failed(string failing)
    {
        var node = WalletNode(over: c =>
            c.Method == "signrawtransactionwithwallet" ? new Refusal(-13, "wallet locked")
            : c.Method == failing ? new HttpRequestException("connection reset")
            : null);
        var wallet = new RpcFundingWallet(Connect(node), "swap");

        var error = await Assert.ThrowsAsync<RpcException>(() => wallet.PrepareFundingAsync("51", 100_000_000));

        Assert.Equal("wallet locked", error.Message);
    }

    [Theory]
    [InlineData("decodescript")]
    [InlineData("createrawtransaction")]
    [InlineData("fundrawtransaction")]
    public async Task A_failure_before_any_coin_is_reserved_releases_nothing(string failing)
    {
        // -4 from fundrawtransaction: not enough funds. Nothing was reserved.
        var node = WalletNode(over: c => c.Method == failing ? new Refusal(-4, "Insufficient funds") : null);
        var wallet = new RpcFundingWallet(Connect(node), "swap");

        await Assert.ThrowsAsync<RpcException>(() => wallet.PrepareFundingAsync("51", 100_000_000));

        Assert.Equal(0, node.Count("lockunspent"));
        Assert.Equal(0, node.Count("decoderawtransaction"));
    }

    [Fact]
    public async Task On_an_older_node_a_failed_signing_releases_the_coins_through_the_nodes_only_wallet()
    {
        var node = WalletNode(old: true, over: c => c.Method == "signrawtransaction" ? """{"hex":"0200funded","complete":false}""" : null);
        var wallet = new RpcFundingWallet(Connect(node), JsonRpcConnection.OnlyWallet);

        await Assert.ThrowsAsync<InvalidOperationException>(() => wallet.PrepareFundingAsync("51", 100_000_000));

        var unlock = Assert.Single(node.Calls, c => c.Method == "lockunspent");
        Assert.Equal("/", unlock.Path);
        Assert.True(unlock.Parameters[0]!.GetValue<bool>());
    }

    [Fact]
    public async Task Coins_reserved_for_a_funding_that_will_not_be_sent_are_released_on_request_and_a_node_that_is_gone_is_a_plain_no()
    {
        var node = WalletNode();
        var wallet = new RpcFundingWallet(Connect(node), "swap");

        Assert.True(await wallet.ReleaseFundingAsync("0200funded"));
        AssertReleased(node);

        var gone = WalletNode(over: c => new HttpRequestException("connection refused"));
        Assert.False(await new RpcFundingWallet(Connect(gone), "swap").ReleaseFundingAsync("0200funded"));
    }

    // ---------------------------------------------------------------- one definition of each code

    [Fact]
    public void The_error_codes_are_the_nodes_own()
    {
        Assert.Equal(-32601, RpcErrorCodes.MethodNotFound);
        Assert.Equal(-1, RpcErrorCodes.Misc);
        Assert.Equal(-3, RpcErrorCodes.WrongType);
        Assert.Equal(-8, RpcErrorCodes.InvalidParameter);
        Assert.Equal(-27, RpcErrorCodes.AlreadyInChain);
        Assert.True(RpcErrorCodes.IsArgumentRefusal(-1) && RpcErrorCodes.IsArgumentRefusal(-3) && RpcErrorCodes.IsArgumentRefusal(-8));
        Assert.False(RpcErrorCodes.IsArgumentRefusal(-32601) || RpcErrorCodes.IsArgumentRefusal(-5) || RpcErrorCodes.IsArgumentRefusal(-28));
    }

    [Fact]
    public void No_class_but_the_dialect_and_the_code_list_knows_a_nodes_quirks()
    {
        var folder = Path.Combine(SourceFolder(), "BlzAtomicSwap.Core", "Rpc");
        foreach (var file in new[] { "RpcChainClient.cs", "RpcFundingWallet.cs" })
        {
            var text = File.ReadAllText(Path.Combine(folder, file));
            Assert.DoesNotContain("-32601", text);
            Assert.DoesNotContain("MethodNotFound", text);
            Assert.DoesNotContain("signrawtransaction", text);
            Assert.DoesNotContain("validateaddress", text);
            Assert.DoesNotContain("getblockchaininfo", text);
            Assert.DoesNotContain("\"boolean\"", text);
            Assert.DoesNotContain("\"already\"", text);
        }
        Assert.DoesNotContain("\"boolean\"", File.ReadAllText(Path.Combine(folder, "NodeDialect.cs")));
    }

    private static string SourceFolder([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, ".."));
}
