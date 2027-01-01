using System.Diagnostics;
using System.Security.AccessControl;
using System.Text.Json;
using System.Text.Json.Nodes;
using Novora.Update;
using Novora.Updater;
using Novora.MaintenanceCore;

internal static class MaintenanceRecoveryFixtures
{
    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("novora-recovery-fixture-").FullName;
        var journalPath = Path.Combine(root, "maintenance-transaction.json");
        var coordinator = new MaintenanceCoordinator(journalPath, "Novora.Recovery.Tests." + Guid.NewGuid().ToString("N"));
        try
        {
            var inspected = false;
            var completed = await coordinator.RunAsync(new MaintenancePlan("identity", null,
            [ new("inspect", _ =>
                {
                    var journal = coordinator.ReadJournal()!;
                    var owner = MaintenanceLockLease.Read(Path.Combine(root, "current.lock"))!;
                    var flag = RecoveryFlagStore.Read(journalPath)!;
                    Check(owner.OperationId == journal.TransactionId && RecoveryFlagStore.Matches(flag, journal, journalPath),
                        "lock and recovery marker bind to the actual journal before the first stage");
                    Check(MaintenanceLockLease.IsOwnedByLiveProcess(owner), "live lock owner includes process start time");
                    Check(!MaintenanceLockLease.IsOwnedByLiveProcess(owner with { ProcessStartTimeUtc = owner.ProcessStartTimeUtc.AddSeconds(-1) }),
                        "a reused PID with a different start time is stale");
                    Check(!RecoveryFlagStore.Matches(flag with { TransactionId = Guid.NewGuid() }, journal, journalPath),
                        "a stale recovery marker cannot select a different transaction");
                    inspected = true;
                    return Task.CompletedTask;
                }) ]));
            Check(inspected && completed.Status == MaintenanceStatus.Succeeded && !File.Exists(RecoveryFlagStore.PathFor(journalPath)) &&
                !File.Exists(Path.Combine(root, "current.lock")), "successful maintenance retires its marker and lock");

            var pendingId = Guid.NewGuid();
            var pendingAttempt = Path.Combine(root, "attempt-" + pendingId.ToString("N"));
            var locator = new PendingUninstallLocator(1, pendingId.ToString("D"), pendingAttempt,
                Path.Combine(pendingAttempt, "maintenance-transaction.json"), "program", "data");
            PendingUninstallGuard.ValidateLocator(locator, root);
            Check(PendingUninstallGuard.BlocksOtherJournal(journalPath, locator, null),
                "a prepared external uninstall blocks an unrelated journal before its first stage");
            Check(!PendingUninstallGuard.BlocksOtherJournal(locator.JournalPath, locator, null) &&
                !PendingUninstallGuard.BlocksOtherJournal(journalPath, locator, completed),
                "the owning uninstall can continue and a completed uninstall releases the cross-journal gate");

            var cp = new MaintenanceCheckpoint(Guid.NewGuid().ToString("D"), root, "program", "data", "build", "manifest");
            var automaticJournalPath = Path.Combine(root, "automatic-result.json");
            RecoveryFlagStore.Write(automaticJournalPath, completed, resumeAfterSuccess: true);
            Check(!RecoveryFlagStore.RecordAutomaticExit(automaticJournalPath, Guid.NewGuid(), 1) &&
                !RecoveryFlagStore.Read(automaticJournalPath)!.AutomaticRetryBlocked,
                "a stale automatic host cannot block a different transaction");
            Check(!RecoveryFlagStore.RecordAutomaticExit(automaticJournalPath, completed.TransactionId, 10),
                "waiting for a user session is not a failed automatic attempt");
            Check(RecoveryFlagStore.RecordAutomaticExit(automaticJournalPath, completed.TransactionId, 0) &&
                RecoveryFlagStore.Read(automaticJournalPath)!.AutomaticRetryBlocked,
                "successful application exit with registration still pending stops further automatic retries");
            RecoveryFlagStore.Clear(automaticJournalPath);
            Check(!RecoveryFlagStore.RecordAutomaticExit(automaticJournalPath, completed.TransactionId, 0),
                "a fully completed automatic attempt needs no manual recovery marker");
            var firstRuns = 0;
            var retryRuns = 0;
            var fail = true;
            var rollbackRan = false;
            var plan = new MaintenancePlan("uninstall-preserve-data", null,
            [ new("stop", _ => { firstRuns++; return Task.CompletedTask; }),
              new("remove-program", _ => { retryRuns++; return fail ? Task.FromException(new IOException("occupied fixture")) : Task.CompletedTask; },
                  _ => { rollbackRan = true; return Task.CompletedTask; }) ],
                Checkpoint: cp, CanContinue: _ => true, ForwardOnly: true);
            var failed = await coordinator.RunAsync(plan);
            Check(failed.Status == MaintenanceStatus.RecoveryRequired && failed.CompletedStages.SequenceEqual(["stop"]) &&
                failed.FailedStage == "remove-program" && failed.RecoveryFailure is null && !rollbackRan,
                "forward-only uninstall records a retryable stage without pretending to roll back deleted files");
            var marker = RecoveryFlagStore.Read(journalPath)!;
            RecoveryFlagStore.BlockAutomaticRetry(journalPath, marker);
            Check(RecoveryFlagStore.Read(journalPath)!.AutomaticRetryBlocked, "a failed automatic attempt requires a manual retry");
            fail = false;
            var resumed = await coordinator.RunAsync(plan);
            Check(resumed.Status == MaintenanceStatus.Succeeded && resumed.TransactionId == failed.TransactionId && firstRuns == 1 && retryRuns == 2,
                "manual retry keeps the original transaction and skips completed uninstall stages");

            // Simulate loss of power between the last durable stage completion and the terminal write.
            File.WriteAllText(journalPath, JsonSerializer.Serialize(resumed with { Status = MaintenanceStatus.Running }));
            resumed = await coordinator.RunAsync(plan);
            Check(resumed.Status == MaintenanceStatus.Succeeded && firstRuns == 1 && retryRuns == 2,
                "a fully executed uninstall can finish its terminal write without repeating destructive stages");

            await TestRegistrationRecoveryAsync(root, cp);

            if (OperatingSystem.IsWindows())
            {
                var dataRoot = Path.Combine(root, "data");
                var attemptRoot = Path.Combine(dataRoot, "Updates", "attempt-fixture");
                var installRoot = Path.Combine(root, "program");
                var installCp = cp with { AttemptRoot = attemptRoot, InstallRoot = installRoot, DataRoot = dataRoot,
                    BuildId = new string('a', 12), ManifestSha256 = new string('b', 64) };
                var launch = new MaintenanceRecoveryLaunch(Path.Combine(attemptRoot, "NovoraRecovery.exe"),
                    Path.Combine(attemptRoot, "updater", "NovoraUpdater.exe"),
                    ["--offline-full-install", "--automatic-recovery", "true", "--attempt-id", installCp.AttemptId,
                        "--version", "2.8.5", "--attempt-dir", attemptRoot, "--install-root", installRoot,
                        "--data-root", dataRoot, "--install-kind", "existing"], attemptRoot + "-bundle");
                var installJournal = resumed with { PlanId = "install-metadata-registration", TargetVersion = "2.8.5", Checkpoint = installCp, Recovery = launch };
                using var consent = JsonDocument.Parse(JsonSerializer.Serialize(new { format = 1, attemptId = installCp.AttemptId,
                    attemptRoot, installRoot, dataRoot, version = "2.8.5", buildId = installCp.BuildId, manifestSha256 = installCp.ManifestSha256,
                    operation = "full-install", installKind = "existing", silent = false, confirmationMode = "interactive",
                    confirmationSource = "setup-install-action", confirmedAt = DateTimeOffset.UtcNow.ToString("o") }));
                MaintenanceRecoveryEvidence.ValidateHandoff(installJournal, consent.RootElement);
                Check(true, "post-commit recovery keeps the original interactive confirmation identity");
                Reject(() => MaintenanceRecoveryEvidence.ValidateHandoff(installJournal with
                    { Recovery = launch with { Arguments = [..launch.Arguments, "--silent", "true"] } }, consent.RootElement),
                    "background recovery cannot silently change interactive consent");
                Reject(() => MaintenanceRecoveryEvidence.ValidateHandoff(installJournal with
                    { Checkpoint = installCp with { ManifestSha256 = new string('c', 64) } }, consent.RootElement),
                    "recovery handoff remains bound to the original payload manifest");

                var trusted = new DirectorySecurity();
                trusted.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)");
                MaintenancePathSecurity.ValidateAcl(trusted, -1, false, true);
                var writable = new DirectorySecurity();
                writable.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;BU)");
                try
                {
                    MaintenancePathSecurity.ValidateAcl(writable, MaintenancePathSecurity.WriteRights, false, false);
                    throw new Exception("FAIL: writable recovery path accepted");
                }
                catch (UnauthorizedAccessException) { Check(true, "shared handoff validation rejects non-admin write access"); }
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task TestRegistrationRecoveryAsync(string root, MaintenanceCheckpoint checkpoint)
    {
        const string version = "2.8.6";
        var directory = Directory.CreateDirectory(Path.Combine(root, "registration")).FullName;
        var journalPath = Path.Combine(directory, "maintenance-transaction.json");
        var mutexName = "Novora.Registration.Tests." + Guid.NewGuid().ToString("N");
        MaintenanceCoordinator Coordinator() => new(journalPath, mutexName);
        var coordinator = Coordinator();
        var payload = new PayloadManifestIdentity(new string('a', 12), new string('b', 64));
        var activeDirectory = "versions/" + version + "-" + payload.BuildId;
        Directory.CreateDirectory(Path.Combine(directory, activeDirectory));
        UpdatePackage.WriteAtomic(Path.Combine(directory, "active-version.json"), new ActiveVersion(version, activeDirectory, payload.BuildId));
        var statePath = Path.Combine(directory, "windows-install-state.json");
        var state = new JsonObject
        {
            ["phase"] = "completed", ["committedVersion"] = version, ["committedInstallRoot"] = directory,
            ["committedBuildId"] = payload.BuildId, ["committedManifestSha256"] = payload.ManifestSha256,
            ["metadataPending"] = true
        };
        UpdatePackage.WriteAtomic(statePath, state);
        var interrupted = new MaintenanceJournal(1, Guid.NewGuid(), InstallRegistration.RetryPlanId, version,
            MaintenanceStatus.Running, "finalize-metadata", [], null, null, null, false, DateTimeOffset.UtcNow,
            checkpoint with { InstallRoot = directory });
        File.WriteAllText(journalPath, JsonSerializer.Serialize(interrupted));
        RecoveryFlagStore.Write(journalPath, interrupted, resumeAfterSuccess: true);

        void CheckMarker(string message)
        {
            var flag = RecoveryFlagStore.Read(journalPath);
            Check(flag is { ResumeAfterSuccess: true } && RecoveryFlagStore.Matches(flag, coordinator.ReadJournal()!, journalPath), message);
        }

        // Use the production plans without a Recovery launch: the fixture must never register OS tasks.
        MaintenancePlan Retire(MaintenanceJournal previous) => InstallRegistrationRecovery.CreateInterruptedPlan(previous, () => JsonNode.Parse(File.ReadAllText(statePath))!.AsObject())
            with { Checkpoint = interrupted.Checkpoint };
        var retire = Retire(interrupted);
        var retireStage = retire.Stages.Single();
        retire = retire with { Stages = [retireStage with { ExecuteAsync = token =>
        {
            CheckMarker("interrupted registration keeps a resumable marker during retirement");
            return retireStage.ExecuteAsync(token);
        } }] };
        var retired = await coordinator.RunAsync(retire);
        Check(retired.Status == MaintenanceStatus.Succeeded, "interrupted registration retires without changing the application");
        CheckMarker("successful retirement preserves the boot recovery entry across the gap before registration");

        // A new process sees the terminal retirement journal plus ResumeAfterSuccess and can retry.
        coordinator = Coordinator();
        var finalizeRuns = 0;
        JsonObject? ReadState()
        {
            CheckMarker("registration rechecks the committed build with recovery still armed");
            return JsonNode.Parse(File.ReadAllText(statePath))!.AsObject();
        }
        MaintenancePlan Retry(InstallRegistrationRecovery registration, Func<bool> finalize) =>
            registration.CreateRetryPlan(directory, version, payload, ReadState, finalize) with { Checkpoint = interrupted.Checkpoint };
        var pending = new InstallRegistrationRecovery();
        MaintenanceJournal? interruptedRetry = null;
        var retried = await coordinator.RunAsync(Retry(pending, () =>
        {
            interruptedRetry = coordinator.ReadJournal();
            finalizeRuns++;
            return true;
        }));
        Check(retried.Status == MaintenanceStatus.Succeeded && pending.Pending && finalizeRuns == 1,
            "the actual registration retry reports a nonfatal metadata failure as pending");
        CheckMarker("pending registration preserves recovery after its terminal journal write");
        Check(RecoveryFlagStore.RecordAutomaticExit(journalPath, retried.TransactionId, 0) &&
            RecoveryFlagStore.Read(journalPath)!.AutomaticRetryBlocked,
            "pending registration stops further automatic attempts even after exit zero");

        // Replay the actual in-stage journal as if power failed inside the metadata callback.
        File.WriteAllText(journalPath, JsonSerializer.Serialize(interruptedRetry));
        RecoveryFlagStore.Write(journalPath, interruptedRetry!, resumeAfterSuccess: true);
        coordinator = Coordinator();
        retired = await coordinator.RunAsync(Retire(coordinator.ReadJournal()!));
        Check(retired.Status == MaintenanceStatus.Succeeded && finalizeRuns == 1,
            "power loss during the successor retry can retire again without replaying application stages");
        CheckMarker("a second interrupted-registration retirement keeps the successor retry reachable");

        // Manual recovery remains available; changing the committed build after plan creation must fail closed.
        var mismatch = new InstallRegistrationRecovery();
        var mismatchedPlan = Retry(mismatch, () => { finalizeRuns++; return false; });
        state["committedBuildId"] = new string('c', 12);
        UpdatePackage.WriteAtomic(statePath, state);
        var failed = await coordinator.RunAsync(mismatchedPlan);
        Check(failed.Status == MaintenanceStatus.RecoveryRequired && failed.RecoveryFailure is not null && finalizeRuns == 1,
            "registration revalidates the durable commit under the lock before invoking metadata writes");
        CheckMarker("a failed registration retry retains its recovery marker");
        Check(RecoveryFlagStore.RecordAutomaticExit(journalPath, failed.TransactionId, 2) &&
            RecoveryFlagStore.Read(journalPath)!.AutomaticRetryBlocked,
            "a failed automatic registration attempt requires manual recovery");

        // Restore the exact build and simulate an explicit manual retry through both production plans.
        state["committedBuildId"] = payload.BuildId;
        UpdatePackage.WriteAtomic(statePath, state);
        retired = await coordinator.RunAsync(Retire(failed));
        CheckMarker("manual retirement preserves recovery after an automatic registration failure");
        var manual = new InstallRegistrationRecovery();
        var completed = await coordinator.RunAsync(Retry(manual, () =>
        {
            finalizeRuns++;
            state["metadataPending"] = false;
            UpdatePackage.WriteAtomic(statePath, state);
            return false;
        }));
        Check(retired.Status == MaintenanceStatus.Succeeded && completed.Status == MaintenanceStatus.Succeeded &&
            !manual.Pending && finalizeRuns == 2 && !File.Exists(RecoveryFlagStore.PathFor(journalPath)),
            "manual registration success clears recovery only after metadata is durably complete");
        var alreadyComplete = new InstallRegistrationRecovery();
        completed = await coordinator.RunAsync(Retry(alreadyComplete, () => throw new Exception("metadata must not run twice")));
        Check(completed.Status == MaintenanceStatus.Succeeded && !alreadyComplete.Pending &&
            !File.Exists(RecoveryFlagStore.PathFor(journalPath)), "already-complete metadata is not registered again");

        // Automatic Program exits early if the prior metadata write already completed.
        // Retirement must clean up in that case, rather than leave a spurious manual-retry marker.
        interrupted = completed with { Status = MaintenanceStatus.Running, CurrentStage = "finalize-metadata", CompletedStages = [] };
        File.WriteAllText(journalPath, JsonSerializer.Serialize(interrupted));
        RecoveryFlagStore.Write(journalPath, interrupted, resumeAfterSuccess: true);
        retired = await coordinator.RunAsync(Retire(interrupted));
        Check(retired.Status == MaintenanceStatus.Succeeded && !File.Exists(RecoveryFlagStore.PathFor(journalPath)),
            "retirement clears recovery when the interrupted retry already persisted metadata completion");
    }

    private static void Reject(Action action, string message)
    {
        try { action(); } catch (InvalidDataException) { Check(true, message); return; }
        throw new Exception("FAIL: " + message);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("FAIL: " + message);
        Console.WriteLine("PASS: " + message);
    }
}
