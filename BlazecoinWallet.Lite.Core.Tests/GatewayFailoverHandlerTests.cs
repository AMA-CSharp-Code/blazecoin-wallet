using System.Net;
using System.Text;
using BlazecoinWallet.Lite.Data;

namespace BlazecoinWallet.Lite.Tests;

/// <summary>
/// The client-side gateway failover contract (Electrum model): dead gateways are skipped,
/// the last good one is remembered (sticky), request bodies survive the retry intact, an
/// HTTP error response is an ANSWER (never a failover trigger) — except a server error to a
/// READ, which is "I cannot tell you" and goes to the next gateway once (bug-bounty report
/// 2026-12-23) — and when every gateway is down the delivery failure propagates.
/// </summary>
public class GatewayFailoverHandlerTests
{
    /// <summary>Scripted inner transport: per-host behavior + call/body capture.</summary>
    private sealed class ScriptedTransport : HttpMessageHandler
    {
        public readonly Dictionary<string, Func<HttpResponseMessage>> Hosts = new();
        public readonly List<string> Calls = [];
        public string? LastBodySeen;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add(request.RequestUri!.Host);
            if (request.Content != null)
                LastBodySeen = await request.Content.ReadAsStringAsync(ct);
            return Hosts.TryGetValue(request.RequestUri.Host, out var f)
                ? f()
                : throw new HttpRequestException($"no route to {request.RequestUri.Host}");
        }
    }

    private static HttpClient Client(ScriptedTransport transport, params string[] gateways)
    {
        var failover = new GatewayFailoverHandler(gateways, transport);
        return new HttpClient(failover) { BaseAddress = failover.Primary };
    }

    [Fact]
    public async Task Dead_primary_fails_over_and_the_survivor_becomes_sticky()
    {
        var transport = new ScriptedTransport();
        transport.Hosts["b.test"] = () => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent("from-b") };
        var client = Client(transport, "https://a.test/", "https://b.test/");

        var first = await client.GetStringAsync("indexer/api/x");
        Assert.Equal("from-b", first);
        Assert.Equal(new[] { "a.test", "b.test" }, transport.Calls);

        transport.Calls.Clear();
        await client.GetStringAsync("indexer/api/y");
        Assert.Equal(new[] { "b.test" }, transport.Calls); // sticky — no re-probe of the dead one
    }

    [Fact]
    public async Task Post_body_survives_the_failover_retry()
    {
        var transport = new ScriptedTransport();
        transport.Hosts["b.test"] = () => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent("{}") };
        var client = Client(transport, "https://a.test/", "https://b.test/");

        var res = await client.PostAsync("api/tx/broadcast",
            new StringContent("{\"hex\":\"cafe\"}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("{\"hex\":\"cafe\"}", transport.LastBodySeen);
    }

    [Fact]
    public async Task An_http_error_is_an_answer_not_an_outage()
    {
        var transport = new ScriptedTransport();
        transport.Hosts["a.test"] = () => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
        transport.Hosts["b.test"] = () => new HttpResponseMessage(HttpStatusCode.OK);
        var client = Client(transport, "https://a.test/", "https://b.test/");

        var res = await client.GetAsync("api/tx/broadcast");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode); // a's verdict stands
        Assert.Equal(new[] { "a.test" }, transport.Calls);                // b never consulted
    }

    [Theory]
    [InlineData("http://gateway.example.com/")]       // cleartext off-box — MITM risk
    [InlineData("ftp://gateway.example.com/")]         // wrong scheme entirely
    public void A_non_https_off_box_gateway_is_rejected(string url)
    {
        Assert.Throws<ArgumentException>(() =>
            new GatewayFailoverHandler([url], new HttpClientHandler()));
    }

    [Theory]
    [InlineData("https://gateway.example.com/")]       // https anywhere
    [InlineData("http://localhost:7002/")]             // loopback http (dev / emulator)
    [InlineData("http://127.0.0.1:7002/")]
    public void Https_or_loopback_gateways_are_accepted(string url)
    {
        var ex = Record.Exception(() => new GatewayFailoverHandler([url], new HttpClientHandler()));
        Assert.Null(ex);
    }

    [Fact]
    public async Task Every_gateway_down_propagates_the_delivery_failure()
    {
        var transport = new ScriptedTransport();
        var client = Client(transport, "https://a.test/", "https://b.test/");

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("indexer/api/x"));
        Assert.Equal(new[] { "a.test", "b.test" }, transport.Calls); // both were tried
    }

    // ── a server error is not an answer to a read (bug-bounty report 2026-12-23) ──

    private static Func<HttpResponseMessage> Answers(HttpStatusCode status, string body = "") =>
        () => new HttpResponseMessage(status) { Content = new StringContent(body) };

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]      // the gateway's own "index not ready"
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task A_server_error_to_a_read_goes_to_the_next_gateway_which_becomes_sticky(HttpStatusCode error)
    {
        var transport = new ScriptedTransport();
        transport.Hosts["a.test"] = Answers(error, "from-a");
        transport.Hosts["b.test"] = Answers(HttpStatusCode.OK, "from-b");
        var client = Client(transport, "https://a.test/", "https://b.test/");

        using var request = new HttpRequestMessage(HttpMethod.Get, "indexer/api/address/B/utxos");
        using var response = await client.SendAsync(request);

        Assert.Equal("from-b", await response.Content.ReadAsStringAsync());   // was a's error, and b never asked
        Assert.Equal(new[] { "a.test", "b.test" }, transport.Calls);          // each gateway once
        Assert.True(request.Options.TryGetValue(GatewayRouting.AnsweredBy, out var by));
        Assert.Equal(new Uri("https://b.test/"), by);

        transport.Calls.Clear();
        await client.GetStringAsync("indexer/api/y");
        Assert.Equal(new[] { "b.test" }, transport.Calls);                    // the one that works is kept
    }

    [Fact]
    public async Task When_every_gateway_answers_a_server_error_the_first_is_handed_back_and_the_preference_stays()
    {
        var transport = new ScriptedTransport();
        transport.Hosts["a.test"] = Answers(HttpStatusCode.ServiceUnavailable, "a-not-ready");
        transport.Hosts["b.test"] = Answers(HttpStatusCode.InternalServerError, "b-broke");
        transport.Hosts["c.test"] = Answers(HttpStatusCode.BadGateway, "c-proxy");
        var client = Client(transport, "https://a.test/", "https://b.test/", "https://c.test/");

        using var request = new HttpRequestMessage(HttpMethod.Get, "indexer/api/x");
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("a-not-ready", await response.Content.ReadAsStringAsync());   // still readable: not disposed
        Assert.Equal(new[] { "a.test", "b.test", "c.test" }, transport.Calls);     // once each, no second lap
        Assert.True(request.Options.TryGetValue(GatewayRouting.AnsweredBy, out var by));
        Assert.Equal(new Uri("https://a.test/"), by);

        transport.Calls.Clear();
        transport.Hosts["a.test"] = Answers(HttpStatusCode.OK, "a-back");
        Assert.Equal("a-back", await client.GetStringAsync("indexer/api/y"));
        Assert.Equal(new[] { "a.test" }, transport.Calls);                         // a is still asked first
    }

    [Fact]
    public async Task A_server_error_then_an_unreachable_gateway_hands_back_the_error_not_an_exception()
    {
        var transport = new ScriptedTransport();
        transport.Hosts["a.test"] = Answers(HttpStatusCode.ServiceUnavailable);
        var client = Client(transport, "https://a.test/", "https://b.test/");      // b: no route

        using var response = await client.GetAsync("indexer/api/x");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(new[] { "a.test", "b.test" }, transport.Calls);
    }

    [Fact]
    public async Task An_unreachable_gateway_then_a_server_error_hands_back_the_error_and_the_preference_stays()
    {
        var transport = new ScriptedTransport();
        transport.Hosts["b.test"] = Answers(HttpStatusCode.InternalServerError);
        var client = Client(transport, "https://a.test/", "https://b.test/");      // a: no route

        using var response = await client.GetAsync("indexer/api/x");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        transport.Calls.Clear();
        using var again = await client.GetAsync("indexer/api/y");
        Assert.Equal(new[] { "a.test", "b.test" }, transport.Calls);               // b did not become "what works"
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]         // "slow down" is an answer, not a reason to ask next door
    [InlineData(HttpStatusCode.NotFound)]                // "never seen"
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task A_client_error_to_a_read_is_an_answer_and_nobody_else_is_asked(HttpStatusCode answer)
    {
        var transport = new ScriptedTransport();
        transport.Hosts["a.test"] = Answers(answer);
        transport.Hosts["b.test"] = Answers(HttpStatusCode.OK);
        var client = Client(transport, "https://a.test/", "https://b.test/");

        for (var i = 0; i < 3; i++)
        {
            using var response = await client.GetAsync("indexer/api/address/B/utxos");
            Assert.Equal(answer, response.StatusCode);
        }

        Assert.Equal(new[] { "a.test", "a.test", "a.test" }, transport.Calls);     // b never consulted, a not retried
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task A_server_error_to_a_broadcast_is_left_to_the_broadcasts_own_rule(HttpStatusCode error)
    {
        var transport = new ScriptedTransport();
        transport.Hosts["a.test"] = Answers(error);
        transport.Hosts["b.test"] = Answers(HttpStatusCode.OK);
        var client = Client(transport, "https://a.test/", "https://b.test/");

        using var response = await client.PostAsync("api/tx/broadcast",
            new StringContent("{\"hex\":\"cafe\"}", Encoding.UTF8, "application/json"));

        Assert.Equal(error, response.StatusCode);                                  // not sent twice by this handler
        Assert.Equal(new[] { "a.test" }, transport.Calls);
    }

    [Fact]
    public async Task A_second_opinion_passes_over_a_server_error_without_moving_the_preference()
    {
        var transport = new ScriptedTransport();
        transport.Hosts["a.test"] = Answers(HttpStatusCode.OK, "from-a");
        transport.Hosts["b.test"] = Answers(HttpStatusCode.ServiceUnavailable, "b-not-ready");
        transport.Hosts["c.test"] = Answers(HttpStatusCode.OK, "from-c");
        var client = Client(transport, "https://a.test/", "https://b.test/", "https://c.test/");

        using var request = new HttpRequestMessage(HttpMethod.Get, "indexer/api/outputs/spends?o=x:0");
        request.Options.Set(GatewayRouting.Exclude, [new Uri("https://a.test/")]);
        using var response = await client.SendAsync(request);

        Assert.Equal("from-c", await response.Content.ReadAsStringAsync());
        Assert.Equal(new[] { "b.test", "c.test" }, transport.Calls);               // a was never asked: it is the one being checked
        Assert.True(request.Options.TryGetValue(GatewayRouting.AnsweredBy, out var by));
        Assert.Equal(new Uri("https://c.test/"), by);

        transport.Calls.Clear();
        Assert.Equal("from-a", await client.GetStringAsync("indexer/api/y"));
        Assert.Equal(new[] { "a.test" }, transport.Calls);                         // ordinary reads still start at a
    }

    [Fact]
    public async Task A_second_opinion_with_only_a_server_error_to_show_hands_that_back()
    {
        var transport = new ScriptedTransport();
        transport.Hosts["a.test"] = Answers(HttpStatusCode.OK);
        transport.Hosts["b.test"] = Answers(HttpStatusCode.ServiceUnavailable);
        var client = Client(transport, "https://a.test/", "https://b.test/");

        using var request = new HttpRequestMessage(HttpMethod.Get, "indexer/api/headers/5?count=1");
        request.Options.Set(GatewayRouting.Exclude, [new Uri("https://a.test/")]);
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);      // b's reply, as it always was
        Assert.Equal(new[] { "b.test" }, transport.Calls);
        Assert.True(request.Options.TryGetValue(GatewayRouting.AnsweredBy, out var by));
        Assert.Equal(new Uri("https://b.test/"), by);
    }

    [Fact]
    public async Task The_callers_cancellation_after_a_server_error_is_still_the_callers_cancellation()
    {
        var transport = new StallingTransport { StallHost = "b.test" };
        transport.ErrorHost = "a.test";
        using var client = BudgetedClient(transport, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10),
            "https://a.test/", "https://b.test/");
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("indexer/api/x", caller.Token));

        Assert.Equal(new[] { "a.test", "b.test" }, transport.Calls);
    }


    // ── per-attempt budgets (RequestTimeoutHandler sits INSIDE the failover, 2026-10-27) ──

    /// <summary>A gateway that accepts the connection and never answers, honouring cancellation.</summary>
    private sealed class StallingTransport : HttpMessageHandler
    {
        public readonly List<string> Calls = [];
        public readonly List<RequestBudget?> BudgetsSeen = [];
        public string? StallHost;
        /// <summary>A host that answers 503 at once.</summary>
        public string? ErrorHost;
        public TimeSpan Stall = TimeSpan.FromSeconds(10);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add(request.RequestUri!.Host);
            BudgetsSeen.Add(request.Options.TryGetValue(RequestTimeoutHandler.Budget, out var b) ? b : null);
            if (request.RequestUri.Host == ErrorHost) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (request.RequestUri.Host == StallHost) await Task.Delay(Stall, ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("from-" + request.RequestUri.Host) };
        }
    }

    private static HttpClient BudgetedClient(HttpMessageHandler transport, TimeSpan defaultBudget, TimeSpan traceBudget, params string[] gateways)
    {
        // The composition root's shape: failover OUTSIDE, budgets INSIDE (per attempt), client ceiling off.
        var failover = new GatewayFailoverHandler(gateways, new RequestTimeoutHandler(defaultBudget, traceBudget, transport));
        return new HttpClient(failover) { BaseAddress = failover.Primary, Timeout = Timeout.InfiniteTimeSpan };
    }

    [Fact]
    public async Task A_gateway_that_accepts_but_never_answers_is_failed_over_after_its_budget()
    {
        var transport = new StallingTransport { StallHost = "a.test" };
        using var client = BudgetedClient(transport, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5),
            "https://a.test/", "https://b.test/");

        var started = DateTime.UtcNow;
        var answer = await client.GetStringAsync("indexer/api/x");

        Assert.Equal("from-b.test", answer);
        Assert.Equal(new[] { "a.test", "b.test" }, transport.Calls);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3), "the stall was cut at the budget, not waited out");
    }

    [Fact]
    public async Task The_requests_budget_rides_along_to_the_retry()
    {
        var transport = new StallingTransport { StallHost = "a.test" };
        using var client = BudgetedClient(transport, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200),
            "https://a.test/", "https://b.test/");

        using var request = new HttpRequestMessage(HttpMethod.Get, "indexer/api/address/B/ancestry");
        request.Options.Set(RequestTimeoutHandler.Budget, RequestBudget.Trace);
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // Both attempts were timed under the TRACE budget — the option survived the re-send.
        Assert.Equal(new RequestBudget?[] { RequestBudget.Trace, RequestBudget.Trace }, transport.BudgetsSeen);
    }

    [Fact]
    public async Task The_callers_own_cancellation_is_not_a_failover_trigger()
    {
        var transport = new StallingTransport { StallHost = "a.test" };
        using var client = BudgetedClient(transport, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10),
            "https://a.test/", "https://b.test/");
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("indexer/api/x", caller.Token));

        Assert.Equal(new[] { "a.test" }, transport.Calls);   // the user said stop — nobody else is asked
    }

    [Fact]
    public async Task Every_gateway_stalling_propagates_the_timeout_after_trying_each()
    {
        var transport = new EverythingStalls();
        using var client = BudgetedClient(transport, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50),
            "https://a.test/", "https://b.test/");

        var ex = await Assert.ThrowsAsync<TaskCanceledException>(() => client.GetAsync("indexer/api/x"));

        Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.Equal(new[] { "a.test", "b.test" }, transport.Calls);   // both were given their budget
    }

    private sealed class EverythingStalls : HttpMessageHandler
    {
        public readonly List<string> Calls = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add(request.RequestUri!.Host);
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
