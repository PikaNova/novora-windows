using System.Security.Cryptography;
using System.Text.Json;

namespace Novora.Update;

public sealed record ActiveVersion(string Version, string Directory, string? BuildId = null, string? ClientDirectory = null);
public sealed record UpdateState(string Phase, string TargetVersion, ActiveVersion Previous, string Detail, DateTimeOffset Time, string? AttemptId = null, string? Source = null, bool ServiceWasRunning = true, string? ClientBackupDirectory = null, string[]? ClientFiles = null, string[]? ClientPreviousFiles = null, string? FastSnapshotDirectory = null, string[]? FastFiles = null, string[]? FastPreviousFiles = null, string? ClientTargetDirectory = null);

public interface IUpdatePlatform
{
    bool ServiceWasRunning => true;
    Task PreflightAsync();
    Task BackupAsync();
    Task StopAsync();
    Task MigrateAsync(string directory, ReleaseManifest manifest);
    Task StartAsync();
    Task<bool> HealthyAsync(string expectedVersion);
}

/// <summary>
/// Platform operations used by the in-place application fast path. The full
/// maintenance transaction deliberately continues to use only IUpdatePlatform.
/// </summary>
public interface IFastApplicationPlatform
{
    bool ServiceWasRunning { get; }
    Task PreflightApplicationFastAsync();
    Task ConfirmApplicationProcessesStoppedAsync();
}

public sealed class UpdateEngine(string root, IUpdatePlatform platform, IProgress<UpdateProgress>? progress = null, UpdateTelemetry? telemetry = null)
{
    public string StatePath => Path.Combine(root, "updater", "state.json");
    public string ActivePath => Path.Combine(root, "active-version.json");
    public ActiveVersion ReadActive() => ReadActive(root);

