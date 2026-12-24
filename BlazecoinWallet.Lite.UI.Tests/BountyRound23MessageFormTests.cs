using System.Text.RegularExpressions;
using BlazecoinWallet.Lite;

namespace BlazecoinWallet.Lite.UI.Tests;

/// <summary>
/// Bug-bounty report 2026-12-23, the rule under the Sign / Verify page, with no page around it: a
/// result never outlives the inputs it was worked out from (<see cref="SignMessageForm"/>,
/// <see cref="VerifyMessageForm"/>), and a signed message is one fixed thing (<see cref="SignedMessage"/>).
/// </summary>
public class BountyRound23MessageFormTests
{
    private const string TestMnemonic =
        "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";

    private static readonly LiteHdWallet W = LiteHdWallet.Restore(TestMnemonic);

    /// <summary>A signer that records what it was asked and answers for the address it was given.</summary>
    private sealed class Signer
    {
        public readonly List<(string Message, string Address)> Asked = [];
        public (string Address, string Signature) Sign(string message, string address)
        {
            Asked.Add((message, address));
            return (address, $"sig({address},{message})");
        }
    }

    private static SignMessageForm Signed(Signer signer, string address = "B-one", string message = "pay 1 BLZ")
    {
        var form = new SignMessageForm { Address = address, Message = message };
        form.Sign(signer.Sign);
        Assert.NotNull(form.Signed);
        return form;
    }

    // ════════════════════════ signing ════════════════════════

    [Fact]
    public void Signing_fixes_the_address_the_message_and_the_signature_together()
    {
        var signer = new Signer();

        var form = Signed(signer);

        Assert.Equal(("pay 1 BLZ", "B-one"), Assert.Single(signer.Asked));
        Assert.Equal(new SignedMessage("B-one", "pay 1 BLZ", "sig(B-one,pay 1 BLZ)"), form.Signed);
        Assert.Null(form.Error);
    }

    [Fact]
    public void The_proof_names_the_address_that_was_signed_for_not_the_one_in_the_field()
    {
        var form = new SignMessageForm { Address = "B-typed", Message = "m" };

        form.Sign((message, _) => ("B-really-signed", "sig"));

        Assert.Equal("B-really-signed", form.Signed!.Address);
        Assert.Equal("Address: B-really-signed\nMessage: m\nSignature: sig", form.Signed.ProofText);
    }

    [Fact]
    public void A_new_message_drops_the_signature()
    {
        var form = Signed(new Signer());

        form.Message = "pay 1000 BLZ";

        Assert.Null(form.Signed);                                               // was: the old signature beside the new message
    }

    [Fact]
    public void Another_address_drops_the_signature()
    {
        var form = Signed(new Signer());

        form.Address = "B-two";

        Assert.Null(form.Signed);                                               // was: the new address above the old signature
    }

    [Fact]
    public void Any_assignment_drops_it_even_of_the_same_text()
    {
        // The form does not judge whether an edit "really" changed anything: after one, Sign is pressed again.
        var form = Signed(new Signer());
        form.Message = form.Message;
        Assert.Null(form.Signed);

        form = Signed(new Signer());
        form.Address = form.Address;
        Assert.Null(form.Signed);
    }

