using System.Security.AccessControl;
using System.Security.Principal;
using Blazecoin.AtomicSwap.Cli;
using NBitcoin;

namespace Blazecoin.AtomicSwap.Tests;

/// <summary>
/// The audit of 2026-12-14, each finding as a test over two in-memory chains: a claim that comes
/// back too late, a copy of our spend under another id, a fee raised on a waiting spend, two
/// accepts of one proposal, the journal folder and its saves, and a node reached unprotected.
/// </summary>
public class HardeningTests
{
    private const long FeeA = 1_000, FeeB = 2_000;

    private static void Carry(Party from, Party to, string id)
    {
        if (from.Negotiator.OurContractNotice(id) is { } notice && !to.Record(id).Theirs.HasOutpoint) to.Negotiator.Deliver(notice);
    }

    /// <summary>Plays the swap until Alice (the initiator) has SIGNED her claim and done nothing more with it.</summary>
    private static async Task UntilAliceHasSignedHerClaimAsync(SwapWorld w, string id)
    {
        for (var i = 0; i < 200 && w.Alice.Record(id).Step != SwapStep.ClaimPrepared; i++)
        {
            await w.Alice.Engine.StepAsync(id);
            Carry(w.Alice, w.Bob, id);
            if (w.Alice.Record(id).Step == SwapStep.ClaimPrepared) break;
            await w.Bob.Engine.AdvanceAsync(id);
            Carry(w.Bob, w.Alice, id);
            w.A.Mine();
            w.B.Mine();
        }
        Assert.Equal(SwapStep.ClaimPrepared, w.Alice.Record(id).Step);
        Assert.False(w.Alice.Record(id).SecretMayBePublic);
        Assert.Single(w.B.Accepted);   // Bob's funding and nothing else: the claim has not been sent
    }

    /// <summary>Blocks of chain B, at its own pace, until its clock reaches the lock time of Bob's contract.</summary>
    private static long BlocksToBobsRefund(SwapWorld w, string id) => (w.Alice.Record(id).Theirs.Terms()!.LockTime - w.B.MedianTime) / w.B.SecondsPerBlock;

    // ---------------------------------------------------------------- a claim that comes back too late

    [Fact]
    public async Task A_tool_stopped_between_signing_its_claim_and_sending_it_does_not_send_it_too_late_and_both_sides_refund()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await UntilAliceHasSignedHerClaimAsync(w, id);

        // Alice's tool is off until Bob's refund is nearer than a claim needs.
        w.B.Mine((int)(BlocksToBobsRefund(w, id) - SwapWorld.ProfileB.ClaimSafetyBlocks + 1));
        w.Alice.Restart();
        var report = await w.Alice.Engine.AdvanceAsync(id);

        Assert.Contains("not sending the claim", report.What);
        Assert.False(w.Alice.Record(id).SecretMayBePublic);
        Assert.Single(w.B.Accepted);                                   // nothing of Alice's reached chain B
        Assert.Null(w.Bob.Record(id).RevealedSecretHex);               // and Bob never saw the secret

        // Both locks run out; each side takes its own coins back, and nobody holds both.
        w.A.Mine(200);
        w.B.Mine(20);
        await w.PumpAsync(id, 40);

