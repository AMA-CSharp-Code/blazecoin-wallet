using System.Net;
using System.Text.Json;
using BlazecoinWallet.Lite;
using BlazecoinWallet.Lite.Data;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;
using NBitcoin.DataEncoders;

namespace BlazecoinWallet.Lite.Core.Tests;

/// <summary>
/// Bug-bounty report 2026-12-23: the verified tip moved FORWARD only on proof of work and a second
/// gateway's agreement, but it moved BACK on one gateway's contradiction — any header at the tip's
/// height that hashed differently (80 zero bytes did) rewound the tip to the anchor below, wrote the
/// rewound tip and deleted the learned anchors, one anchor interval per sync, through the shipped
/// checkpoint and down to height 1,000; with one gateway a different chain fed forward from there
/// was then adopted over the shipped anchors. These tests hold the fix: a rollback needs a real
/// competing chain, nothing verified is given up before that chain is accepted, the tip never goes
/// below the shipped checkpoint, and a header at a shipped anchor height must be the shipped block.
/// <para>Two worlds: the real mainnet header run 4,149,841…4,150,167 (<see cref="HeaderChainFixture"/>),
/// over the shipped anchor table or one spaced 50; and a small forked chain mined at the minimum
/// difficulty (<see cref="ForkedChainFixture"/>), for what needs two valid chains.</para>
/// </summary>
public class HeaderRollbackTests
{
    private static readonly Network Net = BlazecoinNetwork.Instance;
    private static ForkedChainFixture Fork => ForkedChainFixture.Pinned;
    private static string Hash(BlockHeader header) => ForkedChainFixture.Hash(header);

    // ── real mainnet headers ────────────────────────────────────────────────────────────────

    private static string? Real(long height)
    {
        var i = height - (HeaderChainFixture.CheckpointHeight + 1);
        return i >= 0 && i < HeaderChainFixture.Headers.Length ? HeaderChainFixture.Headers[i] : null;
    }

    private static BlockHeader Parse(string hex)
    {
        var header = Net.Consensus.ConsensusFactory.CreateBlockHeader();
        header.ReadWrite(new BitcoinStream(Encoders.Hex.DecodeData(hex)) { ConsensusFactory = Net.Consensus.ConsensusFactory });
        return header;
    }

    private static string RealHash(long height) => Parse(Real(height)!).GetHash().ToString();

    private static HeaderCheckpoint FixtureCheckpoint =>
        new(HeaderChainFixture.CheckpointHeight, HeaderChainFixture.CheckpointHash, HeaderChainFixture.CheckpointBits);

    private static HeaderCheckpoint CheckpointAtRealBlock(long height)
    {
        var h = Parse(Real(height)!);
        return new HeaderCheckpoint(height, h.GetHash().ToString(), h.Bits.ToCompact(), h.BlockTime.ToUnixTimeSeconds());
    }

    /// <summary>An anchor table spaced 50 whose entries in the fixture's range are the real block
    /// hashes (everything else zero), cut off at <paramref name="maxHeight"/>.</summary>
    private static HeaderAnchors RealAnchorsEvery50(long maxHeight)
    {
        var bytes = new byte[(maxHeight / 50 + 1) * 32];
        for (var h = 4_149_850L; h <= maxHeight; h += 50)
            Convert.FromHexString(RealHash(h)).CopyTo(bytes, (int)(h / 50) * 32);
        return HeaderAnchors.FromBytes(bytes, 50);
    }

    // ── the gateways ────────────────────────────────────────────────────────────────────────

    /// <summary>80 zero bytes: parses as a header, links to nothing, carries no work (nBits 0).</summary>
    private static readonly string Junk = new('0', 160);

    /// <summary>
    /// One gateway's header feed. Honest: serves <c>Chain</c>. Rewind: the report's script — to "the
    /// next headers" it answers one junk header; to "the header at your tip" (the single header just
    /// below the batch it was last asked for) <see cref="AtTip"/>; to any other single header (the
    /// anchor) the GENUINE one. It never does any work.
    /// </summary>
    private sealed class Gateway(Func<long, string?> chain) : IHeaderReader
    {
        public enum Mode { Honest, Rewind, Silent }
        public Mode Behaviour = Mode.Honest;
        public Func<long, string?> Chain = chain;
        public string AtTip = Junk;
        public bool ServeAnchor = true;
        /// <summary>Who this gateway says served its batches (null = it cannot say).</summary>
        public Uri? Source;
        public readonly List<(long From, int Count)> Calls = [];
        private long _lastBatchFrom = -1;

        public Task<IReadOnlyList<string>> GetHeadersAsync(long fromHeight, int count, CancellationToken ct = default)
        {
            Calls.Add((fromHeight, count));
            return Task.FromResult(Answer(fromHeight, count));
        }

        public async Task<HeaderBatch> GetHeaderBatchAsync(long fromHeight, int count,
            IReadOnlyCollection<Uri>? notFrom = null, CancellationToken ct = default) =>
            new(await GetHeadersAsync(fromHeight, count, ct), Source);

        /// <summary>An answer of the test's own for some requests (null = answer as the mode says).</summary>
        public Func<long, int, IReadOnlyList<string>?>? Script;

        public IReadOnlyList<string> Answer(long fromHeight, int count)
        {
            if (Script?.Invoke(fromHeight, count) is { } scripted) return scripted;
            switch (Behaviour)
            {
                case Mode.Silent: return [];
                case Mode.Rewind:
                    if (count > 1) { _lastBatchFrom = fromHeight; return [Junk]; }
                    if (fromHeight == _lastBatchFrom - 1) return [AtTip];
                    return ServeAnchor && Chain(fromHeight) is { } anchor ? [anchor] : [];
                default:
                    var served = new List<string>();
                    for (var h = fromHeight; h < fromHeight + count && Chain(h) is { } header; h++) served.Add(header);
                    return served;
            }
        }
    }

    private sealed class SecondGatewayFake(Func<long, string?> chain) : IHeaderCrossCheck
    {
        public Func<long, string?> Chain = chain;
        public SecondGateway Status = SecondGateway.Answered;
        public readonly List<long> Asked = [];
        public readonly List<Uri[]> AskedAbout = [];
        public Task<HeaderSecondOpinion> HeaderFromAnotherGatewayAsync(long height, IReadOnlyCollection<Uri> servedBy, CancellationToken ct = default)
        {
            Asked.Add(height);
            AskedAbout.Add([.. servedBy]);
            return Task.FromResult(new HeaderSecondOpinion(Status, Status == SecondGateway.Answered ? Chain(height) : null));
        }
    }

    /// <summary>A state store that records the order of the chain's two writes and can lose either
    /// (the app dying between them).</summary>
    private sealed class RecordingStore : IWalletStateStore
    {
        private readonly InMemoryWalletStateStore _inner = new();
        public readonly List<string> Writes = [];
        public bool LoseTipWrites, LoseAnchorWrites;

        public Task SetVerifiedCheckpointAsync(string value)
        {
            if (LoseTipWrites) throw new IOException("the app died before the tip was written");
            Writes.Add("tip");
            return _inner.SetVerifiedCheckpointAsync(value);
        }
        public Task SetHeaderAnchorsAsync(string value)
        {
            if (LoseAnchorWrites) throw new IOException("the app died before the anchors were written");
            Writes.Add("anchors");
            return _inner.SetHeaderAnchorsAsync(value);
        }
        public Task<string?> GetVerifiedCheckpointAsync() => _inner.GetVerifiedCheckpointAsync();
        public Task<string?> GetHeaderAnchorsAsync() => _inner.GetHeaderAnchorsAsync();
        public Task<int> GetRevealedAddressCountAsync() => _inner.GetRevealedAddressCountAsync();
        public Task SetRevealedAddressCountAsync(int count) => _inner.SetRevealedAddressCountAsync(count);
        public Task<int> GetChangeAddressCountAsync() => _inner.GetChangeAddressCountAsync();
        public Task SetChangeAddressCountAsync(int count) => _inner.SetChangeAddressCountAsync(count);
        public Task<bool> GetBackupVerifiedAsync() => _inner.GetBackupVerifiedAsync();
        public Task SetBackupVerifiedAsync(bool verified) => _inner.SetBackupVerifiedAsync(verified);
        public Task<int> GetPqAddressCountAsync() => _inner.GetPqAddressCountAsync();
        public Task SetPqAddressCountAsync(int count) => _inner.SetPqAddressCountAsync(count);
        public Task<string?> GetVerifiedCoinsAsync() => _inner.GetVerifiedCoinsAsync();
        public Task SetVerifiedCoinsAsync(string value) => _inner.SetVerifiedCoinsAsync(value);
        public Task ClearAsync() => _inner.ClearAsync();
    }

    private static async Task<string?> StoredTipAsync(IWalletStateStore store) =>
        HeaderStateKeys.OpenTip(await store.GetVerifiedCheckpointAsync());

    private static async Task<string?> StoredAnchorsAsync(IWalletStateStore store) =>
        HeaderStateKeys.OpenAnchors(await store.GetHeaderAnchorsAsync());

    /// <summary>A wallet over the forked chain: checkpoint S0 (height 4), a shipped table that ends
    /// there, and whatever the gateway serves verified on top.</summary>
    private static async Task<(HeaderChainSync Sync, Gateway Gateway, IWalletStateStore Store)> ForkedWalletAsync(
        Func<long, string?> verifiedChain, IHeaderCrossCheck? second = null, HeaderRollbackLimits? limits = null,
        IWalletStateStore? store = null, int anchorInterval = 2)
    {
        store ??= new InMemoryWalletStateStore();
        var gateway = new Gateway(verifiedChain);
        var sync = new HeaderChainSync(gateway, store, Net, Fork.CheckpointS0, Fork.Anchors(4, anchorInterval), second)
        {
            StateKeys = HeaderStateKeys.Keys,
            RollbackLimits = limits ?? HeaderRollbackLimits.Default,
        };
        await sync.SyncAsync();
        gateway.Calls.Clear();
        return (sync, gateway, store);
    }

    // ════════════════ the fixture itself ════════════════

    [Fact]
    public void The_forked_chain_is_really_mined()
    {
        foreach (var header in Fork.Mined)
            Assert.True(BlazecoinPoW.MeetsTarget(header), "ForkedChainFixture.PinnedNonces no longer fit: regrind (HEADER_FORK_GRIND=1).");
        Assert.NotEqual(Fork.X1.GetHash(), Fork.B1.GetHash());
        Assert.NotEqual(Fork.X3.GetHash(), Fork.C3.GetHash());
        Assert.Equal(Fork.X2.GetHash(), Fork.C3.HashPrevBlock);
        Assert.True(Fork.Coinbase.IsCoinBase);
        // Each of the three chains is one the validator accepts from S0, header by header.
        foreach (var chain in new[] { Fork.ChainX, Fork.ChainB4, Fork.ChainC })
        {
            var headers = Enumerable.Range(5, 4).Select(h => chain(h)).OfType<string>().ToList();
            var (tip, error) = HeaderChainValidator.Extend(Fork.CheckpointS0, headers, Net);
            Assert.Null(error);
            Assert.Equal(4 + headers.Count, tip.Height);
            Assert.True(headers.Count >= 3);
        }
    }

    // ════════════════ 1. a rollback needs evidence, not a contradiction ════════════════

    [Fact]
    public async Task Junk_at_the_tip_with_the_genuine_anchor_header_rewinds_nothing_and_writes_nothing()
    {
        var store = new InMemoryWalletStateStore();
        var gateway = new Gateway(Real);
        var sync = new HeaderChainSync(gateway, store, Net, FixtureCheckpoint) { StateKeys = HeaderStateKeys.Keys };   // shipped mainnet table
        await sync.SyncAsync();
        Assert.Equal(HeaderChainFixture.TipHeight, sync.VerifiedTipHeight);
        var tipBefore = await StoredTipAsync(store);
        Assert.StartsWith("4150167:", tipBefore);
        Assert.False(BlazecoinPoW.MeetsTarget(Parse(Junk)));   // what the gateway is about to serve is not a block at all

        var moved = 0;
        sync.TipAdvanced += () => moved++;
        gateway.Behaviour = Gateway.Mode.Rewind;
        gateway.Calls.Clear();
        await sync.SyncAsync();

        Assert.Equal(4_150_167, sync.VerifiedTipHeight);                         // was 4,150,000
        Assert.Equal(RealHash(4_150_167), sync.VerifiedHashAt(4_150_167));
        Assert.Equal(RealHash(4_150_100), sync.VerifiedHashAt(4_150_100));       // was forgotten
        Assert.Equal(4_150_100, sync.VerifiedHeightOf(RealHash(4_150_100)));
        Assert.Equal(tipBefore, await StoredTipAsync(store));                    // was a rewound tip, written
        Assert.Equal(0, moved);                                                  // and nobody was told the tip had moved
        Assert.Equal(HeaderCorroboration.RollbackUnproven, sync.LastCorroboration);
        // The gateway was asked for the chain it claims — next headers, the header at the tip, the
        // anchor below, the headers from that anchor — and had none.
        Assert.Equal([(4_150_168L, 250), (4_150_167L, 1), (4_150_000L, 1), (4_150_001L, 250)], gateway.Calls);

        // The next sync finds the same claim, refused a moment ago: it asks what the gateway has at
        // the tip and goes no further (review of 2026-12-23: it used to read the whole claim again).
        gateway.Calls.Clear();
        await sync.SyncAsync();
        Assert.Equal([(4_150_168L, 250), (4_150_167L, 1)], gateway.Calls);
        Assert.Equal(4_150_167, sync.VerifiedTipHeight);
        Assert.Equal(HeaderCorroboration.RollbackUnproven, sync.LastCorroboration);
    }

