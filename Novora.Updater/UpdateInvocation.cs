namespace Novora.Updater;

public sealed record UpdateInvocation(
    bool Recover,
    bool RecoverClient,
    bool Client,
    bool ApplicationFast,
    string? Directory,
    string? InstallationId,
    string? AttemptId,
    string? Source,
    int? ParentProcessId,
    string? RestartLauncher,
    string? RestartTray,
    string? ClientAcknowledgment,
    bool OfflineFullInstall = false,
    string? InstallRoot = null,
    string? DataRoot = null,
    string? StagingRoot = null,
    string? Version = null,
    string? InstallKind = null,
    bool Silent = false,
    bool OfflineRepair = false,
    bool OfflineUninstall = false,
    string? DesktopPath = null,
    string? StartupPath = null,
    bool PurgeData = false,
    bool InstallComponents = false,
    string? ComponentPackageRoot = null)
{
    public static string? TryGetAttemptId(string[] args)
    {
        for (var i = 1; i + 1 < args.Length; i++)
            if (args[i] == "--attempt-id" && Guid.TryParseExact(args[i + 1], "D", out var id)) return id.ToString();
        return null;
    }

    public static UpdateInvocation Parse(string[] args)
    {
        if (args.Length > 0 && args[0] == "--install-components")
            return ParseComponentInstall(args);
        if (args.Length > 0 && args[0] == "--offline-full-install")
            return ParseOfflineFullInstall(args);
        if (args.Length > 0 && args[0] == "--offline-repair")
            return ParseOfflineRepair(args);

        if (args.Length > 0 && args[0] == "--offline-uninstall")
            return ParseOfflineUninstall(args);
        var recover = args.Length > 0 && args[0] == "--recover";
        var recoverClient = args.Length > 0 && args[0] == "--recover-client";
        var client = args.Length > 0 && args[0] == "--install-client";
        var applicationFast = args.Length > 0 && args[0] == "--application-fast-worker";
        var offset = recover || recoverClient ? 1 : 2;
        if (args.Length < offset || (!recover && !recoverClient && !client && !applicationFast && args[0] != "--install") || (args.Length - offset) % 2 != 0)
            throw new ArgumentException("更新程序参数无效。");
        string? installation = null, attempt = null, source = null, launcher = null, tray = null, acknowledgment = null; int? parent = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = offset; i < args.Length; i += 2)
        {
            if (!seen.Add(args[i])) throw new ArgumentException("更新程序参数重复。");
            switch (args[i])
            {
                case "--installation-id": installation = args[i + 1]; break;
                case "--attempt-id": attempt = args[i + 1]; break;
                case "--source": source = args[i + 1]; break;
                case "--parent-pid": if (!int.TryParse(args[i + 1], out var pid) || pid <= 0) throw new ArgumentException("更新程序参数无效。"); parent = pid; break;
                case "--restart-launcher": launcher = Path.GetFullPath(args[i + 1]); break;
                case "--restart-tray": tray = Path.GetFullPath(args[i + 1]); break;
                case "--client-ack-file": acknowledgment = Path.GetFullPath(args[i + 1]); break;
                default: throw new ArgumentException("更新程序参数无效。");
            }
        }
        if (installation is not null && (!Guid.TryParseExact(installation, "D", out var installId) || installId == Guid.Empty) ||
            attempt is not null && (!Guid.TryParseExact(attempt, "D", out var attemptId) || attemptId == Guid.Empty) || source is not (null or "author" or "github" or "offline"))
            throw new ArgumentException("更新统计参数无效。");
        if (acknowledgment is not null && (!client || attempt is null || Path.GetFileName(acknowledgment) != $"client-ack-{Guid.Parse(attempt):N}.json"))
            throw new ArgumentException("客户端更新回执参数无效。");
        return new(recover, recoverClient, client, applicationFast, recover || recoverClient ? null : Path.GetFullPath(args[1]), installation, attempt, source, parent, launcher, tray, acknowledgment);
    }

    private static UpdateInvocation ParseComponentInstall(string[] args)
    {
        if (args.Length != 3 || args[1] != "--component-package-root" || string.IsNullOrWhiteSpace(args[2]))
            throw new ArgumentException("组件更新参数无效；用法：--install-components --component-package-root <dir>。");
        return new(false, false, false, false, null, null, null, "offline", null, null, null, null,
            InstallComponents: true, ComponentPackageRoot: Path.GetFullPath(args[2]));
    }
    private static UpdateInvocation ParseOfflineRepair(string[] args)
    {
        if ((args.Length - 1) % 2 != 0) throw new ArgumentException("离线修复参数无效。");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var silent = false;
        for (var i = 1; i < args.Length; i += 2)
        {
            if (args[i] == "--silent")
            {
                if (args[i + 1] != "true" || silent) throw new ArgumentException("离线修复参数无效。");
                silent = true;
                continue;
            }
            if (!values.TryAdd(args[i], args[i + 1])) throw new ArgumentException("离线修复参数重复。");
        }
        string Required(string name) => values.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new ArgumentException("离线修复缺少参数：" + name);
        var installRoot = Path.GetFullPath(Required("--install-root"));
        var dataRoot = Path.GetFullPath(Required("--data-root"));
        var stagingRoot = Path.GetFullPath(Required("--staging-root"));
        var version = Required("--version");
        if (values.Keys.Any(x => x is not ("--install-root" or "--data-root" or "--staging-root" or "--version")) ||
            !System.Text.RegularExpressions.Regex.IsMatch(version, @"^\d+\.\d+\.\d+$"))
            throw new ArgumentException("离线修复参数无效。");
        return new(false, false, false, false, null, null, null, "offline", null, null, null, null,
            false, installRoot, dataRoot, stagingRoot, version, null, silent, true);
    }
    private static UpdateInvocation ParseOfflineUninstall(string[] args)
    {
        if ((args.Length - 1) % 2 != 0) throw new ArgumentException("卸载参数无效。");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var silent = false;
        for (var i = 1; i < args.Length; i += 2)
        {
            if (args[i] == "--silent")
            {
                if (args[i + 1] != "true" || silent) throw new ArgumentException("卸载参数无效。");
                silent = true;
                continue;
            }
            if (!values.TryAdd(args[i], args[i + 1])) throw new ArgumentException("卸载参数重复。");
        }
        string Required(string name) => values.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new ArgumentException("卸载缺少参数：" + name);
        var installRoot = Path.GetFullPath(Required("--install-root"));
        var dataRoot = Path.GetFullPath(Required("--data-root"));
        var desktopPath = Path.GetFullPath(Required("--desktop-path"));
        var startupPath = Path.GetFullPath(Required("--startup-path"));
        var purgeData = values.TryGetValue("--purge-data", out var purgeValue) && purgeValue == "true";
        if ((values.ContainsKey("--purge-data") && !purgeData) || values.Keys.Any(x => x is not ("--install-root" or "--data-root" or "--desktop-path" or "--startup-path" or "--purge-data")))
            throw new ArgumentException("卸载参数无效。");
        return new(false, false, false, false, null, null, null, "offline", null, null, null, null,
            InstallRoot: installRoot, DataRoot: dataRoot, Silent: silent, OfflineUninstall: true, DesktopPath: desktopPath, StartupPath: startupPath, PurgeData: purgeData);
    }
    private static UpdateInvocation ParseOfflineFullInstall(string[] args)
    {
        if ((args.Length - 1) % 2 != 0) throw new ArgumentException("离线完整安装参数无效。");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var silent = false;
        for (var i = 1; i < args.Length; i += 2)
        {
            if (args[i] == "--silent")
            {
                if (args[i + 1] != "true" || silent) throw new ArgumentException("离线完整安装参数无效。");
                silent = true;
                continue;
            }
            if (!values.TryAdd(args[i], args[i + 1])) throw new ArgumentException("离线完整安装参数重复。");
        }
        string Required(string name) => values.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new ArgumentException("离线完整安装缺少参数：" + name);
        var installRoot = Path.GetFullPath(Required("--install-root"));
        var dataRoot = Path.GetFullPath(Required("--data-root"));
        var stagingRoot = Path.GetFullPath(Required("--staging-root"));
        var version = Required("--version");
        var kind = Required("--install-kind");
        if (values.Keys.Any(x => x is not ("--install-root" or "--data-root" or "--staging-root" or "--version" or "--install-kind")) ||
            !System.Text.RegularExpressions.Regex.IsMatch(version, @"^\d+\.\d+\.\d+$") || kind is not ("fresh" or "existing"))
            throw new ArgumentException("离线完整安装参数无效。");
        return new(false, false, false, false, null, null, null, "offline", null, null, null, null,
            true, installRoot, dataRoot, stagingRoot, version, kind, silent);
    }
}
