using System.Text.Json.Nodes;
using Novora.MaintenanceCore;

namespace Novora.Updater;

internal sealed class InstallRegistrationRecovery
{
    internal bool Pending { get; private set; } = true;

    internal static MaintenancePlan CreateInterruptedPlan(MaintenanceJournal previous, Func<JsonObject?> readCommittedInstall) => new(
        InstallRegistration.RetryPlanId, previous.TargetVersion,
        [ new MaintenanceStage("retire-interrupted-registration", _ => Task.CompletedTask) ],
        IsRecovery: true, RecoverablePlanIds: [InstallRegistration.RetryPlanId],
        // Keep the boot entry until the next plan completes registration. If metadata
        // was already persisted before interruption, automatic recovery may exit here.
        KeepRecoveryOnSuccess: () => readCommittedInstall()?["metadataPending"]?.GetValue<bool>() != false);

    internal MaintenancePlan CreateRetryPlan(string installRoot, string version, PayloadManifestIdentity payload,
        Func<JsonObject?> readCommittedInstall, Func<bool> finalizeMetadata) => new(
        InstallRegistration.RetryPlanId, version,
        [ new MaintenanceStage("finalize-metadata", _ =>
        {
            // Re-read the commit record and active pointer while holding the maintenance lock.
            var state = readCommittedInstall();
            if (state is null || !InstallRegistration.MatchesCommittedBuild(state, installRoot, version, payload))
                throw new InvalidOperationException("待登记的完整安装状态已变化，请重新运行安装器。");
            Pending = state["metadataPending"]?.GetValue<bool>() == true && finalizeMetadata();
            return Task.CompletedTask;
        }, _ => Task.CompletedTask) ], IsRecovery: true,
        RecoverablePlanIds: ["full-install-fresh", "full-install-existing", InstallRegistration.RetryPlanId],
        KeepRecoveryOnSuccess: () => Pending);
}
