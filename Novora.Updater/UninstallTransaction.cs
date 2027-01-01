using System.Diagnostics;
using System.Text.Json;
using Novora.MaintenanceCore;
using Novora.Update;

namespace Novora.Updater;

internal static class UninstallTransaction
{
    internal static MaintenancePlan GuardOtherOperation(MaintenancePlan plan, string installRoot) => plan with
    {
        BeforeStart = previous =>
        {
            if (UninstallRequest.FindPending(installRoot) is { } pending)
                throw new InvalidOperationException("请先完成外部卸载事务：" + pending);
            plan.BeforeStart?.Invoke(previous);
        }
    };

    internal static int HandoffLegacy(UpdateInvocation invocation)
    {
        var start = new ProcessStartInfo(Path.Combine(invocation.InstallRoot!, "NovoraUninstall.exe"))
        { UseShellExecute = false, WorkingDirectory = Path.GetTempPath(), CreateNoWindow = true };
        foreach (var arg in new[] { "--offline-uninstall", "--install-root", invocation.InstallRoot!, "--data-root", invocation.DataRoot!,
            "--desktop-path", invocation.DesktopPath!, "--startup-path", invocation.StartupPath! }) start.ArgumentList.Add(arg);
        if (invocation.PurgeData) { start.ArgumentList.Add("--purge-data"); start.ArgumentList.Add("true"); }
        if (invocation.Silent) { start.ArgumentList.Add("--silent"); start.ArgumentList.Add("true"); }
        start.ArgumentList.Add("--handoff-parent-pid"); start.ArgumentList.Add(Environment.ProcessId.ToString());
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法转交稳定卸载入口。");
        process.WaitForExit(); // Only waits for the shim's copy-and-handoff; never waits for destructive stages.
        if (process.ExitCode != 0) throw new InvalidOperationException("稳定卸载入口准备失败。");
        Console.Error.WriteLine("卸载已转交外部事务；旧 Inno 等待协议不支持最终回执。请查看 NovoraUninstaller 外部 attempt 的回执/重试入口。");
        UpdatePackage.WriteAtomic(Path.Combine(invocation.InstallRoot!, "updater", "result.json"), new
        { ok = false, exitCode = 10, status = "uninstall-handed-off", operation = "uninstall", time = DateTimeOffset.UtcNow,
            error = "已转交外部卸载事务；此回执不是最终卸载成功。" });
        return 10; // Old Inno must NOT interpret the handoff as completed uninstall.
    }

    internal static async Task<int> RunAsync(UpdateInvocation invocation)
    {
        var attempt = invocation.AttemptRoot ?? throw new InvalidOperationException("卸载必须从外部 attempt 执行。");
        var request = UninstallRequest.Read(attempt);
        if (!UninstallRequest.Same(AppContext.BaseDirectory, Path.Combine(attempt, "updater")))
            throw new InvalidOperationException("卸载 Host 必须位于外部 attempt/updater。");
        var journalPath = Path.Combine(attempt, "maintenance-transaction.json");
        var coordinator = new MaintenanceCoordinator(journalPath);
        if (coordinator.ReadJournal() is { Status: MaintenanceStatus.Succeeded })
        {
            ClearCompletedLocator(invocation);
            WriteResult(invocation, true, "succeeded");
            return 0;
        }
        var plan = CreatePlan(invocation, request);
        var journal = await coordinator.RunAsync(plan);
        var ok = journal.Status == MaintenanceStatus.Succeeded;
        if (ok) ClearCompletedLocator(invocation);
        WriteResult(invocation, ok, ok ? "succeeded" : "recovery-required", journal.Failure ?? journal.RecoveryFailure);
        if (!ok) Console.Error.WriteLine("卸载尚未完成。保持原选择重试：\"" + Path.Combine(attempt, "NovoraUninstall.exe") + "\" --offline-uninstall --attempt-dir \"" + attempt + "\"");
        return ok ? 0 : 1;
    }

