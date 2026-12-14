using NBitcoin;
using NBitcoin.DataEncoders;

namespace Blazecoin.AtomicSwap.Tests;

/// <summary>
/// Locks are clock times (2026-12-14). What that buys: the order in which the two refunds open is
/// fixed when the contracts are made and does not move when a chain runs slow or fast. What it
/// asks: that each chain's clock, as our node shows it, is the present, so a chain whose clock is
/// far behind is not funded on and no secret is shown against it.
/// </summary>
public class TimeLockTests
{
    private const long FeeA = 1_000, FeeB = 2_000;

    private sealed class FixedClock(long unixSeconds) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
    }

    private static void Carry(Party from, Party to, string id)
    {
        if (from.Negotiator.OurContractNotice(id) is { } notice && !to.Record(id).Theirs.HasOutpoint) to.Negotiator.Deliver(notice);
    }

    /// <summary>Plays the swap until both contracts are funded and seen, and no further.</summary>
    private static async Task UntilBothHaveFundedAsync(SwapWorld w, string id)
    {
        for (var i = 0; i < 60 && !(w.Alice.Record(id).Step == SwapStep.Funded && w.Bob.Record(id).Step == SwapStep.Funded); i++)
        {
            if (w.Alice.Record(id).Step < SwapStep.Funded) await w.Alice.Engine.AdvanceAsync(id);
            Carry(w.Alice, w.Bob, id);
            if (w.Bob.Record(id).Step < SwapStep.Funded) await w.Bob.Engine.AdvanceAsync(id);
            Carry(w.Bob, w.Alice, id);
            w.A.Mine();
            w.B.Mine();
        }
        Assert.Equal((SwapStep.Funded, SwapStep.Funded), (w.Alice.Record(id).Step, w.Bob.Record(id).Step));
    }

    private static uint LockOf(SwapLeg leg) => leg.Terms()!.LockTime;

    // ---------------------------------------------------------------- the contracts

    [Fact]
    public async Task Each_contract_is_locked_to_a_clock_time_its_policy_length_after_its_chains_clock_and_theirs_opens_the_margin_later()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        var aliceFundsAt = w.A.MedianTime;
        await w.Alice.Engine.AdvanceAsync(id);
        Assert.Equal(aliceFundsAt + SwapWorld.Policy.InitiatorLockSeconds, LockOf(w.Alice.Record(id).Ours));

        await UntilBothHaveFundedAsync(w, id);

        var (aliceLock, bobLock) = (LockOf(w.Alice.Record(id).Ours), LockOf(w.Bob.Record(id).Ours));
        Assert.True(aliceLock >= HtlcContract.LockTimeThreshold && bobLock >= HtlcContract.LockTimeThreshold);   // clock times, not heights
        Assert.True(aliceLock - bobLock >= SwapWorld.Policy.MarginSeconds, $"the initiator's refund opens only {aliceLock - bobLock} s after the participant's");
        // The refund carries the same time, so the chain itself holds it to it.
        Assert.Equal(bobLock, LockOf(w.Alice.Record(id).Theirs));
    }

    // ---------------------------------------------------------------- a chain that runs slow

    [Fact]
    public async Task When_the_participants_chain_slows_to_a_crawl_its_refund_still_opens_before_the_initiators()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await UntilBothHaveFundedAsync(w, id);
        w.AliceActs = false;   // the initiator goes quiet, holding the secret

        // Chain B now makes a block every 50 minutes in place of every 150 seconds. With a lock
        // counted in blocks, Bob's twelve blocks would take ten hours and Alice's hour would run out first.
        w.B.SecondsPerBlock = 3000;
        var (aliceLock, bobLock) = (LockOf(w.Alice.Record(id).Ours), LockOf(w.Bob.Record(id).Ours));
        w.B.Mine();
        while (w.A.MedianTime < w.B.MedianTime) w.A.Mine();   // chain A keeps its pace through the same stretch of time
        Assert.True(w.B.MedianTime > bobLock && w.A.MedianTime < aliceLock, "the test's times: Bob's lock passed, Alice's not");

        await w.Bob.Engine.AdvanceAsync(id);
        w.B.Mine(2);
        await w.Bob.Engine.AdvanceAsync(id);

        // Bob has his coins back, in blocks, while Alice's own refund is still shut.
        Assert.Equal((SwapStep.Completed, SwapOutcome.Refunded), (w.Bob.Record(id).Step, w.Bob.Record(id).Outcome));
        Assert.Equal(SwapWorld.GetSat - FeeB, w.B.BalanceOf(w.Bob.Record(id).Ours.PayoutScriptHex!));
        Assert.True(w.A.MedianTime < aliceLock);

        // Alice comes back: there is nothing of Bob's left to claim, and she is not shown as able to take both.
        w.AliceActs = true;
        w.A.Mine(60);
        await w.PumpAsync(id, 30);
        Assert.Equal(SwapOutcome.Refunded, w.Alice.Record(id).Outcome);
        Assert.Equal(0, w.B.BalanceOf(w.Alice.Record(id).Theirs.PayoutScriptHex!));
    }

    [Fact]
    public async Task When_the_initiators_chain_races_ahead_in_blocks_its_refund_does_not_open_early()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await UntilBothHaveFundedAsync(w, id);
        w.AliceActs = false;
        var aliceLock = LockOf(w.Alice.Record(id).Ours);

        // Chain A makes five hundred blocks in a hundred seconds (a burst of hash rate). Counted in
        // blocks, Alice's 120-block lock would be long past and she could refund while Bob's is still shut.
        w.A.SecondsPerBlock = 1;
        w.A.Mine(100);
        w.A.SecondsPerBlock = 0;
        w.A.Mine(400);
        Assert.True(w.A.MedianTime < aliceLock);

        w.AliceActs = true;
        var report = await w.Alice.Engine.AdvanceAsync(id);

        Assert.NotEqual(SwapStep.RefundPrepared, w.Alice.Record(id).Step);
        Assert.DoesNotContain("refund signed", report.What);
    }

    [Fact]
    public async Task A_refund_is_refused_by_the_chain_until_its_clock_is_past_the_lock_and_the_tool_does_not_send_it_before()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        w.BobActs = false;
        await w.Alice.Engine.AdvanceAsync(id);
        w.A.Mine();
        await w.Alice.Engine.AdvanceAsync(id);
        var entry = w.Alice.Journal.Load(id)!;
        var aliceLock = LockOf(entry.Record.Ours);

        // By hand, with the journal's key, at the very second of the lock: the chain says no.
        var refund = new SwapTransactions(new LocalKeySigner()).Refund(entry.Record, entry.Secrets, SwapWorld.GiveSat, FeeA);
        w.A.SetMedianTime(aliceLock);
        Assert.Equal(BroadcastStatus.Rejected, (await w.A.BroadcastAsync(refund.ToHex())).Status);
        // And the tool, at that second, does not try.
        var calls = w.A.BroadcastCalls;
        await w.Alice.Engine.AdvanceAsync(id);
        Assert.Equal(SwapStep.Funded, w.Alice.Record(id).Step);
        Assert.Equal(calls, w.A.BroadcastCalls);

        // One second on, it is open.
        w.A.SetMedianTime(aliceLock + 1);
        await w.PumpAsync(id, 10);
        Assert.Equal(SwapOutcome.Refunded, w.Alice.Record(id).Outcome);
    }

    // ---------------------------------------------------------------- the audit, on both clocks

    private static readonly ChainProfile OursProfile = new("BLZ", 30, 2, 1_000, 6), TheirsProfile = new("LTC", 150, 2, 2_000, 3);
    private static readonly SwapPolicy Policy = new(3600, 1800, 900);
    private const long Now = 1_800_000_000;
    private static readonly Key OurClaim = new(), TheirRefund = new();
    private static readonly byte[] SecretHash = HtlcContract.HashSecret(Enumerable.Repeat((byte)7, 32).ToArray());

    private static AuditResult ParticipantAudit(long theirLock, long ourClock, long theirClock)
    {
        var contract = HtlcContract.Build(new(SecretHash, OurClaim.PubKey.Hash, TheirRefund.PubKey.Hash, (uint)theirLock));
        var record = new SwapRecord
        {
            Id = "t", Role = SwapRole.Participant, SecretHashHex = Encoders.Hex.EncodeData(SecretHash),
            OurClaimKeyHashHex = Encoders.Hex.EncodeData(OurClaim.PubKey.Hash.ToBytes()), OurRefundKeyHashHex = new string('c', 40),
            Ours = new SwapLeg { Chain = "BLZ", AmountSat = 50 },
            Theirs = new SwapLeg { Chain = "LTC", AmountSat = 2_000_000, ContractHex = Encoders.Hex.EncodeData(contract.ToBytes()), FundingTxId = new string('b', 64) },
        };
        var theirs = new LegView(1000, OutputStatus.Unspent, 5, 2_000_000, Encoders.Hex.EncodeData(HtlcContract.FundingScript(contract).ToBytes()), MedianTime: theirClock);
        return ContractAudit.Check(record, new SwapView(new LegView(1000, OutputStatus.Unknown, MedianTime: ourClock), theirs), TheirsProfile, Policy);
    }

    [Theory]
    // Their lock must open at least 900 s after ours would (our clock + 1800 s), and leave 2700 s on their own clock.
    [InlineData(2700, 0, 0, true)]
    [InlineData(2699, 0, 0, false)]
    // Our chain's clock is ahead of theirs: our lock would open later, so theirs must be later still.
    [InlineData(2700, 600, 0, false)]
    [InlineData(3300, 600, 0, true)]
    // Our node is behind (still syncing): on our clock the lock looks far off; their chain's own clock says otherwise.
    [InlineData(2700, -90_000, 1, false)]
    [InlineData(2700, -90_000, 0, true)]
    // Their chain's clock is already past the lock.
    [InlineData(-1, -90_000, 0, false)]
    public void The_participant_measures_the_initiators_lock_against_both_chains_clocks(long theirLockAfterNow, long ourClockOffset, long theirClockOffset, bool ok)
    {
        var result = ParticipantAudit(Now + theirLockAfterNow, Now + ourClockOffset, Now + theirClockOffset);

        Assert.Equal(ok ? AuditVerdict.Ok : AuditVerdict.Refused, result.Verdict);
    }

    [Fact]
    public void A_refusal_names_the_times_as_a_person_reads_them()
    {
        var result = ParticipantAudit(Now + 2000, Now, Now);

        Assert.Contains("2027-01-15 08:33 UTC", result.Reason);   // their lock
        Assert.Contains("2027-01-15 08:30 UTC", result.Reason);   // ours as it would be
        Assert.Equal("2027-01-15 08:00 UTC", ContractAudit.When(Now));
    }

    // ---------------------------------------------------------------- a contract locked by block height

    [Fact]
    public void A_contract_of_theirs_locked_by_block_height_is_refused_and_one_of_ours_from_an_older_version_is_parked()
    {
        // Their script, with a height where the time should be (built by hand: Build refuses to).
        var ops = HtlcContract.Build(new(SecretHash, OurClaim.PubKey.Hash, TheirRefund.PubKey.Hash, (uint)(Now + 9000))).ToOps().ToList();
        ops[11] = Op.GetPushOp(4_750_123L);
        var byHeight = new Script(ops);
        var record = new SwapRecord
        {
            Id = "t", Role = SwapRole.Participant, SecretHashHex = Encoders.Hex.EncodeData(SecretHash),
            OurClaimKeyHashHex = Encoders.Hex.EncodeData(OurClaim.PubKey.Hash.ToBytes()), OurRefundKeyHashHex = new string('c', 40),
            Ours = new SwapLeg { Chain = "BLZ", AmountSat = 50 },
            Theirs = new SwapLeg { Chain = "LTC", AmountSat = 2_000_000, ContractHex = Encoders.Hex.EncodeData(byHeight.ToBytes()), FundingTxId = new string('b', 64) },
        };
        var theirs = new LegView(1000, OutputStatus.Unspent, 5, 2_000_000, Encoders.Hex.EncodeData(HtlcContract.FundingScript(byHeight).ToBytes()), MedianTime: Now);
        var view = new SwapView(new LegView(1000, OutputStatus.Unknown, MedianTime: Now), theirs);

        var audit = ContractAudit.Check(record, view, TheirsProfile, Policy);
        Assert.Equal(AuditVerdict.Refused, audit.Verdict);
        Assert.Contains("not the swap contract", audit.Reason);
        Assert.Equal(SwapOutcome.Abandoned, Assert.IsType<SwapDecision.Complete>(SwapStateMachine.Decide(record, view, OursProfile, TheirsProfile, Policy)).Outcome);

        // Our own contract from a version that locked by height: not guessed at, whatever the step.
        var ours = record with { Step = SwapStep.Funded, Ours = record.Ours with { ContractHex = Encoders.Hex.EncodeData(byHeight.ToBytes()), FundingTxId = new string('a', 64) } };
        var park = Assert.IsType<SwapDecision.Park>(SwapStateMachine.Decide(ours, view, OursProfile, TheirsProfile, Policy));
        Assert.Contains("block height", park.Reason);
    }

    // ---------------------------------------------------------------- a chain whose clock is not the present

    [Fact]
    public async Task Nothing_is_funded_on_a_chain_whose_clock_is_hours_behind_this_machines()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        var present = w.A.MedianTime;

        // Alice's BLZ node is five hours behind (still syncing): its "now" is the past.
        w.A.SetMedianTime(present - 5 * 3600);
        var report = await w.Alice.Engine.AdvanceAsync(id);

        Assert.Contains("not acting", report.What);
        Assert.Contains("BLZ", report.What);
        Assert.True(report.Resting);
        Assert.Equal(0, w.A.FundingsPrepared);
        Assert.Equal(SwapStep.Negotiating, w.Alice.Record(id).Step);

        // The other chain being the stale one holds it just the same.
        w.A.SetMedianTime(present);
        w.B.SetMedianTime(present - 5 * 3600);
        Assert.Contains("LTC", (await w.Alice.Engine.AdvanceAsync(id)).What);
        Assert.Equal(0, w.A.FundingsPrepared);

        // Caught up: the swap goes on and completes.
        w.B.SetMedianTime(present);
        await w.PumpAsync(id, 40);
        Assert.Equal((SwapOutcome.Claimed, SwapOutcome.Claimed), (w.Alice.Record(id).Outcome, w.Bob.Record(id).Outcome));
    }

    [Fact]
    public async Task A_clock_a_little_behind_as_every_chains_median_time_is_does_not_hold_a_swap()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        w.A.SetMedianTime(w.A.MedianTime - 3 * 3600);   // three hours: inside the four allowed
        w.B.SetMedianTime(w.B.MedianTime - 3600);

        await w.Alice.Engine.AdvanceAsync(id);

        Assert.Equal(1, w.A.FundingsPrepared);
    }

    [Fact]
    public async Task The_initiator_does_not_show_its_secret_against_a_stale_chain_but_a_refund_is_never_held()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await UntilBothHaveFundedAsync(w, id);
        w.A.Mine(2);
        w.B.Mine(2);   // Bob's contract is deep enough to claim

        // Alice's machine is twelve hours ahead of what her nodes show: both chains are stale to her.
        var aliceLock = LockOf(w.Alice.Record(id).Ours);
        w.Alice.Clock = new FixedClock(w.B.MedianTime + 12 * 3600);
        w.Alice.Restart();
        var report = await w.Alice.Engine.AdvanceAsync(id);

        Assert.Contains("not acting", report.What);
        Assert.Equal(SwapStep.Funded, w.Alice.Record(id).Step);            // no claim was signed
        Assert.Null(w.Alice.Record(id).RevealedSecretHex);
        Assert.False(w.Alice.Record(id).SecretMayBePublic);

        // Her own refund, once chain A's clock is past her lock, is taken whatever her machine's clock says.
        w.BobActs = false;
        w.A.SetMedianTime(aliceLock + 1);
        for (var i = 0; i < 10 && w.Alice.Record(id).IsOpen; i++) { await w.Alice.Engine.AdvanceAsync(id); w.A.Mine(); }
        Assert.Equal(SwapOutcome.Refunded, w.Alice.Record(id).Outcome);
    }

    [Fact]
    public async Task A_participant_claims_with_a_secret_that_is_already_public_however_stale_its_node_looks()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await UntilBothHaveFundedAsync(w, id);
        w.A.Mine(2);
        w.B.Mine(2);
        await w.Alice.Engine.AdvanceAsync(id);   // Alice claims Bob's contract: the secret is on chain B
        w.B.Mine();

        w.Bob.Clock = new FixedClock(w.A.MedianTime + 12 * 3600);
        w.Bob.Restart();
        w.AliceActs = false;
        for (var i = 0; i < 10 && w.Bob.Record(id).IsOpen; i++) { await w.Bob.Engine.AdvanceAsync(id); w.A.Mine(); }

        Assert.Equal((SwapStep.Completed, SwapOutcome.Claimed), (w.Bob.Record(id).Step, w.Bob.Record(id).Outcome));
    }

    [Fact]
    public void A_policy_with_no_allowed_clock_lag_is_refused() =>
        Assert.Throws<ArgumentException>(() => new SwapPolicy(MaxClockLagSeconds: 0).Validate());
}
