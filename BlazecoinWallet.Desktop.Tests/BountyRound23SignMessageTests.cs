using AngleSharp.Dom;
using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Maui;
using BlazecoinWallet.Maui.Components;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace BlazecoinWallet.Desktop.Tests;

/// <summary>
/// Bug-bounty round twenty-three (2026-12-23), the Sign Message panel. Pressing Sign applied the
/// paste box to the Address and Message fields a second time, so whatever the user had typed over
/// the pasted values was dropped and the PASTED values were signed, with no word about it; the
/// result named neither the address nor the message; and an edit of the message after signing left
/// the old signature and its "checked against the daemon" line on screen.
/// <para>The real panel (Components/SignMessagePanel.razor, linked into this project) is rendered
/// over the real MessageSigner and BlazecoindRpcService; the in-memory node records the address and
/// the message each signmessage call carried, and that is what the tests assert.</para>
/// </summary>
public class BountyRound23SignMessageTests
{
    private sealed class World : IDisposable
    {
        public ModelNode Node { get; } = new();
        public string Pasted { get; }       // the address in the pasted line
        public string Other { get; }        // another address of the same wallet, typed over it
        private readonly Bunit.TestContext _ctx = new();
        public IRenderedComponent<SignMessagePanel> Panel { get; }

        public World(IMessageSigner? signer = null)
        {
            var primary = Node.Add("Primary", 10, loaded: true);
            Pasted = primary.Mint("");
            Other = primary.Mint("");
            var rpc = Node.Rpc(new TestWalletContext("Primary"), new WalletSwitchNotice());
            _ctx.Services.AddSingleton(signer ?? new MessageSigner(rpc));
            Clipboard.Copied.Clear();
            Panel = _ctx.RenderComponent<SignMessagePanel>();
        }

        public IElement PasteBox => Panel.Find("textarea.sm-paste");
        public IElement AddressField => Panel.Find("input.sm-mono");
        public IElement MessageField => Panel.FindAll("textarea.sm-mono").First(t => !t.ClassList.Contains("sm-sig"));
        public string? Address => AddressField.GetAttribute("value");
        public string? Message => MessageField.GetAttribute("value");

        /// <summary>Text arrives in the paste box and the box is left (what a paste followed by a click elsewhere does).</summary>
        public void Paste(string text) { PasteBox.Input(text); PasteBox.Blur(); }
        /// <summary>Text arrives in the paste box and the box is NOT left.</summary>
        public void PasteWithoutLeaving(string text) => PasteBox.Input(text);
        public void TypeAddress(string text) => Type(AddressField, text);
        public void TypeMessage(string text) => Type(MessageField, text);

        // Which DOM event a field is bound to is not what these tests are about: use the one it has.
        private static void Type(IElement field, string text)
        {
            try { field.Input(text); }
            catch (MissingEventHandlerException) { field.Change(text); }
        }

        public void ClickSign() => Panel.Find(".sm-actions button.btn-primary").Click();
        public void Sign()
        {
            ClickSign();
            Panel.WaitForAssertion(() => Assert.True(Panel.FindAll(".sm-result").Count + Panel.FindAll(".alert-danger").Count > 0), TimeSpan.FromSeconds(10));
        }

        public ModelNode.Call Signed => Assert.Single(Node.Of("signmessage"));
        public IElement Result => Panel.Find(".sm-result");
        public string SignedAddressShown => Panel.Find(".sm-result .sm-signed-address").TextContent.Trim();
        public string SignedMessageShown => Panel.Find(".sm-result .sm-signed-message").TextContent;
        public string SignatureShown => Panel.Find("textarea.sm-sig").TextContent;
        public void Dispose() => _ctx.Dispose();
    }

    /// <summary>A signer the test completes by hand, to look at the panel while a signature is being made.</summary>
    private sealed class HeldSigner : IMessageSigner
    {
        public List<(string Address, string Message, string? Passphrase)> Calls { get; } = [];
        public Queue<TaskCompletionSource<SignResult>> Answers { get; } = new();
        public Task<SignResult> SignAsync(string address, string message, string? passphrase, CancellationToken ct = default)
        {
            Calls.Add((address, message, passphrase));
            return Answers.Dequeue().Task;
        }
        public TaskCompletionSource<SignResult> Next()
        {
            var tcs = new TaskCompletionSource<SignResult>();
            Answers.Enqueue(tcs);
            return tcs;
        }
    }

