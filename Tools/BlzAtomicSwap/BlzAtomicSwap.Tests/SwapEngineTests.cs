using NBitcoin;

namespace Blazecoin.AtomicSwap.Tests;

/// <summary>
/// Whole swaps on two in-memory chains, with the tool stopped, restarted, doubled and cut off
/// from its node at every point (ATOMIC_SWAPS.md s6a). The rule under test throughout: every
/// swap ends claimed or refunded, no coin is lost, and nothing is sent twice.
/// </summary>
public class SwapEngineTests
{
    private const long FeeA = 1_000, FeeB = 2_000;

    [Fact]
    public async Task A_swap_ends_with_each_side_holding_the_others_coins()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();

        await w.PumpAsync(id, 40);

        AssertOutcome(w, id, SwapOutcome.Claimed, SwapOutcome.Claimed);
        Assert.Equal(SwapWorld.GetSat - FeeB, w.B.BalanceOf(w.Alice.Record(id).Theirs.PayoutScriptHex!));   // Alice has Bob's coins
        Assert.Equal(SwapWorld.GiveSat - FeeA, w.A.BalanceOf(w.Bob.Record(id).Theirs.PayoutScriptHex!));    // Bob has Alice's
        Assert.Equal(2, w.A.Accepted.Count);   // one funding, one claim
        Assert.Equal(2, w.B.Accepted.Count);
    }

    [Fact]
    public async Task The_secret_stays_out_of_the_initiators_record_until_the_claim_is_written()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();

        while (w.Alice.Record(id).Step < SwapStep.ClaimPrepared)
        {
            Assert.Null(w.Alice.Record(id).RevealedSecretHex);
            Assert.Null(w.Bob.Record(id).RevealedSecretHex);
            await w.RoundAsync(id);
        }

        Assert.NotNull(w.Alice.Record(id).RevealedSecretHex);
    }

    [Fact]
    public async Task If_the_other_side_never_funds_the_initiator_takes_the_refund_after_the_lock()
    {
        using var w = new SwapWorld { BobActs = false };
        var id = await w.AgreeAsync();

        await w.PumpAsync(id, 20);
        Assert.Equal(SwapStep.Funded, w.Alice.Record(id).Step);   // locked, waiting: the refund is not open
        Assert.Single(w.A.Accepted);

        w.A.Mine(120);
        await w.PumpAsync(id, 10);

        Assert.Equal(SwapOutcome.Refunded, w.Alice.Record(id).Outcome);
        Assert.Equal(SwapWorld.GiveSat - FeeA, w.A.BalanceOf(w.Alice.Record(id).Ours.PayoutScriptHex!));
    }

    [Fact]
    public async Task If_the_initiator_never_claims_both_sides_take_their_refunds_and_the_secret_is_never_shown()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        while (w.Bob.Record(id).Step != SwapStep.Funded) await w.RoundAsync(id);

        w.AliceActs = false;            // Alice goes away before she claims
        await w.PumpAsync(id, 30);      // Bob's lock (12 blocks) passes
        Assert.Equal(SwapOutcome.Refunded, w.Bob.Record(id).Outcome);

        w.AliceActs = true;             // Alice comes back: Bob's contract is gone, so she must not claim
        w.A.Mine(120);
        await w.PumpAsync(id, 10);

        Assert.Equal(SwapOutcome.Refunded, w.Alice.Record(id).Outcome);
        Assert.Null(w.Alice.Record(id).RevealedSecretHex);
        Assert.Equal(SwapWorld.GiveSat - FeeA, w.A.BalanceOf(w.Alice.Record(id).Ours.PayoutScriptHex!));
        Assert.Equal(SwapWorld.GetSat - FeeB, w.B.BalanceOf(w.Bob.Record(id).Ours.PayoutScriptHex!));
    }

    [Fact]
    public async Task The_participant_reads_the_secret_from_an_unconfirmed_claim()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        while (w.Alice.Record(id).Step != SwapStep.ClaimPrepared) await w.RoundAsync(id);
        await w.Alice.Engine.AdvanceAsync(id);   // the claim is in B's mempool, not in a block

        await w.Bob.Engine.AdvanceAsync(id);

        Assert.Equal(SwapStep.ClaimPrepared, w.Bob.Record(id).Step);
        Assert.Equal(w.Alice.Record(id).RevealedSecretHex, w.Bob.Record(id).RevealedSecretHex);
    }

    // ---- stopping the tool at every step ----

    public static TheoryData<bool, int, bool> CrashPoints()
    {
        var data = new TheoryData<bool, int, bool>();
        foreach (var alice in new[] { true, false })
            for (var save = 1; save <= 7; save++)
                foreach (var afterWrite in new[] { true, false })
                    data.Add(alice, save, afterWrite);
        return data;
    }

    [Theory]
    [MemberData(nameof(CrashPoints))]
    public async Task Stopped_at_any_journal_write_and_restarted_the_swap_still_completes_once(bool alice, int save, bool afterWrite)
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        var party = alice ? w.Alice : w.Bob;
        // The journal dies on this party's Nth write from here on: either just before it (the step
        // was done but not written) or just after it (written, then nothing).
        if (afterWrite) party.Journal.DieAfterSave = party.Journal.Saves + save;
        else party.Journal.DieBeforeSave = party.Journal.Saves + save;

        await w.PumpAsync(id, 60);

        AssertOutcome(w, id, SwapOutcome.Claimed, SwapOutcome.Claimed);
        Assert.Equal(2, w.A.Accepted.Count);   // never a second funding, never a second claim
        Assert.Equal(2, w.B.Accepted.Count);
        Assert.Equal(SwapWorld.GetSat - FeeB, w.B.BalanceOf(w.Alice.Record(id).Theirs.PayoutScriptHex!));
        Assert.Equal(SwapWorld.GiveSat - FeeA, w.A.BalanceOf(w.Bob.Record(id).Theirs.PayoutScriptHex!));
    }

    [Fact]
    public async Task Every_crash_point_in_the_run_is_reached_by_the_test_above()
    {
        // Guards the theory's range: a clean run makes no more journal writes per side than it covers.
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        var (a0, b0) = (w.Alice.Journal.Saves, w.Bob.Journal.Saves);

        await w.PumpAsync(id, 40);

        Assert.InRange(w.Alice.Journal.Saves - a0, 1, 7);
        Assert.InRange(w.Bob.Journal.Saves - b0, 1, 7);
    }

    [Fact]
    public async Task Restarted_after_the_lock_passed_while_it_was_off_the_tool_refunds_at_once()
    {
        using var w = new SwapWorld { BobActs = false };
        var id = await w.AgreeAsync();
        await w.PumpAsync(id, 5);

        w.A.Mine(200);          // the tool is off for a long time
        w.Alice.Restart();
        var seen = new List<StepReport>();
        await new SwapWatcher(w.Alice.Journal, w.Alice.Engine, seen.Add).TickAsync();

        Assert.Equal(SwapStep.RefundPrepared, w.Alice.Record(id).Step);
        Assert.Single(seen);
        Assert.Equal(2, w.A.Accepted.Count);   // the funding and now the refund
    }

    // ---- a broadcast with no answer ----

    [Theory]
    [InlineData(Fault.LandsButNoAnswer)]
    [InlineData(Fault.LostAndNoAnswer)]
    public async Task A_funding_broadcast_with_no_answer_is_neither_assumed_sent_nor_sent_twice(Fault fault)
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        w.A.Faults.Enqueue(fault);

        await w.Alice.Engine.AdvanceAsync(id);
        Assert.Equal(SwapStep.FundingPrepared, w.Alice.Record(id).Step);   // no answer: nothing is written as done

        await w.PumpAsync(id, 40);

        AssertOutcome(w, id, SwapOutcome.Claimed, SwapOutcome.Claimed);
        Assert.Equal(1, w.A.FundingsPrepared);     // the same transaction again, never a new one
        Assert.Equal(2, w.A.Accepted.Count);
    }

    [Theory]
    [InlineData(Fault.LandsButNoAnswer)]
    [InlineData(Fault.LostAndNoAnswer)]
    public async Task A_claim_broadcast_with_no_answer_still_ends_in_one_claim(Fault fault)
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        while (w.Alice.Record(id).Step != SwapStep.ClaimPrepared) await w.RoundAsync(id);
        w.B.Faults.Enqueue(fault);

        await w.PumpAsync(id, 40);

        AssertOutcome(w, id, SwapOutcome.Claimed, SwapOutcome.Claimed);
        Assert.Equal(2, w.B.Accepted.Count);
    }

    // ---- two copies, reused secrets, refusals ----

    [Fact]
    public async Task A_second_copy_of_the_tool_cannot_act_on_a_swap_the_first_one_holds()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        var secondCopy = new SwapEngine(new FileSwapJournal(w.Alice.Folder), w.Chains, new LocalKeySigner(), SwapWorld.Policy);

        using (w.Alice.Journal.TryOwn(id))
        {
            await Assert.ThrowsAsync<SwapBusyException>(() => secondCopy.StepAsync(id));
            Assert.Equal(0, w.A.FundingsPrepared);
        }

        await secondCopy.StepAsync(id);   // released: now it may
        Assert.Equal(1, w.A.FundingsPrepared);
    }

    [Fact]
    public async Task A_secret_hash_is_accepted_for_one_swap_only()
    {
        using var w = new SwapWorld();
        var first = await w.Alice.Negotiator.ProposeAsync("BLZ", SwapWorld.GiveSat, "LTC", SwapWorld.GetSat);
        await w.Bob.Negotiator.AcceptAsync(first);

        var again = first with { SwapId = Guid.NewGuid().ToString("N") };

        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Bob.Negotiator.AcceptAsync(again));
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Bob.Negotiator.AcceptAsync(first));
    }

    [Fact]
    public async Task The_same_message_again_changes_nothing_and_a_different_one_is_refused()
    {
        using var w = new SwapWorld();
        var proposal = await w.Alice.Negotiator.ProposeAsync("BLZ", SwapWorld.GiveSat, "LTC", SwapWorld.GetSat);
        var acceptance = await w.Bob.Negotiator.AcceptAsync(proposal);
        w.Alice.Negotiator.Deliver(acceptance);

        w.Alice.Negotiator.Deliver(acceptance);   // delivered twice: nothing changes
        // A different acceptance would point the contract at another key after the first was agreed.
        Assert.Throws<InvalidOperationException>(() => w.Alice.Negotiator.Deliver(acceptance with { ParticipantClaimKeyHashHex = new string('a', 40) }));
    }

    [Fact]
    public async Task A_notice_that_arrives_again_after_the_swap_finished_is_harmless_and_a_new_one_is_refused()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await w.PumpAsync(id, 40);
        var bobsNotice = w.Bob.Negotiator.OurContractNotice(id)!;

        w.Alice.Negotiator.Deliver(bobsNotice);

        Assert.Throws<InvalidOperationException>(() => w.Alice.Negotiator.Deliver(bobsNotice with { FundingVout = bobsNotice.FundingVout + 1 }));
        Assert.Equal(SwapOutcome.Claimed, w.Alice.Record(id).Outcome);
    }

    [Fact]
    public async Task A_refund_the_node_keeps_refusing_is_parked_and_a_person_can_let_it_go_on()
    {
        using var w = new SwapWorld { BobActs = false };
        var id = await w.AgreeAsync();
        await w.PumpAsync(id, 5);
        w.A.Mine(200);
        w.A.RefuseAll = true;

        await w.PumpAsync(id, 10);

        var parked = w.Alice.Record(id);
        Assert.NotNull(parked.ParkedReason);
        Assert.Equal(SwapStep.RefundPrepared, parked.Step);
        var calls = w.A.BroadcastCalls;
        await w.PumpAsync(id, 5);
        Assert.Equal(calls, w.A.BroadcastCalls);   // parked means it stops trying

        w.A.RefuseAll = false;
        w.Alice.Engine.Resume(id);
        await w.PumpAsync(id, 10);
        Assert.Equal(SwapOutcome.Refunded, w.Alice.Record(id).Outcome);
    }

    [Fact]
    public async Task One_swap_that_cannot_be_read_does_not_stop_the_watcher_reaching_the_others_even_with_no_listener()
    {
        using var w = new SwapWorld { BobActs = false };
        var good = await w.AgreeAsync();
        File.WriteAllText(Path.Combine(w.Alice.Folder, "00broken.swap.json"), "{ not json");
        var errors = new List<string>();

        await new SwapWatcher(w.Alice.Journal, w.Alice.Engine, onError: (id, _) => errors.Add(id)).TickAsync();

        Assert.Equal(["00broken"], errors);
        Assert.True(w.Alice.Record(good).Step >= SwapStep.FundingPrepared);
    }

    // ---- helpers ----

    private static void AssertOutcome(SwapWorld w, string id, SwapOutcome alice, SwapOutcome bob)
    {
        Assert.Equal((SwapStep.Completed, alice), (w.Alice.Record(id).Step, w.Alice.Record(id).Outcome));
        Assert.Equal((SwapStep.Completed, bob), (w.Bob.Record(id).Step, w.Bob.Record(id).Outcome));
    }
}
