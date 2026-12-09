namespace Blazecoin.AtomicSwap.Tests;

public class SwapMessagesTests
{
    [Fact]
    public void Each_message_survives_being_written_as_a_line_and_read_back()
    {
        var proposal = new SwapProposal("id1", "BLZ", 5, "LTC", 2, "aa", "bb");
        var acceptance = new SwapAcceptance("id1", "cc");
        var notice = new ContractNotice("id1", "63", "dd", 1);

        Assert.Equal(proposal, SwapMessages.Decode(SwapMessages.Encode(proposal)));
        Assert.Equal(acceptance, SwapMessages.Decode(SwapMessages.Encode(acceptance)));
        Assert.Equal(notice, SwapMessages.Decode(SwapMessages.Encode(notice)));
        Assert.DoesNotContain('\n', SwapMessages.Encode(proposal));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"type\":\"secret\"}")]
    public void Anything_else_is_refused(string line) => Assert.Throws<FormatException>(() => SwapMessages.Decode(line));

    [Fact]
    public void A_message_as_one_word_reads_back_the_same_and_has_nothing_a_shell_would_break()
    {
        var notice = new ContractNotice("id1", "63a8", "dd", 1);

        var token = SwapMessages.EncodeToken(notice);

        Assert.Equal(notice, SwapMessages.Decode(token));
        Assert.Equal(notice, SwapMessages.Decode("  " + token + "\r\n"));   // pasted with stray space
        Assert.Matches("^blzswap1:[A-Za-z0-9_-]+$", token);
    }

    [Theory]
    [InlineData("blzswap1:")]
    [InlineData("blzswap1:not base64 at all")]
    [InlineData("blzswap1:aGVsbG8")]                                   // decodes, but to "hello"
    [InlineData("{\"type\":\"proposal\"}")]                           // every field missing
    [InlineData("{\"type\":\"acceptance\",\"swapId\":\"x\"}")]         // one field missing
    [InlineData("{\"type\":\"contract\",\"swapId\":5}")]              // a field of the wrong kind
    [InlineData("[1,2]")]
    public void A_damaged_or_incomplete_message_is_refused_with_a_format_error(string text) =>
        Assert.Throws<FormatException>(() => SwapMessages.Decode(text));
}

public class CoinsTests
{
    [Theory]
    [InlineData("1", 100_000_000)]
    [InlineData("0.05", 5_000_000)]
    [InlineData("100.00000001", 10_000_000_001)]
    [InlineData("0.00000001", 1)]
    public void An_amount_as_typed_becomes_exact_satoshis(string typed, long satoshis) => Assert.Equal(satoshis, Coins.Parse(typed));

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1e3")]
    [InlineData("1,000")]
    [InlineData("0.000000001")]
    [InlineData("")]
    [InlineData("ten")]
    public void What_would_be_rounded_or_misread_is_refused(string typed) => Assert.Throws<FormatException>(() => Coins.Parse(typed));
}
