namespace BlazecoinWallet.Lite;

/// <summary>
/// The one policy for guessing at the wallet's secrets: <see cref="MaxMisses"/> misses buy a
/// wait (audit round-3 C2: PBKDF2 blunts offline brute force, this bounds guessing online). One
/// instance per head, shared by the app-lock PIN gate and the phrase's second look (audit
/// 2026-11-09) — the reveal used to keep its own count, which reset on every visit to the page and
/// did nothing where the wallet could not lock.
/// <para>The wait GROWS with every wait earned in a row (<see cref="Lockouts"/>: 30 s, 1 min,
/// 5 min, 15 min, then 1 hour each time) and the count is kept in an
/// <see cref="IAttemptLimiterState"/>, so it survives a restart where the head stores it
/// (bug-bounty report 2026-11-18: a flat 30 s wait held only in memory let a 4-digit PIN be tried
/// through in under 17 hours, less with restarts). With the schedule, the whole 4-digit space
/// takes about 83 days of unattended trying. A right answer clears everything.</para>
/// <para>The wait is served in time that has really passed (<see cref="IElapsedClock"/>), not by the
/// date the device shows: setting the clock forward used to end it at once (bug-bounty report
/// 2026-12-19). When the counter starts over (the phone was restarted; on a head without a
/// counter of its own, the app was), nobody can say how long that took, so what was left at the
/// last look is served from there.</para>
/// <para><b>What this is not</b> (stated after a bug-bounty report, 2026-11-30): a defence against
/// someone who can read or change this app's storage. The count is a plain entry, and deleting it
/// starts the count again. That is left as it is on purpose, because nothing kept on the device
/// can do better: the PIN's salt and hash sit in the same storage, so whoever can delete the
/// count can copy those and try all 10,000 four-digit PINs away from the app in seconds, with no
/// limiter in the way; and whoever can delete the count can delete a seal or a "there was a
/// count" marker beside it. A key derived from the wallet cannot seal it either, since the count
/// has to be read while the wallet is still locked. The limit bounds guessing THROUGH THE APP'S
/// OWN SCREEN: a person holding an unlocked phone, or sitting at an open browser tab. Against
/// access to the storage itself, the protection is the device's own (a locked phone, the
/// platform keystore, a separate OS account), and on the web the wallet password, which
/// encrypts the seed with a slow key derivation and is what a PIN never was.</para>
/// </summary>
public sealed class AttemptLimiter : IForgottenWithWallet
{
    /// <summary>A forgotten wallet's guessing count goes with it: the next wallet starts with a clean one.</summary>
    public void ForgetWithWallet() => Reset();

    public const int MaxMisses = 5;
    /// <summary>The first wait.</summary>
    public static readonly TimeSpan Lockout = TimeSpan.FromSeconds(30);
    /// <summary>The wait for the first, second, ... trip in a row; the last one repeats.</summary>
    public static readonly IReadOnlyList<TimeSpan> Lockouts =
    [
        Lockout, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1),
    ];
    /// <summary>What the first trip says (later ones say their own length: <see cref="TripMessage"/>).</summary>
    public const string TrippedMessage = "Too many attempts — locked for 30 seconds.";

    private readonly object _gate = new();
    private readonly IAttemptLimiterState _store;
    private readonly IElapsedClock _clock;

    public AttemptLimiter(IAttemptLimiterState? store = null, IElapsedClock? clock = null)
    {
        _store = store ?? new InMemoryAttemptLimiterState();
        _clock = clock ?? new ProcessElapsedClock();
        // A wait left over from an earlier run goes on from now, not from the next try.
        _ = Wait;
    }

    /// <summary>The wait for the <paramref name="trip"/>-th trip in a row (1-based).</summary>
    public static TimeSpan LockoutFor(int trip) => Lockouts[Math.Clamp(trip, 1, Lockouts.Count) - 1];

    /// <summary>The wait still to be served, or null when a try is allowed. Asking also notes how
    /// much has been served, so that much is kept if the counter starts over.</summary>
    public TimeSpan? Wait
    {
        get
        {
            lock (_gate)
            {
                var s = _store.Load();
                if (s.WaitLeft <= TimeSpan.Zero) return null;
                var now = _clock.Read();
                var served = now.Run == s.MeasuredAt.Run ? now.Elapsed - s.MeasuredAt.Elapsed : TimeSpan.Zero;
                var left = served > TimeSpan.Zero ? s.WaitLeft - served : s.WaitLeft;
                if (left < TimeSpan.Zero) left = TimeSpan.Zero;
                _store.Save(s with { WaitLeft = left, MeasuredAt = now });
                return left > TimeSpan.Zero ? left : null;
            }
        }
    }

    public static string WaitMessage(TimeSpan wait) => wait.TotalSeconds < 90
        ? $"Too many attempts — wait {(int)wait.TotalSeconds + 1}s."
        : $"Too many attempts — wait {(int)Math.Ceiling(wait.TotalMinutes)} min.";

    /// <summary>What to say when <see cref="Miss"/> has just returned true.</summary>
    public string TripMessage
    {
        get
        {
            int trips;
            lock (_gate) trips = _store.Load().Trips;
            if (trips <= 1) return TrippedMessage;
            var wait = LockoutFor(trips);
            return wait.TotalMinutes < 60
                ? $"Too many attempts — locked for {(int)wait.TotalMinutes} minute{(wait.TotalMinutes >= 2 ? "s" : "")}."
                : "Too many attempts — locked for 1 hour.";
        }
    }

    /// <summary>Records a miss. True when it was one too many: the wait has started.</summary>
    public bool Miss()
    {
        lock (_gate)
        {
            var s = _store.Load();
            var misses = s.Misses + 1;
            if (misses < MaxMisses)
            {
                _store.Save(s with { Misses = misses });
                return false;
            }
            var trips = s.Trips + 1;
            _store.Save(new AttemptState(0, trips, LockoutFor(trips), _clock.Read()));
            return true;
        }
    }

    /// <summary>A right answer: the count and the growing wait start over.</summary>
    public void Reset()
    {
        lock (_gate) _store.Save(AttemptState.None);
    }
}
