using System.Diagnostics;

namespace BlazecoinWallet.Maui.Services.Ownership;

/// <summary>What the operating system says about a running process. A field it would not give
/// (another user's process, a platform that cannot say) is null.</summary>
public sealed record ProcessFacts(int Pid, DateTime? StartedUtc, string? ImagePath, Func<bool> IsAlive);

/// <summary>Looks a process up by id. Behind an interface because what can be read differs by
/// platform, and so the adoption rules can be tested without real processes.</summary>
public interface IProcessInspector
{
    /// <summary>The process with this id, or null when no such process is running.</summary>
    ProcessFacts? Find(int pid);
}

public sealed class SystemProcessInspector : IProcessInspector
{
    public ProcessFacts? Find(int pid)
    {
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return null; }                       // not running
        catch { return new ProcessFacts(pid, null, null, () => false); }  // there, but closed to us

        try { if (process.HasExited) return null; }
        catch { /* cannot tell: the facts below will be missing too, and missing facts are refused */ }

        DateTime? started = null;
        string? image = null;
        try { started = process.StartTime.ToUniversalTime(); } catch { /* not readable */ }
        try { image = process.MainModule?.FileName; } catch { /* not readable */ }
        // The Process object is kept (not disposed): it is what "still alive" is asked of, and
        // while it is open the id cannot come to mean another process.
        return new ProcessFacts(pid, started, image, () => StillRunning(process));
    }

    private static bool StillRunning(Process process)
    {
        try { return !process.HasExited; }
        catch { return false; }   // cannot tell is not "alive"
    }
}
