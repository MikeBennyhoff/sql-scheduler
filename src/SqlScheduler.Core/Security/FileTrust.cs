using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SqlScheduler.Core.Security;

/// <summary>
/// A job runs whatever its script, interpreter and working folder hold, as the service account. So those must not be
/// changeable by anyone other than administrators and that account.
/// </summary>
[SupportedOSPlatform("windows")]
public static class FileTrust
{
    private const FileSystemRights Change = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete
        | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
    private const FileSystemRights Replace = FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
    // generic write / generic all, which some inherited entries carry instead of the specific bits
    private const int GenericChange = unchecked((int)0x50000000);

    /// <summary>Why one of these files or folders is not safe to run from, or null. Paths that do not exist are skipped.</summary>
    public static string? Problem(params string?[] paths)
    {
        var trusted = TrustedSids();
        foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Path.GetFullPath(p!.Trim().Trim('"'))).Distinct())
        {
            var isFile = File.Exists(path);
            if (!isFile && !Directory.Exists(path)) continue;
            // the item and the folder holding it: nobody else may write there; folders further up: nobody else may rename them away
            var close = isFile ? new[] { path, Path.GetDirectoryName(path)! } : new[] { path };
            foreach (var item in close)
                if (Writer(item, Change, trusted) is { } who) return Message(item, who);
            for (var up = Path.GetDirectoryName(close[^1]); up is not null && Path.GetDirectoryName(up) is not null; up = Path.GetDirectoryName(up))
                if (Writer(up, Replace, trusted) is { } who) return Message(up, who);
        }
        return null;
    }

    private static string Message(string item, string who) =>
        $"'{item}' can be changed by {who}, who could then run code as the service account. Let only administrators and the service account change it (for example move it to a folder with those permissions).";

    private static string? Writer(string path, FileSystemRights rights, HashSet<SecurityIdentifier> trusted)
    {
        FileSystemSecurity security;
        try { security = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return "an unknown account (its permissions cannot be read)"; }

        if (security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && !IsTrusted(owner, trusted)) return Name(owner);
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)) continue;
            if ((rule.FileSystemRights & rights) == 0 && ((int)rule.FileSystemRights & GenericChange) == 0) continue;
            var sid = (SecurityIdentifier)rule.IdentityReference;
            if (!IsTrusted(sid, trusted)) return Name(sid);
        }
        return null;
    }

    private static bool IsTrusted(SecurityIdentifier sid, HashSet<SecurityIdentifier> trusted)
        => trusted.Contains(sid) || (sid.Value.StartsWith("S-1-5-21-") && (sid.Value.EndsWith("-500") || sid.Value.EndsWith("-512") || sid.Value.EndsWith("-519")));

    private static string Name(SecurityIdentifier sid)
    {
        try { return sid.Translate(typeof(NTAccount)).Value; }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException) { return sid.Value; }
    }

    private static HashSet<SecurityIdentifier> TrustedSids()
    {
        var set = new HashSet<SecurityIdentifier>
        {
            new("S-1-5-18"), new("S-1-5-32-544"), new("S-1-3-0"),
            new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464")   // TrustedInstaller
        };
        using (var me = WindowsIdentity.GetCurrent())
            if (me.User is not null) set.Add(me.User);
        set.UnionWith(LocalAdministrators());
        return set;
    }

    // direct members of the local Administrators group, so an administrator's own files are not refused
    private static IEnumerable<SecurityIdentifier> LocalAdministrators()
    {
        var group = new SecurityIdentifier("S-1-5-32-544").Translate(typeof(NTAccount)).Value.Split('\\')[^1];
        var found = new List<SecurityIdentifier>();
        if (NetLocalGroupGetMembers(null, group, 0, out var buffer, -1, out var read, out _, IntPtr.Zero) == 0)
            for (var i = 0; i < read; i++) found.Add(new SecurityIdentifier(Marshal.ReadIntPtr(buffer, i * IntPtr.Size)));
        if (buffer != IntPtr.Zero) NetApiBufferFree(buffer);
        return found;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupGetMembers(string? server, string group, int level, out IntPtr buffer, int preferredMax, out int read, out int total, IntPtr resume);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
}
