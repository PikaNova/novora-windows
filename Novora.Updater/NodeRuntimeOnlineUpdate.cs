using System.IO.Compression;
using Novora.MaintenanceCore;
using Novora.Update;

namespace Novora.Updater;

/// <summary>Online Node.js runtime update orchestration for the shared maintenance transaction.</summary>
public static class NodeRuntimeOnlineUpdate
{
    public const string PlanId = "node-runtime-update";

    /// <summary>
    /// Queries the signed node-runtime release, then downloads, verifies, extracts, probes,
    /// and applies it under the caller's shared maintenance lock and journal.
    /// </summary>
    public static async Task<MaintenanceJournal> ApplyOnlineAsync(
        MaintenanceCoordinator coordinator,
        string installRoot,
        string dataRoot,
        UpdateTrust trust,
        string channel,
        IProgress<UpdateProgress>? progress = null,
        string? expectedVersion = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(trust);
        if (channel is not ("stable" or "beta")) throw new ArgumentException("更新渠道必须为 stable 或 beta。", nameof(channel));

        var root = Path.GetFullPath(installRoot);
        var data = Path.GetFullPath(dataRoot);
        var currentVersion = await NodeRuntimePackageAdapter.ReadNodeVersionAsync(
            RuntimeVersionState.ResolveNodePath(root), cancellationToken);
        using var client = new ComponentReleaseClient();
        var release = await client.QueryAsync(trust, UpdatePackage.NodeRuntimePayload, channel,
            currentVersion, UpdatePackage.UpdaterVersion, token: cancellationToken)
            ?? throw new InvalidOperationException("当前渠道没有可用的 Node.js 运行时更新。");
        if (!release.IsCompatible)
            throw new InvalidOperationException(release.CompatibilityIssue ?? "Node.js 运行时更新与当前 Updater 不兼容。");
        if (expectedVersion is not null && !string.Equals(release.Manifest.Version, expectedVersion, StringComparison.Ordinal))
            throw new InvalidOperationException("Node.js 发布版本在检查后已变化，请重新检查更新。");

        var engine = new RuntimeUpdateEngine(root);
        var platform = new NodeRuntimeUpdatePlatform(root, data, release.Manifest.Artifact.Size, progress);
        var workDirectory = CreateWorkDirectory(root);
        var plan = new MaintenancePlan(PlanId, release.Manifest.Version,
        [
            new MaintenanceStage("verify-and-deploy-runtime", async token =>
            {
                var artifactPath = Path.Combine(workDirectory, "release.nvu");
                await client.DownloadAsync(release, artifactPath, progress ?? new SilentProgress(), token);
                var package = await ReadPackageAsync(artifactPath, workDirectory, token);
                var lockedCurrentVersion = await NodeRuntimePackageAdapter.ReadNodeVersionAsync(
                    RuntimeVersionState.ResolveNodePath(root), token);
                var manifest = await NodeRuntimePackageAdapter.VerifyPackageAsync(package, trust, lockedCurrentVersion, token);
                if (!string.Equals(manifest.Version, release.Manifest.Version, StringComparison.Ordinal))
                    throw new InvalidDataException("Node.js 包内清单版本与在线签名发布清单不一致。");

                var payloadDirectory = Path.Combine(workDirectory, "payload");
                UpdatePackage.ExtractPayload(package.PayloadPath, payloadDirectory, progress, token,
                    UpdatePackage.NodeRuntimePayload);
                var runtimeDirectory = Path.Combine(payloadDirectory, "runtime");
                await NodeRuntimePackageAdapter.ValidateBinaryVersionAsync(
                    Path.Combine(runtimeDirectory, "node.exe"), manifest.Version, token);
                await engine.ApplyAsync(runtimeDirectory, manifest.Version, platform, token);
            }, async _ =>
            {
                if (File.Exists(Path.Combine(root, "updater", "runtime-update.json")))
                    await engine.RecoverAsync(platform);
            })
        ]);

        try
        {
            return await coordinator.RunAsync(plan, cancellationToken);
        }
        finally
        {
            TryDeleteWorkDirectory(workDirectory);
        }
    }

    /// <summary>Restores a stale runtime journal while satisfying the shared coordinator recovery contract.</summary>
    public static Task<MaintenanceJournal> RecoverAsync(
        MaintenanceCoordinator coordinator,
        string installRoot,
        string dataRoot,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        var root = Path.GetFullPath(installRoot);
        var platform = new NodeRuntimeUpdatePlatform(root, Path.GetFullPath(dataRoot), 0, progress, recovery: true);
        var engine = new RuntimeUpdateEngine(root);
        var plan = new MaintenancePlan("node-runtime-recovery", null,
        [
            new MaintenanceStage("restore-runtime-pointer", async _ =>
            {
                await platform.PreflightAsync();
                if (File.Exists(Path.Combine(root, "updater", "runtime-update.json")))
                    await engine.RecoverAsync(platform);
            })
        ], IsRecovery: true, RecoverablePlanIds: [PlanId, "node-runtime-recovery"]);
        return coordinator.RunAsync(plan, cancellationToken);
    }

    private static string CreateWorkDirectory(string root)
    {
        var parent = Path.Combine(root, "updater");
        Directory.CreateDirectory(parent);
        var fullParent = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(parent, "node-runtime-work-" + Guid.NewGuid().ToString("N")));
        if (!path.StartsWith(fullParent, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Node.js 暂存目录必须位于安装目录的 updater 文件夹中。");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteWorkDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static async Task<ComponentUpdatePackage> ReadPackageAsync(string artifactPath, string workDirectory, CancellationToken token)
    {
        var manifestPath = Path.Combine(workDirectory, "release-manifest.json");
        var signaturePath = Path.Combine(workDirectory, "release-manifest.sig");
        var payloadPath = Path.Combine(workDirectory, "payload.zip");
        using var archive = ZipFile.OpenRead(artifactPath);
        var expected = new HashSet<string>(StringComparer.Ordinal)
            { "release-manifest.json", "release-manifest.sig", "payload.zip" };
        if (archive.Entries.Count != expected.Count || archive.Entries.Any(entry => !expected.Remove(entry.FullName)) || expected.Count != 0)
            throw new InvalidDataException("Node.js artifact 必须是只含清单、签名和 payload 的标准 .nvu 包。");

        await CopyEntryAsync(archive.GetEntry("release-manifest.json")!, manifestPath, 64 * 1024, token);
        await CopyEntryAsync(archive.GetEntry("release-manifest.sig")!, signaturePath, 1024, token);
        await CopyEntryAsync(archive.GetEntry("payload.zip")!, payloadPath, 4L * UpdatePackage.MaximumPackageBytes, token);
        return new ComponentUpdatePackage(manifestPath, signaturePath, payloadPath);
    }

    private static async Task CopyEntryAsync(ZipArchiveEntry entry, string destination, long maximum, CancellationToken token)
    {
        if (entry.Length < 0 || entry.Length > maximum) throw new InvalidDataException("Node.js artifact 内的文件超过大小限制。");
        await using var input = entry.Open();
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await input.CopyToAsync(output, token);
        if (output.Length != entry.Length) throw new InvalidDataException("Node.js artifact 内的文件长度不完整。");
    }

    private sealed class SilentProgress : IProgress<UpdateProgress>
    {
        public void Report(UpdateProgress value) { }
    }
}
