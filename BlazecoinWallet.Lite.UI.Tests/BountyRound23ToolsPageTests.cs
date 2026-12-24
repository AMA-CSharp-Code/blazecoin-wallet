using BlazecoinWallet.Lite;
using BlazecoinWallet.Lite.UI.Pages;
using Bunit;

namespace BlazecoinWallet.Lite.UI.Tests;

/// <summary>
/// Bug-bounty report 2026-12-23: the Sign / Verify page kept a result after its inputs changed. A green
/// "Valid" stayed over an address, message or signature edited since (a whole second, forged proof could
/// sit under it), and after signing, an edited message or another address was shown and copied with the
/// OLD signature. Now a result goes the moment any input it was worked out from changes, as the user
/// types, and what is shown and copied after signing is exactly what was signed.
/// </summary>
public class BountyRound23ToolsPageTests : LiteUiTestBase
{
    private const string ValidBanner = "✅ Valid — the signature matches this address.";
    private const string InvalidBanner = "❌ Invalid — does not match.";
    private const string CopyLabel = "📋 Copy address · message · signature";

    private static readonly LiteHdWallet W = LiteHdWallet.Restore(TestMnemonic);

    /// <summary>A genuine proof made with the wallet's own key at <paramref name="slot"/>.</summary>
    private static (string Address, string Message, string Signature) Proof(int slot, string message) =>
        (W.GetReceiveAddress(slot), message, W.SignMessage(slot, message));

    private IRenderedComponent<Tools> Open()
    {
        Wire(new LoadedVault(), new FakeReader(), new FakeRelay());
        return Render();
    }

    private IRenderedComponent<Tools> Render()
    {
        var cut = RenderComponent<Tools>();
        cut.WaitForState(() => cut.FindAll("textarea").Count == 3);
        return cut;
    }

    // The page: one <select> (sign with), textarea[0] = message to sign, the only <input> = address to
    // verify, textarea[1] = message to verify, textarea[2] = signature to verify. Each is typed into as
    // a person types: an input event, with no change of focus after it.
    private static void TypeSignMessage(IRenderedComponent<Tools> cut, string v) => cut.FindAll("textarea")[0].Input(v);
    private static void TypeVerifyAddress(IRenderedComponent<Tools> cut, string v) => cut.Find("input").Input(v);
    private static void TypeVerifyMessage(IRenderedComponent<Tools> cut, string v) => cut.FindAll("textarea")[1].Input(v);
    private static void TypeVerifySignature(IRenderedComponent<Tools> cut, string v) => cut.FindAll("textarea")[2].Input(v);
    private static void Press(IRenderedComponent<Tools> cut, string label) => cut.FindAll("button").Single(b => b.TextContent.Contains(label)).Click();

    private static (string Address, string Message, string Signature) OnScreen(IRenderedComponent<Tools> cut) =>
        (cut.Find("input").GetAttribute("value") ?? "",
         cut.FindAll("textarea")[1].GetAttribute("value") ?? "",
         cut.FindAll("textarea")[2].GetAttribute("value") ?? "");

    private static string? Banner(IRenderedComponent<Tools> cut) =>
        cut.FindAll(".lite-success, .lite-error").Select(e => e.TextContent.Trim()).SingleOrDefault(t => t.Contains("Valid") || t.Contains("Invalid"));

    /// <summary>The sign result block as shown: the address and the signature, or null when there is none.</summary>
    private static (string Address, string Signature)? SignedBlock(IRenderedComponent<Tools> cut)
    {
        var lines = cut.FindAll(".lite-txid");
        if (lines.Count == 0) return null;
        Assert.Equal(2, lines.Count);
        return (lines[0].TextContent.Trim(), lines[1].TextContent.Trim());
    }

    private static bool OffersCopy(IRenderedComponent<Tools> cut) => cut.FindAll("button").Any(b => b.TextContent.Contains("Copy"));

    private static void Check(IRenderedComponent<Tools> cut, (string Address, string Message, string Signature) p)
    {
        TypeVerifyAddress(cut, p.Address);
        TypeVerifyMessage(cut, p.Message);
        TypeVerifySignature(cut, p.Signature);
        Assert.Null(Banner(cut));                              // nothing until Verify is pressed
        Press(cut, "Verify");
    }

