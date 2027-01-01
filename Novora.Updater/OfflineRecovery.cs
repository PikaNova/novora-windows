using Novora.MaintenanceCore;

namespace Novora.Updater;

/// <summary>Describe the already-confirmed invocation; recovery never changes interactive consent into silent consent.</summary>
internal static class OfflineRecovery
{
    internal static MaintenancePlan Attach(UpdateInvocation invocation, MaintenancePlan plan)
    {
        var handoff = LocalInstallHandoff.Read(invocation);
        var identity = handoff.Identity;
        var attempt = invocation.AttemptRoot!;
        var arguments = new List<string>
        {
            invocation.OfflineRepair ? "--offline-repair" : "--offline-full-install",
            "--install-root", invocation.InstallRoot!, "--data-root", invocation.DataRoot!,
            "--attempt-dir", attempt, "--version", invocation.Version!, "--attempt-id", invocation.AttemptId!,
            "--automatic-recovery", "true"
        };
        if (!invocation.OfflineRepair) arguments.AddRange(["--install-kind", invocation.InstallKind!]);
        if (invocation.Silent) arguments.AddRange(["--silent", "true"]);
        return plan with
        {
            Checkpoint = plan.Checkpoint ?? new MaintenanceCheckpoint(invocation.AttemptId!, attempt,
                invocation.InstallRoot!, invocation.DataRoot!, identity.BuildId, identity.ManifestSha256),
            Recovery = new MaintenanceRecoveryLaunch(Path.Combine(attempt, "NovoraRecovery.exe"),
                Path.Combine(attempt, "updater", "NovoraUpdater.exe"), arguments.ToArray(), handoff.BundleRoot)
        };
    }
}
