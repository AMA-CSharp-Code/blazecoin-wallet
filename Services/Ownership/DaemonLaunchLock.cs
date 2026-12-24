namespace BlazecoinWallet.Maui.Services.Ownership;

/// <summary>Makes "look at the port, then launch a node and record it" one step across the
/// windows of one user (review of 2026-12-23: two windows opened within a couple of seconds both
/// looked, both found nothing, and both launched). One lock per port.</summary>
public interface IDaemonLaunchLock
{
    /// <summary>Waits for the lock of <paramref name="port"/> and returns it; disposing it lets
    /// the next window in. Null when it could not be had in time (or there is nowhere to keep
    /// one): the caller then goes on without it, as it would have before there was a lock.</summary>
    Task<IDisposable?> AcquireAsync(int port);
}

/// <summary>A file beside the owner records, held open for exclusive use. The operating system
/// drops the hold when the process that has it ends, however it ends, so a window that crashed
/// in the middle of launching blocks nobody. A window that is merely slow is waited for, but
/// not for ever.</summary>
public sealed class FileDaemonLaunchLock(string? directory, TimeSpan? wait = null) : IDaemonLaunchLock
{
    /// <summary>Long enough for another window's whole look and launch (a few seconds).</summary>
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(50);
    private readonly TimeSpan _wait = wait ?? DefaultWait;

    public async Task<IDisposable?> AcquireAsync(int port)
    {
        if (directory is null) return null;
        string file;
        try
        {
            DaemonOwnerRecordStore.EnsureDirectory(directory);
            file = Path.Combine(directory, $"node-owner-{port}.lock");
        }
        catch
        {
            return null;
        }

        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (waited.Elapsed < _wait)
            {
                await Task.Delay(Pause);   // another window has it: it is looking or launching
            }
            catch
            {
                return null;
            }
        }
    }
}