    /// <summary>What the gateway answers, and what the wallet makes of it: a CLAIM that the tip was
    /// replaced which it "refused" (another block at the tip's height, and then no chain that stands
    /// up) and holds against; "nothing claimed"; or a claim whose evidence could "not be read" (the
    /// gateway served nothing where the anchor's header was asked for), which is no verdict at all.</summary>
    public static TheoryData<string, string> AnswersThatAreNotAChain => new()
    {
        { "junk at the tip", "refused" },
        { "an unparseable header at the tip", "nothing claimed" },
        { "no header at the tip", "nothing claimed" },
        { "the wallet's own tip", "nothing claimed" },
        { "no anchor header", "not read" },
        { "a wrong anchor header", "refused" },
        { "a real header from elsewhere on the chain at the tip", "refused" },
    };

    [Theory]
    [MemberData(nameof(AnswersThatAreNotAChain))]
    public async Task No_answer_short_of_a_competing_chain_moves_the_tip(string shape, string outcome)
    {
        var gateway = new Gateway(Real);
        var sync = new HeaderChainSync(gateway, new InMemoryWalletStateStore(), Net, FixtureCheckpoint);
        await sync.SyncAsync();
        gateway.Behaviour = Gateway.Mode.Rewind;
        switch (shape)
        {
            case "an unparseable header at the tip": gateway.AtTip = "zz"; break;
            case "no header at the tip": gateway.AtTip = ""; break;
            case "the wallet's own tip": gateway.AtTip = Real(4_150_167)!; break;
            case "no anchor header": gateway.ServeAnchor = false; break;
            case "a wrong anchor header": gateway.Chain = h => h == 4_150_000 ? Real(4_150_001) : Real(h); break;
            case "a real header from elsewhere on the chain at the tip": gateway.AtTip = Real(4_149_900)!; break;   // valid work, wrong height
        }

        gateway.Calls.Clear();
        await sync.SyncAsync();

        Assert.Equal(4_150_167, sync.VerifiedTipHeight);
        Assert.Equal(RealHash(4_150_100), sync.VerifiedHashAt(4_150_100));
        if (outcome == "refused")
        {
            Assert.Equal(HeaderCorroboration.RollbackUnproven, sync.LastCorroboration);
            return;
        }
        // Nothing is held against: either nothing was claimed, and no chain is asked for; or the
        // anchor's header did not come, and the wallet stops there instead of reading on from lower down.
        (long, int)[] asked = outcome == "nothing claimed"
            ? [(4_150_168L, 250), (4_150_167L, 1)]
            : [(4_150_168L, 250), (4_150_167L, 1), (4_150_000L, 1)];
        Assert.Equal(asked, gateway.Calls);
        Assert.Equal(HeaderCorroboration.NoSecondGateway, sync.LastCorroboration);
        Assert.False(sync.TipHeld);
    }

    [Fact]
    public async Task A_replacement_is_read_only_until_it_has_passed_the_tip_and_the_rest_is_a_forward_run()
    {
        // A stored tip ten blocks above the checkpoint whose block the chain has dropped; the gateway
        // has 327 real headers from the checkpoint. The replacement is one batch — enough to pass the
        // tip — put to the second gateway at ITS top; what lies beyond is fetched and asked about as
        // any forward run is.
        var store = new InMemoryWalletStateStore();
        await store.SetVerifiedCheckpointAsync(HeaderStateKeys.SealedTip($"4149850:{new string('7', 64)}:{HeaderChainFixture.CheckpointBits}"));
        var gateway = new Gateway(Real);
        var second = new SecondGatewayFake(Real);
        var sync = new HeaderChainSync(gateway, store, Net, FixtureCheckpoint, HeaderAnchors.Mainnet.UpTo(4_149_000), second) { StateKeys = HeaderStateKeys.Keys };

        await sync.SyncAsync();

        Assert.Equal(4_150_167, sync.VerifiedTipHeight);
        Assert.Equal(RealHash(4_149_850), sync.VerifiedHashAt(4_149_850));
        Assert.Equal([(4_149_851L, 250), (4_149_850L, 1), (4_149_841L, 250), (4_150_091L, 250)], gateway.Calls);
        Assert.Equal([4_150_090L, 4_150_167L], second.Asked);
    }

