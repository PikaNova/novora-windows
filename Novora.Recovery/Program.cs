using System.Diagnostics;
using System.Text.Json;
using Novora.MaintenanceCore;

string? trustedJournal = null;
Guid transactionId = Guid.Empty;
RecoveryFlag? activeFlag = null;
try
{
    if (args.Length == 0 || args is ["--help"])
    {
        Console.WriteLine("NovoraRecovery --run --journal-path <protected-journal> --transaction-id <guid>");
        return 0;
    }
    if (args.Length != 5 || args[0] != "--run" || args[1] != "--journal-path" || args[3] != "--transaction-id" ||
        !Guid.TryParseExact(args[4], "D", out transactionId)) throw new ArgumentException("恢复入口参数无效。");
    var journalPath = Path.GetFullPath(args[2]);
    MaintenancePathSecurity.ValidateDirectoryTree(Path.GetDirectoryName(journalPath)!);
    var flagPath = RecoveryFlagStore.PathFor(journalPath);
    if (!File.Exists(flagPath))
    {
        MaintenanceRecoveryTask.Unregister(transactionId);
        return 0;
    }
    MaintenancePathSecurity.ValidateFile(flagPath);
    MaintenancePathSecurity.ValidateFile(journalPath);
    trustedJournal = journalPath;
    var flag = RecoveryFlagStore.Read(journalPath) ?? throw new InvalidDataException("恢复标记无效。");
    var journal = new MaintenanceCoordinator(journalPath).ReadJournal() ?? throw new InvalidDataException("恢复事务不存在。");
    if (flag.TransactionId != transactionId || journal.TransactionId != transactionId)
    {
        // A stale task must never alter a newer transaction's marker.
        MaintenanceRecoveryTask.Unregister(transactionId);
        return 0;
    }
    if (!RecoveryFlagStore.Matches(flag, journal, journalPath)) throw new InvalidDataException("恢复标记与事务身份不匹配。");
    activeFlag = flag;
    if (flag.AutomaticRetryBlocked || journal.RecoveryFailure is not null)
    {
        Log("manual-recovery-required", journal.RecoveryFailure ?? journal.Failure);
        return 2;
    }
    if (journal.Status == MaintenanceStatus.AwaitingInitialization)
    {
        Log("awaiting-user-session", "请从开始菜单继续初始化或客户端启动交接。");
        return 0;
    }
    if (!MaintenanceCoordinator.NeedsRecovery(journal) && !(journal.Status == MaintenanceStatus.Succeeded && flag.ResumeAfterSuccess))
    {
        MaintenanceRecoveryTask.Unregister(transactionId);
        RecoveryFlagStore.Clear(journalPath);
        Log("terminal-cleanup-completed");
        return 0;
    }

    var identity = MaintenanceLockLease.Read(Path.Combine(Path.GetDirectoryName(journalPath)!, "current.lock"));
    if (identity is not null && MaintenanceLockLease.IsOwnedByLiveProcess(identity)) { Log("host-still-running"); return 0; }
    // Only the coordinator advances state. This probe avoids starting an unnecessary host,
    // and the host rechecks the journal while holding the same mutex before doing work.
    using (var mutex = new Mutex(false, MaintenanceCoordinator.DefaultMutexName))
    {
        try { if (!mutex.WaitOne(0)) { Log("maintenance-busy"); return 0; } }
        catch (AbandonedMutexException) { }
        mutex.ReleaseMutex();
    }
    MaintenanceRecoveryEvidence.Validate(journal);
    var launch = journal.Recovery!;
    var start = new ProcessStartInfo(launch.HostExecutable)
    { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(launch.HostExecutable)! };
    foreach (var argument in launch.Arguments) start.ArgumentList.Add(argument);
    if (launch.BundleRoot is not null) start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = launch.BundleRoot;
    Log("host-starting", journal.PlanId);
    using var child = Process.Start(start) ?? throw new InvalidOperationException("无法启动恢复宿主。");
    child.WaitForExit();
    Log("host-exited", child.ExitCode.ToString());
    if (RecoveryFlagStore.RecordAutomaticExit(journalPath, transactionId, child.ExitCode))
        Log("manual-recovery-required", "自动恢复仍有未完成步骤，请从原用户会话继续。");
    return child.ExitCode;
}
catch (Exception error)
{
    Console.Error.WriteLine("Novora 恢复未完成：" + error.Message);
    Log("recovery-failed", error.Message);
    if (trustedJournal is not null && activeFlag is not null)
    {
        try
        {
            var current = RecoveryFlagStore.Read(trustedJournal);
            if (current?.TransactionId == transactionId) RecoveryFlagStore.BlockAutomaticRetry(trustedJournal, current);
        }
        catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException or JsonException)
        { Console.Error.WriteLine("无法保存自动恢复停止标记：" + writeError.Message); }
    }
    return 2;
}

void Log(string stage, string? message = null)
{
    var line = JsonSerializer.Serialize(new { time = DateTimeOffset.UtcNow, transactionId, stage, message });
    Console.WriteLine(line);
    if (trustedJournal is null) return;
    try { File.AppendAllText(Path.Combine(Path.GetDirectoryName(trustedJournal)!, "recovery.log"), line + Environment.NewLine); }
    catch (IOException) { }
}
