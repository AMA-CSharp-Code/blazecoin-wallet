using System.Net;
using System.Text;
using BlazecoinWallet.Lite.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;

namespace BlazecoinWallet.Lite.Tests;

/// <summary>
/// Bug-bounty reports 2026-12-19, the parts outside the read path (those are in
/// ReadPathVerificationTests.Round22): the guessing wait and the device clock, the PIN changed
/// without the PIN, watched balances, and the size of a gateway's answer.
/// </summary>
public class BountyRound22LiteTests
{
    // ════════════════════════ the wait is served in real time ════════════════════════

    private static void Trip(AttemptLimiter limiter) { while (!limiter.Miss()) { } }

    [Fact]
    public void Only_time_that_passes_ends_a_wait()
    {
        var time = new FakeElapsedClock();
        var limiter = new AttemptLimiter(clock: time);
        Trip(limiter);

        Assert.Equal(AttemptLimiter.Lockout, limiter.Wait);
        time.Pass(TimeSpan.FromSeconds(29));
        Assert.Equal(TimeSpan.FromSeconds(1), limiter.Wait);
        time.Pass(TimeSpan.FromSeconds(1));
        Assert.Null(limiter.Wait);
    }

    [Fact]
    public void The_limiter_has_no_way_to_read_the_date()
    {
        // The report: the wait was "locked until" a date, so setting the phone's clock forward ended
        // it. The date cannot be faked in a test, so hold the source to it.
        var source = string.Join('\n', File.ReadLines(RepoFile("BlazecoinWallet.Lite.Core", "AttemptLimiter.cs"))
            .Where(l => !l.TrimStart().StartsWith("//")));
        Assert.DoesNotContain("DateTime", source);
        Assert.Contains("DateTime", File.ReadAllText(RepoFile("BlazecoinWallet.Lite.Core", "AttemptState.cs")));   // the old form is read there, once
    }

    [Fact]
    public void Closing_the_app_does_not_end_a_wait_and_the_time_it_was_closed_counts_where_the_counter_runs_on()
    {
        var time = new FakeElapsedClock();
        var stored = new InMemoryAttemptLimiterState();
        Trip(new AttemptLimiter(stored, time));

        time.Pass(TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.FromSeconds(20), new AttemptLimiter(stored, time).Wait);
    }

    [Fact]
    public void When_the_counter_starts_over_the_rest_of_the_wait_is_served_from_there()
    {
        var time = new FakeElapsedClock();
        var stored = new InMemoryAttemptLimiterState();
        var limiter = new AttemptLimiter(stored, time);
        Trip(limiter);
        time.Pass(TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.FromSeconds(20), limiter.Wait);      // looked at: ten seconds are noted

        time.Restart(already: TimeSpan.FromDays(3));               // a new run, whatever it has on it
        var after = new AttemptLimiter(stored, time);
        time.Pass(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(15), after.Wait);        // runs on from the start, not from the first try
        time.Pass(TimeSpan.FromSeconds(15));
        Assert.Null(after.Wait);

        time.Restart();
        Assert.Null(new AttemptLimiter(stored, time).Wait);        // a served wait stays served
    }

    [Fact]
    public void Starting_the_counter_over_again_and_again_buys_nothing()
    {
        var time = new FakeElapsedClock();
        var stored = new InMemoryAttemptLimiterState();
        Trip(new AttemptLimiter(stored, time));

        for (var i = 0; i < 50; i++) { time.Restart(TimeSpan.FromHours(i)); Assert.Equal(AttemptLimiter.Lockout, new AttemptLimiter(stored, time).Wait); }
    }

    [Fact]
    public void A_reading_that_went_backwards_adds_nothing_to_the_wait()
    {
        var time = new FakeElapsedClock();
        var limiter = new AttemptLimiter(clock: time);
        Trip(limiter);
        time.Pass(TimeSpan.FromHours(-2));
        Assert.Equal(AttemptLimiter.Lockout, limiter.Wait);
    }

    [Fact]
    public void The_default_clock_runs_forward_and_names_each_start()
    {
        var clock = new ProcessElapsedClock();
        var first = clock.Read();
        Thread.Sleep(20);
        var second = clock.Read();

        Assert.Equal(first.Run, second.Run);
        Assert.True(second.Elapsed > first.Elapsed);
        Assert.NotEqual(first.Run, new ProcessElapsedClock().Read().Run);
    }

