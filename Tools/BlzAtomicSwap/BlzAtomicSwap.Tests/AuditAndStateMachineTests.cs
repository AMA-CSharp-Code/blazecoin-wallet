using NBitcoin;
using NBitcoin.DataEncoders;

namespace Blazecoin.AtomicSwap.Tests;

/// <summary>
/// The two pure parts, tested as tables with no chain and no disk: the checks on the other
/// side's contract, and the next step for each place a swap can be found in.
/// </summary>
public class AuditAndStateMachineTests
{
    private static readonly ChainProfile Ours = new("BLZ", 30, 2, 1_000, 6);
    private static readonly ChainProfile Theirs = new("LTC", 150, 2, 2_000, 3);
    private static readonly SwapPolicy Policy = new(3600, 1800, 900);

    private static readonly byte[] Secret = Enumerable.Repeat((byte)7, 32).ToArray();
    private static readonly Key OurClaim = new(), OurRefund = new(), TheirClaim = new(), TheirRefund = new();
    private const long OurAmount = 50_000_000, TheirAmount = 2_000_000;
    private const string OurTx = "aa00000000000000000000000000000000000000000000000000000000000001";
    private const string TheirTx = "bb00000000000000000000000000000000000000000000000000000000000002";
    /// <summary>The present, as both chains' clocks show it; locks are clock times after it.</summary>
    private const long Now = 1_800_000_000;
    private const long OurLock = Now + 3600, TheirLock = Now + 4500;

    private static string H(byte[] b) => Encoders.Hex.EncodeData(b);

    private static Script OurContract => HtlcContract.Build(new(HtlcContract.HashSecret(Secret), TheirClaim.PubKey.Hash, OurRefund.PubKey.Hash, (uint)OurLock));
    private static Script TheirContract(uint lockTime = (uint)TheirLock, byte[]? hash = null, Key? claimer = null) =>
        HtlcContract.Build(new(hash ?? HtlcContract.HashSecret(Secret), (claimer ?? OurClaim).PubKey.Hash, TheirRefund.PubKey.Hash, lockTime));

    private static SwapRecord Record(SwapRole role, SwapStep step, Script? theirContract = null, bool theirsDelivered = true) => new()
    {
        Id = "t",
        Role = role,
        SecretHashHex = H(HtlcContract.HashSecret(Secret)),
        OurClaimKeyHashHex = H(OurClaim.PubKey.Hash.ToBytes()),
        OurRefundKeyHashHex = H(OurRefund.PubKey.Hash.ToBytes()),
        TheirClaimKeyHashHex = H(TheirClaim.PubKey.Hash.ToBytes()),
        Step = step,
        Ours = new SwapLeg
        {
            Chain = "BLZ", AmountSat = OurAmount, PayoutScriptHex = "51",
            ContractHex = step == SwapStep.Negotiating ? null : H(OurContract.ToBytes()),
            FundingTxId = step == SwapStep.Negotiating ? null : OurTx,
            SpendTxId = "our-refund",
        },
        Theirs = new SwapLeg
        {
            Chain = "LTC", AmountSat = TheirAmount, PayoutScriptHex = "51",
            ContractHex = theirsDelivered ? H((theirContract ?? TheirContract()).ToBytes()) : null,
            FundingTxId = theirsDelivered ? TheirTx : null,
            SpendTxId = "our-claim",
        },
    };

    /// <param name="clock">The chain's median time past when it was read.</param>
    private static LegView Unspent(long clock, int confirmations, long value, Script contract) =>
        new(1000, OutputStatus.Unspent, confirmations, value, H(HtlcContract.FundingScript(contract).ToBytes()), MedianTime: clock);

    private static LegView OursUnspent(long clock = Now) => Unspent(clock, 5, OurAmount, OurContract);
    private static LegView TheirsGood(long clock = Now, int confirmations = 2) => Unspent(clock, confirmations, TheirAmount, TheirContract());
    private static LegView SpentBy(string txId, int confirmations, string rawHex = "00") => new(1000, OutputStatus.Spent, Spend: new(txId, rawHex, confirmations), MedianTime: Now);
    private static LegView NotSeen => new(1000, OutputStatus.NotSeen, MedianTime: Now);

