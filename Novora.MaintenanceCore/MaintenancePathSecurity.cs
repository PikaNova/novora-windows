using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;

namespace Novora.MaintenanceCore;

/// <summary>Shared local handoff trust boundary. A protected leaf cannot compensate for a replaceable parent.</summary>
[SupportedOSPlatform("windows")]
public static class MaintenancePathSecurity
{
    private const string SystemSid = "S-1-5-18";
    private const string AdministratorsSid = "S-1-5-32-544";
    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    public const int StructuralRights = (int)(FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership) | 0x10000000;
    public const int WriteRights = StructuralRights | (int)FileSystemRights.Write | 0x40000000;

    public static void ValidateDirectoryTree(string path, bool requireProtectedLeaf = false)
        => ValidateDirectoryTreeCore(path, requireProtectedLeaf, WriteRights);

    private static void ValidateDirectoryTreeCore(string path, bool requireProtectedLeaf, int leafRights)
    {
        var leaf = new DirectoryInfo(Path.GetFullPath(path));
        var chain = new Stack<DirectoryInfo>();
        for (var item = leaf; item is not null; item = item.Parent) chain.Push(item);
        foreach (var item in chain)
        {
            if (!item.Exists || item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("维护路径包含缺失目录或重解析点：" + item.FullName);
            var isLeaf = string.Equals(item.FullName, leaf.FullName, StringComparison.OrdinalIgnoreCase);
            try
            {
                ValidateAcl(item.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner),
                    isLeaf && requireProtectedLeaf ? -1 : isLeaf ? leafRights : StructuralRights,
                    allowTrustedInstaller: !isLeaf, requireProtected: isLeaf && requireProtectedLeaf);
            }
            catch (UnauthorizedAccessException error)
            {
                throw new UnauthorizedAccessException(error.Message + " 路径：" + item.FullName, error);
            }
        }
    }

    public static void ValidateFile(string path, bool requireProtected = false)
    {
        var file = new FileInfo(Path.GetFullPath(path));
        ValidateDirectoryTree(file.DirectoryName!);
        if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("维护文件缺失或包含重解析点：" + file.FullName);
        try
        {
            ValidateAcl(file.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner),
                requireProtected ? -1 : WriteRights, allowTrustedInstaller: false, requireProtected);
        }
        catch (UnauthorizedAccessException error)
        {
            throw new UnauthorizedAccessException(error.Message + " 路径：" + file.FullName, error);
        }
    }

    public static void ProtectNewDirectory(string path)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(path));
        ValidateDirectoryTreeCore(directory.Parent!.FullName, false, StructuralRights);
        if (!directory.Exists)
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(new SecurityIdentifier(AdministratorsSid));
            foreach (var sid in new[] { SystemSid, AdministratorsSid })
                security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            directory.Create(security);
        }
        ValidateDirectoryTree(directory.FullName, requireProtectedLeaf: true);
    }

    public static void ValidateAcl(FileSystemSecurity security, int rights, bool allowTrustedInstaller, bool requireProtected)
    {
        var raw = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        bool Trusted(string? sid) => sid is SystemSid or AdministratorsSid || (allowTrustedInstaller && sid == TrustedInstallerSid);
        if (!Trusted(raw.Owner?.Value) || raw.DiscretionaryAcl is null || (requireProtected && !security.AreAccessRulesProtected))
            throw new UnauthorizedAccessException("维护交接路径的所有者或权限不受信任。");
        foreach (GenericAce ace in raw.DiscretionaryAcl)
        {
            if (ace is not CommonAce { IsCallback: false } access || access.AceType is not (AceType.AccessAllowed or AceType.AccessDenied))
                throw new UnauthorizedAccessException("维护交接路径包含无法验证的权限规则。");
            if (access.AceType == AceType.AccessAllowed && (requireProtected || (access.AceFlags & AceFlags.InheritOnly) == 0) &&
                !Trusted(access.SecurityIdentifier.Value) && (access.AccessMask & rights) != 0)
                throw new UnauthorizedAccessException("非管理员可修改或替换维护交接路径。");
        }
    }
}