    private static void ClearCompletedLocator(UpdateInvocation invocation)
    {
        // RunAsync has released its owning thread's mutex; reacquire before retiring the locator.
        using var mutex = new Mutex(false, MaintenanceCoordinator.DefaultMutexName);
        var held = false;
        try
        {
            try { held = mutex.WaitOne(0); } catch (AbandonedMutexException) { held = true; }
            if (!held) return; // The Succeeded journal makes a retained locator safe for Core to retire later.
            var journal = new MaintenanceCoordinator(Path.Combine(invocation.AttemptRoot!, "maintenance-transaction.json")).ReadJournal();
            if (journal?.Status != MaintenanceStatus.Succeeded) return;
            var path = Path.Combine(UninstallRequest.BootstrapRoot, "pending-uninstall.json");
            UninstallRequest.EnsureNoLinks(path);
            if (!File.Exists(path)) return;
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            if (json.RootElement.GetProperty("attemptId").GetString() == invocation.AttemptId) File.Delete(path);
        }
        finally { if (held) mutex.ReleaseMutex(); }
    }

    internal static MaintenancePlan CreatePlan(UpdateInvocation invocation, UninstallRequest request)
    {
        var attempt = invocation.AttemptRoot!;
        var checkpoint = new MaintenanceCheckpoint(request.AttemptId.ToString("D"), attempt, request.InstallRoot, request.DataRoot,
            request.PurgeData ? "uninstall-full-delete" : "uninstall-preserve-data", "uninstall-request-v1");
        return new MaintenancePlan(checkpoint.BuildId, null,
        Observe(invocation, [
            new("prepare-retry", async _ =>
            {
                if (invocation.ParentProcessId is { } pid)
                {
                    try
                    {
                        using var parent = Process.GetProcessById(pid);
                        if (!await Task.Run(() => parent.WaitForExit(15000))) throw new IOException("卸载 shim 尚未退出，请从外部入口重试。");
                    }
                    catch (ArgumentException) { /* The shim has already exited. */ }
                }
                InstallRegistration.RedirectUninstall(request.InstallRoot, attempt);
            }),
            new("stop-system-entries", _ => RunScriptAsync(invocation)),
            new("remove-managed-program", _ => { DeleteProgram(request); return Task.CompletedTask; }),
            new("remove-selected-data", _ => { if (request.PurgeData) DeleteData(request); return Task.CompletedTask; }),
            new("remove-arp", _ => { InstallRegistration.Remove(request.InstallRoot); return Task.CompletedTask; })
        ]), Checkpoint: checkpoint, CanContinue: journal => journal.Checkpoint == checkpoint,
        BeforeStart: previous =>
        {
            if (UninstallRequest.FindPending(request.InstallRoot, attempt) is { } pending)
                throw new InvalidOperationException("另一外部卸载事务尚未完成：" + pending);
            var shared = new MaintenanceCoordinator(Path.Combine(request.DataRoot, "config", "maintenance-transaction.json")).ReadJournal();
            if (MaintenanceCoordinator.NeedsRecovery(shared)) throw new MaintenanceRecoveryRequiredException(shared!);
            if (previous?.RecoveryFailure is not null) throw new MaintenanceRecoveryRequiredException(previous);
            UninstallRequest.RequirePublishedRequest(attempt);
            request.WritePendingLocator(attempt);
        }, Recovery: new MaintenanceRecoveryLaunch(Path.Combine(attempt, "NovoraRecovery.exe"), Path.Combine(attempt, "updater", "NovoraUpdater.exe"),
            ["--offline-uninstall", "--attempt-dir", attempt], attempt), ForwardOnly: true);
    }
    private static MaintenanceStage[] Observe(UpdateInvocation invocation, MaintenanceStage[] stages) => stages.Select(stage => stage with
    {
        ExecuteAsync = async token =>
        {
            var item = stage.Id switch
            {
                "prepare-retry" => "准备外部重试入口",
                "stop-system-entries" => "移除服务与系统入口",
                "remove-managed-program" => "删除受管程序文件",
                "remove-selected-data" => invocation.PurgeData ? "删除业务数据目录" : "保留业务数据",
                _ => "移除卸载登记"
            };
            void Report(string status, string? message = null) => UpdatePackage.WriteAtomic(Path.Combine(invocation.AttemptRoot!, "updater", "progress.json"),
                new { stage = "uninstall", item, status, message, attemptId = invocation.AttemptId, time = DateTimeOffset.UtcNow });
            Report("running");
            try { await stage.ExecuteAsync(token); }
            catch (Exception error)
            {
                var reason = (error.HResult & 0xFFFF) switch { 5 => "权限不足", 32 or 33 => "文件被占用", _ => error.Message };
                Report("failed", item + "未完成：" + reason);
                throw;
            }
            Report("succeeded");
        }
    }).ToArray();

