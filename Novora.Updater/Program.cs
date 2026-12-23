using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using Novora.Update;
using Novora.Updater;
using Novora.MaintenanceCore;

var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Novora");
if (args.Length == 1 && args[0].Equals("--self-health", StringComparison.OrdinalIgnoreCase)) return 0;
if (args.Length > 0 && args[0].Equals("--client-ui", StringComparison.OrdinalIgnoreCase))
    return ClientUpdateWindow.Run(root, args[1..]);
if (args.Length > 0 && args[0].Equals("--application-ui", StringComparison.OrdinalIgnoreCase))
    return ClientUpdateWindow.Run(root, args[1..], clientMode: false);
if (args.Length > 0 && args[0].Equals("--component-ui", StringComparison.OrdinalIgnoreCase))
    return RunComponentUpdateUi(root, args[1..]);
if (args.Length > 0 && args[0].Equals("--full-install-ui", StringComparison.OrdinalIgnoreCase))
    return FullInstallWindow.Run(FullInstallWindowOptions.Parse(args[1..]));

UpdateTelemetry? telemetry = null;
UpdateInvocation? invocation = null;
try
{
    if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) throw new UnauthorizedAccessException("更新需要管理员权限。");
    invocation = UpdateInvocation.Parse(args);

    var progress = new FileProgress(Path.Combine(root, "updater", "progress.json"), invocation.AttemptId);
    if (invocation.OfflineFullInstall || invocation.OfflineRepair || invocation.OfflineUninstall)
    {
        var maintenanceDataRoot = invocation.DataRoot ?? data;
        var purgeJournalPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Novora-uninstall-transaction.json");
        var sharedJournalPath = Path.Combine(maintenanceDataRoot, "config", "maintenance-transaction.json");
        if (invocation.OfflineUninstall)
        {
            var pendingFullDelete = new MaintenanceCoordinator(purgeJournalPath).ReadJournal();
            if (MaintenanceCoordinator.NeedsRecovery(pendingFullDelete) && !invocation.PurgeData)
                throw new InvalidOperationException("上次卸载已选择完整删除但尚未完成；请再次选择删除数据以继续。");
            if (invocation.PurgeData)
            {
                var pendingShared = new MaintenanceCoordinator(sharedJournalPath).ReadJournal();
                if (MaintenanceCoordinator.NeedsRecovery(pendingShared)) throw new MaintenanceRecoveryRequiredException(pendingShared!);
            }
        }
        var journalPath = invocation is { OfflineUninstall: true, PurgeData: true }
            ? purgeJournalPath
            : sharedJournalPath;
        var installCoordinator = new MaintenanceCoordinator(journalPath);
        if (invocation.OfflineRepair)
        {
            var repairMarker = Path.Combine(maintenanceDataRoot, "config", "windows-install-repair.json");
            var previous = installCoordinator.ReadJournal();
            if (MaintenanceCoordinator.NeedsRecovery(previous) && previous?.PlanId != "program-repair")
                throw new MaintenanceRecoveryRequiredException(previous!);
            if (MaintenanceCoordinator.NeedsRecovery(previous) || File.Exists(repairMarker))
            {
                var recovery = new MaintenancePlan("program-repair-recovery", invocation.Version,
                    [ new MaintenanceStage("rollback-interrupted-repair", async _ =>
                    {
                        if (File.Exists(repairMarker)) await RollbackOfflineRepairAsync(invocation);
                    }) ], IsRecovery: true);
                var recovered = installCoordinator.RunAsync(recovery).GetAwaiter().GetResult();
                if (recovered.Status != MaintenanceStatus.Succeeded)
                    throw new InvalidOperationException(recovered.RecoveryFailure ?? recovered.Failure ?? "上次修复的中断恢复未完成。");
            }
        }
        if (invocation.OfflineFullInstall)
        {
            var previous = installCoordinator.ReadJournal();
            if (MaintenanceCoordinator.NeedsRecovery(previous))
            {
                var expectedPlanId = "full-install-" + invocation.InstallKind;
                if (previous?.PlanId != expectedPlanId || previous.TargetVersion != invocation.Version)
                    throw new MaintenanceRecoveryRequiredException(previous!);
                var recovery = new MaintenancePlan(expectedPlanId, invocation.Version,
                    [ new MaintenanceStage("recover-and-resume-full-install", async _ =>
                    {
                        if (invocation.InstallKind == "existing") await RollbackOfflineFullInstallAsync(invocation);
                        RunOfflineFullInstall(invocation);
                    }) ], IsRecovery: true);
                var recovered = installCoordinator.RunAsync(recovery).GetAwaiter().GetResult();
                if (recovered.Status != MaintenanceStatus.Succeeded)
                    throw new InvalidOperationException(recovered.RecoveryFailure ?? recovered.Failure ?? "完整安装中断恢复未完成。");
                WriteOfflineResult(invocation, "full-install");
                return 0;
            }
        }
        if (invocation.OfflineUninstall)
        {
            var previous = installCoordinator.ReadJournal();
            var uninstallPlanId = invocation.PurgeData ? "uninstall-full-delete" : "uninstall-preserve-data";
            MaintenanceJournal resultJournal;
            if (MaintenanceCoordinator.NeedsRecovery(previous))
            {
                if (previous?.PlanId != uninstallPlanId) throw new MaintenanceRecoveryRequiredException(previous!);
                var resume = new MaintenancePlan(uninstallPlanId, null,
                    [ new MaintenanceStage("resume-uninstall", _ => RunOfflineUninstallAsync(invocation)) ], IsRecovery: true);
                resultJournal = installCoordinator.RunAsync(resume).GetAwaiter().GetResult();
            }
            else
            {
                var uninstall = new MaintenancePlan(uninstallPlanId, null,
                    [ new MaintenanceStage("stop-services-and-remove-registration", _ => RunOfflineUninstallAsync(invocation)) ]);
                resultJournal = installCoordinator.RunAsync(uninstall).GetAwaiter().GetResult();
            }
            if (resultJournal.Status != MaintenanceStatus.Succeeded)
                throw new InvalidOperationException(resultJournal.RecoveryFailure ?? resultJournal.Failure ?? "卸载未完成。可重新运行卸载以继续处理。");
            if (invocation.PurgeData) File.Delete(purgeJournalPath);
            WriteOfflineResult(invocation, uninstallPlanId);
            return 0;
        }
        var plan = invocation.OfflineRepair
            ? new MaintenancePlan("program-repair", invocation.Version,
                [ new MaintenanceStage("repair-managed-files", _ => RunOfflineRepairAsync(invocation), _ => RollbackOfflineRepairAsync(invocation)) ])
            : new MaintenancePlan("full-install-" + invocation.InstallKind, invocation.Version,
                [ new MaintenanceStage("deploy-full-install", _ => { RunOfflineFullInstall(invocation); return Task.CompletedTask; }, _ => RollbackOfflineFullInstallAsync(invocation)) ]);
        var installJournal = installCoordinator.RunAsync(plan).GetAwaiter().GetResult();
        if (installJournal.Status != MaintenanceStatus.Succeeded)
            throw new InvalidOperationException(installJournal.RecoveryFailure is null ? installJournal.Failure ?? "完整安装事务失败。" : $"{installJournal.Failure} 自动恢复未完成：{installJournal.RecoveryFailure}");
        WriteOfflineResult(invocation, invocation.OfflineRepair ? "repair" : "full-install");
        return 0;
    }

    var trust = JsonSerializer.Deserialize<UpdateTrust>(File.ReadAllText(Path.Combine(root, "updater", "trust.json")), UpdatePackage.Json)
        ?? throw new InvalidDataException("缺少可信发布配置。");
    // Never inherit another UAC account's consent or installation identifier.
    if (invocation.InstallationId is not null)
        telemetry = new UpdateTelemetry(trust, optedInInstallationId: invocation.InstallationId,
            stateDirectory: Path.Combine(root, "updater", "telemetry", invocation.InstallationId));
    await RecoverPendingComponentUpdateAsync(root, data, progress);
    if (invocation.InstallComponents)
    {
        await InstallComponentsAsync(root, data, invocation.ComponentPackageRoot!, trust, progress);
        WriteComponentResult(root, "component-update", invocation.AttemptId);
        return 0;
    }
    if (invocation.InstallReleaseComponent)
    {
        var transactionId = await InstallReleaseComponentAsync(root, data, invocation, trust, progress);
        WriteComponentResult(root, invocation.ReleaseComponent == "node-runtime" ? NodeRuntimeOnlineUpdate.PlanId : "windows-component-update", invocation.AttemptId, transactionId);
        return 0;
    }
    if (invocation.RecoverClient)
    {
        var clientRecovery = new MaintenanceCoordinator(Path.Combine(data, "config", "maintenance-transaction.json"));
        var pending = clientRecovery.ReadJournal();
        if (MaintenanceCoordinator.NeedsRecovery(pending) && pending!.PlanId is not ("client-update" or "client-recovery"))
            throw new MaintenanceRecoveryRequiredException(pending);
        var journal = clientRecovery.RunAsync(new MaintenancePlan("client-recovery", null,
        [ new MaintenanceStage("recover-client", _ => RecoverClientUpdateAsync(root, progress, invocation.ParentProcessId, invocation.AttemptId)) ], IsRecovery: true, RecoverablePlanIds: new[] { "client-update", "client-recovery" })).GetAwaiter().GetResult();
        if (journal.Status != MaintenanceStatus.Succeeded) throw new RepairRequiredException(journal.RecoveryFailure ?? journal.Failure ?? "客户端恢复未完成。");
    }
    else if (invocation.Client)
    {
        var clientUpdate = new MaintenanceCoordinator(Path.Combine(data, "config", "maintenance-transaction.json"));
        var journal = clientUpdate.RunAsync(new MaintenancePlan("client-update", null,
        [ new MaintenanceStage("apply-client-update", _ => new ClientUpdateEngine(root, progress).ApplyAsync(invocation.Directory!, trust, invocation.RestartLauncher, invocation.RestartTray, invocation.ParentProcessId, invocation.AttemptId, invocation.ClientAcknowledgment, CancellationToken.None), _ => RecoverClientUpdateAsync(root, progress, invocation.ParentProcessId, invocation.AttemptId)) ])).GetAwaiter().GetResult();
        if (journal.Status != MaintenanceStatus.Succeeded) throw new RepairRequiredException(journal.RecoveryFailure ?? journal.Failure ?? "客户端更新未完成。");
    }
    else if (invocation.Recover)
    {
        var recoveryCoordinator = new MaintenanceCoordinator(Path.Combine(data, "config", "maintenance-transaction.json"));
        var pending = recoveryCoordinator.ReadJournal();
        if (MaintenanceCoordinator.NeedsRecovery(pending) && pending!.PlanId is not ("application-fast" or "application-full" or "application-recovery"))
            throw new MaintenanceRecoveryRequiredException(pending);
        var recoveryJournal = recoveryCoordinator.RunAsync(new MaintenancePlan("application-recovery", null,
        [ new MaintenanceStage("recover-application", _ => new UpdateEngine(root, new WindowsPlatform(root, data, progress), progress, telemetry).RecoverAsync()) ], IsRecovery: true, RecoverablePlanIds: new[] { "application-fast", "application-full", "application-recovery" })).GetAwaiter().GetResult();
        if (recoveryJournal.Status != MaintenanceStatus.Succeeded) throw new RepairRequiredException(recoveryJournal.RecoveryFailure ?? recoveryJournal.Failure ?? "应用恢复未完成。");
    }
    else if (invocation.ApplicationFast)
    {
        var updateCoordinator = new MaintenanceCoordinator(Path.Combine(data, "config", "maintenance-transaction.json"));
        var updateJournal = updateCoordinator.RunAsync(new MaintenancePlan("application-fast", null,
        [ new MaintenanceStage("apply-application-fast", _ => new UpdateEngine(root, new WindowsPlatform(root, data, progress), progress, telemetry)
            .InstallApplicationFastAsync(invocation.Directory!, trust, CancellationToken.None, invocation.AttemptId, invocation.Source), _ => RecoverApplicationUpdateAsync(root, data, progress, telemetry, invocation.AttemptId)) ])).GetAwaiter().GetResult();
        if (updateJournal.Status != MaintenanceStatus.Succeeded) throw new RepairRequiredException(updateJournal.RecoveryFailure ?? updateJournal.Failure ?? "应用更新未完成。");
    }
    else
    {
        var updateCoordinator = new MaintenanceCoordinator(Path.Combine(data, "config", "maintenance-transaction.json"));
        var updateJournal = updateCoordinator.RunAsync(new MaintenancePlan("application-full", null,
        [ new MaintenanceStage("apply-application-update", _ => new UpdateEngine(root, new WindowsPlatform(root, data, progress), progress, telemetry)
            .InstallAsync(invocation.Directory!, trust, CancellationToken.None, invocation.AttemptId, invocation.Source), _ => RecoverApplicationUpdateAsync(root, data, progress, telemetry, invocation.AttemptId)) ])).GetAwaiter().GetResult();
        if (updateJournal.Status != MaintenanceStatus.Succeeded) throw new RepairRequiredException(updateJournal.RecoveryFailure ?? updateJournal.Failure ?? "应用更新未完成。");
    }
    return 0;
}
catch (Exception error)
{
    var resultRoot = invocation is { OfflineFullInstall: true } or { OfflineRepair: true } ? invocation.StagingRoot! : invocation is { OfflineUninstall: true } ? invocation.InstallRoot! : root;
    Directory.CreateDirectory(Path.Combine(resultRoot, "updater"));
    // Do not persist SQL output, connection strings, or native command lines.
    UpdatePackage.WriteAtomic(Path.Combine(resultRoot, "updater", "result.json"), new { ok = false, exitCode = ExitCode(error), error = error.Message, time = DateTimeOffset.Now, attemptId = UpdateInvocation.TryGetAttemptId(args) });
    Console.Error.WriteLine(error.Message);
    return ExitCode(error);
}
finally
{
    telemetry?.FlushAsync().GetAwaiter().GetResult();
    telemetry?.Dispose();
}

