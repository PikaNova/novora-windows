using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;

namespace Novora.ControlCenter;

public partial class MainWindow : Window
{
    private const string OverviewHost = "appassets.novora";
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private RuntimeSnapshot? snapshot;
    private bool refreshing, inspecting, readingLogs, busy;
    private int consecutiveUnhealthyRefreshes;
    private string currentPage = "overview";
    private int wizardStep;
    private string[] logLines = Array.Empty<string>();
    private string logFile = "";
    private (long Length, DateTime LastWriteUtc)? logStamp;
    private string? initialPassword;
    private readonly DispatcherTimer progressTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer longTaskTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Stopwatch operationWatch = new();
    private readonly Stopwatch longTaskWatch = new();
    private readonly Stopwatch itemWatch = new();
    private IProgress<OperationProgress> operationProgress = null!;
    private Func<Task>? retryAction;
    private string retryMessage = "", retryItem = "", activeItem = "";
    private bool progressFailed;
    private int itemTimeout;
    private readonly ControlCenterTaskState taskState = new();
    private bool initializedAndReady;
    private bool inspectionPassed;
    private bool webViewReady;
    private bool webViewInitStarted;
    private bool webViewNavigationSucceeded;
    private bool webPageReady;
    private bool webViewFailed;
    private IReadOnlyList<InspectionItem> inspectionItems = Array.Empty<InspectionItem>();
    private LogRow[] logRows = Array.Empty<LogRow>();
    private string? logNotice;
    private string? backupsFingerprint;
    private bool loadingAbout;
    private AboutSnapshot? aboutSnapshot;
    private string aboutStatus = "尚未读取版本与系统信息。";
    private readonly ControlCenterSettingsState settingsState = new();
    private readonly ControlCenterLogState logState = new();
    private readonly ControlCenterBackupState backupState = new();
    private readonly ControlCenterOperationState operationState = new();
    private readonly ControlCenterOverviewState overviewState = new();
    private readonly UpdateSessionController updates;

    private void ReportProgress(OperationProgress progress)
    {
        if (!busy) return;
        if (activeItem != progress.Item) { activeItem = progress.Item; itemWatch.Restart(); }
        itemTimeout = progress.TimeoutSeconds;
        operationState.Item = progress.Item;
        operationState.Indeterminate = progress.Total is null or <= 0;
        operationState.Progress = ControlCenterTaskState.Fraction(progress) ?? 0;
        var detail = string.IsNullOrWhiteSpace(progress.Message) ? progress.Status : progress.Message;
        UpdateLongTask(progress.Item, detail, progress.TimeoutSeconds > 0 ? progress.TimeoutSeconds : null, operationState.Indeterminate ? null : operationState.Progress);
        UpdateProgressClock();
        PublishOverviewState();
    }

    private void UpdateProgressClock()
    {
        if (busy) operationState.Detail = $"本项已等待 {(int)itemWatch.Elapsed.TotalSeconds} 秒 · 总计 {(int)operationWatch.Elapsed.TotalSeconds} 秒" +
            (itemTimeout > 0 ? $" · 本项检查上限 {itemTimeout} 秒" : " · 请等待操作结束");
        else if (inspecting) operationState.Detail = "正在读取 Windows 实际状态 · 检查上限 45 秒";
    }

    private void BeginLongTask(string phase, string detail, int? timeoutSeconds = null)
    {
        taskState.Begin(phase, detail, timeoutSeconds);
        longTaskWatch.Restart();
        LongTaskPhaseText.Text = phase;
        LongTaskDetailText.Text = detail;
        LongTaskProgressBar.IsIndeterminate = true;
        UpdateLongTaskClock();
        LongTaskOverlay.Visibility = webViewReady ? Visibility.Collapsed : Visibility.Visible;
        longTaskTimer.Start();
    }

    private void UpdateLongTask(string phase, string detail, int? timeoutSeconds = null, double? progress = null)
    {
        if (!taskState.Active) return;
        taskState.Update(phase, detail, timeoutSeconds, progress);
        LongTaskProgressBar.IsIndeterminate = progress is null;
        LongTaskPhaseText.Text = phase;
        LongTaskDetailText.Text = detail;
        if (progress is { } value)
        {
            LongTaskProgressBar.IsIndeterminate = false;
            LongTaskProgressBar.Value = Math.Clamp(value * 100, 0, 100);
        }
        UpdateLongTaskClock();
    }

    private void UpdateLongTaskClock()
    {
        if (!taskState.Active) return;
        var text = $"已等待 {(int)longTaskWatch.Elapsed.TotalSeconds} 秒";
        if (taskState.TimeoutSeconds is > 0) text += $" · 检查上限 {taskState.TimeoutSeconds} 秒";
        LongTaskElapsedText.Text = text;
        PublishOverviewState();
    }

    private void EndLongTask()
    {
        taskState.End();
        longTaskTimer.Stop();
        LongTaskOverlay.Visibility = Visibility.Collapsed;
        PublishOverviewState();
    }

    private void ReportLongTaskProgress(OperationProgress progress)
    {
        var detail = string.IsNullOrWhiteSpace(progress.Message) ? progress.Status : progress.Message;
        var fraction = ControlCenterTaskState.Fraction(progress);
        UpdateLongTask(progress.Item, detail, progress.TimeoutSeconds > 0 ? progress.TimeoutSeconds : null, fraction);
        if (inspecting)
        {
            settingsState.InspectionSummary = $"{detail} · 已等待 {progress.ElapsedSeconds} 秒";
            PublishOverviewState();
        }
    }

    private void UpdatePassiveProgress()
    {
        if (!busy && !progressFailed && !inspecting) operationState.Detail = "";
    }

