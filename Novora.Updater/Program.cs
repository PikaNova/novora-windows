using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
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
UpdateInvocation? receiptInvocation = null;
var offlineFailureStatus = "failed";
var trustedOfflineResultPath = false;
try
{
    if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) throw new UnauthorizedAccessException("更新需要管理员权限。");
    invocation = UpdateInvocation.Parse(args);
    receiptInvocation = invocation;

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
        PayloadManifestIdentity? fullInstallPayload = null;
        var metadataPending = false;
        var healthLeaseId = Guid.NewGuid();
        using var healthLease = invocation is { OfflineFullInstall: true, InstallKind: "existing" }
            ? FullInstallHealthLease.Create(healthLeaseId) : null;
        MaintenancePlan? fullInstallPlan = null;
        LocalInstallHandoff? handoff = null;
        if (invocation.OfflineRepair || invocation.OfflineFullInstall)
        {
            handoff = LocalInstallHandoff.Read(invocation);
            trustedOfflineResultPath = true;
        }
        if (invocation.OfflineRepair)
        {
            ValidateOfflineFullInstallAttempt(invocation, handoff!);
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
            fullInstallPayload = ValidateOfflineFullInstallAttempt(invocation, handoff!);
            var previous = installCoordinator.ReadJournal();
            invocation = BindRetainedAttempt(invocation, previous, fullInstallPayload);
            fullInstallPlan = CreateOfflineFullInstallPlan(invocation, healthLeaseId, fullInstallPayload, pending => metadataPending = pending);
            if (!IsThisApplicationCommitted(invocation) && IsPendingInitialization(invocation, previous) &&
                !invocation.FinalizeInitializedInstall)
            {
                if (previous?.Checkpoint != fullInstallPlan.Checkpoint)
                    throw new InvalidOperationException("上次全新安装等待初始化；请从开始菜单完成该安装的初始化后再运行安装器。");
                WriteOfflineResult(receiptInvocation, "full-install", status: "awaiting-initialization");
                return 10;
            }
            if (IsPendingClientLaunch(previous) && !invocation.FinalizeClientLaunch)
            {
                WriteOfflineResult(receiptInvocation, "full-install", status: "awaiting-client-launch");
                return 10;
            }
            if (MaintenanceCoordinator.NeedsRecovery(previous) && previous?.PlanId == InstallRegistration.RetryPlanId)
            {
                // This plan never mutates the application. Retire the interrupted journal;
                // the durable pending flag and build check below decide whether to retry ARP.
                var recovery = new MaintenancePlan(InstallRegistration.RetryPlanId, previous.TargetVersion,
                    [ new MaintenanceStage("retire-interrupted-registration", _ => Task.CompletedTask) ],
                    IsRecovery: true, RecoverablePlanIds: [InstallRegistration.RetryPlanId]);
                var recovered = installCoordinator.RunAsync(recovery).GetAwaiter().GetResult();
                if (recovered.Status != MaintenanceStatus.Succeeded)
                    throw new InvalidOperationException(recovered.RecoveryFailure ?? recovered.Failure ?? "上次应用登记的中断恢复未完成。");
                previous = recovered;
            }
            var terminalCleanupPending = HasTerminalFullInstallCleanupPending(invocation);
            var canContinue = MaintenanceCoordinator.IsContinuation(fullInstallPlan, previous);
            if (!canContinue && invocation.FinalizeInitializedInstall && !IsThisApplicationCommitted(invocation))
                throw new InvalidOperationException("没有与本次安装匹配的已验证初始化记录，未提交安装。");
            if (!canContinue && (MaintenanceCoordinator.NeedsRecovery(previous) || terminalCleanupPending))
            {
                var expectedPlanId = "full-install-" + invocation.InstallKind;
                var previousFullInstallPlan = previous?.PlanId is "full-install-fresh" or "full-install-existing";
                if (MaintenanceCoordinator.NeedsRecovery(previous) && !previousFullInstallPlan)
                    throw new MaintenanceRecoveryRequiredException(previous!);
                var committed = ReadCommittedInstall(invocation) is not null;
                if (!terminalCleanupPending && !committed && (previous?.PlanId != expectedPlanId || previous.TargetVersion != invocation.Version))
                    throw new MaintenanceRecoveryRequiredException(previous!);
                var recoveringPriorPlan = (terminalCleanupPending || committed) && previousFullInstallPlan;
                var recoveryPlanId = recoveringPriorPlan ? previous!.PlanId : expectedPlanId;
                var recoveryTargetVersion = recoveringPriorPlan ? previous!.TargetVersion : invocation.Version;
                var recovery = new MaintenancePlan(recoveryPlanId, recoveryTargetVersion,
                    [ new MaintenanceStage("rollback-interrupted-full-install", _ => RollbackOfflineFullInstallAsync(invocation)) ],
                    IsRecovery: true, RecoverablePlanIds: [recoveryPlanId], Checkpoint: previous?.Checkpoint, BeforeStart: current =>
                    {
                        // Never compensate an install which advanced while waiting for the mutex.
                        if (current?.TransactionId != previous?.TransactionId || current?.UpdatedAt != previous?.UpdatedAt ||
                            IsPendingInitialization(invocation, current))
                            throw new InvalidOperationException("安装事务已变化，未执行中断回滚。");
                    });
                var recovered = installCoordinator.RunAsync(recovery).GetAwaiter().GetResult();
                if (recovered.Status != MaintenanceStatus.Succeeded)
                {
                    offlineFailureStatus = "rollback-failed";
                    throw new InvalidOperationException(recovered.RecoveryFailure ?? recovered.Failure ?? "完整安装中断恢复未完成。");
                }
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
        if (invocation.OfflineFullInstall && !invocation.FinalizeClientLaunch &&
            ReadCommittedInstall(invocation) is { } pendingInstall)
        {
            if (InstallRegistration.MatchesCommittedBuild(pendingInstall, invocation.InstallRoot!, invocation.Version!, fullInstallPayload!) &&
                (pendingInstall["metadataPending"]?.GetValue<bool>() == true ||
                    SameAttempt(pendingInstall["attemptId"]?.GetValue<string>(), invocation.AttemptId)))
            {
                var retryPending = true;
                var retry = new MaintenancePlan(InstallRegistration.RetryPlanId, invocation.Version,
                    [ new MaintenanceStage("finalize-metadata", _ =>
                    {
                        // Re-read the commit record and active pointer while holding the maintenance lock.
                        var state = ReadCommittedInstall(invocation);
                        if (state is null || !InstallRegistration.MatchesCommittedBuild(state, invocation.InstallRoot!, invocation.Version!, fullInstallPayload!))
                            throw new InvalidOperationException("待登记的完整安装状态已变化，请重新运行安装器。");
                        retryPending = state["metadataPending"]?.GetValue<bool>() == true &&
                            FinalizeFullInstallMetadata(invocation, fullInstallPayload!);
                        return Task.CompletedTask;
                    }, _ => Task.CompletedTask) ]);
                var retryJournal = installCoordinator.RunAsync(retry).GetAwaiter().GetResult();
                if (retryJournal.Status != MaintenanceStatus.Succeeded)
                    throw new InvalidOperationException(retryJournal.Failure ?? "已安装版本的应用登记未完成。");
                WriteOfflineResult(receiptInvocation, "full-install", retryPending);
                return 0;
            }
        }
        var plan = invocation.OfflineRepair
            ? new MaintenancePlan("program-repair", invocation.Version,
                [ new MaintenanceStage("repair-managed-files", _ => RunOfflineRepairAsync(invocation), _ => RollbackOfflineRepairAsync(invocation)) ])
            : fullInstallPlan!;
        var installJournal = installCoordinator.RunAsync(plan).GetAwaiter().GetResult();
        if (installJournal.Status == MaintenanceStatus.AwaitingInitialization && !invocation.FinalizeInitializedInstall && !invocation.FinalizeClientLaunch)
        {
            var pendingStatus = installJournal.CompletedStages.LastOrDefault() == "launch-clients"
                ? "awaiting-client-launch"
                : "awaiting-initialization";
            WriteOfflineResult(receiptInvocation, "full-install", status: pendingStatus);
            return 10;
        }
        if (installJournal.Status != MaintenanceStatus.Succeeded)
        {
            if (invocation.OfflineFullInstall && IsThisApplicationCommitted(invocation))
            {
                WriteOfflineResult(receiptInvocation, "full-install", true);
                return 0;
            }
            offlineFailureStatus = installJournal.Status switch
            {
                MaintenanceStatus.RolledBack when !invocation.OfflineFullInstall ||
                    ReadInstallObject(InstallStatePath(invocation)) is { } rolledBack &&
                    SameAttempt(rolledBack["attemptId"]?.GetValue<string>(), invocation.AttemptId) &&
                    rolledBack["phase"]?.GetValue<string>() == "rolled-back" => "rolled-back",
                MaintenanceStatus.RecoveryRequired when installJournal.RecoveryFailure is not null => "rollback-failed",
                _ => "failed"
            };
            throw new InvalidOperationException(installJournal.RecoveryFailure is null ? installJournal.Failure ?? "完整安装事务失败。" : $"{installJournal.Failure} 自动恢复未完成：{installJournal.RecoveryFailure}");
        }
        if (invocation.OfflineFullInstall && IsCommittedFullInstallCleanupPending(invocation))
        {
            WriteOfflineResult(receiptInvocation, "full-install", true);
            return 0;
        }
        WriteOfflineResult(receiptInvocation, invocation.OfflineRepair ? "repair" : "full-install", metadataPending);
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
    var exitCode = offlineFailureStatus == "rollback-failed" ? 2 : ExitCode(error);
    var resultRoot = receiptInvocation is { OfflineFullInstall: true } or { OfflineRepair: true } ? receiptInvocation.AttemptRoot!
        : receiptInvocation is { OfflineUninstall: true } ? receiptInvocation.InstallRoot! : root;
    if (error is not MaintenanceBusyException &&
        (invocation is not ({ OfflineFullInstall: true } or { OfflineRepair: true }) || trustedOfflineResultPath))
    {
        try
        {
            // Do not persist SQL output, connection strings, or native command lines.
            UpdatePackage.WriteAtomic(Path.Combine(resultRoot, "updater", "result.json"), new { ok = false, exitCode,
                status = offlineFailureStatus, error = error.Message, time = DateTimeOffset.Now, attemptId = UpdateInvocation.TryGetAttemptId(args) });
        }
        catch (Exception receiptError) when (receiptError is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("无法写入安装结果：" + receiptError.Message);
        }
    }
    Console.Error.WriteLine(error.Message);
    return exitCode;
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
    var engine = new WindowsComponentUpdateEngine(root, platform, platform, progress);
    string? transactionId = null;
    var plan = new MaintenancePlan("windows-component-update-" + component, null,
    [ new MaintenanceStage("deploy-" + component, async token =>
    {
        var target = component switch
        {
            "updater" => Path.Combine(root, "updater"),
            "service-host" => EnvironmentPreflight.GetRegisteredNovoraServiceExecutable(root) is { } registeredHost
                ? Path.GetDirectoryName(registeredHost)!
                : File.Exists(Path.Combine(root, "active-version.json")) && UpdateEngine.ReadActive(root).Directory != "."
                    ? throw new InvalidDataException("版本目录安装缺少 Novora 服务注册。请使用完整安装包修复。")
                    : root,
            _ => root
        };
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
    await new WindowsComponentUpdateEngine(root, windowsPlatform, windowsPlatform, progress).RecoverPendingAsync();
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
        var engine = new WindowsComponentUpdateEngine(root, platform, platform, progress);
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
static string RegistrationPendingPath(string dataRoot) => Path.Combine(dataRoot, "config", "arp-metadata-pending.json");

static string InstallStatePath(UpdateInvocation invocation) =>
    Path.Combine(invocation.DataRoot!, "config", "windows-install-state.json");

static JsonObject? ReadInstallObject(string path) =>
    File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path))?.AsObject() : null;

static UpdateInvocation BindRetainedAttempt(UpdateInvocation invocation, MaintenanceJournal? journal, PayloadManifestIdentity current)
{
    if (invocation.FinalizeInitializedInstall || invocation.FinalizeClientLaunch || journal?.Checkpoint is not { } checkpoint ||
        journal.PlanId != "full-install-" + invocation.InstallKind ||
        !(MaintenanceCoordinator.NeedsRecovery(journal) || journal.Status == MaintenanceStatus.RolledBack ||
            journal.Status == MaintenanceStatus.Succeeded && journal.CompletedStages.Contains("rollback-interrupted-full-install")) ||
        !string.Equals(checkpoint.InstallRoot, invocation.InstallRoot, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(checkpoint.DataRoot, invocation.DataRoot, StringComparison.OrdinalIgnoreCase) ||
        SameAttempt(checkpoint.AttemptId, invocation.AttemptId))
        return invocation;
    if (journal.TargetVersion != invocation.Version || checkpoint.BuildId != current.BuildId || checkpoint.ManifestSha256 != current.ManifestSha256)
    {
        if (invocation.InstallKind == "fresh")
            throw new InvalidDataException("未完成的首次安装需要原构建对应的安装包；未接管其它构建的恢复状态。");
        return invocation;
    }
    if (journal.Status == MaintenanceStatus.RolledBack ||
        journal.Status == MaintenanceStatus.Succeeded && !IsPendingInitialization(invocation, journal))
        return invocation; // The prior rollback finished; use the new, verified staging.
    var retained = invocation with { AttemptRoot = checkpoint.AttemptRoot, AttemptId = checkpoint.AttemptId };
    var retainedHandoff = LocalInstallHandoff.Read(retained);
    ValidateOfflineFullInstallAttempt(retained, retainedHandoff);
    return retained;
}

static JsonObject? ReadCommittedInstall(UpdateInvocation invocation)
{
    var path = InstallStatePath(invocation);
    if (!File.Exists(path)) return null;
    var state = JsonNode.Parse(File.ReadAllText(path))?.AsObject();
    return state?["phase"]?.GetValue<string>() == "completed" &&
        state["committedVersion"]?.GetValue<string>() == invocation.Version &&
        string.Equals(state["committedInstallRoot"]?.GetValue<string>(), Path.GetFullPath(invocation.InstallRoot!), StringComparison.OrdinalIgnoreCase)
        ? state : null;
}

// Compensation stops at the durable, attempt-bound commit. The live pointer is
// required to replay ARP, not to decide whether committed files may be rolled back.
static bool IsThisApplicationCommitted(UpdateInvocation invocation) =>
    ReadCommittedInstall(invocation) is { } state &&
    SameAttempt(state["attemptId"]?.GetValue<string>(), invocation.AttemptId);

static bool FinalizeFullInstallMetadata(UpdateInvocation invocation, PayloadManifestIdentity payload)
{
    var marker = RegistrationPendingPath(invocation.DataRoot!);
    try
    {
        var state = ReadCommittedInstall(invocation) ?? throw new InvalidOperationException("缺少已提交的完整安装记录。");
        if (!InstallRegistration.MatchesCommittedBuild(state, invocation.InstallRoot!, invocation.Version!, payload))
            throw new InvalidOperationException("已提交构建与当前安装载荷或活动指针不匹配，未写入应用登记。");
        InstallRegistration.Register(invocation.InstallRoot!, invocation.Version!, invocation.DataRoot!);
        File.Delete(marker);
        state["metadataPending"] = false;
        UpdatePackage.WriteAtomic(InstallStatePath(invocation), state);
        return false;
    }
    catch (Exception error) when (IsMetadataFailure(error))
    {
        try
        {
            UpdatePackage.WriteAtomic(marker, new { version = invocation.Version, buildId = payload.BuildId,
                manifestSha256 = payload.ManifestSha256, error = error.Message, time = DateTimeOffset.Now });
        }
        catch (Exception markerError) when (IsMetadataFailure(markerError))
        {
            // COMMIT_APPLICATION already recorded metadataPending in the durable install state.
            Console.Error.WriteLine($"应用登记待重试；无法写入附加诊断文件：{markerError.Message}");
        }
        return true;
    }
}

static bool IsMetadataFailure(Exception error) =>
    error is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException or JsonException or InvalidOperationException;

static void WriteOfflineResult(UpdateInvocation invocation, string operation, bool registrationPending = false, string? status = null)
{
    status ??= File.Exists(Path.Combine(invocation.AttemptRoot!, "updater", "client-launch-failed.json"))
        ? "client-launch-failed"
        : registrationPending ? "metadata-pending" : "succeeded";
    OfflineInstallResult.Write(invocation, operation, registrationPending, status,
        status != "awaiting-initialization" && invocation.OfflineFullInstall
            ? ReadCommittedInstall(invocation)?["healthStatus"]?.GetValue<string>() : null);
}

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
    var attemptRoot = AttemptDirectory.Validate(invocation.DataRoot!, invocation.AttemptRoot!);
    var script = Path.Combine(attemptRoot, "repair-install.ps1");
    if (!File.Exists(script)) throw new FileNotFoundException("完整安装包缺少修复脚本。", script);
    await RunPowerShellAsync(invocation, script, rollback: false);
}

static Task RollbackOfflineRepairAsync(UpdateInvocation invocation) => RunPowerShellAsync(invocation,
    Path.Combine(invocation.AttemptRoot!, "repair-install.ps1"), rollback: true);

static async Task RunPowerShellAsync(UpdateInvocation invocation, string script, bool rollback)
{
    if (!File.Exists(script)) throw new FileNotFoundException("修复脚本缺失，无法执行恢复。", script);
    var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
    var start = new ProcessStartInfo(powershell) { UseShellExecute = false, WorkingDirectory = invocation.AttemptRoot! };
    foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-InstallRoot", invocation.InstallRoot!, "-DataRoot", invocation.DataRoot!, "-StagingRoot", invocation.AttemptRoot!, "-TargetVersion", invocation.Version!, "-LockAlreadyHeld" }) start.ArgumentList.Add(arg);
    if (rollback) start.ArgumentList.Add("-Rollback");
    using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动安装修复脚本。");
    await process.WaitForExitAsync();
    if (process.ExitCode != 0) throw new InvalidOperationException($"安装修复脚本失败（退出码 {process.ExitCode}）。");
}
static async Task RollbackOfflineFullInstallAsync(UpdateInvocation invocation, bool currentAttemptOnly = false)
{
    var state = Path.Combine(invocation.DataRoot!, "config", "windows-install-recovery.json");
    if (!File.Exists(state)) return;
    bool preservePostgres;
    using (var document = JsonDocument.Parse(File.ReadAllText(state)))
    {
        var root = document.RootElement;
        preservePostgres = root.TryGetProperty("preservePostgres", out var preserve) && preserve.ValueKind == JsonValueKind.True;
    }
    var script = Path.Combine(invocation.DataRoot!, "install-recovery", "engine", "restore-install-services.ps1");
    if (!File.Exists(script)) script = Path.Combine(invocation.AttemptRoot!, "restore-install-services.ps1");
    if (!File.Exists(script)) throw new FileNotFoundException("完整安装恢复脚本缺失。", script);
    var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
    var start = new ProcessStartInfo(powershell) { UseShellExecute = false, WorkingDirectory = invocation.AttemptRoot! };
    foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-InstallRoot", invocation.InstallRoot!, "-DataRoot", invocation.DataRoot!, "-Rollback", "-LockAlreadyHeld" }) start.ArgumentList.Add(arg);
    if (preservePostgres) start.ArgumentList.Add("-PreservePostgres");
    if (currentAttemptOnly)
    {
        start.ArgumentList.Add("-ExpectedAttemptId");
        start.ArgumentList.Add(invocation.AttemptId!);
    }
    using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动完整安装恢复流程。");
    await process.WaitForExitAsync();
    if (process.ExitCode != 0) throw new InvalidOperationException($"完整安装回滚失败（退出码 {process.ExitCode}）。");
}

static bool HasTerminalFullInstallCleanupPending(UpdateInvocation invocation)
{
    var marker = Path.Combine(invocation.DataRoot!, "config", "windows-install-recovery.json");
    var journal = Path.Combine(invocation.DataRoot!, "config", "windows-install-state.json");
    if (!File.Exists(marker) || !File.Exists(journal)) return false;
    try
    {
        using var document = JsonDocument.Parse(File.ReadAllText(journal));
        var root = document.RootElement;
        return root.TryGetProperty("phase", out var phase) && phase.ValueKind == JsonValueKind.String &&
            phase.GetString() is "completed" or "rolled-back";
    }
    catch (JsonException)
    {
        return false;
    }
}

static bool IsCommittedFullInstallCleanupPending(UpdateInvocation invocation)
{
    if (!HasTerminalFullInstallCleanupPending(invocation)) return false;
    try
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(invocation.DataRoot!, "config", "windows-install-state.json")));
        var root = document.RootElement;
        return root.GetProperty("phase").GetString() == "completed" &&
            root.TryGetProperty("attemptId", out var attempt) && attempt.ValueKind == JsonValueKind.String &&
            string.Equals(attempt.GetString(), invocation.AttemptId, StringComparison.OrdinalIgnoreCase);
    }
    catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or KeyNotFoundException)
    {
        return false;
    }
}

