namespace Novora.Update;

/// <summary>Installs a side-by-side Node.js runtime and switches only its active pointer.</summary>
public sealed class RuntimeUpdateEngine(string root)
{
    private sealed record RuntimeUpdateJournal(
        string Phase,
        RuntimeVersionState? Previous,
        RuntimeVersionState Target,
        bool ServiceWasRunning,
        string AttemptId,
        DateTimeOffset UpdatedAt);

    private string InstallRoot { get; } = Path.GetFullPath(root);
    private string JournalPath => Path.Combine(InstallRoot, "updater", "runtime-update.json");

    public async Task ApplyAsync(string sourceDirectory, string version, IUpdatePlatform platform, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var parsedVersion = UpdatePackage.ParseVersion(version);
        if (!string.Equals(parsedVersion.ToString(3), version, StringComparison.Ordinal))
            throw new InvalidDataException("Node.js 运行时版本必须是稳定版 major.minor.patch。");

        var source = Path.GetFullPath(sourceDirectory);
        if (!Directory.Exists(source) || !File.Exists(Path.Combine(source, "node.exe")))
            throw new DirectoryNotFoundException("已解包的 Node.js 运行时目录必须包含 node.exe。");

        await platform.PreflightAsync();
        cancellationToken.ThrowIfCancellationRequested();

        var previous = RuntimeVersionState.Read(InstallRoot);
        if (previous is null && !File.Exists(Path.Combine(InstallRoot, "runtime", "node.exe")))
            throw new FileNotFoundException("当前安装没有活动运行时指针或旧版 runtime\\node.exe，无法提供回滚目标。");
        if (previous?.Version == version)
            throw new InvalidOperationException("目标 Node.js 运行时已经处于活动状态。");

        var serviceWasRunning = platform.ServiceWasRunning;
        var target = new RuntimeVersionState(version, $"versions/{version}");
        var attemptId = Guid.NewGuid().ToString("N");
        var versionsRoot = Path.Combine(InstallRoot, "runtime", "versions");
        var staging = Path.Combine(versionsRoot, $".{version}.staging-{attemptId}");
        var destination = Path.Combine(versionsRoot, version);
        if (Directory.Exists(destination))
            throw new IOException($"目标 Node.js 版本目录已存在：{destination}");

        void Save(string phase) => UpdatePackage.WriteAtomic(JournalPath,
            new RuntimeUpdateJournal(phase, previous, target, serviceWasRunning, attemptId, DateTimeOffset.UtcNow));

        Directory.CreateDirectory(versionsRoot);
        Save("preparing");
        var serviceMayHaveChanged = false;
        try
        {
            CopyDirectory(source, staging);
            if (!File.Exists(Path.Combine(staging, "node.exe")))
                throw new InvalidDataException("复制后的 Node.js 运行时缺少 node.exe。");

            Save("stopping-service");
            if (serviceWasRunning)
            {
                serviceMayHaveChanged = true;
                await platform.StopAsync();
            }
            Directory.Move(staging, destination);
            Save("switching-pointer");
            target.Write(InstallRoot);

            if (serviceWasRunning)
            {
                Save("starting-service");
                await platform.StartAsync();
                Save("verifying-health");
                if (!await platform.HealthyAsync(ReadApplicationVersion()))
                    throw new InvalidOperationException("切换 Node.js 后 Novora 服务健康检查失败。");
            }

            Save("succeeded");
        }
        catch (Exception failure)
        {
            try
            {
                await RestorePreviousAsync(previous, serviceWasRunning, serviceMayHaveChanged, platform);
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
                if (Directory.Exists(destination)) Directory.Delete(destination, recursive: true);
                Save("rolled-back");
            }
            catch (Exception recoveryFailure)
            {
                Exception recoveryDetails = recoveryFailure;
                try { Save("recovery-required"); }
                catch (Exception journalFailure) { recoveryDetails = new AggregateException(recoveryFailure, journalFailure); }
                throw new InvalidOperationException("Node.js 运行时更新失败，自动恢复未完成；请保留 runtime-update.json 和运行时目录并执行维护恢复。",
                    new AggregateException(failure, recoveryDetails));
            }

            throw;
        }
    }

