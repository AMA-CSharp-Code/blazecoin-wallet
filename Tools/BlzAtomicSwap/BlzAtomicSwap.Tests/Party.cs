namespace Blazecoin.AtomicSwap.Tests;

/// <summary>Thrown by the faulty journal where the process "dies".</summary>
public sealed class SimulatedCrash() : Exception("simulated crash");

/// <summary>A journal that can die on its Nth save: before the write (nothing saved) or after it (saved, then dead).</summary>
public sealed class FaultyJournal(ISwapJournal inner) : ISwapJournal
{
    public int Saves { get; private set; }
    public int? DieBeforeSave { get; set; }
    public int? DieAfterSave { get; set; }

    public IReadOnlyList<string> ListIds() => inner.ListIds();
    public SwapEntry? Load(string id) => inner.Load(id);
    public IDisposable? TryOwn(string id) => inner.TryOwn(id);

    public void Save(SwapEntry entry)
    {
        Saves++;
        if (Saves == DieBeforeSave) throw new SimulatedCrash();
        inner.Save(entry);
        if (Saves == DieAfterSave) throw new SimulatedCrash();
    }
}

/// <summary>One side of a swap: a journal folder and an engine that can be thrown away and rebuilt ("restart").</summary>
public sealed class Party
{
    private readonly IReadOnlyDictionary<string, ChainAccess> _chains;
    private readonly SwapPolicy _policy;

    public Party(string folder, IReadOnlyDictionary<string, ChainAccess> chains, SwapPolicy policy)
    {
        Folder = folder;
        _chains = chains;
        _policy = policy;
        Restart();
    }

    public string Folder { get; }
    public FaultyJournal Journal { get; private set; } = null!;
    public SwapNegotiator Negotiator { get; private set; } = null!;
    public SwapEngine Engine { get; private set; } = null!;
    public int Restarts { get; private set; } = -1;
    /// <summary>This machine's clock as the engine sees it from the next <see cref="Restart"/>; null = the real one.</summary>
    public TimeProvider? Clock { get; set; }

    /// <summary>A new process: nothing carried over but the journal folder.</summary>
    public void Restart()
    {
        Journal = new FaultyJournal(new FileSwapJournal(Folder));
        Negotiator = new SwapNegotiator(Journal, _chains, new LocalKeySigner());
        Engine = new SwapEngine(Journal, _chains, new LocalKeySigner(), _policy, Clock);
        Restarts++;
    }

    public SwapRecord Record(string id) => Journal.Load(id)!.Record;
}

/// <summary>Two parties, two fake chains, and the pump that plays a swap out block by block.</summary>
public sealed class SwapWorld : IDisposable
{
    public const long GiveSat = 50_000_000;   // Alice gives on chain A
    public const long GetSat = 2_000_000;     // Bob gives on chain B

    public static readonly ChainProfile ProfileA = new("BLZ", 30, MinConfirmations: 2, SpendFeeSatoshis: 1_000, ClaimSafetyBlocks: 6);
    public static readonly ChainProfile ProfileB = new("LTC", 150, MinConfirmations: 2, SpendFeeSatoshis: 2_000, ClaimSafetyBlocks: 3);
    /// <summary>Initiator 1 h (120 blocks on A at its pace); participant 30 min (12 blocks on B); margin 15 min.</summary>
    public static readonly SwapPolicy Policy = new(InitiatorLockSeconds: 3600, ParticipantLockSeconds: 1800, MarginSeconds: 900);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "blzswap-tests-" + Guid.NewGuid().ToString("N"));

    public SwapWorld()
    {
        Chains = new Dictionary<string, ChainAccess>
        {
            ["BLZ"] = new(ProfileA, A, A),
            ["LTC"] = new(ProfileB, B, B),
        };
        Alice = new Party(Path.Combine(_root, "alice"), Chains, Policy);
        Bob = new Party(Path.Combine(_root, "bob"), Chains, Policy);
    }

    public IReadOnlyDictionary<string, ChainAccess> Chains { get; }
    private static readonly long Start = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public FakeChain A { get; } = new(ProfileA.BlockSpacingSeconds, Start);
    public FakeChain B { get; } = new(ProfileB.BlockSpacingSeconds, Start);
    public Party Alice { get; }
    public Party Bob { get; }
    /// <summary>When false the pump does not carry Bob's contract notice to Alice, and so on.</summary>
    public bool AliceActs { get; set; } = true;
    public bool BobActs { get; set; } = true;

    /// <summary>Proposal and acceptance: both journals now hold the swap.</summary>
    public async Task<string> AgreeAsync()
    {
        var proposal = await Alice.Negotiator.ProposeAsync("BLZ", GiveSat, "LTC", GetSat);
        var acceptance = await Bob.Negotiator.AcceptAsync(proposal);
        Alice.Negotiator.Deliver(acceptance);
        return proposal.SwapId;
    }

    /// <summary>
    /// One round: each acting party advances (a simulated crash restarts it), contract notices are
    /// carried across, and each chain mines a block.
    /// </summary>
    public async Task RoundAsync(string id)
    {
        if (AliceActs) await ActAsync(Alice, Bob, id);
        if (BobActs) await ActAsync(Bob, Alice, id);
        A.Mine();
        B.Mine();
    }

    public async Task PumpAsync(string id, int rounds)
    {
        for (var i = 0; i < rounds; i++)
        {
            await RoundAsync(id);
            if (!Alice.Record(id).IsOpen && !Bob.Record(id).IsOpen) return;
        }
    }

    private static async Task ActAsync(Party party, Party other, string id)
    {
        try
        {
            await party.Engine.AdvanceAsync(id);
        }
        catch (SimulatedCrash)
        {
            party.Restart();
            return;
        }
        if (party.Negotiator.OurContractNotice(id) is { } notice && !other.Record(id).Theirs.HasOutpoint && other.Record(id).IsOpen)
        {
            // The receiving side can die while taking the message in; it is carried again next round.
            try { other.Negotiator.Deliver(notice); }
            catch (SimulatedCrash) { other.Restart(); }
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