static bool IsPendingInitialization(UpdateInvocation invocation, MaintenanceJournal? journal)
{
    if (journal?.Status == MaintenanceStatus.AwaitingInitialization) return true;
    return ReadInstallObject(InstallStatePath(invocation))?["phase"]?.GetValue<string>() is
        "awaiting-initialization" or "initialization-health-starting" or "initialization-verified";
}

static bool IsPendingClientLaunch(MaintenanceJournal? journal) =>
    journal?.Status == MaintenanceStatus.AwaitingInitialization &&
    journal.CompletedStages.LastOrDefault() == "launch-clients";

static bool HasFullInstallCheckpoint(UpdateInvocation invocation, MaintenanceJournal journal)
{
    var last = journal.CompletedStages.LastOrDefault();
    if (last == "await-initialization" && !invocation.FinalizeInitializedInstall) return false;
    if (invocation.FinalizeInitializedInstall && last != "await-initialization") return false;
    // Revalidation of staged bytes happens before this callback. Do not infer that an
    // in-progress activation or service start completed from its subprocess log.
    if (last == "launch-clients")
        return !File.Exists(Path.Combine(invocation.DataRoot!, "config", "windows-install-recovery.json")) &&
            (invocation.FinalizeClientLaunch
                ? HasClientLaunchCompletionEvidence(invocation, journal.Checkpoint!)
                : File.Exists(ClientLaunchRequestPath(invocation)));
    var recoveryMarker = Path.Combine(invocation.DataRoot!, "config", "windows-install-recovery.json");
    if (last is null or "init" or "precheck" or "confirm")
        return !File.Exists(recoveryMarker);
    if (last == "verify-package")
        return !File.Exists(recoveryMarker) && HasPackageVerificationEvidence(invocation, journal.Checkpoint!);
    var state = ReadInstallObject(InstallStatePath(invocation));
    var recovery = ReadInstallObject(Path.Combine(invocation.DataRoot!, "config", "windows-install-recovery.json"));
    if (state is null || recovery is null ||
        !SameAttempt(state["attemptId"]?.GetValue<string>(), invocation.AttemptId) ||
        !SameAttempt(recovery["attemptId"]?.GetValue<string>(), invocation.AttemptId) ||
        recovery["targetVersion"]?.GetValue<string>() != invocation.Version ||
        !string.Equals(recovery["installRoot"]?.GetValue<string>(), invocation.InstallRoot, StringComparison.OrdinalIgnoreCase))
        return false;
    var phase = state["phase"]?.GetValue<string>();
    var checkpoint = journal.Checkpoint!;
    if (last is "deploy-version" or "staged-self-test" or "migrate" or "update-service-path")
    {
        var target = ReadInstallObject(Path.Combine(invocation.DataRoot!, "config", "windows-install-target.json"));
        if (target is null || !SameAttempt(target["attemptId"]?.GetValue<string>(), checkpoint.AttemptId) ||
            target["targetVersion"]?.GetValue<string>() != invocation.Version ||
            target["targetBuildId"]?.GetValue<string>() != checkpoint.BuildId ||
            target["targetDirectory"]?.GetValue<string>() != $"versions/{invocation.Version}-{checkpoint.BuildId}" ||
            !Directory.Exists(Path.Combine(invocation.InstallRoot!, "versions", $"{invocation.Version}-{checkpoint.BuildId}")) ||
            (last != "deploy-version" && target["selfTestPassed"]?.GetValue<bool>() != true))
            return false;
    }
    return last switch
    {
        "write-freeze" => phase == "write-frozen",
        "db-backup" => phase == "database-protected" && recovery["backupInProgress"]?.GetValue<bool>() == false &&
            (recovery["databaseProtected"]?.GetValue<bool>() != true || File.Exists(recovery["databaseBackupPath"]?.GetValue<string>())),
        "snapshot-program" => phase == "program-root-cleaned" && recovery["snapshotReady"]?.GetValue<bool>() == true &&
            Directory.Exists(Path.Combine(invocation.DataRoot!, "install-recovery", "files")),
        "deploy-version" => phase == "version-deployed",
        "staged-self-test" => phase == "version-self-tested",
        "migrate" => phase == "database-migrated" && IsMigrationCheckpoint(invocation, checkpoint),
        "update-service-path" => phase == "service-path-updated" &&
            File.Exists(Path.Combine(invocation.InstallRoot!, "active-version.json")) &&
            UpdateEngine.ReadActive(invocation.InstallRoot!) is var active &&
            active.Version == invocation.Version && active.BuildId == checkpoint.BuildId,
        "await-initialization" => phase == "initialization-verified" && state["healthStatus"]?.GetValue<string>() == "verified" &&
            state["pendingVersion"]?.GetValue<string>() == invocation.Version &&
            state["pendingBuildId"]?.GetValue<string>() == checkpoint.BuildId &&
            state["pendingManifestSha256"]?.GetValue<string>() == checkpoint.ManifestSha256 &&
            string.Equals(state["pendingAttemptDirectory"]?.GetValue<string>(), checkpoint.AttemptRoot, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(state["pendingDataRoot"]?.GetValue<string>(), checkpoint.DataRoot, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(state["pendingInstallRoot"]?.GetValue<string>(), checkpoint.InstallRoot, StringComparison.OrdinalIgnoreCase) &&
            state["pendingSilent"]?.GetValue<bool>() == invocation.Silent,
        _ => false
    };
}

static bool IsMigrationCheckpoint(UpdateInvocation invocation, MaintenanceCheckpoint checkpoint)
{
    var report = ReadInstallObject(Path.Combine(invocation.DataRoot!, "config", "windows-install-database-migration.json"));
    return report is not null && SameAttempt(report["attemptId"]?.GetValue<string>(), checkpoint.AttemptId) &&
        report["targetVersion"]?.GetValue<string>() == invocation.Version &&
        report["buildId"]?.GetValue<string>() == checkpoint.BuildId &&
        report["manifestSha256"]?.GetValue<string>() == checkpoint.ManifestSha256 &&
        report["status"]?.GetValue<string>() is "applied" or "already-applied" or "no-op";
}

static Task ConfirmOfflineFullInstallAsync(UpdateInvocation invocation, PayloadManifestIdentity payload)
{
    var handoff = LocalInstallHandoff.Read(invocation);
    handoff.VerifyPayload(payload);
    UpdatePackage.WriteAtomic(Path.Combine(invocation.AttemptRoot!, "updater", "confirmation.json"), new
    {
        format = 1,
        attemptId = invocation.AttemptId,
        version = invocation.Version,
        buildId = payload.BuildId,
        manifestSha256 = payload.ManifestSha256,
        confirmationMode = handoff.ConfirmationMode,
        confirmationSource = handoff.ConfirmationSource,
        confirmedAt = handoff.ConfirmedAt
    });
    return Task.CompletedTask;
}

static Task VerifyOfflineFullInstallPackageAsync(UpdateInvocation invocation, PayloadManifestIdentity expected)
{
    var actual = ValidateOfflineFullInstallAttempt(invocation, LocalInstallHandoff.Read(invocation));
    if (actual != expected)
        throw new InvalidDataException("阶段化包校验结果与安装交接身份不一致。");
    UpdatePackage.WriteAtomic(Path.Combine(invocation.AttemptRoot!, "updater", "package-verification.json"), new
    {
        format = 1,
        attemptId = invocation.AttemptId,
        version = invocation.Version,
        buildId = actual.BuildId,
        manifestSha256 = actual.ManifestSha256,
        verifiedAt = DateTimeOffset.UtcNow
    });
    return Task.CompletedTask;
}

static bool HasPackageVerificationEvidence(UpdateInvocation invocation, MaintenanceCheckpoint checkpoint)
{
    var evidence = ReadInstallObject(Path.Combine(invocation.AttemptRoot!, "updater", "package-verification.json"));
    return evidence is not null &&
        SameAttempt(evidence["attemptId"]?.GetValue<string>(), checkpoint.AttemptId) &&
        evidence["version"]?.GetValue<string>() == invocation.Version &&
        evidence["buildId"]?.GetValue<string>() == checkpoint.BuildId &&
        evidence["manifestSha256"]?.GetValue<string>() == checkpoint.ManifestSha256;
}
static string ClientLaunchRequestPath(UpdateInvocation invocation) =>
    Path.Combine(invocation.AttemptRoot!, "updater", "client-launch-request.json");

static string ClientLaunchReceiptPath(UpdateInvocation invocation) =>
    Path.Combine(Path.GetDirectoryName(invocation.AttemptRoot!)!, "last-client-launch.json");

static Task WriteClientLaunchRequestAsync(UpdateInvocation invocation, PayloadManifestIdentity payload)
{
    try
    {
        UpdatePackage.WriteAtomic(ClientLaunchRequestPath(invocation), new
        {
            format = 1, attemptId = invocation.AttemptId, version = invocation.Version,
            buildId = payload.BuildId, manifestSha256 = payload.ManifestSha256,
            installRoot = invocation.InstallRoot, dataRoot = invocation.DataRoot,
            attemptRoot = invocation.AttemptRoot, target = "control-center-and-tray",
            requestedAt = DateTimeOffset.UtcNow
        });
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
    {
        UpdatePackage.WriteAtomic(ClientLaunchFailurePath(invocation), new
        {
            format = 1, attemptId = invocation.AttemptId, version = invocation.Version,
            buildId = payload.BuildId, manifestSha256 = payload.ManifestSha256,
            installRoot = invocation.InstallRoot, dataRoot = invocation.DataRoot,
            attemptRoot = invocation.AttemptRoot, status = "failed", error = error.Message,
            failedAt = DateTimeOffset.UtcNow
        });
    }
    return Task.CompletedTask;
}
static Task WriteSkippedClientLaunchAsync(UpdateInvocation invocation, PayloadManifestIdentity payload)
{
    UpdatePackage.WriteAtomic(ClientLaunchRequestPath(invocation), new
    {
        format = 1,
        attemptId = invocation.AttemptId,
        version = invocation.Version,
        buildId = payload.BuildId,
        manifestSha256 = payload.ManifestSha256,
        status = "skipped",
        reason = "silent-install",
        completedAt = DateTimeOffset.UtcNow
    });
    return Task.CompletedTask;
}

static string ClientLaunchFailurePath(UpdateInvocation invocation) =>
    Path.Combine(invocation.AttemptRoot!, "updater", "client-launch-failed.json");

static JsonObject? ReadMatchingClientLaunchEvidence(UpdateInvocation invocation, MaintenanceCheckpoint checkpoint)
{
    foreach (var path in new[] { ClientLaunchReceiptPath(invocation), ClientLaunchFailurePath(invocation) })
    {
        var evidence = ReadInstallObject(path);
        if (evidence is null) continue;
        if (!ClientLaunchEvidence.Matches(evidence, checkpoint, invocation.Version!)) continue;
        return evidence;
    }
    return null;
}

static bool HasClientLaunchCompletionEvidence(UpdateInvocation invocation, MaintenanceCheckpoint checkpoint) =>
    ReadMatchingClientLaunchEvidence(invocation, checkpoint) is not null;

static Task VerifyClientLaunchReceiptAsync(UpdateInvocation invocation, MaintenanceCheckpoint checkpoint)
{
    var evidence = ReadMatchingClientLaunchEvidence(invocation, checkpoint);
    if (evidence is null)
    {
        UpdatePackage.WriteAtomic(ClientLaunchFailurePath(invocation), new
        {
            format = 1, attemptId = checkpoint.AttemptId, version = invocation.Version,
            buildId = checkpoint.BuildId, manifestSha256 = checkpoint.ManifestSha256,
            installRoot = checkpoint.InstallRoot, dataRoot = checkpoint.DataRoot,
            attemptRoot = checkpoint.AttemptRoot, status = "failed",
            error = "未找到与本次安装匹配的客户端启动回执。", failedAt = DateTimeOffset.UtcNow
        });
        return Task.CompletedTask;
    }
    var status = evidence["clientLaunchStatus"]?.GetValue<string>() ?? evidence["status"]?.GetValue<string>();
    if (status == "succeeded")
    {
        UpdatePackage.WriteAtomic(Path.Combine(invocation.AttemptRoot!, "updater", "client-launch-verified.json"), new
        {
            format = 1, attemptId = checkpoint.AttemptId, version = invocation.Version,
            buildId = checkpoint.BuildId, manifestSha256 = checkpoint.ManifestSha256,
            verifiedAt = DateTimeOffset.UtcNow
        });
    }
    else
    {
        UpdatePackage.WriteAtomic(ClientLaunchFailurePath(invocation), new
        {
            format = 1, attemptId = checkpoint.AttemptId, version = invocation.Version,
            buildId = checkpoint.BuildId, manifestSha256 = checkpoint.ManifestSha256,
            installRoot = checkpoint.InstallRoot, dataRoot = checkpoint.DataRoot,
            attemptRoot = checkpoint.AttemptRoot, status = "failed",
            error = evidence["error"]?.GetValue<string>() ?? "客户端启动失败。", failedAt = DateTimeOffset.UtcNow
        });
    }
    return Task.CompletedTask;
}
static MaintenancePlan CreateOfflineFullInstallPlan(UpdateInvocation invocation, Guid healthLeaseId, PayloadManifestIdentity payload, Action<bool> reportMetadataPending)
{
    static Task NoRollback(CancellationToken _) => Task.CompletedTask;
    var checkpoint = new MaintenanceCheckpoint(invocation.AttemptId!, invocation.AttemptRoot!, invocation.InstallRoot!,
        invocation.DataRoot!, payload.BuildId, payload.ManifestSha256);
    var stages = new List<MaintenanceStage>
    {
        new("init", _ =>
        {
            AttemptDirectory.Validate(invocation.DataRoot!, invocation.AttemptRoot!);
            return Task.CompletedTask;
        }, NoRollback),
        new("precheck", _ => RunOfflineFullInstallStageAsync(invocation, "-PreflightOnly"), NoRollback),
        new("confirm", _ => ConfirmOfflineFullInstallAsync(invocation, payload), NoRollback),
        new("verify-package", _ => VerifyOfflineFullInstallPackageAsync(invocation, payload), NoRollback),
        new("write-freeze",
            _ => RunOfflineFullInstallStageAsync(invocation, "-PreparationStage", "FreezeWrites"),
            _ => RollbackOfflineFullInstallAsync(invocation, currentAttemptOnly: true)),
        new("db-backup",
            _ => RunOfflineFullInstallStageAsync(invocation, "-PreparationStage", "ProtectDatabase"), NoRollback),
        new("snapshot-program",
            _ => RunOfflineFullInstallStageAsync(invocation, "-PreparationStage", "SnapshotProgram"), NoRollback),
        new("deploy-version",
            _ => RunOfflineFullInstallStageAsync(invocation, "-DeployVersionOnly"), NoRollback),
        new("staged-self-test",
            _ => RunOfflineFullInstallStageAsync(invocation, "-StagedSelfTestOnly"), NoRollback),
        new("migrate",
            _ => RunOfflineFullInstallStageAsync(invocation, "-MigrateOnly", payload: payload), NoRollback),
        new("activate-version", _ =>
        {
            if (!IsMigrationCheckpoint(invocation, checkpoint))
                throw new InvalidDataException("缺少与当前安装匹配的数据库迁移结果，未激活程序。");
            return RunOfflineFullInstallStageAsync(invocation, "-ActivateVersionOnly");
        }, NoRollback)
    };
    if (invocation.InstallKind == "fresh")
        stages.Add(new MaintenanceStage("base-install",
            _ => RunOfflineFullInstallStageAsync(invocation, "-BaseInstallOnly"), NoRollback));
    stages.Add(new MaintenanceStage("create-shortcuts",
        _ => RunOfflineFullInstallStageAsync(invocation, "-ShortcutsOnly"), NoRollback));
    if (invocation.InstallKind == "fresh")
        stages.Add(new MaintenanceStage("await-initialization",
            _ => RunOfflineFullInstallStageAsync(invocation, "-FullInstallStage", "AwaitInitialization", payload: payload), NoRollback));
    else
    {
        stages.Add(new MaintenanceStage("update-service-path",
            _ => RunOfflineFullInstallStageAsync(invocation, "-FullInstallStage", "UpdateServicePath"), NoRollback));
        stages.Add(new MaintenanceStage("start-services",
            _ => RunOfflineFullInstallStageAsync(invocation, "-FullInstallStage", "StartServices", healthLeaseId), NoRollback));
        stages.Add(new MaintenanceStage("health-check",
            _ => RunOfflineFullInstallStageAsync(invocation, "-FullInstallStage", "HealthCheck"), NoRollback));
    }
    stages.Add(new MaintenanceStage("commit-application",
        _ => RunOfflineFullInstallStageAsync(invocation, "-FullInstallStage", "CommitApplication", payload: payload!), NoRollback));
    stages.Add(new MaintenanceStage("finalize-metadata", _ =>
    {
        reportMetadataPending(!IsCommittedFullInstallCleanupPending(invocation)
            ? FinalizeFullInstallMetadata(invocation, payload) : true);
        return Task.CompletedTask;
    }, NoRollback));
    stages.Add(new MaintenanceStage("launch-clients",
        _ => invocation.Silent ? WriteSkippedClientLaunchAsync(invocation, payload) : WriteClientLaunchRequestAsync(invocation, payload),
        NoRollback));
    stages.Add(new MaintenanceStage("done",
        _ => invocation.FinalizeClientLaunch ? VerifyClientLaunchReceiptAsync(invocation, checkpoint) : Task.CompletedTask,
        NoRollback));
    return new MaintenancePlan("full-install-" + invocation.InstallKind, invocation.Version,
        InstallStageProgress.Observe(stages, Path.Combine(invocation.AttemptRoot!, "updater", "progress.json"), invocation.AttemptId!),
        IsApplicationCommitted: () => IsThisApplicationCommitted(invocation),
        Checkpoint: checkpoint,
        CanContinue: journal => HasFullInstallCheckpoint(invocation, journal),
        PauseAfterStage: invocation.InstallKind == "fresh" ? "await-initialization" :
            invocation.Silent || invocation.FinalizeClientLaunch ? null : "launch-clients",
        RequireContinuation: invocation.FinalizeInitializedInstall || invocation.FinalizeClientLaunch,
        PreservePausedCheckpointOnFailure: invocation.FinalizeInitializedInstall || invocation.FinalizeClientLaunch,
        CanResumeInterruptedPause: journal =>
            (invocation.FinalizeInitializedInstall &&
                journal.CurrentStage is "await-initialization" or "commit-application" &&
                ReadInstallObject(InstallStatePath(invocation))?["phase"]?.GetValue<string>() == "initialization-verified") ||
            (invocation.FinalizeClientLaunch &&
                journal.CurrentStage is "launch-clients" or "done" && HasClientLaunchCompletionEvidence(invocation, checkpoint)));
}

static PayloadManifestIdentity ValidateOfflineFullInstallAttempt(UpdateInvocation invocation, LocalInstallHandoff handoff)
{
    var attemptRoot = AttemptDirectory.Validate(invocation.DataRoot!, invocation.AttemptRoot!);

    var manifestPath = Path.Combine(attemptRoot, "payload-files.json");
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
        var source = Path.GetFullPath(Path.Combine(attemptRoot, relative));
        var stagePrefix = Path.GetFullPath(attemptRoot) + Path.DirectorySeparatorChar;
        if (!source.StartsWith(stagePrefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(source) ||
            (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("完整安装暂存文件缺失或无效：" + relative);
    }
    if (files.Count == 0) throw new InvalidDataException("完整安装文件清单为空。");
    var payload = PayloadManifest.Validate(attemptRoot, files, invocation.Version!,
        allowDatabaseMigration: invocation.OfflineRepair || invocation.InstallKind == "existing" &&
            File.Exists(Path.Combine(invocation.DataRoot!, "postgres-data", "PG_VERSION")),
        progress: InstallStageProgress.ValidationProgress(Path.Combine(attemptRoot, "updater", "progress.json"), invocation.AttemptId!))
        ?? throw new InvalidDataException("完整安装清单缺少构建身份。");
    handoff.VerifyPayload(payload);
    return payload;
}

static async Task RunOfflineFullInstallStageAsync(UpdateInvocation invocation, string mode, string? stage = null, Guid? healthLeaseId = null, PayloadManifestIdentity? payload = null)
{
    var installRoot = invocation.InstallRoot!;
    var dataRoot = invocation.DataRoot!;
    var attemptRoot = AttemptDirectory.Validate(dataRoot, invocation.AttemptRoot!);
    var runner = Path.Combine(attemptRoot, "install-runner.ps1");
    if (!File.Exists(runner)) throw new InvalidDataException("完整安装包缺少 install-runner.ps1。");
    var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
    var start = new ProcessStartInfo(powershell) { UseShellExecute = false, WorkingDirectory = attemptRoot };
    InstallStageProgress.AddEnvironment(start);
    start.Environment["NOVORA_PROGRESS_FILE"] = Path.Combine(attemptRoot, "updater", "progress.json");
    start.Environment["NOVORA_ATTEMPT_ID"] = invocation.AttemptId!;
    start.Environment["NOVORA_ATTEMPT_DIR"] = attemptRoot;
    start.Environment["NOVORA_FULL_INSTALL_SILENT"] = invocation.Silent ? "true" : "false";
    if (healthLeaseId is { } lease) start.Environment["NOVORA_HEALTH_LEASE_ID"] = lease.ToString("D");
    if (payload is not null)
    {
        start.Environment["NOVORA_FULL_INSTALL_BUILD_ID"] = payload.BuildId;
        start.Environment["NOVORA_FULL_INSTALL_MANIFEST_SHA256"] = payload.ManifestSha256;
    }
    foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", runner, "-InstallRoot", installRoot, "-DataRoot", dataRoot, "-TargetVersion", invocation.Version!, "-LockAlreadyHeld", "-Headless" }) start.ArgumentList.Add(arg);
    start.ArgumentList.Add(mode);
    if (stage is not null) start.ArgumentList.Add(stage);
    foreach (var arg in new[] { "-StagingRoot", attemptRoot }) start.ArgumentList.Add(arg);
    if (invocation.InstallKind == "existing") start.ArgumentList.Add("-PreservePostgres");
    if (invocation.Silent) start.ArgumentList.Add("-Silent");
    using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动安装事务运行器。");
    await process.WaitForExitAsync();
    if (process.ExitCode != 0)
    {
        if (stage == "CommitApplication" && IsCommittedFullInstallCleanupPending(invocation)) return;
        throw new InvalidOperationException($"完整安装阶段 {stage ?? mode} 未完成（退出码 {process.ExitCode}）；暂存与恢复材料已保留。");
    }
}

static int ExitCode(Exception error) => error switch
{
    BusyUpdateException or MaintenanceBusyException => 3,
    UnauthorizedAccessException => 1,
    InvalidDataException or ArgumentException => 64,
    RepairRequiredException or ClientUpdateRecoveryException or MaintenanceRecoveryPendingException => 2,
    _ => 1
};

sealed class BusyUpdateException(string message) : InvalidOperationException(message);
sealed class RepairRequiredException(string message) : InvalidOperationException(message);
sealed class MaintenanceRecoveryPendingException(string message) : InvalidOperationException(message);

sealed class FileProgress(string path, string? attemptId) : IProgress<UpdateProgress>
{
    private readonly Stopwatch throttle = Stopwatch.StartNew();
    private string item = "";
    private readonly Dictionary<string, string> checks = new();
    public void Report(UpdateProgress value)
    {
        if (value.CheckId is { Length: > 0 } id && value.CheckState is { Length: > 0 } state) checks[id] = state;
        var key = (value.PhaseId ?? value.Item) + "|" + value.Status;
        if (item == key && throttle.ElapsedMilliseconds < 250 && value.Current != value.Total) return;
        item = key; throttle.Restart();
        try { UpdatePackage.WriteAtomic(path, value with { AttemptId = attemptId, UpdatedAt = DateTimeOffset.UtcNow, Checks = checks }); }
        catch (IOException) { /* Progress display must not interrupt a transaction or rollback. */ }
    }
}