    // ── what is stored ──

    private static readonly DateTime Now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void The_stored_text_reads_back_as_it_was()
    {
        var state = new AttemptState(3, 4, TimeSpan.FromMinutes(7), new ElapsedReading("boot-12", TimeSpan.FromHours(9)));
        Assert.Equal(state, AttemptState.Parse(state.ToText(), Now));
        Assert.Equal(AttemptState.None, AttemptState.Parse(AttemptState.None.ToText(), Now));
    }

    [Fact]
    public void A_wait_stored_by_an_earlier_version_is_carried_over()
    {
        string Old(int misses, int trips, DateTime until) => $"{misses}|{trips}|{until.Ticks}";

        var running = AttemptState.Parse(Old(0, 4, Now.AddMinutes(10)), Now);
        Assert.Equal((0, 4, TimeSpan.FromMinutes(10)), (running.Misses, running.Trips, running.WaitLeft));
        Assert.Equal(TimeSpan.FromMinutes(10), new AttemptLimiter(StoreOf(running), new FakeElapsedClock()).Wait);

        Assert.Equal(TimeSpan.Zero, AttemptState.Parse(Old(2, 4, Now.AddMinutes(-1)), Now).WaitLeft);   // served: not served again
        Assert.Equal(2, AttemptState.Parse(Old(2, 4, Now.AddMinutes(-1)), Now).Misses);
        Assert.Equal(TimeSpan.FromMinutes(15), AttemptState.Parse(Old(0, 4, Now.AddDays(9)), Now).WaitLeft);   // never more than it earned
        Assert.Equal(AttemptState.None, AttemptState.Parse(Old(0, 0, DateTime.MinValue), Now));
    }

    private static InMemoryAttemptLimiterState StoreOf(AttemptState s) { var store = new InMemoryAttemptLimiterState(); store.Save(s); return store; }

    [Theory]
    [InlineData(null), InlineData(""), InlineData("junk"), InlineData("1|2"), InlineData("2|1|1|-5|run|0"), InlineData("2|-1|1|5|run|0")]
    [InlineData("3|1|1|5|run|0"), InlineData("2|1|1|5|run|99999999999999999999"), InlineData("1|1|99999999999999999999")]
    public void Unreadable_text_is_the_empty_state(string? text) => Assert.Equal(AttemptState.None, AttemptState.Parse(text, Now));

    [Fact]
    public void Extreme_numbers_in_the_stored_text_do_not_throw()
    {
        Assert.Equal(TimeSpan.FromHours(1), AttemptState.Parse($"0|9|{long.MaxValue}", Now).WaitLeft);
        var odd = AttemptState.Parse($"2|0|9|{long.MaxValue}|run-1|{long.MaxValue}", Now);
        Assert.Equal(TimeSpan.FromHours(1), new AttemptLimiter(StoreOf(odd), new FakeElapsedClock()).Wait);
    }

    // ════════════════════════ the PIN is changed only past the second look ════════════════════════

    private sealed class Password(string? password) : IWalletPassword
    {
        public Task<bool> IsSetAsync() => Task.FromResult(password != null);
        public async Task<bool> CheckAsync(string candidate) { await Task.Yield(); return candidate == password; }
    }

    private static (InMemoryPinLock Pin, AttemptLimiter Attempts, FakeElapsedClock Time, SecondLook Look, PinChanger Changer) Changing(string? pin, string? password = null)
    {
        var lockPin = new InMemoryPinLock();
        if (pin != null) lockPin.Set(pin);
        var time = new FakeElapsedClock();
        var attempts = new AttemptLimiter(clock: time);
        var look = new SecondLook(lockPin, new Password(password), attempts);
        return (lockPin, attempts, time, look, new PinChanger(lockPin, look));
    }

    [Theory, InlineData(null), InlineData(""), InlineData("0000")]
    public async Task Without_the_current_pin_it_is_neither_changed_nor_removed(string? answer)
    {
        var w = Changing("4821");

        Assert.False((await w.Changer.SetAsync(answer, "0000")).Passed);
        Assert.False((await w.Changer.RemoveAsync(answer)).Passed);

        Assert.True(w.Pin.Verify("4821"));
        Assert.False(w.Pin.Verify("0000"));
    }

