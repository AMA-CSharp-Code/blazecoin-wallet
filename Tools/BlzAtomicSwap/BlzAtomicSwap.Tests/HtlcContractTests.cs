using NBitcoin;
using NBitcoin.DataEncoders;

namespace Blazecoin.AtomicSwap.Tests;

/// <summary>The contract builder: the script's exact bytes, strict parsing, and that the two spends obey the script.</summary>
public class HtlcContractTests
{
    private static readonly byte[] Secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly Key ClaimKey = new(Enumerable.Repeat((byte)0x11, 32).ToArray());
    private static readonly Key RefundKey = new(Enumerable.Repeat((byte)0x22, 32).ToArray());
    private const uint Lock = 4_750_123;

    private static Script Contract(uint lockHeight = Lock) =>
        HtlcContract.Build(new HtlcTerms(HtlcContract.HashSecret(Secret), ClaimKey.PubKey.Hash, RefundKey.PubKey.Hash, lockHeight));

    [Fact]
    public void The_script_is_the_Decred_contract_byte_for_byte()
    {
        var h = Encoders.Hex.EncodeData(HtlcContract.HashSecret(Secret));
        var claimer = Encoders.Hex.EncodeData(ClaimKey.PubKey.Hash.ToBytes());
        var refunder = Encoders.Hex.EncodeData(RefundKey.PubKey.Hash.ToBytes());
        // IF SIZE 32 EQUALVERIFY SHA256 <H> EQUALVERIFY DUP HASH160 <claimer>
        // ELSE <4750123 = 0x487b2b, little-endian> CLTV DROP DUP HASH160 <refunder> ENDIF EQUALVERIFY CHECKSIG
        var expected = "63" + "82" + "0120" + "88" + "a8" + "20" + h + "88" + "76" + "a9" + "14" + claimer
                     + "67" + "03" + "2b7b48" + "b1" + "75" + "76" + "a9" + "14" + refunder + "68" + "88" + "ac";

        Assert.Equal(expected, Encoders.Hex.EncodeData(Contract().ToBytes()));
    }

    [Fact]
    public void Parsing_gives_back_the_terms()
    {
        var terms = HtlcContract.TryParse(Contract())!;

        Assert.Equal(HtlcContract.HashSecret(Secret), terms.SecretHash);
        Assert.Equal(ClaimKey.PubKey.Hash, terms.Claimer);
        Assert.Equal(RefundKey.PubKey.Hash, terms.Refunder);
        Assert.Equal(Lock, terms.LockHeight);
    }

    [Fact]
    public void A_script_that_is_not_exactly_the_contract_is_not_parsed()
    {
        var bytes = Contract().ToBytes();

        Assert.Null(HtlcContract.TryParse(new Script([.. bytes, (byte)OpcodeType.OP_NOP])));           // something extra
        Assert.Null(HtlcContract.TryParse(new Script(bytes[..^1])));                                    // something missing
        Assert.Null(HtlcContract.TryParse(RefundKey.PubKey.Hash.ScriptPubKey));                         // another script
        var swapped = (byte[])bytes.Clone();
        swapped[1] = (byte)OpcodeType.OP_NOP;                                                           // OP_SIZE replaced
        Assert.Null(HtlcContract.TryParse(new Script(swapped)));
        Assert.Null(HtlcContract.TryParse(new Script([0x4c])));                                         // a broken push
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(500_000_000u)]   // a clock time, not a height
    public void A_lock_that_is_not_a_block_height_is_refused(uint lockHeight) =>
        Assert.Throws<ArgumentException>(() => Contract(lockHeight));

    [Fact]
    public void A_claim_with_the_secret_and_the_claim_key_satisfies_the_script()
    {
        var (funding, coin) = Funded();
        var claim = SignedClaim(funding, coin, Secret, ClaimKey);

        Assert.True(Verify(claim, coin, out var error), error.ToString());
        Assert.Equal(0u, claim.LockTime.Value);
    }

    [Fact]
    public void A_claim_with_a_wrong_secret_or_a_wrong_key_fails()
    {
        var (funding, coin) = Funded();
        var wrongSecret = (byte[])Secret.Clone();
        wrongSecret[0] ^= 1;

        Assert.False(Verify(SignedClaim(funding, coin, wrongSecret, ClaimKey), coin, out _));
        Assert.False(Verify(SignedClaim(funding, coin, Secret, RefundKey), coin, out _));
    }

    [Fact]
    public void A_refund_satisfies_the_script_only_with_the_lock_height_on_it()
    {
        var (funding, coin) = Funded();
        var refund = SignedRefund(funding, coin, Lock);
        var early = SignedRefund(funding, coin, Lock - 1);   // claims to be valid a block sooner

        Assert.True(Verify(refund, coin, out var error), error.ToString());
        Assert.Equal(Lock, refund.LockTime.Value);
        Assert.NotEqual(0xFFFFFFFFu, refund.Inputs[0].Sequence.Value);
        Assert.False(Verify(early, coin, out _));
    }

    [Fact]
    public void The_secret_is_read_from_a_claim_and_not_from_a_refund()
    {
        var (funding, coin) = Funded();

        Assert.Equal(Secret, HtlcContract.ExtractSecret(SignedClaim(funding, coin, Secret, ClaimKey), funding, Contract()));
        Assert.Null(HtlcContract.ExtractSecret(SignedRefund(funding, coin, Lock), funding, Contract()));
        // A claim of some other output says nothing about this contract.
        Assert.Null(HtlcContract.ExtractSecret(SignedClaim(funding, coin, Secret, ClaimKey), new OutPoint(funding.Hash, funding.N + 1), Contract()));
    }

    [Fact]
    public void The_fee_must_leave_something_to_pay_out() =>
        Assert.Throws<ArgumentException>(() => HtlcContract.BuildClaim(new OutPoint(uint256.One, 0), 1_000, RefundKey.PubKey.Hash.ScriptPubKey, 1_000));

    // ---- helpers ----

    private static (OutPoint Funding, TxOut Coin) Funded() =>
        (new OutPoint(uint256.One, 1), new TxOut(Money.Satoshis(100_000), HtlcContract.FundingScript(Contract())));

    private static Transaction SignedClaim(OutPoint funding, TxOut coin, byte[] secret, Key key)
    {
        var tx = HtlcContract.BuildClaim(funding, coin.Value.Satoshi, key.PubKey.Hash.ScriptPubKey, 1_000);
        HtlcContract.AttachClaim(tx, Contract(), key.Sign(HtlcContract.SignatureHash(tx, Contract())).ToDER(), key.PubKey, secret);
        return tx;
    }

    private static Transaction SignedRefund(OutPoint funding, TxOut coin, uint lockHeight)
    {
        var tx = HtlcContract.BuildRefund(funding, coin.Value.Satoshi, RefundKey.PubKey.Hash.ScriptPubKey, 1_000, lockHeight);
        HtlcContract.AttachRefund(tx, Contract(), RefundKey.Sign(HtlcContract.SignatureHash(tx, Contract())).ToDER(), RefundKey.PubKey);
        return tx;
    }

    private static bool Verify(Transaction tx, TxOut coin, out ScriptError error) =>
        tx.Inputs.AsIndexedInputs().First().VerifyScript(coin,
            ScriptVerify.P2SH | ScriptVerify.DerSig | ScriptVerify.StrictEnc | ScriptVerify.LowS | ScriptVerify.NullFail
            | ScriptVerify.CheckLockTimeVerify | ScriptVerify.MinimalData | ScriptVerify.SigPushOnly, out error);
}
