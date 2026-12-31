using Novora.Update;

namespace Novora.Updater;

internal static class OfflineInstallResult
{
    internal static void Write(UpdateInvocation invocation, string operation, bool registrationPending,
        string status, string? committedHealthStatus)
    {
        var pendingInitialization = status == "awaiting-initialization";
        var paused = pendingInitialization || status == "awaiting-client-launch";
        UpdatePackage.WriteAtomic(Path.Combine(invocation.OfflineUninstall ? invocation.InstallRoot! : invocation.AttemptRoot!, "updater", "result.json"),
            new { ok = !paused, exitCode = paused ? 10 : 0, status,
                version = invocation.Version, operation, metadataPending = registrationPending,
                healthStatus = pendingInitialization ? status : committedHealthStatus,
                time = DateTimeOffset.Now, attemptId = invocation.AttemptId });
    }
}
