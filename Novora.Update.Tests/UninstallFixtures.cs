using Novora.MaintenanceCore;
using Novora.Updater;
using System.Text.Json;

internal static class UninstallFixtures
{
    internal static Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "NovoraUninstallFixtures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var install = Path.Combine(root, "install");
            var data = Path.Combine(root, "data");
            string[] Arguments(params string[] extra) => ["--offline-uninstall", "--install-root", install, "--data-root", data,
                "--desktop-path", Path.Combine(root, "desktop"), "--startup-path", Path.Combine(root, "startup"), ..extra];
            var preserve = UninstallRequest.Parse(Arguments());
            Check(!preserve.PurgeData && !preserve.Silent, "default preserves data and interactive consent");
            Check(UninstallRequest.Parse(Arguments("--purge-data", "true")).PurgeData, "full-delete requires explicit true");
            Reject(() => UninstallRequest.Parse(Arguments("--purge-data", "false")), "invalid purge disposition is rejected");
            var id = Guid.NewGuid();
            var attempt = Path.Combine(root, "attempt-" + id.ToString("N"));
            var invocation = UpdateInvocation.Parse(Arguments());
            Check(invocation.OfflineUninstall, "legacy argument zero remains offline-uninstall");
            var request = preserve with { AttemptId = id, ProgramFiles = ["managed/file.bin", "NovoraUninstall.exe"] };
            invocation = invocation with { AttemptRoot = attempt, AttemptId = id.ToString("D") };
            var plan = UninstallTransaction.CreatePlan(invocation, request);
            Check(plan.ForwardOnly && !plan.IsRecovery && plan.CanContinue is not null && plan.Checkpoint?.AttemptId == id.ToString("D"), "one forward-only checkpointed plan resumes without compensation");
            Check(plan.Recovery is { } recovery && recovery.RecoveryExecutable == Path.Combine(attempt, "NovoraRecovery.exe") &&
                recovery.HostExecutable == Path.Combine(attempt, "updater", "NovoraUpdater.exe") &&
                recovery.Arguments.SequenceEqual(new[] { "--offline-uninstall", "--attempt-dir", attempt }), "recovery uses retained external host and fixed request, not alternate purge CLI");
            Check(plan.Stages.Select(x => x.Id).SequenceEqual(new[] { "prepare-retry", "stop-system-entries", "remove-managed-program", "remove-selected-data", "remove-arp" }), "system, program, data and ARP stages share one coordinator plan");
            var locator = new PendingUninstallLocator(1, id.ToString("D"), attempt, Path.Combine(attempt, "maintenance-transaction.json"), install, data);
            PendingUninstallGuard.ValidateLocator(locator, root);
            var otherJournal = Path.Combine(data, "config", "maintenance-transaction.json");
            var pending = new MaintenanceJournal(1, Guid.NewGuid(), plan.Id, null, MaintenanceStatus.RecoveryRequired,
                "remove-selected-data", ["prepare-retry", "stop-system-entries", "remove-managed-program"], "remove-selected-data", "locked data", null, false, DateTimeOffset.UtcNow, plan.Checkpoint, plan.Recovery);
            Check(PendingUninstallGuard.BlocksOtherJournal(otherJournal, locator, null) && PendingUninstallGuard.BlocksOtherJournal(otherJournal, locator, pending) &&
                !PendingUninstallGuard.BlocksOtherJournal(locator.JournalPath, locator, pending) && !PendingUninstallGuard.BlocksOtherJournal(otherJournal, locator, pending with { Status = MaintenanceStatus.Succeeded }),
                "pending locator blocks other journals even before journal creation and during failed purge, but permits original retry and terminal retirement");
            Directory.CreateDirectory(Path.Combine(install, "updater"));
            foreach (var name in new[] { "NovoraUninstall.exe", "NovoraRecovery.exe", "updater/NovoraUpdater.exe", "uninstall.ps1", "operation-progress.ps1" }) File.WriteAllText(Path.Combine(install, name), "fixture entry");
            var identityPath = Path.Combine(install, "payload-hashes.json");
            File.WriteAllText(identityPath, JsonSerializer.Serialize(new { format = 1, targetProduct = "Another/Product", version = "2.8.6", buildId = "aabbccddeeff" }));
            Reject(() => UninstallRequest.ValidateInstallationIdentity(install), "payload file listing alone cannot establish Novora ownership");
            File.WriteAllText(identityPath, JsonSerializer.Serialize(new { format = 1, targetProduct = "PikaNova/Novora", version = "2.8.6", buildId = "aabbccddeeff" }));
            UninstallRequest.ValidateInstallationIdentity(install);
            Check(true, "valid Novora identity plus stable entries does not depend on ARP presence or rehash all payload files");
            Directory.CreateDirectory(Path.Combine(install, "managed"));
            File.WriteAllText(Path.Combine(install, "managed", "file.bin"), "owned");
            File.WriteAllText(Path.Combine(install, "NovoraUninstall.exe"), "owned shim");
            File.WriteAllText(Path.Combine(install, "operator-note.txt"), "unmanaged");
            Directory.CreateDirectory(data);
            File.WriteAllText(Path.Combine(data, "keep.txt"), "business data");
            UninstallTransaction.DeleteProgram(request);
            Check(!Directory.Exists(Path.Combine(install, "managed")) && File.Exists(Path.Combine(install, "operator-note.txt")) && File.Exists(Path.Combine(data, "keep.txt")), "inventory deletion preserves unknown install files and data");
            Reject(() => UninstallRequest.ResolveFile(install, "../outside.txt"), "managed inventory cannot escape the install root");
            Directory.CreateDirectory(Path.Combine(install, "changed-to-directory"));
            File.WriteAllText(Path.Combine(install, "changed-to-directory", "private.txt"), "not an owned file");
            Reject(() => UninstallTransaction.DeleteProgram(request with { ProgramFiles = ["changed-to-directory"] }), "file-to-directory substitution never becomes recursive deletion");
            UninstallTransaction.WriteResult(invocation, true, "succeeded");
            using (var result = JsonDocument.Parse(File.ReadAllText(Path.Combine(attempt, "updater", "result.json"))))
                Check(result.RootElement.GetProperty("ok").GetBoolean(), "uninstall final receipt is external and does not require install root result.json");
            var installAttempt = Path.Combine(data, "Updates", "attempt-" + id.ToString("N"));
            Directory.CreateDirectory(installAttempt);
            var full = new[] { "--offline-full-install", "--install-root", install, "--data-root", data, "--attempt-dir", installAttempt, "--attempt-id", id.ToString("D"), "--version", "2.8.6", "--install-kind", "existing", "--automatic-recovery", "true" };
            var automatic = UpdateInvocation.Parse(full);
            Check(automatic.AutomaticRecovery && !automatic.Silent && UpdateInvocation.Parse([..full, "--silent", "true"]).Silent, "automatic recovery preserves original silent selection");
            Reject(() => UpdateInvocation.Parse(["--offline-uninstall", "--automatic-recovery", "true"]), "automatic recovery option is not accepted as a new uninstall disposition");
            var originalPaths = new InstallRegistration.UninstallUserPaths(Path.Combine(root, "original-user", "Desktop"), Path.Combine(root, "original-user", "Startup"));
            var registered = (string)InstallRegistration.Values(install, "2.8.6", data, originalPaths)["UninstallString"];
            Check(InstallRegistration.ResolveUserPaths(install, data, install, registered, true, "", "") == originalPaths,
                "SYSTEM metadata replay preserves registered original-user paths rather than empty or systemprofile folders");
            var legacyRegistered = registered.Replace(Path.Combine(install, "NovoraUninstall.exe"), Path.Combine(install, "updater", "NovoraUpdater.exe"));
            Check(InstallRegistration.ResolveUserPaths(install, data, install, legacyRegistered, true, "", "") == originalPaths,
                "legacy updater ARP identity can migrate to stable shim without changing user paths");
            Reject(() => InstallRegistration.ResolveUserPaths(install, data, Path.Combine(root, "other-install"), registered, true, "", ""),
                "SYSTEM cannot inherit user paths from a different InstallLocation");
            Reject(() => InstallRegistration.ResolveUserPaths(install, data, install, registered.Replace(data, Path.Combine(root, "other-data")), true, "", ""),
                "SYSTEM cannot inherit an uninstall command bound to other data");
            Reject(() => InstallRegistration.ResolveUserPaths(install, data, null, null, true, "", ""),
                "SYSTEM without original-user authority leaves registration pending instead of guessing paths");
            Console.WriteLine("UNINSTALL FIXTURES PASS");
        }
        finally { Directory.Delete(root, true); }
        return Task.CompletedTask;
    }
    private static void Check(bool value, string message)
    { if (!value) throw new Exception("FAIL: " + message); Console.WriteLine("PASS: " + message); }
    private static void Reject(Action action, string message)
    { try { action(); } catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException) { Check(true, message); return; } throw new Exception("FAIL: " + message); }
}