static int RunComponentUpdateUi(string root, string[] args) => ComponentUpdateUiHost.Run(root, args);
static async Task<string?> InstallReleaseComponentAsync(string root, string data, UpdateInvocation invocation,
    UpdateTrust trust, IProgress<UpdateProgress> progress)
{
    var coordinator = new MaintenanceCoordinator(Path.Combine(data, "config", "maintenance-transaction.json"));
    var component = invocation.ReleaseComponent!;
    if (component == "node-runtime")
    {
        var journal = await NodeRuntimeOnlineUpdate.ApplyOnlineAsync(coordinator, root, data, trust, invocation.ComponentChannel!, progress, invocation.ComponentTargetVersion);
        if (journal.Status != MaintenanceStatus.Succeeded)
            throw new RepairRequiredException(journal.RecoveryFailure ?? journal.Failure ?? "Node.js runtime 更新未完成。");
        return null;
    }
    var platform = new WindowsComponentUpdatePlatform(root, progress, data);
    var engine = new WindowsComponentUpdateEngine(root, platform, platform);
    var target = component == "updater" ? Path.Combine(root, "updater") : root;
    string? transactionId = null;
    var plan = new MaintenancePlan("windows-component-update-" + component, null,
    [ new MaintenanceStage("deploy-" + component, async token =>
    {
        var result = await engine.InstallAsync(component, target, invocation.ComponentArtifactPath!, trust,
            component == "service-host" ? "Novora" : null, invocation.ComponentParentProcessId, token, invocation.ComponentTargetVersion);
        if (result.Status is not ("Succeeded" or "PendingHelper"))
            throw new InvalidOperationException(result.Detail ?? "Windows 管理组件更新未完成。");
        transactionId = result.TransactionId;
    }) ]);
    var completed = await coordinator.RunAsync(plan);
    if (completed.Status != MaintenanceStatus.Succeeded)
        throw new RepairRequiredException(completed.RecoveryFailure ?? completed.Failure ?? "Windows 管理组件更新未完成。");
    return transactionId;
}
static async Task RecoverPendingComponentUpdateAsync(string root, string data, IProgress<UpdateProgress> progress)
{
    var windowsPlatform = new WindowsComponentUpdatePlatform(root, progress, data);
    await new WindowsComponentUpdateEngine(root, windowsPlatform, windowsPlatform).RecoverPendingAsync();
    var coordinator = new MaintenanceCoordinator(Path.Combine(data, "config", "maintenance-transaction.json"));
    var pending = coordinator.ReadJournal();
    if (!MaintenanceCoordinator.NeedsRecovery(pending)) return;

    if (pending!.PlanId.StartsWith("component-update", StringComparison.Ordinal))
    {
        var engine = new ComponentUpdateEngine(root, new WindowsPlatform(root, data, progress), progress);
        var journal = await coordinator.RunAsync(new MaintenancePlan("component-update-recovery", null,
            [ new MaintenanceStage("recover-component-update", _ => engine.RecoverAsync()) ],
            IsRecovery: true, RecoverablePlanIds: [pending.PlanId, "component-update-recovery"]));
        if (journal.Status != MaintenanceStatus.Succeeded)
            throw new RepairRequiredException(journal.RecoveryFailure ?? journal.Failure ?? "Web/API 组件更新恢复未完成。");
        return;
    }

    if (pending.PlanId.StartsWith("windows-component-update-", StringComparison.Ordinal))
    {
        var platform = new WindowsComponentUpdatePlatform(root, progress, data);
        var engine = new WindowsComponentUpdateEngine(root, platform, platform);
        var plan = new MaintenancePlan("windows-component-recovery", null,
            [ new MaintenanceStage("recover-windows-component", _ => engine.RecoverPendingAsync()) ],
            IsRecovery: true, RecoverablePlanIds: [pending.PlanId, "windows-component-recovery"]);
        var journal = await coordinator.RunAsync(plan);
        if (journal.Status != MaintenanceStatus.Succeeded)
            throw new RepairRequiredException(journal.RecoveryFailure ?? journal.Failure ?? "Windows 管理组件恢复未完成。");
        return;
    }

    if (pending.PlanId == "updater-helper-replacement")
    {
        var journalDirectory = Path.Combine(root, "updater", "windows-component-transactions");
        if (!Directory.Exists(journalDirectory)) throw new RepairRequiredException("Updater helper journal 目录不存在；请保留维护日志并手动修复。");
        var updaterJournal = Directory.EnumerateFiles(journalDirectory, "transaction.json", SearchOption.AllDirectories)
            .Select(path => (Path: path, Journal: JsonSerializer.Deserialize<WindowsComponentUpdateJournal>(File.ReadAllText(path), UpdatePackage.Json)))
            .Where(item => item.Journal is { Component: "updater" })
            .OrderByDescending(item => item.Journal!.UpdatedAt)
            .FirstOrDefault();
        if (updaterJournal.Path is null)
            throw new RepairRequiredException("Updater 替换事务没有可恢复的终态 journal；请保留快照并进入维护修复。");
        var recoveryPlan = new MaintenancePlan("updater-helper-replacement-recovery", null,
            [ new MaintenanceStage("confirm-helper-replacement-terminal", _ =>
                WindowsComponentUpdateEngine.RecoverUpdaterHelperJournalAsync(updaterJournal.Path, root)) ],
            IsRecovery: true, RecoverablePlanIds: [pending.PlanId, "updater-helper-replacement-recovery"]);
        var journal = await coordinator.RunAsync(recoveryPlan);
        if (journal.Status != MaintenanceStatus.Succeeded)
            throw new RepairRequiredException(journal.RecoveryFailure ?? journal.Failure ?? "Updater helper 维护恢复未完成。");
        return;
    }

    if (pending.PlanId is NodeRuntimeOnlineUpdate.PlanId or "node-runtime-recovery")
    {
        var journal = await NodeRuntimeOnlineUpdate.RecoverAsync(coordinator, root, data, progress);
        if (journal.Status != MaintenanceStatus.Succeeded)
            throw new RepairRequiredException(journal.RecoveryFailure ?? journal.Failure ?? "Node.js runtime 恢复未完成。");
        return;
    }
}

