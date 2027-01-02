using System.IO.Compression;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Novora.MaintenanceCore;
using Novora.Update;
using Novora.Updater;

static void Check(bool condition, string name) { if (!condition) throw new Exception("FAIL: " + name); Console.WriteLine("PASS: " + name); }
static void RejectIdentity(string output, string name)
{
    try { WindowsPlatform.ValidateDatabaseIdentity(output, 55432, @"C:\NovoraData\postgres-data"); }
    catch (InvalidDataException) { Check(true, name); return; }
    throw new Exception("FAIL: accepted " + name);
}
static async Task Reject(Func<Task> action, string name)
{
    try { await action(); } catch (Exception e) when (e is InvalidDataException or InvalidOperationException or IOException) { Check(true, name); return; }
    throw new Exception("FAIL: accepted " + name);
}
static Task Sync(Action action) { action(); return Task.CompletedTask; }

if (args is ["--distribution-assets", var distribution, var distributionTrust, var minimumVersion])
{
    await DistributionAssetFixtures.RunAsync(distribution, distributionTrust, minimumVersion);
    return;
}

if (args is ["--full-install-observer"])
{
    FullInstallObserverFixtures.Run();
    return;
}

if (args is ["--client-layout"])
{
    await ClientLayoutFixtures.RunAsync();
    return;
}
if (args is ["--maintenance-recovery"])
{
    await MaintenanceRecoveryFixtures.RunAsync();
    return;
}

if (args is ["--uninstall"])
{
    await UninstallFixtures.RunAsync();
    return;
}

if (args is ["--operation-progress"])
{
    await OperationProgressFixtures.RunAsync();
    return;
}
await OperationProgressFixtures.RunAsync();

if (args is ["--component-targets"])
{
    await ComponentTargetFixtures.TestAsync();
    return;
}

var coordinatorTestRoot = Path.Combine(Path.GetTempPath(), "novora-maintenance-coordinator-" + Guid.NewGuid().ToString("N"));
var coordinator = new MaintenanceCoordinator(
    Path.Combine(coordinatorTestRoot, "maintenance-transaction.json"),
    "Novora.Update.Tests." + Guid.NewGuid().ToString("N"));
var interrupted = await coordinator.RunAsync(new MaintenancePlan("test-update", null,
[
    new MaintenanceStage("apply-update",
        _ => Task.FromException(new InvalidOperationException("original failure")),
        _ => Task.FromException(new InvalidOperationException("rollback failure")))
]));
Check(interrupted.Status == MaintenanceStatus.RecoveryRequired && interrupted.Failure == "original failure",
    "Failed rollback creates a recovery-required maintenance journal");
var recoveryRollbackCalled = false;
var recovery = await coordinator.RunAsync(new MaintenancePlan("test-recovery", null,
[
    new MaintenanceStage("recover-update",
        _ => Task.FromException(new InvalidOperationException("recovery failed")),
        _ => { recoveryRollbackCalled = true; return Task.CompletedTask; })
], IsRecovery: true, RecoverablePlanIds: ["test-update"]));
Check(recovery.Status == MaintenanceStatus.RecoveryRequired && recovery.Failure == "original failure" &&
    recovery.RecoveryFailure == "recovery failed" && !recoveryRollbackCalled,
    "Recovery failure preserves the original error and skips compensating the recovery stage");

var phasedRoot = Directory.CreateTempSubdirectory("novora-full-install-checkpoint-").FullName;
try
{
    var journalPath = Path.Combine(phasedRoot, "journal.json");
    var phased = new MaintenanceCoordinator(journalPath, coordinator.MutexName);
    var checkpoint = new MaintenanceCheckpoint(Guid.NewGuid().ToString("D"), "attempt", "program", "data", "build", "manifest");
    var staged = 0;
    var committed = 0;
    var initializationVerified = false;
    var failCommit = true;
    Task NoChanges(CancellationToken _) => Task.CompletedTask;
    var plan = new MaintenancePlan("full-install-fresh", "2.8.6",
    [
        new("stage", _ => { staged++; return Task.CompletedTask; }, NoChanges),
        new("await-initialization", NoChanges, NoChanges),
        new("commit", _ =>
        {
            if (failCommit) throw new IOException("commit file is temporarily in use");
            committed++;
            return Task.CompletedTask;
        }, NoChanges)
    ], Checkpoint: checkpoint, CanContinue: _ => initializationVerified, PauseAfterStage: "await-initialization");
    var paused = await phased.RunAsync(plan);
    Check(paused.Status == MaintenanceStatus.AwaitingInitialization && committed == 0 && staged == 1 &&
        phased.ReadJournal()!.Checkpoint == checkpoint, "Fresh install pauses durably without committing");

    var finalizer = plan with { RequireContinuation = true, PreservePausedCheckpointOnFailure = true };
    await Reject(() => phased.RunAsync(finalizer), "Finalizer rejects an unverified initialization");
    await Reject(() => phased.RunAsync(new MaintenancePlan("other-maintenance", null, [new("change", NoChanges)])),
        "Unrelated maintenance cannot overwrite a paused full install");
    initializationVerified = true;
    await Reject(() => phased.RunAsync(finalizer with { Checkpoint = checkpoint with { ManifestSha256 = "other" } }),
        "Finalizer rejects a mismatched manifest");
    var failed = await phased.RunAsync(finalizer);
    Check(failed.Status == MaintenanceStatus.AwaitingInitialization && failed.TransactionId == paused.TransactionId &&
        committed == 0 && staged == 1, "A pre-commit finalizer failure retains the initialized attempt for retry");
    failCommit = false;
    var done = await phased.RunAsync(finalizer);
    Check(done.Status == MaintenanceStatus.Succeeded && done.TransactionId == paused.TransactionId && staged == 1 && committed == 1,
        "Verified initialization resumes only the unfinished stages of the same transaction");

    // Simulate the real durability boundary, after the script handed off to initialization
    // but before the coordinator acknowledged the stage in its own journal.
    var boundary = JsonSerializer.SerializeToNode(paused with { CurrentStage = "await-initialization", CompletedStages = ["stage"],
        Status = MaintenanceStatus.Running })!;
    File.WriteAllText(journalPath, boundary.ToJsonString());
    await Reject(() => phased.RunAsync(finalizer), "An interrupted stage is not accepted on journal entries alone");
    done = await phased.RunAsync(finalizer with { CanResumeInterruptedPause = _ => true });
    Check(done.Status == MaintenanceStatus.Succeeded && staged == 1 && committed == 2,
        "Independent initialization evidence closes an interrupted handoff without redeploying");
    File.WriteAllText(journalPath, JsonSerializer.Serialize(paused with { CurrentStage = "commit",
        Status = MaintenanceStatus.Running }));
    done = await phased.RunAsync(finalizer with { CanResumeInterruptedPause = _ => true });
    Check(done.Status == MaintenanceStatus.Succeeded && staged == 1 && committed == 3,
        "Verified but uncommitted fresh installation can retry its interrupted finalizer");
}
finally { Directory.Delete(phasedRoot, true); }

WindowsPlatform.ValidateDatabaseIdentity("novora|55432|C:\\NovoraData\\postgres-data", 55432, @"C:\NovoraData\postgres-data");
Check(true, "Expected database identity accepted");
RejectIdentity("other|55432|C:\\NovoraData\\postgres-data", "Database role mismatch rejected");
RejectIdentity("novora|5432|C:\\NovoraData\\postgres-data", "Database port mismatch rejected");
RejectIdentity("novora|55432|C:\\OtherPostgres\\data", "Other PostgreSQL data directory rejected");
var serviceRoot = Path.Combine(Path.GetTempPath(), "novora-service-registration");
var serviceExe = Path.Combine(serviceRoot, "NovoraServiceHost.exe");
var servicePgCtl = Path.Combine(serviceRoot, "postgres", "bin", "pg_ctl.exe");
var serviceData = Path.Combine(Path.GetTempPath(), "novora-service-data", "postgres-data");
Check(EnvironmentPreflight.IsServiceRegistrationOwned($"\"{serviceExe}\" --service", null, "NT AUTHORITY\\LocalService", serviceExe, null, "NT AUTHORITY\\LocalService"),
    "Novora service registration accepts matching executable and account");
Check(EnvironmentPreflight.IsServiceRegistrationOwned($"\"{servicePgCtl}\" runservice -N \"NovoraPostgreSQL\" -D \"{serviceData}\" -w", serviceData, "NT AUTHORITY\\NetworkService", servicePgCtl, serviceData, "NT AUTHORITY\\NetworkService"),
    "PostgreSQL service registration accepts matching executable, data directory and account");
Check(!EnvironmentPreflight.IsServiceRegistrationOwned($"\"{servicePgCtl}\" runservice -N \"NovoraPostgreSQL\" -D \"C:\\OtherPostgres\\data\" -w", @"C:\OtherPostgres\data", "LocalSystem", servicePgCtl, serviceData, "NT AUTHORITY\\NetworkService"),
    "Mismatched PostgreSQL service registration is rejected");
Check(!EnvironmentPreflight.IsServiceRegistrationOwned(null, serviceData, "NT AUTHORITY\\NetworkService", servicePgCtl, serviceData, "NT AUTHORITY\\NetworkService"),
    "Unreadable service registration fails closed");

