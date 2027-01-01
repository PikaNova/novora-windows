using System.Text.Json;

namespace Novora.MaintenanceCore;

public sealed record PendingUninstallLocator(int Format, string AttemptId, string AttemptRoot, string JournalPath, string InstallRoot, string DataRoot);

/// <summary>All coordinator entry points observe an uninstall whose journal must live outside DataRoot.</summary>
public static class PendingUninstallGuard
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public static string LocatorPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NovoraUninstaller", "pending-uninstall.json");

    public static void EnsureAllowed(string currentJournalPath)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(LocatorPath)) return;
        MaintenancePathSecurity.ValidateFile(LocatorPath);
        var locator = JsonSerializer.Deserialize<PendingUninstallLocator>(File.ReadAllText(LocatorPath), JsonOptions)
            ?? throw new InvalidDataException("外部卸载定位记录无效。");
        ValidateLocator(locator, Path.GetDirectoryName(LocatorPath)!);
        MaintenancePathSecurity.ValidateDirectoryTree(locator.AttemptRoot, requireProtectedLeaf: true);
        var requestPath = Path.Combine(locator.AttemptRoot, "uninstall-request.json");
        MaintenancePathSecurity.ValidateFile(requestPath);
        using var request = JsonDocument.Parse(File.ReadAllText(requestPath));
        if (!Guid.TryParse(request.RootElement.GetProperty("attemptId").GetString(), out var requestId) ||
            requestId != Guid.Parse(locator.AttemptId) ||
            !Same(request.RootElement.GetProperty("installRoot").GetString()!, locator.InstallRoot) ||
            !Same(request.RootElement.GetProperty("dataRoot").GetString()!, locator.DataRoot))
            throw new InvalidDataException("外部卸载请求与定位记录不匹配。");
        MaintenanceJournal? pending = null;
        if (File.Exists(locator.JournalPath))
        {
            MaintenancePathSecurity.ValidateFile(locator.JournalPath);
            pending = new MaintenanceCoordinator(locator.JournalPath).ReadJournal();
            if (pending?.Checkpoint is not { } cp || cp.AttemptId != locator.AttemptId ||
                !Same(cp.AttemptRoot, locator.AttemptRoot) || !Same(cp.InstallRoot, locator.InstallRoot) || !Same(cp.DataRoot, locator.DataRoot))
                throw new InvalidDataException("外部卸载 journal 与定位记录不匹配。");
        }
        if (BlocksOtherJournal(currentJournalPath, locator, pending))
            throw new InvalidOperationException("存在尚未完成的卸载事务，请先从外部卸载重试入口继续：" + locator.AttemptRoot);
        if (pending?.Status == MaintenanceStatus.Succeeded) File.Delete(LocatorPath);
    }

    public static void ValidateLocator(PendingUninstallLocator locator, string bootstrapRoot)
    {
        if (locator.Format != 1 || !Guid.TryParseExact(locator.AttemptId, "D", out var id) || id == Guid.Empty ||
            !Same(Path.GetDirectoryName(locator.AttemptRoot)!, bootstrapRoot) || Path.GetFileName(locator.AttemptRoot) != "attempt-" + id.ToString("N") ||
            !Same(locator.JournalPath, Path.Combine(locator.AttemptRoot, "maintenance-transaction.json")))
            throw new InvalidDataException("外部卸载定位路径或身份无效。");
    }

    public static bool BlocksOtherJournal(string currentJournalPath, PendingUninstallLocator locator, MaintenanceJournal? pending) =>
        !Same(currentJournalPath, locator.JournalPath) && pending?.Status != MaintenanceStatus.Succeeded;

    private static bool Same(string left, string right) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);
}