static async Task InstallComponentsAsync(string root, string data, string packageRoot, UpdateTrust trust, IProgress<UpdateProgress> progress)
{
    if (!Directory.Exists(packageRoot)) throw new DirectoryNotFoundException("组件包目录不存在：" + packageRoot);
    var webApiDirectory = Path.Combine(packageRoot, "web-api");
    var webDirectory = Path.Combine(packageRoot, "web");
    var apiDirectory = Path.Combine(packageRoot, "api");
    var hasWebApi = Directory.Exists(webApiDirectory);
    var hasWeb = Directory.Exists(webDirectory);
    var hasApi = Directory.Exists(apiDirectory);
    if ((hasWebApi && (hasWeb || hasApi)) || (!hasWebApi && !hasWeb && !hasApi))
        throw new InvalidDataException("组件包目录必须包含 web-api，或包含 web/api 组件目录。");

    var engine = new ComponentUpdateEngine(root, new WindowsPlatform(root, data, progress), progress);
    var coordinator = new MaintenanceCoordinator(Path.Combine(data, "config", "maintenance-transaction.json"));
    MaintenanceStage stage;
    if (hasWebApi)
    {
        var package = ReadComponentPackage(webApiDirectory);
        stage = new MaintenanceStage("install-web-api-components",
            _ => engine.InstallWebApiAsync(package, trust, CancellationToken.None),
            _ => engine.RecoverAsync());
    }
    else
    {
        var current = ComponentVersionState.Read(root);
        var webPackage = hasWeb ? ReadComponentPackage(webDirectory) : null;
        var apiPackage = hasApi ? ReadComponentPackage(apiDirectory) : null;
        var webManifest = webPackage is null ? null : ReadComponentManifest(webPackage, trust, current.Web.Version);
        var apiManifest = apiPackage is null ? null : ReadComponentManifest(apiPackage, trust, current.Api.Version);
        var plan = ComponentUpdatePlan.Create(webManifest, apiManifest, current.Web.Version, current.Api.Version);
        stage = new MaintenanceStage("install-web-api-components",
            _ => engine.InstallAsync(plan, webPackage, apiPackage, trust, CancellationToken.None),
            _ => engine.RecoverAsync());
    }

    var journal = await coordinator.RunAsync(new MaintenancePlan("component-update", null, [stage]));
    if (journal.Status != MaintenanceStatus.Succeeded)
        throw new RepairRequiredException(journal.RecoveryFailure ?? journal.Failure ?? "Web/API 组件更新未完成。");
}