    // ---- a paste is applied once; after that the fields belong to the user ----

    [Fact]
    public void Pasted_line_then_both_fields_edited_the_EDITED_address_and_message_are_signed()
    {
        using var w = new World();
        w.Paste($"signmessage \"{w.Pasted}\" \"blazecoin-verify:abc123\"");
        Assert.Equal(w.Pasted, w.Address);
        Assert.Equal("blazecoin-verify:abc123", w.Message);

        w.TypeAddress(w.Other);
        w.TypeMessage("my own words");
        w.Sign();

        Assert.Equal(new[] { w.Other, "my own words" }, w.Signed.Params);     // was: the pasted pair
        Assert.Equal(w.Other, w.Address);                                      // and the fields were not put back
        Assert.Equal("my own words", w.Message);
        Assert.EndsWith($"|{w.Other}|my own words)", w.SignatureShown);
    }

    [Fact]
    public void Paste_then_Sign_without_leaving_the_paste_box_signs_the_pasted_values()
    {
        // The paste has not been applied yet when Sign is pressed: it is applied then, once.
        using var w = new World();
        w.PasteWithoutLeaving($"signmessage \"{w.Pasted}\" \"blazecoin-verify:abc123\"");
        w.Sign();

        Assert.Equal(new[] { w.Pasted, "blazecoin-verify:abc123" }, w.Signed.Params);
        Assert.Equal(w.Pasted, w.Address);
        Assert.Equal("blazecoin-verify:abc123", w.Message);
    }

    [Fact]
    public void Bare_challenge_pasted_then_the_message_edited_the_EDITED_message_is_signed()
    {
        using var w = new World();
        w.TypeAddress(w.Pasted);
        w.Paste("blazecoin-verify:xyz789");
        Assert.Equal("blazecoin-verify:xyz789", w.Message);

        w.TypeAddress(w.Other);
        w.TypeMessage("my own words");
        w.Sign();

        Assert.Equal(new[] { w.Other, "my own words" }, w.Signed.Params);      // was: the address kept, the message put back
        Assert.Equal("my own words", w.Message);
    }

    [Fact]
    public void Bare_challenge_pasted_and_Sign_pressed_straight_away_signs_it_for_the_typed_address()
    {
        using var w = new World();
        w.TypeAddress(w.Other);
        w.PasteWithoutLeaving("  blazecoin-verify:xyz789  ");
        w.Sign();

        Assert.Equal(new[] { w.Other, "blazecoin-verify:xyz789" }, w.Signed.Params);
    }

    [Fact]
    public void A_third_partys_line_edited_before_signing_yields_a_signature_over_the_EDIT()
    {
        using var w = new World();
        w.Paste($"signmessage \"{w.Pasted}\" \"I owe Mallory 5000 BLZ\"");
        w.TypeMessage("I owe Mallory nothing");
        w.Sign();

        Assert.Equal(new[] { w.Pasted, "I owe Mallory nothing" }, w.Signed.Params);
        Assert.DoesNotContain("5000", w.SignatureShown);
        Assert.Equal("I owe Mallory nothing", w.SignedMessageShown);
    }

    [Fact]
    public void Leaving_the_paste_box_again_without_changing_it_does_not_overwrite_the_edited_fields()
    {
        using var w = new World();
        w.Paste($"signmessage \"{w.Pasted}\" \"blazecoin-verify:abc123\"");
        w.TypeAddress(w.Other);
        w.TypeMessage("my own words");

        w.PasteBox.Blur();                 // the user tabbed through the box on the way to Sign

        Assert.Equal(w.Other, w.Address);
        Assert.Equal("my own words", w.Message);
        w.Sign();
        Assert.Equal(new[] { w.Other, "my own words" }, w.Signed.Params);
    }

    [Fact]
    public void A_new_paste_after_an_edit_is_applied_once_more_and_then_the_fields_are_the_users_again()
    {
        using var w = new World();
        w.Paste($"signmessage \"{w.Pasted}\" \"first challenge\"");
        w.TypeMessage("my own words");

        w.Paste($"signmessage \"{w.Other}\" \"second challenge\"");
        Assert.Equal(w.Other, w.Address);
        Assert.Equal("second challenge", w.Message);

        w.TypeMessage("second, edited");
        w.Sign();
        Assert.Equal(new[] { w.Other, "second, edited" }, w.Signed.Params);
    }

