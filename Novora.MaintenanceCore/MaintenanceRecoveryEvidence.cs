using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;

namespace Novora.MaintenanceCore;

[SupportedOSPlatform("windows")]
public static class MaintenanceRecoveryEvidence
{
    public static void Validate(MaintenanceJournal journal)
    {
        var launch = journal.Recovery ?? throw new InvalidDataException("事务未记录可恢复的宿主。");
        var cp = journal.Checkpoint ?? throw new InvalidDataException("事务缺少恢复身份。");
        MaintenanceRecoveryTask.ValidateLaunch(launch);
        if (!SamePath(launch.RecoveryExecutable, Path.Combine(cp.AttemptRoot, "NovoraRecovery.exe")) ||
            !SamePath(launch.HostExecutable, Path.Combine(cp.AttemptRoot, "updater", "NovoraUpdater.exe")))
            throw new InvalidDataException("恢复宿主与事务 attempt 不匹配。");
        if (launch.Arguments.FirstOrDefault() is not ("--offline-full-install" or "--offline-repair")) return;
        if (!SamePath(launch.BundleRoot, cp.AttemptRoot + "-bundle")) throw new InvalidDataException("安装恢复解压目录不匹配。");
        MaintenancePathSecurity.ValidateDirectoryTree(cp.AttemptRoot, requireProtectedLeaf: true);
        var handoffPath = Path.Combine(launch.BundleRoot!, "install-handoff.json");
        MaintenancePathSecurity.ValidateFile(handoffPath, requireProtected: true);
        using var handoff = JsonDocument.Parse(ReadBounded(handoffPath));
        ValidateHandoff(journal, handoff.RootElement);

        var manifestPath = Path.Combine(cp.AttemptRoot, "payload-hashes.json");
        MaintenancePathSecurity.ValidateFile(manifestPath);
        var bytes = ReadBounded(manifestPath);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(cp.ManifestSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("恢复载荷清单与原事务不匹配。");
        using var manifest = JsonDocument.Parse(bytes);
        var root = manifest.RootElement;
        if (root.GetProperty("targetProduct").GetString() != "PikaNova/Novora" || root.GetProperty("version").GetString() != journal.TargetVersion ||
            root.GetProperty("buildId").GetString() != cp.BuildId) throw new InvalidDataException("恢复载荷构建身份无效。");
        var entry = root.GetProperty("files").EnumerateArray().Single(item =>
            string.Equals(item.GetProperty("path").GetString()?.Replace('\\', '/'), "updater/NovoraUpdater.exe", StringComparison.OrdinalIgnoreCase));
        using var host = File.OpenRead(launch.HostExecutable);
        if (!Convert.ToHexString(SHA256.HashData(host)).Equals(entry.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("恢复宿主与原安装载荷不匹配。");
    }

    public static void ValidateHandoff(MaintenanceJournal journal, JsonElement record)
    {
        var launch = journal.Recovery ?? throw new InvalidDataException("缺少恢复宿主。");
        var cp = journal.Checkpoint ?? throw new InvalidDataException("缺少恢复身份。");
        var mode = launch.Arguments.FirstOrDefault();
        if (mode is not ("--offline-full-install" or "--offline-repair")) throw new InvalidDataException("不是安装恢复命令。");
        string? Argument(string name)
        {
            var index = Array.IndexOf(launch.Arguments, name);
            return index >= 0 && index + 1 < launch.Arguments.Length ? launch.Arguments[index + 1] : null;
        }
        if (Argument("--automatic-recovery") != "true" || Argument("--attempt-id") != cp.AttemptId ||
            Argument("--version") != journal.TargetVersion || !SamePath(Argument("--attempt-dir"), cp.AttemptRoot) ||
            !SamePath(Argument("--install-root"), cp.InstallRoot) || !SamePath(Argument("--data-root"), cp.DataRoot))
            throw new InvalidDataException("恢复命令与原事务身份不匹配。");
        if (!SamePath(Path.GetDirectoryName(cp.AttemptRoot), Path.Combine(cp.DataRoot, "Updates")) ||
            !SamePath(launch.BundleRoot, cp.AttemptRoot + "-bundle"))
            throw new InvalidDataException("安装恢复目录与原事务不匹配。");
        string? Value(string name) => record.GetProperty(name).GetString();
        var repair = mode == "--offline-repair";
        var kind = Argument("--install-kind");
        if (!repair && kind is not ("fresh" or "existing")) throw new InvalidDataException("恢复命令缺少原安装类型。");
        var silent = Argument("--silent") == "true";
        if (Argument("--silent") is not (null or "true")) throw new InvalidDataException("恢复命令的确认方式无效。");
        if (record.GetProperty("format").GetInt32() != 1 || Value("attemptId") != cp.AttemptId ||
            !SamePath(Value("attemptRoot"), cp.AttemptRoot) || !SamePath(Value("installRoot"), cp.InstallRoot) ||
            !SamePath(Value("dataRoot"), cp.DataRoot) || Value("version") != journal.TargetVersion ||
            Value("buildId") != cp.BuildId || Value("manifestSha256") != cp.ManifestSha256 ||
            Value("operation") != (repair ? "repair" : "full-install") ||
            Value("installKind") != (repair ? null : kind) ||
            record.GetProperty("silent").GetBoolean() != silent || Value("confirmationMode") != (silent ? "silent" : "interactive") ||
            Value("confirmationSource") != (silent ? "silent-policy" : "setup-install-action") ||
            !DateTimeOffset.TryParse(Value("confirmedAt"), out _))
            throw new InvalidDataException("恢复交接与原安装身份或确认方式不匹配。");

    }

    private static byte[] ReadBounded(string file)
    {
        if (new FileInfo(file).Length > 16 * 1024 * 1024) throw new InvalidDataException("恢复记录超过允许大小。");
        return File.ReadAllBytes(file);
    }
    private static bool SamePath(string? actual, string expected) => actual is not null &&
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(actual)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(expected)), StringComparison.OrdinalIgnoreCase);
}
