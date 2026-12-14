using BlazecoinWallet.Lite;

namespace BlazecoinWallet.Lite.Tests;

/// <summary>
/// <see cref="ChainCheckQueue"/> when a check finishes before the code that started it gets any
/// further (2026-12-14). On a machine with one processor core to share, the thread that starts a
/// check is put aside the moment the check is queued, and a fast check has run to its end before
/// the starter resumes. The queue used to start a check and only then note it as in flight, so
/// such a check was noted after it had ended and was never taken out again: the claim was never
/// checked a second time and "wait until idle" never returned. That hung this suite on GitHub's
/// runners while it passed on every desktop; a phone under load is the same machine.
/// <para>The tests make that order certain on any machine: under <see cref="RunsAtOnce"/> a
/// queued continuation runs on the spot, before the code that queued it goes on.</para>
/// </summary>
public class ChainCheckQueueOneCoreTests
{
    /// <summary>A synchronization context that runs whatever is posted to it immediately, in place.</summary>
    private sealed class RunsAtOnce : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            var before = Current;
            SetSynchronizationContext(this);
            try { d(state); }
            finally { SetSynchronizationContext(before); }
        }
    }

    /// <summary>Runs <paramref name="body"/> so that every queued continuation runs at once; fails if it has not come back in a minute.</summary>
    private static async Task WithChecksThatFinishFirstAsync(Func<Task> body)
    {
        var run = Task.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new RunsAtOnce());
            return body();
        });
        var first = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(60)));
        Assert.True(first == run, "the queue did not settle within a minute");
        await run;
    }

    private static ChainCheckQueue.Item Counted(string key, bool ok, Action onRun, long priority = 0) =>
        new(key, _ => { onRun(); return Task.FromResult(new ChainCheckQueue.Outcome(ok, ok ? 1 : 0, ok ? null : "no proof")); }, priority);

    [Fact]
    public Task A_failed_claim_is_checked_again_after_its_back_off() => WithChecksThatFinishFirstAsync(async () =>
    {
        var now = new DateTime(2026, 11, 6, 0, 0, 0, DateTimeKind.Utc);
        using var q = new ChainCheckQueue { Pace = TimeSpan.Zero, Clock = () => now };
        var runs = 0;
        var item = Counted("a", ok: false, () => Interlocked.Increment(ref runs));

        await q.EnsureAsync([item], 5, TimeSpan.FromSeconds(5));
        Assert.Equal(1, runs);
        Assert.Equal(ChainCheckState.Unverified, q.StateOf("a"));

        now += TimeSpan.FromSeconds(10);
        await q.EnsureAsync([item], 5, TimeSpan.FromSeconds(5));
        Assert.Equal(2, runs);   // not the first answer handed back again

        now += TimeSpan.FromSeconds(20);
        Assert.False((await q.CheckNowAsync(item)).Ok);
        Assert.Equal(3, runs);
    });

    [Fact]
    public Task The_queue_comes_to_rest_with_every_claim_checked_once() => WithChecksThatFinishFirstAsync(async () =>
    {
        using var q = new ChainCheckQueue { Pace = TimeSpan.Zero };
        var runs = 0;
        var items = Enumerable.Range(0, 10)
            .Select(i => Counted("coin-" + i, ok: true, () => Interlocked.Increment(ref runs), priority: i)).ToList();

        // Six inside the read, four left to the background worker: the shape of the read that hung.
        await q.EnsureAsync(items, 6, TimeSpan.FromSeconds(5));
        await q.WhenIdleAsync();

        Assert.Equal(10, runs);
        Assert.All(items, i => Assert.Equal(ChainCheckState.Verified, q.StateOf(i.Key)));
    });

    [Fact]
    public Task A_claim_that_failed_and_then_holds_is_verified_at_the_next_look() => WithChecksThatFinishFirstAsync(async () =>
    {
        var now = new DateTime(2026, 11, 6, 0, 0, 0, DateTimeKind.Utc);
        using var q = new ChainCheckQueue { Pace = TimeSpan.Zero, Clock = () => now };
        var proofIsThere = false;
        var item = new ChainCheckQueue.Item("coin", _ => Task.FromResult(new ChainCheckQueue.Outcome(proofIsThere, 5, proofIsThere ? null : "no proof")));

        await q.EnsureAsync([item], 5, TimeSpan.FromSeconds(5));
        Assert.Equal(ChainCheckState.Unverified, q.StateOf("coin"));

        // The proof arrives; after the back-off the coin must count. Before the fix it stayed unverified for the session.
        proofIsThere = true;
        now += TimeSpan.FromSeconds(10);
        await q.EnsureAsync([item], 5, TimeSpan.FromSeconds(5));

        Assert.Equal(ChainCheckState.Verified, q.StateOf("coin"));
        Assert.True(q.TryGetVerified("coin", out var value) && value == 5);
    });

    [Fact]
    public async Task A_check_asked_for_twice_at_once_runs_once_and_both_get_its_answer()
    {
        using var q = new ChainCheckQueue { Pace = TimeSpan.Zero };
        var runs = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new ChainCheckQueue.Item("a", async _ =>
        {
            Interlocked.Increment(ref runs);
            await release.Task;
            return new ChainCheckQueue.Outcome(true, 7, null);
        });

        var (first, second) = (q.CheckNowAsync(item), q.CheckNowAsync(item));
        release.SetResult();

        Assert.Equal(new ChainCheckQueue.Outcome(true, 7, null), await first);
        Assert.Equal(new ChainCheckQueue.Outcome(true, 7, null), await second);
        Assert.Equal(1, runs);
        await q.WhenIdleAsync();
    }
}