    /// <summary>Idempotently restores the prior runtime after an interrupted update.</summary>
    public async Task RecoverAsync(IUpdatePlatform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        if (!File.Exists(JournalPath)) throw new InvalidOperationException("没有待恢复的 Node.js 运行时更新记录。");
        var journal = System.Text.Json.JsonSerializer.Deserialize<RuntimeUpdateJournal>(File.ReadAllText(JournalPath), UpdatePackage.Json)
            ?? throw new InvalidDataException("Node.js 运行时更新记录为空。");
        ValidateJournal(journal);
        if (journal.Phase is "succeeded" or "rolled-back") return;
        if (journal.Phase == "preparing")
        {
            var unstartedStaging = StagingPath(journal.AttemptId, journal.Target.Version);
            if (Directory.Exists(unstartedStaging)) Directory.Delete(unstartedStaging, recursive: true);
            UpdatePackage.WriteAtomic(JournalPath, journal with { Phase = "rolled-back", UpdatedAt = DateTimeOffset.UtcNow });
            return;
        }
        if (journal.Phase is not ("stopping-service" or "switching-pointer" or "starting-service" or "verifying-health" or "rolling-back" or "recovery-required"))
            throw new InvalidDataException("Node.js 运行时更新记录状态无法识别。");

        UpdatePackage.WriteAtomic(JournalPath, journal with { Phase = "rolling-back", UpdatedAt = DateTimeOffset.UtcNow });
        try
        {
            await RestorePreviousAsync(journal.Previous, journal.ServiceWasRunning, journal.ServiceWasRunning, platform);
            var staging = StagingPath(journal.AttemptId, journal.Target.Version);
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            var destination = TargetPath(journal.Target);
            if (Directory.Exists(destination)) Directory.Delete(destination, recursive: true);
            UpdatePackage.WriteAtomic(JournalPath, journal with { Phase = "rolled-back", UpdatedAt = DateTimeOffset.UtcNow });
        }
        catch (Exception failure)
        {
            UpdatePackage.WriteAtomic(JournalPath, journal with { Phase = "recovery-required", UpdatedAt = DateTimeOffset.UtcNow });
            throw new InvalidOperationException("Node.js 运行时中断恢复失败；请保留运行时目录和 runtime-update.json。", failure);
        }
    }

    private async Task RestorePreviousAsync(RuntimeVersionState? previous, bool serviceWasRunning, bool serviceMayHaveChanged, IUpdatePlatform platform)
    {
        if (serviceWasRunning && serviceMayHaveChanged) await platform.StopAsync();
        var pointerPath = RuntimeVersionState.PathFor(InstallRoot);
        if (previous is null)
        {
            if (File.Exists(pointerPath)) File.Delete(pointerPath);
        }
        else
        {
            previous.Write(InstallRoot);
        }

        if (!serviceWasRunning || !serviceMayHaveChanged) return;
        await platform.StartAsync();
        if (!await platform.HealthyAsync(ReadApplicationVersion()))
            throw new InvalidOperationException("旧 Node.js 运行时恢复后 Novora 服务健康检查失败。");
    }

    private string ReadApplicationVersion() =>
        File.Exists(ComponentVersionState.PathFor(InstallRoot))
            ? ComponentVersionState.Read(InstallRoot).Api.Version
            : UpdateEngine.ReadActive(InstallRoot).Version;

    private string StagingPath(string attemptId, string version) =>
        Path.Combine(InstallRoot, "runtime", "versions", $".{version}.staging-{attemptId}");

    private string TargetPath(RuntimeVersionState target)
    {
        RuntimeVersionState.ValidateForUpdate(target);
        return Path.Combine(InstallRoot, "runtime", target.Directory.Replace('/', Path.DirectorySeparatorChar));
    }

    private static void ValidateJournal(RuntimeUpdateJournal journal)
    {
        if (!Guid.TryParseExact(journal.AttemptId, "N", out _)) throw new InvalidDataException("Node.js 更新记录 attemptId 无效。");
        RuntimeVersionState.ValidateForUpdate(journal.Target);
        if (journal.Previous is not null) RuntimeVersionState.ValidateForUpdate(journal.Previous);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: false);
        }
    }
}