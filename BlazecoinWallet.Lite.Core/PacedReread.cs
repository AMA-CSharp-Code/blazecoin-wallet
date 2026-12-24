using BlazecoinWallet.Lite.Data;

namespace BlazecoinWallet.Lite;

/// <summary>
/// Goes back for the addresses a read could not reach, and only those, at a pace the source can
/// bear (second review of 2026-12-23). A gateway allows a wallet 240 reads a minute and answers
/// the rest "slow down"; a wallet of 150 addresses spends most of that on one read, so the read
/// the user is waiting on for "send everything" often came back short, was refused, and was
/// tried again by hand — all of it, at once, against the same allowance.
/// <list type="bullet">
/// <item><b>Told to slow down, it waits</b> — as long as the source says (Retry-After), or by its
/// own steps when the source does not say, which add up to just over the gateway's one-minute
/// window. Then it asks again for the addresses still unread, and stops asking the moment it is
/// told to slow down again: the rest would be refused too.</item>
/// <item><b>An address that failed for another reason is asked once more, at once.</b> A dropped
/// connection often answers the second time; if it does not, waiting is not known to help.</item>
/// <item><b>It ends.</b> A handful of rounds and a little over a minute of waiting in all, and the
/// caller's cancellation ends it sooner. What is still unread then is reported as unread.</item>
/// </list>
/// </summary>
internal sealed class PacedReread
{
    /// <summary>How long each round waits when the source said "slow down" and not for how long:
    /// 62 s in all, past the end of any one-minute window.</summary>
    public static readonly IReadOnlyList<TimeSpan> Steps =
        [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(32)];

    /// <summary>The most it waits in all, whatever the source asks for.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(75);

    /// <summary>Added to a wait the source named, so the next ask lands after its window turns, not on the edge.</summary>
    public static readonly TimeSpan Margin = TimeSpan.FromSeconds(1);

    /// <summary>How a wait is served; a test hands in its own clock.</summary>
    public Func<TimeSpan, CancellationToken, Task> Pause { get; set; } = Task.Delay;

    /// <summary>Asks again for every address in <paramref name="listings"/> that was not answered,
    /// replacing its entry when it is.</summary>
    public async Task RunAsync(Dictionary<string, UtxoLookup> listings,
        Func<string, CancellationToken, Task<UtxoLookup>> lookUp, CancellationToken ct)
    {
        var waited = TimeSpan.Zero;
        var askedAtOnce = false;
        for (var round = 0; ; round++)
        {
            var unread = listings.Where(l => !l.Value.Answered).Select(l => l.Key).ToList();
            if (unread.Count == 0) return;

            if (unread.Any(address => listings[address].SlowDown))
            {
                if (round >= Steps.Count) return;
                // The longest the source asked for; its own step when it named none.
                var told = unread.Max(address => listings[address].RetryAfter);
                var wait = told is { } asked ? asked + Margin : Steps[round];
                if (waited + wait > Patience) return;
                await Pause(wait, ct);
                waited += wait;
            }
            else if (askedAtOnce) return;
            else askedAtOnce = true;

            foreach (var address in unread)
            {
                ct.ThrowIfCancellationRequested();
                var listing = listings[address] = await lookUp(address, ct);
                if (listing.SlowDown) break;   // the rest would be refused as well: stop asking
            }
        }
    }
}