    private static SwapDecision Decide(SwapRecord record, LegView ours, LegView theirs) =>
        SwapStateMachine.Decide(record, new SwapView(ours, theirs), Ours, Theirs, Policy);

    // ---- the audit ----

    private static AuditResult Audit(SwapRole role, LegView theirs, Script? contract = null) =>
        ContractAudit.Check(Record(role, SwapStep.Funded, contract), new SwapView(OursUnspent(), theirs), Theirs, Policy);

    [Fact]
    public void A_contract_that_matches_the_agreement_and_is_deep_enough_passes() =>
        Assert.Equal(AuditVerdict.Ok, Audit(SwapRole.Initiator, TheirsGood()).Verdict);

    [Fact]
    public void A_contract_not_yet_deep_enough_or_not_yet_seen_is_waited_for()
    {
        Assert.Equal(AuditVerdict.NotReady, Audit(SwapRole.Initiator, TheirsGood(confirmations: 1)).Verdict);
        Assert.Equal(AuditVerdict.NotReady, Audit(SwapRole.Initiator, NotSeen).Verdict);
    }

    [Fact]
    public void A_contract_for_another_secret_another_key_or_less_money_is_refused()
    {
        var otherHash = TheirContract(hash: HtlcContract.HashSecret(Enumerable.Repeat((byte)8, 32).ToArray()));
        var otherKey = TheirContract(claimer: TheirRefund);

        Assert.Equal(AuditVerdict.Refused, Audit(SwapRole.Initiator, Unspent(Now, 5, TheirAmount, otherHash), otherHash).Verdict);
        Assert.Equal(AuditVerdict.Refused, Audit(SwapRole.Initiator, Unspent(Now, 5, TheirAmount, otherKey), otherKey).Verdict);
        Assert.Equal(AuditVerdict.Refused, Audit(SwapRole.Initiator, Unspent(Now, 5, TheirAmount - 1, TheirContract())).Verdict);
    }

    [Fact]
    public void An_output_that_pays_some_other_script_is_refused_whatever_the_notice_said()
    {
        var elsewhere = new LegView(1000, OutputStatus.Unspent, 5, TheirAmount, H(TheirRefund.PubKey.Hash.ScriptPubKey.ToBytes()));

        Assert.Equal(AuditVerdict.Refused, Audit(SwapRole.Initiator, elsewhere).Verdict);
    }

    [Fact]
    public void A_script_that_is_not_the_contract_or_an_output_already_spent_is_refused()
    {
        Assert.Equal(AuditVerdict.Refused, Audit(SwapRole.Initiator, TheirsGood(), TheirRefund.PubKey.Hash.ScriptPubKey).Verdict);
        Assert.Equal(AuditVerdict.Refused, Audit(SwapRole.Initiator, SpentBy("x", 1)).Verdict);
    }

    [Fact]
    public void The_initiator_does_not_reveal_the_secret_too_close_to_the_other_sides_refund()
    {
        // 3 blocks of 150 s are needed on their chain: 450 s on its clock before the lock.
        Assert.Equal(AuditVerdict.Ok, Audit(SwapRole.Initiator, TheirsGood(clock: TheirLock - 450)).Verdict);
        Assert.Equal(AuditVerdict.Refused, Audit(SwapRole.Initiator, TheirsGood(clock: TheirLock - 449)).Verdict);
        Assert.Equal(AuditVerdict.Refused, Audit(SwapRole.Initiator, TheirsGood(clock: TheirLock + 1)).Verdict);
    }

    [Fact]
    public void The_participant_funds_only_if_the_initiators_lock_outlasts_its_own_by_the_margin()
    {
        // Our lock would open 1800 s from now; theirs must open at least 900 s after that.
        var enough = TheirContract(lockTime: (uint)(Now + 2700));
        var short1 = TheirContract(lockTime: (uint)(Now + 2699));

        Assert.Equal(AuditVerdict.Ok, Audit(SwapRole.Participant, Unspent(Now, 5, TheirAmount, enough), enough).Verdict);
        Assert.Equal(AuditVerdict.Refused, Audit(SwapRole.Participant, Unspent(Now, 5, TheirAmount, short1), short1).Verdict);
    }

