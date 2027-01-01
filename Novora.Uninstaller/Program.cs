using System.Diagnostics;
using Novora.Updater;

namespace Novora.Uninstaller;

internal static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            if (args is ["--help"] or ["-h"])
            {
                Console.WriteLine("NovoraUninstall.exe --offline-uninstall --install-root <path> --data-root <path> --desktop-path <path> --startup-path <path> [--purge-data true] [--silent true]\n重试：NovoraUninstall.exe --offline-uninstall --attempt-dir <保留的外部attempt>");
                return 0;
            }
            var parentId = Environment.ProcessId;
            var parentOffset = Array.IndexOf(args, "--handoff-parent-pid");
            if (parentOffset >= 0)
            {
                if (parentOffset != args.Length - 2 || !int.TryParse(args[^1], out parentId) || parentId <= 0) throw new ArgumentException("卸载交接父进程无效。");
                args = args[..^2];
            }
            var attempt = PrepareAttempt(args);
            var start = new ProcessStartInfo(Path.Combine(attempt, "updater", "NovoraUpdater.exe"))
            { UseShellExecute = false, WorkingDirectory = attempt, CreateNoWindow = true };
            foreach (var arg in new[] { "--offline-uninstall", "--attempt-dir", attempt, "--parent-pid", parentId.ToString() }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动外部卸载事务。");
            Console.WriteLine("卸载事务已启动；最终回执：" + Path.Combine(attempt, "updater", "result.json"));
            return 0; // Handoff acknowledged, not an uninstall completion receipt. Exit releases the installed shim.
        }
        catch (Exception error) { Console.Error.WriteLine("Novora 卸载启动失败：" + error.Message); return 1; }
    }
    private static string PrepareAttempt(string[] args)
    {
        using var mutex = new Mutex(false, Novora.MaintenanceCore.MaintenanceCoordinator.DefaultMutexName);
        var held = false;
        try
        {
            try { held = mutex.WaitOne(0); } catch (AbandonedMutexException) { held = true; }
            if (!held) throw new Novora.MaintenanceCore.MaintenanceBusyException(Novora.MaintenanceCore.MaintenanceCoordinator.DefaultMutexName);
        string attempt;
        if (args is ["--offline-uninstall", "--attempt-dir", var retained])
            {
                attempt = Path.GetFullPath(retained);
                UninstallRequest.Read(attempt);
                UninstallRequest.RequirePublishedRequest(attempt);
                Novora.MaintenanceCore.PendingUninstallGuard.EnsureAllowed(Path.Combine(attempt, "maintenance-transaction.json"));
            }
            else
            {
                var request = UninstallRequest.Parse(args);
                attempt = UninstallRequest.FindPending(request.InstallRoot)!;
                if (attempt is not null)
                {
                    var previous = UninstallRequest.Read(attempt);
                    if (previous.PurgeData != request.PurgeData || !UninstallRequest.Same(previous.DataRoot, request.DataRoot))
                        throw new InvalidOperationException("未完成的卸载必须继续原数据删除选择。重试入口：" + Path.Combine(attempt, "NovoraUninstall.exe"));
                }
                else
                {
                    attempt = Path.Combine(UninstallRequest.BootstrapRoot, "attempt-" + request.AttemptId.ToString("N"));
                    Novora.MaintenanceCore.PendingUninstallGuard.EnsureAllowed(Path.Combine(attempt, "maintenance-transaction.json"));
                    var shared = new Novora.MaintenanceCore.MaintenanceCoordinator(Path.Combine(request.DataRoot, "config", "maintenance-transaction.json")).ReadJournal();
                    if (Novora.MaintenanceCore.MaintenanceCoordinator.NeedsRecovery(shared)) throw new Novora.MaintenanceCore.MaintenanceRecoveryRequiredException(shared!);
                    request = request.Snapshot();
                    UninstallRequest.ProtectDirectory(UninstallRequest.BootstrapRoot);
                    attempt = Path.Combine(UninstallRequest.BootstrapRoot, "attempt-" + request.AttemptId.ToString("N"));
                    UninstallRequest.ProtectDirectory(attempt);
                    // The fixed request follows the copy; only the locator publication below makes it runnable.
                    CopyTree(Path.Combine(request.InstallRoot, "updater"), Path.Combine(attempt, "updater"));
                    foreach (var name in new[] { "NovoraRecovery.exe", "uninstall.ps1", "operation-progress.ps1" })
                        CopyFile(Path.Combine(request.InstallRoot, name), Path.Combine(attempt, name));
                    // Copy this complete shim deployment, not just its apphost (framework-dependent dev builds).
                    foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.TopDirectoryOnly))
                        if (Path.GetFileName(file).StartsWith("NovoraUninstall", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(file).StartsWith("Novora.MaintenanceCore", StringComparison.OrdinalIgnoreCase))
                            CopyFile(file, Path.Combine(attempt, Path.GetFileName(file)));
                    if (!File.Exists(Path.Combine(attempt, "NovoraUninstall.exe"))) throw new FileNotFoundException("缺少外部重试启动器。");
                    request.Write(attempt);
                }
            }
        var prepared = UninstallRequest.Read(attempt);
        Novora.MaintenanceCore.PendingUninstallGuard.EnsureAllowed(Path.Combine(attempt, "maintenance-transaction.json"));
        prepared.WritePendingLocator(attempt);
        return attempt;
        }
        finally { if (held) mutex.ReleaseMutex(); }
    }
    private static void CopyFile(string source, string target)
    {
        UninstallRequest.EnsureNoLinks(source);
        if (UninstallFixture.Root is null) Novora.MaintenanceCore.MaintenancePathSecurity.ValidateFile(source);
        File.Copy(source, target, false);
    }
    private static void CopyTree(string source, string target)
    {
        UninstallRequest.ValidateDirectory(source);
        UninstallRequest.ProtectDirectory(target);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            UninstallRequest.EnsureNoLinks(entry);
            var destination = Path.Combine(target, Path.GetFileName(entry));
            if (Directory.Exists(entry)) CopyTree(entry, destination);
            else if (Path.GetFileName(entry) is not ("result.json" or "progress.json")) CopyFile(entry, destination);
        }
    }
}
