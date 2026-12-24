using System.Globalization;

namespace BlazecoinWallet.Lite;

/// <summary>What the guessing limit remembers between tries.</summary>
/// <param name="Misses">Misses since the last wait (or the last right answer).</param>
/// <param name="Trips">Waits earned in a row with no right answer in between.</param>
/// <param name="WaitLeft">What was still to be served of the current wait at <paramref name="MeasuredAt"/>.</param>
/// <param name="MeasuredAt">When that was measured, on an <see cref="IElapsedClock"/>.</param>
public sealed record AttemptState(int Misses, int Trips, TimeSpan WaitLeft, ElapsedReading MeasuredAt)
{
    public static readonly AttemptState None = new(0, 0, TimeSpan.Zero, new ElapsedReading(string.Empty, TimeSpan.Zero));

    private const string Version = "2";

    /// <summary>The one text form every head stores (each used to write its own copy of it).</summary>
    public string ToText() => string.Join('|', Version,
        Misses.ToString(CultureInfo.InvariantCulture), Trips.ToString(CultureInfo.InvariantCulture),
        WaitLeft.Ticks.ToString(CultureInfo.InvariantCulture),
        MeasuredAt.Run, MeasuredAt.Elapsed.Ticks.ToString(CultureInfo.InvariantCulture));

    /// <summary>Reads <see cref="ToText"/>; anything unreadable is the empty state. The form up to
    /// lite 1.3.11, "misses|trips|locked-until ticks", is still read: what it has left by
    /// <paramref name="utcNow"/> is carried over, and from the first save on no date is involved.</summary>
    public static AttemptState Parse(string? text, DateTime utcNow)
    {
        var p = (text ?? string.Empty).Split('|');
        if (p.Length == 6 && p[0] == Version && Count(p[1], out var misses) && Count(p[2], out var trips)
            && Ticks(p[3], out var left) && Ticks(p[5], out var at))
            return new AttemptState(misses, trips, Limit(left, trips), new ElapsedReading(p[4], at));

        if (p.Length == 3 && Count(p[0], out misses) && Count(p[1], out trips) && Ticks(p[2], out var until))
            return new AttemptState(misses, trips, Limit(until - TimeSpan.FromTicks(utcNow.Ticks), trips), None.MeasuredAt);

        return None;
    }

    // Never below nothing, never above what that many trips earn.
    private static TimeSpan Limit(TimeSpan left, int trips)
    {
        var most = trips == 0 ? TimeSpan.Zero : AttemptLimiter.LockoutFor(trips);
        return left <= TimeSpan.Zero ? TimeSpan.Zero : left > most ? most : left;
    }

    private static bool Count(string s, out int n) => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out n);

    private static bool Ticks(string s, out TimeSpan t)
    {
        var ok = long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks);
        t = TimeSpan.FromTicks(ticks);
        return ok;
    }
}

/// <summary>Where the guessing limit keeps its count. A head with durable storage registers one
/// that survives a restart of the app, so closing and reopening it does not buy fresh tries.</summary>
public interface IAttemptLimiterState
{
    AttemptState Load();
    void Save(AttemptState state);
}

/// <summary>Process-lifetime state: the default, and what the tests use.</summary>
public sealed class InMemoryAttemptLimiterState : IAttemptLimiterState
{
    private AttemptState _state = AttemptState.None;
    public AttemptState Load() => _state;
    public void Save(AttemptState state) => _state = state;
}
