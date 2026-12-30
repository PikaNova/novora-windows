using Microsoft.Win32;
using System.Security;
using System.Text.Json.Nodes;
using Novora.Update;

namespace Novora.Updater;

internal static class InstallRegistration
{
    internal const string AppId = "4B9F8E0C-7A58-4F2D-BF62-4E9E7F5E8C12";
    internal const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{" + AppId + "}_is1";
    internal const string RetryPlanId = "full-install-metadata";

    internal static bool MatchesCommittedBuild(JsonObject? state, string installRoot, string version, PayloadManifestIdentity payload)
    {
        // BuildId identifies the active application, not the whole installer payload.
        // The manifest also binds stable/root files outside the application directory.
        if (state?["phase"]?.GetValue<string>() != "completed" ||
            state["committedVersion"]?.GetValue<string>() != version ||
            !string.Equals(state["committedInstallRoot"]?.GetValue<string>(), Path.GetFullPath(installRoot), StringComparison.OrdinalIgnoreCase) ||
            state["committedBuildId"]?.GetValue<string>() != payload.BuildId ||
            state["committedManifestSha256"]?.GetValue<string>() != payload.ManifestSha256 ||
            !File.Exists(Path.Combine(installRoot, "active-version.json")))
            return false;
        var active = UpdateEngine.ReadActive(installRoot);
        return active.Version == version && active.BuildId == payload.BuildId &&
            Directory.Exists(Path.Combine(installRoot, active.Directory));
    }

    internal static bool CanRetry(JsonObject? state, string installRoot, string version, PayloadManifestIdentity payload) =>
        state?["metadataPending"]?.GetValue<bool>() == true &&
        MatchesCommittedBuild(state, installRoot, version, payload);

    internal static IReadOnlyDictionary<string, object> Values(string installRoot, string version, string? dataRoot = null)
    {
        var root = Path.GetFullPath(installRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var data = Path.GetFullPath(dataRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Novora"))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        var uninstaller = Path.Combine(root, "updater", "NovoraUpdater.exe");
        var command = BuildUninstallCommand(uninstaller, root, data, desktop, startup, silent: false);
        var quietCommand = BuildUninstallCommand(uninstaller, root, data, desktop, startup, silent: true);
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["DisplayName"] = "Novora 学校服务端",
            ["DisplayVersion"] = version,
            ["Publisher"] = "Novora",
            ["InstallLocation"] = root,
            ["DisplayIcon"] = Path.Combine(root, "favicon.ico"),
            ["UninstallString"] = command,
            ["QuietUninstallString"] = quietCommand,
            ["NoModify"] = 1,
            ["NoRepair"] = 1
        };
    }

    internal static void Register(string installRoot, string version, string dataRoot)
    {
        var root = Path.GetFullPath(installRoot);
        var uninstaller = Path.Combine(root, "updater", "NovoraUpdater.exe");
        if (!File.Exists(uninstaller)) throw new FileNotFoundException("缺少稳定的 Novora 卸载入口，未更新应用和卸载登记。", uninstaller);
        using var key = Registry.LocalMachine.CreateSubKey(KeyPath, writable: true)
            ?? throw new SecurityException("无法打开 Novora 应用登记项。");
        foreach (var (name, value) in Values(root, version, dataRoot)) key.SetValue(name, value, value is int ? RegistryValueKind.DWord : RegistryValueKind.String);
    }

    private static string BuildUninstallCommand(string executable, string installRoot, string dataRoot,
        string desktopPath, string startupPath, bool silent)
    {
        var command = $"{Quote(executable)} --offline-uninstall --install-root {Quote(installRoot)} --data-root {Quote(dataRoot)} " +
            $"--desktop-path {Quote(desktopPath)} --startup-path {Quote(startupPath)}";
        return silent ? command + " --silent true" : command;
    }

    private static string Quote(string value) => $"\"{value.Replace("\"", "\\\"")}\"";
}