    // ---- the state machine ----

    [Fact]
    public void Before_anything_is_at_risk_each_side_waits_for_the_other()
    {
        var initiator = Record(SwapRole.Initiator, SwapStep.Negotiating, theirsDelivered: false) with { TheirClaimKeyHashHex = null };
        var participant = Record(SwapRole.Participant, SwapStep.Negotiating, theirsDelivered: false);
        var nothing = new LegView(1000, OutputStatus.Unknown, MedianTime: Now);

        Assert.IsType<SwapDecision.Wait>(Decide(initiator, nothing, nothing));
        Assert.IsType<SwapDecision.PrepareFunding>(Decide(initiator with { TheirClaimKeyHashHex = "00" }, nothing, nothing));
        Assert.IsType<SwapDecision.Wait>(Decide(participant, nothing, nothing));
    }

    [Fact]
    public void The_participant_funds_against_a_good_contract_and_walks_away_from_a_bad_one()
    {
        var good = TheirContract(lockTime: (uint)(Now + 15_000));
        var nothing = new LegView(1000, OutputStatus.Unknown, MedianTime: Now);

        Assert.IsType<SwapDecision.PrepareFunding>(Decide(Record(SwapRole.Participant, SwapStep.Negotiating, good), nothing, Unspent(Now, 5, TheirAmount, good)));
        var walked = Assert.IsType<SwapDecision.Complete>(Decide(Record(SwapRole.Participant, SwapStep.Negotiating, good), nothing, Unspent(Now, 5, 1, good)));
        Assert.Equal(SwapOutcome.Abandoned, walked.Outcome);
    }

    [Theory]
    [InlineData(OutputStatus.NotSeen, typeof(SwapDecision.Broadcast))]    // not out, or dropped: send what the journal holds
    [InlineData(OutputStatus.Unspent, typeof(SwapDecision.MarkFunded))]   // it got out, whatever the broadcast said
    [InlineData(OutputStatus.Spent, typeof(SwapDecision.MarkFunded))]
    public void With_the_funding_written_down_the_chain_says_whether_it_was_sent(OutputStatus status, Type expected)
    {
        var ours = status == OutputStatus.Spent ? SpentBy("x", 1) : new LegView(1000, status);

        Assert.IsType(expected, Decide(Record(SwapRole.Initiator, SwapStep.FundingPrepared), ours, new LegView(1000, OutputStatus.Unknown)));
    }

    [Fact]
    public void A_funded_initiator_claims_only_when_the_audit_passes_and_refunds_when_its_lock_is_reached()
    {
        var record = Record(SwapRole.Initiator, SwapStep.Funded);

        Assert.IsType<SwapDecision.PrepareClaim>(Decide(record, OursUnspent(), TheirsGood()));
        Assert.IsType<SwapDecision.Wait>(Decide(record, OursUnspent(), TheirsGood(confirmations: 0)));
        Assert.IsType<SwapDecision.Wait>(Decide(record, OursUnspent(), Unspent(Now, 5, 1, TheirContract())));   // refused: wait for the refund
        Assert.IsType<SwapDecision.Wait>(Decide(record, OursUnspent(OurLock), NotSeen));
        Assert.IsType<SwapDecision.PrepareRefund>(Decide(record, OursUnspent(OurLock + 1), NotSeen));
        // Past the lock time the refund wins even over a contract that would pass: the claim window is over.
        Assert.IsType<SwapDecision.PrepareRefund>(Decide(record, OursUnspent(OurLock + 1), TheirsGood()));
    }

