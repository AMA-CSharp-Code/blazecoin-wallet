using Android.OS;
using Android.Provider;
using BlazecoinWallet.Lite;

namespace BlazecoinWallet.App.Droid;

/// <summary>
/// Time since the phone started, sleep included (<c>SystemClock.elapsedRealtime</c>). It goes on
/// while the app is closed and does not follow the date and time settings. The run is named after
/// Android's own count of starts, so a reading from before a restart is recognised as such; a phone
/// that will not give that count falls back to counting from the start of the app.
/// </summary>
public sealed class DroidElapsedClock : IElapsedClock
{
    private readonly ProcessElapsedClock _fallback = new();
    private readonly string? _boot = ReadBoot();

    public ElapsedReading Read() => _boot == null
        ? _fallback.Read()
        : new ElapsedReading(_boot, TimeSpan.FromMilliseconds(SystemClock.ElapsedRealtime()));

    private static string? ReadBoot()
    {
        try
        {
            var count = Settings.Global.GetInt(Android.App.Application.Context.ContentResolver, Settings.Global.BootCount, 0);
            return count > 0 ? $"boot-{count}" : null;
        }
        catch (Exception) { return null; }
    }
}