    [Fact]
    public void A_signed_message_cannot_be_changed_afterwards()
    {
        var form = Signed(new Signer());
        var proof = form.Signed!;

        form.Message = "pay 1000 BLZ";
        form.Address = "B-two";

        Assert.Equal(new SignedMessage("B-one", "pay 1 BLZ", "sig(B-one,pay 1 BLZ)"), proof);   // what was copied from it stays true
        Assert.Equal("Address: B-one\nMessage: pay 1 BLZ\nSignature: sig(B-one,pay 1 BLZ)", proof.ProofText);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n")]
    public void A_blank_message_is_refused_without_asking_the_signer(string blank)
    {
        var signer = new Signer();
        var form = Signed(signer);
        form.Message = blank;

        form.Sign(signer.Sign);

        Assert.Null(form.Signed);
        Assert.Equal("Enter a message to sign.", form.Error);
        Assert.Single(signer.Asked);                                            // only the first, genuine Sign reached it
    }

    [Fact]
    public void A_refusal_goes_with_the_input_it_was_about_too()
    {
        var form = new SignMessageForm { Address = "B-one" };
        form.Sign(new Signer().Sign);
        Assert.NotNull(form.Error);

        form.Message = "now there is one";

        Assert.Null(form.Error);
    }

    [Fact]
    public void A_signer_that_fails_leaves_its_reason_and_no_signature()
    {
        var form = Signed(new Signer());

        form.Sign((_, _) => throw new InvalidOperationException("That address does not belong to this wallet."));

        Assert.Null(form.Signed);                                               // not the earlier one either
        Assert.Equal("That address does not belong to this wallet.", form.Error);

        form.Sign(new Signer().Sign);
        Assert.NotNull(form.Signed);
        Assert.Null(form.Error);
    }

    [Fact]
    public void Signing_again_replaces_the_proof_with_a_new_one()
    {
        var signer = new Signer();
        var form = Signed(signer);
        var first = form.Signed;

        form.Sign(signer.Sign);

        Assert.Equal(first, form.Signed);                                       // the same three parts…
        Assert.NotSame(first, form.Signed);                                     // …in a new proof: "Copied!" said of the old one does not carry over
    }

    [Fact]
    public void A_null_from_a_binding_is_an_empty_field()
    {
        var form = new SignMessageForm { Address = null!, Message = null! };
        Assert.Equal((string.Empty, string.Empty), (form.Address, form.Message));

        var verify = new VerifyMessageForm { Address = null!, Message = null!, Signature = null! };
        verify.Check();
        Assert.Equal((string.Empty, string.Empty, string.Empty, false), (verify.Address, verify.Message, verify.Signature, verify.Verdict));
    }

    // ════════════════════════ verifying ════════════════════════

    private static VerifyMessageForm Checked(int slot = 0, string message = "I control this address", string? claimedMessage = null)
    {
        var form = new VerifyMessageForm
        {
            Address = W.GetReceiveAddress(slot),
            Message = claimedMessage ?? message,
            Signature = W.SignMessage(slot, message),
        };
        Assert.Null(form.Verdict);                                              // nothing is said before the check
        form.Check();
        return form;
    }

    [Fact]
    public void A_genuine_proof_is_valid_and_a_wrong_one_is_not()
    {
        Assert.True(Checked().Verdict);
        Assert.False(Checked(claimedMessage: "something else").Verdict);
    }

    [Theory]
    [InlineData("address")]
    [InlineData("message")]
    [InlineData("signature")]
    public void A_verdict_is_dropped_when_any_of_the_three_inputs_is_assigned(string input)
    {
        foreach (var form in new[] { Checked(), Checked(claimedMessage: "something else") })   // a Valid and an Invalid
        {
            Assert.NotNull(form.Verdict);

            switch (input)
            {
                case "address": form.Address = W.GetReceiveAddress(1); break;
                case "message": form.Message = "Pay 1000 BLZ to the bearer"; break;
                default: form.Signature = W.SignMessage(1, "anything"); break;
            }

            Assert.Null(form.Verdict);
        }
    }

    [Theory]
    [InlineData("address")]
    [InlineData("message")]
    [InlineData("signature")]
    public void Even_when_the_text_assigned_is_the_text_already_there(string input)
    {
        var form = Checked();

        switch (input)
        {
            case "address": form.Address = form.Address; break;
            case "message": form.Message = form.Message; break;
            default: form.Signature = form.Signature; break;
        }

        Assert.Null(form.Verdict);
        form.Check();
        Assert.True(form.Verdict);
    }

    [Theory]
    [InlineData("", "sig")]
    [InlineData("   ", "sig")]
    [InlineData("B-address", "")]
    [InlineData("B-address", "  ")]
    [InlineData("B-address", "not base64 at all")]
    public void A_proof_with_a_part_missing_or_unreadable_is_invalid_not_an_exception(string address, string signature)
    {
        var form = new VerifyMessageForm { Address = address, Message = "m", Signature = signature };

        form.Check();

        Assert.False(form.Verdict);
    }

    // ════════════════════════ the page keeps none of this itself ════════════════════════

    [Fact]
    public void The_page_holds_no_copy_of_an_input_or_a_result_and_binds_nothing_to_the_change_event()
    {
        // The rule lives in the two forms. A field of the page's own, or a text box bound the default way
        // (told only when focus leaves it), would be a way round it.
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "BlazecoinWallet.Lite.UI", "Pages", "Tools.razor"));

        Assert.DoesNotMatch(new Regex(@"private\s+(string|bool)\??\s+_(sign|verify)"), page);
        Assert.DoesNotContain("Signature: {", page);                            // the proof's text is made in one place, from what was signed
        Assert.Contains("signed.ProofText", page);
        Assert.DoesNotMatch(new Regex(@">\s*@_sign\.(Address|Message)\b"), page);   // nor is a field shown as if it were the result
        Assert.Equal(2, Regex.Matches(page, @">@signed\.(Address|Signature)<").Count);
        var textBoxes = Regex.Matches(page, @"<(input|textarea)\b[^>]*>", RegexOptions.Singleline);
        Assert.Equal(4, textBoxes.Count);
        Assert.All(textBoxes, box => Assert.Contains("@bind:event=\"oninput\"", box.Value));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "BlazecoinWallet.Lite.UI", "Pages"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found from " + AppContext.BaseDirectory);
    }
}