    [Fact]
    public void A_funded_participant_waits_claims_when_the_secret_shows_and_refunds_at_its_lock()
    {
        var record = Record(SwapRole.Participant, SwapStep.Funded);
        var claimOfOurs = HtlcContract.BuildClaim(new OutPoint(uint256.Parse(OurTx), 0), OurAmount, TheirClaim.PubKey.Hash.ScriptPubKey, 1_000);
        HtlcContract.AttachClaim(claimOfOurs, OurContract, TheirClaim.Sign(HtlcContract.SignatureHash(claimOfOurs, OurContract)).ToDER(), TheirClaim.PubKey, Secret);

        Assert.IsType<SwapDecision.Wait>(Decide(record, OursUnspent(), TheirsGood()));
        Assert.IsType<SwapDecision.PrepareRefund>(Decide(record, OursUnspent(OurLock + 1), TheirsGood()));
        var claim = Assert.IsType<SwapDecision.PrepareClaim>(Decide(record, SpentBy("their-claim", 0, claimOfOurs.ToHex()), TheirsGood()));
        Assert.Equal(H(Secret), claim.SecretHex);
        // Spent, and no secret to be read: nothing the tool can do by itself.
        Assert.IsType<SwapDecision.Park>(Decide(record, SpentBy("mystery", 1), TheirsGood()));
        // Reorganised away: the journal still has the funding transaction.
        Assert.IsType<SwapDecision.Broadcast>(Decide(record, NotSeen, TheirsGood()));
    }

    [Fact]
    public void With_the_claim_written_down_it_is_sent_until_the_chain_shows_it_deep_enough()
    {
        var record = Record(SwapRole.Initiator, SwapStep.ClaimPrepared);

        Assert.Equal(new SwapDecision.Broadcast(SwapTx.Claim), Decide(record, OursUnspent(), TheirsGood()));
        Assert.IsType<SwapDecision.Wait>(Decide(record, OursUnspent(), SpentBy("our-claim", 1)));
        Assert.Equal(SwapOutcome.Claimed, Assert.IsType<SwapDecision.Complete>(Decide(record, OursUnspent(), SpentBy("our-claim", 2))).Outcome);
        // Even past our own lock we do not refund once our claim is out: taking both would be theft.
        Assert.IsType<SwapDecision.Wait>(Decide(record, OursUnspent(OurLock + 50), SpentBy("our-claim", 0)));
    }

    [Fact]
    public void If_their_contract_went_elsewhere_after_our_claim_was_written_we_fall_back_to_our_refund()
    {
        var record = Record(SwapRole.Initiator, SwapStep.ClaimPrepared);

        Assert.IsType<SwapDecision.Wait>(Decide(record, OursUnspent(), SpentBy("their-refund", 3)));
        Assert.IsType<SwapDecision.PrepareRefund>(Decide(record, OursUnspent(OurLock + 1), SpentBy("their-refund", 3)));
        Assert.IsType<SwapDecision.Park>(Decide(record, SpentBy("gone", 3), SpentBy("their-refund", 3)));
    }

    [Fact]
    public void With_the_refund_written_down_it_is_sent_until_the_chain_shows_it_deep_enough()
    {
        var record = Record(SwapRole.Participant, SwapStep.RefundPrepared);

        Assert.Equal(new SwapDecision.Broadcast(SwapTx.Refund), Decide(record, OursUnspent(OurLock + 1), TheirsGood()));
        Assert.IsType<SwapDecision.Wait>(Decide(record, SpentBy("our-refund", 1), TheirsGood()));
        Assert.Equal(SwapOutcome.Refunded, Assert.IsType<SwapDecision.Complete>(Decide(record, SpentBy("our-refund", 2), TheirsGood())).Outcome);
    }

    [Fact]
    public void A_parked_swap_is_left_alone_whatever_the_chain_shows()
    {
        var record = Record(SwapRole.Participant, SwapStep.RefundPrepared) with { ParkedReason = "look at me" };

        Assert.IsType<SwapDecision.Wait>(Decide(record, OursUnspent(OurLock + 1), TheirsGood()));
    }

    // ---- the policy ----