static ComponentUpdatePackage ReadComponentPackage(string directory)
{
    var manifestPath = Path.Combine(directory, "release-manifest.json");
    var signaturePath = Path.Combine(directory, "release-manifest.sig");
    var payloadPath = Path.Combine(directory, "payload.zip");
    if (!File.Exists(manifestPath) || !File.Exists(signaturePath) || !File.Exists(payloadPath))
        throw new InvalidDataException("组件目录必须包含 release-manifest.json、release-manifest.sig 和 payload.zip：" + directory);
    return new(manifestPath, signaturePath, payloadPath);
}

static ReleaseManifest ReadComponentManifest(ComponentUpdatePackage package, UpdateTrust trust, string currentVersion)
{
    var manifestBytes = UpdatePackage.ReadBounded(package.ManifestPath, 64 * 1024);
    var signature = UpdatePackage.ReadBounded(package.SignaturePath, 1024);
    return UpdatePackage.VerifyManifest(manifestBytes, signature, trust, currentVersion);
}

static void WriteComponentResult(string root, string operation, string? attemptId, string? transactionId = null) =>
    UpdatePackage.WriteAtomic(Path.Combine(root, "updater", "result.json"),
        new { ok = true, exitCode = 0, operation, attemptId, transactionId, time = DateTimeOffset.Now });
