using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Novora.MaintenanceCore;

public sealed record MaintenanceRecoveryLaunch(string RecoveryExecutable, string HostExecutable, string[] Arguments, string? BundleRoot = null);

/// <summary>Task setup is completed before any maintenance stage can modify the installation.</summary>
[SupportedOSPlatform("windows")]
public static class MaintenanceRecoveryTask
{
    public static string TaskName(Guid transactionId) => @"\Novora\MaintenanceRecovery-" + transactionId.ToString("N");

    public static void ValidateLaunch(MaintenanceRecoveryLaunch launch)
    {
        if (!string.Equals(Path.GetFileName(launch.RecoveryExecutable), "NovoraRecovery.exe", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(launch.HostExecutable), "NovoraUpdater.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("恢复入口不是受支持的维护宿主。");
        MaintenancePathSecurity.ValidateFile(launch.RecoveryExecutable);
        MaintenancePathSecurity.ValidateFile(launch.HostExecutable);
        if (launch.BundleRoot is not null) MaintenancePathSecurity.ValidateDirectoryTree(launch.BundleRoot, requireProtectedLeaf: true);
    }

    public static void Register(string journalPath, MaintenanceJournal journal)
    {
        var launch = journal.Recovery ?? throw new InvalidDataException("缺少恢复宿主描述。");
        ValidateLaunch(launch);
        MaintenancePathSecurity.ValidateFile(journalPath);
        MaintenancePathSecurity.ValidateFile(RecoveryFlagStore.PathFor(journalPath));
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        var command = Quote(launch.RecoveryExecutable) + " --run --journal-path " + Quote(Path.GetFullPath(journalPath)) +
            " --transaction-id " + journal.TransactionId.ToString("D");
        foreach (var argument in new[] { "/Create", "/TN", TaskName(journal.TransactionId), "/TR", command,
            "/SC", "ONSTART", "/RU", "SYSTEM", "/RL", "HIGHEST", "/F" }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法注册维护恢复任务。");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException("维护恢复任务注册失败：" + error.GetAwaiter().GetResult() + output.GetAwaiter().GetResult());
    }

    public static void Unregister(Guid transactionId)
    {
        // Task Scheduler's HRESULT distinguishes an absent task from permission/service failures,
        // unlike locale-dependent schtasks output. Missing is an idempotent success.
        object? serviceObject = null;
        object? folderObject = null;
        try
        {
            serviceObject = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!);
            dynamic service = serviceObject!;
            service.Connect();
            folderObject = service.GetFolder(@"\Novora");
            dynamic folder = folderObject;
            folder.DeleteTask("MaintenanceRecovery-" + transactionId.ToString("N"), 0);
        }
        catch (COMException error) when (error.HResult is unchecked((int)0x80070002) or unchecked((int)0x80070003)) { }
        catch (COMException error) { throw new InvalidOperationException("维护恢复任务注销失败。", error); }
        finally
        {
            if (folderObject is not null) Marshal.FinalReleaseComObject(folderObject);
            if (serviceObject is not null) Marshal.FinalReleaseComObject(serviceObject);
        }
    }

    private static string Quote(string value)
    {
        var quoted = new StringBuilder("\"");
        var slashes = 0;
        foreach (var character in value)
        {
            if (character == '\\') { slashes++; continue; }
            if (character == '"') quoted.Append('\\', slashes * 2 + 1);
            else quoted.Append('\\', slashes);
            quoted.Append(character);
            slashes = 0;
        }
        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }
}
