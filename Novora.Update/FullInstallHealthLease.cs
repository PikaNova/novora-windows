using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Novora.Update;

/// <summary>Allows the service to start for pre-commit health verification while the installer owns the lease.</summary>
[SupportedOSPlatform("windows")]
public static class FullInstallHealthLease
{
    private static string Name(Guid id) => @"Global\Novora.InstallHealth-" + id.ToString("D");

    public static EventWaitHandle Create(Guid id)
    {
        var security = new EventWaitHandleSecurity();
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(sid, null),
                EventWaitHandleRights.FullControl, AccessControlType.Allow));
        using var identity = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new EventWaitHandleAccessRule(identity.User!,
            EventWaitHandleRights.Synchronize, AccessControlType.Allow));
        security.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null),
            EventWaitHandleRights.Synchronize, AccessControlType.Allow));
        var lease = EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, Name(id), out var created, security);
        if (created) return lease;
        lease.Dispose();
        throw new InvalidOperationException("完整安装健康验证授权已被占用。");
    }

    public static bool Exists(Guid id)
    {
        if (id == Guid.Empty || !EventWaitHandleAcl.TryOpenExisting(Name(id), EventWaitHandleRights.Synchronize, out var lease))
            return false;
        lease!.Dispose();
        return true;
    }
}