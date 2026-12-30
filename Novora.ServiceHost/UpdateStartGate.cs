using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Novora.Update;

namespace Novora.ServiceHost;

internal static class UpdateStartGate
{
    // The updater starts this service itself while state.json still reports these phases
    // (UpdateEngine.cs:99 verifies the new version, UpdateEngine.cs:148 verifies a recovery),
    // so they must stay startable or every update fails its own health check.
    private static bool IsUpdaterDrivenStart(string phase) => phase is "verifying" or "rolling-back";

    public static bool BlocksStart(string? phase) =>
        phase is not null && UpdateEngine.NeedsRecovery(phase) && !IsUpdaterDrivenStart(phase);

    public static UpdateState? ReadState(string path) => File.Exists(path)
        ? JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(path), UpdatePackage.Json)
        : null;

    public static bool BlocksInstallRecovery(string recoveryPath, string journalPath, string? serviceExecutable = null)
    {
        if (!File.Exists(recoveryPath)) return false;
        try
        {
            // Only a matching installed tree may start: the restored old tree,
            // the completed new tree, or the explicit pre-commit health window.
            using var recovery = JsonDocument.Parse(File.ReadAllText(recoveryPath));
            var wasRunning = recovery.RootElement.TryGetProperty("serviceWasRunning", out var serviceWasRunning) &&
                serviceWasRunning.ValueKind == JsonValueKind.True;
            if (File.Exists(journalPath))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(journalPath));
                var recoveryAttempt = recovery.RootElement.TryGetProperty("attemptId", out var recoveryId) && recoveryId.ValueKind == JsonValueKind.String
                    ? recoveryId.GetString()
                    : null;
                var journalAttempt = document.RootElement.TryGetProperty("attemptId", out var journalId) && journalId.ValueKind == JsonValueKind.String
                    ? journalId.GetString()
                    : null;
                if (recoveryAttempt is not null && string.Equals(recoveryAttempt, journalAttempt, StringComparison.Ordinal) &&
                    document.RootElement.TryGetProperty("phase", out var phase) && phase.ValueKind == JsonValueKind.String)
                {
                    if (document.RootElement.TryGetProperty("pendingVersion", out _))
                    {
                        if (!MatchesFreshInstall(recovery.RootElement, document.RootElement, journalPath, serviceExecutable ?? Environment.ProcessPath))
                            return true;
                        if (phase.GetString() == "initialization-health-starting")
                            return !HasLiveInitializationHost(document.RootElement);
                        return phase.GetString() != "completed" || Text(document.RootElement, "healthStatus") != "verified" ||
                            Text(document.RootElement, "committedVersion") != Text(document.RootElement, "pendingVersion") ||
                            Text(document.RootElement, "committedBuildId") != Text(document.RootElement, "pendingBuildId") ||
                            !string.Equals(Text(document.RootElement, "committedInstallRoot"), Text(document.RootElement, "pendingInstallRoot"), StringComparison.OrdinalIgnoreCase);
                    }
                    if (phase.GetString() is "health-starting" or "services-started" or "health-checked")
                        return !HasLiveHealthHost(document.RootElement);
                    if (wasRunning && phase.GetString() is ("rollback-files-restored" or "commit-files-ready" or "completed" or "rolled-back"))
                        return false;
                }
            }
        }
        catch
        {
            // A corrupt or unreadable recovery record is a block, not permission
            // to start an unverified program tree.
        }
        return true;
    }

    private static string? Text(JsonElement state, string key) =>
        state.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool MatchesFreshInstall(JsonElement recovery, JsonElement journal, string journalPath, string? executable)
    {
        var install = Text(journal, "pendingInstallRoot");
        var data = Text(journal, "pendingDataRoot");
        var version = Text(journal, "pendingVersion");
        var build = Text(journal, "pendingBuildId");
        if (install is null || data is null || version is null || build is null || executable is null ||
            !Path.IsPathFullyQualified(install) || !Path.IsPathFullyQualified(data) ||
            !Guid.TryParseExact(Text(journal, "attemptId"), "D", out var attempt) || attempt == Guid.Empty ||
            !Version.TryParse(version, out var parsed) || parsed.Revision >= 0 || parsed.Build < 0 || parsed.ToString(3) != version ||
            build.Length != 12 || build.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            !string.Equals(install, Text(recovery, "installRoot"), StringComparison.OrdinalIgnoreCase) ||
            version != Text(recovery, "targetVersion") || !string.IsNullOrEmpty(Text(recovery, "servicePathName")) ||
            !string.Equals(journalPath, Path.Combine(data, "config", "windows-install-state.json"), StringComparison.OrdinalIgnoreCase))
            return false;
        using var active = JsonDocument.Parse(File.ReadAllText(Path.Combine(install, "active-version.json")));
        var directory = $"versions/{version}-{build}";
        return Text(active.RootElement, "version") == version && Text(active.RootElement, "buildId") == build &&
            Text(active.RootElement, "directory") == directory &&
            string.Equals(executable, Path.Combine(install, "versions", $"{version}-{build}", "NovoraServiceHost.exe"), StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasLiveInitializationHost(JsonElement journal)
    {
        if (!OperatingSystem.IsWindows() || Text(journal, "healthStatus") != "pending" ||
            !Guid.TryParseExact(Text(journal, "healthLeaseId"), "D", out var id) || id == Guid.Empty ||
            !EventWaitHandleAcl.TryOpenExisting(@"Global\Novora.InitializationHealth-" + id.ToString("D"),
                EventWaitHandleRights.Synchronize | EventWaitHandleRights.ReadPermissions, out var lease))
            return false;
        using (lease)
        {
            var owner = lease!.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
            return owner is SecurityIdentifier sid &&
                (sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || sid.IsWellKnown(WellKnownSidType.LocalSystemSid));
        }
    }

    private static bool HasLiveHealthHost(JsonElement journal) =>
        OperatingSystem.IsWindows() &&
        journal.TryGetProperty("healthStatus", out var health) && health.ValueKind == JsonValueKind.String &&
        health.GetString() is ("pending" or "verified") &&
        journal.TryGetProperty("healthLeaseId", out var lease) && lease.ValueKind == JsonValueKind.String &&
        Guid.TryParseExact(lease.GetString(), "D", out var leaseId) && FullInstallHealthLease.Exists(leaseId);
}