static Task RecoverClientUpdateAsync(string root, IProgress<UpdateProgress> progress, int? parentProcessId, string? attemptId)
{
    var engine = new ClientUpdateEngine(root, progress);
    if (engine.ReadState() is { Phase: "succeeded" } state && SameAttempt(state.AttemptId, attemptId))
        throw new InvalidOperationException("客户端更新已提交，但维护 journal 尚未完成；请重新运行客户端恢复以对齐事务记录。");
    return engine.RecoverAsync(parentProcessId, CancellationToken.None);
}

static Task RecoverApplicationUpdateAsync(string root, string data, IProgress<UpdateProgress> progress, UpdateTelemetry? telemetry, string? attemptId)
{
    var engine = new UpdateEngine(root, new WindowsPlatform(root, data, progress), progress, telemetry);
    var state = engine.ReadState();
    if (state is { Phase: "succeeded" } && SameAttempt(state.AttemptId, attemptId))
        throw new InvalidOperationException("应用更新已提交，但维护 journal 尚未完成；请重新运行应用恢复以对齐事务记录。");
    return state is not null && UpdateEngine.NeedsRecovery(state.Phase) ? engine.RecoverAsync() : Task.CompletedTask;
}

static bool SameAttempt(string? first, string? second) =>
    Guid.TryParse(first, out var firstId) && Guid.TryParse(second, out var secondId) && firstId == secondId;