    [Fact]
    public async Task A_replacement_whose_headers_link_but_carry_no_work_is_refused()
    {
        // Three headers from S0 that link, at the right difficulty bits, dated properly — and unmined.
        var f1 = ForkedChainFixture.Header(Fork.S0.GetHash(), new uint256(0xF1UL), 1_790_000_032, 1);
        var f2 = ForkedChainFixture.Header(f1.GetHash(), new uint256(0xF2UL), 1_790_000_062, 1);
        var f3 = ForkedChainFixture.Header(f2.GetHash(), new uint256(0xF3UL), 1_790_000_092, 1);
        Assert.All(new[] { f1, f2, f3 }, f => Assert.False(BlazecoinPoW.MeetsTarget(f)));
        var (sync, gateway, store) = await ForkedWalletAsync(Fork.Chain(Fork.B1));
        var tipBefore = await StoredTipAsync(store);

        gateway.Chain = Fork.Chain(f1, f2, f3);
        await sync.SyncAsync();

        Assert.Equal(5, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.B1), sync.VerifiedHashAt(5));
        Assert.Null(sync.VerifiedHeightOf(Hash(f1)));
        Assert.Equal(tipBefore, await StoredTipAsync(store));
        Assert.Equal(HeaderCorroboration.RollbackUnproven, sync.LastCorroboration);
    }

    [Fact]
    public async Task A_competing_chain_of_the_same_height_is_not_followed_until_it_is_the_longer_one()
    {
        // The wallet holds S0 ← X1 ← X2 ← X3. The gateway now has a real, mined chain that drops X3
        // for C3 — the same height. Nothing reaches above the wallet's tip, so nothing is given up.
        var (sync, gateway, store) = await ForkedWalletAsync(Fork.ChainX);
        Assert.Equal(7, sync.VerifiedTipHeight);
        var tipBefore = await StoredTipAsync(store);

        gateway.Chain = Fork.Chain(Fork.X1, Fork.X2, Fork.C3);
        await sync.SyncAsync();

        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.X3), sync.VerifiedHashAt(7));
        Assert.Equal(tipBefore, await StoredTipAsync(store));
        Assert.False(sync.TipHeld);

        // One block later that chain IS the longer one, and the wallet goes with it.
        gateway.Chain = Fork.ChainC;
        await sync.SyncAsync();

        Assert.Equal(8, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.C3), sync.VerifiedHashAt(7));
        Assert.Equal(Hash(Fork.C4), sync.VerifiedHashAt(8));
        Assert.Null(sync.VerifiedHeightOf(Hash(Fork.X3)));
        Assert.StartsWith($"8:{Hash(Fork.C4)}", await StoredTipAsync(store));
        Assert.False(sync.TipHeld);
    }

    [Fact]
    public async Task A_replacement_cut_short_by_a_bad_header_counts_only_as_far_as_its_work_goes()
    {
        // X1 and X2 are genuine; the third header is X3 with its nonce broken. Against a tip at
        // height 6 the proven part reaches 6 — no higher than what would be given up.
        var broken = ForkedChainFixture.Header(Fork.X2.GetHash(), Fork.X3.HashMerkleRoot, Fork.X3.BlockTime.ToUnixTimeSeconds(), Fork.X3.Nonce + 1);
        Assert.False(BlazecoinPoW.MeetsTarget(broken));
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.B1, Fork.B2));
        Assert.Equal(6, sync.VerifiedTipHeight);

        gateway.Chain = Fork.Chain(Fork.X1, Fork.X2, broken);
        await sync.SyncAsync();

        Assert.Equal(6, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.B2), sync.VerifiedHashAt(6));
        Assert.Equal(HeaderCorroboration.RollbackUnproven, sync.LastCorroboration);
    }

    [Fact]
    public async Task A_replacement_dated_ahead_of_the_devices_clock_is_refused_like_a_forward_run()
    {
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.B1));
        // The clock now stands a day before these blocks: chain X is "from the future".
        sync.Clock = () => Fork.X1.BlockTime - TimeSpan.FromDays(1);

        gateway.Chain = Fork.ChainX;
        await sync.SyncAsync();

        Assert.Equal(5, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.B1), sync.VerifiedHashAt(5));
        Assert.Equal(HeaderCorroboration.RollbackUnproven, sync.LastCorroboration);
    }

    [Fact]
    public async Task A_replacement_the_second_gateway_confirms_is_followed()
    {
        var second = new SecondGatewayFake(Fork.Chain(Fork.B1));
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.B1), second);
        Assert.Equal(5, sync.VerifiedTipHeight);
        second.Asked.Clear();
        second.AskedAbout.Clear();

        // Both gateways have moved to the longer chain.
        gateway.Chain = Fork.ChainX;
        gateway.Source = new Uri("https://a.test/");
        second.Chain = Fork.ChainX;
        await sync.SyncAsync();

        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.X1), sync.VerifiedHashAt(5));
        Assert.Equal(HeaderCorroboration.Confirmed, sync.LastCorroboration);
        Assert.Equal([7L], second.Asked);                                         // one question, at the replacement's top
        Assert.Equal([new Uri("https://a.test/")], Assert.Single(second.AskedAbout));   // and not put to the gateway that served it
    }

    [Fact]
    public async Task A_replacement_the_second_gateway_contradicts_holds_the_tip_and_changes_nothing()
    {
        // The gateway in use shows a real, mined, longer chain. The second gateway has another
        // block at its top height: the wallet keeps what it verified.
        var second = new SecondGatewayFake(Fork.ChainB);
        var (sync, gateway, store) = await ForkedWalletAsync(Fork.Chain(Fork.B1, Fork.B2), second, new HeaderRollbackLimits(MaxDepth: 2, MaxSessionDepth: 2));
        Assert.Equal(6, sync.VerifiedTipHeight);
        var (tipBefore, anchorsBefore) = (await StoredTipAsync(store), await StoredAnchorsAsync(store));
        Assert.Contains($"6:{Hash(Fork.B2)}", anchorsBefore);

        gateway.Chain = Fork.ChainX;
        await sync.SyncAsync();

        Assert.Equal(6, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.B1), sync.VerifiedHashAt(5));
        Assert.Equal(Hash(Fork.B2), sync.VerifiedHashAt(6));
        Assert.Null(sync.VerifiedHeightOf(Hash(Fork.X1)));
        Assert.Equal(HeaderCorroboration.Contradicted, sync.LastCorroboration);
        Assert.True(sync.TipHeld);
        Assert.Equal(tipBefore, await StoredTipAsync(store));
        Assert.Equal(anchorsBefore, await StoredAnchorsAsync(store));

        // Held again, and again: a replacement that was not taken costs the session nothing, so
        // when the second gateway does come round the two blocks its limit allows are still there.
        await sync.SyncAsync();
        await sync.SyncAsync();
        Assert.Equal(6, sync.VerifiedTipHeight);
        second.Chain = Fork.ChainX;
        await sync.SyncAsync();
        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.Equal(HeaderCorroboration.Confirmed, sync.LastCorroboration);
    }

    [Theory]
    [InlineData(SecondGateway.Unavailable)]   // configured, and silent
    [InlineData(SecondGateway.Answered)]      // answered, with nothing at that height yet
    public async Task A_replacement_the_second_gateway_cannot_confirm_holds_the_tip(SecondGateway status)
    {
        var second = new SecondGatewayFake(Fork.Chain(Fork.B1));
        var (sync, gateway, store) = await ForkedWalletAsync(Fork.Chain(Fork.B1), second);
        var tipBefore = await StoredTipAsync(store);

        gateway.Chain = Fork.ChainX;
        second.Status = status;   // when it answers, its chain still ends at height 5
        await sync.SyncAsync();

        Assert.Equal(5, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.B1), sync.VerifiedHashAt(5));
        Assert.Equal(HeaderCorroboration.Unavailable, sync.LastCorroboration);
        Assert.Equal(tipBefore, await StoredTipAsync(store));

        // It comes round to the same chain: the next sync follows.
        second.Status = SecondGateway.Answered;
        second.Chain = Fork.ChainX;
        await sync.SyncAsync();
        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.Equal(HeaderCorroboration.Confirmed, sync.LastCorroboration);
    }

    [Fact]
    public async Task With_one_gateway_a_proven_replacement_stands_on_its_own_work_as_a_forward_run_does()
    {
        // The documented limit of one gateway, no wider for a rollback than for a forward run: the
        // replacement had to be mined from a block the wallet trusts and reach above its tip.
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.B1));

        gateway.Chain = Fork.ChainX;
        await sync.SyncAsync();

        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.Equal(HeaderCorroboration.NoSecondGateway, sync.LastCorroboration);
        Assert.False(sync.TipHeld);
    }

    // ── the real client and two fake servers ────────────────────────────────────────────────

    private static readonly Uri GatewayA = new("https://a.test/");
    private static readonly Uri GatewayB = new("https://b.test/");

    private sealed class Node(Gateway behaviour)
    {
        public readonly Gateway Behaviour = behaviour;
        public readonly List<string> Paths = [];
        public Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request)
        {
            Paths.Add(request.RequestUri!.PathAndQuery);
            var path = request.RequestUri.AbsolutePath;   // /indexer/api/headers/{from}
            var from = long.Parse(path[(path.LastIndexOf('/') + 1)..]);
            var count = int.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["count"] ?? "1");
            var json = JsonSerializer.Serialize(new { headers = Behaviour.Answer(from, count) });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    private sealed class Fleet(Func<long, string?> chain) : HttpMessageHandler
    {
        public readonly Node A = new(new Gateway(chain)), B = new(new Gateway(chain));
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            (request.RequestUri!.Host == "a.test" ? A : B).HandleAsync(request);
    }

    private static IndexerDataService Indexer(Fleet fleet)
    {
        var failover = new GatewayFailoverHandler(new[] { GatewayA.ToString(), GatewayB.ToString() }, fleet);
        return new IndexerDataService(new HttpClient(failover) { BaseAddress = failover.Primary }, NullLogger<IndexerDataService>.Instance);
    }

    [Fact]
    public async Task Through_the_real_gateway_client_a_rewinding_gateway_moves_nothing()
    {
        var fleet = new Fleet(Real);
        var indexer = Indexer(fleet);
        var sync = new HeaderChainSync(indexer, new InMemoryWalletStateStore(), Net, FixtureCheckpoint, crossCheck: indexer);
        await sync.SyncAsync();
        Assert.Equal(4_150_167, sync.VerifiedTipHeight);
        Assert.Equal(HeaderCorroboration.Confirmed, sync.LastCorroboration);

        // Gateway A (the one in use) turns. B stays honest and reachable.
        fleet.A.Behaviour.Behaviour = Gateway.Mode.Rewind;
        await sync.SyncAsync();

        Assert.Equal(4_150_167, sync.VerifiedTipHeight);                         // was 4,150,000, on A's word alone
        Assert.Equal(RealHash(4_150_100), sync.VerifiedHashAt(4_150_100));
        Assert.Equal(HeaderCorroboration.RollbackUnproven, sync.LastCorroboration);
    }

    [Fact]
    public async Task Through_the_real_gateway_client_the_second_gateway_decides_a_reorganisation()
    {
        var fleet = new Fleet(Fork.Chain(Fork.B1));
        var indexer = Indexer(fleet);
        var sync = new HeaderChainSync(indexer, new InMemoryWalletStateStore(), Net, Fork.CheckpointS0, Fork.Anchors(4), indexer);
        await sync.SyncAsync();
        Assert.Equal(5, sync.VerifiedTipHeight);
        Assert.Equal(HeaderCorroboration.Confirmed, sync.LastCorroboration);

        // A shows the longer chain; B still has the old one: held, on B's word.
        fleet.A.Behaviour.Chain = Fork.ChainX;
        fleet.B.Paths.Clear();
        await sync.SyncAsync();
        Assert.Equal(5, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.B1), sync.VerifiedHashAt(5));
        Assert.Equal(HeaderCorroboration.Unavailable, sync.LastCorroboration);   // B has nothing at height 7
        Assert.Equal(["/indexer/api/headers/7?count=1"], fleet.B.Paths);         // the one question B was asked

        // B follows the reorganisation too: now the wallet does.
        fleet.B.Behaviour.Chain = Fork.ChainX;
        await sync.SyncAsync();
        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.X1), sync.VerifiedHashAt(5));
        Assert.Equal(HeaderCorroboration.Confirmed, sync.LastCorroboration);
    }

    // ════════════════ 2. nothing verified is given up before the replacement is accepted ════════════════

    [Fact]
    public async Task Sync_after_sync_under_a_rewinding_gateway_leaves_the_tip_the_anchors_and_the_store_alone()
    {
        // Real headers; anchors every 50 blocks, the table ending at the checkpoint (4,150,000) as
        // the shipped one does; the anchors above are LEARNED. An honest second gateway is configured.
        var anchors = RealAnchorsEvery50(4_150_000);
        var checkpoint = CheckpointAtRealBlock(4_150_000);
        var store = new InMemoryWalletStateStore();
        var gateway = new Gateway(Real);
        var second = new SecondGatewayFake(Real);
        var sync = new HeaderChainSync(gateway, store, Net, checkpoint, anchors, second) { StateKeys = HeaderStateKeys.Keys };
        await sync.SyncAsync();
        Assert.Equal(4_150_167, sync.VerifiedTipHeight);
        var (tipBefore, anchorsBefore) = (await StoredTipAsync(store), await StoredAnchorsAsync(store));
        Assert.Contains("4150050:", anchorsBefore); Assert.Contains("4150100:", anchorsBefore); Assert.Contains("4150150:", anchorsBefore);
        Assert.Equal(8, sync.EffectiveConfirmations(999, 4_150_160));             // the cap: 167 − 160 + 1

        gateway.Behaviour = Gateway.Mode.Rewind;
        second.Asked.Clear();
        for (var i = 0; i < 8; i++)
        {
            await sync.SyncAsync();                                               // one balance refresh

            Assert.Equal(4_150_167, sync.VerifiedTipHeight);                      // was one anchor lower each time, through the checkpoint
            Assert.Equal(tipBefore, await StoredTipAsync(store));
            Assert.Equal(anchorsBefore, await StoredAnchorsAsync(store));         // was emptied
            Assert.Equal(HeaderCorroboration.RollbackUnproven, sync.LastCorroboration);
        }
        Assert.Equal(8, sync.EffectiveConfirmations(999, 4_150_160));             // was 999: the cap went with the tip
        Assert.Equal(RealHash(4_150_160), sync.VerifiedHashAt(4_150_160));
        Assert.Empty(second.Asked);                                               // there was never a chain to put to it

        // A restart finds exactly what was there before the gateway turned.
        var restarted = new HeaderChainSync(new Gateway(Real) { Behaviour = Gateway.Mode.Silent }, store, Net, checkpoint, anchors) { StateKeys = HeaderStateKeys.Keys };
        await restarted.SyncAsync();
        Assert.Equal(4_150_167, restarted.VerifiedTipHeight);
    }

    [Fact]
    public async Task A_coin_check_under_a_rewinding_gateway_still_finds_the_block_it_verified()
    {
        // A coin check runs a sync of its own; each one used to rewind another anchor.
        var gateway = new Gateway(Real);
        var sync = new HeaderChainSync(gateway, new InMemoryWalletStateStore(), Net, CheckpointAtRealBlock(4_150_000), RealAnchorsEvery50(4_150_000));
        await sync.SyncAsync();

        gateway.Behaviour = Gateway.Mode.Rewind;
        await sync.SyncAsync();
        var where = await sync.LocateAsync(RealHash(4_150_160), 4_150_160);

        Assert.Equal(ChainMembership.OnChain, where.Membership);                  // was NotYetVerified
        Assert.Equal(4_150_167, sync.VerifiedTipHeight);                          // was 4,150,100
    }

    [Fact]
    public async Task A_followed_reorganisation_writes_the_anchors_then_the_tip_and_never_a_rewound_tip()
    {
        // The wallet holds S0 ← B1 ← B2, with B2 learned as the anchor at 6. The longer chain X
        // replaces both blocks, so the anchor at 6 changes with the tip.
        var store = new RecordingStore();
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.B1, Fork.B2), store: store);
        Assert.Contains($"6:{Hash(Fork.B2)}", await StoredAnchorsAsync(store));
        store.Writes.Clear();

        gateway.Chain = Fork.ChainX;
        await sync.SyncAsync();

        Assert.Equal(7, sync.VerifiedTipHeight);
        // Two writes, in the order of a forward commit; there is no third — no tip at the fork point.
        Assert.Equal(["anchors", "tip"], store.Writes);
        Assert.Equal($"6:{Hash(Fork.X2)}", await StoredAnchorsAsync(store));
        Assert.StartsWith($"7:{Hash(Fork.X3)}", await StoredTipAsync(store));
    }

    [Fact]
    public async Task The_app_dying_before_the_first_write_leaves_the_stored_chain_as_it_was()
    {
        var store = new RecordingStore();
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.B1, Fork.B2), store: store);
        var (tipBefore, anchorsBefore) = (await StoredTipAsync(store), await StoredAnchorsAsync(store));

        store.LoseAnchorWrites = true;
        gateway.Chain = Fork.ChainX;
        await sync.SyncAsync();

        Assert.Equal(tipBefore, await StoredTipAsync(store));
        Assert.Equal(anchorsBefore, await StoredAnchorsAsync(store));
    }

    [Fact]
    public async Task The_app_dying_between_the_two_writes_leaves_the_old_tip_standing_and_the_next_start_follows_again()
    {
        var store = new RecordingStore();
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.B1, Fork.B2), store: store);
        var tipBefore = await StoredTipAsync(store);

        store.LoseTipWrites = true;   // the anchors are written, the tip is not
        gateway.Chain = Fork.ChainX;
        await sync.SyncAsync();

        // On disk: the old tip — whole, at its own height, not rewound — beside the anchors of the
        // chain that was accepted.
        Assert.Equal(tipBefore, await StoredTipAsync(store));
        Assert.StartsWith($"6:{Hash(Fork.B2)}", tipBefore);
        Assert.Equal($"6:{Hash(Fork.X2)}", await StoredAnchorsAsync(store));

        // A start with nobody to ask stands on the old tip.
        store.LoseTipWrites = false;
        var offline = new HeaderChainSync(new Gateway(Fork.ChainX) { Behaviour = Gateway.Mode.Silent }, store, Net, Fork.CheckpointS0, Fork.Anchors(4)) { StateKeys = HeaderStateKeys.Keys };
        await offline.SyncAsync();
        Assert.Equal(6, offline.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.B2), offline.VerifiedHashAt(6));

        // A start with the gateway follows the reorganisation again, from the evidence, and ends whole.
        var restarted = new HeaderChainSync(new Gateway(Fork.ChainX), store, Net, Fork.CheckpointS0, Fork.Anchors(4)) { StateKeys = HeaderStateKeys.Keys };
        await restarted.SyncAsync();
        Assert.Equal(7, restarted.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.X2), restarted.VerifiedHashAt(6));
        Assert.StartsWith($"7:{Hash(Fork.X3)}", await StoredTipAsync(store));
        Assert.Equal($"6:{Hash(Fork.X2)}", await StoredAnchorsAsync(store));
        Assert.Equal(ChainMembership.OnChain, (await restarted.LocateAsync(Hash(Fork.X1), 5)).Membership);
        Assert.Equal(ChainMembership.NotOnChain, (await restarted.LocateAsync(Hash(Fork.B1), 5)).Membership);
    }

    [Fact]
    public async Task An_anchor_write_that_was_lost_is_made_good_before_any_later_tip_is_written()
    {
        // The reorganisation B1 → X1 ← X2 learns the anchor at 6, and the store loses that write
        // (the tip is not written either: the commit stops there).
        var store = new RecordingStore();
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.B1), store: store);
        var tipBefore = await StoredTipAsync(store);
        store.LoseAnchorWrites = true;
        gateway.Chain = Fork.Chain(Fork.X1, Fork.X2);
        await sync.SyncAsync();
        Assert.Equal(6, sync.VerifiedTipHeight);
        Assert.Equal(tipBefore, await StoredTipAsync(store));

        // The store works again and one more block arrives. A tip on the new chain must not reach
        // the disk ahead of that chain's anchors.
        store.LoseAnchorWrites = false;
        store.Writes.Clear();
        gateway.Chain = Fork.ChainX;
        await sync.SyncAsync();

        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.Equal(["anchors", "tip"], store.Writes);
        Assert.Equal($"6:{Hash(Fork.X2)}", await StoredAnchorsAsync(store));
        Assert.StartsWith($"7:{Hash(Fork.X3)}", await StoredTipAsync(store));
    }

    // ════════════════ 3. a floor at the shipped checkpoint, and limits on depth ════════════════

    [Fact]
    public async Task The_tip_is_never_taken_below_the_shipped_checkpoint_even_for_a_mined_longer_chain()
    {
        // The wallet stands on its shipped checkpoint, X2 (6); the shipped table has S0 (4) below it.
        // Chain B is real work from S0 and reaches 7 — longer than the wallet's chain. Following it
        // would mean giving up the checkpoint itself.
        var store = new InMemoryWalletStateStore();
        var gateway = new Gateway(Fork.ChainB);
        var sync = new HeaderChainSync(gateway, store, Net, Fork.CheckpointX2, Fork.Anchors(4)) { StateKeys = HeaderStateKeys.Keys };

        await sync.SyncAsync();

        Assert.Equal(6, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.X2), sync.VerifiedHashAt(6));
        Assert.Null(sync.VerifiedHeightOf(Hash(Fork.B3)));
        Assert.Null(await store.GetVerifiedCheckpointAsync());
        Assert.Equal(HeaderCorroboration.RollbackTooDeep, sync.LastCorroboration);
        Assert.True(sync.TipHeld);
        Assert.Equal([(7L, 250), (6L, 1)], gateway.Calls);   // the anchor below the checkpoint is not even asked for
    }

    [Fact]
    public async Task On_the_shipped_table_a_tip_at_its_checkpoint_asks_for_no_anchor_below_it()
    {
        var table = HeaderAnchors.Mainnet;
        Assert.True(table.MaxHeight >= HeaderChainSync.MainnetCheckpoint.Height);

        var gateway = new Gateway(_ => null) { Behaviour = Gateway.Mode.Rewind };
        var sync = new HeaderChainSync(gateway, new InMemoryWalletStateStore(), Net, new HeaderCheckpoint(2000, table.HashAt(2000)!, 0x1e0fffff));
        await sync.SyncAsync();

        Assert.Equal([(2001L, 250), (2000L, 1)], gateway.Calls);   // was: and then the anchor at 1,000
        Assert.Equal(2000, sync.VerifiedTipHeight);
    }

    [Fact]
    public void The_shipped_limits_are_two_anchor_intervals_a_rollback_and_three_a_session()
    {
        Assert.Equal(2_000, HeaderRollbackLimits.Default.MaxDepth);
        Assert.Equal(3_000, HeaderRollbackLimits.Default.MaxSessionDepth);
        Assert.Equal(2 * HeaderAnchors.MainnetInterval, HeaderRollbackLimits.Default.MaxDepth);
        Assert.Same(HeaderRollbackLimits.Default, new HeaderChainSync().RollbackLimits);
    }

    [Fact]
    public async Task A_replacement_that_leaves_the_chain_further_back_than_the_limit_is_refused_unread()
    {
        // The nearest trusted block below the tip (B2, 6) is S0 (4): two blocks back; the limit is one.
        var (sync, gateway, store) = await ForkedWalletAsync(Fork.Chain(Fork.B1, Fork.B2), limits: new HeaderRollbackLimits(MaxDepth: 1));
        var tipBefore = await StoredTipAsync(store);

        gateway.Chain = Fork.ChainX;
        await sync.SyncAsync();

        Assert.Equal(6, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.B2), sync.VerifiedHashAt(6));
        Assert.Equal(tipBefore, await StoredTipAsync(store));
        Assert.Equal(HeaderCorroboration.RollbackTooDeep, sync.LastCorroboration);
        Assert.Equal([(7L, 250), (6L, 1)], gateway.Calls);   // refused before a header of it was fetched

        // Two is within the limit.
        var (allowed, allowedGateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.B1, Fork.B2), limits: new HeaderRollbackLimits(MaxDepth: 2));
        allowedGateway.Chain = Fork.ChainX;
        await allowed.SyncAsync();
        Assert.Equal(7, allowed.VerifiedTipHeight);
    }

    [Fact]
    public async Task One_session_gives_up_no_more_blocks_than_its_limit_however_many_rollbacks_it_takes()
    {
        async Task<HeaderChainSync> TwoReorganisationsAsync(HeaderRollbackLimits limits)
        {
            var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.B1), limits: limits);
            gateway.Chain = Fork.ChainX;   // B1 gives way to X1 ← X2 ← X3: one block given up
            await sync.SyncAsync();
            Assert.Equal(7, sync.VerifiedTipHeight);
            Assert.Equal(Hash(Fork.X3), sync.VerifiedHashAt(7));
            gateway.Chain = Fork.ChainC;   // X3 gives way to C3 ← C4: one more
            await sync.SyncAsync();
            return sync;
        }

        var generous = await TwoReorganisationsAsync(new HeaderRollbackLimits(MaxDepth: 2, MaxSessionDepth: 2));
        Assert.Equal(8, generous.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.C4), generous.VerifiedHashAt(8));

        var spent = await TwoReorganisationsAsync(new HeaderRollbackLimits(MaxDepth: 2, MaxSessionDepth: 1));
        Assert.Equal(7, spent.VerifiedTipHeight);                                // the second rollback is past the session's limit
        Assert.Equal(Hash(Fork.X3), spent.VerifiedHashAt(7));
        Assert.Equal(HeaderCorroboration.RollbackSessionSpent, spent.LastCorroboration);
    }

    [Fact]
    public async Task Blocks_a_replacement_shares_with_the_wallets_own_chain_are_not_counted_as_given_up()
    {
        // Anchors spaced 4: the nearest trusted block below the tip (X3, 7) is S0 (4), three back.
        // The replacement S0 ← X1 ← X2 ← C3 ← C4 keeps X1 and X2, which this session verified itself:
        // one block is given up, and a session limit of one allows it.
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.ChainX, limits: new HeaderRollbackLimits(MaxDepth: 3, MaxSessionDepth: 1), anchorInterval: 4);
        Assert.Equal(7, sync.VerifiedTipHeight);

        gateway.Chain = Fork.ChainC;
        await sync.SyncAsync();

        Assert.Equal(8, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.X1), sync.VerifiedHashAt(5));
        Assert.Equal(Hash(Fork.X2), sync.VerifiedHashAt(6));
        Assert.Equal(Hash(Fork.C3), sync.VerifiedHashAt(7));
        Assert.Null(sync.VerifiedHeightOf(Hash(Fork.X3)));

        // The same replacement for a wallet that knows only its stored tip (a restart) counts the
        // whole distance to the trusted block, three, and the session limit of one refuses it.
        var store = new InMemoryWalletStateStore();
        await store.SetVerifiedCheckpointAsync(HeaderStateKeys.SealedTip(ForkedChainFixture.CheckpointAt(7, Fork.X3).Serialize()));
        var restartedGateway = new Gateway(Fork.ChainC);
        var restarted = new HeaderChainSync(restartedGateway, store, Net, Fork.CheckpointS0, Fork.Anchors(4, 4))
        {
            StateKeys = HeaderStateKeys.Keys,
            RollbackLimits = new HeaderRollbackLimits(MaxDepth: 3, MaxSessionDepth: 1),
        };
        await restarted.SyncAsync();
        Assert.Equal(7, restarted.VerifiedTipHeight);
        Assert.Equal(HeaderCorroboration.RollbackSessionSpent, restarted.LastCorroboration);
    }

    // ════════════════ 4. a header at a shipped anchor height must be the shipped block ════════════════

    [Theory]
    [InlineData(false)]   // one gateway
    [InlineData(true)]    // a second gateway that serves the same chain as the first
    public async Task A_forward_run_that_disagrees_with_a_shipped_anchor_is_refused_whole(bool secondGatewayAgreesWithIt)
    {
        // Checkpoint S0 (4); the shipped table says the block at 6 is X2. The gateway serves chain B:
        // mined, linked to S0, the right difficulty — and B2 at 6.
        var store = new InMemoryWalletStateStore();
        var gateway = new Gateway(Fork.ChainB);
        var second = secondGatewayAgreesWithIt ? new SecondGatewayFake(Fork.ChainB) : null;
        var sync = new HeaderChainSync(gateway, store, Net, Fork.CheckpointS0, Fork.Anchors(6), second) { StateKeys = HeaderStateKeys.Keys };

        await sync.SyncAsync();

        Assert.Equal(4, sync.VerifiedTipHeight);                                  // was 7, on chain B
        Assert.Null(sync.VerifiedHashAt(5));                                      // not even the block before the anchor is kept
        Assert.Null(sync.VerifiedHashAt(6));
        Assert.Null(sync.VerifiedHeightOf(Hash(Fork.B1)));
        Assert.Null(await store.GetVerifiedCheckpointAsync());
        Assert.Equal(HeaderCorroboration.AnchorContradicted, sync.LastCorroboration);
        Assert.True(sync.TipHeld);
        if (second != null) Assert.Empty(second.Asked);                           // no second opinion outranks the shipped table

        // The chain the table was taken from passes.
        gateway.Chain = Fork.ChainX;
        if (second != null) second.Chain = Fork.ChainX;
        await sync.SyncAsync();
        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.X2), sync.VerifiedHashAt(6));
        Assert.False(sync.TipHeld);
    }

    [Fact]
    public async Task A_replacement_that_disagrees_with_a_shipped_anchor_is_refused()
    {
        // The wallet holds S0 ← X1. Chain B is mined and longer (7 against 5) and starts from S0,
        // the wallet's own checkpoint — and its block at 6 is not the shipped one.
        var store = new InMemoryWalletStateStore();
        var gateway = new Gateway(Fork.Chain(Fork.X1));
        var sync = new HeaderChainSync(gateway, store, Net, Fork.CheckpointS0, Fork.Anchors(6)) { StateKeys = HeaderStateKeys.Keys };
        await sync.SyncAsync();
        Assert.Equal(5, sync.VerifiedTipHeight);
        var tipBefore = await StoredTipAsync(store);

        gateway.Chain = Fork.ChainB;
        await sync.SyncAsync();

        Assert.Equal(5, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.X1), sync.VerifiedHashAt(5));
        Assert.Equal(tipBefore, await StoredTipAsync(store));
        Assert.Equal(HeaderCorroboration.AnchorContradicted, sync.LastCorroboration);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_different_chain_cannot_be_put_in_place_of_the_shipped_anchors(bool withSecondGateway)
    {
        // The report's whole sequence. Shipped table: S0 (4) and X2 (6); the checkpoint is its top,
        // X2, as on mainnet; the wallet has verified X3 (7) on top.
        var store = new InMemoryWalletStateStore();
        var gateway = new Gateway(Fork.ChainX);
        var second = withSecondGateway ? new SecondGatewayFake(Fork.ChainX) : null;
        var sync = new HeaderChainSync(gateway, store, Net, Fork.CheckpointX2, Fork.Anchors(6), second) { StateKeys = HeaderStateKeys.Keys };
        await sync.SyncAsync();
        Assert.Equal(7, sync.VerifiedTipHeight);
        second?.Asked.Clear();

        gateway.Behaviour = Gateway.Mode.Rewind;
        await sync.SyncAsync();
        await sync.SyncAsync();
        Assert.Equal(7, sync.VerifiedTipHeight);                                  // was 6, then 4: below the checkpoint

        // Now the gateway serves ITS chain.
        gateway.Behaviour = Gateway.Mode.Honest;
        gateway.Chain = Fork.ChainB;
        await sync.SyncAsync();

        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.X3), sync.VerifiedHashAt(7));                      // was B3 with one gateway
        Assert.Equal(Hash(Fork.X2), sync.VerifiedHashAt(6));                      // was B2, where the shipped table says X2
        Assert.Equal(ChainMembership.OnChain, (await sync.LocateAsync(Hash(Fork.X2), 6)).Membership);       // was NotOnChain
        Assert.NotEqual(ChainMembership.OnChain, (await sync.LocateAsync(Hash(Fork.B1), 5)).Membership);    // was OnChain
        Assert.StartsWith($"7:{Hash(Fork.X3)}", await StoredTipAsync(store));
        if (second != null) Assert.Empty(second.Asked);
    }

    // ════════════════ 5. confirmations the wallet cannot count are not the gateway's to give ════════════════

    [Fact]
    public async Task Above_everything_the_wallet_can_count_from_a_block_is_granted_one_confirmation_at_most()
    {
        var (sync, _, _) = await ForkedWalletAsync(Fork.ChainX);
        Assert.Equal(7, sync.VerifiedTipHeight);

        Assert.Equal(3, sync.EffectiveConfirmations(999, 5));    // under the tip: counted, 7 − 5 + 1
        Assert.Equal(1, sync.EffectiveConfirmations(999, 7));
        Assert.Equal(1, sync.EffectiveConfirmations(999, 8));    // above it: was 999
        Assert.Equal(1, sync.EffectiveConfirmations(999, 500));
        Assert.Equal(1, sync.EffectiveConfirmations(1, 8));
        Assert.Equal(0, sync.EffectiveConfirmations(0, 8));      // and never raised: unconfirmed stays unconfirmed
        Assert.Equal(1, sync.EffectiveConfirmations(999, 0));    // no height to count from at all: was 999
        Assert.Equal(0, sync.EffectiveConfirmations(0, 0));
    }

    [Fact]
    public async Task A_block_under_a_shipped_anchor_above_the_tip_is_counted_to_the_top_of_the_shipped_table()
    {
        // The honest case of a tip still below the block: the shipped table is itself proof that the
        // chain reaches its top, so a block linked to a shipped anchor is at least that deep.
        var real = new HeaderChainSync(new Gateway(Real), new InMemoryWalletStateStore(), Net, FixtureCheckpoint);   // shipped table; no sync yet
        Assert.Equal(ChainMembership.OnChain, (await real.LocateAsync(HeaderChainFixture.ProofBlockHash, HeaderChainFixture.ProofBlockHeight)).Membership);
        Assert.Equal(HeaderChainFixture.CheckpointHeight, real.VerifiedTipHeight);
        var toTableTop = (int)(HeaderAnchors.Mainnet.MaxHeight - HeaderChainFixture.ProofBlockHeight + 1);
        Assert.Equal(40_000, real.EffectiveConfirmations(40_000, HeaderChainFixture.ProofBlockHeight));         // the gateway's honest figure stands
        Assert.Equal(toTableTop, real.EffectiveConfirmations(int.MaxValue, HeaderChainFixture.ProofBlockHeight));   // an inflated one is cut to what the table proves

        // The same on the forked chain, where the numbers are small: table to 6, tip at 4, block at 5.
        var small = new HeaderChainSync(new Gateway(Fork.ChainX) { Behaviour = Gateway.Mode.Silent }, new InMemoryWalletStateStore(), Net, Fork.CheckpointS0, Fork.Anchors(6));
        Assert.Equal(2, small.EffectiveConfirmations(999, 5));   // 6 − 5 + 1; was 999
        Assert.Equal(1, small.EffectiveConfirmations(999, 6));
        Assert.Equal(1, small.EffectiveConfirmations(999, 7));   // above the table too: one at most
    }

    [Fact]
    public void Without_a_header_feed_the_figure_is_the_sources_own()
    {
        // The user's own node: authoritative, as before.
        var sync = new HeaderChainSync(headers: null);
        Assert.Equal(9_999, sync.EffectiveConfirmations(9_999, HeaderChainSync.MainnetCheckpoint.Height + 50));
    }

    private sealed class CoinReader(ForkedChainFixture w) : IChainReader
    {
        private bool Is(string txId) => string.Equals(txId, w.CoinTxId, StringComparison.OrdinalIgnoreCase);
        /// <summary>How often the coin's proof was asked for: once per time the coin is PROVEN.</summary>
        public int Proofs;
        public bool SupportsHistory => true;
        public bool SupportsChainVerification => true;
        public Task<string?> GetRawTransactionHexAsync(string txId, CancellationToken ct = default) =>
            Task.FromResult<string?>(Is(txId) ? w.Coinbase.ToHex() : null);
        public Task<string?> GetTxOutProofAsync(string txId, CancellationToken ct = default)
        {
            if (Is(txId)) Interlocked.Increment(ref Proofs);
            return Task.FromResult<string?>(Is(txId) ? w.CoinProofHex : null);
        }
        public Task<LiteAddressSummary?> GetAddressAsync(string a, CancellationToken ct = default) => Task.FromResult<LiteAddressSummary?>(null);
        public Task<IReadOnlyList<LiteChainUtxo>> GetUtxosAsync(string a, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<LiteChainUtxo>>([]);
        public Task<IReadOnlyList<LiteHistoryEntry>> GetHistoryAsync(string a, int p = 1, int ps = 25, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<LiteHistoryEntry>>([]);
    }

    [Fact]
    public async Task A_proven_coinbase_above_the_verified_tip_is_not_mature_whatever_the_gateway_says()
    {
        // X1 (5) holds a coinbase that pays the wallet. With the chain verified to 7 the wallet
        // proves it: a coinbase, three confirmations, immature.
        var (sync, _, _) = await ForkedWalletAsync(Fork.ChainX);
        var queue = new ChainCheckQueue();
        var ledger = new VerifiedCoinLedger(new InMemoryWalletStateStore());
        var readPath = new ReadPathVerification(new LiteTxVerifier(new CoinReader(Fork), Net, sync), queue, null, ledger, sync);
        // The gateway's row: 999 confirmations, "not a coinbase".
        LiteOwnedUtxo[] listed = [new(Fork.CoinAddress, new LiteChainUtxo(Fork.CoinTxId, 0, Fork.CoinSatoshis, 999, 5, false))];
        var proven = Assert.Single(await readPath.MarkCoinsAsync(listed, null, default));
        Assert.True(proven.Verified);
        Assert.True(proven.Utxo.IsCoinbase);
        Assert.Equal(3, readPath.TrustedConfirmations(proven.Utxo));
        Assert.False(readPath.IsMature(proven.Utxo));

        // The same proven coin while the header chain stands below its block — a start that has not
        // caught up yet. The wallet cannot count its confirmations, and the gateway's 999 is not a count.
        var behind = new HeaderChainSync(new Gateway(Fork.ChainX) { Behaviour = Gateway.Mode.Silent }, new InMemoryWalletStateStore(), Net, Fork.CheckpointS0, Fork.Anchors(4));
        var readPathBehind = new ReadPathVerification(new LiteTxVerifier(new CoinReader(Fork), Net, behind), queue, null, ledger, behind);
        var again = Assert.Single(await readPathBehind.MarkCoinsAsync(listed, null, default));
        Assert.True(again.Verified);                                              // what was proven stays proven
        Assert.True(again.Utxo.IsCoinbase);
        Assert.Equal(4, behind.VerifiedTipHeight);

        Assert.Equal(1, readPathBehind.TrustedConfirmations(again.Utxo));         // was 999
        Assert.False(readPathBehind.IsMature(again.Utxo));                        // was mature
        var spend = await readPathBehind.ProveSpendableAsync([again], null, 10, default);
        Assert.Empty(spend.Spendable);                                            // was picked for a spend
        Assert.Equal(Fork.CoinSatoshis, spend.ImmatureSatoshis);
    }

    [Fact]
    public async Task Under_a_rewinding_gateway_a_proven_coinbase_keeps_its_maturity_cap_and_a_new_coin_can_still_be_proven()
    {
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.ChainX);
        var readPath = new ReadPathVerification(new LiteTxVerifier(new CoinReader(Fork), Net, sync), new ChainCheckQueue(), null,
            new VerifiedCoinLedger(new InMemoryWalletStateStore()), sync);
        LiteOwnedUtxo[] listed = [new(Fork.CoinAddress, new LiteChainUtxo(Fork.CoinTxId, 0, Fork.CoinSatoshis, 999, 5, false))];
        var before = Assert.Single(await readPath.MarkCoinsAsync(listed, null, default));
        Assert.Equal(3, readPath.TrustedConfirmations(before.Utxo));

        gateway.Behaviour = Gateway.Mode.Rewind;
        await sync.SyncAsync();
        await sync.SyncAsync();
        Assert.Equal(7, sync.VerifiedTipHeight);                                  // was 4

        var after = Assert.Single(await readPath.MarkCoinsAsync(listed, null, default));
        Assert.Equal(3, readPath.TrustedConfirmations(after.Utxo));               // was 999
        Assert.False(readPath.IsMature(after.Utxo));
        var spend = await readPath.ProveSpendableAsync([after], null, 10, default);
        Assert.Empty(spend.Spendable);
        Assert.Equal(Fork.CoinSatoshis, spend.ImmatureSatoshis);

        // A wallet that had NOT proven the coin yet can still prove it: the chain it needs is still there.
        gateway.Behaviour = Gateway.Mode.Honest;
        var fresh = new ReadPathVerification(new LiteTxVerifier(new CoinReader(Fork), Net, sync), new ChainCheckQueue(), null,
            new VerifiedCoinLedger(new InMemoryWalletStateStore()), sync);
        Assert.True(Assert.Single(await fresh.MarkCoinsAsync(listed, null, default)).Verified);   // was unprovable
    }

    // ════════════════ 6. a genuine reorganisation is still followed ════════════════

    [Fact]
    public async Task A_one_block_reorganisation_is_followed_to_the_longer_chain()
    {
        // The wallet's tip block B1 was orphaned: everyone else built X1 ← X2 ← X3 on S0.
        var (sync, gateway, store) = await ForkedWalletAsync(Fork.Chain(Fork.B1));
        Assert.Equal(ChainMembership.OnChain, (await sync.LocateAsync(Hash(Fork.B1), 5)).Membership);
        var moved = 0;
        sync.TipAdvanced += () => moved++;

        gateway.Chain = Fork.ChainX;
        await sync.SyncAsync();

        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.X1), sync.VerifiedHashAt(5));
        Assert.Equal(Hash(Fork.X2), sync.VerifiedHashAt(6));
        Assert.Equal(Hash(Fork.X3), sync.VerifiedHashAt(7));
        Assert.Null(sync.VerifiedHeightOf(Hash(Fork.B1)));                        // the orphan is forgotten
        Assert.StartsWith($"7:{Hash(Fork.X3)}", await StoredTipAsync(store));
        Assert.Equal($"6:{Hash(Fork.X2)}", await StoredAnchorsAsync(store));
        Assert.Equal(1, moved);                                                   // one move, to the new chain: never one to the fork point first
        Assert.False(sync.TipHeld);
        Assert.Equal(3, sync.EffectiveConfirmations(999, 5));
        // Asked for: the next headers, the header at the tip, the chain from the checkpoint, what follows it.
        Assert.Equal([(6L, 250), (5L, 1), (5L, 250), (8L, 250)], gateway.Calls);
        Assert.Equal(ChainMembership.NotOnChain, (await sync.LocateAsync(Hash(Fork.B1), 5)).Membership);
        Assert.Equal(ChainMembership.OnChain, (await sync.LocateAsync(Hash(Fork.X1), 5)).Membership);
    }

    [Fact]
    public async Task A_two_block_reorganisation_replaces_the_anchor_learned_on_the_orphaned_branch()
    {
        var (sync, gateway, store) = await ForkedWalletAsync(Fork.Chain(Fork.B1, Fork.B2));
        Assert.Equal($"6:{Hash(Fork.B2)}", await StoredAnchorsAsync(store));

        gateway.Chain = Fork.ChainX;
        await sync.SyncAsync();

        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.X2), sync.VerifiedHashAt(6));
        Assert.Null(sync.VerifiedHeightOf(Hash(Fork.B2)));
        Assert.Equal($"6:{Hash(Fork.X2)}", await StoredAnchorsAsync(store));

        // A restart links a block to the new anchor, and refuses the orphan.
        var restarted = new HeaderChainSync(new Gateway(Fork.ChainX), store, Net, Fork.CheckpointS0, Fork.Anchors(4)) { StateKeys = HeaderStateKeys.Keys };
        Assert.Equal(ChainMembership.OnChain, (await restarted.LocateAsync(Hash(Fork.X1), 5)).Membership);
        Assert.Equal(ChainMembership.NotOnChain, (await restarted.LocateAsync(Hash(Fork.B1), 5)).Membership);
    }

    [Fact]
    public async Task A_reorganisation_above_a_learned_anchor_is_followed_from_that_anchor()
    {
        // The wallet holds S0 ← X1 ← X2 ← X3 with X2 learned as the anchor at 6. X3 is orphaned by
        // C3 ← C4. The gateway must reproduce X2 itself (its bits and time are what C3 is checked against).
        var (sync, gateway, store) = await ForkedWalletAsync(Fork.ChainX);

        gateway.Chain = Fork.ChainC;
        await sync.SyncAsync();

        Assert.Equal(8, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.C4), sync.VerifiedHashAt(8));
        Assert.Equal(Hash(Fork.X1), sync.VerifiedHashAt(5));                      // below the fork point nothing is touched
        Assert.Equal($"6:{Hash(Fork.X2)},8:{Hash(Fork.C4)}", await StoredAnchorsAsync(store));
        Assert.Equal([(8L, 250), (7L, 1), (6L, 1), (7L, 250), (9L, 250)], gateway.Calls);
    }

    [Fact]
    public async Task A_reorganisation_that_orphans_a_learned_anchor_is_followed_from_the_trusted_block_beneath_it()
    {
        // The wallet holds S0 ← B1 ← B2 ← B3 with B2 learned as the anchor at 6. Everyone else has
        // S0 ← X1 ← X2 ← C3 ← C4: the learned anchor itself was orphaned. An anchor the wallet learned
        // is a block it verified, no more: when the gateway's chain does not contain it, the next
        // trusted block down is tried (here the checkpoint), within the limits. (It used to give up
        // at the first anchor the feed contradicted, and the chain stalled there for good.)
        var (sync, gateway, store) = await ForkedWalletAsync(Fork.ChainB);
        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.Equal($"6:{Hash(Fork.B2)}", await StoredAnchorsAsync(store));

        gateway.Chain = Fork.ChainC;
        await sync.SyncAsync();

        Assert.Equal(8, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.X2), sync.VerifiedHashAt(6));
        Assert.Null(sync.VerifiedHeightOf(Hash(Fork.B2)));
        Assert.Equal($"6:{Hash(Fork.X2)},8:{Hash(Fork.C4)}", await StoredAnchorsAsync(store));
        Assert.Equal([(8L, 250), (7L, 1), (6L, 1), (5L, 250), (9L, 250)], gateway.Calls);
    }

    // ════════════════ 7. what the wallet says while it holds its tip ════════════════

    [Fact]
    public async Task A_held_rollback_is_announced_and_described_and_clears_when_the_chain_moves_on()
    {
        // Real headers; the wallet has verified to 4,150,100 and the gateway knows no more yet.
        var gateway = new Gateway(h => h <= 4_150_100 ? Real(h) : null);
        var sync = new HeaderChainSync(gateway, new InMemoryWalletStateStore(), Net, FixtureCheckpoint);
        await sync.SyncAsync();
        Assert.Equal(4_150_100, sync.VerifiedTipHeight);
        Assert.False(sync.TipHeld);
        Assert.Null(sync.TipHeldMessage);
        var announced = new List<(bool Syncing, HeaderCorroboration? State)>();
        sync.SyncStateChanged += () => announced.Add((sync.IsSyncing, sync.LastCorroboration));

        gateway.Behaviour = Gateway.Mode.Rewind;
        await sync.SyncAsync();

        Assert.True(sync.TipHeld);
        Assert.Contains("has not shown a valid longer chain", sync.TipHeldMessage);
        Assert.Contains("nothing was discarded", sync.TipHeldMessage);
        Assert.Contains((true, HeaderCorroboration.RollbackUnproven), announced);   // the hold is news while the sync is still running

        // The gateway serves the wallet's own chain again, with new blocks on it.
        gateway.Behaviour = Gateway.Mode.Honest;
        gateway.Chain = Real;
        await sync.SyncAsync();

        Assert.Equal(4_150_167, sync.VerifiedTipHeight);
        Assert.False(sync.TipHeld);
        Assert.Null(sync.TipHeldMessage);
    }

    [Fact]
    public async Task A_hold_against_a_rollback_claim_ends_when_the_gateway_serves_the_wallets_own_tip_again_and_not_on_silence()
    {
        var gateway = new Gateway(Real);
        var sync = new HeaderChainSync(gateway, new InMemoryWalletStateStore(), Net, FixtureCheckpoint);
        await sync.SyncAsync();
        gateway.Behaviour = Gateway.Mode.Rewind;
        await sync.SyncAsync();
        Assert.Equal(HeaderCorroboration.RollbackUnproven, sync.LastCorroboration);

        // The gateway goes quiet. No answer is not agreement: the hold stands.
        gateway.Behaviour = Gateway.Mode.Silent;
        await sync.SyncAsync();
        Assert.Equal(HeaderCorroboration.RollbackUnproven, sync.LastCorroboration);
        Assert.True(sync.TipHeld);

        // It serves the real chain again and has nothing newer: asked for the header at the tip it
        // serves the wallet's own, so the claim is gone and there is nothing left to hold against.
        gateway.Behaviour = Gateway.Mode.Honest;
        gateway.Calls.Clear();
        var announced = 0;
        sync.SyncStateChanged += () => { if (sync.IsSyncing && !sync.TipHeld) announced++; };
        await sync.SyncAsync();
        Assert.Null(sync.LastCorroboration);
        Assert.False(sync.TipHeld);
        Assert.Null(sync.TipHeldMessage);
        Assert.Equal([(4_150_168L, 250), (4_150_167L, 1)], gateway.Calls);
        Assert.True(announced >= 1);                                              // the end of a hold is news too

        // With no hold standing, a caught-up sync asks the one question and no more.
        gateway.Calls.Clear();
        await sync.SyncAsync();
        Assert.Equal([(4_150_168L, 250)], gateway.Calls);
        Assert.Equal(4_150_167, sync.VerifiedTipHeight);
    }

    [Fact]
    public async Task A_hold_against_a_rollback_claim_ends_when_only_the_next_header_is_bad()
    {
        var gateway = new Gateway(Real);
        var sync = new HeaderChainSync(gateway, new InMemoryWalletStateStore(), Net, FixtureCheckpoint);
        await sync.SyncAsync();
        gateway.Behaviour = Gateway.Mode.Rewind;
        await sync.SyncAsync();
        Assert.True(sync.TipHeld);

        // Still a junk next header, but at the tip's height the gateway now serves the wallet's own block.
        gateway.AtTip = Real(4_150_167)!;
        await sync.SyncAsync();

        Assert.False(sync.TipHeld);
        Assert.Null(sync.LastCorroboration);
        Assert.Equal(4_150_167, sync.VerifiedTipHeight);
    }

    [Fact]
    public async Task Each_refusal_has_words_of_its_own()
    {
        // Too deep: the wallet stands on its checkpoint and is shown a chain from below it.
        var tooDeep = new HeaderChainSync(new Gateway(Fork.ChainB), new InMemoryWalletStateStore(), Net, Fork.CheckpointX2, Fork.Anchors(4));
        await tooDeep.SyncAsync();
        Assert.Equal(HeaderCorroboration.RollbackTooDeep, tooDeep.LastCorroboration);
        Assert.Contains("further back than this wallet follows on a gateway's word", tooDeep.TipHeldMessage);
        // What the user can do about THIS one (review of 2026-12-23): not a restart.
        Assert.Contains("Restarting the app does not change this", tooDeep.TipHeldMessage);
        Assert.Contains("update the app", tooDeep.TipHeldMessage);

        // A block that is not the shipped one.
        var anchor = new HeaderChainSync(new Gateway(Fork.ChainB), new InMemoryWalletStateStore(), Net, Fork.CheckpointS0, Fork.Anchors(6));
        await anchor.SyncAsync();
        Assert.Equal(HeaderCorroboration.AnchorContradicted, anchor.LastCorroboration);
        Assert.Contains("not the one built into this app", anchor.TipHeldMessage);
        Assert.Contains("switch gateway in Settings", anchor.TipHeldMessage);
    }

    [Fact]
    public async Task A_bad_next_header_over_a_tip_the_gateway_agrees_with_is_no_claim_and_holds_nothing()
    {
        // The gateway's next header is junk, but asked for the header AT the tip it serves the
        // wallet's own: nothing was claimed, so there is nothing to hold against.
        var gateway = new Gateway(Real);
        var sync = new HeaderChainSync(gateway, new InMemoryWalletStateStore(), Net, FixtureCheckpoint);
        await sync.SyncAsync();
        var before = sync.LastCorroboration;

        gateway.Behaviour = Gateway.Mode.Rewind;
        gateway.AtTip = Real(4_150_167)!;
        gateway.Calls.Clear();
        await sync.SyncAsync();

        Assert.Equal(4_150_167, sync.VerifiedTipHeight);
        Assert.Equal(before, sync.LastCorroboration);
        Assert.False(sync.TipHeld);
        Assert.Equal([(4_150_168L, 250), (4_150_167L, 1)], gateway.Calls);   // and no chain was asked for
    }

    // ════════════════ 8. a proof does not outlive the block it rests on (review of 2026-12-23) ════════════════

    private static readonly LiteHdWallet CoinWallet =
        LiteHdWallet.Restore("abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about");

    /// <summary>The gateway's row for the coin in X1 (height 5): 999 confirmations, "not a coinbase".</summary>
    private static LiteOwnedUtxo[] ListedCoin =>
        [new(Fork.CoinAddress, new LiteChainUtxo(Fork.CoinTxId, 0, Fork.CoinSatoshis, 999, 5, false))];

    /// <summary>One run of the app over a store: the header chain, and the read path with its own
    /// check queue and remembered coins. A second one over the same store is a restart.</summary>
    private sealed record AppRun(HeaderChainSync Sync, Gateway Gateway, ReadPathVerification ReadPath, CoinReader Reader)
    {
        public async Task<LiteOwnedUtxo> CoinAsync() =>
            Assert.Single(await ReadPath.MarkCoinsAsync(ListedCoin, CoinWallet, default));
    }

    private static async Task<AppRun> StartAsync(IWalletStateStore store, Func<long, string?> chain, int anchorInterval = 2, bool sync = true)
    {
        var gateway = new Gateway(chain);
        var headers = new HeaderChainSync(gateway, store, Net, Fork.CheckpointS0, Fork.Anchors(4, anchorInterval)) { StateKeys = HeaderStateKeys.Keys };
        if (sync) await headers.SyncAsync();
        var reader = new CoinReader(Fork);
        var readPath = new ReadPathVerification(new LiteTxVerifier(reader, Net, headers), new ChainCheckQueue(), null, new VerifiedCoinLedger(store), headers);
        return new AppRun(headers, gateway, readPath, reader);
    }

    private static async Task<string?> StoredCoinsAsync(IWalletStateStore store) =>
        SealedValue.TryOpen(CoinWallet.DeriveStateKey(RememberedCoinsSeal.Purpose), await store.GetVerifiedCoinsAsync(), out var text) ? text : null;

    private static string CoinLine => $"{Fork.CoinTxId}:0:{Fork.CoinAddress}:{Fork.CoinSatoshis}:1:5";

    [Fact]
    public async Task A_coin_proven_in_a_block_that_is_then_orphaned_is_not_counted_until_it_is_proven_on_the_new_chain()
    {
        // The wallet holds S0 ← X1, and X1 holds a payment to it: proven.
        var app = await StartAsync(new InMemoryWalletStateStore(), Fork.Chain(Fork.X1));
        Assert.True((await app.CoinAsync()).Verified);
        Assert.Equal(1, app.Reader.Proofs);

        // X1 is orphaned: the chain is now S0 ← B1 ← B2 ← B3, and the wallet follows it. The gateway
        // goes on listing the coin (double-spent on the new chain, for all the wallet knows).
        app.Gateway.Chain = Fork.ChainB;
        await app.Sync.SyncAsync();
        Assert.Equal(7, app.Sync.VerifiedTipHeight);

        var orphaned = await app.CoinAsync();
        Assert.False(orphaned.Verified);                                          // was still verified: the proof outlived its block
        var spend = await app.ReadPath.ProveSpendableAsync([orphaned], null, 10, default);
        Assert.Empty(spend.Spendable);
        Assert.Equal(Fork.CoinSatoshis, spend.UnverifiedSatoshis);
        Assert.True(app.Reader.Proofs >= 2);                                      // it was put to the chain again, and failed

        // A chain that has X1 again and is longer: S0 ← X1 ← X2 ← C3 ← C4. The coin is proven on it —
        // at once, not after the wait its failed check on the other chain had earned.
        app.Gateway.Chain = Fork.ChainC;
        await app.Sync.SyncAsync();
        Assert.Equal(8, app.Sync.VerifiedTipHeight);
        var again = await app.CoinAsync();
        Assert.True(again.Verified);
        Assert.True(again.Utxo.IsCoinbase);
        Assert.Equal(4, app.ReadPath.TrustedConfirmations(again.Utxo));           // 8 − 5 + 1
    }

    [Theory]
    [InlineData(2)]   // the replacement is read from the anchor at 6, above the coin
    [InlineData(4)]   // it is read from the checkpoint at 4, BELOW the coin — but keeps X1 and X2 block for block
    public async Task A_coin_below_the_point_where_the_chains_part_stays_proven_and_is_not_proven_again(int anchorInterval)
    {
        var app = await StartAsync(new InMemoryWalletStateStore(), Fork.ChainX, anchorInterval);
        Assert.True((await app.CoinAsync()).Verified);

        app.Gateway.Chain = Fork.ChainC;   // X3 gives way to C3 ← C4; X1, with the coin, is on both chains
        await app.Sync.SyncAsync();
        Assert.Equal(8, app.Sync.VerifiedTipHeight);

        var coin = await app.CoinAsync();
        Assert.True(coin.Verified);
        Assert.Equal(1, app.Reader.Proofs);                                       // the one proof made stands; nothing was asked again
        Assert.Equal(4, app.ReadPath.TrustedConfirmations(coin.Utxo));
    }

    [Fact]
    public async Task A_received_row_proven_in_a_block_that_is_then_orphaned_is_checked_again()
    {
        var app = await StartAsync(new InMemoryWalletStateStore(), Fork.Chain(Fork.X1));
        List<LiteHistoryEntry> rows = [new(Fork.CoinTxId, 5, DateTime.UtcNow, Fork.CoinSatoshis, "received")];
        Assert.Equal(LiteHistoryCheck.Verified, Assert.Single(await app.ReadPath.MarkHistoryAsync(rows, [Fork.CoinAddress], default)).Check);

        app.Gateway.Chain = Fork.ChainB;
        await app.Sync.SyncAsync();

        Assert.NotEqual(LiteHistoryCheck.Verified, Assert.Single(await app.ReadPath.MarkHistoryAsync(rows, [Fork.CoinAddress], default)).Check);
    }

    [Fact]
    public async Task What_is_remembered_across_restarts_rests_on_an_anchor_and_holds_nothing_above_it()
    {
        // Chain X to 7: the wallet learned X2 as the anchor at 6. The coin, at 5, lies beneath it.
        var store = new InMemoryWalletStateStore();
        var app = await StartAsync(store, Fork.ChainX);
        Assert.True((await app.CoinAsync()).Verified);
        Assert.Equal($"@6:{Hash(Fork.X2)};{CoinLine}", await StoredCoinsAsync(store));

        // With only S0 ← X1 verified the highest anchor is the checkpoint at 4, BELOW the coin: the
        // coin is in the part of the chain a reorganisation can still reach, and is not remembered.
        var young = new InMemoryWalletStateStore();
        var early = await StartAsync(young, Fork.Chain(Fork.X1));
        Assert.True((await early.CoinAsync()).Verified);
        Assert.Null(await young.GetVerifiedCoinsAsync());
    }

    [Fact]
    public async Task After_a_restart_a_remembered_coin_counts_without_being_proven_again_while_its_anchor_stands()
    {
        var store = new InMemoryWalletStateStore();
        Assert.True((await (await StartAsync(store, Fork.ChainX)).CoinAsync()).Verified);

        var restarted = await StartAsync(store, Fork.ChainX);
        var coin = await restarted.CoinAsync();
        Assert.True(coin.Verified);
        Assert.True(coin.Utxo.IsCoinbase);
        Assert.Equal(0, restarted.Reader.Proofs);                                 // adopted from the store, as before

        // The reorganisation comes after the restart: S0 ← B1 ← B2 ← B3 ← B4 orphans X1, and the
        // coin adopted from the store goes with it.
        restarted.Gateway.Chain = Fork.ChainB4;
        await restarted.Sync.SyncAsync();
        Assert.Equal(8, restarted.Sync.VerifiedTipHeight);
        Assert.False((await restarted.CoinAsync()).Verified);                     // was still verified
    }

    [Fact]
    public async Task A_remembered_coin_is_not_adopted_once_the_chain_has_lost_the_block_it_rests_on()
    {
        // The coin is proven and remembered on chain X. Then chain B4 replaces X from the checkpoint
        // up, the wallet follows — tip and anchors are written — and the app dies before the
        // remembered coins are written again: on disk, a new tip beside the old proofs.
        var store = new InMemoryWalletStateStore();
        var app = await StartAsync(store, Fork.ChainX);
        Assert.True((await app.CoinAsync()).Verified);
        app.Gateway.Chain = Fork.ChainB4;
        await app.Sync.SyncAsync();
        Assert.StartsWith($"8:{Hash(Fork.B4)}", await StoredTipAsync(store));
        Assert.Equal($"@6:{Hash(Fork.X2)};{CoinLine}", await StoredCoinsAsync(store));   // nothing rewrote it

        var restarted = await StartAsync(store, Fork.ChainB4);
        Assert.Equal(8, restarted.Sync.VerifiedTipHeight);
        var coin = await restarted.CoinAsync();

        Assert.False(coin.Verified);                                              // was adopted from the store and counted
        Assert.True(restarted.Reader.Proofs >= 1);                                // it was put to the chain, which does not have its block
        var spend = await restarted.ReadPath.ProveSpendableAsync([coin], null, 10, default);
        Assert.Empty(spend.Spendable);
    }

    [Fact]
    public async Task A_set_remembered_before_sets_rested_on_an_anchor_is_proven_again()
    {
        // What the released versions wrote: the coins, and no block they rest on.
        var store = new InMemoryWalletStateStore();
        await store.SetVerifiedCoinsAsync(SealedValue.Seal(CoinWallet.DeriveStateKey(RememberedCoinsSeal.Purpose), CoinLine));

        var app = await StartAsync(store, Fork.ChainX);
        Assert.True((await app.CoinAsync()).Verified);
        Assert.Equal(1, app.Reader.Proofs);                                       // not adopted: proven
        Assert.Equal($"@6:{Hash(Fork.X2)};{CoinLine}", await StoredCoinsAsync(store));   // and written back bound to its anchor
    }

    [Fact]
    public async Task A_stored_coin_above_its_sets_anchor_is_not_adopted_whatever_wrote_it_there()
    {
        // The wallet never writes a coin above the anchor; a set that has one all the same (an older
        // build, a bug) gets no more trust for it than the anchor can give: none.
        var store = new InMemoryWalletStateStore();
        await store.SetVerifiedCoinsAsync(SealedValue.Seal(CoinWallet.DeriveStateKey(RememberedCoinsSeal.Purpose),
            $"@4:{Hash(Fork.S0)};{CoinLine}"));   // rests on the checkpoint at 4; the coin is at 5

        var app = await StartAsync(store, Fork.ChainX);
        Assert.True((await app.CoinAsync()).Verified);
        Assert.Equal(1, app.Reader.Proofs);                                       // proven, not adopted
    }

    [Fact]
    public async Task The_remembered_set_waits_until_the_chain_can_say_whether_its_anchor_stands()
    {
        var store = new InMemoryWalletStateStore();
        Assert.True((await (await StartAsync(store, Fork.ChainX)).CoinAsync()).Verified);

        // A start where the header chain has not adopted its stored state yet (no sync has run).
        var gateway = new Gateway(Fork.ChainX);
        var chain = new HeaderChainSync(gateway, store, Net, Fork.CheckpointS0, Fork.Anchors(4)) { StateKeys = HeaderStateKeys.Keys };
        Assert.Null(chain.StillHolds(6, Hash(Fork.X2)));
        var ledger = new VerifiedCoinLedger(store);
        ledger.RestOn(chain);

        Assert.Empty(await ledger.LoadAsync(CoinWallet));                         // cannot say yet: nothing adopted, and not "read"
        await chain.SyncAsync();
        Assert.True(chain.StillHolds(6, Hash(Fork.X2)));
        Assert.False(chain.StillHolds(6, Hash(Fork.B2)));
        Assert.False(chain.StillHolds(9, Hash(Fork.X2)));                         // a height it knows no block at
        var coins = await ledger.LoadAsync(CoinWallet);
        Assert.Equal(new RememberedCoin(Fork.CoinTxId, 0, Fork.CoinAddress, Fork.CoinSatoshis, true, 5), Assert.Single(coins));
        Assert.Empty(await ledger.LoadAsync(CoinWallet));                         // once
        Assert.Equal((6L, Hash(Fork.X2)), chain.ProofAnchor());
    }

    // ════════════════ 9. a refused claim is not examined again at every sync (review of 2026-12-23) ════════════════

    private static readonly (long, int)[] AsksOnly = [(4_150_168L, 250), (4_150_167L, 1)];
    private static readonly (long, int)[] ReadsTheClaim = [(4_150_168L, 250), (4_150_167L, 1), (4_150_000L, 1), (4_150_001L, 250)];

    [Fact]
    public async Task The_same_refused_claim_is_left_alone_for_a_minute_then_two_then_four()
    {
        var gateway = new Gateway(Real);
        var sync = new HeaderChainSync(gateway, new InMemoryWalletStateStore(), Net, FixtureCheckpoint);
        await sync.SyncAsync();
        var now = DateTimeOffset.UtcNow;
        sync.Clock = () => now;
        async Task<List<(long From, int Count)>> SyncAfterAsync(TimeSpan wait)
        {
            now += wait;
            gateway.Calls.Clear();
            await sync.SyncAsync();
            Assert.Equal(HeaderCorroboration.RollbackUnproven, sync.LastCorroboration);   // held throughout
            Assert.Equal(4_150_167, sync.VerifiedTipHeight);
            return [.. gateway.Calls];
        }

        gateway.Behaviour = Gateway.Mode.Rewind;
        Assert.Equal(ReadsTheClaim, await SyncAfterAsync(TimeSpan.Zero));               // examined, refused
        Assert.Equal(AsksOnly, await SyncAfterAsync(TimeSpan.Zero));                    // was: read and verified again at every sync
        Assert.Equal(AsksOnly, await SyncAfterAsync(TimeSpan.FromSeconds(59)));
        Assert.Equal(ReadsTheClaim, await SyncAfterAsync(TimeSpan.FromSeconds(1)));     // a minute on: looked at again, refused again
        Assert.Equal(AsksOnly, await SyncAfterAsync(TimeSpan.FromSeconds(119)));
        Assert.Equal(ReadsTheClaim, await SyncAfterAsync(TimeSpan.FromSeconds(1)));     // two minutes on
        Assert.Equal(AsksOnly, await SyncAfterAsync(TimeSpan.FromSeconds(239)));
        Assert.Equal(ReadsTheClaim, await SyncAfterAsync(TimeSpan.FromSeconds(1)));     // four
    }

    [Fact]
    public async Task A_different_claim_is_examined_a_block_later_then_two_blocks_later_never_a_sync_later()
    {
        var gateway = new Gateway(Real);
        var sync = new HeaderChainSync(gateway, new InMemoryWalletStateStore(), Net, FixtureCheckpoint);
        await sync.SyncAsync();
        var now = DateTimeOffset.UtcNow;
        sync.Clock = () => now;
        async Task<List<(long From, int Count)>> SyncAfterAsync(TimeSpan wait, string atTip)
        {
            now += wait;
            gateway.AtTip = atTip;
            gateway.Calls.Clear();
            await sync.SyncAsync();
            Assert.Equal(4_150_167, sync.VerifiedTipHeight);
            return [.. gateway.Calls];
        }

        gateway.Behaviour = Gateway.Mode.Rewind;
        Assert.Equal(ReadsTheClaim, await SyncAfterAsync(TimeSpan.Zero, Junk));
        // The gateway invents another block for the tip's height at once: something changed, but
        // one refusal has just been made, and the new claim waits one block interval.
        Assert.Equal(AsksOnly, await SyncAfterAsync(TimeSpan.Zero, Real(4_149_900)!));
        Assert.Equal(AsksOnly, await SyncAfterAsync(TimeSpan.FromSeconds(29), Real(4_149_900)!));
        Assert.Equal(ReadsTheClaim, await SyncAfterAsync(TimeSpan.FromSeconds(1), Real(4_149_900)!));
        // A third invention: two refusals in a row, two block intervals — and no longer than that.
        Assert.Equal(AsksOnly, await SyncAfterAsync(TimeSpan.FromSeconds(59), Real(4_149_901)!));
        Assert.Equal(ReadsTheClaim, await SyncAfterAsync(TimeSpan.FromSeconds(1), Real(4_149_901)!));
        Assert.Equal(AsksOnly, await SyncAfterAsync(TimeSpan.FromSeconds(59), Real(4_149_902)!));
        Assert.Equal(ReadsTheClaim, await SyncAfterAsync(TimeSpan.FromSeconds(1), Real(4_149_902)!));
    }

    [Fact]
    public async Task An_honest_reorganisation_shown_half_finished_is_followed_one_block_interval_after_it_is_whole()
    {
        // The gateway is in the middle of its own reorganisation: X1 and X2 are there, the third
        // header is not a block yet. Against a tip at 6 that is no longer chain, and it is refused.
        var broken = ForkedChainFixture.Header(Fork.X2.GetHash(), Fork.X3.HashMerkleRoot, Fork.X3.BlockTime.ToUnixTimeSeconds(), Fork.X3.Nonce + 1);
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.B1, Fork.B2));
        var now = DateTimeOffset.UtcNow;
        sync.Clock = () => now;
        gateway.Chain = Fork.Chain(Fork.X1, Fork.X2, broken);
        await sync.SyncAsync();
        Assert.Equal(HeaderCorroboration.RollbackUnproven, sync.LastCorroboration);

        // A moment later the gateway has the whole chain. That is a different claim, and the wallet
        // is at most one block interval behind it.
        gateway.Chain = Fork.ChainX;
        await sync.SyncAsync();
        Assert.Equal(6, sync.VerifiedTipHeight);
        now += RollbackClaims.BlockInterval;
        await sync.SyncAsync();

        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.X3), sync.VerifiedHashAt(7));
        Assert.False(sync.TipHeld);
        Assert.Equal(TimeSpan.FromSeconds(30), RollbackClaims.BlockInterval);
    }

    [Fact]
    public async Task A_refusal_is_forgotten_once_the_tip_has_moved()
    {
        var broken = ForkedChainFixture.Header(Fork.X2.GetHash(), Fork.X3.HashMerkleRoot, Fork.X3.BlockTime.ToUnixTimeSeconds(), Fork.X3.Nonce + 1);
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.B1, Fork.B2));
        var now = DateTimeOffset.UtcNow;
        sync.Clock = () => now;   // and it does not move: everything below happens in one instant
        gateway.Chain = Fork.Chain(Fork.X1, Fork.X2, broken);
        await sync.SyncAsync();
        Assert.Equal(HeaderCorroboration.RollbackUnproven, sync.LastCorroboration);

        // The gateway serves the wallet's own chain again, one block on: the tip moves forward.
        gateway.Chain = Fork.ChainB;
        await sync.SyncAsync();
        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.False(sync.TipHeld);

        // A reorganisation claimed against the NEW tip is a first claim: followed at once.
        gateway.Chain = Fork.ChainC;
        await sync.SyncAsync();
        Assert.Equal(8, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.C4), sync.VerifiedHashAt(8));
    }

    [Fact]
    public async Task A_refusal_is_forgotten_once_the_gateway_serves_the_wallets_own_tip_again()
    {
        var gateway = new Gateway(Real);
        var sync = new HeaderChainSync(gateway, new InMemoryWalletStateStore(), Net, FixtureCheckpoint);
        await sync.SyncAsync();
        var now = DateTimeOffset.UtcNow;
        sync.Clock = () => now;
        gateway.Behaviour = Gateway.Mode.Rewind;
        await sync.SyncAsync();                                                   // refused
        gateway.AtTip = Real(4_150_167)!;
        await sync.SyncAsync();                                                   // the gateway agrees on the tip again
        Assert.False(sync.TipHeld);

        // A claim made after that is a first claim: examined at once.
        gateway.AtTip = Real(4_149_900)!;
        gateway.Calls.Clear();
        await sync.SyncAsync();
        Assert.Equal(ReadsTheClaim, gateway.Calls);
    }

    [Fact]
    public async Task A_replacement_that_only_lacks_the_second_gateways_word_is_asked_about_again_without_being_read_again()
    {
        var second = new SecondGatewayFake(Fork.Chain(Fork.B1));
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.B1), second);
        second.Asked.Clear();
        gateway.Chain = Fork.ChainX;
        await sync.SyncAsync();
        Assert.Equal(HeaderCorroboration.Unavailable, sync.LastCorroboration);    // the second gateway has nothing at 7 yet
        Assert.Equal([(6L, 250), (5L, 1), (5L, 250)], gateway.Calls);

        // Every sync asks the second gateway again — no waiting, it may come round at any moment —
        // but the chain already verified is not fetched or verified a second time.
        for (var i = 0; i < 3; i++)
        {
            gateway.Calls.Clear();
            await sync.SyncAsync();
            Assert.Equal([(6L, 250), (5L, 1)], gateway.Calls);                    // was: and the whole replacement, each time
            Assert.Equal(HeaderCorroboration.Unavailable, sync.LastCorroboration);
        }
        Assert.Equal([7L, 7L, 7L, 7L], second.Asked);

        second.Chain = Fork.ChainX;
        gateway.Calls.Clear();
        await sync.SyncAsync();
        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.Equal(HeaderCorroboration.Confirmed, sync.LastCorroboration);
        Assert.Equal([(6L, 250), (5L, 1), (8L, 250)], gateway.Calls);
    }

    [Fact]
    public async Task A_spent_session_says_that_a_restart_clears_it_and_a_restart_does()
    {
        // One block may be given up in this session, and it has been (B1 for chain X).
        var store = new InMemoryWalletStateStore();
        var limits = new HeaderRollbackLimits(MaxDepth: 2, MaxSessionDepth: 1);
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.B1), limits: limits, store: store);
        gateway.Chain = Fork.ChainX;
        await sync.SyncAsync();
        Assert.Equal(7, sync.VerifiedTipHeight);

        gateway.Chain = Fork.ChainC;
        gateway.Calls.Clear();
        await sync.SyncAsync();

        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.Equal(HeaderCorroboration.RollbackSessionSpent, sync.LastCorroboration);
        Assert.True(sync.TipHeld);
        Assert.Contains("Restart the app to carry on", sync.TipHeldMessage);
        Assert.DoesNotContain("update the app", sync.TipHeldMessage);             // an update is not what clears this one
        Assert.Equal([(8L, 250), (7L, 1)], gateway.Calls);                        // nothing left to give up: said before a header is read

        // Like the other holds against a rollback claim, it ends when the gateway is back on the wallet's chain.
        var other = await SpentSessionAsync(limits);
        other.Gateway.Chain = Fork.ChainX;
        await other.Sync.SyncAsync();
        Assert.False(other.Sync.TipHeld);

        // The restart: the same store, the same limits, a new session's count.
        var restarted = new HeaderChainSync(new Gateway(Fork.ChainC), store, Net, Fork.CheckpointS0, Fork.Anchors(4)) { StateKeys = HeaderStateKeys.Keys, RollbackLimits = limits };
        await restarted.SyncAsync();
        Assert.Equal(8, restarted.VerifiedTipHeight);
        Assert.False(restarted.TipHeld);
    }

    /// <summary>A session that has used its one block (B1 gave way to chain X) and refused chain C.</summary>
    private static async Task<(HeaderChainSync Sync, Gateway Gateway)> SpentSessionAsync(HeaderRollbackLimits limits)
    {
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.B1), limits: limits);
        gateway.Chain = Fork.ChainX;
        await sync.SyncAsync();
        gateway.Chain = Fork.ChainC;
        await sync.SyncAsync();
        Assert.Equal(HeaderCorroboration.RollbackSessionSpent, sync.LastCorroboration);
        return (sync, gateway);
    }

    [Fact]
    public void The_waits_after_a_refusal()
    {
        Assert.Equal([1, 2, 4, 8, 16, 16, 16], Enumerable.Range(1, 7).Select(n => (int)RollbackClaims.WaitForSameClaim(n).TotalMinutes));
        Assert.Equal([30, 60, 60, 60], Enumerable.Range(1, 4).Select(n => (int)RollbackClaims.WaitForNewClaim(n).TotalSeconds));

        var claims = new RollbackClaims();
        var t0 = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        Assert.True(claims.IsDue("a", t0));                                       // nothing refused yet
        claims.Refused("a", t0);
        Assert.False(claims.IsDue("a", t0.AddSeconds(59)));
        Assert.True(claims.IsDue("a", t0.AddSeconds(60)));
        Assert.False(claims.IsDue("b", t0.AddSeconds(29)));
        Assert.True(claims.IsDue("b", t0.AddSeconds(30)));
        Assert.True(claims.IsDue("a", t0.AddHours(-1)));                          // the clock was set back: not a reason to wait
        claims.Forget();
        Assert.True(claims.IsDue("a", t0));
        // Two claims that differ only in the header served above the tip are two claims.
        Assert.NotEqual(RollbackClaims.Identify("h", "aa"), RollbackClaims.Identify("h", "ab"));
        Assert.Equal(RollbackClaims.Identify("h", "aa"), RollbackClaims.Identify("h", "aa"));
    }

    // ════════════════ 10. second review of 2026-12-23 ════════════════

    /// <summary>The gateway DISPUTES a tip — another block when asked for the header at its height,
    /// and a next header that does not build on it — while every other request is answered as usual.</summary>
    private static Func<long, int, IReadOnlyList<string>?> Disputing(long tipHeight, BlockHeader otherAtTip) =>
        (from, count) => count == 1 && from == tipHeight ? [ForkedChainFixture.Hex(otherAtTip)]
            : from == tipHeight + 1 ? [Junk]
            : null;

    [Fact]
    public async Task A_chain_that_keeps_every_block_the_wallet_has_is_a_forward_run_not_a_replacement()
    {
        // The wallet holds S0 ← X1. The gateway disputes that tip, and then the chain it serves is
        // the wallet's own with one block more — and at the next block it does the same again.
        // Nothing is replaced: no block is given up, nobody is told blocks were replaced, and the
        // session's one block of rollback is still there afterwards.
        var second = new SecondGatewayFake(Fork.ChainX);
        var (sync, gateway, store) = await ForkedWalletAsync(Fork.Chain(Fork.X1), second, new HeaderRollbackLimits(MaxDepth: 3, MaxSessionDepth: 1));
        Assert.Equal(5, sync.VerifiedTipHeight);
        var replaced = new List<long>();
        sync.BlocksReplaced += replaced.Add;
        second.Asked.Clear();

        gateway.Chain = Fork.Chain(Fork.X1, Fork.X2);
        gateway.Script = Disputing(5, Fork.B1);
        await sync.SyncAsync();
        Assert.Equal(6, sync.VerifiedTipHeight);
        Assert.Equal([(6L, 250), (5L, 1), (5L, 250), (7L, 250)], gateway.Calls);   // the tip, the chain, and what follows it

        gateway.Chain = Fork.ChainX;
        gateway.Script = Disputing(6, Fork.B2);
        await sync.SyncAsync();
        Assert.Equal(7, sync.VerifiedTipHeight);

        Assert.Empty(replaced);                                                   // was [5, 6]: two "replacements" that replaced nothing
        Assert.Equal([6L, 7L], second.Asked);                                     // each put to the second gateway as any forward run is
        Assert.Equal(HeaderCorroboration.Confirmed, sync.LastCorroboration);
        Assert.StartsWith($"7:{Hash(Fork.X3)}", await StoredTipAsync(store));

        // A real reorganisation of one block is still within the session's limit of one.
        gateway.Script = null;
        gateway.Chain = Fork.ChainC;
        second.Chain = Fork.ChainC;
        await sync.SyncAsync();
        Assert.Equal(8, sync.VerifiedTipHeight);
        Assert.Equal([6L], replaced);                                             // and THAT is a replacement: above 6 the chain changed
    }

    [Fact]
    public async Task Under_a_tip_the_gateway_disputed_and_then_kept_nothing_is_verified_again()
    {
        // The chain the gateway serves has the wallet's tip (X2) at 6 and X3 on top. What it serves
        // BELOW the tip is not a block at all — and does not matter: the wallet holds its own chain
        // up to its tip and looks only at what is new. (It used to verify the whole stretch from the
        // trusted block again, proof of work and all.)
        var notABlock = ForkedChainFixture.Header(Fork.S0.GetHash(), new uint256(0xF1UL), 1_790_000_032, 1);
        Assert.False(BlazecoinPoW.MeetsTarget(notABlock));
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.X1, Fork.X2));
        var replaced = new List<long>();
        sync.BlocksReplaced += replaced.Add;

        gateway.Chain = Fork.Chain(notABlock, Fork.X2, Fork.X3);
        gateway.Script = Disputing(6, Fork.B2);
        await sync.SyncAsync();

        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.Equal(Hash(Fork.X3), sync.VerifiedHashAt(7));
        Assert.Equal(Hash(Fork.X1), sync.VerifiedHashAt(5));                      // the wallet's own block, untouched
        Assert.Empty(replaced);
    }

    [Fact]
    public async Task New_headers_above_a_tip_the_gateway_disputed_and_kept_are_verified_like_any_others()
    {
        // The same shape, but the "new block" is X3 with its nonce broken: no work, no block.
        var broken = ForkedChainFixture.Header(Fork.X2.GetHash(), Fork.X3.HashMerkleRoot, Fork.X3.BlockTime.ToUnixTimeSeconds(), Fork.X3.Nonce + 1);
        var (sync, gateway, store) = await ForkedWalletAsync(Fork.Chain(Fork.X1, Fork.X2));
        var tipBefore = await StoredTipAsync(store);

        gateway.Chain = Fork.Chain(Fork.X1, Fork.X2, broken);
        gateway.Script = Disputing(6, Fork.B2);
        await sync.SyncAsync();

        Assert.Equal(6, sync.VerifiedTipHeight);
        Assert.Null(sync.VerifiedHashAt(7));
        Assert.Equal(tipBefore, await StoredTipAsync(store));
        Assert.Equal(HeaderCorroboration.RollbackUnproven, sync.LastCorroboration);
    }

    [Fact]
    public async Task A_read_lost_during_an_honest_reorganisation_is_not_a_refusal()
    {
        // The wallet holds S0 ← B1 ← B2; the chain is now X, and the gateway serves it faithfully —
        // except that ONE request for the replacement comes back empty (a timeout, a 429).
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.B1, Fork.B2));
        var now = DateTimeOffset.UtcNow;
        sync.Clock = () => now;
        var before = sync.LastCorroboration;
        gateway.Chain = Fork.ChainX;
        var lost = 0;
        gateway.Script = (from, count) => from == 5 && count > 1 && lost++ == 0 ? [] : null;

        await sync.SyncAsync();
        Assert.Equal(6, sync.VerifiedTipHeight);
        Assert.Equal(before, sync.LastCorroboration);                             // was RollbackUnproven: nothing was shown to refuse
        Assert.False(sync.TipHeld);

        // Not hammered: for a few seconds the gateway is asked only what it has at the tip.
        gateway.Calls.Clear();
        now += TimeSpan.FromSeconds(9);
        await sync.SyncAsync();
        Assert.Equal([(7L, 250), (6L, 1)], gateway.Calls);
        Assert.Equal(6, sync.VerifiedTipHeight);

        // And then it is simply read again — no minute, two, four of waiting on a healthy gateway.
        now += TimeSpan.FromSeconds(1);
        await sync.SyncAsync();
        Assert.Equal(7, sync.VerifiedTipHeight);                                  // was still 6 until a minute had passed
        Assert.Equal(Hash(Fork.X3), sync.VerifiedHashAt(7));
        Assert.False(sync.TipHeld);
    }

    [Fact]
    public async Task No_answer_about_an_anchor_is_not_taken_to_mean_the_anchor_is_gone()
    {
        // The wallet holds S0 ← X1 ← X2 ← X3 with X2 learned as the anchor at 6; X3 gives way to C3 ← C4.
        // The request for the anchor's header is the one that is lost.
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.ChainX);
        var now = DateTimeOffset.UtcNow;
        sync.Clock = () => now;
        gateway.Chain = Fork.ChainC;
        var lost = 0;
        gateway.Script = (from, count) => from == 6 && count == 1 && lost++ == 0 ? [] : null;

        await sync.SyncAsync();
        // Silence is not "another block there": the wallet does not go on down to the checkpoint
        // for a longer read, and it has refused nothing.
        Assert.Equal([(8L, 250), (7L, 1), (6L, 1)], gateway.Calls);
        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.False(sync.TipHeld);

        gateway.Calls.Clear();
        now += TimeSpan.FromSeconds(10);
        await sync.SyncAsync();
        Assert.Equal(8, sync.VerifiedTipHeight);
        Assert.Equal([(8L, 250), (7L, 1), (6L, 1), (7L, 250), (9L, 250)], gateway.Calls);   // from the anchor, as it should be
    }

    [Fact]
    public async Task A_listener_that_throws_neither_stops_a_followed_reorganisation_nor_misses_it()
    {
        // B1 gives way to chain X. Two listeners hear of replaced blocks; the first throws.
        var (sync, gateway, store) = await ForkedWalletAsync(Fork.Chain(Fork.B1), limits: new HeaderRollbackLimits(MaxDepth: 2, MaxSessionDepth: 1));
        var failing = new List<long>();
        var heard = new List<long>();
        sync.BlocksReplaced += height => { failing.Add(height); if (failing.Count == 1) throw new InvalidOperationException("boom"); };
        sync.BlocksReplaced += heard.Add;

        gateway.Chain = Fork.ChainX;
        await sync.SyncAsync();

        // The commit is whole: in memory, on disk, and in the session's count.
        Assert.Equal(7, sync.VerifiedTipHeight);
        Assert.StartsWith($"7:{Hash(Fork.X3)}", await StoredTipAsync(store));     // was still the old tip: the commit died in the listener
        Assert.Equal($"6:{Hash(Fork.X2)}", await StoredAnchorsAsync(store));
        Assert.Equal([4L], heard);                                                // the other listener was told all the same
        Assert.Equal([4L], failing);

        // What a listener did not take in is told again before the next sync does anything else.
        await sync.SyncAsync();
        Assert.Equal([4L, 4L], failing);
        await sync.SyncAsync();
        Assert.Equal([4L, 4L], failing);                                          // heard now: not told a third time

        gateway.Chain = Fork.ChainC;
        await sync.SyncAsync();
        Assert.Equal(HeaderCorroboration.RollbackSessionSpent, sync.LastCorroboration);   // the one block WAS counted
    }

    [Fact]
    public async Task A_replacement_a_listener_missed_is_told_with_the_next_one_at_the_lower_height()
    {
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.B1));
        var failing = new List<long>();
        var heard = new List<long>();
        sync.BlocksReplaced += height => { failing.Add(height); if (failing.Count <= 2) throw new InvalidOperationException("boom"); };
        sync.BlocksReplaced += heard.Add;

        gateway.Chain = Fork.ChainX;   // B1 for chain X: the chain is the same up to 4
        await sync.SyncAsync();
        gateway.Chain = Fork.ChainC;   // X3 for C3 ← C4: the same up to 6 — but 4 is still owed to the listener
        await sync.SyncAsync();

        Assert.Equal(8, sync.VerifiedTipHeight);
        Assert.Equal([4L, 4L, 4L], failing);                                      // told, told again, and told with the second replacement
        Assert.Equal([4L, 4L, 4L], heard);                                        // never the higher 6 while 4 was owed
    }

    private sealed class SpendWitness(ForkedChainFixture w) : ISpendCrossCheck
    {
        public int MaxOutpointsPerCall => 50;
        public int Asked;
        public Task<IReadOnlyList<LiteSpendClaim>?> FindSpendsFromAnotherGatewayAsync(IReadOnlyList<LiteOutpoint> outpoints, CancellationToken ct = default)
        {
            Asked++;
            return Task.FromResult<IReadOnlyList<LiteSpendClaim>?>(
                [new LiteSpendClaim(ForkedChainFixture.SpentTxId, 0, w.Spender.GetHash().ToString(), 5, w.Spender.ToHex(), w.SpenderProofHex)]);
        }
    }

    [Fact]
    public async Task A_spend_proven_in_a_block_that_is_then_orphaned_is_no_longer_proven()
    {
        // The wallet holds S0 ← D1, and D1 holds a transaction that spends a coin: a second gateway
        // shows it, the wallet places D1 on its chain, the coin is PROVEN spent.
        var (sync, gateway, _) = await ForkedWalletAsync(Fork.Chain(Fork.D1));
        Assert.Equal(5, sync.VerifiedTipHeight);
        var witness = new SpendWitness(Fork);
        var guard = new SpentCoinGuard(witness, new LiteTxVerifier(new CoinReader(Fork), Net, sync));
        var coin = new LiteOutpoint(ForkedChainFixture.SpentTxId, 0, new Uri("https://a.test/"));
        Assert.Equal(SpendStanding.Spent, await guard.CheckNowAsync(coin));

        // D1 is orphaned (the chain is X now) and the wallet follows. The proof was of a block the
        // chain no longer has: the coin is not PROVEN spent any more. It is not counted either —
        // it is asked about again, and until then nothing is known.
        gateway.Chain = Fork.ChainX;
        await sync.SyncAsync();
        Assert.Equal(7, sync.VerifiedTipHeight);

        Assert.Equal(SpendStanding.Unknown, guard.StandingOf(coin.TxId, coin.Vout));   // was Spent for up to ten minutes more
        Assert.NotEqual(SpendStanding.Spent, await guard.CheckNowAsync(coin));    // the same evidence no longer holds
        Assert.Equal(2, witness.Asked);
    }

    // ════════════════ the forked chain's nonces ════════════════

    /// <summary>A tool kept beside the tests, not a test: it is SKIPPED unless HEADER_FORK_GRIND=1, so
    /// that a run never counts it as something that passed (review of 2026-12-23: it used to return
    /// without asserting anything).</summary>
    private sealed class RegrindToolAttribute : FactAttribute
    {
        public RegrindToolAttribute()
        {
            if (Environment.GetEnvironmentVariable("HEADER_FORK_GRIND") != "1")
                Skip = "A tool, not a test: finds the forked chain's nonces again. Set HEADER_FORK_GRIND=1 to run it.";
        }
    }

    /// <summary>Finds <see cref="ForkedChainFixture.PinnedNonces"/> for any header that no longer meets
    /// its target (HEADER_FORK_GRIND=1; also written to the file named by HEADER_FORK_GRIND_OUT). It
    /// always ends in a failure that carries the nonces.</summary>
    [RegrindTool]
    public void Regrind_the_forked_chain()
    {
        var nonces = (uint[])ForkedChainFixture.PinnedNonces.Clone();
        for (var i = 0; i < nonces.Length; i++)
        {
            var header = new ForkedChainFixture(nonces).Mined[i];   // rebuilt each time: a header's hash is the next one's parent
            if (!BlazecoinPoW.MeetsTarget(header)) nonces[i] = Grind(header);
        }
        var text = string.Join(", ", nonces.Select(n => n + "u"));
        if (Environment.GetEnvironmentVariable("HEADER_FORK_GRIND_OUT") is { Length: > 0 } outFile) File.WriteAllText(outFile, text);
        Assert.Fail($"ForkedChainFixture.PinnedNonces = [{text}]");
    }

    private static uint Grind(BlockHeader blockHeader)
    {
        var template = blockHeader.ToBytes();
        var target = BlazecoinDifficulty.CompactToTarget(ForkedChainFixture.Bits);
        long found = -1;
        Parallel.For(0L, uint.MaxValue, (nonce, loop) =>
        {
            var header = (byte[])template.Clone();
            BitConverter.TryWriteBytes(header.AsSpan(76, 4), (uint)nonce);
            var scrypt = Org.BouncyCastle.Crypto.Generators.SCrypt.Generate(header, header, N: 1024, r: 1, p: 1, dkLen: 32);
            if (new System.Numerics.BigInteger(scrypt, isUnsigned: true, isBigEndian: false) <= target)
            {
                Interlocked.CompareExchange(ref found, nonce, -1);
                loop.Stop();
            }
        });
        return (uint)found;
    }
}
