using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Novora.Update;

public sealed record WindowsComponentPayloadFile(string Path, long Size, string Sha256);
public sealed record WindowsComponentPayloadManifest(int Format, string Component, string Version, string Platform,
    WindowsComponentPayloadFile[] Files, string[]? RemovedFiles = null);
public sealed record WindowsComponentFileSnapshot(string RelativePath, bool Existed, string? BackupPath);
public sealed record PendingUpdaterReplacement(string TransactionId, string InstallRoot, string TargetRoot,
    string StagedPayloadRoot, string SnapshotRoot, string JournalPath, int? ParentProcessId);
public sealed record WindowsComponentUpdateJournal(int SchemaVersion, string TransactionId, string Component,
    string Version, string Phase, string TargetRoot, string TransactionRoot, bool ServiceWasRunning,
    string? ServiceName, int? ParentProcessId, WindowsComponentFileSnapshot[] Snapshots,
    string? Detail, DateTimeOffset UpdatedAt, WindowsComponentPayloadFile[]? PayloadFiles = null, string[]? RemovedFiles = null,
    ActiveVersion? PreviousClientActive = null, string? ClientTargetDirectory = null);
public sealed record WindowsComponentUpdateResult(string Status, string Component, string Version,
    string? JournalPath, string? Detail = null, string? TransactionId = null);

/// <summary>Host-specific service control and process coordination required by component deployment.</summary>
public interface IWindowsComponentUpdatePlatform
{
    Task<bool> IsServiceRunningAsync(string serviceName, CancellationToken token);
    Task StopServiceAsync(string serviceName, CancellationToken token);
    Task StartServiceAsync(string serviceName, CancellationToken token);
    Task<bool> WaitForServiceHealthyAsync(string serviceName, TimeSpan timeout, CancellationToken token);
    Task WaitForParentClosedAsync(int processId, CancellationToken token);
}

/// <summary>
/// Implemented by a separate trusted helper that can replace Updater after this process exits.
/// The helper must validate the pending journal, restore SnapshotRoot on failure, and mark the journal terminal.
/// </summary>
public interface IUpdaterReplacementHandoff
{
    Task ScheduleAsync(PendingUpdaterReplacement replacement, CancellationToken token);
}