    private string Copied() =>
        (string)JSInterop.Invocations["navigator.clipboard.writeText"].Last().Arguments[0]!;

    // ════════════════════════ verify: the verdict goes with the inputs it was about ════════════════════════

    [Theory]
    [InlineData("address")]
    [InlineData("message")]
    [InlineData("signature")]
    public void A_Valid_verdict_goes_the_moment_one_field_is_edited(string field)
    {
        var cut = Open();
        var genuine = Proof(0, "I control this address");
        Check(cut, genuine);
        Assert.Equal(ValidBanner, Banner(cut));

        var other = Proof(1, "Pay 1000 BLZ to the bearer");
        switch (field)
        {
            case "address": TypeVerifyAddress(cut, other.Address); break;
            case "message": TypeVerifyMessage(cut, other.Message); break;
            default: TypeVerifySignature(cut, other.Signature); break;
        }

        var now = OnScreen(cut);
        Assert.NotEqual(genuine, now);                                          // the edit took
        Assert.False(BlazecoinMessage.Verify(now.Address, now.Message, now.Signature));   // what is on screen is not valid
        Assert.Null(Banner(cut));                                               // was: the green banner, until the next Verify
        Assert.DoesNotContain("Valid", cut.Markup);

        Press(cut, "Verify");
        Assert.Equal(InvalidBanner, Banner(cut));
    }

    [Theory]
    [InlineData("address")]
    [InlineData("message")]
    [InlineData("signature")]
    public void One_keystroke_in_a_field_is_enough(string field)
    {
        var cut = Open();
        var genuine = Proof(0, "I control this address");
        Check(cut, genuine);
        Assert.Equal(ValidBanner, Banner(cut));

        switch (field)
        {
            case "address": TypeVerifyAddress(cut, genuine.Address + "x"); break;
            case "message": TypeVerifyMessage(cut, genuine.Message + "x"); break;
            default: TypeVerifySignature(cut, genuine.Signature[..^1]); break;
        }

        Assert.Null(Banner(cut));
    }

    [Fact]
    public void A_second_proof_typed_over_the_first_never_stands_under_the_first_ones_verdict()
    {
        var cut = Open();
        Check(cut, Proof(0, "I control this address"));
        Assert.Equal(ValidBanner, Banner(cut));

        var forged = (Address: W.GetReceiveAddress(3), Message: "I owe the bearer 1000 BLZ", Signature: Proof(1, "anything").Signature);
        TypeVerifyAddress(cut, forged.Address);
        Assert.Null(Banner(cut));                                               // gone with the first field…
        TypeVerifyMessage(cut, forged.Message);
        Assert.Null(Banner(cut));
        TypeVerifySignature(cut, forged.Signature);

        Assert.Equal(forged, OnScreen(cut));
        Assert.Null(Banner(cut));                                               // …and never back without a check: was "Valid" over all three
        Press(cut, "Verify");
        Assert.Equal(InvalidBanner, Banner(cut));
    }

    [Fact]
    public void An_Invalid_verdict_goes_the_same_way()
    {
        var cut = Open();
        var genuine = Proof(0, "I control this address");
        Check(cut, genuine with { Message = "not the message" });
        Assert.Equal(InvalidBanner, Banner(cut));

        TypeVerifyMessage(cut, genuine.Message);                                // now everything on screen is genuine

        Assert.Null(Banner(cut));                                               // was: still red until Verify
        Press(cut, "Verify");
        Assert.Equal(ValidBanner, Banner(cut));
    }

    [Fact]
    public void A_verdict_stays_while_nothing_is_edited()
    {
        var cut = Open();
        var genuine = Proof(0, "I control this address");
        Check(cut, genuine);

        cut.Render();
        TypeSignMessage(cut, "something to sign");                              // the other card's field is none of its inputs

        Assert.Equal(ValidBanner, Banner(cut));
        Assert.Equal(genuine, OnScreen(cut));
    }

    [Fact]
    public void A_proof_with_no_address_or_no_signature_is_Invalid_not_an_error()
    {
        var cut = Open();
        TypeVerifyMessage(cut, "a message alone");
        Press(cut, "Verify");
        Assert.Equal(InvalidBanner, Banner(cut));
    }

