using System.Text.Json;

namespace Novora.Update;

public sealed record ComponentUpdatePackage(string ManifestPath, string SignaturePath, string PayloadPath);

public interface IComponentUpdatePlatform : IUpdatePlatform
{
    Task PreflightComponentsAsync(long requiredBytes, bool recovery);
    Task<string> BackupComponentDatabaseAsync();
}

internal sealed record ComponentUpdateTransaction(
    string Phase,
    ComponentVersionState Previous,
    ComponentVersionState Target,
    bool ServiceWasRunning,
    string? WebStagingDirectory,
    string? ApiStagingDirectory,
    string? CombinedStagingDirectory,
    string? WebVersionDirectory,
    string? ApiVersionDirectory,
    bool DatabaseMigrationDeclared,
    bool DatabaseMigrationStarted,
    string? DatabaseBackupPath,
    string? RecoveryDetail,
    DateTimeOffset UpdatedAt);

/// <summary>Deploys signed Web/API component versions and journals recoverable pointer changes.</summary>
public sealed class ComponentUpdateEngine(
    string root,
    IComponentUpdatePlatform platform,
    IProgress<UpdateProgress>? progress = null)
{
    private const long MinimumFreeBytes = 5L * 1024 * 1024 * 1024;
    private const long DeploymentReserveBytes = 512L * 1024 * 1024;
    private readonly string installRoot = Path.GetFullPath(root);
    private string JournalPath => Path.Combine(installRoot, "updater", "component-update-transaction.json");

    public async Task InstallAsync(
        ComponentUpdatePlan plan,
        ComponentUpdatePackage? webPackage,
        ComponentUpdatePackage? apiPackage,
        UpdateTrust trust,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(trust);
        if ((plan.Web is null) != (webPackage is null) || (plan.Api is null) != (apiPackage is null))
            throw new InvalidDataException("组件更新计划与安装包不匹配。");
        EnsureNoPendingTransaction();
        UpdatePackage.ValidateTrust(trust);
        var previous = ComponentVersionState.Read(installRoot);
        ValidateInstalledState(previous);
        EnsurePlanCurrent(plan, previous);
        var web = webPackage is null ? null : await VerifyPackageAsync(webPackage, UpdatePackage.WebPayload, previous.Web.Version, trust, token);
        var api = apiPackage is null ? null : await VerifyPackageAsync(apiPackage, UpdatePackage.ApiPayload, previous.Api.Version, trust, token);
        var verifiedPlan = ComponentUpdatePlan.Create(web, api, previous.Web.Version, previous.Api.Version);
        EnsureSamePlan(plan, verifiedPlan);

        var attempt = Guid.NewGuid().ToString("N");
        var webStage = web is null ? null : VersionStage(UpdatePackage.WebPayload, verifiedPlan.TargetWebVersion, attempt);
        var apiStage = api is null ? null : VersionStage(UpdatePackage.ApiPayload, verifiedPlan.TargetApiVersion, attempt);
        var webFinal = web is null ? null : VersionDirectory(UpdatePackage.WebPayload, verifiedPlan.TargetWebVersion);
        var apiFinal = api is null ? null : VersionDirectory(UpdatePackage.ApiPayload, verifiedPlan.TargetApiVersion);
        var target = new ComponentVersionState(
            webFinal is null ? previous.Web : new(verifiedPlan.TargetWebVersion, Relative(webFinal)),
            apiFinal is null ? previous.Api : new(verifiedPlan.TargetApiVersion, Relative(apiFinal)));

        await DeployAsync(previous, target, api,
            webStage, apiStage, null, webFinal, apiFinal,
            RequiredFreeBytes(web?.Size ?? 0, api?.Size ?? 0),
            async token =>
            {
                if (webPackage is not null)
                    UpdatePackage.ExtractPayload(webPackage.PayloadPath, webStage!, progress, token, UpdatePackage.WebPayload);
                if (apiPackage is not null)
                    UpdatePackage.ExtractPayload(apiPackage.PayloadPath, apiStage!, progress, token, UpdatePackage.ApiPayload);
                await Task.CompletedTask;
            }, token);
    }

    public async Task InstallWebApiAsync(ComponentUpdatePackage package, UpdateTrust trust, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(trust);
        EnsureNoPendingTransaction();
        UpdatePackage.ValidateTrust(trust);
        var previous = ComponentVersionState.Read(installRoot);
        ValidateInstalledState(previous);
        var currentFloor = MaxVersion(previous.Web.Version, previous.Api.Version);
        var manifest = await VerifyPackageAsync(package, UpdatePackage.WebApiPayload, currentFloor, trust, token);
        if (manifest.Requires is { Length: > 0 })
            throw new InvalidDataException("web-api 组合包不得声明外部组件兼容范围。");

        var attempt = Guid.NewGuid().ToString("N");
        var version = manifest.Version;
        var webFinal = VersionDirectory(UpdatePackage.WebPayload, version);
        var apiFinal = VersionDirectory(UpdatePackage.ApiPayload, version);
        var webStage = VersionStage(UpdatePackage.WebPayload, version, attempt);
        var apiStage = VersionStage(UpdatePackage.ApiPayload, version, attempt);
        var combinedStage = Path.Combine(installRoot, "updater", "component-payload-staging-" + attempt);
        var target = new ComponentVersionState(new(version, Relative(webFinal)), new(version, Relative(apiFinal)));

        await DeployAsync(previous, target, manifest,
            webStage, apiStage, combinedStage, webFinal, apiFinal,
            RequiredFreeBytes(manifest.Size, 0),
            async token =>
            {
                UpdatePackage.ExtractPayload(package.PayloadPath, combinedStage, progress, token, UpdatePackage.WebApiPayload);
                SplitCombinedPayload(combinedStage, webStage, apiStage);
                await Task.CompletedTask;
            }, token);
    }

    public async Task RecoverAsync(CancellationToken token = default)
    {
        if (!File.Exists(JournalPath)) return;
        var transaction = JsonSerializer.Deserialize<ComponentUpdateTransaction>(File.ReadAllText(JournalPath), UpdatePackage.Json)
            ?? throw new InvalidDataException("组件事务记录无效。");
        if (transaction.Phase == "succeeded")
        {
            File.Delete(JournalPath);
            return;
        }

        ValidateInstalledStateShape(transaction.Previous);
        ValidateInstalledStateShape(transaction.Target);
        ValidateBackupPath(transaction);
        ValidateTransactionPaths(transaction);
        var migrationMayHaveChangedDatabase = MigrationMayHaveChangedDatabase(transaction);
        try
        {
            await platform.PreflightComponentsAsync(0, recovery: true);
            await RestorePointersAndServiceAsync(transaction);
            DeleteTransactionDirectories(transaction);
        }
        catch (Exception error)
        {
            var detail = migrationMayHaveChangedDatabase
                ? "组件指针恢复或服务验证未完成；数据库迁移可能已改变数据库，需人工检查备份： " + transaction.DatabaseBackupPath + "。错误：" + error.Message
                : error.Message;
            transaction = transaction with
            {
                Phase = migrationMayHaveChangedDatabase ? "manual-recovery-required" : "recovery-required",
                RecoveryDetail = detail,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            WriteJournal(transaction);
            throw new InvalidOperationException(detail, error);
        }

        if (migrationMayHaveChangedDatabase)
        {
            transaction = MarkManualDatabaseRecovery(transaction);
            WriteJournal(transaction);
            throw new InvalidOperationException(transaction.RecoveryDetail);
        }

        File.Delete(JournalPath);
    }
    private async Task DeployAsync(
        ComponentVersionState previous,
        ComponentVersionState target,
        ReleaseManifest? migrationManifest,
        string? webStage,
        string? apiStage,
        string? combinedStage,
        string? webFinal,
        string? apiFinal,
        long requiredBytes,
        Func<CancellationToken, Task> extract,
        CancellationToken token)
    {
        if ((webFinal is not null && Directory.Exists(webFinal)) || (apiFinal is not null && Directory.Exists(apiFinal)))
            throw new IOException("目标组件版本目录已经存在，拒绝覆盖已部署版本。");
        if (combinedStage is not null && Directory.Exists(combinedStage))
            throw new IOException("组件暂存目录已经存在，拒绝覆盖。");

        var migrationDeclared = migrationManifest?.Migrations is { Length: > 0 };
        await platform.PreflightComponentsAsync(requiredBytes, recovery: false);
        var transaction = new ComponentUpdateTransaction("prepared", previous, target, platform.ServiceWasRunning,
            webStage is null ? null : Relative(webStage), apiStage is null ? null : Relative(apiStage),
            combinedStage is null ? null : Relative(combinedStage),
            webFinal is null ? null : Relative(webFinal), apiFinal is null ? null : Relative(apiFinal),
            migrationDeclared, false, null, null, DateTimeOffset.UtcNow);
        WriteJournal(transaction);

        try
        {
            transaction = SetPhase(transaction, "staging");
            await extract(token);
            if (platform.ServiceWasRunning) await platform.StopAsync();
            transaction = SetPhase(transaction, "deploying");

            if (migrationDeclared)
            {
                var backup = await platform.BackupComponentDatabaseAsync();
                if (!File.Exists(backup)) throw new IOException("数据库保护备份未生成或无法访问。");
                transaction = transaction with { DatabaseBackupPath = Path.GetFullPath(backup), UpdatedAt = DateTimeOffset.UtcNow };
                transaction = SetPhase(transaction, "database-backup-complete");
                transaction = transaction with { DatabaseMigrationStarted = true, UpdatedAt = DateTimeOffset.UtcNow };
                transaction = SetPhase(transaction, "migration-running");
                await platform.MigrateAsync(apiStage!, migrationManifest!);
                transaction = SetPhase(transaction, "migration-complete");
            }

            if (webStage is not null) Directory.Move(webStage, webFinal!);
            if (apiStage is not null) Directory.Move(apiStage, apiFinal!);
            transaction = SetPhase(transaction, "switching");
            target.Write(installRoot);
            if (transaction.ServiceWasRunning)
            {
                await platform.StartAsync();
                if (!await platform.HealthyAsync(target.Api.Version))
                    throw new InvalidOperationException("目标 API 版本健康检查失败。");
            }

            transaction = SetPhase(transaction, "succeeded");
            File.Delete(JournalPath);
            DeleteRelativeDirectory(transaction.CombinedStagingDirectory);
        }
        catch (Exception installError)
        {
            await RestorePreviousAsync(transaction, installError);
            throw;
        }
    }



    private async Task RestorePreviousAsync(ComponentUpdateTransaction transaction, Exception installError)
    {
        try
        {
            await platform.PreflightComponentsAsync(0, recovery: true);
            await RestorePointersAndServiceAsync(transaction);
            DeleteTransactionDirectories(transaction);
            if (MigrationMayHaveChangedDatabase(transaction))
            {
                transaction = MarkManualDatabaseRecovery(transaction);
                WriteJournal(transaction);
                throw new InvalidOperationException(transaction.RecoveryDetail);
            }
            File.Delete(JournalPath);
        }
        catch (Exception recoveryError)
        {
            if (recoveryError is InvalidOperationException && transaction.Phase == "manual-recovery-required") throw;
            var migrationMayHaveChangedDatabase = MigrationMayHaveChangedDatabase(transaction);
            transaction = transaction with
            {
                Phase = migrationMayHaveChangedDatabase ? "manual-recovery-required" : "recovery-required",
                RecoveryDetail = migrationMayHaveChangedDatabase
                    ? "组件更新失败，程序或服务恢复未完成；数据库迁移可能已改变数据库，需人工检查备份： " + transaction.DatabaseBackupPath + "。错误：" + recoveryError.Message
                    : recoveryError.Message,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            WriteJournal(transaction);
            throw new AggregateException("组件更新失败，自动恢复未完成；事务和数据库备份信息已保留。", installError, recoveryError);
        }
    }

    private async Task RestorePointersAndServiceAsync(ComponentUpdateTransaction transaction)
    {
        if (platform.ServiceWasRunning) await platform.StopAsync();
        transaction.Previous.Write(installRoot);
        if (!transaction.ServiceWasRunning) return;
        await platform.StartAsync();
        if (!await platform.HealthyAsync(transaction.Previous.Api.Version))
            throw new InvalidOperationException("旧 API 健康检查失败；组件事务记录已保留。");
    }

    private static ComponentUpdateTransaction MarkManualDatabaseRecovery(ComponentUpdateTransaction transaction) => transaction with
    {
        Phase = "manual-recovery-required",
        RecoveryDetail = "程序指针和原服务状态已恢复并检查旧 API；数据库未回滚。请人工检查数据库备份： " + transaction.DatabaseBackupPath,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    private static bool MigrationMayHaveChangedDatabase(ComponentUpdateTransaction transaction) =>
        transaction.DatabaseMigrationStarted || transaction.Phase is "migration-running" or "migration-complete" or "switching" or "manual-recovery-required";

    private void ValidateInstalledState(ComponentVersionState state)
    {
        ValidateComponentVersion(state.Web, UpdatePackage.WebPayload);
        ValidateComponentVersion(state.Api, UpdatePackage.ApiPayload);
        var webRoot = ResolveInstalledDirectory(state.Web.Directory);
        var apiRoot = ResolveInstalledDirectory(state.Api.Directory);
        if (!File.Exists(Path.Combine(webRoot, "dist", "index.html")))
            throw new InvalidDataException("当前 Web 指针未指向有效的已安装版本。");
        if (!File.Exists(Path.Combine(apiRoot, "server-build", "server", "serve.js")))
            throw new InvalidDataException("当前 API 指针未指向有效的已安装版本。");
    }

    private static void ValidateComponentVersion(ComponentVersion component, string name)
    {
        UpdatePackage.ParseVersion(component.Version);
        var directory = component.Directory.Replace('\\', '/');
        if (directory is not "." && directory != $"versions/{component.Version}" && directory != $"versions/{name}/{component.Version}")
            throw new InvalidDataException($"{name} 组件指针目录无效。");
    }

    private string ResolveInstalledDirectory(string relative)
    {
        var full = Path.GetFullPath(Path.Combine(installRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = installRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (relative != "." && !full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("组件指针目录越界。");
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("组件指针目录不存在：" + relative);
        return full;
    }
    private void EnsureNoPendingTransaction()
    {
        if (File.Exists(JournalPath))
            throw new InvalidOperationException("存在未完成的 Web/API 组件事务，请先调用恢复流程。");
    }

    private static async Task<ReleaseManifest> VerifyPackageAsync(
        ComponentUpdatePackage package, string expectedPayload, string currentVersion, UpdateTrust trust, CancellationToken token)
    {
        var manifestBytes = UpdatePackage.ReadBounded(package.ManifestPath, 64 * 1024);
        var signature = UpdatePackage.ReadBounded(package.SignaturePath, 1024);
        var manifest = UpdatePackage.VerifyManifest(manifestBytes, signature, trust, currentVersion);
        if (manifest.PayloadType != expectedPayload)
            throw new InvalidDataException($"签名清单不是 {expectedPayload} 组件包。");
        await UpdatePackage.VerifyPayloadAsync(package.PayloadPath, manifest, token);
        return manifest;
    }

    private static void SplitCombinedPayload(string source, string webStage, string apiStage)
    {
        Directory.CreateDirectory(webStage);
        Directory.CreateDirectory(apiStage);
        Directory.Move(Path.Combine(source, "dist"), Path.Combine(webStage, "dist"));
        Directory.Move(Path.Combine(source, "server-build"), Path.Combine(apiStage, "server-build"));
        Directory.Move(Path.Combine(source, "node_modules"), Path.Combine(apiStage, "node_modules"));
        foreach (var name in new[] { "package.json", "package-lock.json", "migrations" })
        {
            var path = Path.Combine(source, name);
            if (!Path.Exists(path)) continue;
            var destination = Path.Combine(apiStage, name);
            if (Directory.Exists(path)) Directory.Move(path, destination);
            else File.Move(path, destination);
        }
    }

    private static string MaxVersion(string left, string right) =>
        UpdatePackage.ParseVersion(left) >= UpdatePackage.ParseVersion(right) ? left : right;

    private static long RequiredFreeBytes(long firstPackageBytes, long secondPackageBytes)
    {
        var packageBytes = checked(firstPackageBytes + secondPackageBytes);
        return Math.Max(MinimumFreeBytes, checked(packageBytes * 4 + DeploymentReserveBytes));
    }

    private static void EnsurePlanCurrent(ComponentUpdatePlan plan, ComponentVersionState current)
    {
        if (plan.CurrentWebVersion != current.Web.Version || plan.CurrentApiVersion != current.Api.Version)
            throw new InvalidOperationException("组件更新计划基于的当前版本已变化，请重新生成计划。");
    }

    private static void EnsureSamePlan(ComponentUpdatePlan requested, ComponentUpdatePlan verified)
    {
        if (requested.CurrentWebVersion != verified.CurrentWebVersion || requested.CurrentApiVersion != verified.CurrentApiVersion ||
            requested.TargetWebVersion != verified.TargetWebVersion || requested.TargetApiVersion != verified.TargetApiVersion ||
            !SameManifest(requested.Web, verified.Web) || !SameManifest(requested.Api, verified.Api))
            throw new InvalidDataException("签名清单与组件更新计划不一致。");
    }

    private static bool SameManifest(ReleaseManifest? left, ReleaseManifest? right) =>
        left is null ? right is null : right is not null &&
        JsonSerializer.Serialize(left, UpdatePackage.Json) == JsonSerializer.Serialize(right, UpdatePackage.Json);

    private string VersionDirectory(string component, string version) => Path.Combine(installRoot, "versions", component, version);
    private string VersionStage(string component, string version, string attempt) => Path.Combine(installRoot, "versions", component, $"{version}.staging-{attempt}");

    private ComponentUpdateTransaction SetPhase(ComponentUpdateTransaction transaction, string phase)
    {
        transaction = transaction with { Phase = phase, UpdatedAt = DateTimeOffset.UtcNow };
        WriteJournal(transaction);
        return transaction;
    }

    private void WriteJournal(ComponentUpdateTransaction transaction)
    {
        UpdatePackage.WriteAtomic(JournalPath, transaction);
        var label = transaction.Phase switch
        {
            "prepared" => "准备 Web/API 组件部署", "staging" => "解压组件载荷", "deploying" => "部署组件版本目录",
            "database-backup-complete" => "数据库保护备份已完成", "migration-running" => "执行数据库迁移",
            "migration-complete" => "数据库迁移已完成", "switching" => "切换活动组件版本",
            "succeeded" => "组件事务已提交", "rolling-back" => "恢复原组件版本", "rolled-back" => "组件已回滚",
            "repair-required" => "组件恢复未完成", _ => "组件事务：" + transaction.Phase
        };
        progress?.Report(new(label, PhaseId: transaction.Phase));
    }
    private string Relative(string path) => Path.GetRelativePath(installRoot, path).Replace('\\', '/');

    private string ResolveRelative(string relative)
    {
        var full = Path.GetFullPath(Path.Combine(installRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = installRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("组件事务目录越界。");
        return full;
    }

    private static void ValidateInstalledStateShape(ComponentVersionState state)
    {
        ValidateComponentVersion(state.Web, UpdatePackage.WebPayload);
        ValidateComponentVersion(state.Api, UpdatePackage.ApiPayload);
    }

    private static void ValidateBackupPath(ComponentUpdateTransaction transaction)
    {
        if (transaction.DatabaseBackupPath is null) return;
        var backup = Path.GetFullPath(transaction.DatabaseBackupPath);
        if (!string.Equals(Path.GetFileName(Path.GetDirectoryName(backup)), "backups", StringComparison.OrdinalIgnoreCase) ||
            !backup.EndsWith(".dump", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("组件事务数据库备份路径无效；请人工检查安装数据目录中的备份。");
    }

    private void ValidateTransactionPaths(ComponentUpdateTransaction transaction)
    {
        ValidateComponentPaths(transaction.WebStagingDirectory, transaction.WebVersionDirectory, transaction.Target.Web, UpdatePackage.WebPayload);
        ValidateComponentPaths(transaction.ApiStagingDirectory, transaction.ApiVersionDirectory, transaction.Target.Api, UpdatePackage.ApiPayload);
        if (transaction.CombinedStagingDirectory is { } combined)
        {
            var normalized = combined.Replace('\\', '/');
            const string prefix = "updater/component-payload-staging-";
            if (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !Guid.TryParseExact(normalized[prefix.Length..], "N", out _))
                throw new InvalidDataException("组合包暂存目录无效。");
            _ = ResolveRelative(combined);
        }
    }

    private void ValidateComponentPaths(string? staging, string? versionDirectory, ComponentVersion target, string component)
    {
        var expected = $"versions/{component}/{target.Version}";
        if (versionDirectory is null)
        {
            if (staging is not null) throw new InvalidDataException("组件事务路径无效。");
            return;
        }
        if (!versionDirectory.Replace('\\', '/').Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("组件事务版本目录无效。");
        _ = ResolveRelative(versionDirectory);
        if (staging is null) return;
        var prefix = expected + ".staging-";
        var normalized = staging.Replace('\\', '/');
        if (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !Guid.TryParseExact(normalized[prefix.Length..], "N", out _))
            throw new InvalidDataException("组件事务暂存目录无效。");
        _ = ResolveRelative(staging);
    }

    private void DeleteTransactionDirectories(ComponentUpdateTransaction transaction)
    {
        DeleteRelativeDirectory(transaction.WebStagingDirectory);
        DeleteRelativeDirectory(transaction.ApiStagingDirectory);
        DeleteRelativeDirectory(transaction.CombinedStagingDirectory);
        DeleteRelativeDirectory(transaction.WebVersionDirectory);
        DeleteRelativeDirectory(transaction.ApiVersionDirectory);
    }

    private void DeleteRelativeDirectory(string? relative)
    {
        if (relative is not null) DeleteDirectory(ResolveRelative(relative));
    }

    private static void DeleteDirectory(string? path)
    {
        if (path is not null && Directory.Exists(path)) Directory.Delete(path, true);
    }
}
