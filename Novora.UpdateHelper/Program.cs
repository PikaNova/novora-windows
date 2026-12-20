using System.Diagnostics;
using Novora.Update;
using Novora.MaintenanceCore;

try
{
    var argsMap = ParseArguments(args);
    var installRoot = Path.GetFullPath(Required(argsMap, "--install-root"));
    var journalPath = Path.GetFullPath(Required(argsMap, "--journal"));
    if (!int.TryParse(Required(argsMap, "--parent-pid"), out var parentId) || parentId <= 0 || parentId == Environment.ProcessId)
        throw new InvalidDataException("Updater parent process ID is invalid.");

    var executable = Path.GetFullPath(Environment.ProcessPath ?? throw new InvalidOperationException("Cannot resolve helper executable path."));
    var expectedUpdaterDirectory = Path.Combine(installRoot, "updater");
    if (!Path.GetDirectoryName(executable)!.TrimEnd(Path.DirectorySeparatorChar).Equals(expectedUpdaterDirectory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Helper is not running from this install root's updater directory.");
    RejectReparse(installRoot);
    RejectReparse(expectedUpdaterDirectory);
    RejectReparse(executable);

    await WaitForParentExitAsync(parentId);
    var dataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Novora");
    var coordinator = new MaintenanceCoordinator(Path.Combine(dataRoot, "config", "maintenance-transaction.json"));
    var journal = await coordinator.RunAsync(new MaintenancePlan("updater-helper-replacement", null,
        [ new MaintenanceStage("replace-updater-after-parent-exit", token =>
            WindowsComponentUpdateEngine.ReplayPendingUpdaterReplacementAsync(journalPath, installRoot, token),
            token => WindowsComponentUpdateEngine.RecoverUpdaterHelperJournalAsync(journalPath, installRoot, token)) ]));
    if (journal.Status != MaintenanceStatus.Succeeded)
        throw new InvalidOperationException(journal.RecoveryFailure ?? journal.Failure ?? "Updater helper replacement did not complete.");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static Dictionary<string, string> ParseArguments(string[] args)
{
    if (args.Length != 6) throw new ArgumentException("Expected --journal, --install-root, and --parent-pid.");
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var i = 0; i < args.Length; i += 2)
    {
        if (args[i] is not ("--journal" or "--install-root" or "--parent-pid") || !result.TryAdd(args[i], args[i + 1]))
            throw new ArgumentException("Helper arguments are invalid or duplicated.");
    }
    return result;
}

static string Required(Dictionary<string, string> args, string key) =>
    args.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
        ? value
        : throw new ArgumentException($"Missing required argument: {key}");

static async Task WaitForParentExitAsync(int processId)
{
    while (true)
    {
        try
        {
            using var parent = Process.GetProcessById(processId);
            await parent.WaitForExitAsync();
            return;
        }
        catch (ArgumentException)
        {
            return;
        }
        catch (InvalidOperationException)
        {
            return;
        }
    }
}

static void RejectReparse(string path)
{
    if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        throw new InvalidDataException("Helper path cannot be a reparse point.");
}