        Assert.Equal((SwapStep.Completed, SwapOutcome.Refunded), (w.Alice.Record(id).Step, w.Alice.Record(id).Outcome));
        Assert.Equal((SwapStep.Completed, SwapOutcome.Refunded), (w.Bob.Record(id).Step, w.Bob.Record(id).Outcome));
        Assert.Equal(SwapWorld.GiveSat - FeeA, w.A.BalanceOf(w.Alice.Record(id).Ours.PayoutScriptHex!));
        Assert.Equal(SwapWorld.GetSat - FeeB, w.B.BalanceOf(w.Bob.Record(id).Ours.PayoutScriptHex!));
        Assert.Equal(0, w.B.BalanceOf(w.Alice.Record(id).Theirs.PayoutScriptHex!));
        Assert.Equal(0, w.A.BalanceOf(w.Bob.Record(id).Theirs.PayoutScriptHex!));
    }

    [Theory]
    [InlineData(Fault.LostAndNoAnswer)]
    [InlineData(Fault.Refuse)]
    public async Task That_the_claim_may_have_left_is_written_down_before_it_is_sent_whatever_the_node_answers(Fault fault)
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await UntilAliceHasSignedHerClaimAsync(w, id);
        w.B.Faults.Enqueue(fault);

        await w.Alice.Engine.StepAsync(id);

        Assert.True(w.Alice.Record(id).SecretMayBePublic);
        Assert.Single(w.B.Accepted);   // it did not arrive, and still the journal says it may have
    }

    [Fact]
    public async Task A_tool_that_dies_as_it_sends_the_claim_finds_on_restart_that_the_secret_may_be_out_and_keeps_sending()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await UntilAliceHasSignedHerClaimAsync(w, id);

        // The write that says "may have left" lands, and the process dies before the send.
        w.Alice.Journal.DieAfterSave = w.Alice.Journal.Saves + 1;
        await Assert.ThrowsAsync<SimulatedCrash>(() => w.Alice.Engine.StepAsync(id));
        w.Alice.Restart();
        Assert.True(w.Alice.Record(id).SecretMayBePublic);

        // Back too late: but the secret may be public, so the claim is sent all the same (not sending it would help nobody).
        w.B.Mine((int)(BlocksToBobsRefund(w, id) - 1));
        await w.Alice.Engine.AdvanceAsync(id);

        Assert.Equal(2, w.B.Accepted.Count);
    }

    // ---------------------------------------------------------------- a copy of our spend under another id

    [Fact]
    public async Task A_copy_of_our_claim_with_another_id_that_a_miner_confirmed_still_completes_the_swap()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await UntilAliceHasSignedHerClaimAsync(w, id);

        // The same claim with one byte of padding added to its script: same coins to the same place, another id.
        var claim = Transaction.Parse(w.Alice.Record(id).Theirs.SpendTxHex!, Network.Main);
        var copy = claim.Clone();
        copy.Inputs[0].ScriptSig = new Script(new[] { Op.GetPushOp(new byte[] { 1 }), OpcodeType.OP_DROP }.Concat(claim.Inputs[0].ScriptSig.ToOps()));
        Assert.NotEqual(claim.GetHash(), copy.GetHash());
        w.B.MineDirectly(copy);

        await w.PumpAsync(id, 40);

        Assert.Equal((SwapStep.Completed, SwapOutcome.Claimed), (w.Alice.Record(id).Step, w.Alice.Record(id).Outcome));
        Assert.Null(w.Alice.Record(id).ParkedReason);
        Assert.Equal(SwapWorld.GetSat - FeeB, w.B.BalanceOf(w.Alice.Record(id).Theirs.PayoutScriptHex!));
        // Alice did not also take her own coins back.
        Assert.Equal(0, w.A.BalanceOf(w.Alice.Record(id).Ours.PayoutScriptHex!));
    }

    // ---------------------------------------------------------------- raising the fee of a waiting spend

    [Fact]
    public async Task The_fee_of_a_signed_claim_is_raised_before_it_is_sent()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await UntilAliceHasSignedHerClaimAsync(w, id);
        var before = w.Alice.Record(id).Theirs;

        var report = await w.Alice.Engine.RaiseFeeAsync(id, 5 * FeeB);

        var after = w.Alice.Record(id).Theirs;
        Assert.Contains("10000", report.What);
        Assert.Equal((FeeB, 5 * FeeB), (before.SpendFeeSat, after.SpendFeeSat));
        Assert.NotEqual(before.SpendTxId, after.SpendTxId);
        Assert.Null(after.ReplacedSpendTxId);              // nothing was waiting: there is nothing to replace
        Assert.False(w.Alice.Record(id).SecretMayBePublic);   // signing again sends nothing

        await w.PumpAsync(id, 40);
        Assert.Equal(SwapOutcome.Claimed, w.Alice.Record(id).Outcome);
        Assert.Equal(SwapWorld.GetSat - 5 * FeeB, w.B.BalanceOf(after.PayoutScriptHex!));
    }

    [Fact]
    public async Task A_claim_waiting_unconfirmed_is_replaced_by_one_with_a_higher_fee()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await UntilAliceHasSignedHerClaimAsync(w, id);
        await w.Alice.Engine.AdvanceAsync(id);   // sent: it waits in B's mempool
        var first = w.Alice.Record(id).Theirs.SpendTxId!;
        Assert.Equal(2, w.B.Accepted.Count);

        await w.Alice.Engine.RaiseFeeAsync(id, 3 * FeeB);
        Assert.Equal(first, w.Alice.Record(id).Theirs.ReplacedSpendTxId);
        await w.Alice.Engine.RaiseFeeAsync(id, 4 * FeeB);   // and again, while the first still waits
        Assert.Equal(first, w.Alice.Record(id).Theirs.ReplacedSpendTxId);
        await w.Alice.Engine.AdvanceAsync(id);

        Assert.Equal(first, Assert.Single(w.B.Replaced).GetHash().ToString());
        Assert.Equal(w.Alice.Record(id).Theirs.SpendTxId, w.B.Accepted[^1].GetHash().ToString());

        await w.PumpAsync(id, 40);
        Assert.Equal((SwapOutcome.Claimed, SwapOutcome.Claimed), (w.Alice.Record(id).Outcome, w.Bob.Record(id).Outcome));
        Assert.Equal(SwapWorld.GetSat - 4 * FeeB, w.B.BalanceOf(w.Alice.Record(id).Theirs.PayoutScriptHex!));
    }

    [Fact]
    public async Task If_the_first_claim_confirms_after_all_the_swap_still_completes()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await UntilAliceHasSignedHerClaimAsync(w, id);
        await w.Alice.Engine.AdvanceAsync(id);
        await w.Alice.Engine.RaiseFeeAsync(id, 3 * FeeB);
        w.B.Mine();   // the first one is mined before the replacement is ever sent

        await w.PumpAsync(id, 40);

        Assert.Equal((SwapStep.Completed, SwapOutcome.Claimed), (w.Alice.Record(id).Step, w.Alice.Record(id).Outcome));
        Assert.Empty(w.B.Replaced);
        Assert.Equal(SwapWorld.GetSat - FeeB, w.B.BalanceOf(w.Alice.Record(id).Theirs.PayoutScriptHex!));
    }

    [Fact]
    public async Task A_refund_fee_is_raised_too_and_the_refund_keeps_its_lock()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        w.BobActs = false;                       // Bob never funds: Alice will refund
        for (var i = 0; i < 300 && w.Alice.Record(id).Step != SwapStep.RefundPrepared; i++)
        {
            await w.Alice.Engine.StepAsync(id);
            if (w.Alice.Record(id).Step != SwapStep.RefundPrepared) w.A.Mine();
        }
        Assert.Equal(SwapStep.RefundPrepared, w.Alice.Record(id).Step);

        await w.Alice.Engine.RaiseFeeAsync(id, 7 * FeeA);

        var refund = Transaction.Parse(w.Alice.Record(id).Ours.SpendTxHex!, Network.Main);
        Assert.Equal(w.Alice.Record(id).Ours.Terms()!.LockTime, refund.LockTime.Value);
        Assert.Equal(HtlcContract.SpendSequence, refund.Inputs[0].Sequence.Value);
        await w.PumpAsync(id, 20);
        Assert.Equal(SwapOutcome.Refunded, w.Alice.Record(id).Outcome);
        Assert.Equal(SwapWorld.GiveSat - 7 * FeeA, w.A.BalanceOf(w.Alice.Record(id).Ours.PayoutScriptHex!));
    }

    [Fact]
    public async Task A_fee_is_raised_only_upwards_only_on_a_waiting_spend_and_never_on_a_confirmed_one()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();

        // Nothing signed yet.
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Alice.Engine.RaiseFeeAsync(id, 9_000));

        await UntilAliceHasSignedHerClaimAsync(w, id);
        await Assert.ThrowsAsync<ArgumentException>(() => w.Alice.Engine.RaiseFeeAsync(id, FeeB));        // not higher
        await Assert.ThrowsAsync<ArgumentException>(() => w.Alice.Engine.RaiseFeeAsync(id, FeeB - 1));
        await Assert.ThrowsAsync<ArgumentException>(() => w.Alice.Engine.RaiseFeeAsync(id, SwapWorld.GetSat));   // the whole amount

        await w.Alice.Engine.AdvanceAsync(id);
        w.B.Mine();   // the claim is in a block
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Alice.Engine.RaiseFeeAsync(id, 3 * FeeB));

        await w.PumpAsync(id, 40);
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Alice.Engine.RaiseFeeAsync(id, 3 * FeeB));   // finished
    }

    [Fact]
    public void A_claim_and_a_refund_both_say_they_may_be_replaced_and_a_refund_is_still_held_to_its_lock()
    {
        var outpoint = new OutPoint(uint256.One, 0);
        var claim = HtlcContract.BuildClaim(outpoint, 10_000, new Script(OpcodeType.OP_TRUE), 100);
        var refund = HtlcContract.BuildRefund(outpoint, 10_000, new Script(OpcodeType.OP_TRUE), 100, 1_900_000_000);

        Assert.Equal(0xFFFFFFFDu, claim.Inputs[0].Sequence.Value);
        Assert.Equal(0xFFFFFFFDu, refund.Inputs[0].Sequence.Value);
        Assert.Equal(0u, claim.LockTime.Value);
        Assert.Equal(1_900_000_000u, refund.LockTime.Value);
        Assert.True(refund.Inputs[0].Sequence.Value < 0xFFFFFFFF);   // not final: the lock time counts
    }

    [Fact]
    public async Task The_command_line_raises_a_fee()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await UntilAliceHasSignedHerClaimAsync(w, id);
        var said = new List<string>();
        var errors = new List<string>();
        var output = new Capture(said, errors);
        var services = SwapComposition.Build(new FileSwapJournal(w.Alice.Folder), w.Chains, SwapWorld.Policy);
        var commandLine = new CommandLine(SwapComposition.Commands(services, output), output);

        Assert.Equal(CommandLine.Ok, await commandLine.RunAsync(["raise-fee", id, "6000"], default));
        Assert.Contains("6000", Assert.Single(said));
        Assert.Equal(6_000, w.Alice.Record(id).Theirs.SpendFeeSat);

        Assert.Equal(CommandLine.Failed, await commandLine.RunAsync(["raise-fee", id, "6000"], default));    // not higher
        Assert.Equal(CommandLine.Failed, await commandLine.RunAsync(["raise-fee", id, "0.5"], default));
        Assert.Equal(CommandLine.Failed, await commandLine.RunAsync(["raise-fee", id, "-7"], default));
        Assert.Equal(CommandLine.Misused, await commandLine.RunAsync(["raise-fee", id], default));
        Assert.Equal(3, errors.Count(e => !e.StartsWith("usage", StringComparison.Ordinal)));
        Assert.Contains("raise-fee", CommandLine.Usage(SwapComposition.Commands(services, output)));
    }

    private sealed class Capture(List<string> lines, List<string> errors) : IOutput
    {
        public void Line(string text) => lines.Add(text);
        public void Error(string text) => errors.Add(text);
    }

    // ---------------------------------------------------------------- giving up a swap that has sent nothing

    [Fact]
    public async Task A_swap_whose_funding_is_signed_but_never_sent_is_abandoned_and_its_coins_given_back()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await w.Alice.Engine.StepAsync(id);   // signed and written down; not sent
        Assert.Equal(SwapStep.FundingPrepared, w.Alice.Record(id).Step);
        Assert.False(w.Alice.Record(id).FundingMayHaveLeft);
        var funding = w.Alice.Record(id).Ours.FundingTxHex!;

        var report = await w.Alice.Engine.AbandonAsync(id);

        Assert.Contains("back in the wallet", report.What);
        Assert.Equal(funding, Assert.Single(w.A.FundingsReleased));
        Assert.Equal((SwapStep.Completed, SwapOutcome.Abandoned), (w.Alice.Record(id).Step, w.Alice.Record(id).Outcome));
        Assert.Empty(w.A.Accepted);
        // It is over: further steps do nothing, and it cannot be abandoned twice.
        Assert.True((await w.Alice.Engine.AdvanceAsync(id)).Resting);
        Assert.Equal(0, w.A.BroadcastCalls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Alice.Engine.AbandonAsync(id));
    }

    [Fact]
    public async Task A_swap_still_being_agreed_is_abandoned_with_nothing_to_give_back()
    {
        using var w = new SwapWorld();
        var proposal = await w.Alice.Negotiator.ProposeAsync("BLZ", SwapWorld.GiveSat, "LTC", SwapWorld.GetSat);

        var report = await w.Alice.Engine.AbandonAsync(proposal.SwapId);

        Assert.Equal(SwapOutcome.Abandoned, w.Alice.Record(proposal.SwapId).Outcome);
        Assert.DoesNotContain("wallet", report.What);
        Assert.Empty(w.A.FundingsReleased);
    }

    [Theory]
    [InlineData(Fault.None)]
    [InlineData(Fault.LostAndNoAnswer)]
    [InlineData(Fault.LandsButNoAnswer)]
    public async Task Once_the_funding_may_have_left_the_swap_cannot_be_abandoned(Fault fault)
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await w.Alice.Engine.StepAsync(id);
        w.A.Faults.Enqueue(fault);
        await w.Alice.Engine.StepAsync(id);   // the first attempt to send it

        Assert.True(w.Alice.Record(id).FundingMayHaveLeft);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => w.Alice.Engine.AbandonAsync(id));
        Assert.Contains("may be on the network", error.Message);
        Assert.True(w.Alice.Record(id).IsOpen);
        Assert.Empty(w.A.FundingsReleased);
    }

    [Fact]
    public async Task That_the_funding_may_have_left_is_written_down_before_it_is_sent()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await w.Alice.Engine.StepAsync(id);

        // The write lands and the process dies before the send: on restart nobody can say it did not go.
        w.Alice.Journal.DieAfterSave = w.Alice.Journal.Saves + 1;
        await Assert.ThrowsAsync<SimulatedCrash>(() => w.Alice.Engine.StepAsync(id));
        w.Alice.Restart();

        Assert.True(w.Alice.Record(id).FundingMayHaveLeft);
        Assert.Empty(w.A.Accepted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Alice.Engine.AbandonAsync(id));
    }

    [Fact]
    public async Task A_funding_the_node_refuses_outright_never_left_so_the_swap_can_still_be_abandoned()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await w.Alice.Engine.StepAsync(id);
        w.A.RefuseAll = true;
        for (var i = 0; i < 5; i++) await w.Alice.Engine.StepAsync(id);   // refused until the swap is parked

        Assert.NotNull(w.Alice.Record(id).ParkedReason);
        Assert.False(w.Alice.Record(id).FundingMayHaveLeft);

        await w.Alice.Engine.AbandonAsync(id);

        Assert.Equal(SwapOutcome.Abandoned, w.Alice.Record(id).Outcome);
        Assert.Null(w.Alice.Record(id).ParkedReason);
        Assert.Single(w.A.FundingsReleased);
    }

    [Fact]
    public async Task A_refusal_after_the_funding_was_once_taken_does_not_make_it_abandonable_again()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await w.Alice.Engine.StepAsync(id);
        w.A.Faults.Enqueue(Fault.LostAndNoAnswer);   // the first attempt: no answer, so it may be out
        await w.Alice.Engine.StepAsync(id);
        w.A.RefuseAll = true;
        await w.Alice.Engine.StepAsync(id);          // a later attempt is refused

        Assert.True(w.Alice.Record(id).FundingMayHaveLeft);
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Alice.Engine.AbandonAsync(id));
    }

    [Fact]
    public async Task If_the_wallet_cannot_be_reached_the_swap_is_still_closed_and_the_person_is_told_about_the_coins()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await w.Alice.Engine.StepAsync(id);
        w.A.ReleaseFails = true;

        var report = await w.Alice.Engine.AbandonAsync(id);

        Assert.Equal(SwapOutcome.Abandoned, w.Alice.Record(id).Outcome);
        Assert.Contains("could not be reached", report.What);
        Assert.Contains("restarts", report.What);
    }

    [Fact]
    public async Task The_command_line_abandons_a_swap_and_refuses_one_that_is_under_way()
    {
        using var w = new SwapWorld();
        var id = await w.AgreeAsync();
        await w.Alice.Engine.StepAsync(id);
        var (said, errors) = (new List<string>(), new List<string>());
        var output = new Capture(said, errors);
        var services = SwapComposition.Build(new FileSwapJournal(w.Alice.Folder), w.Chains, SwapWorld.Policy);
        var commandLine = new CommandLine(SwapComposition.Commands(services, output), output);

        Assert.Equal(CommandLine.Ok, await commandLine.RunAsync(["abandon", id], default));
        Assert.Contains("abandoned", Assert.Single(said));
        Assert.Equal(CommandLine.Failed, await commandLine.RunAsync(["abandon", id], default));           // finished
        Assert.Equal(CommandLine.Failed, await commandLine.RunAsync(["abandon", "no-such-swap"], default));
        Assert.Equal(CommandLine.Misused, await commandLine.RunAsync(["abandon"], default));

        var second = await w.AgreeAsync();
        await w.Alice.Engine.AdvanceAsync(second);   // funded and sent
        Assert.Equal(CommandLine.Failed, await commandLine.RunAsync(["abandon", second], default));
        Assert.Contains(errors, e => e.Contains("may be on the network"));
    }

    // ---------------------------------------------------------------- two accepts of one proposal

    [Fact]
    public async Task While_one_accept_of_a_proposal_is_under_way_a_second_is_turned_away()
    {
        using var w = new SwapWorld();
        var proposal = await w.Alice.Negotiator.ProposeAsync("BLZ", SwapWorld.GiveSat, "LTC", SwapWorld.GetSat);

        using (w.Bob.Journal.TryOwn(proposal.SwapId))
            await Assert.ThrowsAsync<SwapBusyException>(() => w.Bob.Negotiator.AcceptAsync(proposal));
        // The same secret under another swap's name is held off too, so "one secret, one swap" cannot be raced.
        using (w.Bob.Journal.TryOwn("hash-" + proposal.SecretHashHex))
            await Assert.ThrowsAsync<SwapBusyException>(() => w.Bob.Negotiator.AcceptAsync(proposal with { SwapId = "another" }));
        Assert.Empty(w.Bob.Journal.ListIds());

        var acceptance = await w.Bob.Negotiator.AcceptAsync(proposal);
        var keys = w.Bob.Journal.Load(proposal.SwapId)!.Secrets;

        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Bob.Negotiator.AcceptAsync(proposal));
        Assert.Equal(keys, w.Bob.Journal.Load(proposal.SwapId)!.Secrets);   // the first acceptance's keys are still the ones on disk
        Assert.Equal(acceptance.ParticipantClaimKeyHashHex, w.Bob.Record(proposal.SwapId).OurClaimKeyHashHex);
        // The locks are given back: nothing is left held.
        using var free = w.Bob.Journal.TryOwn(proposal.SwapId);
        Assert.NotNull(free);
    }

    // ---------------------------------------------------------------- the journal folder and its saves

    private static string TempFolder() => Path.Combine(Path.GetTempPath(), "blzswap-hardening-" + Guid.NewGuid().ToString("N"));

    private static SwapEntry Entry(string id, string note) => new(
        new SwapRecord
        {
            Id = id, Role = SwapRole.Initiator, SecretHashHex = new string('a', 64), OurClaimKeyHashHex = new string('b', 40), OurRefundKeyHashHex = new string('c', 40),
            Ours = new SwapLeg { Chain = "BLZ", AmountSat = 1 }, Theirs = new SwapLeg { Chain = "LTC", AmountSat = 1 }, LastNote = note,
        },
        new SwapSecrets("secret", "claim-key", "refund-key"));

    [Fact]
    public void A_journal_folder_the_tool_makes_is_for_its_owner_alone()
    {
        var root = TempFolder();
        var folder = Path.Combine(root, "deep", "journal");
        try
        {
            var journal = new FileSwapJournal(folder);
            journal.Save(Entry("one", "first"));

            Assert.Empty(PrivateFolder.OtherReaders(folder));
            if (OperatingSystem.IsWindows())
            {
                var security = new DirectoryInfo(folder).GetAccessControl();
                Assert.True(security.AreAccessRulesProtected);   // nothing is taken from the folder above
                var allowed = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Select(r => r.IdentityReference).Distinct().ToList();
                Assert.Equal(2, allowed.Count);
                Assert.Contains(WindowsIdentity.GetCurrent().User!, allowed);
                Assert.Contains(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), allowed);
                // The entry file takes the folder's list.
                var file = new FileInfo(Path.Combine(folder, "one.swap.json")).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
                Assert.All(file, r => Assert.Contains(r.IdentityReference, allowed));
            }
            else
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(folder, "one.swap.json")));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void A_folder_that_was_already_there_is_left_as_it_is_and_others_who_can_read_it_are_named()
    {
        var folder = TempFolder();
        Directory.CreateDirectory(folder);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var info = new DirectoryInfo(folder);
                var security = info.GetAccessControl();
                security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                info.SetAccessControl(security);
            }

            Assert.False(PrivateFolder.Create(folder));
            _ = new FileSwapJournal(folder);

            if (OperatingSystem.IsWindows())
            {
                Assert.Contains(PrivateFolder.OtherReaders(folder), name => name.Contains("Users", StringComparison.OrdinalIgnoreCase));
                Assert.False(new DirectoryInfo(folder).GetAccessControl().AreAccessRulesProtected);   // not changed behind its owner's back
            }
            Assert.Empty(PrivateFolder.OtherReaders(Path.Combine(folder, "not-there")));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void A_save_replaces_the_entry_whole_and_leaves_no_half_written_file()
    {
        var folder = TempFolder();
        try
        {
            var journal = new FileSwapJournal(folder);
            journal.Save(Entry("one", "first"));
            journal.Save(Entry("one", "second"));
            journal.Save(Entry("two", "other"));

            Assert.Equal("second", new FileSwapJournal(folder).Load("one")!.Record.LastNote);
            Assert.Equal(["one", "two"], journal.ListIds());
            Assert.Equal(["one.swap.json", "two.swap.json"], Directory.GetFiles(folder).Select(Path.GetFileName).Order());
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void Putting_a_file_in_place_replaces_what_was_there_and_says_so_when_it_cannot()
    {
        var folder = TempFolder();
        Directory.CreateDirectory(folder);
        try
        {
            var (fresh, target) = (Path.Combine(folder, "a.new"), Path.Combine(folder, "a"));
            File.WriteAllText(target, "old");
            File.WriteAllText(fresh, "new");

            DurableFile.Replace(fresh, target);

            Assert.Equal("new", File.ReadAllText(target));
            Assert.False(File.Exists(fresh));

            // Where there was nothing before, it is simply put there.
            File.WriteAllText(fresh, "first");
            DurableFile.Replace(fresh, Path.Combine(folder, "b"));
            Assert.Equal("first", File.ReadAllText(Path.Combine(folder, "b")));

            // A file that is not there cannot be put in place: an error, never silence.
            Assert.ThrowsAny<IOException>(() => DurableFile.Replace(Path.Combine(folder, "missing.new"), target));
            Assert.Equal("new", File.ReadAllText(target));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // ---------------------------------------------------------------- a node reached unprotected

    private static ChainConfig Chain(string name, string url, bool allow = false) => new(name, url, "cookie", null, null, "swap", 30, 20, 10_000, 240, null, allow);
    private static CliConfig Config(params ChainConfig[] chains) => new("journal", chains, null);

    [Theory]
    [InlineData("http://127.0.0.1:55413")]
    [InlineData("http://localhost:55413")]
    [InlineData("http://[::1]:55413")]
    [InlineData("https://node.example.org:8443")]
    public void A_node_on_this_machine_or_behind_https_is_accepted(string url) =>
        CliConfigLoader.Check(Config(Chain("BLZ", url), Chain("LTC", "http://127.0.0.1:1")));

    [Theory]
    [InlineData("http://192.168.1.50:55413", "192.168.1.50")]
    [InlineData("http://node.example.org:55413", "node.example.org")]
    public void Plain_http_to_another_machine_is_refused_unless_it_is_asked_for_by_name(string url, string host)
    {
        var error = Assert.Throws<CliException>(() => CliConfigLoader.Check(Config(Chain("BLZ", "http://127.0.0.1:1"), Chain("LTC", url))));
        Assert.Contains("LTC", error.Message);
        Assert.Contains(host, error.Message);
        Assert.Contains("allowPlainRemoteRpc", error.Message);

        CliConfigLoader.Check(Config(Chain("BLZ", "http://127.0.0.1:1"), Chain("LTC", url, allow: true)));
    }
}