    // ════════════════════════ sign: what is shown and copied is what was signed ════════════════════════

    [Fact]
    public void Signing_then_copying_gives_a_proof_that_verifies()
    {
        var cut = Open();
        const string message = "I control this address";

        TypeSignMessage(cut, message);
        Press(cut, "Sign");
        var block = SignedBlock(cut)!.Value;
        Press(cut, "Copy");

        Assert.Equal(W.GetReceiveAddress(0), block.Address);
        Assert.True(BlazecoinMessage.Verify(block.Address, message, block.Signature));
        Assert.Equal($"Address: {block.Address}\nMessage: {message}\nSignature: {block.Signature}", Copied());
        Assert.Contains("✅ Copied!", cut.Markup);

        // And the page's own Verify form takes the three parts.
        Check(cut, (block.Address, message, block.Signature));
        Assert.Equal(ValidBanner, Banner(cut));
    }

    [Fact]
    public void Editing_the_message_after_signing_takes_the_signature_off_the_screen()
    {
        var cut = Open();
        const string signed = "I agree to pay 1 BLZ";
        const string edited = "I agree to pay 1000 BLZ";
        TypeSignMessage(cut, signed);
        Press(cut, "Sign");
        var before = SignedBlock(cut)!.Value;

        TypeSignMessage(cut, edited);

        Assert.Null(SignedBlock(cut));                                          // was: the old signature, still shown
        Assert.False(OffersCopy(cut));                                          // was: Copy paired it with the new message
        Assert.DoesNotContain(before.Signature, cut.Markup);
        Assert.Empty(JSInterop.Invocations["navigator.clipboard.writeText"]);

        Press(cut, "Sign");                                                     // signing again is what gives a proof of the new message
        var after = SignedBlock(cut)!.Value;
        Press(cut, "Copy");

        Assert.NotEqual(before.Signature, after.Signature);
        Assert.True(BlazecoinMessage.Verify(after.Address, edited, after.Signature));
        Assert.Equal($"Address: {after.Address}\nMessage: {edited}\nSignature: {after.Signature}", Copied());
    }

    [Fact]
    public async Task Choosing_another_address_after_signing_takes_the_signature_off_the_screen()
    {
        var wallet = Wire(new LoadedVault(), new FakeReader(), new FakeRelay());
        Assert.True(await wallet.UnlockAsync());
        var (revealed, error) = await wallet.RevealNextAddressAsync();          // two addresses to choose from
        Assert.True(revealed, error);
        var slot0 = W.GetReceiveAddress(0);
        var slot1 = W.GetReceiveAddress(1);
        var cut = Render();
        const string message = "I control this address";
        TypeSignMessage(cut, message);
        Press(cut, "Sign");                                                     // signs with the current address: slot 1
        var before = SignedBlock(cut)!.Value;
        Assert.Equal(slot1, before.Address);

        cut.Find("select").Change(slot0);

        Assert.Null(SignedBlock(cut));                                          // was: slot 0 named above slot 1's signature
        Assert.False(OffersCopy(cut));
        Assert.DoesNotContain(before.Signature, cut.Markup);

        Press(cut, "Sign");
        var after = SignedBlock(cut)!.Value;
        Press(cut, "Copy");

        Assert.Equal(slot0, after.Address);
        Assert.True(BlazecoinMessage.Verify(slot0, message, after.Signature));
        Assert.Equal($"Address: {slot0}\nMessage: {message}\nSignature: {after.Signature}", Copied());
    }

    [Fact]
    public void The_copy_label_starts_over_with_each_new_signature()
    {
        var cut = Open();
        TypeSignMessage(cut, "first");
        Press(cut, "Sign");
        Press(cut, "Copy");
        Assert.Contains("✅ Copied!", cut.Markup);

        TypeSignMessage(cut, "second");
        Press(cut, "Sign");

        Assert.DoesNotContain("✅ Copied!", cut.Markup);                         // nothing of THIS proof has been copied
        Assert.Contains(CopyLabel, cut.Markup);
    }

