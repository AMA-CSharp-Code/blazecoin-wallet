using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Blazecoin.AtomicSwap;

/// <summary>
/// Puts a finished file in place of another so that the change itself survives a power cut.
/// Flushing the new file's bytes is not enough: the rename that makes it the current file is a
/// change to the folder, and an operating system may keep that in memory for seconds. A journal
/// entry lost that way after a funding transaction was sent would send the tool back a step.
/// Windows: the move is asked to be written through before it returns, and a failure is an error.
/// Elsewhere: the move, then the folder is flushed; that flush is best effort (some file systems
/// do not offer it), which is the most a rename can be given there.
/// </summary>
public static class DurableFile
{
    private const uint ReplaceExisting = 0x1, WriteThrough = 0x8;

    public static void Replace(string newFile, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!MoveFileEx(Path.GetFullPath(newFile), Path.GetFullPath(target), ReplaceExisting | WriteThrough))
                throw new IOException($"Could not put {Path.GetFileName(target)} in place: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");
            return;
        }

        File.Move(newFile, target, overwrite: true);
        FlushFolder(Path.GetDirectoryName(Path.GetFullPath(target))!);
    }

    private static void FlushFolder(string folder)
    {
        try
        {
            var handle = open(folder, 0 /* O_RDONLY */);
            if (handle < 0) return;
            try { fsync(handle); }
            finally { close(handle); }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existing, string replacement, uint flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", SetLastError = true)]
    private static extern int fsync(int handle);
    [DllImport("libc", SetLastError = true)]
    private static extern int close(int handle);
}
