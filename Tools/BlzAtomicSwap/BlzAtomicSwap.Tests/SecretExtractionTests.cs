using NBitcoin;
using NBitcoin.DataEncoders;

namespace Blazecoin.AtomicSwap.Tests;

/// <summary>
/// Audit 2026-12-17. The side that funded second learns the secret from the other side's claim, and must
/// learn it from ANY claim a chain accepts, not only from one shaped as this tool shapes its own. In P2SH a
/// claim with extra pushes in front is valid in a block (a clean stack is a relay rule there, not a block
/// rule), so the side that claims first, with a miner's help, could publish the secret in a shape the reader
/// did not recognise; the swap then parked instead of claiming, and the first side could take its refund too.
/// </summary>
public class SecretExtractionTests
{
    private const uint LockTime = 1_800_000_000;
    private static readonly byte[] Secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly Key ClaimKey = new(Enumerable.Repeat((byte)3, 32).ToArray());
    private static readonly Key RefundKey = new(Enumerable.Repeat((byte)4, 32).ToArray());
    private static readonly OutPoint Funding = new(uint256.Parse("00000000000000000000000000000000000000000000000000000000000000aa"), 1);
    private static readonly Script Contract = HtlcContract.Build(new HtlcTerms(HtlcContract.HashSecret(Secret), ClaimKey.PubKey.Hash, RefundKey.PubKey.Hash, LockTime));
    private static string Hex(byte[]? b) => b is null ? "(none)" : Encoders.Hex.EncodeData(b);

    private static readonly Op Sig = Op.GetPushOp(new byte[71]);
    private static readonly Op Pub = Op.GetPushOp(ClaimKey.PubKey.ToBytes());
    private static readonly Op Redeem = Op.GetPushOp(Contract.ToBytes());
    private static Op Push(byte[] data) => Op.GetPushOp(data);

    /// <summary>The same bytes pushed the long way (OP_PUSHDATA1), which a block accepts and relay does not.</summary>
    private static Script Raw(params byte[][] parts) => new(parts.SelectMany(p => p).ToArray());
    private static byte[] PushData1(byte[] data) => [0x4c, (byte)data.Length, .. data];

    [Fact]
    public void The_tool_s_own_claim_shows_its_secret_and_its_refund_shows_none()
    {
        Assert.Equal(Hex(Secret), Hex(HtlcContract.ExtractSecret(new Script(Sig, Pub, Push(Secret), OpcodeType.OP_1, Redeem), Contract)));
        Assert.Null(HtlcContract.ExtractSecret(new Script(Sig, Pub, OpcodeType.OP_0, Redeem), Contract));
    }

    [Fact]
    public void A_claim_with_pushes_in_front_still_shows_its_secret()
    {
        // One extra element under the claim's own: valid in a block, the stack simply is not clean.
        Assert.Equal(Hex(Secret), Hex(HtlcContract.ExtractSecret(new Script(Push([0x42]), Sig, Pub, Push(Secret), OpcodeType.OP_1, Redeem), Contract)));
        // Many, of several kinds.
        var padded = new Script(OpcodeType.OP_0, OpcodeType.OP_7, Push(new byte[80]), Push(new byte[32]), Sig, Pub, Push(Secret), OpcodeType.OP_1, Redeem);
        Assert.Equal(Hex(Secret), Hex(HtlcContract.ExtractSecret(padded, Contract)));
    }

    [Fact]
    public void Other_32_byte_pushes_are_not_taken_for_the_secret()
    {
        var decoy = Enumerable.Repeat((byte)9, 32).ToArray();
        // A decoy before the secret, in the place the secret has in the tool's own claim.
        Assert.Equal(Hex(Secret), Hex(HtlcContract.ExtractSecret(new Script(Sig, Pub, Push(decoy), Push(Secret), OpcodeType.OP_1, Redeem), Contract)));
        Assert.Equal(Hex(Secret), Hex(HtlcContract.ExtractSecret(new Script(Push(decoy), Push(decoy), Sig, Pub, Push(Secret), OpcodeType.OP_1, Redeem), Contract)));
        // Only decoys: nothing.
        Assert.Null(HtlcContract.ExtractSecret(new Script(Sig, Pub, Push(decoy), OpcodeType.OP_1, Redeem), Contract));
        // The right bytes cut short or with one changed: nothing.
        Assert.Null(HtlcContract.ExtractSecret(new Script(Sig, Pub, Push(Secret[..31]), OpcodeType.OP_1, Redeem), Contract));
        var changed = (byte[])Secret.Clone();
        changed[5] ^= 1;
        Assert.Null(HtlcContract.ExtractSecret(new Script(Sig, Pub, Push(changed), OpcodeType.OP_1, Redeem), Contract));
    }

    [Fact]
    public void A_secret_pushed_the_long_way_or_with_another_branch_selector_is_still_read()
    {
        var longWay = Raw(Sig.ToBytes(), Pub.ToBytes(), PushData1(Secret), [0x51], Redeem.ToBytes());
        Assert.Equal(Hex(Secret), Hex(HtlcContract.ExtractSecret(longWay, Contract)));
        // Any true value takes the claim branch in a P2SH script: here the two bytes 02 00, and the number 5.
        Assert.Equal(Hex(Secret), Hex(HtlcContract.ExtractSecret(new Script(Sig, Pub, Push(Secret), Push([0x02, 0x00]), Redeem), Contract)));
        Assert.Equal(Hex(Secret), Hex(HtlcContract.ExtractSecret(new Script(Sig, Pub, Push(Secret), OpcodeType.OP_5, Redeem), Contract)));
    }

    [Fact]
    public void A_script_that_cannot_be_read_gives_nothing_and_does_not_throw()
    {
        Assert.Null(HtlcContract.ExtractSecret(new Script([0x4c]), Contract));                          // a push with no length
        Assert.Null(HtlcContract.ExtractSecret(new Script([0x20, 0x01, 0x02]), Contract));              // a push longer than the script
        Assert.Null(HtlcContract.ExtractSecret(Script.Empty, Contract));
        Assert.Null(HtlcContract.ExtractSecret(new Script(Sig, Pub, Push(Secret), OpcodeType.OP_1, Redeem), new Script(OpcodeType.OP_TRUE)));   // not our contract
    }

    [Fact]
    public void It_is_read_from_the_input_that_spends_the_contract_and_from_no_other()
    {
        var claim = HtlcContract.BuildClaim(Funding, 5 * Coins.SatoshisPerCoin, new Script(OpcodeType.OP_TRUE), 10_000);
        claim.Inputs[0].ScriptSig = new Script(Push([0x42]), Sig, Pub, Push(Secret), OpcodeType.OP_1, Redeem);
        // Another input in front, carrying a decoy.
        claim.Inputs.Insert(0, new TxIn(new OutPoint(Funding.Hash, 7), new Script(Push(Enumerable.Repeat((byte)9, 32).ToArray()))));
        Assert.Equal(Hex(Secret), Hex(HtlcContract.ExtractSecret(claim, Funding, Contract)));
        Assert.Null(HtlcContract.ExtractSecret(claim, new OutPoint(Funding.Hash, 9), Contract));
    }
}
