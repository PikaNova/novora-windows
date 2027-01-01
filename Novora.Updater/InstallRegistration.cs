using Microsoft.Win32;
using System.Security;
using System.Security.Principal;
using System.Text.RegularExpressions;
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

    internal sealed record UninstallUserPaths(string Desktop, string Startup);

    internal static IReadOnlyDictionary<string, object> Values(string installRoot, string version, string? dataRoot = null, UninstallUserPaths? userPaths = null)
    {
        var root = Path.GetFullPath(installRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var data = Path.GetFullPath(dataRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Novora"))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var desktop = userPaths?.Desktop ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var startup = userPaths?.Startup ?? Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        var uninstaller = Path.Combine(root, "NovoraUninstall.exe");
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
        var uninstaller = Path.Combine(root, "NovoraUninstall.exe");
        if (!File.Exists(uninstaller)) throw new FileNotFoundException("缺少稳定的 Novora 卸载入口，未更新应用和卸载登记。", uninstaller);
        UninstallUserPaths paths;
        using (var previous = Registry.LocalMachine.OpenSubKey(KeyPath))
            paths = ResolveUserPaths(root, dataRoot, previous?.GetValue("InstallLocation") as string, previous?.GetValue("UninstallString") as string,
                WindowsIdentity.GetCurrent().IsSystem, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.Startup));
        using var key = Registry.LocalMachine.CreateSubKey(KeyPath, writable: true)
            ?? throw new SecurityException("无法打开 Novora 应用登记项。");
        foreach (var (name, value) in Values(root, version, dataRoot, paths)) key.SetValue(name, value, value is int ? RegistryValueKind.DWord : RegistryValueKind.String);
    }

    // HKLM registration is machine-local authority; bind every extracted path to this installation.
    internal static UninstallUserPaths ResolveUserPaths(string installRoot, string dataRoot, string? registeredLocation,
        string? registeredCommand, bool systemAccount, string desktop, string startup)
    {
        if (registeredLocation is not null && Path.IsPathFullyQualified(registeredLocation) && UninstallRequest.Same(registeredLocation, installRoot) && registeredCommand is not null)
        {
            var match = Regex.Match(registeredCommand,
                """^"([^"\r\n]+)" --offline-uninstall --install-root "([^"\r\n]+)" --data-root "([^"\r\n]+)" --desktop-path "([^"\r\n]+)" --startup-path "([^"\r\n]+)"(?: --silent true)?$""");
            if (match.Success && Enumerable.Range(1, 5).All(i => Path.IsPathFullyQualified(match.Groups[i].Value)) &&
                (UninstallRequest.Same(match.Groups[1].Value, Path.Combine(installRoot, "NovoraUninstall.exe")) ||
                 UninstallRequest.Same(match.Groups[1].Value, Path.Combine(installRoot, "updater", "NovoraUpdater.exe"))) &&
                UninstallRequest.Same(match.Groups[2].Value, installRoot) && UninstallRequest.Same(match.Groups[3].Value, dataRoot))
                return new(match.Groups[4].Value, match.Groups[5].Value);
        }
        if (systemAccount)
            throw new InvalidOperationException("自动恢复缺少可验证的原用户快捷方式路径；应用登记保持待重试，请在原用户上下文运行安装器完成登记。");
        if (!Path.IsPathFullyQualified(desktop) || !Path.IsPathFullyQualified(startup))
            throw new InvalidOperationException("无法确定当前用户的桌面或启动目录，应用登记保持待重试。");
        return new(desktop, startup);
    }

    internal static void RedirectUninstall(string installRoot, string attempt)
    {
        if (UninstallFixture.Root is { } fixture)
        {
            File.WriteAllText(Path.Combine(fixture, "arp-retry.txt"), attempt);
            return;
        }
        using var key = Registry.LocalMachine.OpenSubKey(KeyPath, writable: true);
        if (key is null) return;
        ValidateLocation(key, installRoot);
        var command = Quote(Path.Combine(attempt, "NovoraUninstall.exe")) + " --offline-uninstall --attempt-dir " + Quote(attempt);
        key.SetValue("UninstallString", command);
        key.SetValue("QuietUninstallString", command);
    }

    internal static void Remove(string installRoot)
    {
        if (UninstallFixture.Root is { } fixture)
        {
            if (File.Exists(Path.Combine(fixture, "fail-arp"))) throw new IOException("fixture ARP removal failure");
            File.Delete(Path.Combine(fixture, "arp-retry.txt"));
            File.WriteAllText(Path.Combine(fixture, "arp-removed.txt"), installRoot);
            return;
        }
        using (var key = Registry.LocalMachine.OpenSubKey(KeyPath))
        {
            if (key is null) return;
            ValidateLocation(key, installRoot);
        }
        Registry.LocalMachine.DeleteSubKeyTree(KeyPath, throwOnMissingSubKey: false);
    }

    private static void ValidateLocation(RegistryKey key, string installRoot)
    {
        if (key.GetValue("InstallLocation") is not string location || !UninstallRequest.Same(location, installRoot))
            throw new InvalidOperationException("卸载登记指向其它安装目录，未修改该登记。");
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