    // 窄窗口只收窄导航，指标卡保持两列：MinWidth 1000 下内容列仍够放两张卡，不必改成单列拉长页面。
    private void ApplyWebLayout(bool embedded)
    {
        var fallback = !embedded && webViewFailed;
        StartupOverlay.Visibility = embedded || fallback ? Visibility.Collapsed : Visibility.Visible;
        WebViewFailurePanel.Visibility = fallback ? Visibility.Visible : Visibility.Collapsed;
        WebViewSurface.Visibility = embedded ? Visibility.Visible : Visibility.Collapsed;
        OverviewWebView.Visibility = embedded ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>1366×768 这类教学机放不下 820 高的默认窗口，按工作区收敛而不是改小 MinHeight。</summary>
    private void ClampToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(MinWidth, area.Width - 60));
        Height = Math.Min(Height, Math.Max(MinHeight, area.Height - 60));
    }

    public MainWindow(string page = "overview")
    {
        Theme.Apply(Theme.SystemPrefersDark());
        Theme.ApplyTextRendering(this);
        InitializeComponent();
        updates = new UpdateSessionController();
        operationProgress = new Progress<OperationProgress>(ReportProgress);
        updates.CanStartOperation = () => !busy && !inspecting && !refreshing && !loadingAbout;
        updates.WebStateChanged += (_, _) => PublishOverviewState();
        updates.HostService = new UpdateHostService(CanInstallUpdateAsync);
        progressTimer.Tick += (_, _) => UpdateProgressClock();
        longTaskTimer.Tick += (_, _) => UpdateLongTaskClock();
        Loaded += async (_, _) => { updates.Start(); ClampToWorkArea(); await InitializeOverviewWebViewAsync(); await LoadSettingsAsync(); ShowPage(page); await RefreshAsync(); timer.Start(); };
        timer.Tick += async (_, _) => { if (IsVisible && WindowState != WindowState.Minimized && !busy && !UpdateSessionController.OperationRunning) { Theme.Apply(Theme.SystemPrefersDark()); await RefreshAsync(); } };
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); FilterLogs(); };
        StateChanged += async (_, _) => { if (WindowState == WindowState.Minimized) timer.Stop(); else { UpdateRefreshInterval(); timer.Start(); await RefreshAsync(); } };
        Closing += (_, e) => { if (busy && !((App)Application.Current).ApplicationUpdateExitRequested) { e.Cancel = true; SetMessage("操作正在执行，请等待结果后关闭。"); } };
        Closed += (_, _) =>
        {
            timer.Stop(); searchTimer.Stop(); progressTimer.Stop(); longTaskTimer.Stop();
            updates.Dispose();
            lifetime.Cancel();
        };
    }

    private async Task<bool> CanInstallUpdateAsync()
    {
        if (!await Task.Run(Runtime.InitializationCompleted, lifetime.Token)) return false;
        var state = await Runtime.ReadAsync(lifetime.Token);
        initializedAndReady = state.Healthy && state.Service.State == "运行中" && state.Database.State == "运行中" &&
            await Task.Run(Runtime.InitializationCompleted, lifetime.Token);
        return initializedAndReady;
    }

    public void ShowPage(string page)
    {
        if (busy || UpdateSessionController.OperationRunning) { SetMessage("当前操作正在执行，请等待结束。"); Activate(); return; }
        var previousPage = currentPage;
        currentPage = page is "setup" or "settings" or "updates" or "logs" or "backups" or "about" ? page : "overview";
        UpdateRefreshInterval();
        if (webViewReady || webViewFailed) ApplyWebLayout(webViewReady);
        if (currentPage is "settings" or "setup")
        {
            if (currentPage != previousPage) wizardStep = 0;
            if (currentPage == "setup" && previousPage != "setup") _ = InspectWindowsAsync(true);
        }
        if (currentPage == "about" && previousPage != "about") _ = LoadAboutAsync();
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (IsLoaded) _ = RefreshAsync();
        PublishOverviewState();
    }

    private async Task InitializeOverviewWebViewAsync()
    {
        if (webViewInitStarted) return;
        webViewInitStarted = true;
        var webRoot = Runtime.WebRoot;
        var indexPath = Path.Combine(webRoot, "index.html");
        if (!File.Exists(indexPath)) { ShowWebViewFallback($"控制中心页面资源缺失：{indexPath}"); return; }
        try
        {
            var userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Novora", "WebView2");
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: userData);
            await OverviewWebView.EnsureCoreWebView2Async(environment);
            var core = OverviewWebView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.SetVirtualHostNameToFolderMapping(OverviewHost, webRoot, CoreWebView2HostResourceAccessKind.DenyCors);
            core.WebMessageReceived += OverviewWebMessageReceived;
            core.NavigationStarting += (_, args) =>
            {
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.Host.Equals(OverviewHost, StringComparison.OrdinalIgnoreCase))
                    args.Cancel = true;
                else
                {
                    webViewNavigationSucceeded = false;
                    webPageReady = false;
                    webViewReady = false;
                }
            };
            core.NavigationCompleted += (_, args) =>
            {
                webViewNavigationSucceeded = args.IsSuccess;
                if (args.IsSuccess) CompleteWebViewStartupIfReady();
                else ShowWebViewFallback("WebView2 overview navigation failed: " + args.WebErrorStatus);
            };
            core.Navigate($"https://{OverviewHost}/index.html");
        }
        catch (Exception exception)
        {
            ShowWebViewFallback("WebView2 overview unavailable: " + exception.Message);
        }
    }

    private void CompleteWebViewStartupIfReady()
    {
        if (!webViewNavigationSucceeded || !webPageReady || webViewFailed) return;
        webViewReady = true;
        ApplyWebLayout(true);
        LongTaskOverlay.Visibility = Visibility.Collapsed;
        PublishOverviewState();
    }

    private void ShowWebViewFallback(string reason)
    {
        ControlCenterLog.Warn(reason);
        webViewFailed = true;
        webViewReady = false;
        WebViewFailureReason.Text = reason;
        ApplyWebLayout(false);
    }

    private void OverviewWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var root = document.RootElement;
            if (!Uri.TryCreate(args.Source, UriKind.Absolute, out var source) || !source.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                !source.Host.Equals(OverviewHost, StringComparison.OrdinalIgnoreCase) || !root.TryGetProperty("type", out var type)) return;
            var messageType = type.GetString();
            if (messageType == "ready")
            {
                webPageReady = true;
                CompleteWebViewStartupIfReady();
                return;
            }
            if (messageType != "action" ||
                !root.TryGetProperty("action", out var actionValue)) return;
            var action = actionValue.GetString();
            switch (action)
            {
                case "navigate":
                    if (root.TryGetProperty("page", out var pageValue)) ShowPage(pageValue.GetString() ?? "overview");
                    break;
                case "refresh": _ = RefreshAsync(); break;
                case "start": _ = ExecuteAsync(() => RunServiceOperationAsync("start"), "服务与 HTTP 健康检查通过。", "等待管理员授权并启动服务"); break;
                case "restart": _ = ExecuteAsync(() => RunServiceOperationAsync("restart"), "服务重启与 HTTP 健康检查通过。", "等待管理员授权并重启服务"); break;
                case "stop": _ = StopServiceCommandAsync(); break;
                case "openWeb": OpenTarget($"http://127.0.0.1:{snapshot?.Port ?? 3000}"); break;
                case "copyLocal": Copy($"http://127.0.0.1:{snapshot?.Port ?? 3000}"); break;
                case "copyLan": CopyLanCommand(); break;
                case "copyDiagnosis": CopyDiagnosisCommand(); break;
                case "exportDiagnosis": _ = ExportDiagnosisCommandAsync(); break;
                case "logs": ShowPage("logs"); break;
                case "setup": ShowPage("setup"); break;
                case "settings": ShowPage("settings"); break;
                case "setupInspect": _ = InspectWindowsAsync(true); break;
                case "setupBack": WizardBackCommand(); break;
                case "setupNext": ApplyWebOptions(root); WizardNextCommand(); break;
                case "setupApply": ApplyWebOptions(root); _ = ApplySettingsCommandAsync(); break;
                case "setupCredential": CredentialCommand(); break;
                case "settingsApply": ApplyWebOptions(root); _ = ApplySettingsCommandAsync(); break;
                case "settingsReset": _ = LoadSettingsAsync(); break;
                case "logOptions": ApplyWebLogOptions(root); break;
                case "logRefresh": _ = RefreshLogsAsync(); break;
                case "logExport": _ = ExportLogCommandAsync(); break;
                case "logDiagnosticsBundle": _ = ExportDiagnosticsBundleCommandAsync(); break;
                case "logOpenFolder": OpenLogsCommand(); break;
                case "backupCreate": _ = CreateBackupCommandAsync(); break;
                case "backupValidate": _ = SelectedBackupAsync("validate-backup.ps1", "归档结构校验通过；完整可恢复性需通过实际恢复验证。"); break;
                case "backupRestore": _ = SelectedBackupAsync("restore-backup.ps1", "数据库已恢复；恢复前保护备份已保留。请检查服务健康状态。", "恢复会覆盖当前业务数据并暂停服务。系统先创建保护备份；恢复出错时数据库事务回滚。确定继续吗？"); break;
                case "backupDelete": _ = SelectedBackupAsync("remove-backup.ps1", "所选备份已删除。", "确定永久删除所选备份吗？"); break;
                case "backupOpenFolder": OpenBackupsCommand(); break;
                case "backupSelect": SelectWebBackup(root); break;
                case "aboutCopy": CopyAboutCommand(); break;
                case "updateCheck": updates.WebCheck(); break;
                case "updateDownload": updates.WebDownload(); break;
                case "updateInstall": updates.WebInstall(); break;
                case "updateCancel": updates.WebCancel(); break;
                case "updateLater": updates.WebLater(); break;
                case "updateSetup": updates.WebSetup(); break;
                case "updateImport": updates.WebImport(); break;
                case "updateHistory": updates.WebHistory(); break;
                case "componentUpdateUi": LaunchComponentUpdateUi(); break;
                case "updateClearCache": updates.WebClearCache(); break;
                case "updateTelemetry": if (root.TryGetProperty("enabled", out var enabled) && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False) updates.WebTelemetry(enabled.GetBoolean()); break;
            }
            PublishOverviewState();
        }
        catch (JsonException exception) { ControlCenterLog.Warn("Ignored malformed overview message: " + exception.Message); }
    }

    private void ApplyWebOptions(JsonElement root)
    {
        if (root.TryGetProperty("port", out var port) && port.TryGetInt32(out var portValue) && portValue is >= 1 and <= 65535)
        {
            settingsState.Port = portValue;
        }
        if (root.TryGetProperty("values", out var values) || root.TryGetProperty("options", out values))
        {
            if (values.ValueKind == JsonValueKind.Object)
                foreach (var property in values.EnumerateObject())
                    if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        SetSetting(property.Name, property.Value.GetBoolean());
        }
        if ((root.TryGetProperty("backupKeep", out var keep) || root.TryGetProperty("retention", out keep)) &&
            keep.TryGetInt32(out var keepValue) && keepValue is >= 1 and <= 365)
        {
            settingsState.Retention = keepValue;
        }
    }

    private void SetSetting(string name, bool value)
    {
        switch (name)
        {
            case "serviceAutoStart":
            case "autoStartService": settingsState.ServiceAutoStart = value; break;
            case "databaseAutoStart":
            case "autoStartDatabase": settingsState.DatabaseAutoStart = value; break;
            case "serviceAutoRestart":
            case "autoRestart": settingsState.ServiceAutoRestart = value; break;
            case "lanAccess": settingsState.LanAccess = value; break;
            case "trayStartup": settingsState.TrayStartup = value; break;
            case "desktopShortcut": settingsState.DesktopShortcut = value; break;
            case "startMenuShortcut": settingsState.StartMenuShortcut = value; break;
            case "backupDaily":
            case "dailyBackup": settingsState.DailyBackup = value; break;
        }
    }

    private void ApplyWebLogOptions(JsonElement root)
    {
        if (root.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.String)
        {
            var value = source.GetString() ?? "service";
            logState.Source = value switch { "setup" or "initialize.log" => "setup", "installer" or "installer.log" => "installer", _ => "service" };
        }
        if (root.TryGetProperty("level", out var level) && level.ValueKind == JsonValueKind.String)
            logState.Level = level.GetString() switch { "error" => "error", "warning" => "warning", _ => "all" };
        if (root.TryGetProperty("search", out var search) && search.ValueKind == JsonValueKind.String)
        {
            var value = search.GetString() ?? "";
            logState.Search = value[..Math.Min(200, value.Length)];
        }
        if (root.TryGetProperty("paused", out var paused) && paused.ValueKind is JsonValueKind.True or JsonValueKind.False)
            logState.Paused = paused.GetBoolean();
        if (root.TryGetProperty("autoScroll", out var scroll) && scroll.ValueKind is JsonValueKind.True or JsonValueKind.False)
            logState.AutoScroll = scroll.GetBoolean();
        FilterLogs();
    }

    private static string LogFileForSource(string source) => source switch
    {
        "setup" => "initialize.log",
        "installer" => "installer.log",
        _ => "novora-service.log"
    };

    private void SelectWebBackup(JsonElement root)
    {
        if (!root.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String) return;
        var requested = name.GetString();
        if (string.IsNullOrWhiteSpace(requested) || requested.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return;
        backupState.Selected = backupState.Files.Any(file => string.Equals(file.Name, requested, StringComparison.Ordinal)) ? requested : "";
        UpdateBackupActions();
    }
    private void PublishOverviewState()
    {
        if (!webViewReady || OverviewWebView.CoreWebView2 is null || snapshot is not { } next) return;
        var state = new
        {
            activePage = currentPage,
            service = next.Service.State == "未安装" ? "待初始化注册" : next.Service.State,
            database = next.Database.State == "未安装" ? "待初始化注册" : next.Database.State,
            health = next.Healthy ? "正常" : "未连接",
            lanState = next.LanAddresses.Count > 0 ? "已检测到地址" : "未检测到",
            lanAddresses = next.LanAddresses,
            port = next.Port,
            checkedAt = next.CheckedAt.ToString("HH:mm:ss"),
            healthDetail = next.HealthDetail,
            version = next.Version,
            overallState = overviewState.OverallState,
            diagnosis = overviewState.Diagnosis,
            processText = overviewState.ProcessText,
            canStart = overviewState.CanStart && !busy,
            canRestart = overviewState.CanRestart && !busy,
            canStop = overviewState.CanStop && !busy,
            canOpenWeb = overviewState.CanOpenWeb && !busy,
            busy,
            dark = Theme.IsDark,
            message = operationState.Busy ? operationState.Message : overviewState.Message,
            operation = operationState.Busy ? new { item = operationState.Item, detail = operationState.Detail, progress = operationState.Progress, failed = operationState.Failed } : null,
            task = taskState.Active ? new {
                item = taskState.Item, detail = taskState.Detail, progress = taskState.Progress,
                elapsedSeconds = (int)longTaskWatch.Elapsed.TotalSeconds, timeoutSeconds = taskState.TimeoutSeconds
            } : null,
            setup = new
            {
                step = wizardStep,
                summary = settingsState.InspectionSummary,
                count = settingsState.InspectionCount,
                inspecting,
                passed = inspectionPassed,
                items = inspectionItems.Select(item => new { title = item.Title, detail = item.Detail, status = item.Status, blocking = item.Blocking }).ToArray(),
                options = ReadWebOptions(),
                port = ReadPortInput(),
                applyResult = settingsState.ApplyResult,
                credential = string.IsNullOrEmpty(initialPassword) ? "" : "可查看初始登录凭据"
            },
            settings = new
            {
                port = ReadPortInput(),
                retention = settingsState.Retention is { } keepCount ? Math.Clamp(keepCount, 1, 365) : 14,
                values = ReadWebOptions(),
                applyResult = settingsState.ApplyResult
            },
            updates = updates.GetWebState(),
            logs = new
            {
                source = logState.Source,
                level = logState.Level,
                search = logState.Search,
                paused = logState.Paused,
                autoScroll = logState.AutoScroll,
                lines = logRows.Select(row => new { text = row.Text, level = row.Tone }).ToArray(),
                empty = logRows.Length == 0,
                hits = logState.Hits,
                notice = logState.Notice
            },
            backups = new
            {
                files = backupState.Files.Select(file => new { name = file.Name, size = file.Size, modified = file.Modified, kind = file.Kind }).ToArray(),
                selected = backupState.Selected,
                result = backupState.Result,
                canValidate = backupState.CanValidate,
                canRestore = backupState.CanRestore,
                canDelete = backupState.CanDelete
            },
            about = new
            {
                status = aboutStatus,
                productVersion = aboutSnapshot?.ProductVersion is { } productVersion ? $"v{productVersion}" : "未知",
                activeVersion = aboutSnapshot?.ActiveVersion is { } activeVersion && activeVersion != "未知" ? $"v{activeVersion}" : "未知",
                build = aboutSnapshot?.Build ?? "未知",
                buildTime = aboutSnapshot?.BuildTime ?? "未知",
                windows = aboutSnapshot?.Windows ?? "未知",
                windowsBuild = aboutSnapshot?.WindowsBuild ?? "未知",
                architecture = aboutSnapshot?.Architecture ?? "未知",
                dotnet = aboutSnapshot?.Dotnet ?? "未知",
                powerShell = aboutSnapshot?.PowerShell ?? "未知",
                node = aboutSnapshot?.Node ?? "未知",
                postgres = aboutSnapshot?.Postgres ?? "未知",
                installRoot = aboutSnapshot?.InstallRoot ?? "",
                dataRoot = aboutSnapshot?.DataRoot ?? ""
            }
        };
        OverviewWebView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "state", state }));
    }

    private int ReadPortInput() => settingsState.Port is { } value ? Math.Clamp(value, 1, 65535) : 3000;

    private Dictionary<string, bool?> ReadWebOptions() => new()
    {
        ["autoStartService"] = settingsState.ServiceAutoStart,
        ["autoStartDatabase"] = settingsState.DatabaseAutoStart,
        ["autoRestart"] = settingsState.ServiceAutoRestart,
        ["lanAccess"] = settingsState.LanAccess,
        ["trayStartup"] = settingsState.TrayStartup,
        ["desktopShortcut"] = settingsState.DesktopShortcut,
        ["startMenuShortcut"] = settingsState.StartMenuShortcut,
        ["dailyBackup"] = settingsState.DailyBackup
    };

    private void UpdateRefreshInterval()
    {
        var healthy = snapshot is { Healthy: true } && snapshot.Service.State == "运行中" && snapshot.Database.State == "运行中" && consecutiveUnhealthyRefreshes == 0;
        var interval = RefreshIntervalPolicy.Get(currentPage, healthy, consecutiveUnhealthyRefreshes);
        if (timer.Interval == interval) return;
        var restart = timer.IsEnabled && IsVisible && WindowState != WindowState.Minimized;
        if (timer.IsEnabled) timer.Stop();
        timer.Interval = interval;
        if (restart) timer.Start();
    }

    private async Task RefreshAsync(bool operationFinishing = false)
    {
        if (UpdateSessionController.OperationRunning) { SetMessage("软件更新正在执行，请等待更新结束。"); return; }
        if (refreshing || (busy && !operationFinishing) || lifetime.IsCancellationRequested) return;
        refreshing = true;
        UpdatePassiveProgress();
        try
        {
            var pageTask = currentPage == "logs" ? RefreshLogsAsync() : currentPage == "backups" ? RefreshBackupsAsync() : Task.CompletedTask;
            var next = await Runtime.ReadAsync(lifetime.Token);
            await pageTask;
            if (lifetime.IsCancellationRequested || (busy && !operationFinishing) || UpdateSessionController.OperationRunning) return;
            snapshot = next;
            var installed = next.Service.State != "未安装" && next.Database.State != "未安装";
            overviewState.PortText = $"端口 {next.Port}";
            overviewState.LanText = string.Join("\n", next.LanAddresses.Select(x => $"http://{x}:{next.Port}"));
            overviewState.CheckedText = $"上次检查：{next.CheckedAt:HH:mm:ss} · {next.HealthDetail}";
            var ready = next.Healthy && next.Service.State == "运行中" && next.Database.State == "运行中";
            consecutiveUnhealthyRefreshes = ready ? 0 : Math.Min(consecutiveUnhealthyRefreshes + 1, 4);
            // 读不到版本时也要像一条状态，而不是"v未知"这种占位。
            overviewState.VersionText = next.Version == "未知" ? (ready ? "版本待读取" : "服务未连接 · 版本待读取") : $"v{next.Version} · {(ready ? "运行中" : "未连接")}";
            // 系统标题栏接管了版本/状态展示的位置，任务栏和 Alt+Tab 里也能直接看出是哪台机器什么状态。
            var windowTitle = (next.Version == "未知" ? "Novora 控制中心" : $"Novora 控制中心 · v{next.Version}") + (ready ? " · 运行中" : " · 未连接");
            if (Title != windowTitle) Title = windowTitle;
            // Installation performs its own fresh initialization check when requested.
            initializedAndReady = ready && await Task.Run(Runtime.InitializationCompleted, lifetime.Token);
            updates.SetInstallationReady(initializedAndReady);
            overviewState.CanOpenWeb = ready;
            overviewState.CanStart = installed && !ready;
            overviewState.CanRestart = installed;
            overviewState.CanStop = ready;
            var starting = next.Service.State == "正在启动" || next.Database.State == "正在启动";
            var stopped = next.Service.State == "已停止" || next.Database.State == "已停止";
            overviewState.OverallState = ready ? "运行正常" : !installed ? "待初始化" : starting ? "正在启动" : stopped ? "服务已停止" : "健康异常";
            overviewState.ProcessText = await Task.Run(() => $"Novora PID {next.Service.ProcessId} · 运行 {Runtime.ProcessUptime(next.Service.ProcessId)}   |   PostgreSQL PID {next.Database.ProcessId} · 运行 {Runtime.ProcessUptime(next.Database.ProcessId)}", lifetime.Token);
            overviewState.Diagnosis = ready ? "本机服务和数据库健康。其他电脑访问异常时，请检查 Windows 设置中的防火墙规则及网络连接。" :
                next.Service.State == "未安装" || next.Database.State == "未安装" ? "服务尚未注册，请前往初始化；初始化会准备数据库、注册并启动服务。" :
                next.Database.State != "运行中" ? "数据库尚未运行，可尝试启动服务；首次使用请完成初始化，失败时查看初始化日志。" :
                next.Service.State != "运行中" ? "业务服务尚未运行，可尝试启动服务。" : "服务已启动但 HTTP 未就绪，请查看业务日志和端口设置。";
            PublishOverviewState();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            consecutiveUnhealthyRefreshes = Math.Min(consecutiveUnhealthyRefreshes + 1, 4);
            overviewState.Message = $"状态检查失败：{exception.Message}";
            SetMessage(overviewState.Message);
            PublishOverviewState();
        }
        finally { refreshing = false; UpdateRefreshInterval(); UpdatePassiveProgress(); }
    }

    private async Task ExecuteAsync(Func<Task> action, string message, string item = "执行操作", bool allowRetry = true)
    {
        if (UpdateSessionController.OperationRunning) { SetMessage("软件更新正在执行，请等待更新结束。"); return; }
        if (busy || inspecting || loadingAbout) { SetMessage("请等待当前操作或系统检查完成。"); return; }
        busy = true;
        BeginLongTask(item, "正在执行操作…");
        operationState.Busy = true;
        operationState.Item = item;
        operationState.Detail = "";
        operationState.Progress = 0;
        operationState.Indeterminate = true;
        operationState.Failed = false;
        UpdatePassiveProgress();
        PublishOverviewState();
        progressFailed = false;
        retryAction = allowRetry ? action : null;
        retryMessage = message; retryItem = item;
        activeItem = item; itemTimeout = 0;
        operationWatch.Restart(); itemWatch.Restart(); progressTimer.Start();
        operationState.Message = "正在执行操作…";
        overviewState.Message = operationState.Message;
        SetMessage(overviewState.Message);
        UpdateProgressClock();
        try
        {
            await action();
            operationState.Message = message;
            overviewState.Message = operationState.Message;
            SetMessage(overviewState.Message);
            operationState.Indeterminate = false;
            operationState.Progress = 1;
        }
        catch (Exception exception)
        {
            progressFailed = true;
            operationState.Failed = true;
            var error = exception is System.ComponentModel.Win32Exception { NativeErrorCode: 1223 } ? "已取消管理员授权，尚未执行此次操作。" : exception.Message;
            operationState.Message = "操作未完成：" + (error.Length > 220 ? error[..220] + "… 请查看详细结果或日志。" : error);
            operationState.Item = "操作未完成 · " + activeItem;
            operationState.Detail = error.Length > 360 ? error[..360] + "… 请查看页面结果或日志。" : error;
            overviewState.Message = operationState.Message;
            SetMessage(overviewState.Message);
            operationState.Indeterminate = false;
            operationState.Progress = 0;
        }
        finally
        {
            progressTimer.Stop();
            UpdateLongTask("正在刷新最终状态", "正在读取服务、数据库与健康检查结果…");
            try { await RefreshAsync(operationFinishing: true); }
            finally
            {
                busy = false; operationState.Busy = false;
                EndLongTask();
                UpdatePassiveProgress();
                PublishOverviewState();
            }
        }
    }

    private async Task ExportDiagnosisCommandAsync()
    {
        var dialog = new SaveFileDialog { FileName = $"novora-diagnosis-{DateTime.Now:yyyyMMdd-HHmmss}.txt", Filter = "文本文件|*.txt" };
        if (dialog.ShowDialog(this) != true) return;
        var summary = $"Novora {overviewState.VersionText} · {overviewState.CheckedText}\n服务：{(snapshot?.Service.State == "未安装" ? "待初始化注册" : snapshot?.Service.State ?? "未知")} · 数据库：{(snapshot?.Database.State == "未安装" ? "待初始化注册" : snapshot?.Database.State ?? "未知")}\n{overviewState.PortText}\n{overviewState.Diagnosis}\n当前操作：{activeItem}\n安装目录：{Runtime.Root}\n日志目录：{Path.Combine(Runtime.Data, "logs")}\n此摘要不包含配置文件、凭据、学校业务数据或完整日志。";
        try { await File.WriteAllTextAsync(dialog.FileName, summary, lifetime.Token); SetMessage("诊断摘要已导出。"); }
        catch (Exception exception) { SetMessage("导出失败：" + exception.Message); }
    }

    private async Task LoadSettingsAsync()
    {
        try
        {
            settingsState.Port = await Task.Run(Runtime.ReadPort, lifetime.Token);
            var path = Path.Combine(Runtime.Data, "config", "windows-initialized.json");
            if (File.Exists(path))
            {
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, lifetime.Token));
                var s = document.RootElement.GetProperty("settings");
                foreach (var property in s.EnumerateObject())
                    if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        SetSetting(property.Name, property.Value.GetBoolean());
                if (s.TryGetProperty("backupKeep", out var keep) && keep.TryGetInt32(out var count) && count is >= 1 and <= 365)
                    settingsState.Retention = count;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            settingsState.Reset();
            SetMessage($"读取已保存设置失败：{exception.Message}");
        }
    }

    private async Task LoadAboutAsync()
    {
        if (loadingAbout || busy || inspecting) return;
        loadingAbout = true;
        BeginLongTask("正在读取版本与系统信息", "正在读取 Windows、运行库和安装版本…");
        aboutStatus = "正在读取版本与系统信息…";
        try
        {
            var info = await Runtime.ReadAboutAsync(lifetime.Token);
            if (currentPage != "about") return;
            aboutSnapshot = info;
            aboutStatus = "信息读取完成。";
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { aboutStatus = "读取部分信息失败：" + exception.Message; }
        finally { loadingAbout = false; EndLongTask(); }
    }

    private async Task InspectWindowsAsync(bool readBack)
    {
        if (currentPage != "setup") return;
        if (UpdateSessionController.OperationRunning) { SetMessage("软件更新正在执行，请等待更新结束。"); return; }
        if (inspecting || busy || loadingAbout || lifetime.IsCancellationRequested) return;
        inspecting = true;
        BeginLongTask("正在检查 Windows 环境", "正在启动系统检查脚本…", 45);
        inspectionPassed = false;
        inspectionItems = Array.Empty<InspectionItem>();
        settingsState.InspectionCount = "";
        UpdatePassiveProgress();
        if (readBack)
        {
            settingsState.Reset();
        }
        settingsState.InspectionSummary = "正在检查运行文件、服务与系统配置，最多等待 45 秒…";
        PublishOverviewState();
        try
        {
            var state = await WindowsManagement.InspectAsync(lifetime.Token, new Progress<OperationProgress>(ReportLongTaskProgress));
            if (lifetime.IsCancellationRequested || currentPage != "setup") return;
            var inspection = InspectionResult.From(state);
            inspectionItems = inspection.Items.OrderBy(Severity).ToList();
            ApplyInspectionFilter();
            settingsState.InspectionSummary = inspection.Summary;
            inspectionPassed = inspection.CanContinue;
            if (readBack)
            {
                settingsState.ServiceAutoStart = StartMode(state, "service");
                settingsState.DatabaseAutoStart = StartMode(state, "database");
                if (currentPage == "setup" && !state.GetProperty("initialized").GetBoolean())
                {
                    settingsState.ServiceAutoStart = true;
                    settingsState.DatabaseAutoStart = true;
                }
                settingsState.ServiceAutoRestart = state.GetProperty("service").GetProperty("recovery").GetString() switch { "已启用" => true, "未启用" => false, _ => null };
                if (currentPage == "setup" && state.GetProperty("service").GetProperty("state").GetString() == "未安装")
                    settingsState.ServiceAutoRestart = true;
                settingsState.LanAccess = state.GetProperty("lanAccess").ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
                settingsState.TrayStartup = state.GetProperty("trayStartup").GetBoolean();
                settingsState.DesktopShortcut = state.GetProperty("desktopShortcut").GetBoolean();
                settingsState.StartMenuShortcut = state.GetProperty("startMenuShortcut").GetBoolean();
                settingsState.DailyBackup = state.GetProperty("backupDaily").ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
                settingsState.Port = await Task.Run(Runtime.ReadPort, lifetime.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { settingsState.InspectionSummary = "检查未完成：" + exception.Message + " 请点击重新检查系统。"; }
        finally
        {
            inspecting = false;
            EndLongTask();
            UpdatePassiveProgress();
            PublishOverviewState();
        }
    }

    private static bool? StartMode(JsonElement state, string service) => state.GetProperty(service).GetProperty("startMode").GetString() switch { "Auto" => true, "Manual" or "Disabled" => false, _ => null };

    /// <summary>0 阻断、1 需处理、2 待准备、3 通过；列表按严重程度排序，通过项排在最后。</summary>
    private static int Severity(InspectionItem item) => item.Blocking ? 0 : item.Status switch
    {
        "正常" => 3,
        "需要处理" or "未能读取" => 1,
        _ => 2
    };

    private void ApplyInspectionFilter()
    {
        if (inspectionItems.Count == 0) return;
        var needs = inspectionItems.Count(x => Severity(x) <= 1);
        var pending = inspectionItems.Count(x => Severity(x) == 2);
        var passed = inspectionItems.Count - needs - pending;
        settingsState.InspectionCount = $"共 {inspectionItems.Count} 项 · 需处理 {needs} · 待准备 {pending} · 通过 {passed}";
    }

    private WindowsOptions? ReadOptions()
    {
        if (UpdateSessionController.OperationRunning) { SetMessage("软件更新正在执行，请等待更新结束。"); return null; }
        if (inspecting) { SetMessage("请等待系统检查完成。"); return null; }
        if (currentPage == "setup" && !inspectionPassed) { SetMessage("请先完成环境检查并处理阻断项目。"); return null; }
        if (settingsState.Port is not { } port || port is < 1 or > 65535)
        { SetMessage("端口必须为 1–65535。"); return null; }
        if (settingsState.Retention is not { } keep || keep is < 1 or > 365)
        { SetMessage("备份保留份数必须为 1–365。"); return null; }
        if (!settingsState.HasCompleteOptions)
        { SetMessage("部分选项未能读取，请明确勾选或取消，或前往初始化检查系统后再应用。"); return null; }
        return new(settingsState.ServiceAutoStart == true, settingsState.DatabaseAutoStart == true, settingsState.ServiceAutoRestart == true,
            settingsState.LanAccess == true, port, settingsState.TrayStartup == true, settingsState.DesktopShortcut == true,
            settingsState.StartMenuShortcut == true, settingsState.DailyBackup == true, keep);
    }

    private void WizardBack_Click(object sender, RoutedEventArgs e) => WizardBackCommand();
    private void WizardBackCommand() { if (busy) return; wizardStep = Math.Max(0, wizardStep - 1); PublishOverviewState(); }
    private void WizardNext_Click(object sender, RoutedEventArgs e) => WizardNextCommand();
    private void WizardNextCommand()
    {
        if (busy || inspecting) { SetMessage("请等待当前操作或系统检查完成。"); return; }
        if (!inspectionPassed) { SetMessage("请先完成环境检查并处理阻断项目。"); return; }
        if (wizardStep == 1)
        {
            var o = ReadOptions();
            if (o is null) return;
        }
        wizardStep = Math.Min(2, wizardStep + 1);
        PublishOverviewState();
    }

    private async Task ApplySettingsCommandAsync()
    {
        var options = ReadOptions();
        if (options is null) return;
        if (busy || inspecting || loadingAbout) return;
        initialPassword = null;
        settingsState.ApplyResult = "";
        var initializing = currentPage == "setup";
        await ExecuteAsync(async () =>
        {
            try
            {
                var result = await WindowsManagement.ApplyAsync(options, lifetime.Token, operationProgress);
                settingsState.ApplyResult = (result.Success ? "设置已完成\n\n" : "部分设置需要处理\n\n") + result.Detail;
                if (!result.Success) throw new InvalidOperationException(result.Detail);
                initialPassword = result.InitialPassword;
            }
            catch (Exception exception) { settingsState.ApplyResult = "设置未完成：\n" + exception.Message; throw; }
            finally { PublishOverviewState(); }
        }, "设置操作已结束，请查看逐项结果。", "等待管理员授权并应用 Windows 设置");
        if (initializing && !progressFailed) wizardStep = 3;
        PublishOverviewState();
    }

    private void CredentialCommand()
    {
        if (string.IsNullOrEmpty(initialPassword)) return;
        var password = initialPassword;
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "初始账号：admin\n首次登录后请修改密码并保存恢复密钥。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) });
        var masked = new PasswordBox { Password = initialPassword, IsEnabled = false, Height = 34, HorizontalContentAlignment = HorizontalAlignment.Left };
        var revealed = new TextBox { Text = initialPassword, IsReadOnly = true, Height = 34, Visibility = Visibility.Collapsed,
            TextWrapping = TextWrapping.NoWrap, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        System.Windows.Automation.AutomationProperties.SetName(revealed, "初始密码");
        panel.Children.Add(masked); panel.Children.Add(revealed);
        var reveal = new CheckBox { Content = "显示密码", Margin = new Thickness(0, 12, 0, 12) };
        reveal.Checked += (_, _) => { masked.Visibility = Visibility.Collapsed; revealed.Visibility = Visibility.Visible; };
        reveal.Unchecked += (_, _) => { masked.Visibility = Visibility.Visible; revealed.Visibility = Visibility.Collapsed; };
        panel.Children.Add(reveal);
        var copy = new Button { Content = "复制密码", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
        var status = new TextBlock { Foreground = Brushes.SeaGreen, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(password); status.Text = "已复制密码本身。"; }
            catch (Exception error) { status.Text = "复制失败：" + error.Message; }
        };
        panel.Children.Add(copy); panel.Children.Add(status);
        var dialog = new Window { Owner = this, Title = "Novora · 初始登录凭据", Content = panel, Width = 460, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        Theme.ApplyTextRendering(dialog);
        var close = new Button { Content = "关闭", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => dialog.Close(); panel.Children.Add(close);
        dialog.Closed += (_, _) => { masked.Clear(); revealed.Clear(); };
        dialog.ShowDialog();
    }

    private async Task RefreshLogsAsync()
    {
        if (readingLogs || logState.Paused || lifetime.IsCancellationRequested) return;
        var file = LogFileForSource(logState.Source);
        readingLogs = true;
        try
        {
            var path = Path.Combine(Runtime.Data, "logs", file);
            var stamp = Runtime.ReadFileStamp(path);
            if (file == logFile && stamp == logStamp) return;
            var lines = await Task.Run(() => Runtime.ReadLogTail(path), lifetime.Token);
            if (LogFileForSource(logState.Source) != file) return;
            logFile = file; logStamp = stamp; logLines = lines; logNotice = null; FilterLogs();
        }
        catch (OperationCanceledException) { }
        catch (FileNotFoundException) { logFile = file; logStamp = null; logLines = Array.Empty<string>(); logNotice = "尚未生成此日志。"; FilterLogs(); }
        catch (DirectoryNotFoundException) { logStamp = null; logLines = Array.Empty<string>(); logNotice = "尚未生成日志目录。"; FilterLogs(); }
        catch (Exception exception) { SetMessage($"读取日志失败：{exception.Message}"); }
        finally { readingLogs = false; }
    }

    private void FilterLogs()
    {
        var query = logState.Search.Trim();
        var level = logState.Level;
        logRows = logLines
            .Where(line => (query.Length == 0 || line.Contains(query, StringComparison.OrdinalIgnoreCase)) &&
                (level == "all" || (level == "error" ? IsErrorLine(line) : IsWarningLine(line))))
            .Select(line => new LogRow(line, IsErrorLine(line) ? "error" : IsWarningLine(line) ? "warn" : "info"))
            .ToArray();
        logState.Hits = $"命中 {logRows.Length} / {logLines.Length} 行 · {logFile}";
        logState.Notice = logRows.Length == 0 ? logNotice ?? "当前筛选条件下没有匹配的日志行。" : "";
    }

    private static bool IsErrorLine(string line) => line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("fail", StringComparison.OrdinalIgnoreCase) || line.Contains("错误") || line.Contains("失败");

    private static bool IsWarningLine(string line) => line.Contains("warn", StringComparison.OrdinalIgnoreCase) || line.Contains("警告");

    private async Task ExportLogCommandAsync()
    {
        var dialog = new SaveFileDialog { FileName = $"novora-log-{DateTime.Now:yyyyMMdd-HHmmss}.txt", Filter = "文本文件|*.txt" };
        if (dialog.ShowDialog(this) != true) return;
        var text = $"Novora 日志快照 · {logFile} · {DateTimeOffset.Now:O}{Environment.NewLine}" + string.Join(Environment.NewLine, logRows.Select(x => x.Text));
        await ExecuteAsync(() => File.WriteAllTextAsync(dialog.FileName, text, new System.Text.UTF8Encoding(true), lifetime.Token), "日志快照已导出。", "导出当前日志筛选结果");
    }

    private async Task ExportDiagnosticsBundleCommandAsync()
    {
        var dialog = new SaveFileDialog
        {
            FileName = $"novora-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
            Filter = "Novora 诊断包|*.zip",
            DefaultExt = ".zip",
            AddExtension = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        var consent = MessageBox.Show(this,
            "诊断包会包含近期 Novora 日志、安装与更新状态、Windows 服务和 Novora 进程信息。不会收集 .env、数据库文件或备份；日志中的常见密码、令牌和连接串会先脱敏；日志也可能包含请求/业务错误内容，分享前请检查。包内仍可能包含 Windows 用户名和本机路径。继续生成？",
            "收集 Novora 诊断包", MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (consent != MessageBoxResult.Yes) return;
        try
        {
            await ExecuteAsync(() => DiagnosticsBundleBuilder.CreateAsync(dialog.FileName, lifetime.Token),
                "诊断包已导出。", "收集 Windows 诊断信息");
        }
        catch (Exception exception) { SetMessage("诊断包导出失败：" + exception.Message); }
    }
    private async Task RefreshBackupsAsync()
    {
        var (files, fingerprint) = await Task.Run(Runtime.ReadBackupsSnapshot, lifetime.Token);
        if (fingerprint == backupsFingerprint) { UpdateBackupActions(); return; }
        backupsFingerprint = fingerprint;
        backupState.Files = files;
        backupState.Selected = files.Any(x => x.Name == backupState.Selected) ? backupState.Selected : "";
        UpdateBackupActions();
    }

    private void UpdateBackupActions()
    {
        var hasSelection = backupState.Files.Any(file => file.Name == backupState.Selected);
        backupState.CanValidate = backupState.CanRestore = backupState.CanDelete = hasSelection;
    }

    private async Task CreateBackupCommandAsync()
    {
        var keep = settingsState.Retention is { } value && value is >= 1 and <= 365 ? value : 14;
        await ExecuteAsync(() => RunBackupOperationAsync("backup.ps1", keep: keep), "备份已完成。", "等待管理员授权并创建备份");
    }
    private async Task SelectedBackupAsync(string script, string message, string? confirmation = null)
    {
        var file = backupState.Files.FirstOrDefault(item => item.Name == backupState.Selected);
        if (file is null) { SetMessage("请先选择一份备份。"); return; }
        if (confirmation is not null && MessageBox.Show($"{confirmation}\n\n{file.Name}", "Novora", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await ExecuteAsync(() => RunBackupOperationAsync(script, file.Name), message, "等待管理员授权 · " + (script == "restore-backup.ps1" ? "恢复所选备份" : script == "remove-backup.ps1" ? "删除所选备份" : "校验所选备份"), allowRetry: script == "validate-backup.ps1");
    }
    private async Task RunBackupOperationAsync(string script, string? name = null, int keep = 14)
    {
        backupState.Result = "正在执行…";
        try
        {
            backupState.Result = await WindowsManagement.RunBackupScriptAsync(script, name, keep, operationProgress, lifetime.Token);
            backupsFingerprint = null;
        }
        catch (Exception exception)
        {
            backupState.Result = "操作未完成：\n" + exception.Message;
            throw;
        }
    }
    private void ExitDiagnostic_Click(object sender, RoutedEventArgs e) => Close();
    private Task RunServiceOperationAsync(string action)
    {
        if (snapshot?.Service.State == "未安装" || snapshot?.Database.State == "未安装")
            throw new InvalidOperationException("服务尚未注册，请先前往初始化完成配置与注册。");
        return Runtime.RunElevatedAsync(
            $"& {Runtime.Quote(Path.Combine(Runtime.Root, "service-operation.ps1"))} -Action {Runtime.Quote(action)} -InstallRoot {Runtime.Quote(Runtime.Root)} -Port {snapshot?.Port ?? Runtime.ReadPort()}", lifetime.Token, operationProgress);
    }
    private async Task StopServiceCommandAsync()
    {
        if (MessageBox.Show("确定停止 Novora 服务吗？局域网访问将暂时不可用。", "Novora", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            await ExecuteAsync(() => RunServiceOperationAsync("stop"), "服务已停止。", "等待管理员授权并停止服务");
    }
    private void LaunchComponentUpdateUi()
    {
        var updaterPath = Path.Combine(Runtime.Root, "updater", "NovoraUpdater.exe");
        if (!File.Exists(updaterPath))
        {
            SetMessage("无法打开组件更新：安装目录中未找到 Updater 窗口程序。");
            return;
        }

        try
        {
            var process = Process.Start(new ProcessStartInfo
            {
                FileName = updaterPath,
                Arguments = $"--component-ui --parent-pid {Environment.ProcessId}",
                WorkingDirectory = Path.GetDirectoryName(updaterPath)!,
                UseShellExecute = false
            });
            if (process is null) SetMessage("无法打开组件更新窗口。");
        }
        catch (Exception exception)
        {
            SetMessage($"无法打开组件更新：{exception.Message}");
        }
    }

    private void SetMessage(string message)
    {
        overviewState.Message = message;
        PublishOverviewState();
    }

    private void Copy(string text) { try { Clipboard.SetText(text); SetMessage("已复制。"); } catch (Exception exception) { SetMessage($"复制失败：{exception.Message}"); } }
    private void CopyLanCommand() { if (snapshot is null || snapshot.LanAddresses.Count == 0) { SetMessage("尚未检测到局域网地址。"); return; } Copy(string.Join(", ", snapshot.LanAddresses)); }
    private void CopyDiagnosisCommand() => Copy($"Novora {snapshot?.Version ?? "未知"}\n检查时间：{snapshot?.CheckedAt:HH:mm:ss}\n服务：{snapshot?.Service.State ?? "未知"} · 数据库：{snapshot?.Database.State ?? "未知"}\n{operationState.Item}\n端口：{snapshot?.Port}\n局域网地址：{string.Join(", ", snapshot?.LanAddresses ?? Array.Empty<string>())}\n{snapshot?.HealthDetail ?? "尚未读取状态"}\n安装目录：{Runtime.Root}\n数据目录：{Runtime.Data}");
    private void CopyAboutCommand()
    {
        if (aboutSnapshot is null) { SetMessage("版本信息尚未读取完成。"); return; }
        var info = aboutSnapshot;
        Copy($"Novora\n产品版本：{info.ProductVersion}\n当前活动版本：{info.ActiveVersion}\n构建版本：{info.Build}\n构建时间：{info.BuildTime}\n更新通道：稳定版\n系统：{info.Windows}\nWindows Build：{info.WindowsBuild}\n架构：{info.Architecture}\n.NET：{info.Dotnet}\nPowerShell：{info.PowerShell}\nNode.js：{info.Node}\nPostgreSQL：{info.Postgres}\n安装目录：{info.InstallRoot}\n数据目录：{info.DataRoot}");
    }
    private void LogsFolder_Click(object sender, RoutedEventArgs e) => OpenLogsCommand();
    private void OpenLogsCommand() => OpenTarget(Path.Combine(Runtime.Data, "logs"));
    private void OpenBackupsCommand() => OpenTarget(Path.Combine(Runtime.Data, "backups"));
    private void OpenTarget(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); return; }
        catch (Exception exception)
        {
            // A URL can fail here when this process runs in a token with no default-browser
            // association (elevated or non-interactive); retry with a known browser. Folder
            // opens keep the original message rather than launching a browser.
            if (target.StartsWith("http", StringComparison.OrdinalIgnoreCase) && TryOpenWithKnownBrowser(target)) return;
            SetMessage($"无法打开：{exception.Message}");
        }
    }

    private static bool TryOpenWithKnownBrowser(string url)
    {
        foreach (var exe in new[] { "msedge.exe", "chrome.exe" })
        {
            var path = ReadAppPath(exe);
            if (path is null || !File.Exists(path)) continue;
            try { Process.Start(new ProcessStartInfo(path, $"\"{url}\"") { UseShellExecute = false }); return true; }
            catch { /* try the next browser */ }
        }
        return false;
    }

    private static string? ReadAppPath(string exe)
    {
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = root.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\App Paths\{exe}");
                if (key?.GetValue(null) is string value)
                {
                    value = value.Trim().Trim('"');
                    if (value.Length > 0) return value;
                }
            }
            catch (Exception exception) when (exception is System.Security.SecurityException or ArgumentException) { }
        }
        return null;
    }
}