var hostFixture = Directory.CreateTempSubdirectory("novora-service-host-").FullName;
var hostInstall = Path.Combine(hostFixture, "Novora");
var versions = Path.Combine(hostInstall, "versions");
var junction = Path.Combine(versions, "2.8.4-abcdef123456");
string CreateHost(string directory)
{
    Directory.CreateDirectory(directory);
    var path = Path.Combine(directory, "NovoraServiceHost.exe");
    File.WriteAllText(path, "");
    return path;
}
try
{
    const string installedVersion = "2.8.6-abcdef123456";
    const string onlineVersion = "2.8.7-123456abcdef";
    var installedHost = CreateHost(Path.Combine(versions, installedVersion));
    Directory.CreateDirectory(Path.Combine(versions, onlineVersion));
    UpdatePackage.WriteAtomic(Path.Combine(hostInstall, "active-version.json"),
        new ActiveVersion("2.8.7", $"versions/{onlineVersion}", "123456abcdef"));
    Check(EnvironmentPreflight.IsNovoraServiceExecutableOwned(installedHost, hostInstall),
        "Novora accepts the full-install service host after the app-only active pointer moves");
    Check(!EnvironmentPreflight.IsNovoraServiceExecutableOwned(Path.Combine(versions, onlineVersion, "NovoraServiceHost.exe"), hostInstall),
        "Novora rejects a version directory without a service host");
    Check(EnvironmentPreflight.IsNovoraServiceExecutableOwned(CreateHost(hostInstall), hostInstall) &&
        EnvironmentPreflight.IsNovoraServiceExecutableOwned(CreateHost(Path.Combine(versions, "2.8.5")), hostInstall),
        "Novora accepts flat and legacy version-directory service hosts");

    var outsideHost = CreateHost(Path.Combine(hostFixture, "Novora-other", "versions", installedVersion));
    Check(!EnvironmentPreflight.IsNovoraServiceExecutableOwned(outsideHost, hostInstall) &&
        !EnvironmentPreflight.IsNovoraServiceExecutableOwned(Path.Combine(hostInstall, "..", "Novora-other", "versions", installedVersion, "NovoraServiceHost.exe"), hostInstall) &&
        !EnvironmentPreflight.IsNovoraServiceExecutableOwned(Path.Combine(versions, installedVersion, "..", installedVersion, "NovoraServiceHost.exe"), hostInstall),
        "Novora rejects external and non-canonical traversal paths");
    Check(!EnvironmentPreflight.IsNovoraServiceExecutableOwned(CreateHost(Path.Combine(versions, installedVersion, "nested")), hostInstall) &&
        !EnvironmentPreflight.IsNovoraServiceExecutableOwned(CreateHost(Path.Combine(versions, "unmanaged")), hostInstall),
        "Novora rejects hosts outside the managed version directory layout");

    // A junction exercises Windows reparse points without requiring symlink privileges.
    var junctionMaker = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
    foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
        "New-Item -ItemType Junction -Path $env:NOVORA_TEST_JUNCTION -Target $env:NOVORA_TEST_JUNCTION_TARGET -ErrorAction Stop | Out-Null" })
        junctionMaker.ArgumentList.Add(argument);
    junctionMaker.Environment["NOVORA_TEST_JUNCTION"] = junction;
    junctionMaker.Environment["NOVORA_TEST_JUNCTION_TARGET"] = Path.GetDirectoryName(outsideHost)!;
    using var junctionProcess = Process.Start(junctionMaker)!;
    junctionProcess.WaitForExit();
    Check(junctionProcess.ExitCode == 0 && File.Exists(Path.Combine(junction, "NovoraServiceHost.exe")) &&
        !EnvironmentPreflight.IsNovoraServiceExecutableOwned(Path.Combine(junction, "NovoraServiceHost.exe"), hostInstall),
        "Novora rejects a managed-looking version junction that redirects the service host");
}
finally
{
    if (Directory.Exists(junction)) Directory.Delete(junction, recursive: false);
    Directory.Delete(hostFixture, recursive: true);
}

Check(EnvironmentPreflight.IsProcessOwnedByInstall(Path.Combine(serviceRoot, "runtime", "node.exe"), serviceRoot) &&
    !EnvironmentPreflight.IsProcessOwnedByInstall(Path.Combine(serviceRoot + "-old", "runtime", "node.exe"), serviceRoot),
    "Port listener ownership distinguishes current and old Novora roots");
UpdatePackage.ValidateMigrationSql("CREATE TABLE example(id integer); INSERT INTO example VALUES (1);");
Check(true, "Ordinary transactional migration SQL accepted");
foreach (var sql in new[] { "\\echo unsafe", "BEGIN; SELECT 1;", "COMMIT;", "ROLLBACK;", "VACUUM example;", "CREATE INDEX CONCURRENTLY ix ON example(id);", "CREATE DATABASE other;", "ALTER SYSTEM SET work_mem='1MB';" })
    await Reject(() => Sync(() => UpdatePackage.ValidateMigrationSql(sql)), "Unsafe migration rejected: " + sql.Split(' ')[0]);
UpdatePackage.ValidateMigrationSql("SELECT 'COMMIT; \\copy'; -- BEGIN\nSELECT 1;");
Check(true, "Migration validator ignores transaction words in strings and comments");
var runtimeInvocation = UpdateInvocation.Parse(["--install-release-component", "--component", "node-runtime", "--channel", "stable", "--version", "24.18.0"]);
Check(runtimeInvocation.InstallReleaseComponent && runtimeInvocation.ReleaseComponent == "node-runtime" && runtimeInvocation.ComponentChannel == "stable" && runtimeInvocation.ComponentArtifactPath is null && runtimeInvocation.ComponentTargetVersion == "24.18.0",
    "Node runtime online update accepts signed-channel dispatch without a client-supplied artifact");
var componentAttemptId = Guid.NewGuid().ToString("D");
var componentAttemptInvocation = UpdateInvocation.Parse(["--install-components", "--component-package-root", Path.GetTempPath(), "--attempt-id", componentAttemptId]);
Check(componentAttemptInvocation.InstallComponents && componentAttemptInvocation.AttemptId == componentAttemptId,
    "Offline component worker preserves its attempt ID");
var installContractRoot = Path.Combine(Path.GetTempPath(), "novora-attempt-contract-" + Guid.NewGuid().ToString("N"));
var installContractData = Path.Combine(installContractRoot, "data");
var installContractAttempt = Path.Combine(installContractData, "Updates", "attempt-2.8.6-fixture");
Directory.CreateDirectory(installContractAttempt);
var fullInstallAttemptId = Guid.NewGuid().ToString("D");
var fullInstallInvocation = UpdateInvocation.Parse(["--offline-full-install", "--install-root", Path.Combine(installContractRoot, "program"), "--data-root", installContractData, "--attempt-dir", installContractAttempt, "--version", "2.8.6", "--install-kind", "existing", "--attempt-id", fullInstallAttemptId]);
Check(fullInstallInvocation.AttemptRoot == Path.GetFullPath(installContractAttempt) && fullInstallInvocation.AttemptId == fullInstallAttemptId,
    "Offline full install accepts a direct ProgramData Updates attempt directory and preserves its attempt ID");
await Reject(() => Sync(() => UpdateInvocation.Parse(["--offline-full-install", "--install-root", Path.Combine(installContractRoot, "program"), "--data-root", installContractData, "--attempt-dir", Path.Combine(installContractRoot, "outside-attempt"), "--version", "2.8.6", "--install-kind", "existing", "--attempt-id", fullInstallAttemptId])),
    "Offline full install rejects an attempt directory outside DataRoot Updates");
var pendingResultPath = Path.Combine(installContractAttempt, "result.json");
File.WriteAllText(pendingResultPath, JsonSerializer.Serialize(new
{
    attemptId = fullInstallAttemptId, version = "2.8.6", ok = false, exitCode = 10, status = "awaiting-initialization"
}));
var statusOptions = new FullInstallWindowOptions(Path.Combine(installContractAttempt, "progress.json"),
    ResultPath: pendingResultPath, AttemptId: fullInstallAttemptId);
var pendingStatus = FullInstallProgressReader.ReadResult(statusOptions)!;
Check(pendingStatus.IsTerminal && !pendingStatus.IsSuccess && !pendingStatus.IsFailure && pendingStatus.ResultText!.Contains("初始化向导"),
    "Full-install UI distinguishes awaiting initialization from both success and failure");
foreach (var pausedStatus in new[] { "awaiting-initialization", "awaiting-client-launch" })
{
    OfflineInstallResult.Write(fullInstallInvocation, "full-install", false, pausedStatus, "verified");
    var receiptPath = Path.Combine(installContractAttempt, "updater", "result.json");
    using var receipt = JsonDocument.Parse(File.ReadAllBytes(receiptPath));
    Check(receipt.RootElement.GetProperty("ok").GetBoolean() == false &&
        receipt.RootElement.GetProperty("exitCode").GetInt32() == 10 &&
        receipt.RootElement.GetProperty("status").GetString() == pausedStatus &&
        receipt.RootElement.GetProperty("attemptId").GetString() == fullInstallAttemptId,
        "Production receipt preserves exit code 10 and pending status: " + pausedStatus);
    var snapshot = FullInstallProgressReader.ReadResult(statusOptions with { ResultPath = receiptPath })!;
    Check(snapshot.IsTerminal && !snapshot.IsSuccess && !snapshot.IsFailure,
        "Production paused receipt is neither success nor failure in UI: " + pausedStatus);
}
OfflineInstallResult.Write(fullInstallInvocation, "full-install", false, "succeeded", "verified");
using (var committedReceipt = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(installContractAttempt, "updater", "result.json"))))
    Check(committedReceipt.RootElement.GetProperty("ok").GetBoolean() &&
        committedReceipt.RootElement.GetProperty("exitCode").GetInt32() == 0 &&
        committedReceipt.RootElement.GetProperty("healthStatus").GetString() == "verified",
        "Committed production receipt remains successful after client launch finalization");