/// <summary>
/// Applies a signed, file-manifest payload to one managed Windows component root and keeps a durable
/// preimage for rollback. It never manages PostgreSQL, configuration, logs, or user data.
/// </summary>
public sealed class WindowsComponentUpdateEngine
{
    private const int MaximumManifestBytes = 1024 * 1024;
    private const int MaximumFiles = 100_000;
    private const long MaximumExpandedBytes = 2L * 1024 * 1024 * 1024;
    private const string ManifestEntry = "manifest.json";
    private const string SignatureEntry = "manifest.sig";
    private static readonly Regex ComponentVersion = new(@"^\d+\.\d+\.\d+$", RegexOptions.CultureInvariant);
    private static readonly Regex Sha256 = new(@"^[A-Fa-f0-9]{64}$", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string installRoot;
    private readonly IWindowsComponentUpdatePlatform platform;
    private readonly IUpdaterReplacementHandoff? updaterHandoff;
    private readonly string journalDirectory;
    private readonly IProgress<UpdateProgress>? progress;

    public WindowsComponentUpdateEngine(string installRoot, IWindowsComponentUpdatePlatform platform,
        IUpdaterReplacementHandoff? updaterHandoff = null, IProgress<UpdateProgress>? progress = null)
    {
        this.installRoot = Path.GetFullPath(installRoot);
        this.platform = platform ?? throw new ArgumentNullException(nameof(platform));
        this.updaterHandoff = updaterHandoff;
        this.progress = progress;
        journalDirectory = Path.Combine(this.installRoot, "updater", "windows-component-transactions");
    }

    public async Task<WindowsComponentUpdateResult> InstallAsync(string component, string targetRoot,
        string payloadZip, UpdateTrust trust, string? serviceName = null, int? parentProcessId = null,
        CancellationToken token = default, string? expectedVersion = null)
    {
        ValidateComponent(component);
        ArgumentNullException.ThrowIfNull(trust);
        if (component == "updater" && updaterHandoff is null)
            return new("Blocked", component, "", null,
                "Updater 自更新需要独立 helper 完成进程退出后的替换；当前未提供可信交接实现。");

        var target = ValidateTargetRoot(component, targetRoot, installRoot);
        var archivePath = Path.GetFullPath(payloadZip);
        if (!File.Exists(archivePath)) throw new FileNotFoundException("组件更新包不存在。", archivePath);
        if (component == "service-host" && string.IsNullOrWhiteSpace(serviceName))
            throw new ArgumentException("ServiceHost 更新必须指定 Windows 服务名。", nameof(serviceName));
        if (component != "service-host" && serviceName is not null)
            throw new ArgumentException("仅 ServiceHost 更新允许指定 Windows 服务名。", nameof(serviceName));
        if (component is ("control-center" or "launcher") && parentProcessId is null)
            throw new ArgumentException("控制中心或 Launcher 更新必须提供待退出的父进程 PID。", nameof(parentProcessId));
        if (component == "updater" && parentProcessId is null) parentProcessId = Environment.ProcessId;

        EnsureNoReparseAncestors(archivePath);
        using var maintenanceLock = AcquireMaintenanceLock();
        var manifest = await VerifyArchiveAsync(archivePath, component, trust, token);
        if (expectedVersion is not null && !string.Equals(manifest.Version, expectedVersion, StringComparison.Ordinal))
            throw new InvalidDataException("组件包内部版本与发布端签名清单不一致。");
        var managedPaths = manifest.Files.Select(file => file.Path).Concat(manifest.RemovedFiles ?? []).ToArray();
        foreach (var path in managedPaths)
            ValidateTargetFile(component, path, target, installRoot);
        var id = Guid.NewGuid().ToString("N");
        var transactionRoot = Path.Combine(journalDirectory, id);
        var stagedRoot = Path.Combine(transactionRoot, "payload");
        var snapshotRoot = Path.Combine(transactionRoot, "snapshot");
        EnsureNoReparsePoints(installRoot, transactionRoot);
        Directory.CreateDirectory(stagedRoot);
        Directory.CreateDirectory(snapshotRoot);
        EnsureNoReparsePoints(installRoot, stagedRoot);
        EnsureNoReparsePoints(installRoot, snapshotRoot);
        await ExtractVerifiedFilesAsync(archivePath, manifest, stagedRoot, token);

        if (component is "control-center" or "launcher" && PathEquals(target, installRoot) && ClientLayout.IsVersioned(installRoot))
            return await InstallVersionedClientAsync(component, manifest, id, transactionRoot, stagedRoot, parentProcessId!.Value, token);

        var serviceWasRunning = false;
        if (component == "service-host")
            serviceWasRunning = await platform.IsServiceRunningAsync(serviceName!, token);

        var journalPath = Path.Combine(transactionRoot, "transaction.json");
        var journal = new WindowsComponentUpdateJournal(2, id, component, manifest.Version, "prepared", target,
            transactionRoot, serviceWasRunning, serviceName, parentProcessId, [], null, DateTimeOffset.UtcNow, manifest.Files, manifest.RemovedFiles);
        WriteJournal(journalPath, journal);

        try
        {
            if (component is "control-center" or "launcher")
            {
                journal = SetPhase(journalPath, journal, "waiting-parent");
                await platform.WaitForParentClosedAsync(parentProcessId!.Value, token);
            }
            else if (component == "service-host" && serviceWasRunning)
            {
                journal = SetPhase(journalPath, journal, "stopping-service");
                await platform.StopServiceAsync(serviceName!, token);
            }

            var snapshots = await SnapshotFilesAsync(target, snapshotRoot, managedPaths, token);
            journal = journal with { Snapshots = snapshots, Phase = "snapshotted", UpdatedAt = DateTimeOffset.UtcNow };
            WriteJournal(journalPath, journal);

            if (component == "updater")
            {
                journal = SetPhase(journalPath, journal, "pending-helper-replacement");
                var request = new PendingUpdaterReplacement(id, installRoot, target, stagedRoot, snapshotRoot,
                    journalPath, parentProcessId);
                try
                {
                    await updaterHandoff!.ScheduleAsync(request, token);
                }
                catch (Exception error)
                {
                    journal = journal with { Phase = "blocked", Detail = SafeMessage(error), UpdatedAt = DateTimeOffset.UtcNow };
                    WriteJournal(journalPath, journal);
                    await RestoreSnapshotsAsync(target, journal.Snapshots, CancellationToken.None);
                    return new("Blocked", component, manifest.Version, journalPath,
                        "Updater helper 未能接收替换任务；旧文件已恢复。" + SafeMessage(error), id);
                }
                return new("PendingHelper", component, manifest.Version, journalPath,
                    "替换已写入 pending journal 并交给独立 helper；最终成功状态须由 helper 回写。", id);
            }

            journal = SetPhase(journalPath, journal, "deploying");
            await DeployFilesAsync(target, stagedRoot, manifest.Files, manifest.RemovedFiles, token, progress);
            if (component == "service-host" && serviceWasRunning)
            {
                journal = SetPhase(journalPath, journal, "starting-service");
                await platform.StartServiceAsync(serviceName!, token);
                if (!await platform.WaitForServiceHealthyAsync(serviceName!, TimeSpan.FromMinutes(2), token))
                    throw new InvalidOperationException("ServiceHost 更新后服务健康检查失败。");
            }
            journal = journal with { Phase = "succeeded", UpdatedAt = DateTimeOffset.UtcNow };
            WriteJournal(journalPath, journal);
            return new("Succeeded", component, manifest.Version, journalPath, TransactionId: id);
        }
        catch (Exception failure)
        {
            journal = journal with { Phase = "rolling-back", Detail = SafeMessage(failure), UpdatedAt = DateTimeOffset.UtcNow };
            WriteJournal(journalPath, journal);
            try
            {
                if (component == "service-host" && serviceWasRunning)
                {
                    try { await platform.StopServiceAsync(serviceName!, CancellationToken.None); } catch { }
                }
                await RestoreSnapshotsAsync(target, journal.Snapshots, CancellationToken.None);
                if (component == "service-host" && serviceWasRunning)
                {
                    await platform.StartServiceAsync(serviceName!, CancellationToken.None);
                    if (!await platform.WaitForServiceHealthyAsync(serviceName!, TimeSpan.FromMinutes(2), CancellationToken.None))
                        throw new InvalidOperationException("恢复旧 ServiceHost 后健康检查仍失败。");
                }
                journal = journal with { Phase = "rolled-back", UpdatedAt = DateTimeOffset.UtcNow };
                WriteJournal(journalPath, journal);
            }
            catch (Exception rollbackFailure)
            {
                journal = journal with { Phase = "recovery-required", Detail = SafeMessage(rollbackFailure), UpdatedAt = DateTimeOffset.UtcNow };
                WriteJournal(journalPath, journal);
                throw new InvalidOperationException("组件部署失败且自动恢复未完成；请按 journal 进入人工恢复。", failure);
            }
            throw;
        }
    }

    private async Task<WindowsComponentUpdateResult> InstallVersionedClientAsync(string component, WindowsComponentPayloadManifest manifest,
        string id, string transactionRoot, string stagedRoot, int parentId, CancellationToken token)
    {
        var previous = UpdateEngine.ReadActive(installRoot);
        var directory = $"versions/client-{manifest.Version}-{id}";
        var path = Path.Combine(transactionRoot, "transaction.json");
        var journal = new WindowsComponentUpdateJournal(2, id, component, manifest.Version, "prepared", installRoot,
            transactionRoot, false, null, parentId, [], null, DateTimeOffset.UtcNow, manifest.Files, manifest.RemovedFiles, previous, directory);
        WriteJournal(path, journal);
        try
        {
            journal = SetPhase(path, journal, "waiting-parent");
            await platform.WaitForParentClosedAsync(parentId, token);
            journal = SetPhase(path, journal, "deploying");
            ClientLayout.Prepare(installRoot, manifest.Version, id, stagedRoot, manifest.RemovedFiles ?? [], token);
            ClientLayout.Activate(installRoot, previous, directory);
            journal = SetPhase(path, journal, "succeeded");
            return new("Succeeded", component, manifest.Version, path, "新客户端目录已激活，原目录保留。", id);
        }
        catch
        {
            await RollbackJournalAsync(path, journal, CancellationToken.None);
            throw;
        }
    }

    /// <summary>Restores the recorded preimage for an interrupted component deployment.</summary>
    public async Task RecoverAsync(string journalPath, CancellationToken token = default)
    {
        using var maintenanceLock = AcquireMaintenanceLock();
        var path = Path.GetFullPath(journalPath);
        if (!IsWithin(path, journalDirectory)) throw new InvalidDataException("维护 journal 路径不在受信目录内。");
        EnsureNoReparsePoints(installRoot, path);
        var journal = JsonSerializer.Deserialize<WindowsComponentUpdateJournal>(await File.ReadAllBytesAsync(path, token), Json)
            ?? throw new InvalidDataException("维护 journal 无效。");
        ValidateJournal(journal, installRoot, path);
        if (IsTerminal(journal.Phase)) return;
        if (journal.Component == "updater") throw new InvalidOperationException("Updater pending replacement 必须由独立 helper 重放或补偿。");
        await RollbackJournalAsync(path, journal, token);
    }

    /// <summary>Discovers and rolls back all nonterminal component journals under the shared maintenance lock.</summary>
    public async Task RecoverPendingAsync(CancellationToken token = default)
    {
        using var maintenanceLock = AcquireMaintenanceLock();
        if (!Directory.Exists(journalDirectory)) return;
        EnsureNoReparsePoints(installRoot, journalDirectory);
        foreach (var transactionDirectory in Directory.EnumerateDirectories(journalDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            token.ThrowIfCancellationRequested();
            EnsureNoReparsePoints(journalDirectory, transactionDirectory);
            var path = Path.Combine(transactionDirectory, "transaction.json");
            if (!File.Exists(path)) continue;
            EnsureNoReparsePoints(journalDirectory, path);
            var journal = JsonSerializer.Deserialize<WindowsComponentUpdateJournal>(await File.ReadAllBytesAsync(path, token), Json)
                ?? throw new InvalidDataException("维护 journal 无效。");
            ValidateJournal(journal, installRoot, path);
            if (!IsTerminal(journal.Phase)) await RollbackJournalAsync(path, journal, token);
        }
    }

    /// <summary>Compensates a previously committed component deployment using its durable preimage.</summary>
    public async Task RollbackCommittedAsync(string journalPath, CancellationToken token = default)
    {
        using var maintenanceLock = AcquireMaintenanceLock();
        var path = Path.GetFullPath(journalPath);
        if (!IsWithin(path, journalDirectory)) throw new InvalidDataException("维护 journal 路径不在受信目录内。");
        EnsureNoReparsePoints(installRoot, path);
        var journal = JsonSerializer.Deserialize<WindowsComponentUpdateJournal>(await File.ReadAllBytesAsync(path, token), Json)
            ?? throw new InvalidDataException("维护 journal 无效。");
        ValidateJournal(journal, installRoot, path);
        if (journal.Phase != "succeeded") throw new InvalidOperationException("只能补偿已成功提交的组件事务。");
        ValidateTargetRoot(journal.Component, journal.TargetRoot, installRoot);
        await RollbackJournalAsync(path, journal, token);
    }

    /// <summary>Replays a pending Updater transaction after the updater process exits.</summary>
    public static async Task ReplayPendingUpdaterReplacementAsync(string journalPath, string expectedInstallRoot, CancellationToken token = default)
    {
        var root = Path.GetFullPath(expectedInstallRoot);
        var path = Path.GetFullPath(journalPath);
        var directory = Path.Combine(root, "updater", "windows-component-transactions");
        if (!IsWithin(path, directory)) throw new InvalidDataException("pending journal 不在安装目录的事务目录中。");
        EnsureNoReparsePoints(root, path);
        using var maintenanceLock = new FileStream(Path.Combine(directory, "maintenance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var journal = JsonSerializer.Deserialize<WindowsComponentUpdateJournal>(await File.ReadAllBytesAsync(path, token), Json)
            ?? throw new InvalidDataException("pending journal 无效。");
        ValidateJournal(journal, root, path);
        if (journal.Component != "updater" || journal.Phase is not ("pending-helper-replacement" or "helper-deploying" or "helper-rolling-back"))
            throw new InvalidDataException("helper 只允许运行待处理的 Updater 替换事务。");
        try
        {
            journal = journal with { Phase = "helper-deploying", UpdatedAt = DateTimeOffset.UtcNow };
            WriteJournal(path, journal);
            await VerifyStagedFilesAsync(journal.TransactionRoot, journal.PayloadFiles!, token);
            await DeployFilesAsync(journal.TargetRoot, Path.Combine(journal.TransactionRoot, "payload"), journal.PayloadFiles!, journal.RemovedFiles, token);
            await VerifyUpdaterStartsAsync(journal.TargetRoot, token);
            journal = journal with { Phase = "succeeded", Detail = null, UpdatedAt = DateTimeOffset.UtcNow };
            WriteJournal(path, journal);
        }
        catch (Exception failure)
        {
            journal = journal with { Phase = "helper-rolling-back", Detail = SafeMessage(failure), UpdatedAt = DateTimeOffset.UtcNow };
            WriteJournal(path, journal);
            try
            {
                await RestoreSnapshotsAsync(journal.TargetRoot, journal.Snapshots, CancellationToken.None);
                journal = journal with { Phase = "rolled-back", UpdatedAt = DateTimeOffset.UtcNow };
                WriteJournal(path, journal);
            }
            catch (Exception rollbackFailure)
            {
                journal = journal with { Phase = "recovery-required", Detail = SafeMessage(rollbackFailure), UpdatedAt = DateTimeOffset.UtcNow };
                WriteJournal(path, journal);
                throw new AggregateException("Updater 替换失败且快照恢复也失败。", failure, rollbackFailure);
            }
            throw;
        }
    }

    /// <summary>Confirms a helper-owned component journal reached a recoverable terminal state.</summary>
    public static async Task RecoverUpdaterHelperJournalAsync(string journalPath, string expectedInstallRoot, CancellationToken token = default)
    {
        var root = Path.GetFullPath(expectedInstallRoot);
        var path = Path.GetFullPath(journalPath);
        var directory = Path.Combine(root, "updater", "windows-component-transactions");
        if (!IsWithin(path, directory)) throw new InvalidDataException("Updater helper journal 不在安装目录的事务目录中。");
        EnsureNoReparsePoints(root, path);
        using var maintenanceLock = new FileStream(Path.Combine(directory, "maintenance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var journal = JsonSerializer.Deserialize<WindowsComponentUpdateJournal>(await File.ReadAllBytesAsync(path, token), Json)
            ?? throw new InvalidDataException("Updater helper journal 无效。");
        ValidateJournal(journal, root, path);
        if (journal.Component != "updater") throw new InvalidDataException("Updater helper journal 的组件类型无效。");
        if (journal.Phase is "succeeded" or "rolled-back" or "blocked") return;
        if (journal.Phase is not ("pending-helper-replacement" or "helper-deploying" or "helper-rolling-back" or "recovery-required"))
            throw new InvalidOperationException("Updater helper journal 状态无法自动恢复。");
        try
        {
            await RestoreSnapshotsAsync(journal.TargetRoot, journal.Snapshots, token);
            journal = journal with { Phase = "rolled-back", UpdatedAt = DateTimeOffset.UtcNow };
            WriteJournal(path, journal);
        }
        catch (Exception error)
        {
            journal = journal with { Phase = "recovery-required", Detail = SafeMessage(error), UpdatedAt = DateTimeOffset.UtcNow };
            WriteJournal(path, journal);
            throw new InvalidOperationException("Updater helper 无法恢复旧文件；请保留事务快照并手动修复。", error);
        }
    }

    private static async Task VerifyUpdaterStartsAsync(string targetRoot, CancellationToken token)
    {
        var executable = Path.Combine(targetRoot, "NovoraUpdater.exe");
        if (!File.Exists(executable)) throw new InvalidDataException("Updater 包缺少 NovoraUpdater.exe。");
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(executable, "--self-health")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = targetRoot
            }
        };
        if (!process.Start()) throw new InvalidOperationException("新 Updater 无法启动自检进程。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode != 0) throw new InvalidOperationException("新 Updater 启动自检返回非零退出码。");
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            if (token.IsCancellationRequested) throw;
            throw new TimeoutException("新 Updater 启动自检超过 15 秒。");
        }
    }

    private async Task RollbackJournalAsync(string path, WindowsComponentUpdateJournal journal, CancellationToken token)
    {
        journal = journal with { Phase = "rolling-back", UpdatedAt = DateTimeOffset.UtcNow };
        WriteJournal(path, journal);
        try
        {
            if (journal.Component == "service-host" && journal.ServiceWasRunning)
            {
                try { await platform.StopServiceAsync(journal.ServiceName!, token); } catch { }
            }
            if ((journal.Component is "control-center" or "launcher") && journal.ParentProcessId is > 0)
            {
                try { await platform.WaitForParentClosedAsync(journal.ParentProcessId.Value, token); } catch (ArgumentOutOfRangeException) { }
            }
            if (journal.ClientTargetDirectory is { } clientDirectory && journal.PreviousClientActive is { } previous)
                ClientLayout.Restore(installRoot, previous, clientDirectory);
            else
                await RestoreSnapshotsAsync(journal.TargetRoot, journal.Snapshots, token);
            if (journal.Component == "service-host" && journal.ServiceWasRunning)
            {
                await platform.StartServiceAsync(journal.ServiceName!, token);
                if (!await platform.WaitForServiceHealthyAsync(journal.ServiceName!, TimeSpan.FromMinutes(2), token))
                    throw new InvalidOperationException("恢复旧 ServiceHost 后健康检查仍失败。");
            }
            journal = journal with { Phase = "rolled-back", UpdatedAt = DateTimeOffset.UtcNow };
            WriteJournal(path, journal);
        }
        catch (Exception error)
        {
            journal = journal with { Phase = "recovery-required", Detail = SafeMessage(error), UpdatedAt = DateTimeOffset.UtcNow };
            WriteJournal(path, journal);
            throw;
        }
    }

    private static bool IsTerminal(string phase) => phase is "succeeded" or "rolled-back" or "blocked";

    private FileStream AcquireMaintenanceLock()
    {
        EnsureNoReparsePoints(installRoot, journalDirectory);
        Directory.CreateDirectory(journalDirectory);
        var lockPath = SafeCombine(journalDirectory, "maintenance.lock");
        try { return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) { throw new InvalidOperationException("已有 Windows 组件维护任务持有维护锁。", error); }
    }

    private static async Task<WindowsComponentPayloadManifest> VerifyArchiveAsync(string path, string component,
        UpdateTrust trust, CancellationToken token)
    {
        UpdatePackage.ValidateTrust(trust);
        using var archive = ZipFile.OpenRead(path);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (name.EndsWith('/') || name.Contains("//", StringComparison.Ordinal) || !entries.TryAdd(name, entry))
                throw new InvalidDataException("组件包包含重复或非法归档路径。");
            if (name is not (ManifestEntry or SignatureEntry) && !name.StartsWith("files/", StringComparison.Ordinal))
                throw new InvalidDataException("组件包包含清单以外的文件。");
            if ((entry.ExternalAttributes >> 16 & 0xF000) == 0xA000)
                throw new InvalidDataException("组件包不允许符号链接。");
        }
        if (!entries.TryGetValue(ManifestEntry, out var manifestEntry) || !entries.TryGetValue(SignatureEntry, out var signatureEntry))
            throw new InvalidDataException("组件包缺少签名清单。");
        if (manifestEntry.Length is <= 0 or > MaximumManifestBytes || signatureEntry.Length is <= 0 or > 4096)
            throw new InvalidDataException("组件包清单或签名大小无效。");
        var manifestBytes = await ReadEntryAsync(manifestEntry, MaximumManifestBytes, token);
        var signature = await ReadEntryAsync(signatureEntry, 4096, token);
        using (var rsa = RSA.Create())
        {
            rsa.ImportFromPem(trust.PublicKeyPem);
            if (rsa.KeySize < 2048 || !rsa.VerifyData(manifestBytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                throw new InvalidDataException("组件 payload 清单签名验证失败。");
        }
        var manifest = JsonSerializer.Deserialize<WindowsComponentPayloadManifest>(manifestBytes, Json)
            ?? throw new InvalidDataException("组件 payload 清单为空。");
        if (manifest.Format != 1 || manifest.Component != component || manifest.Platform != "win-x64" ||
            manifest.Version is null || !ComponentVersion.IsMatch(manifest.Version) || manifest.Files is null ||
            manifest.Files.Length == 0 || manifest.Files.Length > MaximumFiles || manifest.RemovedFiles?.Length > MaximumFiles)
            throw new InvalidDataException("组件 payload 清单字段无效。");

        var declared = new Dictionary<string, WindowsComponentPayloadFile>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var file in manifest.Files)
        {
            ValidateRelativePath(file.Path);
            if (file.Size < 0 || !Sha256.IsMatch(file.Sha256) || !declared.TryAdd(file.Path, file))
                throw new InvalidDataException("组件 payload 文件清单重复或字段无效。");
            total = checked(total + file.Size);
            if (total > MaximumExpandedBytes) throw new InvalidDataException("组件 payload 展开大小超过限制。");
        }
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var removedPath in manifest.RemovedFiles ?? [])
        {
            ValidateRelativePath(removedPath);
            if (!removed.Add(removedPath) || declared.ContainsKey(removedPath)) throw new InvalidDataException("组件 payload 删除清单重复或与待部署文件冲突。");
        }
        var archiveFiles = entries.Keys.Where(name => name.StartsWith("files/", StringComparison.Ordinal)).ToArray();
        if (archiveFiles.Length != declared.Count || archiveFiles.Any(name => !declared.ContainsKey(name[6..])))
            throw new InvalidDataException("组件包内容与签名文件清单不一致。");
        foreach (var file in declared.Values)
        {
            var entry = entries["files/" + file.Path];
            if (entry.Length != file.Size) throw new InvalidDataException("组件 payload 文件大小与签名清单不一致。");
            await VerifyEntryHashAsync(entry, file, token);
        }
        return manifest;
    }

    private static async Task ExtractVerifiedFilesAsync(string archivePath, WindowsComponentPayloadManifest manifest,
        string stagedRoot, CancellationToken token)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var file in manifest.Files)
        {
            token.ThrowIfCancellationRequested();
            var entry = archive.GetEntry("files/" + file.Path) ?? throw new InvalidDataException("组件包缺少已签名文件。");
            var destination = SafeCombine(stagedRoot, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            EnsureNoReparsePoints(stagedRoot, destination);
            await using var source = entry.Open();
            await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            await source.CopyToAsync(target, token);
        }
    }

    private static async Task<WindowsComponentFileSnapshot[]> SnapshotFilesAsync(string targetRoot, string snapshotRoot,
        string[] paths, CancellationToken token)
    {
        Directory.CreateDirectory(targetRoot);
        var snapshots = new List<WindowsComponentFileSnapshot>(paths.Length);
        foreach (var relativePath in paths)
        {
            token.ThrowIfCancellationRequested();
            var target = SafeCombine(targetRoot, relativePath);
            if (File.Exists(target))
            {
                var backup = SafeCombine(snapshotRoot, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                EnsureNoReparsePoints(snapshotRoot, backup);
                File.Copy(target, backup, overwrite: false);
                snapshots.Add(new(relativePath, true, backup));
            }
            else snapshots.Add(new(relativePath, false, null));
        }
        return snapshots.ToArray();
    }

    private static async Task DeployFilesAsync(string targetRoot, string stagedRoot,
        WindowsComponentPayloadFile[] files, string[]? removedFiles, CancellationToken token, IProgress<UpdateProgress>? progress = null)
    {
        var completed = 0;
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var target = SafeCombine(targetRoot, file.Path);
            var source = SafeCombine(stagedRoot, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            EnsureNoReparsePoints(targetRoot, target);
            EnsureNoReparsePoints(stagedRoot, source);
            var temporary = target + ".novora-" + Guid.NewGuid().ToString("N") + ".tmp";
            File.Copy(source, temporary, overwrite: false);
            try
            {
                if (File.Exists(target)) File.Replace(temporary, target, null);
                else File.Move(temporary, target);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            progress?.Report(new("部署组件：" + file.Path, ++completed, files.Length, PhaseId: "deploying", Unit: "files"));
        }
        foreach (var relativePath in removedFiles ?? [])
        {
            token.ThrowIfCancellationRequested();
            var target = SafeCombine(targetRoot, relativePath);
            if (File.Exists(target)) File.Delete(target);
        }
    }
    private static async Task RestoreSnapshotsAsync(string targetRoot, WindowsComponentFileSnapshot[] snapshots,
        CancellationToken token)
    {
        foreach (var snapshot in snapshots.Reverse())
        {
            token.ThrowIfCancellationRequested();
            var target = SafeCombine(targetRoot, snapshot.RelativePath);
            if (!snapshot.Existed)
            {
                EnsureNoReparsePoints(targetRoot, target);
                if (File.Exists(target)) File.Delete(target);
                continue;
            }
            if (snapshot.BackupPath is null || !File.Exists(snapshot.BackupPath))
                throw new InvalidDataException("组件文件快照缺失，无法自动恢复。");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            EnsureNoReparsePoints(targetRoot, target);
            EnsureNoReparsePoints(Path.GetDirectoryName(snapshot.BackupPath)!, snapshot.BackupPath);
            var temporary = target + ".restore-" + Guid.NewGuid().ToString("N") + ".tmp";
            File.Copy(snapshot.BackupPath, temporary, overwrite: false);
            try
            {
                if (File.Exists(target)) File.Replace(temporary, target, null);
                else File.Move(temporary, target);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    private static async Task VerifyEntryHashAsync(ZipArchiveEntry entry, WindowsComponentPayloadFile file, CancellationToken token)
    {
        await using var stream = entry.Open();
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, token);
        if (!Convert.ToHexString(hash).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"组件 payload 文件校验失败：{file.Path}");
    }

    private static async Task<byte[]> ReadEntryAsync(ZipArchiveEntry entry, int limit, CancellationToken token)
    {
        await using var input = entry.Open();
        using var output = new MemoryStream((int)entry.Length);
        var buffer = new byte[81920];
        while (true)
        {
            var read = await input.ReadAsync(buffer, token);
            if (read == 0) break;
            if (output.Length + read > limit) throw new InvalidDataException("组件包清单超出大小限制。");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static void ValidateJournal(WindowsComponentUpdateJournal journal, string installRoot, string journalPath)
    {
        ValidateComponent(journal.Component);
        if (journal.SchemaVersion != 2 || !Guid.TryParseExact(journal.TransactionId, "N", out _) ||
            journal.Snapshots is null || journal.TargetRoot is null || journal.TransactionRoot is null || journal.PayloadFiles is null)
            throw new InvalidDataException("维护 journal 字段无效或版本不受支持。");
        var expectedTransaction = Path.Combine(installRoot, "updater", "windows-component-transactions", journal.TransactionId);
        var expectedJournal = Path.Combine(expectedTransaction, "transaction.json");
        if (!PathEquals(Path.GetFullPath(journal.TransactionRoot), expectedTransaction) || !PathEquals(Path.GetFullPath(journalPath), expectedJournal))
            throw new InvalidDataException("维护 journal 的事务路径与其 ID 不一致。");
        EnsureNoReparsePoints(installRoot, expectedTransaction);
        // Historical terminal journals can be read, but cannot authorize writes to an immutable version.
        var target = ValidateTargetRoot(journal.Component, journal.TargetRoot, installRoot, historical: IsTerminal(journal.Phase));
        var clientPointer = journal.PreviousClientActive is not null || journal.ClientTargetDirectory is not null;
        if (clientPointer)
        {
            if (journal.Component is not ("control-center" or "launcher") || journal.PreviousClientActive is null ||
                journal.ClientTargetDirectory != $"versions/client-{journal.Version}-{journal.TransactionId}" ||
                !PathEquals(target, installRoot) || journal.Snapshots.Length != 0)
                throw new InvalidDataException("客户端指针恢复记录与事务不匹配。");
            UpdateEngine.ValidateActiveVersion(journal.PreviousClientActive);
            ClientLayout.ValidateDirectory(journal.ClientTargetDirectory);
        }
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in journal.PayloadFiles)
        {
            ValidateTargetFile(journal.Component, file.Path, target, installRoot);
            if (file.Size < 0 || !Sha256.IsMatch(file.Sha256) || !declared.Add(file.Path)) throw new InvalidDataException("维护 journal 的 payload 文件清单无效。");
            _ = SafeCombine(Path.Combine(expectedTransaction, "payload"), file.Path);
        }
        foreach (var relativePath in journal.RemovedFiles ?? [])
        {
            ValidateTargetFile(journal.Component, relativePath, target, installRoot);
            if (!declared.Add(relativePath)) throw new InvalidDataException("维护 journal 删除清单无效。");
        }
        if (!clientPointer && journal.Phase is not ("prepared" or "waiting-parent" or "stopping-service") && journal.Snapshots.Length != declared.Count)
            throw new InvalidDataException("维护 journal 文件快照与受管文件清单不完整。");
        foreach (var snapshot in journal.Snapshots)
        {
            ValidateRelativePath(snapshot.RelativePath);
            if (!declared.Remove(snapshot.RelativePath)) throw new InvalidDataException("维护 journal 快照重复或不属于已签名 payload。");
            if (snapshot.Existed)
            {
                var expectedBackup = SafeCombine(Path.Combine(expectedTransaction, "snapshot"), snapshot.RelativePath);
                if (snapshot.BackupPath is null || !PathEquals(Path.GetFullPath(snapshot.BackupPath), expectedBackup)) throw new InvalidDataException("维护 journal 快照引用越出事务快照目录。");
                EnsureNoReparsePoints(expectedTransaction, snapshot.BackupPath);
            }
            else if (snapshot.BackupPath is not null) throw new InvalidDataException("不存在的原文件不应引用快照。");
        }
    }

    private static async Task VerifyStagedFilesAsync(string transactionRoot, WindowsComponentPayloadFile[] files, CancellationToken token)
    {
        var payloadRoot = Path.Combine(transactionRoot, "payload");
        EnsureNoReparsePoints(transactionRoot, payloadRoot);
        foreach (var file in files)
        {
            var path = SafeCombine(payloadRoot, file.Path);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != file.Size) throw new InvalidDataException("Updater 暂存文件缺失或大小不符。");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var hash = await SHA256.HashDataAsync(stream, token);
            if (!Convert.ToHexString(hash).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Updater 暂存文件校验失败。");
        }
    }

    private static string ValidateTargetRoot(string component, string path, string installRoot, bool historical = false)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (PathEquals(full, installRoot))
        {
            if (component == "updater")
                throw new InvalidDataException("Updater 不能以 Novora 安装根目录为替换目标。");
        }
        else
        {
            if (!IsWithin(full, installRoot))
                throw new InvalidDataException("组件目标目录必须位于 Novora 安装目录内。");
            var relative = Path.GetRelativePath(installRoot, full).Replace(Path.DirectorySeparatorChar, '/');
            ValidateRelativePath(relative);
            if (!historical && relative.Split('/')[0].Equals("versions", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("版本目录不可原地修改。请使用完整安装包升级或修复此组件。");
        }
        EnsureNoReparsePoints(installRoot, full);
        return full;
    }

    private static void ValidateTargetFile(string component, string relativePath, string target, string installRoot)
    {
        _ = SafeCombine(target, relativePath);
        if (!PathEquals(target, installRoot)) return;

        // A signed list grants access only to this component's files, not the shared flat install.
        var path = relativePath.ToLowerInvariant();
        var allowed = component switch
        {
            "service-host" => path == "novoraservicehost.exe",
            "control-center" or "launcher" => UpdatePackage.IsDesktopPayloadFile(relativePath, component == "launcher"),
            _ => false
        };
        if (!allowed) throw new InvalidDataException($"组件 {component} 不管理平铺安装文件：{relativePath}");
    }

    private static bool IsWithin(string path, string root)
    {
        var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string SafeCombine(string root, string relativePath)
    {
        ValidateRelativePath(relativePath);
        var full = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!IsWithin(full, root)) throw new InvalidDataException("组件文件路径越出目标目录。");
        EnsureNoReparsePoints(root, full);
        return full;
    }

    private static void EnsureNoReparsePoints(string root, string path)
    {
        var fullRoot = Path.GetFullPath(root);
        var fullPath = Path.GetFullPath(path);
        if (!PathEquals(fullPath, fullRoot) && !IsWithin(fullPath, fullRoot)) throw new InvalidDataException("维护路径越出允许目录。");
        EnsureNoReparseAncestors(fullRoot);
        var current = fullRoot;
        var remainder = PathEquals(fullPath, fullRoot) ? string.Empty : fullPath[(fullRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).Length..];
        foreach (var part in remainder.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (File.Exists(current) || Directory.Exists(current)) RejectReparse(current);
        }
    }

    private static void EnsureNoReparseAncestors(string path)
    {
        var full = Path.GetFullPath(path);
        var current = Path.GetPathRoot(full) ?? throw new InvalidDataException("维护路径缺少卷根目录。");
        foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (File.Exists(current) || Directory.Exists(current)) RejectReparse(current);
        }
    }

    private static void RejectReparse(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("维护路径经过 reparse point，已拒绝部署。");
    }

    private static bool PathEquals(string left, string right) =>
        string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    private static void ValidateRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('/') || path.Contains(':') || path.Contains('\\') ||
            path.Split('/').Any(part => part.Length == 0 || part.TrimEnd(' ', '.') != part) || path.Any(char.IsControl))
            throw new InvalidDataException("组件 payload 含有非法相对路径。");
    }

    private static void ValidateComponent(string component)
    {
        if (component is not ("control-center" or "launcher" or "service-host" or "updater"))
            throw new InvalidDataException("Windows 管理组件名称无效。");
    }

    private WindowsComponentUpdateJournal SetPhase(string path, WindowsComponentUpdateJournal journal, string phase)
    {
        journal = journal with { Phase = phase, UpdatedAt = DateTimeOffset.UtcNow };
        var label = phase switch
        {
            "stopping-service" => "等待组件服务停止", "waiting-for-exit" => "等待旧版界面退出",
            "snapshotting" => "创建组件回退快照", "pending-helper-replacement" => "等待独立助手替换 Updater",
            "deploying" => "部署组件文件", "starting-service" => "启动并检查组件服务", _ => "组件事务：" + phase
        };
        progress?.Report(new(label, PhaseId: phase));
        WriteJournal(path, journal);
        return journal;
    }

    private static void WriteJournal(string path, WindowsComponentUpdateJournal journal)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, journal, Json);
            stream.Flush(flushToDisk: true);
        }
        if (File.Exists(path)) File.Replace(temporary, path, null);
        else File.Move(temporary, path);
    }

    private static string SafeMessage(Exception error) => string.IsNullOrWhiteSpace(error.Message) ? error.GetType().Name : error.Message;
}
