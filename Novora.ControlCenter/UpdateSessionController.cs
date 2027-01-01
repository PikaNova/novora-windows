using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Novora.Update;

namespace Novora.ControlCenter;

public sealed class UpdateSessionController : IDisposable
{
    public static bool OperationRunning { get; private set; }
    public event EventHandler? WebStateChanged;
    public Func<bool>? CanStartOperation { get; set; }
    public UpdateHostService HostService { get; set; } = new();
    private bool installationReady;
    private readonly string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Novora", "updates");
    private string? downloaded;
    private VerifiedRelease? release;
    private UpdateTrust? trust;
    // LoadState reads the running version from this installation (the build-stamped payload
    // package.json, or active-version.json after an application update). Empty until read:
    // a version this process cannot prove must never enable an install action.
    private string version = "";
    private CancellationTokenSource? cancellation;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch elapsed = new();
    private string item = "";
    private string operationPhase = "idle";
    private bool installing;
    private bool observing;
    private string? checkAttemptId;
    private UpdateTelemetry? telemetry;
    private string? setupDownload;
    private string serverVersion = "";
    private bool restoredCache;
    private bool requiresFullSetup;
    private string lastProgressText = "";
    private bool started;
    private bool disposed;
    private readonly UpdateSessionModel state = new();