    private static async Task RunScriptAsync(UpdateInvocation invocation)
    {
        var attempt = invocation.AttemptRoot!;
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, WorkingDirectory = attempt, CreateNoWindow = true };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(attempt, "uninstall.ps1"),
            "-InstallRoot", invocation.InstallRoot!, "-DataRoot", invocation.DataRoot!, "-DesktopPath", invocation.DesktopPath!, "-StartupPath", invocation.StartupPath!, "-LockAlreadyHeld" }) start.ArgumentList.Add(arg);
#if NOVORA_UNINSTALL_FIXTURE
        start.ArgumentList.Add("-SystemFixture"); start.ArgumentList.Add(Path.Combine(UninstallFixture.Root!, "system-fixture.ps1"));
#endif
        start.Environment["NOVORA_UNINSTALL_ATTEMPT_DIR"] = attempt;
        start.Environment["NOVORA_PROGRESS_FILE"] = Path.Combine(attempt, "updater", "progress.json");
        start.Environment["NOVORA_ATTEMPT_ID"] = invocation.AttemptId;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动卸载脚本。");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException($"卸载系统入口脚本失败（退出码 {process.ExitCode}）。");
    }
    internal static void DeleteProgram(UninstallRequest request)
    {
        foreach (var name in request.ProgramFiles)
        {
            var file = UninstallRequest.ResolveFile(request.InstallRoot, name);
            if (Directory.Exists(file)) throw new InvalidDataException("受管文件被替换为目录：" + file);
            if (File.Exists(file)) File.Delete(file);
        }
        // Only prune empty parents named by the fixed inventory. Unknown root files are retained.
        foreach (var directory in request.ProgramFiles.Select(x => Path.GetDirectoryName(UninstallRequest.ResolveFile(request.InstallRoot, x)))
            .Where(x => x is not null).SelectMany(Parents).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(x => x.Length))
        {
            UninstallRequest.EnsureNoLinks(directory);
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory, false);
        }
        IEnumerable<string> Parents(string? directory)
        {
            while (directory is not null && UninstallRequest.Within(directory, request.InstallRoot))
            { yield return directory; if (UninstallRequest.Same(directory, request.InstallRoot)) break; directory = Path.GetDirectoryName(directory); }
        }
    }
    internal static void DeleteData(UninstallRequest request)
    {
        // Full-delete applies to this explicitly bound Novora data root, never the external attempt.
        DeleteTree(request.DataRoot);
    }
    private static void DeleteTree(string path)
    {
        UninstallRequest.EnsureNoLinks(path);
        if (!Directory.Exists(path)) { if (File.Exists(path)) File.Delete(path); return; }
        foreach (var entry in Directory.EnumerateFileSystemEntries(path)) DeleteTree(entry);
        Directory.Delete(path, false);
    }
    internal static void WriteResult(UpdateInvocation invocation, bool ok, string status, string? error = null) =>
        UpdatePackage.WriteAtomic(Path.Combine(invocation.AttemptRoot!, "updater", "result.json"), new
        { ok, exitCode = ok ? 0 : 1, status, error, operation = invocation.PurgeData ? "uninstall-full-delete" : "uninstall-preserve-data",
            attemptId = invocation.AttemptId, retryExecutable = Path.Combine(invocation.AttemptRoot!, "NovoraUninstall.exe"), time = DateTimeOffset.UtcNow });
}