    [Fact]
    public void A_failed_copy_says_so_and_only_for_the_proof_it_was_about()
    {
        var cut = Open();
        JSInterop.SetupVoid("navigator.clipboard.writeText", _ => true).SetException(new InvalidOperationException("no clipboard"));
        TypeSignMessage(cut, "first");
        Press(cut, "Sign");
        Press(cut, "Copy");
        Assert.Contains("Copy failed", cut.Markup);

        TypeSignMessage(cut, "second");
        Press(cut, "Sign");

        Assert.DoesNotContain("Copy failed", cut.Markup);
        Assert.Contains(CopyLabel, cut.Markup);
    }

    [Fact]
    public void A_blank_message_is_refused_and_the_refusal_goes_once_a_message_is_typed()
    {
        var cut = Open();
        TypeSignMessage(cut, "first");
        Press(cut, "Sign");
        Assert.NotNull(SignedBlock(cut));

        TypeSignMessage(cut, "   ");
        Assert.Null(SignedBlock(cut));
        Press(cut, "Sign");

        Assert.Null(SignedBlock(cut));
        Assert.Contains("Enter a message to sign.", cut.Markup);

        TypeSignMessage(cut, "a message");
        Assert.DoesNotContain("Enter a message to sign.", cut.Markup);          // the refusal was about the blank message
    }

    [Fact]
    public void A_signature_stays_while_nothing_it_was_made_from_is_edited()
    {
        var cut = Open();
        TypeSignMessage(cut, "I control this address");
        Press(cut, "Sign");
        var block = SignedBlock(cut)!.Value;

        cut.Render();
        TypeVerifyMessage(cut, "the other card");                               // none of the signature's inputs

        Assert.Equal(block, SignedBlock(cut));
        Assert.True(OffersCopy(cut));
    }

    // ════════════════════════ the page as a whole ════════════════════════

    [Fact]
    public void What_is_typed_is_acted_on_without_the_field_losing_focus()
    {
        // A field bound to the change event tells the page only when focus leaves it: until then a
        // verdict would stand over text it was not worked out from. So every field here is typed into
        // with input events alone — nothing ever leaves a field — and the page must have the text.
        // (It was asserted from the markup's event attributes, which is how the page is written, not
        // what it does: review of 2026-12-23.)
        var cut = Open();

        TypeSignMessage(cut, "typed, and the cursor still in the box");
        Press(cut, "Sign");
        var signed = SignedBlock(cut)!.Value;
        Assert.True(BlazecoinMessage.Verify(signed.Address, "typed, and the cursor still in the box", signed.Signature));

        var proof = Proof(1, "so is this");
        TypeVerifyAddress(cut, proof.Address);
        TypeVerifyMessage(cut, proof.Message);
        TypeVerifySignature(cut, proof.Signature);
        Press(cut, "Verify");
        Assert.Equal(ValidBanner, Banner(cut));                                 // all three fields were read as typed

        // Each one alone, typed over and nothing else touched, is what the next Verify judges.
        TypeVerifyAddress(cut, W.GetReceiveAddress(0));
        Press(cut, "Verify");
        Assert.Equal(InvalidBanner, Banner(cut));
        TypeVerifyAddress(cut, proof.Address);
        TypeVerifyMessage(cut, "so is this!");
        Press(cut, "Verify");
        Assert.Equal(InvalidBanner, Banner(cut));
        TypeVerifyMessage(cut, proof.Message);
        TypeVerifySignature(cut, signed.Signature);
        Press(cut, "Verify");
        Assert.Equal(InvalidBanner, Banner(cut));
        TypeVerifySignature(cut, proof.Signature);
        Press(cut, "Verify");
        Assert.Equal(ValidBanner, Banner(cut));
    }

    [Fact]
    public void A_new_page_starts_with_no_result_and_empty_fields()
    {
        var first = Open();
        Check(first, Proof(0, "I control this address"));
        TypeSignMessage(first, "sign me");
        Press(first, "Sign");
        Assert.NotNull(SignedBlock(first));

        DisposeComponents();
        var second = Render();

        Assert.Null(Banner(second));
        Assert.Equal(("", "", ""), OnScreen(second));
        Assert.Null(SignedBlock(second));
        Assert.False(OffersCopy(second));
    }
}