    public static ActiveVersion ReadActive(string root)
    {
        var path = Path.Combine(root, "active-version.json");
        if (!File.Exists(path))
        {
            using var package = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "package.json")));
            var version = package.RootElement.GetProperty("version").GetString()!;
            UpdatePackage.ParseVersion(version);
            return new(version, ".");
        }
        var active = JsonSerializer.Deserialize<ActiveVersion>(File.ReadAllText(path), UpdatePackage.Json) ?? throw new InvalidDataException("活动版本配置无效。");
        ValidateActiveVersion(active);
        return active;
    }

    internal static void ValidateActiveVersion(ActiveVersion active)
    {
        UpdatePackage.ParseVersion(active.Version);
        if (active.ClientDirectory is not null) ClientLayout.ValidateDirectory(active.ClientDirectory);
        var legacyDirectory = "versions/" + active.Version;
        var versionDirectory = active.BuildId is null
            ? legacyDirectory
            : $"versions/{active.Version}-{active.BuildId}";
        if (active.BuildId is not null && (active.BuildId.Length != 12 || active.BuildId.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))))
            throw new InvalidDataException("活动版本构建标识无效。");
        if (active.Directory != versionDirectory && (active.BuildId is not null || active.Directory != "." && active.Directory != legacyDirectory))
            throw new InvalidDataException("活动版本路径无效。");
    }

    private static Dictionary<string, string> ReadVersionFileHashes(string directory)
    {
        var root = new DirectoryInfo(directory);
        var pending = new Stack<(DirectoryInfo Directory, string Relative)>();
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        pending.Push((root, ""));
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var entry in current.Directory.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("目标版本目录包含链接，拒绝复用。");
                var relative = string.IsNullOrEmpty(current.Relative) ? entry.Name : current.Relative + "/" + entry.Name;
                if (entry is DirectoryInfo child) pending.Push((child, relative));
                else if (entry is FileInfo file)
                {
                    using var stream = file.OpenRead();
                    files.Add(relative, Convert.ToHexString(SHA256.HashData(stream)));
                }
                else throw new InvalidDataException("目标版本目录包含不支持的文件类型，拒绝复用。");
            }
        }
        return files;
    }

    private static bool VersionDirectoriesMatch(string expected, string existing)
    {
        var expectedFiles = ReadVersionFileHashes(expected);
        var existingFiles = ReadVersionFileHashes(existing);
        return expectedFiles.Count == existingFiles.Count &&
            expectedFiles.All(entry => existingFiles.TryGetValue(entry.Key, out var hash) && hash == entry.Value);
    }

    public UpdateState? ReadState() => File.Exists(StatePath) ? JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(StatePath), UpdatePackage.Json) : null;
    public static bool NeedsRecovery(string phase) => phase is "stopping" or "migrating" or "switching" or "verifying" or "rolling-back" or "repair-required";

    public async Task InstallAsync(string source, UpdateTrust trust, CancellationToken token, string? updateAttemptId = null, string? updateSource = null)
    {
        if (ReadState() is { } existing && NeedsRecovery(existing.Phase)) throw new InvalidOperationException("存在未完成更新，请先恢复上一可用版本。");
        var previous = ReadActive();
        var clientDirectory = ClientLayout.ResolveRelativeDirectory(root);
        var serviceWasRunning = true;
        var attemptId = Guid.TryParse(updateAttemptId, out var parsedAttempt) ? parsedAttempt.ToString() : Guid.NewGuid().ToString();
        token.ThrowIfCancellationRequested();
        var manifestBytes = UpdatePackage.ReadBounded(Path.Combine(source, "release-manifest.json"), 64 * 1024);
        var signature = UpdatePackage.ReadBounded(Path.Combine(source, "release-manifest.sig"), 1024);
        var manifest = UpdatePackage.VerifyManifest(manifestBytes, signature, trust, previous.Version);
        if (!UpdatePackage.SupportsApplicationUpdate(manifest, previous.Version))
            throw new InvalidOperationException("此版本不满足应用包兼容要求，请下载签名清单指定的完整安装包。");
        var buildId = manifest.Sha256[..12].ToLowerInvariant();
        var versionDirectory = $"versions/{manifest.Version}-{buildId}";
        var destination = Path.Combine(root, versionDirectory.Replace('/', Path.DirectorySeparatorChar));
        var staging = destination + ".staging-" + Guid.NewGuid().ToString("N");
        void State(string phase, string detail)
        {
            var state = new UpdateState(phase, manifest.Version, previous, detail, DateTimeOffset.Now, attemptId, updateSource, serviceWasRunning);
            UpdatePackage.WriteAtomic(StatePath, state);
            if (phase is "succeeded" or "failed" or "rolled-back" or "repair-required") RecordHistory(state);
            var stage = phase switch { "stopping" => "installing", "succeeded" => "succeeded", "failed" => "failed", "rolled-back" => "rolled-back", _ => null };
            if (stage is not null)
            {
                var current = stage == "succeeded" ? manifest.Version : previous.Version;
                telemetry?.Queue(stage, current, manifest.Version, stage is "failed" or "rolled-back" ? "INSTALL_FAILED" : null, attemptId, updateSource);
            }
            progress?.Report(new(detail, PhaseId: phase));
        }
        var stopping = false;
        var createdVersion = false;
        try
        {
            State("preparing", "检查安装状态与运行环境");
            token.ThrowIfCancellationRequested();
            // Copy untrusted user cache into an administrator-owned location before validating/extracting.
            Directory.CreateDirectory(staging);
            var payload = Path.Combine(staging, "payload.zip");
            File.Copy(Path.Combine(source, "payload.zip"), payload);
            State("preparing", "验证签名与应用文件完整性");
            await UpdatePackage.VerifyPayloadAsync(payload, manifest, token);
            var application = Path.Combine(staging, "application");
            UpdatePackage.ExtractPayload(payload, application, progress, token, manifest.PayloadType);
            using (var package = JsonDocument.Parse(File.ReadAllText(Path.Combine(application, "package.json"))))
                if (package.RootElement.GetProperty("version").GetString() != manifest.Version) throw new InvalidDataException("应用版本与签名清单不一致。");
            ValidateMigrations(application, manifest);
            var reuseDestination = Directory.Exists(destination);
            if (reuseDestination && !VersionDirectoriesMatch(application, destination))
                throw new InvalidOperationException("目标版本目录与已验证更新 payload 不一致，请使用完整安装包修复或联系管理员检查。");
            await platform.PreflightAsync();
            serviceWasRunning = platform.ServiceWasRunning;
            State("backing-up", "创建数据库保护备份，业务服务继续运行");
            await platform.BackupAsync();
            token.ThrowIfCancellationRequested();
            if (!reuseDestination)
            {
                Directory.Move(application, destination);
                createdVersion = true;
            }
            State("stopping", "停止业务服务，准备切换版本");
            stopping = true;
            if (serviceWasRunning) await platform.StopAsync();
            State("migrating", "执行与上一版兼容的数据库迁移");
            await platform.MigrateAsync(destination, manifest);
            State("switching", "切换应用版本");
            UpdatePackage.WriteAtomic(ActivePath, new ActiveVersion(manifest.Version, versionDirectory, buildId, clientDirectory));
            State("verifying", "启动新版本并检查实际版本与 HTTP 健康");
            if (serviceWasRunning)
            {
                await platform.StartAsync();
                if (!await platform.HealthyAsync(manifest.Version)) throw new InvalidOperationException("新版健康检查失败。");
            }
            State("succeeded", serviceWasRunning ? "更新成功，上一可用版本与数据库保护备份已保留" : "更新成功，Novora 服务原本已停止，保持停止状态");
        }
        catch (Exception error)
        {
            if (stopping) telemetry?.Queue("failed", previous.Version, manifest.Version, "INSTALL_FAILED", attemptId, updateSource);
            if (stopping)
            {
                State("rolling-back", "更新失败，正在恢复上一可用应用版本");
                try
                {
                    if (serviceWasRunning) await platform.StopAsync();
                    UpdatePackage.WriteAtomic(ActivePath, previous);
                    if (serviceWasRunning)
                    {
                        await platform.StartAsync();
                        if (!await platform.HealthyAsync(previous.Version)) throw new InvalidOperationException("旧版健康检查失败。");
                    }
                    State("rolled-back", "更新失败，已恢复上一可用版本。数据库保护备份已保留。");
                }
                catch { State("repair-required", "自动恢复未完成，请查看更新记录并修复。数据库保护备份已保留。"); }
            }
            else State("failed", "更新未完成，未切换应用版本。");
            throw new InvalidOperationException(ReadState()!.Detail + " " + error.Message, error);
        }
        finally
        {
            // Cleanup after a committed update is best-effort; it must not turn success into a rollback.
            var stagingClean = TryDeleteDirectory(staging);
            var versionClean = true;
            // Failed prepared code can be downloaded/retried again. Never delete an active or unrecovered version.
            if (createdVersion && ReadState()?.Phase is "failed" or "rolled-back" && ReadActive().Directory != versionDirectory)
            {
                var expected = Path.GetFullPath(Path.Combine(root, versionDirectory.Replace('/', Path.DirectorySeparatorChar)));
                if (Path.GetFullPath(destination) != expected || Path.GetDirectoryName(expected) != Path.GetFullPath(Path.Combine(root, "versions")))
                    throw new InvalidDataException("更新清理路径超出版本目录。");
                versionClean = TryDeleteDirectory(expected);
            }
            if (!stagingClean || !versionClean)
            {
                try { UpdatePackage.WriteAtomic(Path.Combine(root, "updater", "cleanup-pending.json"), new { attemptId, staging = stagingClean ? null : staging, version = versionClean ? null : destination, time = DateTimeOffset.Now }); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                try { progress?.Report(new("部分更新临时文件暂未清理")); }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public async Task InstallApplicationFastAsync(string source, UpdateTrust trust, CancellationToken token,
        string? updateAttemptId = null, string? updateSource = null)
    {
        if (platform is not IFastApplicationPlatform fast)
            throw new InvalidOperationException("当前更新平台不支持应用快速更新。");
        if (ReadState() is { } existing && NeedsRecovery(existing.Phase))
            throw new InvalidOperationException("存在未完成更新，请先恢复上一可用版本。");

        var previous = ReadActive();
        var attemptId = Guid.TryParse(updateAttemptId, out var parsedAttempt) ? parsedAttempt.ToString() : Guid.NewGuid().ToString();
        token.ThrowIfCancellationRequested();
        var manifestBytes = UpdatePackage.ReadBounded(Path.Combine(source, "release-manifest.json"), 64 * 1024);
        var signature = UpdatePackage.ReadBounded(Path.Combine(source, "release-manifest.sig"), 1024);
        var manifest = UpdatePackage.VerifyManifest(manifestBytes, signature, trust, previous.Version);
        if (!UpdatePackage.SupportsApplicationUpdate(manifest, previous.Version))
            throw new InvalidOperationException("此版本不满足应用快速更新兼容要求，请使用完整安装包。");
        if (File.Exists(ComponentVersionState.PathFor(root)))
            throw new InvalidOperationException("当前安装使用独立 Web/API 组件版本，不能应用服务器快速更新；请使用完整安装包。");

        var staging = Path.Combine(root, "updater", "application-fast-" + attemptId);
        var snapshot = Path.Combine(root, "updater", "application-snapshot-" + attemptId);
        var serviceWasRunning = true;
        var stopping = false;
        var switching = false;
        var committed = false;
        string[] managedFiles = [];
        string[] previousManagedFiles = [];
        void State(string phase, string detail)
        {
            var state = new UpdateState(phase, manifest.Version, previous, detail, DateTimeOffset.Now, attemptId, updateSource,
                serviceWasRunning, FastSnapshotDirectory: Directory.Exists(snapshot) ? snapshot : null,
                FastFiles: managedFiles.Length == 0 ? null : managedFiles,
                FastPreviousFiles: previousManagedFiles.Length == 0 ? null : previousManagedFiles);
            UpdatePackage.WriteAtomic(StatePath, state);
            if (phase is "succeeded" or "failed" or "rolled-back" or "repair-required") RecordHistory(state);
            progress?.Report(new(detail, AttemptId: attemptId, PhaseId: phase));
        }

        try
        {
            State("preparing", "预下载包已验签，正在检查应用路径、服务归属、空间和文件占用");
            await fast.PreflightApplicationFastAsync();
            serviceWasRunning = fast.ServiceWasRunning;
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(staging);
            var payload = Path.Combine(staging, "payload.zip");
            File.Copy(Path.Combine(source, "payload.zip"), payload);
            State("preparing", "正在校验应用包大小、SHA256 和签名内容");
            await UpdatePackage.VerifyPayloadAsync(payload, manifest, token);
            CheckFastSpace(payload, root);
            var application = Path.Combine(staging, "application");
            UpdatePackage.ExtractPayload(payload, application, progress, token, manifest.PayloadType);
            using (var package = JsonDocument.Parse(File.ReadAllText(Path.Combine(application, "package.json"))))
                if (package.RootElement.GetProperty("version").GetString() != manifest.Version)
                    throw new InvalidDataException("应用版本与签名清单不一致。");
            ValidateMigrations(application, manifest);
            managedFiles = Directory.EnumerateFiles(application, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(application, path))
                .ToArray();
            previousManagedFiles = EnumerateManagedFiles(root).ToArray();
            State("verified", "应用包验证通过，准备短暂停止 Novora 服务");
            Directory.CreateDirectory(snapshot);
            SnapshotManagedFiles(previousManagedFiles, snapshot);
            stopping = serviceWasRunning;
            if (stopping)
            {
                State("stopping", "正在停止 Novora 服务并等待本安装目录 Node/ServiceHost 退出");
                await platform.StopAsync();
            }
            await fast.ConfirmApplicationProcessesStoppedAsync();
            State("switching", "正在逐文件替换受管应用文件");
            switching = true;
            foreach (var stale in previousManagedFiles.Except(managedFiles, StringComparer.OrdinalIgnoreCase))
            {
                var stalePath = Path.GetFullPath(Path.Combine(root, stale));
                EnsureWithinRoot(stalePath, root);
                if (File.Exists(stalePath)) File.Delete(stalePath);
            }
            ReplaceManagedFiles(managedFiles, application, progress);
            if (manifest.Migrations is { Length: > 0 })
            {
                State("migrating", "正在执行清单声明的向后兼容数据库迁移");
                await platform.MigrateAsync(root, manifest);
            }
            State("verifying", "正在启动 Novora 并验证实际版本与 HTTP 健康");
            if (stopping)
            {
                await platform.StartAsync();
                if (!await platform.HealthyAsync(manifest.Version)) throw new InvalidOperationException("新版健康检查失败。");
            }
            else if (serviceWasRunning && !await platform.HealthyAsync(manifest.Version)) throw new InvalidOperationException("新版健康检查失败。");
            UpdatePackage.WriteAtomic(ActivePath, new ActiveVersion(manifest.Version, ".", ClientDirectory: previous.ClientDirectory));
            committed = true;
            State("succeeded", serviceWasRunning ? "应用更新成功，Novora 服务已恢复" : "应用更新成功，Novora 服务原本已停止，保持停止状态");
        }
        catch (Exception error)
        {
            if (!stopping && !switching)
            {
                State("failed", "应用快速更新未完成，服务未停止");
                throw new InvalidOperationException(ReadState()!.Detail + " " + error.Message, error);
            }
            State("rolling-back", "更新失败，正在恢复旧应用文件和原服务状态");
            try
            {
                if (serviceWasRunning) await platform.StopAsync();
                RestoreManagedFiles(previousManagedFiles, managedFiles, snapshot);
                UpdatePackage.WriteAtomic(ActivePath, previous);
                if (serviceWasRunning)
                {
                    await platform.StartAsync();
                    if (!await platform.HealthyAsync(previous.Version)) throw new InvalidOperationException("旧版健康检查失败。");
                }
                State("rolled-back", "更新失败，已恢复旧应用文件和原服务状态");
            }
            catch (Exception rollbackError)
            {
                State("repair-required", "自动恢复未完成，请使用修复入口：" + rollbackError.Message);
            }
            throw new InvalidOperationException(ReadState()!.Detail + " " + error.Message, error);
        }
        finally
        {
            var stagingClean = TryDeleteDirectory(staging);
            var snapshotClean = !committed || TryDeleteDirectory(snapshot);
            if (committed && (!stagingClean || !snapshotClean))
            {
                try { UpdatePackage.WriteAtomic(Path.Combine(root, "updater", "cleanup-pending.json"), new { attemptId, staging = stagingClean ? null : staging, snapshot = snapshotClean ? null : snapshot, time = DateTimeOffset.Now }); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                try { progress?.Report(new("更新成功，部分临时文件暂未清理", AttemptId: attemptId)); }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private void SnapshotManagedFiles(IEnumerable<string> files, string snapshotRoot)
    {
        foreach (var relative in files)
        {
            var source = Path.Combine(root, relative);
            var target = Path.Combine(snapshotRoot, relative);
            if (!File.Exists(source)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target);
        }
    }

    private static IEnumerable<string> EnumerateManagedFiles(string installRoot)
    {
        foreach (var directory in new[] { "dist", "server-build", "node_modules", "migrations" })
        {
            var path = Path.Combine(installRoot, directory);
            if (!Directory.Exists(path)) continue;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                yield return Path.GetRelativePath(installRoot, file);
        }
        foreach (var file in new[] { "package.json", "package-lock.json" })
            if (File.Exists(Path.Combine(installRoot, file))) yield return file;
    }

    private static void CheckFastSpace(string payload, string installRoot)
    {
        using var archive = System.IO.Compression.ZipFile.OpenRead(payload);
        var expanded = archive.Entries.Aggregate(0L, (sum, entry) => checked(sum + entry.Length));
        var snapshot = EnumerateManagedFiles(installRoot).Aggregate(0L, (sum, relative) =>
        {
            var path = Path.Combine(installRoot, relative);
            return File.Exists(path) ? checked(sum + new FileInfo(path).Length) : sum;
        });
        var required = checked(new FileInfo(payload).Length + expanded + snapshot + 128L * 1024 * 1024);
        if (new DriveInfo(Path.GetPathRoot(installRoot)!).AvailableFreeSpace < required)
            throw new IOException("应用磁盘空间不足以暂存更新并保留旧应用文件快照。");
    }

    private void ReplaceManagedFiles(IEnumerable<string> files, string applicationRoot, IProgress<UpdateProgress>? progress)
    {
        var inventory = files.ToArray();
        var completed = 0;
        foreach (var relative in inventory)
        {
            var source = Path.GetFullPath(Path.Combine(applicationRoot, relative));
            var target = Path.GetFullPath(Path.Combine(root, relative));
            EnsureWithinRoot(source, applicationRoot); EnsureWithinRoot(target, root);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, true);
            progress?.Report(new("部署应用：" + relative, ++completed, inventory.Length, PhaseId: "replacing", Unit: "files"));
        }
    }

    private void RestoreManagedFiles(IEnumerable<string> previousFiles, IEnumerable<string> targetFiles, string snapshotRoot)
    {
        foreach (var relative in previousFiles.Union(targetFiles, StringComparer.OrdinalIgnoreCase))
        {
            var target = Path.GetFullPath(Path.Combine(root, relative));
            EnsureWithinRoot(target, root);
            var source = Path.Combine(snapshotRoot, relative);
            if (File.Exists(source)) File.Copy(source, target, true);
            else if (File.Exists(target)) File.Delete(target);
        }
    }

    private static void EnsureWithinRoot(string path, string root)
    {
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("应用更新路径越界。");
    }

    private static bool TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static void ValidateMigrations(string directory, ReleaseManifest manifest)
    {
        foreach (var relative in manifest.Migrations ?? [])
        {
            var path = Path.GetFullPath(Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar)));
            var prefix = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                throw new InvalidDataException("缺少签名清单指定的迁移文件。");
            UpdatePackage.ValidateMigrationSql(File.ReadAllText(path));
        }
    }

    public async Task RecoverAsync()
    {
        var state = ReadState() ?? throw new InvalidOperationException("没有更新记录。");
        if (state.Phase is "succeeded" or "rolled-back" or "failed") return;
        if (!NeedsRecovery(state.Phase)) throw new InvalidOperationException("当前没有需要恢复的更新。");
        try { ValidateActiveVersion(state.Previous); }
        catch (InvalidDataException error) { throw new InvalidDataException("恢复路径无效。", error); }
        progress?.Report(new("恢复上次更新前的应用版本"));
        var attemptId = state.AttemptId ?? Guid.NewGuid().ToString();
        if (state.ServiceWasRunning) await platform.StopAsync();
        if (state.FastSnapshotDirectory is { } snapshot && state.FastFiles is { } fastFiles && state.FastPreviousFiles is { } previousFiles)
        {
            var expected = Path.GetFullPath(Path.Combine(root, "updater", "application-snapshot-" + attemptId));
            if (!Path.GetFullPath(snapshot).Equals(expected, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(expected))
                throw new InvalidDataException("快速更新快照缺失或路径无效，请使用完整修复流程。");
            RestoreManagedFiles(previousFiles, fastFiles, expected);
        }
        UpdatePackage.WriteAtomic(ActivePath, state.Previous);
        UpdatePackage.WriteAtomic(StatePath, state with { Phase = "rolling-back", Detail = "正在验证恢复结果", Time = DateTimeOffset.Now });
        if (state.ServiceWasRunning)
        {
            await platform.StartAsync();
            if (!await platform.HealthyAsync(state.Previous.Version)) throw new InvalidOperationException("上一版本健康检查未通过，请使用完整安装包修复。");
        }
        UpdatePackage.WriteAtomic(StatePath, state with { Phase = "rolled-back", Detail = "已恢复上一可用版本", Time = DateTimeOffset.Now, AttemptId = attemptId });
        RecordHistory(ReadState()!);
        telemetry?.Queue("rolled-back", state.Previous.Version, state.TargetVersion, "RECOVERY_COMPLETED", attemptId, state.Source);
    }

    private void RecordHistory(UpdateState state)
    {
        try
        {
            var path = Path.Combine(root, "updater", "history.json");
            var entries = File.Exists(path)
                ? JsonSerializer.Deserialize<UpdateState[]>(UpdatePackage.ReadBounded(path, 256 * 1024), UpdatePackage.Json) ?? [] : [];
            UpdatePackage.WriteAtomic(path, entries.Append(state).TakeLast(50).ToArray());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { /* Latest state remains authoritative. */ }
    }
}
