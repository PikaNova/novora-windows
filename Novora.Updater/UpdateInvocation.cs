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
    string? AttemptRoot = null,
    string? Version = null,
    string? InstallKind = null,
    bool Silent = false,
    bool OfflineRepair = false,
    bool OfflineUninstall = false,
    string? DesktopPath = null,
    string? StartupPath = null,
    bool PurgeData = false,
    bool InstallComponents = false,
    string? ComponentPackageRoot = null,
    bool InstallReleaseComponent = false,
    string? ReleaseComponent = null,
    string? ComponentArtifactPath = null,
    int? ComponentParentProcessId = null,
    string? ComponentTargetVersion = null,
    string? ComponentChannel = null,
    bool FinalizeInitializedInstall = false,
    bool FinalizeClientLaunch = false,
    bool AutomaticRecovery = false)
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
        if (args.Length > 0 && args[0] == "--install-release-component")
            return ParseReleaseComponentInstall(args);
        if (args.Length > 0 && args[0] is "--offline-full-install" or "--finalize-initialized-install" or "--finalize-client-launch")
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
        if (args.Length is not (3 or 5) || args[1] != "--component-package-root" || string.IsNullOrWhiteSpace(args[2]) ||
            args.Length == 5 && args[3] != "--attempt-id")
            throw new ArgumentException("组件更新参数无效；用法：--install-components --component-package-root <dir> [--attempt-id <guid>]。");
        var attempt = args.Length == 5 ? args[4] : null;
        if (attempt is not null && (!Guid.TryParseExact(attempt, "D", out var id) || id == Guid.Empty))
            throw new ArgumentException("组件更新 attempt ID 无效。");
        return new(false, false, false, false, null, null, attempt, "offline", null, null, null, null,
            InstallComponents: true, ComponentPackageRoot: Path.GetFullPath(args[2]));
    }
    private static UpdateInvocation ParseReleaseComponentInstall(string[] args)
    {
        if ((args.Length - 1) % 2 != 0) throw new ArgumentException("在线组件更新参数无效。");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i += 2)
            if (!values.TryAdd(args[i], args[i + 1])) throw new ArgumentException("在线组件更新参数重复。");
        if (values.Keys.Any(key => key is not ("--component" or "--artifact" or "--channel" or "--parent-pid" or "--version" or "--attempt-id")))
            throw new ArgumentException("在线组件更新参数无效。");
        string Required(string key) => values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new ArgumentException("在线组件更新缺少参数：" + key);
        var component = Required("--component");
        var channel = Required("--channel");
        var targetVersion = Required("--version");
        var attempt = values.TryGetValue("--attempt-id", out var attemptValue) && !string.IsNullOrWhiteSpace(attemptValue) ? attemptValue : null;
        if (attempt is not null && (!Guid.TryParseExact(attempt, "D", out var attemptId) || attemptId == Guid.Empty))
            throw new ArgumentException("组件更新 attempt ID 无效。");
        if (!System.Text.RegularExpressions.Regex.IsMatch(targetVersion, @"^\d+\.\d+\.\d+$"))
            throw new ArgumentException("在线组件目标版本无效。");
        var artifact = values.TryGetValue("--artifact", out var artifactValue) && !string.IsNullOrWhiteSpace(artifactValue)
            ? Path.GetFullPath(artifactValue) : null;
        int? parentPid = null;
        if (values.TryGetValue("--parent-pid", out var rawPid))
        {
            if (!int.TryParse(rawPid, out var pid) || pid <= 0) throw new ArgumentException("在线组件更新父进程参数无效。");
            parentPid = pid;
        }
        if (component is not ("control-center" or "launcher" or "service-host" or "updater" or "node-runtime") ||
            channel is not ("stable" or "beta") || component != "node-runtime" && artifact is null ||
            (component is "control-center" or "launcher") && parentPid is null)
            throw new ArgumentException("在线组件更新参数无效或缺少控制中心进程 PID。");
        return new(false, false, false, false, null, null, attempt, "offline", null, null, null, null,
            InstallReleaseComponent: true, ReleaseComponent: component, ComponentArtifactPath: artifact,
            ComponentParentProcessId: parentPid, ComponentTargetVersion: targetVersion, ComponentChannel: channel);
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
        var automatic = values.Remove("--automatic-recovery", out var automaticValue);
        if (automatic && automaticValue != "true") throw new ArgumentException("自动恢复参数无效。");
        string Required(string name) => values.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new ArgumentException("离线修复缺少参数：" + name);
        var installRoot = Path.GetFullPath(Required("--install-root"));
        var dataRoot = Path.GetFullPath(Required("--data-root"));
        var attemptRoot = AttemptDirectory.Validate(dataRoot, RequiredAttemptDirectory(values, "离线修复"));
        var version = Required("--version");
        var attemptId = values.GetValueOrDefault("--attempt-id");
        if (values.Keys.Any(x => x is not ("--install-root" or "--data-root" or "--attempt-dir" or "--staging-root" or "--version" or "--attempt-id")) ||
            (attemptId is not null && (!Guid.TryParseExact(attemptId, "D", out var parsedAttemptId) || parsedAttemptId == Guid.Empty)) ||
            !System.Text.RegularExpressions.Regex.IsMatch(version, @"^\d+\.\d+\.\d+$"))
            throw new ArgumentException("离线修复参数无效。");
        return new(false, false, false, false, null, null, attemptId, "offline", null, null, null, null,
            false, installRoot, dataRoot, attemptRoot, version, null, silent, true, AutomaticRecovery: automatic);
    }
    private static UpdateInvocation ParseOfflineUninstall(string[] args)
    {
        if (args.Length is 3 or 5 && args[1] == "--attempt-dir")
        {
            int? parent = null;
            if (args.Length == 5)
            {
                if (args[3] != "--parent-pid" || !int.TryParse(args[4], out var pid) || pid <= 0) throw new ArgumentException("卸载父进程参数无效。");
                parent = pid;
            }
            var request = UninstallRequest.Read(args[2]);
            return new(false, false, false, false, null, null, request.AttemptId.ToString("D"), "offline", parent, null, null, null,
                InstallRoot: request.InstallRoot, DataRoot: request.DataRoot, AttemptRoot: Path.GetFullPath(args[2]),
                Silent: request.Silent, OfflineUninstall: true, DesktopPath: request.DesktopPath,
                StartupPath: request.StartupPath, PurgeData: request.PurgeData);
        }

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
        var automatic = values.Remove("--automatic-recovery", out var automaticValue);
        if (automatic && automaticValue != "true") throw new ArgumentException("自动恢复参数无效。");
        string Required(string name) => values.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new ArgumentException("离线完整安装缺少参数：" + name);
        var installRoot = Path.GetFullPath(Required("--install-root"));
        var dataRoot = Path.GetFullPath(Required("--data-root"));
        var attemptRoot = AttemptDirectory.Validate(dataRoot, RequiredAttemptDirectory(values, "离线完整安装"));
        var version = Required("--version");
        var kind = Required("--install-kind");
        var finalize = args[0] == "--finalize-initialized-install";
        var finalizeClientLaunch = args[0] == "--finalize-client-launch";
        if (automatic && (finalize || finalizeClientLaunch)) throw new ArgumentException("自动恢复仅用于离线完整安装或修复。");
        var attemptId = Required("--attempt-id");
        if (values.Keys.Any(x => x is not ("--install-root" or "--data-root" or "--attempt-dir" or "--staging-root" or "--version" or "--install-kind" or "--attempt-id")) ||
            !Guid.TryParseExact(attemptId, "D", out var parsedAttemptId) || parsedAttemptId == Guid.Empty ||
            !System.Text.RegularExpressions.Regex.IsMatch(version, @"^\d+\.\d+\.\d+$") || kind is not ("fresh" or "existing") || finalize && kind != "fresh" || finalizeClientLaunch && kind != "existing" || finalize && finalizeClientLaunch)
            throw new ArgumentException("离线完整安装参数无效。");
        return new(false, false, false, false, null, null, parsedAttemptId.ToString("D"), "offline", null, null, null, null,
            true, installRoot, dataRoot, attemptRoot, version, kind, silent, FinalizeInitializedInstall: finalize, FinalizeClientLaunch: finalizeClientLaunch, AutomaticRecovery: automatic);
    }

    private static string RequiredAttemptDirectory(IReadOnlyDictionary<string, string> values, string operation)
    {
        var hasAttempt = values.TryGetValue("--attempt-dir", out var attempt) && !string.IsNullOrWhiteSpace(attempt);
        var hasLegacy = values.TryGetValue("--staging-root", out var legacy) && !string.IsNullOrWhiteSpace(legacy);
        if (hasAttempt == hasLegacy) throw new ArgumentException(operation + "必须且只能指定一个 attempt 目录。");
        return Path.GetFullPath(hasAttempt ? attempt! : legacy!);
    }
}
