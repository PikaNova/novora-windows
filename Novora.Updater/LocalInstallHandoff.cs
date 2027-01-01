using Novora.MaintenanceCore;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Novora.Updater;

/// <summary>Machine-local authority created by elevated Setup, separate from the publisher's payload signature.</summary>
internal sealed class LocalInstallHandoff
{
    internal const string FileName = "install-handoff.json";
    private const int StructuralRights = MaintenancePathSecurity.StructuralRights;
    private const int WriteRights = MaintenancePathSecurity.WriteRights;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly string buildId;
    private readonly string manifestSha256;

    public string BundleRoot { get; }
    internal PayloadManifestIdentity Identity => new(buildId, manifestSha256);
    internal DateTimeOffset ConfirmedAt { get; }
    internal string ConfirmationMode { get; }
    internal string ConfirmationSource { get; }

    private LocalInstallHandoff(string bundleRoot, string buildId, string manifestSha256, DateTimeOffset confirmedAt, string confirmationMode, string confirmationSource)
    {
        BundleRoot = bundleRoot;
        this.buildId = buildId;
        this.manifestSha256 = manifestSha256;
        ConfirmedAt = confirmedAt;
        ConfirmationMode = confirmationMode;
        ConfirmationSource = confirmationSource;
    }

    public static LocalInstallHandoff Read(UpdateInvocation invocation)
    {
        if (!invocation.OfflineFullInstall && !invocation.OfflineRepair)
            throw new ArgumentException("只有完整安装和离线修复使用安装交接记录。", nameof(invocation));
        return Read(invocation.InstallRoot!, invocation.DataRoot!, invocation.AttemptRoot!, invocation.Version!,
            invocation.AttemptId, invocation.OfflineRepair ? null : invocation.InstallKind, invocation.OfflineRepair, invocation.Silent);
    }

    public static LocalInstallHandoff ReadForFullInstallUi(FullInstallWindowOptions options) =>
        Read(options.InstallRoot!, options.DataRoot!, options.AttemptRoot!, options.TargetVersion!,
            options.AttemptId, options.InstallKind, repair: false, options.Silent);

    private static LocalInstallHandoff Read(string installRoot, string dataRoot, string attemptRoot,
        string version, string? attemptId, string? installKind, bool repair, bool silent)
    {
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
        var attempt = AttemptDirectory.Validate(data, attemptRoot);
        var bundle = attempt + "-bundle";
        MaintenancePathSecurity.ValidateDirectoryTree(data);
        CheckDirectory(new(Path.Combine(data, "Updates")), WriteRights, requireProtected: true);
        CheckDirectory(new(attempt), WriteRights, requireProtected: true);
        CheckDirectory(new(bundle), -1, requireProtected: true);

        var file = new FileInfo(Path.Combine(bundle, FileName));
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("缺少有效的本机安装交接记录；请从完整安装器重新启动。");
        CheckAcl(file.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner),
            -1, allowTrustedInstaller: false, requireProtected: true);

        return ReadRecord(Novora.Update.UpdatePackage.ReadBounded(file.FullName, 16 * 1024), bundle,
            installRoot, data, attempt, version, attemptId, installKind, repair, silent);
    }

    internal static LocalInstallHandoff ReadRecord(byte[] utf8Json, string bundleRoot, string installRoot,
        string dataRoot, string attemptRoot, string version, string? attemptId, string? installKind, bool repair, bool silent)
    {
        var record = JsonSerializer.Deserialize<HandoffRecord>(utf8Json, JsonOptions);
        if (record is null || record.Format != 1 ||
            !Guid.TryParseExact(attemptId, "D", out var id) || id == Guid.Empty || record.AttemptId != id ||
            !SamePath(record.InstallRoot, installRoot) || !SamePath(record.DataRoot, dataRoot) ||
            !SamePath(record.AttemptRoot, attemptRoot) || record.Version != version ||
            record.Operation != (repair ? "repair" : "full-install") ||
            record.InstallKind != installKind || record.Silent != silent ||
            record.BuildId is null || !Regex.IsMatch(record.BuildId, @"\A[a-f0-9]{12}\z") ||
            record.ManifestSha256 is null || !Regex.IsMatch(record.ManifestSha256, @"\A[a-f0-9]{64}\z") ||
            record.ConfirmationMode != (silent ? "silent" : "interactive") ||
            record.ConfirmationSource != (silent ? "silent-policy" : "setup-install-action") ||
            record.ConfirmedAt is null || !DateTimeOffset.TryParse(record.ConfirmedAt, out var confirmedAt))
            throw new InvalidDataException("本机安装交接记录与实际安装参数不匹配；请从完整安装器重新启动。");

        return new(bundleRoot, record.BuildId, record.ManifestSha256, confirmedAt, record.ConfirmationMode, record.ConfirmationSource!);
    }

    public void VerifyPayload(PayloadManifestIdentity payload)
    {
        if (payload.BuildId != buildId || !string.Equals(payload.ManifestSha256, manifestSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安装交接记录与已校验的安装载荷不匹配。");
    }

    private static bool SamePath(string? actual, string expected) =>
        string.Equals(actual, Path.TrimEndingDirectorySeparator(Path.GetFullPath(expected)), StringComparison.OrdinalIgnoreCase);

    private static void CheckDirectory(DirectoryInfo path, int rights, bool allowTrustedInstaller = false, bool requireProtected = false)
    {
        if (!path.Exists || (path.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("安装交接路径包含缺失目录或重解析点：" + path.FullName);
        CheckAcl(path.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner),
            rights, allowTrustedInstaller, requireProtected);
    }

    internal static void CheckAcl(FileSystemSecurity security, int rights, bool allowTrustedInstaller, bool requireProtected) =>
        MaintenancePathSecurity.ValidateAcl(security, rights, allowTrustedInstaller, requireProtected);

    private sealed record HandoffRecord(
        int Format, Guid AttemptId, string? InstallRoot, string? DataRoot, string? AttemptRoot, string? Version,
        string? Operation, string? InstallKind, bool? Silent, string? BuildId, string? ManifestSha256,
        string? ConfirmedAt, string? ConfirmationMode, string? ConfirmationSource);
}
