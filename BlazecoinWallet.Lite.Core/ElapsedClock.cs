using System.Diagnostics;

namespace BlazecoinWallet.Lite;

/// <summary>A point on a counter that only runs forward.</summary>
/// <param name="Run">Which run of the counter this is. Two readings can be subtracted only when
/// they come from the same run; a counter that starts over has a new name.</param>
/// <param name="Elapsed">How long that run has lasted.</param>
public readonly record struct ElapsedReading(string Run, TimeSpan Elapsed);

/// <summary>
/// Time that has really passed, as opposed to the date and time the device shows. The person
/// holding a phone can set its clock to anything (bug-bounty report 2026-12-19), so a wait they
/// must serve is measured on this and never on <see cref="DateTime.UtcNow"/>.
/// </summary>
public interface IElapsedClock
{
    ElapsedReading Read();
}

/// <summary>The default: counts from the start of this process, under a name of its own, so a
/// reading kept from an earlier start is never mistaken for one of this run. A head whose platform
/// counts across app restarts registers its own before <c>AddLiteWallet</c>.</summary>
public sealed class ProcessElapsedClock : IElapsedClock
{
    private readonly string _run = Guid.NewGuid().ToString("N");
    private readonly long _start = Stopwatch.GetTimestamp();

    public ElapsedReading Read() => new(_run, Stopwatch.GetElapsedTime(_start));
}
