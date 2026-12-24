namespace BlazecoinWallet.Lite.Tests;

/// <summary>Elapsed time a test moves by hand. <see cref="Restart"/> starts the counter over under a
/// new name, as a phone restart (or, on a head without its own counter, an app restart) does.</summary>
internal sealed class FakeElapsedClock : IElapsedClock
{
    private int _run = 1;
    private TimeSpan _elapsed = TimeSpan.FromHours(5);

    public ElapsedReading Read() => new($"run-{_run}", _elapsed);
    public void Pass(TimeSpan time) => _elapsed += time;
    public void Restart(TimeSpan? already = null) { _run++; _elapsed = already ?? TimeSpan.Zero; }
}
