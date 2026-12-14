using System.Security.AccessControl;
using System.Security.Principal;

namespace Blazecoin.AtomicSwap;

/// <summary>
/// A folder for the current user alone, for files that hold private keys. Windows: the folder is
/// created with its own access list (the user, and the system account that backup tools run as),
/// taking nothing from the folder above, so a path under C:\ is not readable by every account on
/// the machine. Elsewhere: owner-only modes on the folder and on each file. A folder that is
/// already there is not changed: its owner may have set it up on purpose.
/// </summary>
public static class PrivateFolder
{
    /// <summary>Creates the folder as private if it is not there. Returns true when it created it.</summary>
    public static bool Create(string folder)
    {
        if (Directory.Exists(folder)) return false;

        if (OperatingSystem.IsWindows())
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(folder));
            if (parent is { Length: > 0 }) Directory.CreateDirectory(parent);
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags ToAll = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, ToAll, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, ToAll, PropagationFlags.None, AccessControlType.Allow));
            security.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return true;
    }

    /// <summary>A new file for writing; owner-only where the folder's access list does not already say so.</summary>
    public static FileStream CreateFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    /// <summary>
    /// Who besides the user, the system and the administrators can read the folder, by name; empty
    /// when nobody else can. Windows only: elsewhere the answer is always empty and the modes speak.
    /// </summary>
    public static IReadOnlyList<string> OtherReaders(string folder)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(folder)) return [];
        var me = WindowsIdentity.GetCurrent().User!;
        var trusted = new[] { me, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), new SecurityIdentifier(WellKnownSidType.CreatorOwnerSid, null) };
        var others = new List<string>();
        foreach (FileSystemAccessRule rule in new DirectoryInfo(folder).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || (rule.FileSystemRights & FileSystemRights.ReadData) == 0) continue;
            var sid = (SecurityIdentifier)rule.IdentityReference;
            if (trusted.Contains(sid)) continue;
            string name;
            try { name = sid.Translate(typeof(NTAccount)).Value; } catch (IdentityNotMappedException) { name = sid.Value; }
            if (!others.Contains(name)) others.Add(name);
        }
        return others;
    }
}
