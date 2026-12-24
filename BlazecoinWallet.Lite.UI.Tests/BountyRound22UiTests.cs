using BlazecoinWallet.Lite.UI.Pages;
using BlazecoinWallet.Lite.UI.Shared;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace BlazecoinWallet.Lite.UI.Tests;

/// <summary>Bug-bounty reports 2026-12-19 as the user meets them: the PIN card of an unlocked
/// wallet in someone else's hands, and the Watch page.</summary>
public class BountyRound22UiTests : LiteUiTestBase
{
    private sealed class FakePassword(string password) : IWalletPassword
    {
        public Task<bool> IsSetAsync() => Task.FromResult(true);
        public Task<bool> CheckAsync(string candidate) => Task.FromResult(candidate == password);
    }

    private async Task<IPinLock> OpenAsync(string? pin, string? password = null)
    {
        if (password != null) Services.AddSingleton<IWalletPassword>(new FakePassword(password));
        Wire(new LoadedVault { Words = null }, new FakeReader(), new FakeRelay());
        var pinLock = Services.GetRequiredService<IPinLock>();
        if (pin != null) pinLock.Set(pin);
        await Services.GetRequiredService<LiteWalletService>().CreateNewWalletAsync();
        return pinLock;
    }

    private static void Tap(IRenderedFragment cut, string label) =>
        cut.FindAll("button").First(b => b.TextContent.Contains(label)).Click();

    private static void Type(IRenderedFragment cut, string placeholder, string text) =>
        cut.FindAll("input").First(i => i.GetAttribute("placeholder")!.StartsWith(placeholder)).Change(text);

    private int WordsShownFor(string answer)
    {
        var page = RenderComponent<VerifyBackup>();
        page.WaitForAssertion(() => Assert.Contains("Show my recovery phrase", page.Markup));
        Tap(page, "Show my recovery phrase");
        if (page.FindAll("input.lite-reveal-answer").Count > 0)
        {
            page.Find("input.lite-reveal-answer").Input(answer);
            Tap(page, "Show the phrase");
        }
        return page.FindAll(".lite-word").Count;
    }

    [Theory, InlineData(""), InlineData("1111")]
    public async Task Changing_the_pin_without_knowing_it_does_not_open_the_phrase(string guess)
    {
        var pin = await OpenAsync("4821");
        var card = RenderComponent<PinCard>();
        Tap(card, "Change PIN");
        Type(card, "Current PIN", guess);
        Type(card, "New PIN", "0000");
        Type(card, "Confirm PIN", "0000");
        Tap(card, "Set PIN");

        Assert.Contains("That PIN is not right.", card.Markup);
        Assert.True(pin.Verify("4821"));
        Assert.Equal(0, WordsShownFor("0000"));                     // was: all twelve
    }

    [Fact]
    public async Task Removing_the_pin_without_knowing_it_does_not_open_the_phrase()
    {
        var pin = await OpenAsync("4821");
        var card = RenderComponent<PinCard>();
        Tap(card, "Remove PIN");                                    // opens the question
        Assert.True(pin.IsSet);
        Tap(card, "Remove PIN");                                    // unanswered

        Assert.True(pin.IsSet);
        Assert.Equal(0, WordsShownFor(""));                         // was: all twelve, unasked
    }

    [Fact]
    public async Task The_owner_changes_and_then_removes_the_pin()
    {
        var pin = await OpenAsync("4821");
        var card = RenderComponent<PinCard>();
        Tap(card, "Change PIN");
        Type(card, "Current PIN", "4821");
        Type(card, "New PIN", "9753");
        Type(card, "Confirm PIN", "9753");
        Tap(card, "Set PIN");
        Assert.True(pin.Verify("9753"));
        Assert.Contains("PIN set", card.Markup);

        Tap(card, "Remove PIN");
        Type(card, "Current PIN", "9753");
        Tap(card, "Remove PIN");
        Assert.False(pin.IsSet);
        Assert.Contains("PIN removed.", card.Markup);
        Assert.Empty(card.FindAll("input.lite-pin-current"));       // nothing left to ask for
    }

    [Fact]
    public async Task A_first_pin_is_set_without_a_question()
    {
        var pin = await OpenAsync(null);
        var card = RenderComponent<PinCard>();
        Assert.Empty(card.FindAll("input.lite-pin-current"));
        Type(card, "New PIN", "4821");
        Type(card, "Confirm PIN", "4821");
        Tap(card, "Set PIN");
        Assert.True(pin.Verify("4821"));
    }

    [Fact]
    public async Task A_wallet_with_a_password_asks_for_that_before_a_first_pin()
    {
        var pin = await OpenAsync(null, password: "correct horse");
        var card = RenderComponent<PinCard>();
        Type(card, "New PIN", "4821");
        Type(card, "Confirm PIN", "4821");
        Tap(card, "Set PIN");
        Assert.False(pin.IsSet);

        Type(card, "Wallet password", "correct horse");
        Tap(card, "Set PIN");
        Assert.True(pin.Verify("4821"));
    }

    [Fact]
    public async Task Five_wrong_pins_on_the_card_lock_the_wallet()
    {
        var pin = await OpenAsync("4821");
        var session = Services.GetRequiredService<AppLockSession>();
        session.Unlock();
        var card = RenderComponent<PinCard>();
        Tap(card, "Remove PIN");
        for (var i = 0; i < 5; i++) { Type(card, "Current PIN", "000" + i); Tap(card, "Remove PIN"); }

        Assert.False(session.IsUnlocked);
        Assert.True(pin.IsSet);
        Assert.Empty(card.FindAll("input.lite-pin-current"));
    }

    // ── Watch ──

    private sealed class FixedBalances(WatchBalance balance) : IWatchBalances
    {
        public Task<WatchBalance> ReadAsync(WatchEntry entry, CancellationToken ct = default) => Task.FromResult(balance);
    }

    private string WatchPageShowing(WatchBalance balance)
    {
        Wire(new LoadedVault(), new FakeReader(), new FakeRelay());
        Services.AddSingleton<IWatchBalances>(new FixedBalances(balance));
        Services.GetRequiredService<IWatchList>().Add("Cold", "Bx");
        var page = RenderComponent<Watch>();
        page.WaitForAssertion(() => Assert.Contains("Cold", page.Markup));
        return page.Markup;
    }

    [Fact]
    public void A_gateways_figure_says_it_is_not_verified()
    {
        var markup = WatchPageShowing(new WatchBalance(50_000_000_000, Unproven: true));
        Assert.Contains("500", markup);
        Assert.Contains("not verified", markup);
        Assert.Contains("has not checked them against the chain", markup);
    }

    [Fact]
    public void Ones_own_nodes_figure_stands_alone() =>
        Assert.DoesNotContain("not verified", WatchPageShowing(new WatchBalance(50_000_000_000, Unproven: false)));

    [Fact]
    public void A_balance_that_could_not_be_read_is_not_shown_as_zero()
    {
        var markup = WatchPageShowing(new WatchBalance(null, Unproven: true));
        Assert.Contains("could not be read", markup);
        Assert.DoesNotContain("not verified", markup);
    }

    [Fact]
    public void A_scan_that_stopped_at_the_limit_says_so() =>
        Assert.Contains("first 200 addresses only", WatchPageShowing(new WatchBalance(0, Unproven: true, StoppedAtLimit: true)));
}