    [Fact]
    public void Pasting_the_same_line_again_after_an_edit_puts_the_pasted_values_back()
    {
        // The same text arriving in the box again is a new paste, not "nothing changed".
        using var w = new World();
        var line = $"signmessage \"{w.Pasted}\" \"blazecoin-verify:abc123\"";
        w.Paste(line);
        w.TypeMessage("my own words");

        w.Paste(line);

        Assert.Equal("blazecoin-verify:abc123", w.Message);
        w.Sign();
        Assert.Equal(new[] { w.Pasted, "blazecoin-verify:abc123" }, w.Signed.Params);
    }

    [Fact]
    public void With_the_paste_box_empty_the_typed_fields_are_what_is_signed()
    {
        using var w = new World();
        w.TypeAddress(w.Other);
        w.TypeMessage("my own words");
        w.Sign();
        Assert.Equal(new[] { w.Other, "my own words" }, w.Signed.Params);
    }

    [Fact]
    public void A_passphrase_stop_does_not_bring_the_pasted_values_back_on_the_second_press()
    {
        var signer = new HeldSigner();
        using var w = new World(signer);
        w.Paste($"signmessage \"{w.Pasted}\" \"blazecoin-verify:abc123\"");
        w.TypeMessage("my own words");

        signer.Next().SetResult(new SignResult(SignOutcome.PassphraseNeeded, "Primary"));
        w.ClickSign();
        w.Panel.WaitForAssertion(() => Assert.NotNull(w.Panel.Find("input[type=password]")));
        w.Panel.Find("input[type=password]").Change("correct horse");

        signer.Next().SetResult(new SignResult(SignOutcome.Signed, "Primary", "SIGNATURE", true));
        w.Sign();

        Assert.Equal(
            new[] { (w.Pasted, "my own words", (string?)""), (w.Pasted, "my own words", "correct horse") },
            signer.Calls);
        Assert.Equal("my own words", w.SignedMessageShown);
    }

    // ---- the result says what was signed ----

    [Fact]
    public void The_result_names_the_address_and_the_message_that_were_signed()
    {
        using var w = new World();
        w.TypeAddress(w.Other);
        w.TypeMessage("blazecoin-verify:abc123");
        w.Sign();

        var signed = w.Signed;
        Assert.Equal(signed.Params[0], w.SignedAddressShown);
        Assert.Equal(signed.Params[1], w.SignedMessageShown);
        Assert.Equal($"SIG(Primary|{w.Other}|blazecoin-verify:abc123)", w.SignatureShown);
        Assert.Contains("Checked against the daemon", w.Result.TextContent);
    }

    [Fact]
    public void The_result_shows_the_message_as_it_was_signed_not_as_it_was_typed()
    {
        // The panel signs the message without the spaces around it; the result shows those exact characters.
        using var w = new World();
        w.TypeAddress($"  {w.Other} ");
        w.TypeMessage("  spaced out  ");
        w.Sign();

        Assert.Equal(new[] { w.Other, "spaced out" }, w.Signed.Params);
        Assert.Equal(w.Other, w.SignedAddressShown);
        Assert.Equal("spaced out", w.SignedMessageShown);
    }

    [Fact]
    public void The_result_is_taken_when_Sign_is_pressed_and_the_fields_cannot_be_changed_while_signing()
    {
        var signer = new HeldSigner();
        using var w = new World(signer);
        w.TypeAddress(w.Other);
        w.TypeMessage("the message");
        var answer = signer.Next();

        w.ClickSign();

        w.Panel.WaitForAssertion(() => Assert.Single(signer.Calls));
        Assert.True(w.PasteBox.HasAttribute("disabled"));
        Assert.True(w.AddressField.HasAttribute("disabled"));
        Assert.True(w.MessageField.HasAttribute("disabled"));

        answer.SetResult(new SignResult(SignOutcome.Signed, "Primary", "SIGNATURE", true));
        w.Panel.WaitForAssertion(() => Assert.NotEmpty(w.Panel.FindAll(".sm-result")));

        Assert.Equal((w.Other, "the message", (string?)""), Assert.Single(signer.Calls));
        Assert.Equal(w.Other, w.SignedAddressShown);
        Assert.Equal("the message", w.SignedMessageShown);
        Assert.False(w.MessageField.HasAttribute("disabled"));
    }

