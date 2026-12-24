using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Maui.Components;
using BlazecoinWallet.Maui.Services.Ownership;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;

namespace BlazecoinWallet.Desktop.Tests;

/// <summary>
/// The error panel asks again by itself (second Mac run of 2026-12-23). After Retry had started
/// the wallet's node, the panel said "starting ... Click Retry in a moment" and stayed so, with
/// the node long up, until it was clicked once more; and the Dashboard, which refreshes itself,
/// kept its old figures with the node dead and offered no Retry.
/// <para>The rule these tests hold: a quiet ask only ever asks. It never has the port looked at
/// afresh, so it never starts a node; with the app no longer sending to the port it does nothing
/// at all.</para>
/// </summary>
public class AskAgainTests
{
    private static readonly DaemonEndpoint Endpoint = new("127.0.0.1", 18443);
    private const string Starting = "The wallet's Blazecoin node is starting and has not opened 127.0.0.1:18443 yet. Click Retry in a moment.";
    private static readonly TimeSpan Often = TimeSpan.FromMilliseconds(20);

    // The asks happen on the panel's own clock and repaint nothing by themselves, so the tests
    // look again and again rather than wait for a repaint.
    private static async Task UntilAsync(Func<bool> done, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, "timed out waiting for " + what);
            await Task.Delay(10);
        }
    }

    // ---- the panel ----

    [Fact]
    public async Task The_panel_asks_again_by_itself_for_as_long_as_it_is_on_screen()
    {
        using var ctx = new Bunit.TestContext();
        var asks = 0;
        var panel = ctx.RenderComponent<DaemonError>(p => p
            .Add(x => x.Message, Starting)
            .Add(x => x.AskAgainEvery, Often)
            .Add(x => x.OnAskAgain, EventCallback.Factory.Create(this, () => { Interlocked.Increment(ref asks); })));

        await UntilAsync(() => Volatile.Read(ref asks) >= 3, "three asks");

        // Off the screen, it stops.
        ctx.DisposeComponents();
        await Task.Delay(100);                   // an ask already on its way lands
        var afterLeaving = Volatile.Read(ref asks);
        await Task.Delay(300);
        Assert.Equal(afterLeaving, Volatile.Read(ref asks));
    }

    [Fact]
    public async Task An_ask_that_throws_does_not_end_the_asking()
    {
        using var ctx = new Bunit.TestContext();
        var asks = 0;
        var panel = ctx.RenderComponent<DaemonError>(p => p
            .Add(x => x.Message, Starting)
            .Add(x => x.AskAgainEvery, Often)
            .Add(x => x.OnAskAgain, EventCallback.Factory.Create(this, () =>
            {
                if (Interlocked.Increment(ref asks) == 1) throw new InvalidOperationException("the first ask failed");
            })));

        await UntilAsync(() => Volatile.Read(ref asks) >= 3, "the asking to go on after the one that threw");
    }

    [Fact]
    public async Task A_Retry_and_a_quiet_ask_never_run_side_by_side()
    {
        using var ctx = new Bunit.TestContext();
        var askRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var askMayFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryMayFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int asks = 0, retries = 0;
        var panel = ctx.RenderComponent<DaemonError>(p => p
            .Add(x => x.Message, Starting)
            .Add(x => x.AskAgainEvery, Often)
            .Add(x => x.OnAskAgain, EventCallback.Factory.Create(this, async () =>
            {
                Interlocked.Increment(ref asks);
                askRunning.TrySetResult();
                await askMayFinish.Task;
            }))
            .Add(x => x.OnRetry, EventCallback.Factory.Create(this, async () =>
            {
                Interlocked.Increment(ref retries);
                await retryMayFinish.Task;
            })));

        // An ask is under way: the click waits for it.
        await askRunning.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var click = panel.Find("button").ClickAsync(new());
        await Task.Delay(100);
        Assert.Equal(0, Volatile.Read(ref retries));
        Assert.Equal(1, Volatile.Read(ref asks));

        // The ask ends: the Retry runs, and while it does no ask is made.
        askMayFinish.SetResult();
        await UntilAsync(() => Volatile.Read(ref retries) == 1, "the Retry to run");
        await Task.Delay(200);
        Assert.Equal(1, Volatile.Read(ref asks));

        // The Retry ends: the asking goes on.
        retryMayFinish.SetResult();
        await click;
        await UntilAsync(() => Volatile.Read(ref asks) >= 2, "the asking to go on after the Retry");
    }

    [Fact]
    public async Task A_panel_given_nothing_to_ask_with_waits_for_the_user()
    {
        // The startup refusal ("another program is using the wallet's port") is such a panel.
        using var ctx = new Bunit.TestContext();
        var retries = 0;
        var panel = ctx.RenderComponent<DaemonError>(p => p
            .Add(x => x.Message, "Another program is using the wallet's port.")
            .Add(x => x.AskAgainEvery, Often)
            .Add(x => x.OnRetry, EventCallback.Factory.Create(this, () => { retries++; })));

        await Task.Delay(200);

        Assert.Equal(0, retries);
    }

    // ---- a page on the shared base ----

    private sealed class ScriptedNode : INodeRpc
    {
        public string? Answer { get; set; }
        public int Asked { get; private set; }
        public Task<string?> CheckConnectionAsync() { Asked++; return Task.FromResult(Answer); }
        public Task<string> ExecuteNodeCommandAsync(string method, params object[] parameters) => throw new NotSupportedException();
        public Task<bool?> ValidateAddressAsync(string address) => throw new NotSupportedException();
    }

    private sealed class CountingRecovery : IDaemonRecovery
    {
        public bool NodeExpected { get; set; } = true;
        public int Recovered { get; private set; }
        public Task RecoverAsync() { Recovered++; return Task.CompletedTask; }
    }

    /// <summary>A page as the real ones are: it asks on load, shows the shared panel while there
    /// is an error and its content otherwise.</summary>
    private sealed class Page : DaemonAwareComponent
    {
        public int Reloaded { get; private set; }
        public string? Error => _connError;
        public string? FailsToLoadWith { get; set; }

        protected override async Task OnInitializedAsync() => await CheckDaemonAsync();

        protected override Task OnDaemonReconnectedAsync()
        {
            Reloaded++;
            if (FailsToLoadWith is not null) _connError = FailsToLoadWith;   // as Transactions does when its list fails to load
            return Task.CompletedTask;
        }

        public Task AskAgain() => InvokeAsync(AskAgainAsync);

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            if (_connError is null)
            {
                builder.AddMarkupContent(0, "<p id=\"content\">the page</p>");
                return;
            }
            builder.OpenComponent<DaemonError>(1);
            builder.AddAttribute(2, nameof(DaemonError.Message), _connError);
            builder.AddAttribute(3, nameof(DaemonError.OnRetry), EventCallback.Factory.Create(this, RetryConnAsync));
            builder.AddAttribute(4, nameof(DaemonError.OnAskAgain), EventCallback.Factory.Create(this, AskAgainAsync));
            builder.AddAttribute(5, nameof(DaemonError.AskAgainEvery), PanelAsksEvery);
            builder.CloseComponent();
        }

        public static TimeSpan PanelAsksEvery { get; set; } = TimeSpan.FromHours(1);
    }

    private static (Bunit.TestContext Ctx, ScriptedNode Node, CountingRecovery Recovery) World(string? firstAnswer)
    {
        var ctx = new Bunit.TestContext();
        var node = new ScriptedNode { Answer = firstAnswer };
        var recovery = new CountingRecovery();
        ctx.Services.AddSingleton<INodeRpc>(node);
        ctx.Services.AddSingleton<IDaemonRecovery>(recovery);
        return (ctx, node, recovery);
    }

    [Fact]
    public async Task A_quiet_ask_picks_up_a_node_that_has_come_up_and_starts_nothing()
    {
        var (ctx, node, recovery) = World(Starting);
        using var _ = ctx;
        var page = ctx.RenderComponent<Page>();
        Assert.Equal(Starting, page.Instance.Error);

        // Still starting: the message stays.
        await page.Instance.AskAgain();
        Assert.Equal(Starting, page.Instance.Error);
        Assert.Equal(0, page.Instance.Reloaded);

        // Up: the page comes back, loaded once, without a click.
        node.Answer = null;
        await page.Instance.AskAgain();
        Assert.Null(page.Instance.Error);
        Assert.Equal(1, page.Instance.Reloaded);
        page.WaitForAssertion(() => Assert.NotNull(page.Find("#content")));

        Assert.Equal(0, recovery.Recovered);     // nothing was re-established, so nothing was started
    }

    [Fact]
    public async Task With_the_app_no_longer_sending_to_the_port_a_quiet_ask_does_nothing_at_all()
    {
        // The node died, or something else holds the port: only the user's Retry acts on that.
        var (ctx, node, recovery) = World(DaemonRefusal.NodeStopped(Endpoint).Message);
        using var _ = ctx;
        var page = ctx.RenderComponent<Page>();
        recovery.NodeExpected = false;
        var askedOnLoad = node.Asked;

        node.Answer = null;                      // even if asking would now be answered
        await page.Instance.AskAgain();

        Assert.Equal(askedOnLoad, node.Asked);
        Assert.Equal(0, recovery.Recovered);
        Assert.Equal(DaemonRefusal.NodeStopped(Endpoint).Message, page.Instance.Error);
        Assert.Equal(0, page.Instance.Reloaded);
    }

    [Fact]
    public async Task An_error_the_page_put_up_after_the_node_answered_is_not_asked_about()
    {
        // Or a list that fails to load would be loaded again every few seconds, for ever.
        var (ctx, node, recovery) = World(Starting);
        using var _ = ctx;
        var page = ctx.RenderComponent<Page>();
        page.Instance.FailsToLoadWith = "Failed to load transactions: the wallet is not loaded";
        node.Answer = null;
        await page.Instance.AskAgain();          // the node answers; the page's own load fails
        Assert.Equal(1, page.Instance.Reloaded);
        Assert.Equal(page.Instance.FailsToLoadWith, page.Instance.Error);
        var asked = node.Asked;

        await page.Instance.AskAgain();
        await page.Instance.AskAgain();

        Assert.Equal(asked, node.Asked);
        Assert.Equal(1, page.Instance.Reloaded);
        Assert.Equal(0, recovery.Recovered);
    }

    [Fact]
    public async Task A_page_showing_the_panel_comes_back_by_itself_when_the_node_is_up()
    {
        // The whole of it, as on screen: the panel's own clock, the page's quiet ask, no click.
        Page.PanelAsksEvery = Often;
        try
        {
            var (ctx, node, recovery) = World(Starting);
            using var _ = ctx;
            var page = ctx.RenderComponent<Page>();
            Assert.Contains("is starting", page.Markup);
            await UntilAsync(() => node.Asked >= 3, "the panel to keep asking");
            Assert.Contains("is starting", page.Markup);

            node.Answer = null;

            page.WaitForAssertion(() => Assert.NotNull(page.Find("#content")), TimeSpan.FromSeconds(10));
            Assert.Equal(1, page.Instance.Reloaded);
            Assert.Equal(0, recovery.Recovered);
        }
        finally
        {
            Page.PanelAsksEvery = TimeSpan.FromHours(1);
        }
    }

    // ---- the Dashboard's rule ----

    [Fact]
    public void An_answer_takes_down_whatever_error_was_on_screen()
    {
        Assert.Null(QuietRefresh.ErrorAfter(Starting, null));
        Assert.Null(QuietRefresh.ErrorAfter(null, null));
    }

    [Fact]
    public void A_node_the_app_has_stopped_sending_to_puts_the_panel_up_in_the_refusals_own_words()
    {
        var stopped = new DaemonNotOursException(DaemonRefusal.NodeStopped(Endpoint));

        Assert.Equal(DaemonRefusal.NodeStopped(Endpoint).Message, QuietRefresh.ErrorAfter(null, stopped));
        Assert.Equal(DaemonRefusal.NodeStopped(Endpoint).Message, QuietRefresh.ErrorAfter(Starting, stopped));
    }

    public static TheoryData<Exception> WhatMayPass => new()
    {
        new DaemonNotReadyException(Endpoint),                       // starting, or the system could not say just now who holds the port
        new HttpRequestException("Connection refused"),
        new TimeoutException(),
        new TaskCanceledException(),
        new InvalidOperationException("the node is warming up"),
    };

    [Theory]
    [MemberData(nameof(WhatMayPass))]
    public void A_failure_that_may_pass_leaves_the_screen_as_it_is(Exception failure)
    {
        Assert.Null(QuietRefresh.ErrorAfter(null, failure));         // the last good figures stay
        Assert.Equal(Starting, QuietRefresh.ErrorAfter(Starting, failure));
    }
}