var manifestRoot = Path.Combine(Path.GetTempPath(), "novora-payload-manifest-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(Path.Combine(manifestRoot, "updater"));
var manifestPayload = new Dictionary<string, byte[]> { ["payload-files.json"] = System.Text.Encoding.UTF8.GetBytes("[\"payload-files.json\",\"package.json\"]"), ["package.json"] = System.Text.Encoding.UTF8.GetBytes("{\"version\":\"2.8.6\"}") };
foreach (var entry in manifestPayload) File.WriteAllBytes(Path.Combine(manifestRoot, entry.Key), entry.Value);
void WritePayloadHashes(string buildId = "aaaaaaaaaaaa") => File.WriteAllText(Path.Combine(manifestRoot, "payload-hashes.json"),
    JsonSerializer.Serialize(new { format = 1, targetProduct = "PikaNova/Novora", version = "2.8.6", buildId,
        databaseMigration = new { mode = "none", scripts = Array.Empty<object>() },
        files = manifestPayload.Select(x => new { path = x.Key, sha256 = Convert.ToHexString(SHA256.HashData(x.Value)).ToLowerInvariant() }) }));
WritePayloadHashes();
using (var releaseKey = RSA.Create(2048))
{
    var manifestBytes = File.ReadAllBytes(Path.Combine(manifestRoot, "payload-hashes.json"));
    var signature = releaseKey.SignData(manifestBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    var publicKey = releaseKey.ExportSubjectPublicKeyInfoPem();
    PayloadManifest.ValidateReleaseSignature(manifestBytes, signature, publicKey);
    Check(true, "Offline full-install accepts a valid release signature");
    await Reject(() => Sync(() => PayloadManifest.ValidateReleaseSignature([.. manifestBytes, 32], signature, publicKey)), "Offline full-install rejects a modified signed manifest");
    using var unrelatedKey = RSA.Create(2048);
    await Reject(() => Sync(() => PayloadManifest.ValidateReleaseSignature(manifestBytes, signature, unrelatedKey.ExportSubjectPublicKeyInfoPem())), "Offline full-install rejects a different signing identity");
}
var verifiedPayload = PayloadManifest.Validate(manifestRoot, manifestPayload.Keys.ToArray(), "2.8.6")!;
Check(verifiedPayload.BuildId == "aaaaaaaaaaaa" && verifiedPayload.ManifestSha256.Length == 64,
    "Offline full-install authenticates payload contents before returning the application and full manifest identities");
// The worker revalidates after confirm and when resuming/finalizing the same attempt.
// These files are transaction output, not release payload.
foreach (var runtimeFile in new[]
{
    "confirmation.json", "package-verification.json", "client-launch-request.json",
    "client-launch-failed.json", "client-launch-verified.json"
})
{
    UpdatePackage.WriteAtomic(Path.Combine(manifestRoot, "updater", runtimeFile), new
    {
        format = 1, attemptId = fullInstallAttemptId, version = "2.8.6",
        buildId = verifiedPayload.BuildId, manifestSha256 = verifiedPayload.ManifestSha256
    });
    Check(PayloadManifest.Validate(manifestRoot, manifestPayload.Keys.ToArray(), "2.8.6") == verifiedPayload,
        "Offline full-install revalidation accepts transaction output without changing payload identity: " + runtimeFile);
}
File.WriteAllText(Path.Combine(manifestRoot, "updater", "unlisted.json"), "{}");
await Reject(() => Sync(() => PayloadManifest.Validate(manifestRoot, manifestPayload.Keys.ToArray())),
    "Offline full-install still rejects unlisted updater files alongside allowed transaction output");
File.Delete(Path.Combine(manifestRoot, "updater", "unlisted.json"));
File.AppendAllText(Path.Combine(manifestRoot, "package.json"), " ");
await Reject(() => Sync(() => PayloadManifest.Validate(manifestRoot, manifestPayload.Keys.ToArray())), "Offline full-install payload corruption is rejected by SHA256");
File.WriteAllBytes(Path.Combine(manifestRoot, "package.json"), manifestPayload["package.json"]);
File.WriteAllText(Path.Combine(manifestRoot, "extra.bin"), "unlisted");
await Reject(() => Sync(() => PayloadManifest.Validate(manifestRoot, manifestPayload.Keys.ToArray())), "Offline full-install attempt rejects unlisted files");
File.Delete(Path.Combine(manifestRoot, "extra.bin"));
WritePayloadHashes("bbbbbbbbbbbb");
var otherBuild = PayloadManifest.Validate(manifestRoot, manifestPayload.Keys.ToArray(), "2.8.6")!;
Directory.Delete(manifestRoot, true);

var registrationRoot = Directory.CreateTempSubdirectory("novora-arp-").FullName;
try
{
    const string version = "2.8.6";
    var activePath = Path.Combine(registrationRoot, "active-version.json");
    void SetActive(string build)
    {
        var directory = $"versions/{version}-{build}";
        Directory.CreateDirectory(Path.Combine(registrationRoot, directory));
        UpdatePackage.WriteAtomic(activePath, new ActiveVersion(version, directory, build));
    }

    SetActive(verifiedPayload.BuildId);
    var state = new JsonObject
    {
        ["phase"] = "completed", ["committedVersion"] = version, ["committedInstallRoot"] = registrationRoot,
        ["committedBuildId"] = verifiedPayload.BuildId, ["committedManifestSha256"] = verifiedPayload.ManifestSha256,
        ["metadataPending"] = true
    };
    bool CanRetry(PayloadManifestIdentity payload) => InstallRegistration.CanRetry(state, registrationRoot, version, payload);
    Check(CanRetry(verifiedPayload), "ARP retry accepts the exact pending commit and active build");
    Check(!CanRetry(otherBuild), "Same version with a different application build must deploy");
    Check(!CanRetry(verifiedPayload with { ManifestSha256 = otherBuild.ManifestSha256 }),
        "Same application build with a different installer payload must deploy");
    SetActive(otherBuild.BuildId);
    Check(!CanRetry(verifiedPayload), "ARP retry rejects a stale commit whose active pointer has moved to another build of the same version");
    SetActive(verifiedPayload.BuildId);
    state["metadataPending"] = false;
    Check(!CanRetry(verifiedPayload), "A diagnostic marker cannot override a cleared durable pending flag");
    state["metadataPending"] = true;
    state.Remove("committedBuildId");
    state.Remove("committedManifestSha256");
    Check(!CanRetry(verifiedPayload), "Legacy commit records without build identity cannot skip the deployment stages");
}
finally { Directory.Delete(registrationRoot, recursive: true); }
var controlCenterInvocation = UpdateInvocation.Parse(["--install-release-component", "--component", "control-center", "--channel", "beta", "--artifact", Path.Combine(Path.GetTempPath(), "control-center.zip"), "--version", "2.8.6", "--parent-pid", "123", "--attempt-id", componentAttemptId]);
Check(controlCenterInvocation.AttemptId == componentAttemptId,
    "Online component worker preserves its attempt ID");
Check(controlCenterInvocation.InstallReleaseComponent && controlCenterInvocation.ReleaseComponent == "control-center" && controlCenterInvocation.ComponentParentProcessId == 123,
    "Windows component update requires and preserves control-center process handoff");
try
{
    _ = UpdateInvocation.Parse(["--install-release-component", "--component", "control-center", "--channel", "stable", "--artifact", "cc.zip", "--version", "2.8.6"]);
    throw new Exception("FAIL: control-center update accepted missing process handoff");
}
catch (ArgumentException) { Check(true, "Control-center update rejects missing process handoff"); }
var clientInvocation = UpdateInvocation.Parse(new[] { "--recover-client" });
Check(clientInvocation.RecoverClient && !clientInvocation.Recover && !clientInvocation.Client && clientInvocation.Directory is null,
    "Client recovery uses an independent updater command");
var clientCheckpoint = new MaintenanceCheckpoint("11111111-1111-1111-1111-111111111111", @"C:\NovoraData\Updates\attempt-2.8.6", @"C:\Novora", @"C:\ProgramData\Novora", "aaaaaaaaaaaa", new string('a', 64));
var failedClientEvidence = new JsonObject
{
    ["attemptId"] = clientCheckpoint.AttemptId, ["version"] = "2.8.6", ["buildId"] = clientCheckpoint.BuildId,
    ["manifestSha256"] = clientCheckpoint.ManifestSha256, ["installRoot"] = clientCheckpoint.InstallRoot,
    ["dataRoot"] = clientCheckpoint.DataRoot, ["attemptRoot"] = clientCheckpoint.AttemptRoot,
    ["status"] = "failed"
};
Check(ClientLaunchEvidence.Matches(failedClientEvidence, clientCheckpoint, "2.8.6"),
    "Failed client launch evidence can close a matching post-commit handoff");
failedClientEvidence["manifestSha256"] = new string('b', 64);
Check(!ClientLaunchEvidence.Matches(failedClientEvidence, clientCheckpoint, "2.8.6"),
    "Client launch evidence rejects a different manifest");
var clientJournalRoot = Path.Combine(Path.GetTempPath(), "novora-client-journal-" + Guid.NewGuid().ToString("N"));
var clientEngine = new ClientUpdateEngine(clientJournalRoot);
Check(clientEngine.StatePath.EndsWith(Path.Combine("updater", "client-state.json"), StringComparison.OrdinalIgnoreCase),
    "Client journal is independent from server update state");
var componentStateRoot = Path.Combine(Path.GetTempPath(), "novora-component-state-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(componentStateRoot);
File.WriteAllText(Path.Combine(componentStateRoot, "package.json"), "{\"version\":\"2.8.1\"}");
var legacyComponents = ComponentVersionState.Read(componentStateRoot);
Check(legacyComponents.Web.Version == "2.8.1" && legacyComponents.Api.Directory == ".",
    "Component state keeps the legacy server baseline without creating a maintenance journal");
var componentState = new ComponentVersionState(new("2.8.2", "versions/web/2.8.2"), new("2.8.3", "versions/api/2.8.3"));
componentState.Write(componentStateRoot);
Check(ComponentVersionState.Read(componentStateRoot) == componentState && File.Exists(ComponentVersionState.PathFor(componentStateRoot)),
    "Web/API component pointers persist independently");
await Reject(() => Sync(() => new ComponentVersionState(new("2.8.2", "../../outside"), componentState.Api).Write(componentStateRoot)),
    "Component state rejects an invalid component directory");
var preflightRoot = Path.Combine(Path.GetTempPath(), "novora-preflight-" + Guid.NewGuid().ToString("N"));
var preflightInstall = Path.Combine(preflightRoot, "install");
var preflightData = Path.Combine(preflightRoot, "data");
Directory.CreateDirectory(Path.Combine(preflightInstall, "updater"));
Directory.CreateDirectory(Path.Combine(preflightData, "config"));
Directory.CreateDirectory(Path.Combine(preflightData, "postgres-data"));
File.WriteAllText(Path.Combine(preflightInstall, "package.json"), "{}");
File.WriteAllText(Path.Combine(preflightInstall, "updater", "state.json"), "{\"Phase\":\"migrating\"}");
File.WriteAllText(Path.Combine(preflightData, "config", "windows-install-recovery.json"), "{}");
File.WriteAllText(Path.Combine(preflightData, "postgres-data", "PG_VERSION"), "15\n");
var oldInstall = Path.Combine(preflightRoot, "Novora-old");
Directory.CreateDirectory(Path.Combine(oldInstall, "runtime"));
File.WriteAllText(Path.Combine(oldInstall, "package.json"), "{\"version\":\"2.8.2\"}");
File.WriteAllText(Path.Combine(oldInstall, "NovoraServiceHost.exe"), "");
var unrelated = Path.Combine(preflightRoot, "Novora-lab");
Directory.CreateDirectory(Path.Combine(unrelated, "runtime"));
File.WriteAllText(Path.Combine(unrelated, "package.json"), "{\"name\":\"unrelated-app\"}");
File.WriteAllText(Path.Combine(unrelated, "runtime", "node.exe"), "");
Directory.CreateDirectory(Path.Combine(preflightInstall, ".novora-staging", "2.8.4-old"));
Directory.CreateDirectory(Path.Combine(preflightData, "install-recovery", "files"));
Directory.CreateDirectory(Path.Combine(preflightInstall, "updater", "client-backup-fixture"));
Directory.CreateDirectory(Path.Combine(preflightInstall, "versions", "2.8.4.staging-fixture"));
Directory.CreateDirectory(Path.Combine(preflightData, "backups"));
File.WriteAllText(Path.Combine(preflightData, "backups", "interrupted.dump.partial"), "partial");
var fullPreflight = EnvironmentPreflight.Scan(preflightInstall, preflightData, OperationProfile.FullInstall, 63127, 63128);
Check(fullPreflight.Findings.Any(x => x.Code == "updater-recovery-required" && x.Severity == EnvironmentSeverity.Blocking), "Environment preflight blocks unfinished updater recovery");
Check(fullPreflight.Findings.Any(x => x.Code == "install-recovery-required" && x.Severity == EnvironmentSeverity.Blocking), "Environment preflight blocks install recovery marker");
Check(fullPreflight.Findings.Any(x => x.Code == "postgres-major-mismatch" && x.Severity == EnvironmentSeverity.Blocking), "Full-install preflight blocks PostgreSQL major mismatch");
Check(fullPreflight.Findings.Any(x => x.Code == "novora-old-root" && x.Severity == EnvironmentSeverity.Recoverable && x.Path == oldInstall), "Full-install preflight finds an old Novora root");
Check(!fullPreflight.Findings.Any(x => x.Code == "novora-old-root" && x.Path == unrelated), "Generic Node files in a neighboring folder are not Novora residue");
Check(fullPreflight.Findings.Any(x => x.Code == "novora-staging-residue"), "Full-install preflight finds staging residue");
Check(fullPreflight.Findings.Any(x => x.Code == "novora-install-snapshot-residue"), "Full-install preflight finds install snapshot residue");
Check(fullPreflight.Findings.Any(x => x.Code == "novora-partial-backup"), "Full-install preflight finds partial backup residue");
Check(fullPreflight.Findings.Any(x => x.Code == "novora-client-residue"), "Full-install preflight finds client update residue");
Check(fullPreflight.Findings.Any(x => x.Code == "novora-version-residue"), "Full-install preflight finds staged version residue");
var clientPreflight = EnvironmentPreflight.Scan(preflightInstall, preflightData, OperationProfile.ClientUpdate, 63127, 63128);
Check(!clientPreflight.Findings.Any(x => x.Code.StartsWith("postgres-", StringComparison.Ordinal) || x.Code == "install-recovery-required"), "Client-update profile skips PostgreSQL and install-recovery checks");
Check(!clientPreflight.Findings.Any(x => x.Code.StartsWith("application-port", StringComparison.Ordinal) || x.Code.StartsWith("postgres-port", StringComparison.Ordinal)), "Client-update profile skips port checks");
Check(!clientPreflight.Findings.Any(x => x.Code == "updater-recovery-required"), "Client-update profile ignores independent server update journal");
File.WriteAllText(Path.Combine(preflightInstall, "updater", "client-state.json"), "{\"Phase\":\"repair-required\"}");
var clientRecoveryPreflight = EnvironmentPreflight.Scan(preflightInstall, preflightData, OperationProfile.ClientUpdate, 63127, 63128);
Check(clientRecoveryPreflight.Findings.Any(x => x.Code == "client-update-recovery-required" && x.Severity == EnvironmentSeverity.Blocking), "Client-update profile blocks unfinished client recovery");
if (args is ["--database", var runtimeRoot, var databaseData])
{
    var platform = new WindowsPlatform(runtimeRoot, databaseData, new Progress<UpdateProgress>());
    await platform.BackupAsync();
    Check(Directory.GetFiles(Path.Combine(databaseData, "backups"), "novora-before-update-*.dump").Length == 1, "Real updater protection backup");
    var migrations = Path.Combine(databaseData, "migration-app");
    Directory.CreateDirectory(Path.Combine(migrations, "migrations"));
    File.WriteAllText(Path.Combine(migrations, "migrations/0001_update_probe.sql"), "CREATE TABLE update_probe(value text); INSERT INTO update_probe VALUES ('kept');");
    var manifest = new ReleaseManifest(1, "2.8.2", "2.8.1", "1.0.0", "win-x64", 24, "backward-compatible", "test", "", 1, "", ["migrations/0001_update_probe.sql"]);
    await platform.MigrateAsync(migrations, manifest);
    await platform.MigrateAsync(migrations, manifest);
    Check(true, "Real SQL migration ledger prevents duplicate execution");
    File.WriteAllText(Path.Combine(migrations, "migrations/0002_bad_probe.sql"), "INSERT INTO update_probe VALUES ('must-rollback'); SELECT * FROM missing_update_table;");
    await Reject(() => platform.MigrateAsync(migrations, manifest with { Version = "2.8.3", Migrations = ["migrations/0002_bad_probe.sql"] }), "Real SQL transaction failure reported");
    return;
}
var testRoot = Path.Combine(Path.GetTempPath(), "novora-updates-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(testRoot);
using var rsa = RSA.Create(2048); // Disposable test key; never a production signing key.
var trust = new UpdateTrust("PikaNova/Novora", rsa.ExportSubjectPublicKeyInfoPem(), "https://update.novorahub.top");
var signedComponentRoot = Path.Combine(testRoot, "signed-component-version-check");
var signedComponentTarget = Path.Combine(signedComponentRoot, "service");
Directory.CreateDirectory(signedComponentTarget);
var componentArtifact = Path.Combine(testRoot, "service-host-package.zip");
var componentBytes = System.Text.Encoding.UTF8.GetBytes("service-host-payload");
var componentManifest = new WindowsComponentPayloadManifest(1, "service-host", "2.8.6", "win-x64",
    [new WindowsComponentPayloadFile("NovoraServiceHost.exe", componentBytes.Length, Convert.ToHexString(SHA256.HashData(componentBytes)))], ["LegacyService.dll"]);
var componentManifestBytes = JsonSerializer.SerializeToUtf8Bytes(componentManifest, new JsonSerializerOptions(JsonSerializerDefaults.Web));
using (var archive = ZipFile.Open(componentArtifact, ZipArchiveMode.Create))
{
    using (var output = archive.CreateEntry("manifest.json").Open()) output.Write(componentManifestBytes);
    using (var output = archive.CreateEntry("manifest.sig").Open()) output.Write(rsa.SignData(componentManifestBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    using (var output = archive.CreateEntry("files/NovoraServiceHost.exe").Open()) output.Write(componentBytes);
}
var managedFilePlatform = new FakeWindowsComponentPlatform();
await ComponentTargetFixtures.TestAsync();
var componentEngine = new WindowsComponentUpdateEngine(signedComponentRoot, managedFilePlatform);
await Reject(() => componentEngine.InstallAsync("service-host", signedComponentTarget, componentArtifact, trust,
    "Novora", expectedVersion: "2.8.7"), "Windows component package version must match signed release envelope");
Check(!File.Exists(Path.Combine(signedComponentTarget, "NovoraServiceHost.exe")) && managedFilePlatform.Calls.Count == 0,
    "Mismatched Windows component package is rejected before service or file changes");
var retiredComponentFile = Path.Combine(signedComponentTarget, "LegacyService.dll");
await File.WriteAllTextAsync(retiredComponentFile, "previous component file");
var signedComponentInstall = await componentEngine.InstallAsync("service-host", signedComponentTarget, componentArtifact, trust,
    "Novora", expectedVersion: "2.8.6");
Check(signedComponentInstall.Status == "Succeeded" && !File.Exists(retiredComponentFile) &&
    await File.ReadAllTextAsync(Path.Combine(signedComponentTarget, "NovoraServiceHost.exe")) == "service-host-payload",
    "Signed component deployment removes explicitly retired managed files");
await File.WriteAllTextAsync(retiredComponentFile, "previous component file");
var rollbackComponentPlatform = new FakeWindowsComponentPlatform { ServiceWasRunning = true, FailNextHealth = true };
var rollbackComponentEngine = new WindowsComponentUpdateEngine(signedComponentRoot, rollbackComponentPlatform);
await Reject(() => rollbackComponentEngine.InstallAsync("service-host", signedComponentTarget, componentArtifact, trust,
    "Novora", expectedVersion: "2.8.6"), "Component health failure is reported after deployment");
Check(await File.ReadAllTextAsync(retiredComponentFile) == "previous component file",
    "Component rollback restores files removed by the failed deployment");
var updaterRecoveryRoot = Path.Combine(testRoot, "updater-helper-recovery");
var updaterTransactionId = Guid.NewGuid().ToString("N");
var updaterTransactionRoot = Path.Combine(updaterRecoveryRoot, "updater", "windows-component-transactions", updaterTransactionId);
var updaterTargetRoot = Path.Combine(updaterRecoveryRoot, "updater");
var updaterSnapshotRoot = Path.Combine(updaterTransactionRoot, "snapshot");
var updaterExecutable = Path.Combine(updaterTargetRoot, "NovoraUpdater.exe");
var updaterBackup = Path.Combine(updaterSnapshotRoot, "NovoraUpdater.exe");
Directory.CreateDirectory(updaterSnapshotRoot);
await File.WriteAllTextAsync(updaterExecutable, "partially-deployed-updater");
await File.WriteAllTextAsync(updaterBackup, "previous-updater");
var updaterJournalPath = Path.Combine(updaterTransactionRoot, "transaction.json");
var updaterRecoveryJournal = new WindowsComponentUpdateJournal(2, updaterTransactionId, "updater", "1.1.1", "helper-deploying",
    updaterTargetRoot, updaterTransactionRoot, false, null, null,
    [new WindowsComponentFileSnapshot("NovoraUpdater.exe", true, updaterBackup)], null, DateTimeOffset.UtcNow,
    [new WindowsComponentPayloadFile("NovoraUpdater.exe", 1, new string('A', 64))]);
await File.WriteAllTextAsync(updaterJournalPath, JsonSerializer.Serialize(updaterRecoveryJournal, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
await WindowsComponentUpdateEngine.RecoverUpdaterHelperJournalAsync(updaterJournalPath, updaterRecoveryRoot);
var recoveredUpdaterJournal = JsonSerializer.Deserialize<WindowsComponentUpdateJournal>(await File.ReadAllTextAsync(updaterJournalPath), new JsonSerializerOptions(JsonSerializerDefaults.Web));
Check(await File.ReadAllTextAsync(updaterExecutable) == "previous-updater" && recoveredUpdaterJournal?.Phase == "rolled-back",
    "Interrupted Updater helper recovery restores the prior executable and writes a terminal journal");

(string Source, ReleaseManifest Manifest, byte[] Bytes, byte[] Signature) Fixture(string name, Action<ZipArchive>? add = null)
{
    var source = Path.Combine(testRoot, name, "source");
    Directory.CreateDirectory(source);
    var payload = Path.Combine(source, "payload.zip");
    using (var zip = ZipFile.Open(payload, ZipArchiveMode.Create))
    {
        foreach (var (path, content) in new[] { ("dist/index.html", "test"), ("server-build/server/serve.js", "test"), ("node_modules/test/index.js", "test"), ("package.json", "{\"version\":\"2.8.2\"}") })
        { using var writer = new StreamWriter(zip.CreateEntry(path).Open()); writer.Write(content); }
        add?.Invoke(zip);
    }
    var manifest = new ReleaseManifest(1, "2.8.2", "2.8.1", "1.0.0", "win-x64", 24, "backward-compatible", "Test", "https://github.com/PikaNova/Novora/releases/download/v2.8.2/app.zip", new FileInfo(payload).Length, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(payload))));
    var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, UpdatePackage.Json);
    var signature = rsa.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    File.WriteAllBytes(Path.Combine(source, "release-manifest.json"), bytes);
    File.WriteAllBytes(Path.Combine(source, "release-manifest.sig"), signature);
    return (source, manifest, bytes, signature);
}
string Installation(string name)
{
    var root = Path.Combine(testRoot, name, "installed");
    Directory.CreateDirectory(root);
    File.WriteAllText(Path.Combine(root, "package.json"), "{\"version\":\"2.8.1\"}");
    return root;
}
try
{
    var valid = Fixture("valid");
    await UpdateContractTests.RunAsync(valid.Manifest, valid.Bytes, valid.Signature, rsa, testRoot);
    Check(UpdatePackage.VerifyManifest(valid.Bytes, valid.Signature, trust, "2.8.1").Version == "2.8.2", "Valid publisher signature");
    var modified = valid.Bytes.ToArray(); modified[^2] ^= 1;
    await Reject(() => Sync(() => UpdatePackage.VerifyManifest(modified, valid.Signature, trust, "2.8.1")), "Tampered manifest denied");
    using var wrong = RSA.Create(2048);
    await Reject(() => Sync(() => UpdatePackage.VerifyManifest(valid.Bytes, valid.Signature, trust with { PublicKeyPem = wrong.ExportSubjectPublicKeyInfoPem() }, "2.8.1")), "Wrong signing key denied");
    await Reject(() => Sync(() => UpdatePackage.VerifyManifest(valid.Bytes, valid.Signature, trust, "2.8.2")), "Downgrade/reinstall denied");
    Check(UpdatePackage.VerifyManifest(valid.Bytes, valid.Signature, trust, "2.8.2", requireNewer: false).Version == "2.8.2", "Signed latest-version check can report already current");
    await Reject(() => Sync(() => UpdatePackage.ValidateAssetUrl("https://github.com/attacker/project/releases/download/v/app.zip", trust.Repository)), "Other repository denied");
    await Reject(() => Sync(() => UpdatePackage.ValidateAssetUrl("http://github.com/PikaNova/Novora/releases/download/v/app.zip", trust.Repository)), "HTTP asset denied");
    var incompatible = valid.Manifest with { DatabaseMode = "destructive" };
    var incompatibleBytes = JsonSerializer.SerializeToUtf8Bytes(incompatible, UpdatePackage.Json);
    var fullOnly = UpdatePackage.VerifyManifest(incompatibleBytes, rsa.SignData(incompatibleBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), trust, "2.8.1");
    Check(!UpdatePackage.SupportsApplicationUpdate(fullOnly, "2.8.1"), "Incompatible release can be displayed but cannot use application update");
    var incompatibleSource = Path.Combine(testRoot, "incompatible-source"); Directory.CreateDirectory(incompatibleSource);
    File.WriteAllBytes(Path.Combine(incompatibleSource, "release-manifest.json"), incompatibleBytes);
    File.WriteAllBytes(Path.Combine(incompatibleSource, "release-manifest.sig"), rsa.SignData(incompatibleBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    var incompatiblePlatform = new FakePlatform();
    await Reject(() => new UpdateEngine(Installation("incompatible"), incompatiblePlatform).InstallAsync(incompatibleSource, trust, default), "Incompatible release cannot start install or backup");
    Check(incompatiblePlatform.Calls.Count == 0, "Incompatible application update leaves services untouched");

    var componentInstall = Installation("component-pointer-fast-gate");
    Directory.CreateDirectory(Path.GetDirectoryName(ComponentVersionState.PathFor(componentInstall))!);
    File.WriteAllText(ComponentVersionState.PathFor(componentInstall), "{}");
    var componentPlatform = new FakePlatform();
    await Reject(() => new UpdateEngine(componentInstall, componentPlatform).InstallApplicationFastAsync(valid.Source, trust, default),
        "Fast application update refuses installations with independent Web/API pointers");
    Check(componentPlatform.Calls.Count == 0, "Component pointer gate runs before service preflight");
    var bad = Fixture("traversal", zip => { using var writer = new StreamWriter(zip.CreateEntry("../outside.txt").Open()); writer.Write("bad"); });
    await Reject(() => Sync(() => UpdatePackage.ExtractPayload(Path.Combine(bad.Source, "payload.zip"), Path.Combine(testRoot, "extracted"), null, default)), "ZIP traversal denied before extraction");
    Check(!Directory.Exists(Path.Combine(testRoot, "extracted")), "Invalid archive leaves no files");
    var secrets = Fixture("secrets", zip => { using var writer = new StreamWriter(zip.CreateEntry("config/.env").Open()); writer.Write("bad"); });
    await Reject(() => Sync(() => UpdatePackage.ExtractPayload(Path.Combine(secrets.Source, "payload.zip"), Path.Combine(testRoot, "secrets-out"), null, default)), "Configuration overwrite denied");
    var maintenanceFiles = Fixture("maintenance-files", zip => { using var writer = new StreamWriter(zip.CreateEntry("updater/NovoraUpdater.exe").Open()); writer.Write("bad"); });
    await Reject(() => Sync(() => UpdatePackage.ExtractPayload(Path.Combine(maintenanceFiles.Source, "payload.zip"), Path.Combine(testRoot, "maintenance-files-out"), null, default)), "Business payload cannot carry maintenance updater");
    await Reject(() => Sync(() => UpdatePackage.ValidatePayloadBoundary(UpdatePackage.WebPayload, "NovoraMaintenance.exe")), "Web payload cannot carry maintenance host");
    await Reject(() => Sync(() => UpdatePackage.ValidatePayloadBoundary(UpdatePackage.ApiPayload, "NovoraServiceHost.exe")), "API payload cannot carry service host");
    var damaged = Fixture("damaged");
    File.AppendAllText(Path.Combine(damaged.Source, "payload.zip"), "bad");
    await Reject(() => UpdatePackage.VerifyPayloadAsync(Path.Combine(damaged.Source, "payload.zip"), damaged.Manifest, default), "Corrupt payload denied");
    var payloadBytes = File.ReadAllBytes(Path.Combine(valid.Source, "payload.zip"));
    var resumeDirectory = Path.Combine(testRoot, "resume"); Directory.CreateDirectory(resumeDirectory);
    File.WriteAllBytes(Path.Combine(resumeDirectory, "payload.zip.partial"), payloadBytes[..(payloadBytes.Length / 2)]);
    var handler = new DownloadHandler(payloadBytes);
    using (var client = new UpdateClient(handler))
        await client.DownloadAsync(new(valid.Manifest, valid.Bytes, valid.Signature), resumeDirectory, new Progress<UpdateProgress>(), default);
    Check(handler.RangeStart == payloadBytes.Length / 2 && File.ReadAllBytes(Path.Combine(resumeDirectory, "payload.zip")).SequenceEqual(payloadBytes), "Interrupted download resumes with verified Content-Range");
    File.Move(Path.Combine(resumeDirectory, "payload.zip"), Path.Combine(resumeDirectory, "payload.zip.partial"));
    handler = new DownloadHandler(payloadBytes);
    using (var client = new UpdateClient(handler))
        await client.DownloadAsync(new(valid.Manifest, valid.Bytes, valid.Signature), resumeDirectory, new Progress<UpdateProgress>(), default);
    Check(handler.Calls == 0, "Complete partial file verifies without invalid end-of-file range request");

    var platform = new FakePlatform();
    var installRoot = Installation("success");
    var eventDirectory = Path.Combine(testRoot, "engine-events");
    var installationId = Guid.NewGuid().ToString(); var attemptId = Guid.NewGuid().ToString();
    using var telemetry = new UpdateTelemetry(trust, optedInInstallationId: installationId, stateDirectory: eventDirectory);
    var engine = new UpdateEngine(installRoot, platform, telemetry: telemetry);
    await engine.InstallAsync(valid.Source, trust, default, attemptId, "github");
    var activeVersion = engine.ReadActive();
    Check(activeVersion.Version == "2.8.2" && activeVersion.BuildId == valid.Manifest.Sha256[..12].ToLowerInvariant() &&
        activeVersion.Directory == $"versions/2.8.2-{activeVersion.BuildId}" && engine.ReadState()?.Phase == "succeeded",
        "Successful version switch persists build ID and version directory");
    Check(Directory.Exists(Path.Combine(installRoot, activeVersion.Directory.Replace('/', Path.DirectorySeparatorChar))),
        "Application payload is deployed into its immutable version directory");
    Check(platform.Calls.SequenceEqual(new[] { "preflight", "backup", "stop", "migrate", "start", "health:2.8.2" }), "Backup precedes stop, migration precedes switch health");
    Check(File.Exists(Path.Combine(installRoot, "package.json")), "Original application retained");

    platform = new FakePlatform();
    installRoot = Installation("orphan-version-replay");
    var orphanBuildId = valid.Manifest.Sha256[..12].ToLowerInvariant();
    var orphanDirectory = Path.Combine(installRoot, "versions", $"2.8.2-{orphanBuildId}");
    UpdatePackage.ExtractPayload(Path.Combine(valid.Source, "payload.zip"), orphanDirectory, default, CancellationToken.None, valid.Manifest.PayloadType);
    engine = new UpdateEngine(installRoot, platform);
    await engine.InstallAsync(valid.Source, trust, default);
    Check(engine.ReadActive() is { Version: "2.8.2", BuildId: var replayedBuild } && replayedBuild == orphanBuildId,
        "Interrupted update reuses an exact orphan version directory and completes the pointer switch");

    platform = new FakePlatform { FailNewHealth = true };
    installRoot = Installation("orphan-version-rollback");
    orphanDirectory = Path.Combine(installRoot, "versions", $"2.8.2-{orphanBuildId}");
    UpdatePackage.ExtractPayload(Path.Combine(valid.Source, "payload.zip"), orphanDirectory, default, CancellationToken.None, valid.Manifest.PayloadType);
    engine = new UpdateEngine(installRoot, platform);
    await Reject(() => engine.InstallAsync(valid.Source, trust, default), "Reused orphan version health failure triggers rollback");
    Check(engine.ReadActive().Version == "2.8.1" && Directory.Exists(orphanDirectory),
        "Rollback preserves a reused immutable version directory for a later retry");

    platform = new FakePlatform();
    installRoot = Installation("orphan-version-mismatch");
    orphanDirectory = Path.Combine(installRoot, "versions", $"2.8.2-{orphanBuildId}");
    UpdatePackage.ExtractPayload(Path.Combine(valid.Source, "payload.zip"), orphanDirectory, default, CancellationToken.None, valid.Manifest.PayloadType);
    File.WriteAllText(Path.Combine(orphanDirectory, "unexpected.txt"), "unexpected");
    engine = new UpdateEngine(installRoot, platform);
    await Reject(() => engine.InstallAsync(valid.Source, trust, default), "Orphan version directory with an unexpected file is rejected");
    Check(engine.ReadActive().Version == "2.8.1" && platform.Calls.Count == 0,
        "Mismatched orphan version is rejected before backup, service stop, or pointer switch");

    platform = new FakePlatform();
    installRoot = Installation("fast-success");
    Directory.CreateDirectory(Path.Combine(installRoot, "dist"));
    File.WriteAllText(Path.Combine(installRoot, "dist", "index.html"), "old-web");
    engine = new UpdateEngine(installRoot, platform);
    await engine.InstallApplicationFastAsync(valid.Source, trust, default, attemptId, "offline");
    Check(engine.ReadState() is { Phase: "succeeded", AttemptId: var fastAttempt } && fastAttempt == attemptId &&
        File.ReadAllText(Path.Combine(installRoot, "dist", "index.html")) == "test" &&
        platform.Calls.SequenceEqual(new[] { "fast-preflight", "stop", "processes-stopped", "start", "health:2.8.2" }),
        "Fast application update prevalidates, avoids database backup, replaces files and verifies health");

    platform = new FakePlatform { FailNewHealth = true };
    installRoot = Installation("fast-health-rollback");
    Directory.CreateDirectory(Path.Combine(installRoot, "dist"));
    File.WriteAllText(Path.Combine(installRoot, "dist", "index.html"), "old-web");
    engine = new UpdateEngine(installRoot, platform);
    await Reject(() => engine.InstallApplicationFastAsync(valid.Source, trust, default, attemptId), "Fast health failure reports rollback");
    Check(engine.ReadState()?.Phase == "rolled-back" && File.ReadAllText(Path.Combine(installRoot, "dist", "index.html")) == "old-web" &&
        platform.Calls.TakeLast(3).SequenceEqual(new[] { "stop", "start", "health:2.8.1" }),
        "Fast health failure restores old files and original running state");

    platform = new FakePlatform();
    installRoot = Installation("fast-replace-rollback");
    File.WriteAllText(Path.Combine(installRoot, "dist"), "blocks-directory-create");
    engine = new UpdateEngine(installRoot, platform);
    await Reject(() => engine.InstallApplicationFastAsync(valid.Source, trust, default), "Fast file deployment failure reports rollback");
    Check(engine.ReadState()?.Phase == "rolled-back" && File.ReadAllText(Path.Combine(installRoot, "dist")) == "blocks-directory-create" &&
        engine.ReadActive().Version == "2.8.1", "Fast deployment failure keeps the old application intact");

    platform = new FakePlatform { ServiceWasRunning = false, FailNewHealth = true };
    installRoot = Installation("fast-stopped-health");
    Directory.CreateDirectory(Path.Combine(installRoot, "dist"));
    File.WriteAllText(Path.Combine(installRoot, "dist", "index.html"), "old-web");
    engine = new UpdateEngine(installRoot, platform);
    await engine.InstallApplicationFastAsync(valid.Source, trust, default);
    Check(engine.ReadState() is { Phase: "succeeded", ServiceWasRunning: false } && !platform.Calls.Contains("start") &&
        File.ReadAllText(Path.Combine(installRoot, "dist", "index.html")) == "test" && platform.Calls.Contains("processes-stopped"),
        "Fast update preserves an originally stopped Novora service");

    platform = new FakePlatform { FailNewHealth = true, FailOldHealth = true };
    installRoot = Installation("fast-repair-required");
    Directory.CreateDirectory(Path.Combine(installRoot, "dist"));
    File.WriteAllText(Path.Combine(installRoot, "dist", "index.html"), "old-web");
    engine = new UpdateEngine(installRoot, platform);
    await Reject(() => engine.InstallApplicationFastAsync(valid.Source, trust, default, attemptId), "Fast rollback failure reported for repair");
    Check(engine.ReadState() is { Phase: "repair-required", FastSnapshotDirectory: not null, FastFiles: not null, FastPreviousFiles: not null } &&
        Directory.Exists(engine.ReadState()!.FastSnapshotDirectory), "Fast rollback failure retains repair entry and exact snapshot metadata");
    platform.FailOldHealth = false;
    await engine.RecoverAsync();
    Check(engine.ReadState()?.Phase == "rolled-back" && File.ReadAllText(Path.Combine(installRoot, "dist", "index.html")) == "old-web",
        "Fast repair recovery restores retained old files and verifies old version");

    platform = new FakePlatform { ServiceWasRunning = false };
    engine = new UpdateEngine(Installation("stopped-service"), platform);
    await engine.InstallAsync(valid.Source, trust, default);
    Check(engine.ReadState() is { Phase: "succeeded", ServiceWasRunning: false } && platform.Calls.SequenceEqual(new[] { "preflight", "backup", "migrate" }),
        "Update preserves an originally stopped Novora service");
    platform = new FakePlatform { ServiceWasRunning = false, FailMigration = true };
    engine = new UpdateEngine(Installation("stopped-service-failure"), platform);
    await Reject(() => engine.InstallAsync(valid.Source, trust, default), "Failed update from stopped service is reported");
    Check(engine.ReadState() is { Phase: "rolled-back", ServiceWasRunning: false } && !platform.Calls.Contains("start") && engine.ReadActive().Version == "2.8.1",
        "Failure and retry journal retain stopped service state and old version");
    var observations = Directory.GetFiles(eventDirectory, "*.json").Select(path => JsonSerializer.Deserialize<UpdateEvent>(File.ReadAllText(path), UpdatePackage.Json)!).ToArray();
    Check(observations.Select(x => x.Stage).Order().SequenceEqual(new[] { "installing", "succeeded" }) &&
        observations.All(x => x.InstallationId == installationId && x.AttemptId == attemptId && x.Source == "github"), "Install stages preserve initiating identity, attempt and source");
    var deniedOutbox = Path.Combine(testRoot, "outbox-is-file"); File.WriteAllText(deniedOutbox, "unwritable queue fixture");
    using (var deniedTelemetry = new UpdateTelemetry(trust, optedInInstallationId: installationId, stateDirectory: deniedOutbox))
    {
        var deniedEngine = new UpdateEngine(Installation("telemetry-denied"), new FakePlatform(), telemetry: deniedTelemetry);
        await deniedEngine.InstallAsync(valid.Source, trust, default);
        Check(deniedEngine.ReadState()?.Phase == "succeeded", "Telemetry storage failure never interrupts installation");
    }

    platform = new FakePlatform { FailBackup = true };
    engine = new UpdateEngine(Installation("backup-failure"), platform);
    await Reject(() => engine.InstallAsync(valid.Source, trust, default), "Backup failure aborts update");
    Check(engine.ReadActive().Version == "2.8.1" && !platform.Calls.Contains("stop"), "Backup failure leaves running version untouched");

    platform = new FakePlatform { FailNewHealth = true };
    var rollbackEvents = Path.Combine(testRoot, "rollback-events");
    using var rollbackTelemetry = new UpdateTelemetry(trust, optedInInstallationId: installationId, stateDirectory: rollbackEvents);
    engine = new UpdateEngine(Installation("rollback"), platform, telemetry: rollbackTelemetry);
    await Reject(() => engine.InstallAsync(valid.Source, trust, default, attemptId, "offline"), "Bad new health triggers rollback");
    Check(engine.ReadActive().Version == "2.8.1" && engine.ReadState()?.Phase == "rolled-back", "Previous version restored and checked");
    observations = Directory.GetFiles(rollbackEvents, "*.json").Select(path => JsonSerializer.Deserialize<UpdateEvent>(File.ReadAllText(path), UpdatePackage.Json)!).ToArray();
    Check(observations.Count(x => x.Stage == "failed") == 1 && observations.Count(x => x.Stage == "rolled-back") == 1 &&
        observations.All(x => x.AttemptId == attemptId && x.Source == "offline"), "Failure and rollback reported once with same attempt");
    platform.FailNewHealth = false;
    await engine.InstallAsync(valid.Source, trust, default);
    Check(engine.ReadActive().Version == "2.8.2", "Failed version can be safely retried after rollback");

    platform = new FakePlatform { FailNewHealth = true };
    installRoot = Installation("same-version-rollback");
    var previousBuild = new ActiveVersion("2.8.2", "versions/2.8.2-111111111111", "111111111111");
    Directory.CreateDirectory(Path.Combine(installRoot, previousBuild.Directory.Replace('/', Path.DirectorySeparatorChar)));
    UpdatePackage.WriteAtomic(Path.Combine(installRoot, "active-version.json"), previousBuild);
    engine = new UpdateEngine(installRoot, platform);
    await Reject(() => engine.InstallAsync(valid.Source, trust, default), "Same-version build health failure triggers rollback");
    var failedBuildDirectory = Path.Combine(installRoot, "versions", $"2.8.2-{valid.Manifest.Sha256[..12].ToLowerInvariant()}");
    Check(engine.ReadActive() == previousBuild && !Directory.Exists(failedBuildDirectory),
        "Same-version rollback restores the previous build and removes the failed build directory");

    platform = new FakePlatform { FailMigration = true };
    engine = new UpdateEngine(Installation("migration"), platform);
    await Reject(() => engine.InstallAsync(valid.Source, trust, default), "Migration failure triggers rollback");
    Check(engine.ReadActive().Version == "2.8.1" && engine.ReadState()?.Phase == "rolled-back", "Migration failure never marks update complete");

    platform = new FakePlatform { FailNewHealth = true, FailOldHealth = true };
    engine = new UpdateEngine(Installation("repair"), platform);
    await Reject(() => engine.InstallAsync(valid.Source, trust, default), "Rollback health failure reported");
    Check(engine.ReadState()?.Phase == "repair-required", "Repair state retained");
    await Reject(() => engine.InstallAsync(valid.Source, trust, default), "Unfinished update blocks another update");
    platform.FailOldHealth = false;
    await engine.RecoverAsync();
    Check(engine.ReadState()?.Phase == "rolled-back", "Interrupted/failed rollback recoverable");

    var interruptedRoot = Installation("interrupted");
    File.WriteAllText(Path.Combine(interruptedRoot, "active-version.json"), "{\"Version\":\"2.8.1\",\"Directory\":\"versions/2.8.1\"}");
    engine = new UpdateEngine(interruptedRoot, new FakePlatform());
    Check(engine.ReadActive() is { Version: "2.8.1", Directory: "versions/2.8.1", BuildId: null },
        "Legacy active-version pointer remains readable");
    UpdatePackage.WriteAtomic(engine.ActivePath, new ActiveVersion("2.8.1", "versions/2.8.1-abcdef123456", "abcdef123456"));
    Check(engine.ReadActive() is { BuildId: "abcdef123456" }, "Build ID pointer is readable");
    UpdatePackage.WriteAtomic(engine.ActivePath, new ActiveVersion("2.8.1", "versions/2.8.1-../../outside", "../../outside"));
    await Reject(() => Sync(() => engine.ReadActive()), "Build ID path escape denied");
    UpdatePackage.WriteAtomic(engine.ActivePath, new ActiveVersion("2.8.1", "versions/2.8.1-abcdef123456", "abcdef123456"));
    engine = new UpdateEngine(interruptedRoot, new FakePlatform());
    UpdatePackage.WriteAtomic(engine.StatePath, new UpdateState("migrating", "2.8.2", new("2.8.1", "versions/2.8.1-abcdef123456", "abcdef123456"), "interrupted", DateTimeOffset.Now));
    await engine.RecoverAsync();
    Check(engine.ReadActive().Version == "2.8.1" && engine.ReadState()?.Phase == "rolled-back", "Power loss journal recovers previous application");
    UpdatePackage.WriteAtomic(engine.ActivePath, new ActiveVersion("2.8.2", "../../outside"));
    await Reject(() => Sync(() => engine.ReadActive()), "Active version path escape denied");
    using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
    var cancellationEngine = new UpdateEngine(Installation("cancelled"), new FakePlatform());
    try { await cancellationEngine.InstallAsync(valid.Source, trust, cancelled.Token); throw new Exception("Cancellation ignored"); }
    catch (OperationCanceledException) { Check(true, "Cancellation before installation leaves service untouched"); }

    var packageStage = Path.Combine(testRoot, "package-stage");
    UpdatePackage.ExtractPayload(Path.Combine(valid.Source, "payload.zip"), packageStage, null, default);
    File.WriteAllText(Path.Combine(packageStage, "package-lock.json"), "{}");
    var signingKey = Path.Combine(testRoot, "disposable-test-key.pem");
    File.WriteAllText(signingKey, rsa.ExportPkcs8PrivateKeyPem());
    var notesPath = Path.Combine(testRoot, "notes.txt"); File.WriteAllText(notesPath, "Test release");
    var setupFile = Path.Combine(testRoot, "packager-setup-fixture.exe"); File.WriteAllText(setupFile, "Never executed setup fixture");
    var setupUrl = "https://gitee.com/pikanova/novora/releases/download/v2.8.2/Novora-Setup-2.8.2.exe";
    var packageUrl = "https://downloads.example.org/Novora-App-2.8.2-win-x64.zip?download=1";
    var packaged = Path.Combine(testRoot, "packaged");
    var packager = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Novora.Update.Packager/Novora.Update.Packager.csproj"));
    using (var process = new Process { StartInfo = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true } })
    {
        foreach (var value in new[] { "run", "--project", packager, "-c", "Release", "--", packageStage, packaged, trust.Repository, "2.8.1", notesPath, signingKey, setupFile, setupUrl, "--package-url", packageUrl }) process.StartInfo.ArgumentList.Add(value);
        process.Start(); await process.WaitForExitAsync();
        Check(process.ExitCode == 0, "Release packager creates signed assets from staged application");
    }
    var imported = Path.Combine(testRoot, "offline-import");
    var offline = await UpdateClient.ImportAsync(Path.Combine(packaged, "Novora-App-2.8.2-win-x64.nvu"), imported, trust, "2.8.1", new Progress<UpdateProgress>(), default);
    Check(offline.Manifest.Version == "2.8.2" && File.Exists(Path.Combine(imported, "payload.zip")), "Built offline package passes signature and payload verification");
    Check(offline.Manifest.PackageUrl == packageUrl, "Packager signs custom application download URL");
    Check(offline.Manifest.Setup is { } setup && setup.Url == setupUrl && setup.Size == new FileInfo(setupFile).Length &&
        setup.Sha256 == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(setupFile))), "Packager signs full setup URL, size and computed hash");
    var offlineEngine = new UpdateEngine(Installation("offline-install"), new FakePlatform());
    await offlineEngine.InstallAsync(imported, trust, default);
    Check(offlineEngine.ReadState()?.Phase == "succeeded", "Built offline package installs through verified update engine");

    File.WriteAllText(Path.Combine(packageStage, "NovoraLauncher.exe"), "must-not-enter-web-payload");
    async Task<int> RunPackager(params string[] values)
    {
        using var child = new Process { StartInfo = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true } };
        foreach (var value in new[] { "run", "--project", packager, "-c", "Release", "--" }.Concat(values)) child.StartInfo.ArgumentList.Add(value);
        child.Start(); await child.WaitForExitAsync();
        return child.ExitCode;
    }
    var webOutput = Path.Combine(testRoot, "web-package");
    Check(await RunPackager(packageStage, webOutput, trust.Repository, "2.8.1", notesPath, signingKey,
        "--payload-type", "web", "--requires-api-min", "2.8.1", "--requires-api-max", "2.8.4") == 0,
        "Web packager accepts explicit API compatibility range");
    using (var webZip = ZipFile.OpenRead(Path.Combine(webOutput, "Novora-Web-2.8.2-win-x64.zip")))
        Check(webZip.Entries.Select(entry => entry.FullName).SequenceEqual(new[] { "dist/index.html" }),
            "Web package contains only dist files and excludes Launcher files");
    var webManifestBytes = File.ReadAllBytes(Path.Combine(webOutput, "release-manifest.json"));
    var webManifest = UpdatePackage.VerifyManifest(webManifestBytes, File.ReadAllBytes(Path.Combine(webOutput, "release-manifest.sig")), trust, "2.8.1");
    Check(webManifest.Requires is [{ Component: UpdatePackage.ApiPayload, MinimumVersion: "2.8.1", MaximumVersion: "2.8.4" }],
        "Web manifest signs the declared API compatibility range");
    Check(await RunPackager(packageStage, Path.Combine(testRoot, "web-missing-range"), trust.Repository, "2.8.1", notesPath, signingKey,
        "--payload-type", "web") != 0, "Web packager refuses a missing compatibility range");
    var apiOutput = Path.Combine(testRoot, "api-package");
    Check(await RunPackager(packageStage, apiOutput, trust.Repository, "2.8.1", notesPath, signingKey,
        "--payload-type", "api", "--requires-web-min", "2.8.1", "--requires-web-max", "2.8.4") == 0,
        "API packager accepts explicit Web compatibility range");
    using (var apiZip = ZipFile.OpenRead(Path.Combine(apiOutput, "Novora-Api-2.8.2-win-x64.zip")))
        Check(apiZip.Entries.All(entry => entry.FullName is not ("dist/index.html" or "NovoraLauncher.exe")) &&
            apiZip.Entries.Any(entry => entry.FullName == "server-build/server/serve.js") &&
            apiZip.Entries.Any(entry => entry.FullName == "package.json") &&
            apiZip.Entries.Any(entry => entry.FullName == "package-lock.json"),
            "API package contains server payload and metadata without Web or Launcher files");

    var clientStage = Path.Combine(testRoot, "client-stage"); Directory.CreateDirectory(Path.Combine(clientStage, "tray"));
    File.WriteAllText(Path.Combine(clientStage, "NovoraLauncher.exe"), "client");
    File.WriteAllText(Path.Combine(clientStage, "tray", "NovoraTray.exe"), "tray");
    File.WriteAllText(Path.Combine(clientStage, "package.json"), "{\"version\":\"2.8.2\"}");
    var clientOutput = Path.Combine(testRoot, "client-package");
    using (var process = new Process { StartInfo = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true } })
    {
        foreach (var value in new[] { "run", "--project", packager, "-c", "Release", "--", clientStage, clientOutput, trust.Repository, "2.8.1", notesPath, signingKey, "--payload-type", "client" }) process.StartInfo.ArgumentList.Add(value);
        process.Start(); await process.WaitForExitAsync();
        Check(process.ExitCode == 0, "Client payload packager signs only client files");
    }
    var clientManifestBytes = File.ReadAllBytes(Path.Combine(clientOutput, "release-manifest.json"));
    using (var clientManifestJson = JsonDocument.Parse(clientManifestBytes))
        Check(clientManifestJson.RootElement.GetProperty("payloadType").GetString() == "client", "Client payload type is signed in manifest");
    var clientManifest = UpdatePackage.VerifyManifest(clientManifestBytes, File.ReadAllBytes(Path.Combine(clientOutput, "release-manifest.sig")), trust, "2.8.1");
    Check(UpdatePackage.SupportsClientUpdate(clientManifest, "2.8.1") && !UpdatePackage.SupportsApplicationUpdate(clientManifest, "2.8.1"), "Payload compatibility gates separate client and server updates");
    File.Delete(signingKey);
    Console.WriteLine("Update fixtures retained at " + testRoot);
}
finally { /* Retain isolated artifacts for inspection; no installed services/databases were touched. */ }

sealed class FakePlatform : IUpdatePlatform, IFastApplicationPlatform
{
    public List<string> Calls { get; } = [];
    public bool FailBackup, FailNewHealth, FailOldHealth, FailMigration;
    public bool ServiceWasRunning { get; set; } = true;
    bool IUpdatePlatform.ServiceWasRunning => ServiceWasRunning;
    public Task PreflightAsync() { Calls.Add("preflight"); return Task.CompletedTask; }
    public Task PreflightApplicationFastAsync() { Calls.Add("fast-preflight"); return Task.CompletedTask; }
    public Task ConfirmApplicationProcessesStoppedAsync() { Calls.Add("processes-stopped"); return Task.CompletedTask; }
    public Task BackupAsync() { Calls.Add("backup"); if (FailBackup) throw new IOException("Simulated backup error"); return Task.CompletedTask; }
    public Task StopAsync() { Calls.Add("stop"); return Task.CompletedTask; }
    public Task StartAsync() { Calls.Add("start"); return Task.CompletedTask; }
    public Task MigrateAsync(string directory, ReleaseManifest manifest) { Calls.Add("migrate"); if (FailMigration) throw new InvalidOperationException("Simulated migration failure"); return Task.CompletedTask; }
    public Task<bool> HealthyAsync(string version) { Calls.Add("health:" + version); return Task.FromResult(version == "2.8.2" ? !FailNewHealth : !FailOldHealth); }
}

sealed class DownloadHandler(byte[] bytes) : HttpMessageHandler
{
    public long? RangeStart;
    public int Calls;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++; RangeStart = request.Headers.Range?.Ranges.Single().From;
        var start = checked((int)(RangeStart ?? 0));
        var response = new HttpResponseMessage(RangeStart is null ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.PartialContent) { Content = new ByteArrayContent(bytes[start..]) };
        if (RangeStart is not null) response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(start, bytes.Length - 1, bytes.Length);
        return Task.FromResult(response);
    }
}

// The component-target regressions can run without the broader release-packaging fixtures.
static class ComponentTargetFixtures
{
    public static async Task RunAsync(string fixture)
    {
        using var key = RSA.Create(2048);
        var trust = new UpdateTrust("PikaNova/Novora", key.ExportSubjectPublicKeyInfoPem(), "https://update.novorahub.top");
        var root = Path.Combine(fixture, "install");
        Directory.CreateDirectory(root);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var platform = new FakeWindowsComponentPlatform { ServiceWasRunning = true };
        var engine = new WindowsComponentUpdateEngine(root, platform, platform);
        string? serviceJournalPath = null;

        string Payload(string name, string component, string file, string[]? removed = null)
        {
            var artifact = Path.Combine(fixture, name + ".zip");
            var content = System.Text.Encoding.UTF8.GetBytes("updated:" + name);
            var manifest = new WindowsComponentPayloadManifest(1, component, "2.8.6", "win-x64",
                [new(file, content.Length, Convert.ToHexString(SHA256.HashData(content)))], removed);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, json);
            using var archive = ZipFile.Open(artifact, ZipArchiveMode.Create);
            void Add(string path, byte[] contents)
            {
                using var output = archive.CreateEntry(path).Open();
                output.Write(contents);
            }
            Add("manifest.json", bytes);
            Add("manifest.sig", key.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            Add("files/" + file, content);
            return artifact;
        }

        foreach (var (component, file) in new[]
        {
            ("launcher", "NovoraLauncher.exe"),
            ("control-center", "Web/index.html"),
            ("service-host", "NovoraServiceHost.exe")
        })
        {
            var path = Path.Combine(root, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "previous:" + component);
            var result = await engine.InstallAsync(component, root + Path.DirectorySeparatorChar, Payload(component, component, file), trust,
                serviceName: component == "service-host" ? "Novora" : null, parentProcessId: component == "service-host" ? null : 123);
            Require(result.Status == "Succeeded" && await File.ReadAllTextAsync(path) == "updated:" + component, component + " updates a flat install");
            if (component == "service-host")
            {
                serviceJournalPath = result.JournalPath!;
                var journal = JsonSerializer.Deserialize<WindowsComponentUpdateJournal>(File.ReadAllText(serviceJournalPath), json)!;
                File.WriteAllText(serviceJournalPath, JsonSerializer.Serialize(journal with { Phase = "deploying" }, json));
                await engine.RecoverPendingAsync();
                Require(JsonSerializer.Deserialize<WindowsComponentUpdateJournal>(File.ReadAllText(serviceJournalPath), json)!.Phase == "rolled-back",
                    "interrupted flat ServiceHost update reaches a terminal rollback");
            }
            else
                await engine.RollbackCommittedAsync(result.JournalPath!);
            Require(await File.ReadAllTextAsync(path) == "previous:" + component, component + " restores the previous flat file");
        }

        var serviceZip = Path.Combine(fixture, "service-host.zip");
        var versionRoot = Path.Combine(root, "versions", "2.8.5-0123456789ab");
        Directory.CreateDirectory(versionRoot);
        var versionHost = Path.Combine(versionRoot, "NovoraServiceHost.exe");
        await File.WriteAllTextAsync(versionHost, "versioned host");
        platform.Calls.Clear();
        await RejectTarget(() => engine.InstallAsync("service-host", versionRoot, serviceZip, trust, "Novora"), "versioned ServiceHost update must use full setup");
        var historical = JsonSerializer.Deserialize<WindowsComponentUpdateJournal>(File.ReadAllText(serviceJournalPath!), json)! with
        {
            TargetRoot = versionRoot, Phase = "succeeded"
        };
        File.WriteAllText(serviceJournalPath!, JsonSerializer.Serialize(historical, json));
        await engine.RecoverPendingAsync(); // Historical terminal records must not block discovery.
        await RejectTarget(() => engine.RollbackCommittedAsync(serviceJournalPath!), "committed rollback cannot rewrite the versioned ServiceHost");
        File.WriteAllText(serviceJournalPath!, JsonSerializer.Serialize(historical with { Phase = "deploying" }, json));
        await RejectTarget(() => engine.RecoverPendingAsync(), "interrupted flat journal cannot be redirected into a version directory");
        await RejectTarget(() => engine.InstallAsync("service-host", root + "-outside", serviceZip, trust, "Novora"), "target outside install root is rejected");
        await RejectTarget(() => engine.InstallAsync("updater", root, serviceZip, trust), "Updater cannot target the flat install root");
        await RejectTarget(() => engine.InstallAsync("service-host", root,
            Payload("wrong-owner", "service-host", "NovoraServiceHost.exe", ["updater/trust.json"]), trust, "Novora"),
            "signed flat update cannot remove another component's files");
        await RejectTarget(() => engine.InstallAsync("control-center", root,
            Payload("traversal", "control-center", "Web/../active-version.json"), trust, parentProcessId: 123),
            "signed flat update cannot traverse out of its allowed directory");
        Require(platform.Calls.Count == 0 && await File.ReadAllTextAsync(versionHost) == "versioned host",
            "rejected targets do not touch the service or the versioned file");

        var junction = Path.Combine(root, "tray");
        var outside = Directory.CreateDirectory(Path.Combine(fixture, "outside")).FullName;
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "New-Item -ItemType Junction -Path $env:NOVORA_TEST_JUNCTION -Target $env:NOVORA_TEST_JUNCTION_TARGET -ErrorAction Stop | Out-Null" })
            start.ArgumentList.Add(argument);
        start.Environment["NOVORA_TEST_JUNCTION"] = junction;
        start.Environment["NOVORA_TEST_JUNCTION_TARGET"] = outside;
        try
        {
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync();
            Require(process.ExitCode == 0 && Directory.Exists(junction), "flat component junction fixture created");
            await RejectTarget(() => engine.InstallAsync("launcher", root,
                Payload("linked-tray", "launcher", "tray/NovoraTray.exe"), trust, parentProcessId: 123),
                "flat component update cannot follow a junction in an allowed directory");
            Require(!File.Exists(Path.Combine(outside, "NovoraTray.exe")) && platform.Calls.Count == 0,
                "junction refusal leaves the external directory and client untouched");
        }
        finally
        {
            if (Directory.Exists(junction)) Directory.Delete(junction, recursive: false);
        }

        static async Task RejectTarget(Func<Task> action, string message)
        {
            try { await action(); }
            catch (InvalidDataException) { Console.WriteLine("PASS: " + message); return; }
            throw new InvalidOperationException("FAIL: " + message);
        }

        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("FAIL: " + message);
            Console.WriteLine("PASS: " + message);
        }
    }

    public static async Task TestAsync()
    {
        var fixture = Directory.CreateTempSubdirectory("novora-component-targets-").FullName;
        try { await RunAsync(fixture); }
        finally { Directory.Delete(fixture, recursive: true); }
    }
}

sealed class FakeWindowsComponentPlatform : IWindowsComponentUpdatePlatform, IUpdaterReplacementHandoff
{
    public List<string> Calls { get; } = [];
    public bool ServiceWasRunning { get; init; }
    public bool FailNextHealth { get; set; }
    public Task<bool> IsServiceRunningAsync(string serviceName, CancellationToken token) { Calls.Add("service-state"); return Task.FromResult(ServiceWasRunning); }
    public Task StopServiceAsync(string serviceName, CancellationToken token) { Calls.Add("stop"); return Task.CompletedTask; }
    public Task StartServiceAsync(string serviceName, CancellationToken token) { Calls.Add("start"); return Task.CompletedTask; }
    public Task<bool> WaitForServiceHealthyAsync(string serviceName, TimeSpan timeout, CancellationToken token) { Calls.Add("health"); if (FailNextHealth) { FailNextHealth = false; return Task.FromResult(false); } return Task.FromResult(true); }
    public Task WaitForParentClosedAsync(int processId, CancellationToken token) { Calls.Add("wait-parent"); return Task.CompletedTask; }
    public Task ScheduleAsync(PendingUpdaterReplacement replacement, CancellationToken token) => throw new InvalidOperationException("Unexpected helper handoff.");
}