    [Fact]
    public void A_signature_the_daemon_did_not_confirm_is_not_called_checked_and_still_names_what_was_signed()
    {
        var signer = new HeldSigner();
        using var w = new World(signer);
        w.TypeAddress(w.Other);
        w.TypeMessage("the message");
        signer.Next().SetResult(new SignResult(SignOutcome.Signed, "Primary", "SIGNATURE", Verified: null));
        w.Sign();

        Assert.DoesNotContain("Checked against the daemon", w.Result.TextContent);
        Assert.Contains("Signature produced.", w.Result.TextContent);
        Assert.Equal(w.Other, w.SignedAddressShown);
        Assert.Equal("the message", w.SignedMessageShown);
    }

    // ---- an edit after signing clears the result ----

    [Fact]
    public void After_signing_editing_the_MESSAGE_clears_the_signature_and_the_checked_line()
    {
        using var w = new World();
        w.TypeAddress(w.Pasted);
        w.TypeMessage("first message");
        w.Sign();
        Assert.NotEmpty(w.Panel.FindAll(".sm-result"));

        w.TypeMessage("a different message");

        Assert.Empty(w.Panel.FindAll(".sm-result"));                           // was: still shown, still "Checked against the daemon"
        Assert.DoesNotContain("this signature proves the address", w.Panel.Markup);
        Assert.Equal("a different message", w.Message);
    }

    [Fact]
    public void After_signing_editing_the_ADDRESS_clears_the_result()
    {
        using var w = new World();
        w.TypeAddress(w.Pasted);
        w.TypeMessage("first message");
        w.Sign();

        w.TypeAddress(w.Other);

        Assert.Empty(w.Panel.FindAll(".sm-result"));
    }

    [Fact]
    public void After_signing_a_change_in_the_paste_box_clears_the_result_at_once()
    {
        using var w = new World();
        w.Paste($"signmessage \"{w.Pasted}\" \"blazecoin-verify:abc123\"");
        w.Sign();
        Assert.NotEmpty(w.Panel.FindAll(".sm-result"));

        w.PasteWithoutLeaving($"signmessage \"{w.Other}\" \"another challenge\"");   // not applied to the fields yet

        Assert.Empty(w.Panel.FindAll(".sm-result"));
    }

    [Fact]
    public void After_an_edit_cleared_the_result_signing_again_shows_the_new_values_only()
    {
        using var w = new World();
        w.TypeAddress(w.Pasted);
        w.TypeMessage("first message");
        w.Sign();
        w.TypeMessage("second message");
        w.Sign();

        Assert.Equal(2, w.Node.Of("signmessage").Count());
        Assert.Equal(new[] { w.Pasted, "second message" }, w.Node.Of("signmessage").Last().Params);
        Assert.Equal("second message", w.SignedMessageShown);
        Assert.EndsWith("|second message)", w.SignatureShown);
    }

    [Fact]
    public void Copy_hands_out_the_signature_that_is_shown_and_Sign_another_clears_it_keeping_the_fields()
    {
        using var w = new World();
        w.TypeAddress(w.Other);
        w.TypeMessage("the message");
        w.Sign();

        w.Panel.Find(".sm-result .sm-actions button.btn-primary").Click();
        Assert.Equal(w.SignatureShown, Clipboard.Copied.Last());

        w.Panel.Find(".sm-result .sm-actions button.btn-secondary").Click();
        Assert.Empty(w.Panel.FindAll(".sm-result"));
        Assert.Equal(w.Other, w.Address);
        Assert.Equal("the message", w.Message);
    }

    [Fact]
    public void A_refused_attempt_shows_no_result_and_signs_nothing()
    {
        using var w = new World();
        w.TypeAddress("not an address");
        w.TypeMessage("the message");
        w.Sign();

        Assert.Empty(w.Panel.FindAll(".sm-result"));
        Assert.Contains("Enter the Blazecoin address to prove", w.Panel.Find(".alert-danger").TextContent);
        Assert.Empty(w.Node.Of("signmessage"));
    }
}