    private void PublishWebState()
    {
        if (!disposed) WebStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ShowResult(string title, string hint, string tone = "info")
    {
        state.ResultTitle = title;
        state.ResultHint = hint;
    }

    private void RefreshTelemetryStatus() => state.TelemetryStatus = trust is null
        ? "更新通道启用后可设置匿名统计。"
        : state.TelemetryOptIn ? "已开启；可随时取消勾选，关闭时会清除待发送统计。" : "已关闭，不发送更新统计。";

    private static string SourceLabel(string? source) => source switch
    { "author" => "作者端推荐", "github" => "GitHub 兜底", "offline" => "离线导入", _ => "来源未记录" };

    private static string PhaseLabel(string phase) => phase switch
    {
        "succeeded" => "更新成功", "failed" => "更新失败", "rolled-back" => "已回退",
        "repair-required" => "需要修复", "preparing" => "准备中", "backing-up" => "备份中",
        "stopping" => "暂停服务", "migrating" => "迁移中", "switching" => "切换版本",
        "verifying" => "验证中", "rolling-back" => "回退中", _ => "未知状态（" + phase + "）"
    };

    private void ShowInstallerResult(UpdateState? state)
    {
        if (state is null) { ShowResult("更新程序已退出", "请查看更新记录确认结果。", "warning"); return; }
        ShowResult(PhaseLabel(state.Phase), state.Detail, state.Phase == "succeeded" ? "success" : "warning");
    }

    public UpdateSessionController()
    {
        timer.Tick += (_, _) =>
        {
            if (observing && !UpdaterRunning())
            {
                observing = false; OperationRunning = false;
                state.ProgressVisible = false; LoadState();
                ShowInstallerResult(ReadState());
                state.ProgressText = "";
            }
            if (installing) ReadInstallerProgress();
            if (observing) ReadInstallerProgress();
            if (OperationRunning && string.IsNullOrWhiteSpace(lastProgressText))
                state.ProgressText = $"{item} · 已等待 {(int)elapsed.Elapsed.TotalSeconds} 秒";
            PublishWebState();
        };
        RefreshInstallAvailability();
    }

    public void Start()
    {
        if (started || disposed) return;
        started = true;
        LoadState();
        timer.Start();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        timer.Stop();
        if (!installing) cancellation?.Cancel();
        if (observing) { observing = false; OperationRunning = false; }
        telemetry?.Dispose();
        telemetry = null;
        WebStateChanged = null;
    }

    // WebView actions use the native update workflow without constructing a visual page.
    public void WebCheck() => _ = CheckCommandAsync();
    public void WebDownload() => _ = DownloadCommandAsync();
    public void WebInstall() => _ = InstallCommandAsync();
    public void WebCancel() => CancelCommand();
    public void WebLater() => LaterCommand();
    public void WebSetup() => _ = SetupCommandAsync();
    public void WebImport() => _ = ImportCommandAsync();
    public void WebHistory() => HistoryCommand();
    public void WebClearCache() => _ = ClearCacheCommandAsync();
    public void WebTelemetry(bool enabled)
    {
        if (!started || disposed || OperationRunning || trust is null || state.TelemetryOptIn == enabled) return;
        state.TelemetryOptIn = enabled;
        SaveTelemetryPreference();
        PublishWebState();
    }

    public UpdateSessionState GetWebState()
    {
        var progressIndeterminate = state.ProgressVisible && state.ProgressIndeterminate;
        var progress = !progressIndeterminate && state.ProgressVisible
            ? Math.Clamp(state.ProgressValue / 100d, 0, 1)
            : 0;
        var phase = observing ? "updater-running" : OperationRunning ? operationPhase : "idle";
        return new UpdateSessionState(
            state.CurrentVersion,
            state.Channel,
            state.ChannelStatus,
            state.TrustHintVisible ? state.TrustHint : "",
            state.ResultTitle,
            state.ResultHint,
            state.ReleaseNotesVisible ? state.ReleaseNotes : "",
            progress,
            progressIndeterminate,
            state.ProgressText,
            OperationRunning,
            state.CanCheck && !OperationRunning,
            !OperationRunning && state.CanDownload && state.DownloadVisible,
            !OperationRunning && state.CanInstall && state.InstallVisible,
            !OperationRunning && state.CanLater && state.LaterVisible,
            !OperationRunning && state.CanSetup && state.SetupVisible,
            state.CanImport,
            OperationRunning && !installing && cancellation is { IsCancellationRequested: false },
            state.HistoryVisible,
            state.History
                .Select(entry => new UpdateHistoryState(entry.Heading, entry.Metadata, entry.Detail))
                .ToArray(),
            state.TelemetryOptIn,
            state.TelemetryStatus,
            OperationRunning ? new UpdateOperationState(item, phase, progress, progressIndeterminate,
                !installing && cancellation is { IsCancellationRequested: false }) : null);
    }
    public void SetInstallationReady(bool ready)
    {
        installationReady = ready;
        RefreshInstallAvailability();
    }

    private void RefreshInstallAvailability()
    {
        var clientReady = release?.Manifest.PayloadType == UpdatePackage.ClientPayload;
        state.InstallReadinessHint = requiresFullSetup
            ? "当前安装使用独立 Web/API 组件版本，请下载并运行完整安装包完成回根升级。"
            : "安装前需完成初始化，并确认业务服务、数据库服务运行且健康检查通过。";
        var ready = clientReady || !requiresFullSetup && installationReady;
        state.DownloadVisible = release is not null && downloaded is null && !restoredCache;
        state.InstallVisible = downloaded is not null;
        state.LaterVisible = downloaded is not null;
        state.CanImport = trust is not null && !OperationRunning;
        state.CanInstall = ready && trust is not null && downloaded is not null && release is not null && version.Length > 0 &&
            (clientReady || !requiresFullSetup) &&
            (UpdatePackage.SupportsApplicationUpdate(release.Manifest, serverVersion) || UpdatePackage.SupportsClientUpdate(release.Manifest, version));
        state.CanLater = downloaded is not null && release is not null;
    }

    private async Task<bool> RequireInstallationReadyAsync()
    {
        var ready = false;
        try { ready = await HostService.CanInstallAsync(); }
        catch { /* Missing or failed live checks must not allow installation. */ }
        SetInstallationReady(ready);
        if (ready) return true;
        ShowResult("暂不满足安装条件", state.InstallReadinessHint, "warning");
        state.ProgressText = "";
        return false;
    }
    private void LoadState()
    {
        try
        {
            version = UpdatePackage.ReadClientVersion(ClientLayout.ResolveExecutable(Runtime.Root, "NovoraLauncher.exe"));
            requiresFullSetup = File.Exists(ComponentVersionState.PathFor(Runtime.Root));
            serverVersion = ComponentVersionState.Read(Runtime.Root).Api.Version;
            state.CurrentVersion = $"客户端 {version} · 服务端 {serverVersion}";
            var trustPath = Path.Combine(Runtime.Root, "updater", "trust.json");
            trust = File.Exists(trustPath) ? JsonSerializer.Deserialize<UpdateTrust>(File.ReadAllText(trustPath), UpdatePackage.Json) : null;
            if (trust is null || string.IsNullOrWhiteSpace(trust.PublicKeyPem)) throw new InvalidDataException("更新通道尚未启用：发布方需要配置可信签名公钥。可使用完整安装包升级。");
            UpdatePackage.ValidateTrust(trust);
            telemetry?.Dispose(); telemetry = new UpdateTelemetry(trust);
            var settings = telemetry.ReadSettings();
            state.TelemetryOptIn = settings?.Enabled == true;
            state.ChannelStatus = "稳定通道 · 作者端优先，不可达时 GitHub 兜底 · 可信签名公钥已配置";
            state.Channel = "稳定通道已启用";
            state.TrustHintVisible = false;
            state.CanCheck = state.CanImport = true;
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            state.ChannelStatus = error.Message;
            state.Channel = "更新通道未启用";
            state.TrustHintVisible = true;
            ShowResult("需要配置信任公钥", "请联系发布方提供带信任配置的完整安装包。配置完成前，在线检查和离线导入均不可用。", "warning");
            state.ReleaseNotesVisible = false;
            trust = null; release = null; downloaded = null;
            telemetry?.Dispose(); telemetry = null;
            state.CanCheck = state.CanImport = state.CanInstall = state.CanDownload = state.CanSetup = false;
        }
        RefreshTelemetryStatus();
        if (!installing && UpdaterRunning())
        {
            observing = OperationRunning = true;
            ShowResult("更新程序正在运行", "正在读取安装进度。安装期间请勿关闭计算机。");
            state.ProgressVisible = true; state.ProgressIndeterminate = true; elapsed.Restart();
        }
        RefreshInstallAvailability();
        RestoreCachedUpdate();
    }

    private async void RestoreCachedUpdate()
    {
        if (trust is null || OperationRunning || restoredCache) return;
        restoredCache = true;
        try
        {
            foreach (var kind in new[] { UpdatePackage.ServerPayload, UpdatePackage.ClientPayload })
            {
                var directory = Path.Combine(cache, kind, "latest");
                if (!Directory.Exists(directory)) continue;
                CachedUpdate cached;
                try { cached = await UpdateDownloadCache.ReadAsync(directory, trust, version, serverVersion, CancellationToken.None); }
                catch (Exception error) when (error is IOException or JsonException or InvalidDataException or UnauthorizedAccessException) { continue; }
                if (!cached.PayloadReady) continue;
                release = cached.Release;
                downloaded = cached.Directory;
                state.ReleaseNotes = $"缓存更新 {release.Manifest.Version} · {SourceLabel(release.Source)}\n{release.Manifest.Notes}";
                state.ReleaseNotesVisible = true;
                if (release.SetupDownload is not null)
                {
                    state.SetupVisible = true;
                    state.CanSetup = true;
                }
                ShowResult("已恢复已校验更新", $"版本 {release.Manifest.Version} · 签名及文件摘要已重新验证，可稍后安装。", "success");
                state.ProgressText = "下载与校验已完成，Novora 服务继续运行。";
                RefreshInstallAvailability();
                break;
            }
            if (release is null)
            {
                var setupRoot = Path.Combine(cache, "setups");
                if (Directory.Exists(setupRoot))
                {
                    foreach (var directory in Directory.EnumerateDirectories(setupRoot))
                    {
                        try
                        {
                            var cached = await UpdateDownloadCache.ReadAsync(directory, trust, version, serverVersion, CancellationToken.None);
                            if (!cached.SetupReady) continue;
                            release = cached.Release;
                            setupDownload = Path.Combine(directory, "setup.exe");
                            state.ReleaseNotes = $"完整安装包 {release.Manifest.Version}\n{release.Manifest.Notes}";
                            state.ReleaseNotesVisible = true;
                            state.SetupVisible = true;
                            state.CanSetup = true;
                            ShowResult("已恢复已校验完整安装包", $"版本 {release.Manifest.Version} · 签名和 SHA256 已重新验证，可择时运行。", "success");
                            break;
                        }
                        catch (Exception error) when (error is IOException or JsonException or InvalidDataException or UnauthorizedAccessException) { }
                    }
                }
            }
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            ShowResult("缓存更新不可用", error.Message + " 可重新检查并下载。", "warning");
        }
    }
    private static bool UpdaterRunning()
    {
        var processes = Process.GetProcessesByName("NovoraUpdater");
        try { return processes.Any(x => !x.HasExited); }
        finally { foreach (var process in processes) process.Dispose(); }
    }
    private UpdateState? ReadState()
    {
        try
        {
            var path = Path.Combine(Runtime.Root, "updater", "state.json");
            return File.Exists(path) ? JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(path), UpdatePackage.Json) : null;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }
    private IProgress<UpdateProgress> Progress() => new Progress<UpdateProgress>(value =>
    {
        item = value.Item;
        state.ProgressIndeterminate = value.Total is not > 0;
        if (value.Total is > 0) state.ProgressValue = Math.Clamp(value.Current * 100d / value.Total.Value, 0, 100);
        var source = string.IsNullOrWhiteSpace(value.Source) ? "" : $" · {value.Source}";
        var speed = value.BytesPerSecond is > 0 ? $" · {FormatRate(value.BytesPerSecond.Value)}" : "";
        lastProgressText = item + source + speed;
        state.ProgressText = lastProgressText;
        PublishWebState();
    });
    private static string FormatRate(long bytesPerSecond) => bytesPerSecond >= 1024 * 1024
        ? $"{bytesPerSecond / 1024d / 1024:0.0} MiB/s"
        : $"{Math.Max(1, bytesPerSecond / 1024d):0} KiB/s";
    private async Task ExecuteAsync(Func<CancellationToken, Task> action, bool install = false)
    {
        if (disposed || OperationRunning) return;
        if (CanStartOperation?.Invoke() == false) { state.ProgressText = "请等待当前系统操作完成后更新。"; return; }
        OperationRunning = true; installing = install;
        lastProgressText = "";
        operationPhase = install ? "installing" : "preparing";
        cancellation = new CancellationTokenSource();
        elapsed.Restart(); item = install ? "等待管理员授权" : "正在准备";
        state.CanImport = false;
        ShowResult(install ? "正在准备安装" : "正在处理", install ? "正在检查安装条件；请留意后续确认提示。" : "请稍候，可使用下方按钮取消当前操作。");
        state.ProgressVisible = true; state.ProgressIndeterminate = true;
        PublishWebState();
        try { await action(cancellation.Token); }
        catch (OperationCanceledException) { ShowResult("操作已取消", "可重新检查更新或下载；当前服务保持运行。", "warning"); state.ProgressText = ""; lastProgressText = ""; }
        catch (Exception error) { ShowResult("更新未完成", error.Message + " 请重试；安装异常可查看更新记录。", "error"); state.ProgressText = ""; lastProgressText = ""; }
        finally
        {
            var outcome = state.ProgressText;
            item = "正在记录更新结果";
            await FlushTelemetryAsync(cancellation.Token);
            OperationRunning = installing = false; elapsed.Stop(); cancellation.Dispose(); cancellation = null;
            operationPhase = "idle";
            state.ProgressVisible = false;
            if (!disposed) LoadState();
            RefreshInstallAvailability();
            if (state.HistoryVisible) LoadHistory();
            state.ProgressText = outcome;
            lastProgressText = outcome;
            PublishWebState();
        }
    }
    private async Task CheckCommandAsync() => await ExecuteAsync(async token =>
    {
        if (trust is null) return;
        downloaded = null; release = null; restoredCache = true; state.CanInstall = state.CanDownload = false;
        state.SetupVisible = state.ReleaseNotesVisible = false; state.CanSetup = false;
        state.ReleaseNotes = "";
        RefreshInstallAvailability();
        ShowResult("正在检查更新", "优先获取作者端推荐，并在本机验证发布签名。");
        operationPhase = "checking";
        var attempt = Guid.NewGuid().ToString();
        checkAttemptId = attempt;
        if (state.TelemetryOptIn)
            await ReportEventAsync(new(Guid.NewGuid().ToString(), GetInstallationId(), attempt, "check", version));
        item = "检查作者端 Windows 稳定版推荐";
        using var client = new UpdateClient();
        try
        {
            var result = await client.CheckAsync(trust, version, serverVersion, token);
            if (!result.Available || result.Release is null)
            {
                ShowResult(result.Source == "github" ? "GitHub 未发现较新版本" : "当前没有推荐更新",
                    result.Source == "github" ? "作者端暂不可达，已检查 GitHub 稳定发布。可稍后重新检查。" : "作者端没有推荐高于当前版本的可用更新，可继续使用当前版本。", "success");
                state.ProgressText = "检查完成 · " + DateTime.Now.ToString("HH:mm:ss"); return;
            }
            release = result.Release;
            if (state.TelemetryOptIn)
                await ReportEventAsync(new(Guid.NewGuid().ToString(), GetInstallationId(), attempt, "available", version, release.Manifest.Version, Source: release.Source));
            state.ReleaseNotesVisible = true;
            ShowResult("发现新版本 " + release.Manifest.Version, $"{SourceLabel(release.Source)} · {release.Manifest.Size / 1024d / 1024:0.##} MB · 发布签名已验证", "success");
            state.ReleaseNotes = $"新版本 {release.Manifest.Version} · {release.Manifest.Size / 1024d / 1024:0.##} MB · {(release.Source == "github" ? "GitHub 兜底（作者端暂不可达）" : "作者端推荐")}\n{release.Manifest.Notes}";
            if (release.Manifest.Setup is { } setup)
            {
                state.SetupVisible = true; state.CanSetup = true;
                if (requiresFullSetup && release.Manifest.PayloadType == UpdatePackage.ServerPayload)
                    state.ReleaseNotes += "\n当前安装使用独立 Web/API 组件版本，请使用完整安装包完成回根升级。";
                if (!UpdatePackage.SupportsApplicationUpdate(release.Manifest, serverVersion) && !UpdatePackage.SupportsClientUpdate(release.Manifest, version))
                    state.ReleaseNotes += "\n当前环境不满足应用包兼容条件，请下载完整安装包。";
            }
            else if (!UpdatePackage.SupportsApplicationUpdate(release.Manifest, serverVersion) && !UpdatePackage.SupportsClientUpdate(release.Manifest, version))
                state.ReleaseNotes += "\n当前环境不满足应用包兼容条件，请联系发布方提供完整安装包。";
            restoredCache = false;
            state.CanDownload = UpdatePackage.SupportsClientUpdate(release.Manifest, version) ||
                !requiresFullSetup && UpdatePackage.SupportsApplicationUpdate(release.Manifest, serverVersion);
            RefreshInstallAvailability();
            if (!state.CanDownload) ShowResult("需要完整安装包", requiresFullSetup
                ? "当前安装使用独立 Web/API 组件版本，请下载完整安装包完成回根升级。"
                : "当前环境不满足应用包兼容条件，请下载完整安装包或联系发布方。", "warning");
            state.ProgressText = state.CanDownload ? "发现已验签更新，可下载后择时安装。" : "请按提示使用完整安装包或联系管理员。";
        }
        catch (Exception error)
        {
            if (error is not OperationCanceledException)
            {
                if (state.TelemetryOptIn)
                    await ReportEventAsync(new(Guid.NewGuid().ToString(), GetInstallationId(), attempt, "failed", version, null, "CHECK_FAILED"));
            }
            throw;
        }
    });
    private async Task DownloadCommandAsync() => await ExecuteAsync(async token =>
    {
        if (release is null) return;
        operationPhase = "downloading";
        var kind = release.Manifest.PayloadType == UpdatePackage.ClientPayload ? UpdatePackage.ClientPayload : UpdatePackage.ServerPayload;
        var directory = Path.Combine(cache, kind, "latest");
        using var client = new UpdateClient();
        await client.DownloadAsync(release, directory, Progress(), token, trust);
        downloaded = directory; restoredCache = true; RefreshInstallAvailability();
        ShowResult("下载与校验完成", "签名和 SHA256 校验通过。请在方便暂停服务时确认安装。", "success");
        state.ProgressText = state.CanInstall ? "下载和校验完成，业务服务继续运行。" : "下载和校验完成；请先完成初始化并确认服务健康，再安装更新。";
        if (state.TelemetryOptIn)
            await ReportEventAsync(new(Guid.NewGuid().ToString(), GetInstallationId(), checkAttemptId ?? Guid.NewGuid().ToString(), "verified", version, release.Manifest.Version, Source: release.Source));
    });

    private async Task SetupCommandAsync()
    {
        if (release?.SetupDownload is not { } setup || OperationRunning) return;
        if (setupDownload is not null && File.Exists(setupDownload))
        {
            UpdateHostService.RevealFile(setupDownload);
            return;
        }
        await ExecuteAsync(async token =>
        {
            operationPhase = "downloading-setup";
            var setupDirectory = Path.Combine(cache, "setups", release.Manifest.Version);
            setupDownload = Path.Combine(setupDirectory, "setup.exe");
            await UpdateDownloadCache.SaveReleaseAsync(release, setupDirectory, token);
            Directory.CreateDirectory(Path.GetDirectoryName(setupDownload)!);
            using var client = new UpdateClient();
            await client.DownloadSetupAsync(setup, setupDownload, Progress(), token, trust);
            ShowResult("完整安装包已校验", "文件所在位置已打开，请择时手动运行安装程序。", "success");
            state.ProgressText = File.Exists(Path.Combine(Runtime.Root, "active-version.json")) || requiresFullSetup
                ? "完整安装包下载且校验通过。安装器会在完整维护事务中将版本化应用迁移回根目录，并处理原有版本指针。"
                : "完整安装包下载且校验通过，可择时运行安装程序。";
            UpdateHostService.RevealFile(setupDownload);
        });
    }

    private void SaveTelemetryPreference()
    {
        try
        {
            if (telemetry is null && trust is not null) telemetry = new UpdateTelemetry(trust);
            telemetry?.Configure(state.TelemetryOptIn);
            if (!state.TelemetryOptIn) { telemetry?.Dispose(); telemetry = null; }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            state.TelemetryOptIn = telemetry?.ReadSettings()?.Enabled == true;
            state.TelemetryStatus = "无法保存匿名统计偏好，已显示实际保存状态；请重试。更新不受影响。";
            return;
        }
        RefreshTelemetryStatus();
    }

    private string GetInstallationId() => telemetry?.ReadSettings()?.InstallationId ?? "00000000-0000-4000-8000-000000000000";

    private Task ReportEventAsync(UpdateEvent updateEvent)
    {
        if (state.TelemetryOptIn)
            telemetry?.Queue(updateEvent.Stage, updateEvent.CurrentVersion, updateEvent.TargetVersion, updateEvent.ErrorCode, updateEvent.AttemptId, updateEvent.Source);
        return Task.CompletedTask;
    }

    private async Task FlushTelemetryAsync(CancellationToken token) { try { if (telemetry is not null) await telemetry.FlushAsync(token); } catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException) { } }
    private async Task ImportCommandAsync()
    {
        if (OperationRunning || trust is null) return;
        var dialog = new OpenFileDialog { Filter = "Novora 离线更新包|*.nvu", CheckFileExists = true };
        if (dialog.ShowDialog(Application.Current.MainWindow) != true) return;
        await ExecuteAsync(async token =>
        {
            operationPhase = "verifying-offline-package";
            downloaded = null; release = null; state.CanInstall = state.CanDownload = state.CanSetup = false;
            state.SetupVisible = state.ReleaseNotesVisible = false;
            RefreshInstallAvailability();
            ShowResult("正在校验离线包", "验证发布签名和文件完整性，导入不会自动安装。");
            checkAttemptId = Guid.NewGuid().ToString();
            var directory = Path.Combine(cache, "import-" + Guid.NewGuid().ToString("N"));
            var importedDirectory = directory;
            var progress = Progress();
            release = await Task.Run(() => UpdateClient.ImportAsync(dialog.FileName, directory, trust, version, progress, token, serverVersion), token);
            var importCache = Path.Combine(cache, release.Manifest.PayloadType == UpdatePackage.ClientPayload ? UpdatePackage.ClientPayload : UpdatePackage.ServerPayload, "latest");
            Directory.CreateDirectory(importCache);
            File.Move(Path.Combine(importedDirectory, "payload.zip"), Path.Combine(importCache, "payload.zip"), true);
            Directory.Delete(importedDirectory, true);
            directory = importCache;
            await UpdateDownloadCache.SaveReleaseAsync(release, directory, token);
            downloaded = directory; RefreshInstallAvailability();
            state.ReleaseNotesVisible = true;
            ShowResult("离线包校验通过", $"版本 {release.Manifest.Version} · {release.Manifest.Size / 1024d / 1024:0.##} MB · 离线导入 · 请手动确认安装", "success");
            if (release.SetupDownload is not null)
            {
                state.SetupVisible = true;
                state.CanSetup = true;
            }
            if (requiresFullSetup && release.Manifest.PayloadType == UpdatePackage.ServerPayload)
            {
                ShowResult("需要完整安装包", "此安装使用独立 Web/API 组件版本；离线应用包不能将它们迁回根目录。", "warning");
            }
            else if (!UpdatePackage.SupportsApplicationUpdate(release.Manifest, serverVersion) && !UpdatePackage.SupportsClientUpdate(release.Manifest, version))
                ShowResult("离线包需要完整安装包升级", "签名已验证，但当前环境不满足应用包兼容要求。", "warning");
            state.ReleaseNotes = $"离线更新 {release.Manifest.Version}\n{release.Manifest.Notes}";
            if (requiresFullSetup && release.Manifest.PayloadType == UpdatePackage.ServerPayload)
                state.ReleaseNotes += "\n当前安装使用独立 Web/API 组件版本，请使用完整安装包完成回根升级。";
            state.ProgressText = requiresFullSetup && release.Manifest.PayloadType == UpdatePackage.ServerPayload
                ? "请使用此发布附带的完整安装包完成 Web/API 组件版本迁移。"
                : !(UpdatePackage.SupportsApplicationUpdate(release.Manifest, serverVersion) || UpdatePackage.SupportsClientUpdate(release.Manifest, version))
                ? "离线包已验签，但当前环境不满足应用包兼容要求，请使用完整安装包。"
                : state.CanInstall ? "离线包签名和完整性校验通过，可安装。" : "离线包已校验；请先完成初始化并确认服务健康，再安装更新。";
            await ReportEventAsync(new(Guid.NewGuid().ToString(), GetInstallationId(), checkAttemptId, "verified", version, release.Manifest.Version, Source: "offline"));
            restoredCache = true;
        });
    }
    private async Task InstallCommandAsync()
    {
        if (downloaded is null || release is null || OperationRunning) return;
        if (release.Manifest.PayloadType == UpdatePackage.ClientPayload)
        {
            var clientVersion = release.Manifest.Version;
            var clientPrompt = $"重启并安装客户端 {clientVersion}？\n\n控制中心和托盘会退出，独立更新器窗口会持续显示进度，并在完成后重新启动它们；Novora 业务服务和 PostgreSQL 保持运行。";
            if (MessageBox.Show(Application.Current.MainWindow, clientPrompt, "Novora 软件更新", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            { ShowResult("已取消安装", "已校验的更新包仍保留，可稍后安装。", "warning"); return; }
            var clientArguments = new[] { "--install-client", downloaded, "--parent-pid", Environment.ProcessId.ToString(), "--restart-launcher", ClientLayout.StableLauncher(Runtime.Root), "--restart-tray", ClientLayout.ResolveExecutable(Runtime.Root, "tray/NovoraTray.exe") };
            try
            {
                await RunUpdaterAsync(clientArguments, clientUpdate: true);
                ShowResult("客户端更新已启动", "独立更新器窗口将持续显示进度；控制中心和托盘会在完成后重新启动。", "success");
                state.ProgressText = "客户端更新进行中，请查看独立更新器窗口。";
                downloaded = null; release = null;
                RefreshInstallAvailability();
            }
            catch (Exception error)
            {
                ShowResult("客户端更新未启动", error.Message, "error");
            }
            return;
        }
        await ExecuteAsync(async _ =>
        {
            operationPhase = "checking-install-health";
            item = "检查初始化状态与服务健康";
            if (!await RequireInstallationReadyAsync()) return;
            operationPhase = "awaiting-install-confirmation";
            var prompt = $"重启并安装 Novora {release.Manifest.Version}？\n\n独立更新窗口会持续显示进度；控制中心和托盘会退出，完成后重新启动。业务服务会短暂停止并恢复原运行状态，PostgreSQL 保持运行。安装阶段不能强制取消。";
            if (MessageBox.Show(Application.Current.MainWindow, prompt, "Novora 软件更新", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            { ShowResult("已取消安装", "已校验的更新包仍保留，可稍后安装。", "warning"); state.ProgressText = ""; return; }
            if (!await RequireInstallationReadyAsync()) return;
            operationPhase = "starting-updater";
            var installArguments = state.TelemetryOptIn
                ? new[] { "--application-ui", downloaded, "--installation-id", GetInstallationId(), "--attempt-id", checkAttemptId ?? Guid.NewGuid().ToString(), "--source", release.Source, "--restart-launcher", ClientLayout.StableLauncher(Runtime.Root), "--restart-tray", ClientLayout.ResolveExecutable(Runtime.Root, "tray/NovoraTray.exe") }
                : new[] { "--application-ui", downloaded, "--restart-launcher", ClientLayout.StableLauncher(Runtime.Root), "--restart-tray", ClientLayout.ResolveExecutable(Runtime.Root, "tray/NovoraTray.exe") };
            try
            {
                await RunUpdaterAsync(installArguments, applicationUpdate: true);
                ShowResult("应用更新已启动", "独立更新器窗口将持续显示进度；服务端和客户端会在完成后恢复。", "success");
                state.ProgressText = "应用更新进行中，请查看独立更新器窗口。";
                downloaded = null; release = null;
                RefreshInstallAvailability();
            }
            catch (Exception error)
            {
                ShowResult("应用更新未启动", error.Message, "error");
            }
        }, install: true);
    }

    private void LaterCommand()
    {
        if (downloaded is null || release is null) return;
        ShowResult("已保留下载更新", $"版本 {release.Manifest.Version} 已通过签名和完整性校验。关闭此页面后可在软件更新中继续，{(release.Manifest.PayloadType == UpdatePackage.ClientPayload ? "安装时控制中心和托盘将退出并重新启动" : "安装时控制中心和托盘将退出并重新启动，业务服务短暂停止后恢复")}。", "success");
        state.ProgressText = "已选择稍后安装；当前服务继续运行。";
    }
    private async Task RunUpdaterAsync(string[] arguments, bool clientUpdate = false, bool applicationUpdate = false)
    {
        var path = Path.Combine(Runtime.Root, "updater", "NovoraUpdater.exe");
        if (!File.Exists(path)) throw new FileNotFoundException("缺少更新程序，请使用完整安装包。", path);
        if (clientUpdate || applicationUpdate)
        {
            operationPhase = "updater-running";
            var observer = new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Runtime.Root };
            observer.ArgumentList.Add(clientUpdate ? "--client-ui" : "--application-ui");
            foreach (var argument in arguments) observer.ArgumentList.Add(argument);
            Process.Start(observer);
            return;
        }
        operationPhase = "starting-updater";
        using var process = UpdateHostService.StartElevated(path, arguments, Runtime.Root);
        // Do not kill an elevated update if the control center closes.
        await process.WaitForExitAsync();
        ReadInstallerProgress();
        var installerState = ReadState();
        if (process.ExitCode != 0)
        {
            var resultPath = Path.Combine(Runtime.Root, "updater", "result.json");
            if (File.Exists(resultPath))
            {
                using var result = JsonDocument.Parse(File.ReadAllText(resultPath));
                throw new InvalidOperationException(result.RootElement.GetProperty("error").GetString());
            }
            throw new InvalidOperationException(installerState?.Detail ?? "更新失败，请查看更新记录。");
        }
        ShowInstallerResult(installerState);
        state.ProgressText = "";
        downloaded = null;
        release = null;
        state.SetupVisible = false;
        state.CanSetup = false;
        state.ReleaseNotesVisible = false;
    }
    private void ReadInstallerProgress()
    {
        try
        {
            var path = Path.Combine(Runtime.Root, "updater", "progress.json");
            if (File.Exists(path))
            {
                var value = JsonSerializer.Deserialize<UpdateProgress>(File.ReadAllText(path), UpdatePackage.Json);
                if (value is not null)
                {
                    item = value.Item;
                    operationPhase = "updater-running";
                    state.ProgressIndeterminate = value.Total is not > 0;
                    if (value.Total is > 0) state.ProgressValue = Math.Clamp(value.Current * 100d / value.Total.Value, 0, 100);
                    lastProgressText = item;
                    state.ProgressText = lastProgressText;
                    PublishWebState();
                }
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { }
    }
    private void CancelCommand() { if (!installing) cancellation?.Cancel(); }
    private void HistoryCommand()
    {
        state.HistoryVisible = !state.HistoryVisible;
        if (state.HistoryVisible) LoadHistory();
    }

    private void LoadHistory()
    {
        state.History = [];
        state.HistoryNoticeVisible = true;
        try
        {
            var path = Path.Combine(Runtime.Root, "updater", "history.json");
            var entries = File.Exists(path)
                ? JsonSerializer.Deserialize<UpdateState[]>(UpdatePackage.ReadBounded(path, 256 * 1024), UpdatePackage.Json) ?? [] : [];
            if (entries.Length == 0 && ReadState() is { } latest) entries = [latest];
            state.History = entries.OrderByDescending(x => x.Time).Take(50).Select(x => new HistoryEntry(
                $"{x.Previous.Version} → {x.TargetVersion} · {PhaseLabel(x.Phase)}",
                $"{x.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {SourceLabel(x.Source)}", x.Detail)).ToArray();
            state.HistoryNotice = "暂无更新记录。完成一次安装后，会在这里显示版本、来源和结果。";
            state.HistoryNoticeVisible = entries.Length == 0;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        { state.HistoryNotice = "无法读取更新记录，请重试：" + error.Message; }
    }

    private async Task ClearCacheCommandAsync()
    {
        if (OperationRunning) return;
        if (MessageBox.Show(Application.Current.MainWindow, "清理已下载的更新包和完整安装包？之后需要重新下载或导入。不会删除更新记录、已安装应用或数据库备份。", "清理下载缓存", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await ExecuteAsync(async token =>
        {
            await Task.Run(() =>
            {
                var expected = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Novora", "updates"));
                if (Path.GetFullPath(cache) != expected) throw new InvalidDataException("缓存清理路径无效。");
                if (Directory.Exists(expected)) Directory.Delete(expected, true);
            }, token);
            downloaded = setupDownload = null;
            RefreshInstallAvailability();
            ShowResult("下载缓存已清理", "需要时可重新下载或导入更新包。更新记录和数据库备份已保留。", "success");
            state.ProgressText = "";
        });
    }

    internal sealed record HistoryEntry(string Heading, string Metadata, string Detail);
}