    [Fact]
    public void A_policy_under_which_no_participant_would_ever_fund_is_refused_at_start_up()
    {
        new SwapPolicy(3600, 1800, 1800).Validate();   // exactly enough
        Assert.Throws<ArgumentException>(() => new SwapPolicy(3600, 1800, 1801).Validate());
        Assert.Throws<ArgumentException>(() => new SwapPolicy(3600, 0, 900).Validate());
        Assert.Throws<ArgumentException>(() => new SwapPolicy(MaxRejections: 0).Validate());
    }

    // ---- a claim that has become too late, a copy of our spend under another id, a secret the node decoded ----

    private static string PaysOurScript()
    {
        var tx = Network.Main.CreateTransaction();
        tx.Inputs.Add(new TxIn(new OutPoint(uint256.Parse(TheirTx), 0)));
        tx.Outputs.Add(new TxOut(Money.Satoshis(1_000), new Script(OpcodeType.OP_TRUE)));   // "51": the payout script of the records here
        return tx.ToHex();
    }

    [Fact]
    public void A_signed_claim_that_never_left_is_not_sent_once_their_refund_is_too_near()
    {
        var record = Record(SwapRole.Initiator, SwapStep.ClaimPrepared);
        var tooLate = TheirsGood(clock: TheirLock - Theirs.ClaimSafetySeconds + 1);

        // Time enough: sent. One block short: kept, and the secret with it.
        Assert.Equal(new SwapDecision.Broadcast(SwapTx.Claim), Decide(record, OursUnspent(), TheirsGood(clock: TheirLock - Theirs.ClaimSafetySeconds)));
        var wait = Assert.IsType<SwapDecision.Wait>(Decide(record, OursUnspent(), tooLate));
        Assert.Contains("not sending the claim", wait.Reason);
        Assert.Contains(ContractAudit.When(OurLock), wait.Reason);
        // Past their lock altogether it is the same answer.
        Assert.IsType<SwapDecision.Wait>(Decide(record, OursUnspent(), TheirsGood(clock: TheirLock + 40)));
        // And once our own lock is reached, the way out is our refund.
        Assert.IsType<SwapDecision.PrepareRefund>(Decide(record, OursUnspent(OurLock + 1), tooLate));
    }

    [Fact]
    public void A_claim_that_may_have_left_already_is_sent_again_however_late()
    {
        var tooLate = TheirsGood(clock: TheirLock + 5);

        // The secret may be out: holding the claim back would only leave the other side to use it alone.
        Assert.Equal(new SwapDecision.Broadcast(SwapTx.Claim),
            Decide(Record(SwapRole.Initiator, SwapStep.ClaimPrepared) with { SecretMayBePublic = true }, OursUnspent(), tooLate));
        // The participant's secret came off the chain: it is public by its nature.
        Assert.Equal(new SwapDecision.Broadcast(SwapTx.Claim), Decide(Record(SwapRole.Participant, SwapStep.ClaimPrepared), OursUnspent(), tooLate));
    }

    [Theory]
    [InlineData(false)]   // read from the raw transaction
    [InlineData(true)]    // read from what the node decoded
    public void A_copy_of_our_claim_or_refund_under_another_id_is_still_ours(bool decodedByNode)
    {
        LegView Copy(int confirmations) => new(1000, OutputStatus.Spent,
            Spend: decodedByNode ? new("another-id", "not-a-transaction", confirmations, null, ["a914bb87", "51"]) : new("another-id", PaysOurScript(), confirmations));

        var claiming = Record(SwapRole.Initiator, SwapStep.ClaimPrepared);
        Assert.IsType<SwapDecision.Wait>(Decide(claiming, OursUnspent(), Copy(1)));
        Assert.Equal(SwapOutcome.Claimed, Assert.IsType<SwapDecision.Complete>(Decide(claiming, OursUnspent(), Copy(2))).Outcome);
        // It never becomes "their contract went elsewhere", so past our lock no refund is made on top of the claim.
        Assert.IsType<SwapDecision.Complete>(Decide(claiming, OursUnspent(OurLock + 50), Copy(2)));

        var refunding = Record(SwapRole.Initiator, SwapStep.RefundPrepared);
        Assert.Equal(SwapOutcome.Refunded, Assert.IsType<SwapDecision.Complete>(Decide(refunding, Copy(2), TheirsGood())).Outcome);
    }