    [Fact]
    public async Task With_the_current_pin_it_is_changed_and_removed()
    {
        var w = Changing("4821");
        Assert.True((await w.Changer.SetAsync("4821", "9999")).Passed);
        Assert.True(w.Pin.Verify("9999"));
        Assert.True((await w.Changer.RemoveAsync("9999")).Passed);
        Assert.False(w.Pin.IsSet);
    }

    [Fact]
    public async Task A_first_pin_needs_no_answer_where_there_is_nothing_to_ask()
    {
        var w = Changing(null);
        Assert.Equal(RevealChallenge.None, await w.Changer.ChallengeAsync());
        Assert.True((await w.Changer.SetAsync(null, "4821")).Passed);
        Assert.True(w.Pin.Verify("4821"));
    }

    [Fact]
    public async Task Guessing_at_the_pin_here_is_under_the_same_limit()
    {
        var w = Changing("4821");
        for (var i = 1; i < AttemptLimiter.MaxMisses; i++) await w.Changer.RemoveAsync("0000");
        Assert.Equal(AttemptLimiter.TrippedMessage, (await w.Changer.SetAsync("0000", "1111")).Error);

        Assert.False((await w.Changer.RemoveAsync("4821")).Passed);     // not even the right one while the wait runs
        Assert.True(w.Pin.IsSet);
        w.Time.Pass(AttemptLimiter.Lockout);
        Assert.True((await w.Changer.RemoveAsync("4821")).Passed);
    }

    [Fact]
    public async Task A_new_pin_that_is_too_short_costs_no_try()
    {
        var w = Changing("4821");
        for (var i = 0; i < 20; i++) Assert.Equal("Use at least 4 digits.", (await w.Changer.SetAsync("0000", "123")).Error);
        Assert.Null(w.Attempts.Wait);
    }

    [Fact]
    public async Task A_pin_of_ones_own_cannot_be_used_to_clear_the_count_of_wrong_passwords()
    {
        // Found while fixing: in a password wallet a first PIN took no answer, and the right PIN
        // clears the count the password shares. Four guesses, one's own PIN, four more, for ever.
        var w = Changing(null, password: "correct horse");
        Assert.Equal(RevealChallenge.Password, await w.Changer.ChallengeAsync());

        Assert.False((await w.Changer.SetAsync(null, "0000")).Passed);
        Assert.False(w.Pin.IsSet);
        for (var i = 1; i < AttemptLimiter.MaxMisses; i++) await w.Look.PassAsync("guess");
        Assert.NotNull(w.Attempts.Wait);                                // the refused PIN counted as a miss too
    }