static void WriteOfflineResult(UpdateInvocation invocation, string operation) =>
    UpdatePackage.WriteAtomic(Path.Combine(invocation.OfflineUninstall ? invocation.InstallRoot! : invocation.StagingRoot!, "updater", "result.json"),
        new { ok = true, exitCode = 0, version = invocation.Version, operation, time = DateTimeOffset.Now, attemptId = invocation.AttemptId });

static async Task RunOfflineUninstallAsync(UpdateInvocation invocation)
{
    var script = Path.Combine(invocation.InstallRoot!, "uninstall.ps1");
    if (!File.Exists(script)) throw new FileNotFoundException("安装目录缺少卸载脚本。", script);
    var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
    var start = new ProcessStartInfo(powershell) { UseShellExecute = false, WorkingDirectory = invocation.InstallRoot! };
    foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-InstallRoot", invocation.InstallRoot!, "-DataRoot", invocation.DataRoot!, "-DesktopPath", invocation.DesktopPath!, "-StartupPath", invocation.StartupPath!, "-LockAlreadyHeld" }) start.ArgumentList.Add(arg);

    if (invocation.PurgeData) start.ArgumentList.Add("-PurgeData");
    using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Novora 卸载脚本。");
    await process.WaitForExitAsync();
    if (process.ExitCode != 0) throw new InvalidOperationException($"卸载脚本失败（退出码 {process.ExitCode}）；请重新运行卸载以继续恢复。");
}
static async Task RunOfflineRepairAsync(UpdateInvocation invocation)
{
    var stageParent = Path.GetFullPath(Path.Combine(invocation.InstallRoot!, ".novora-staging")) + Path.DirectorySeparatorChar;
    if (!Path.GetFullPath(invocation.StagingRoot!).StartsWith(stageParent, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(invocation.StagingRoot!))
        throw new InvalidDataException("修复暂存目录不在受控安装目录内。");
    var script = Path.Combine(invocation.StagingRoot!, "repair-install.ps1");
    if (!File.Exists(script)) throw new FileNotFoundException("完整安装包缺少修复脚本。", script);
    await RunPowerShellAsync(invocation, script, rollback: false);
}

static Task RollbackOfflineRepairAsync(UpdateInvocation invocation) => RunPowerShellAsync(invocation,
    Path.Combine(invocation.StagingRoot!, "repair-install.ps1"), rollback: true);

static async Task RunPowerShellAsync(UpdateInvocation invocation, string script, bool rollback)
{
    if (!File.Exists(script)) throw new FileNotFoundException("修复脚本缺失，无法执行恢复。", script);
    var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
    var start = new ProcessStartInfo(powershell) { UseShellExecute = false, WorkingDirectory = invocation.StagingRoot! };
    foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-InstallRoot", invocation.InstallRoot!, "-DataRoot", invocation.DataRoot!, "-StagingRoot", invocation.StagingRoot!, "-TargetVersion", invocation.Version!, "-LockAlreadyHeld" }) start.ArgumentList.Add(arg);
    if (rollback) start.ArgumentList.Add("-Rollback");
    if (invocation.Silent) start.ArgumentList.Add("-Silent");
    using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动安装修复脚本。");
    await process.WaitForExitAsync();
    if (process.ExitCode != 0) throw new InvalidOperationException($"安装修复脚本失败（退出码 {process.ExitCode}）。");
}
static async Task RollbackOfflineFullInstallAsync(UpdateInvocation invocation)
{
    var state = Path.Combine(invocation.DataRoot!, "config", "windows-install-recovery.json");
    if (!File.Exists(state)) return;
    var script = Path.Combine(invocation.StagingRoot!, "restore-install-services.ps1");
    if (!File.Exists(script)) script = Path.Combine(invocation.DataRoot!, "install-recovery", "engine", "restore-install-services.ps1");
    if (!File.Exists(script)) throw new FileNotFoundException("完整安装恢复脚本缺失。", script);
    var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
    var start = new ProcessStartInfo(powershell) { UseShellExecute = false, WorkingDirectory = invocation.StagingRoot! };
    foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-InstallRoot", invocation.InstallRoot!, "-DataRoot", invocation.DataRoot!, "-Rollback", "-LockAlreadyHeld" }) start.ArgumentList.Add(arg);
    if (invocation.InstallKind == "existing") start.ArgumentList.Add("-PreservePostgres");
    using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动完整安装恢复流程。");
    await process.WaitForExitAsync();
    if (process.ExitCode != 0) throw new InvalidOperationException($"完整安装回滚失败（退出码 {process.ExitCode}）。");
}
static void RunOfflineFullInstall(UpdateInvocation invocation)
{
    var installRoot = invocation.InstallRoot!;
    var dataRoot = invocation.DataRoot!;
    var stagingRoot = invocation.StagingRoot!;
    var installStageRoot = Path.GetFullPath(Path.Combine(installRoot, ".novora-staging"));
    var dataStageRoot = Path.GetFullPath(Path.Combine(dataRoot, "install-staging"));
    var fullStagingPath = Path.GetFullPath(stagingRoot);
    var stagingParent = Path.GetDirectoryName(fullStagingPath);
    var inInstallStage = string.Equals(stagingParent, installStageRoot, StringComparison.OrdinalIgnoreCase);
    var inDataStage = string.Equals(stagingParent, dataStageRoot, StringComparison.OrdinalIgnoreCase);
    if ((!inInstallStage && !inDataStage) || !Directory.Exists(fullStagingPath) ||
        (File.GetAttributes(fullStagingPath) & FileAttributes.ReparsePoint) != 0)
        throw new InvalidDataException("完整安装暂存目录不在受控安装暂存根内，或暂存目录无效。");

    var manifestPath = Path.Combine(stagingRoot, "payload-files.json");
    using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
    if (manifest.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("完整安装文件清单格式无效。");
    var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var entry in manifest.RootElement.EnumerateArray())
    {
        if (entry.ValueKind != JsonValueKind.String) throw new InvalidDataException("完整安装文件清单包含无效路径。");
        var relative = entry.GetString()!.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar).Any(x => x is "" or "." or ".."))
            throw new InvalidDataException("完整安装文件清单包含越界路径。");
        if (!files.Add(relative)) throw new InvalidDataException("完整安装文件清单包含重复路径。");
        var source = Path.GetFullPath(Path.Combine(stagingRoot, relative));
        var stagePrefix = Path.GetFullPath(stagingRoot) + Path.DirectorySeparatorChar;
        if (!source.StartsWith(stagePrefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(source) ||
            (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("完整安装暂存文件缺失或无效：" + relative);
    }
    if (files.Count == 0) throw new InvalidDataException("完整安装文件清单为空。");

    if (invocation.InstallKind == "fresh")
    {
        Directory.CreateDirectory(installRoot);
        foreach (var entry in Directory.EnumerateFileSystemEntries(installRoot))
        {
            var name = Path.GetFileName(entry);
            if (name.Equals(".novora-staging", StringComparison.OrdinalIgnoreCase) ||
                System.Text.RegularExpressions.Regex.IsMatch(name, @"^unins\d+\.(exe|dat|msg)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
            var relative = Path.GetRelativePath(installRoot, entry);
            if (Directory.Exists(entry))
            {
                if (Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories).Any(file => !files.Contains(Path.GetRelativePath(installRoot, file))))
                    throw new InvalidDataException("新安装目标目录包含非安装文件，拒绝覆盖：" + relative);
            }
            else if (!files.Contains(relative)) throw new InvalidDataException("新安装目标目录包含非安装文件，拒绝覆盖：" + relative);
        }

        foreach (var relative in files)
        {
            var source = Path.Combine(stagingRoot, relative);
            var destination = Path.Combine(installRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, overwrite: true);
        }
    }

    var runner = Path.Combine(stagingRoot, "install-runner.ps1");
    if (!File.Exists(runner)) throw new InvalidDataException("完整安装包缺少 install-runner.ps1。");
    var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
    var start = new ProcessStartInfo(powershell) { UseShellExecute = false, WorkingDirectory = stagingRoot };
    start.Environment["NOVORA_PROGRESS_FILE"] = Path.Combine(stagingRoot, "updater", "progress.json");
    start.Environment["NOVORA_ATTEMPT_ID"] = invocation.AttemptId ?? Guid.NewGuid().ToString("D");
    foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", runner, "-InstallRoot", installRoot, "-DataRoot", dataRoot, "-TargetVersion", invocation.Version!, "-LockAlreadyHeld" }) start.ArgumentList.Add(arg);
    if (invocation.InstallKind == "existing")
    {
        foreach (var arg in new[] { "-FullInstall", "-StagingRoot", stagingRoot }) start.ArgumentList.Add(arg);
    }
    if (invocation.Silent) start.ArgumentList.Add("-Silent");
    using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动安装事务运行器。");
    process.WaitForExit();
    if (process.ExitCode != 0) throw new InvalidOperationException($"完整安装事务未完成（退出码 {process.ExitCode}）；暂存与恢复材料已保留。");
}

static int ExitCode(Exception error) => error switch
{
    BusyUpdateException or MaintenanceBusyException => 3,
    UnauthorizedAccessException => 1,
    InvalidDataException or ArgumentException => 64,
    RepairRequiredException or ClientUpdateRecoveryException => 2,
    _ => 1
};

sealed class BusyUpdateException(string message) : InvalidOperationException(message);
sealed class RepairRequiredException(string message) : InvalidOperationException(message);

sealed class FileProgress(string path, string? attemptId) : IProgress<UpdateProgress>
{
    private readonly Stopwatch throttle = Stopwatch.StartNew();
    private string item = "";
    public void Report(UpdateProgress value)
    {
        if (item == value.Item && throttle.ElapsedMilliseconds < 250 && value.Current != value.Total) return;
        item = value.Item; throttle.Restart();
        try { UpdatePackage.WriteAtomic(path, value with { AttemptId = attemptId }); }
        catch (IOException) { /* Progress display must not interrupt a transaction or rollback. */ }
    }
}