    [Fact]
    public void A_spend_that_pays_somewhere_else_is_not_ours()
    {
        var elsewhere = new LegView(1000, OutputStatus.Spent, Spend: new("another-id", "not-a-transaction", 3, null, ["a914bb87"]));

        Assert.IsType<SwapDecision.PrepareRefund>(Decide(Record(SwapRole.Initiator, SwapStep.ClaimPrepared), OursUnspent(OurLock + 1), elsewhere));
        Assert.IsType<SwapDecision.Park>(Decide(Record(SwapRole.Initiator, SwapStep.RefundPrepared), elsewhere, TheirsGood()));
    }

    [Fact]
    public void The_spend_we_signed_a_higher_fee_over_is_replaced_while_it_waits_and_is_ours_once_it_confirms()
    {
        var claiming = Record(SwapRole.Initiator, SwapStep.ClaimPrepared);
        claiming = claiming with { Theirs = claiming.Theirs with { ReplacedSpendTxId = "old-claim" } };
        LegView Old(int confirmations) => new(1000, OutputStatus.Spent, Spend: new("old-claim", PaysOurScript(), confirmations));

        Assert.Equal(new SwapDecision.Broadcast(SwapTx.Claim), Decide(claiming, OursUnspent(), Old(0)));
        Assert.IsType<SwapDecision.Wait>(Decide(claiming, OursUnspent(), Old(1)));
        Assert.Equal(SwapOutcome.Claimed, Assert.IsType<SwapDecision.Complete>(Decide(claiming, OursUnspent(), Old(2))).Outcome);

        var refunding = Record(SwapRole.Initiator, SwapStep.RefundPrepared);
        refunding = refunding with { Ours = refunding.Ours with { ReplacedSpendTxId = "old-refund" } };
        Assert.Equal(new SwapDecision.Broadcast(SwapTx.Refund),
            Decide(refunding, new LegView(1000, OutputStatus.Spent, Spend: new("old-refund", PaysOurScript(), 0)), TheirsGood()));
    }

    [Fact]
    public void The_secret_is_read_from_the_script_the_node_decoded_when_the_transaction_itself_cannot_be_read_here()
    {
        // Their claim of our contract, in a transaction of a form this tool does not parse.
        var scriptSig = new Script(Op.GetPushOp(new byte[71]), Op.GetPushOp(TheirClaim.PubKey.ToBytes()), Op.GetPushOp(Secret), OpcodeType.OP_1, Op.GetPushOp(OurContract.ToBytes()));
        LegView Claimed(string? script) => new(1000, OutputStatus.Spent, Spend: new("their-claim", "not-a-transaction", 1, script));

        var decision = Decide(Record(SwapRole.Participant, SwapStep.Funded), Claimed(H(scriptSig.ToBytes())), TheirsGood());
        Assert.Equal(H(Secret), Assert.IsType<SwapDecision.PrepareClaim>(decision).SecretHex);

        // With neither road open the swap is parked, as before: nothing is guessed.
        Assert.IsType<SwapDecision.Park>(Decide(Record(SwapRole.Participant, SwapStep.Funded), Claimed(null), TheirsGood()));
        Assert.IsType<SwapDecision.Park>(Decide(Record(SwapRole.Participant, SwapStep.Funded), Claimed("zz"), TheirsGood()));
        // A script that shows a different secret is no secret.
        var wrong = new Script(Op.GetPushOp(new byte[71]), Op.GetPushOp(TheirClaim.PubKey.ToBytes()), Op.GetPushOp(new byte[32]), OpcodeType.OP_1, Op.GetPushOp(OurContract.ToBytes()));
        Assert.IsType<SwapDecision.Park>(Decide(Record(SwapRole.Participant, SwapStep.Funded), Claimed(H(wrong.ToBytes())), TheirsGood()));
    }
}