    [Fact]
    public async Task Answers_sent_all_at_once_are_still_counted_one_by_one()
    {
        var w = Changing(null, password: "correct horse");
        var all = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => w.Look.PassAsync(i == 19 ? "correct horse" : "guess")));

        Assert.All(all, r => Assert.False(r.Passed));                   // the right one came after the fifth miss
        Assert.Equal(15, all.Count(r => r.Error!.Contains("wait")));
    }

    // ════════════════════════ watched balances ════════════════════════

    private static string Xpub => LiteHdWallet.Restore(MinedBlockFixture.Mnemonic).GetAccountXpub();

    private sealed class Source(Func<int, AddressLookup> answer, bool gateway = true) : IChainReader, IAddressLookup
    {
        public int Calls;
        public bool SupportsHistory => true;
        public bool SupportsChainVerification => gateway;
        public Task<AddressLookup> LookUpAddressAsync(string address, CancellationToken ct = default) => Task.FromResult(answer(Calls++));
        public async Task<LiteAddressSummary?> GetAddressAsync(string a, CancellationToken ct = default) => (await LookUpAddressAsync(a, ct)).Summary;
        public Task<IReadOnlyList<LiteChainUtxo>> GetUtxosAsync(string a, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<LiteChainUtxo>>([]);
        public Task<IReadOnlyList<LiteHistoryEntry>> GetHistoryAsync(string a, int p = 1, int ps = 25, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<LiteHistoryEntry>>([]);
        public Task<string?> GetRawTransactionHexAsync(string t, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> GetTxOutProofAsync(string t, CancellationToken ct = default) => Task.FromResult<string?>(null);
    }

    private static AddressLookup Used(long sats) => new(true, new LiteAddressSummary(sats, sats, 0, 1));
    private static readonly AddressLookup Unused = new(true, null);
    private static WatchEntry Address => new("Cold", MinedBlockFixture.Receive0, "address");
    private static WatchEntry Account => new("Account", Xpub, "xpub");
    private static Task<WatchBalance> Read(Source s, WatchEntry e) => new WatchBalances(s, s).ReadAsync(e);

    [Fact]
    public async Task A_gateways_figure_is_marked_unproven_and_ones_own_nodes_is_not()
    {
        Assert.Equal(new WatchBalance(500, Unproven: true), await Read(new Source(_ => Used(500)), Address));
        Assert.Equal(new WatchBalance(500, Unproven: false), await Read(new Source(_ => Used(500), gateway: false), Address));
        Assert.Equal(0, (await Read(new Source(_ => Unused), Address)).Satoshis);
    }

    [Fact]
    public async Task A_failed_read_is_no_balance_not_zero()
    {
        Assert.Null((await Read(new Source(_ => default), Address)).Satoshis);

        var dropsOut = new Source(i => i < 3 ? Used(100) : default);
        Assert.Null((await Read(dropsOut, Account)).Satoshis);          // part of a total is not the total
        Assert.Equal(4, dropsOut.Calls);                                // and nobody is asked 1,000 times
    }

    [Fact]
    public async Task An_xpub_scan_adds_up_used_addresses_and_stops_after_the_gap()
    {
        var s = new Source(i => i is 0 or 7 ? Used(100) : Unused);
        Assert.Equal(new WatchBalance(200, true), await Read(s, Account));
        Assert.Equal(8 + WatchBalances.GapLimit, s.Calls);
    }

    [Fact]
    public async Task A_gateway_that_calls_every_address_used_is_stopped_at_the_wallets_own_limit()
    {
        var s = new Source(_ => Used(0));
        Assert.True((await Read(s, Account)).StoppedAtLimit);
        Assert.Equal(200, s.Calls);                                     // was 1,000
    }

    // ════════════════════════ the size of an answer ════════════════════════

    private sealed class Wire(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public readonly List<string> Asked = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            lock (Asked) Asked.Add(r.RequestUri!.Host);
            return Task.FromResult(reply(r));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>A body that never says how long it is and never ends.</summary>
    private sealed class Endless : HttpContent
    {
        public long Written;
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream s, TransportContext? c) => SerializeToStreamAsync(s, c, default);
        protected override async Task SerializeToStreamAsync(Stream s, TransportContext? c, CancellationToken ct)
        {
            var chunk = new byte[64 * 1024];
            while (true) { await s.WriteAsync(chunk, ct); Written += chunk.Length; }
        }
    }

    private static HttpClient Client(HttpMessageHandler wire, long max, params string[] gateways)
    {
        var failover = new GatewayFailoverHandler(gateways,
            new RequestTimeoutHandler(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20), new ResponseSizeLimitHandler(wire, max)));
        return new HttpClient(failover) { BaseAddress = failover.Primary, Timeout = Timeout.InfiniteTimeSpan };
    }

    [Fact]
    public async Task An_answer_over_the_limit_sends_the_question_to_the_next_gateway()
    {
        var endless = new Endless();
        var wire = new Wire(r => r.RequestUri!.Host == "a.test"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = endless }
            : Json("""{"balance":7,"totalReceived":7,"totalSent":0,"txCount":1}"""));
        var indexer = new IndexerDataService(Client(wire, 1_000_000, "https://a.test/", "https://b.test/"), NullLogger<IndexerDataService>.Instance);

        Assert.Equal(7, (await indexer.GetAddressAsync("Bx"))!.Balance);
        Assert.Equal(["a.test", "b.test"], wire.Asked);
        Assert.True(endless.Written < 2_000_000, $"read {endless.Written} bytes");
    }

    [Fact]
    public async Task With_one_gateway_an_answer_over_the_limit_is_a_failed_read()
    {
        var wire = new Wire(_ => Json("[" + new string(' ', 5_000) + "]"));
        var indexer = new IndexerDataService(Client(wire, 1_000, "https://a.test/"), NullLogger<IndexerDataService>.Instance);

        Assert.Empty(await indexer.GetUtxosAsync("Bx"));
        Assert.False((await indexer.LookUpAddressAsync("Bx")).Answered);
    }

    [Fact]
    public async Task An_answer_within_the_limit_and_an_empty_one_come_through_whole()
    {
        var wire = new Wire(r => r.RequestUri!.AbsolutePath.EndsWith("/none") ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(new string('x', 1_000)));
        var client = Client(wire, 1_000, "https://a.test/");

        Assert.Equal(1_000, (await client.GetStringAsync("x")).Length);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("none")).StatusCode);
    }

    [Fact]
    public async Task Only_a_listing_without_a_page_size_may_be_long()
    {
        // 5 MB: too much for a summary or a history page, ordinary for a miner's coins.
        var row = $$"""{"txId":"{{new string('e', 64)}}","outputIndex":0,"amount":1,"confirmations":1,"blockHeight":1,"isCoinbase":false}""";
        var wire = new Wire(r => Json(r.RequestUri!.AbsolutePath.EndsWith("/utxos")
            ? "[" + string.Join(",", Enumerable.Repeat(row, 40_000)) + "]"
            : new string(' ', 5_000_000) + """{"balance":7,"totalReceived":7,"totalSent":0,"txCount":1}"""));
        var indexer = new IndexerDataService(Client(wire, ResponseSizeLimitHandler.DefaultMaxBytes, "https://a.test/"), NullLogger<IndexerDataService>.Instance);

        Assert.Equal(40_000, (await indexer.GetUtxosAsync("Bx")).Count);
        Assert.False((await indexer.LookUpAddressAsync("Bx")).Answered);
    }

    [Fact]
    public async Task Millions_of_tiny_rows_are_given_up_on_at_the_limit()
    {
        // Found in the audit of the fix: 32 MB of "{}" is eleven million rows, so a limit on bytes
        // alone still let an answer fill a phone's memory.
        async Task<int> Ask(string row)
        {
            var body = "[" + string.Join(",", Enumerable.Repeat(row, 2_000_000)) + "]";
            var indexer = new IndexerDataService(
                Client(new Wire(_ => Json(body)), ResponseSizeLimitHandler.DefaultMaxBytes, "https://a.test/"), NullLogger<IndexerDataService>.Instance);
            return (await indexer.GetUtxosAsync("Bx")).Count;
        }
        Assert.Equal(0, await Ask("{}"));
        Assert.Equal(0, await Ask("""{"txId":"a"}"""));
        Assert.Equal(0, await Ask("null"));
    }

    // ════════════════════════ the stored PIN (audit of the fix) ════════════════════════

    private sealed class Entries : StoredPinLock
    {
        public readonly Dictionary<string, string> Kept = [];
        public int? StopAfter;                                       // the app is stopped after this many writes
        private void Step() { if (StopAfter is { } n) { if (n == 0) throw new OperationCanceledException("stopped"); StopAfter = n - 1; } }
        protected override string? Read(string key) => Kept.GetValueOrDefault(key, "");
        protected override void Write(string key, string value) { Step(); Kept[key] = value; }
        protected override void Remove(string key) { Step(); Kept.Remove(key); }
    }

    private static Entries OldForm(string pin)
    {
        var (salt, hash) = PinHasher.Hash(pin);
        return new Entries { Kept = { ["pin_salt"] = salt, ["pin_hash"] = hash } };
    }

    [Fact]
    public void A_stored_pin_is_set_checked_and_cleared()
    {
        var pin = new Entries();
        Assert.False(pin.IsSet);
        Assert.False(pin.Verify(""));
        pin.Set("4821");
        Assert.True(pin.IsSet && pin.Verify("4821") && !pin.Verify("0000"));
        Assert.DoesNotContain("4821", string.Join(' ', pin.Kept.Values));
        pin.Clear();
        Assert.False(pin.IsSet || pin.Verify("4821"));
        Assert.Empty(pin.Kept);
    }

    [Fact]
    public void A_pin_stored_by_an_earlier_version_still_works_and_is_replaced_whole()
    {
        var pin = OldForm("4821");
        Assert.True(pin.IsSet && pin.Verify("4821") && !pin.Verify("0000"));
        pin.Set("9753");
        Assert.True(pin.Verify("9753") && !pin.Verify("4821"));
        Assert.Single(pin.Kept);
    }

    [Theory, InlineData(false), InlineData(true)]
    public void A_change_stopped_at_any_point_leaves_one_pin_that_works(bool oldForm)
    {
        for (var stop = 0; stop <= 3; stop++)
        {
            var pin = oldForm ? OldForm("4821") : new Entries();
            if (!oldForm) pin.Set("4821");
            pin.StopAfter = stop;
            try { pin.Set("9753"); } catch (OperationCanceledException) { }
            Assert.True(pin.Verify("4821") ^ pin.Verify("9753"), $"stopped after {stop}");
        }
    }

    [Fact]
    public void Only_the_changer_and_forget_touch_the_pin()
    {
        // So that a page added later cannot set or clear the PIN past the second look.
        var root = Path.GetDirectoryName(RepoFile("BlazecoinWallet.Mobile.sln"))!;
        var pages = new[] { "BlazecoinWallet.Lite.UI", "BlazecoinWallet.Web.Wasm", "BlazecoinWallet.App.Droid" }
            .SelectMany(p => Directory.GetFiles(Path.Combine(root, p), "*.razor", SearchOption.AllDirectories)).ToList();
        Assert.True(pages.Count > 10);
        Assert.Empty(pages.Where(p => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(p), @"\bPin\w*\.(Set|Clear|ForgetWithWallet)\(")));
    }

    private static ServiceProvider Head(HttpMessageHandler wire)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLiteWallet(new LiteWalletOptions { GatewayUrls = ["https://a.test/"], InnerHandlerFactory = () => wire });
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task The_shipped_client_has_the_limit_and_no_more_rows_than_asked_are_kept()
    {
        var endless = new Endless();
        const string row = """{"txId":"ee","blockHeight":5,"timestamp":"2026-10-01T00:00:00Z","amount":1,"type":"received"}""";
        var wire = new Wire(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.EndsWith("/transactions") => Json($$"""{"page":1,"pageSize":25,"total":1,"items":[{{string.Join(",", Enumerable.Repeat(row, 5_000))}}]}"""),
            var p when p.Contains("/headers/") => Json($$"""{"headers":[{{string.Join(",", Enumerable.Repeat("\"00\"", 5_000))}}]}"""),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = endless },
        });
        using var head = Head(wire);
        var indexer = head.GetRequiredService<IndexerDataService>();

        Assert.Equal(25, (await indexer.GetHistoryAsync("Bx", 1, 25)).Count);          // was all 5,000
        Assert.Equal(250, (await indexer.GetHeadersAsync(1, 250)).Count);
        Assert.Empty(await indexer.GetUtxosAsync("Bx"));                               // endless: given up at the limit,
        Assert.InRange(endless.Written, 1, ResponseSizeLimitHandler.LongListMaxBytes + 1_000_000);   // not at .NET's 2 GB
    }

    [Fact]
    public void The_shipped_head_resolves_the_new_services()
    {
        using var head = Head(new Wire(_ => Json("{}")));
        Assert.NotNull(head.GetRequiredService<IWatchBalances>());
        Assert.NotNull(head.GetRequiredService<IPinChanger>());

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLiteWallet(new LiteWalletOptions
        {
            UsePersonalNode = true,
            PersonalNode = new PersonalNodeOptions("http://127.0.0.1:55413/", "u", "p"),
        });
        using var own = services.BuildServiceProvider();
        Assert.NotNull(own.GetRequiredService<IWatchBalances>());
        Assert.Same(own.GetRequiredService<ILiteWalletData>(), own.GetRequiredService<IAddressLookup>());
    }

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BlazecoinWallet.Mobile.sln"))) dir = dir.Parent;
        return Path.Combine([dir!.FullName, .. parts]);
    }
}
