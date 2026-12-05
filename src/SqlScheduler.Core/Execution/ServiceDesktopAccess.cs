using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SqlScheduler.Core.Execution;

/// <summary>
/// WHY: a service has its own hidden window station and desktop that only its own account may use. A program started as
/// another user inherits them and dies at start-up with 0xC0000142 unless that user is allowed in first.
/// Only this service's own station and desktop are changed; the change lasts as long as the service's logon.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ServiceDesktopAccess
{
    private const int WindowStationAll = 0x000F037F;
    private const int DesktopAll = 0x000F01FF;
    private static readonly object Gate = new();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetProcessWindowStation();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetThreadDesktop(uint threadId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    public static void Allow(SecurityIdentifier user)
    {
        lock (Gate)   // read, change, write: two tests at once must not undo each other
        {
            Add(GetProcessWindowStation(), user, WindowStationAll);
            Add(GetThreadDesktop(GetCurrentThreadId()), user, DesktopAll);
        }
    }

    private static void Add(IntPtr handle, SecurityIdentifier user, int rights)
    {
        if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        using var borrowed = new BorrowedHandle(handle);
        var security = new WindowObjectSecurity(borrowed);
        security.Allow(borrowed, user, rights);
    }

    // the station and desktop handles belong to the process: never close them
    private sealed class BorrowedHandle : SafeHandle
    {
        public BorrowedHandle(IntPtr existing) : base(IntPtr.Zero, ownsHandle: false) => SetHandle(existing);
        public override bool IsInvalid => handle == IntPtr.Zero;
        protected override bool ReleaseHandle() => true;
    }

    private sealed class Rule(IdentityReference identity, int mask)
        : AccessRule(identity, mask, false, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow);

    private sealed class WindowObjectSecurity(SafeHandle handle)
        : NativeObjectSecurity(false, ResourceType.WindowObject, handle, AccessControlSections.Access)
    {
        public void Allow(SafeHandle target, SecurityIdentifier user, int rights)
        {
            AddAccessRule(new Rule(user, rights));
            Persist(target, AccessControlSections.Access);
        }

        public override Type AccessRightType => typeof(int);
        public override Type AccessRuleType => typeof(Rule);
        public override Type AuditRuleType => typeof(AuditRule);

        public override AccessRule AccessRuleFactory(IdentityReference identity, int mask, bool inherited, InheritanceFlags inheritance,
            PropagationFlags propagation, AccessControlType type) => new Rule(identity, mask);

        public override AuditRule AuditRuleFactory(IdentityReference identity, int mask, bool inherited, InheritanceFlags inheritance,
            PropagationFlags propagation, AuditFlags flags) => throw new NotSupportedException();
    }
}
