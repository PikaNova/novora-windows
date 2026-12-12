using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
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
    private readonly Stopwatch operationWatch = new();
    private readonly Stopwatch itemWatch = new();
    private IProgress<OperationProgress> operationProgress = null!;
    private Func<Task>? retryAction;
    private string retryMessage = "", retryItem = "", activeItem = "";
    private bool progressFailed;
    private int itemTimeout;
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

    private void ReportProgress(OperationProgress progress)
    {
        if (!busy) return;
        if (activeItem != progress.Item) { activeItem = progress.Item; itemWatch.Restart(); }
        itemTimeout = progress.TimeoutSeconds;
        OperationItem.Text = progress.Item;
        OperationBar.IsIndeterminate = progress.Total is null or <= 0;
        if (progress.Total is > 0) { OperationBar.Maximum = progress.Total.Value; OperationBar.Value = Math.Clamp(progress.Current, 0, progress.Total.Value); }
        UpdateProgressClock();
    }

    private void UpdateProgressClock()
    {
        if (busy) OperationDetail.Text = $"本项已等待 {(int)itemWatch.Elapsed.TotalSeconds} 秒 · 总计 {(int)operationWatch.Elapsed.TotalSeconds} 秒" +
            (itemTimeout > 0 ? $" · 本项检查上限 {itemTimeout} 秒" : " · 请等待操作结束");
        else if (inspecting) OperationDetail.Text = "正在读取 Windows 实际状态 · 检查上限 45 秒";
    }

    private void UpdatePassiveProgress()
    {
        var waiting = !busy && (refreshing || inspecting);
        PassiveWait.Visibility = waiting ? Visibility.Visible : Visibility.Hidden;
        PassiveBar.IsIndeterminate = waiting;
        if (waiting)
            PassiveItem.Text = inspecting ? "检查服务、防火墙、入口 · 上限 45 秒" : currentPage == "logs" ? "读取日志与运行状态" : currentPage == "backups" ? "读取备份列表与运行状态" : "检查服务与 HTTP · 上限 3 秒";
        if (!busy && !progressFailed) OperationPanel.Visibility = Visibility.Collapsed;
    }

    private static string StateTone(string state) => state switch
    {
        "运行中" => "Success",
        "未安装" or "正在启动" => "Warning",
        "已停止" => "Danger",
        _ => "TextSecondary"
    };

    private void Tone(TextBlock target, string tone) => target.Foreground = (Brush)FindResource(tone);
    private void ToneDots(System.Windows.Shapes.Shape target, string tone) => target.Fill = (Brush)FindResource(tone);

    // 首帧之前用骨架条占位，避免四张卡同时显示"—"看起来像数据丢了；只收起一次，不做来回闪烁。
    private bool overviewLoaded;
    private void HideOverviewSkeleton()
    {
        if (overviewLoaded) return;
        overviewLoaded = true;
        ServiceSkeleton.Visibility = DatabaseSkeleton.Visibility = HealthSkeleton.Visibility = LanSkeleton.Visibility = ProcessSkeleton.Visibility = Visibility.Collapsed;
    }

    // 窄窗口只收窄导航，指标卡保持两列：MinWidth 1000 下内容列仍够放两张卡，不必改成单列拉长页面。
    private void UpdateResponsive()
    {
        SidePanel.Width = ActualWidth < 1120 ? 168 : 208;
    }

    private void ApplyWebLayout(bool embedded)
    {
        var fallback = !embedded && webViewFailed;
        HeaderRow.Height = new GridLength(0);
        ContentRow.Height = new GridLength(1, GridUnitType.Star);
        StartupOverlay.Visibility = embedded || fallback ? Visibility.Collapsed : Visibility.Visible;
        WebViewFailurePanel.Visibility = fallback ? Visibility.Visible : Visibility.Collapsed;
        LegacyHeader.Visibility = Visibility.Collapsed;
        LegacyContent.Visibility = embedded ? Visibility.Visible : Visibility.Collapsed;
        SidePanel.Visibility = Visibility.Collapsed;
        LegacyStatusBar.Visibility = Visibility.Collapsed;
        OperationPanel.Visibility = embedded ? Visibility.Collapsed : OperationPanel.Visibility;
        LegacyContent.SetValue(Grid.RowSpanProperty, 2);
        PageHostLayout.SetValue(Grid.ColumnProperty, 0);
        PageHostLayout.SetValue(Grid.ColumnSpanProperty, 2);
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
        operationProgress = new Progress<OperationProgress>(ReportProgress);
        UpdatesPanel.CanStartOperation = () => !busy && !inspecting && !refreshing;
        UpdatesPanel.WebStateChanged += (_, _) => PublishOverviewState();
        UpdatesPanel.CanInstallUpdateAsync = async () =>
        {
            if (!await Task.Run(Runtime.InitializationCompleted, lifetime.Token)) return false;
            var state = await Runtime.ReadAsync(lifetime.Token);
            initializedAndReady = state.Healthy && state.Service.State == "运行中" && state.Database.State == "运行中" &&
                await Task.Run(Runtime.InitializationCompleted, lifetime.Token);
            return initializedAndReady;
        };
        UpdatesPanel.HostService = new UpdateHostService(() => UpdatesPanel.CanInstallUpdateAsync?.Invoke() ?? Task.FromResult(false));
        progressTimer.Tick += (_, _) => UpdateProgressClock();
        Loaded += async (_, _) => { ClampToWorkArea(); UpdateResponsive(); await InitializeOverviewWebViewAsync(); await LoadSettingsAsync(); ShowPage(page); await RefreshAsync(); timer.Start(); };
        SizeChanged += (_, _) => UpdateResponsive();
        timer.Tick += async (_, _) => { if (IsVisible && WindowState != WindowState.Minimized && !busy && !UpdatesView.OperationRunning) { Theme.Apply(Theme.SystemPrefersDark()); await RefreshAsync(); } };
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); FilterLogs(); };
        StateChanged += async (_, _) => { if (WindowState == WindowState.Minimized) timer.Stop(); else { UpdateRefreshInterval(); timer.Start(); await RefreshAsync(); } };
        Closing += (_, e) => { if (busy && !((App)Application.Current).ApplicationUpdateExitRequested) { e.Cancel = true; MessageText.Text = "操作正在执行，请等待结果后关闭。"; } };
        Closed += (_, _) =>
        {
            timer.Stop(); searchTimer.Stop(); progressTimer.Stop();
            lifetime.Cancel();
        };
    }

    public void ShowPage(string page)
    {
        if (busy || UpdatesView.OperationRunning) { MessageText.Text = "当前操作正在执行，请等待结束。"; Activate(); return; }
        var previousPage = currentPage;
        currentPage = page is "setup" or "settings" or "updates" or "logs" or "backups" or "about" ? page : "overview";
        UpdateRefreshInterval();
        if (webViewReady || webViewFailed) ApplyWebLayout(webViewReady);
        if (webViewReady || webViewFailed) ShowDiagnosticPage();
        Mark.SetSelected(NavOverview, currentPage == "overview");
        Mark.SetSelected(NavSetup, currentPage == "setup");
        Mark.SetSelected(NavSettings, currentPage == "settings");
        Mark.SetSelected(NavUpdates, currentPage == "updates");
        Mark.SetSelected(NavLogs, currentPage == "logs");
        Mark.SetSelected(NavBackups, currentPage == "backups");
        Mark.SetSelected(NavAbout, currentPage == "about");
        if (currentPage is "settings" or "setup")
        {
            if (currentPage != previousPage) wizardStep = 0;
            RenderWizard();
            if (currentPage == "setup" && previousPage != "setup") _ = InspectWindowsAsync(true);
        }
        if (currentPage == "about" && previousPage != "about") _ = LoadAboutAsync();
        if (SystemParameters.ClientAreaAnimation)
            PageHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0.85, 1, TimeSpan.FromMilliseconds(120)));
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
        var webRoot = Path.Combine(Runtime.Root, "Web");
        var indexPath = Path.Combine(webRoot, "index.html");
        if (!File.Exists(indexPath)) { ShowWebViewFallback("WebView2 assets are missing."); return; }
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
        ShowDiagnosticPage();
        PublishOverviewState();
    }

    private void ShowWebViewFallback(string reason)
    {
        ControlCenterLog.Warn(reason);
        webViewFailed = true;
        webViewReady = false;
        WebViewFailureReason.Text = reason;
        ApplyWebLayout(false);
        ShowDiagnosticPage();
    }

    private void ShowDiagnosticPage()
    {
        OverviewPage.Visibility = Visibility.Collapsed;
        SettingsPage.Visibility = Visibility.Collapsed;
        UpdatesPage.Visibility = Visibility.Collapsed;
        LogsPage.Visibility = Visibility.Collapsed;
        BackupsPage.Visibility = Visibility.Collapsed;
        AboutPage.Visibility = Visibility.Collapsed;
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
                case "stop": Stop_Click(this, new RoutedEventArgs()); break;
                case "openWeb": OpenTarget($"http://127.0.0.1:{snapshot?.Port ?? 3000}"); break;
                case "copyLocal": Copy($"http://127.0.0.1:{snapshot?.Port ?? 3000}"); break;
                case "copyLan": CopyLan_Click(this, new RoutedEventArgs()); break;
                case "copyDiagnosis": CopyDiagnosis_Click(this, new RoutedEventArgs()); break;
                case "exportDiagnosis": ExportDiagnosis_Click(this, new RoutedEventArgs()); break;
                case "logs": ShowPage("logs"); break;
                case "setup": ShowPage("setup"); break;
                case "settings": ShowPage("settings"); break;
                case "setupInspect": _ = InspectWindowsAsync(true); break;
                case "setupBack": WizardBack_Click(this, new RoutedEventArgs()); break;
                case "setupNext": ApplyWebOptions(root); WizardNext_Click(this, new RoutedEventArgs()); break;
                case "setupApply": ApplyWebOptions(root); Apply_Click(this, new RoutedEventArgs()); break;
                case "setupCredential": Credential_Click(this, new RoutedEventArgs()); break;
                case "settingsApply": ApplyWebOptions(root); Apply_Click(this, new RoutedEventArgs()); break;
                case "settingsReset": _ = LoadSettingsAsync(); break;
                case "logOptions": ApplyWebLogOptions(root); break;
                case "logRefresh": _ = RefreshLogsAsync(); break;
                case "logExport": ExportLog_Click(this, new RoutedEventArgs()); break;
                case "logOpenFolder": LogsFolder_Click(this, new RoutedEventArgs()); break;
                case "backupCreate": Backup_Click(this, new RoutedEventArgs()); break;
                case "backupValidate": ValidateBackup_Click(this, new RoutedEventArgs()); break;
                case "backupRestore": RestoreBackup_Click(this, new RoutedEventArgs()); break;
                case "backupDelete": DeleteBackup_Click(this, new RoutedEventArgs()); break;
                case "backupOpenFolder": BackupsFolder_Click(this, new RoutedEventArgs()); break;
                case "backupSelect": SelectWebBackup(root); break;
                case "aboutCopy": CopyAbout_Click(this, new RoutedEventArgs()); break;
                case "updateCheck": UpdatesPanel.WebCheck(); break;
                case "updateDownload": UpdatesPanel.WebDownload(); break;
                case "updateInstall": UpdatesPanel.WebInstall(); break;
                case "updateCancel": UpdatesPanel.WebCancel(); break;
                case "updateLater": UpdatesPanel.WebLater(); break;
                case "updateSetup": UpdatesPanel.WebSetup(); break;
                case "updateImport": UpdatesPanel.WebImport(); break;
                case "updateHistory": UpdatesPanel.WebHistory(); break;
                case "updateClearCache": UpdatesPanel.WebClearCache(); break;
                case "updateTelemetry": if (root.TryGetProperty("enabled", out var enabled) && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False) UpdatesPanel.WebTelemetry(enabled.GetBoolean()); break;
            }
            PublishOverviewState();
        }
        catch (JsonException exception) { ControlCenterLog.Warn("Ignored malformed overview message: " + exception.Message); }
    }

    private void ApplyWebOptions(JsonElement root)
    {
        if (root.TryGetProperty("port", out var port) && port.TryGetInt32(out var portValue) && portValue is >= 1 and <= 65535)
            PortInput.Text = portValue.ToString();
        if (!root.TryGetProperty("values", out var values) && !root.TryGetProperty("options", out values)) return;
        if (values.ValueKind != JsonValueKind.Object) return;
        var controls = new Dictionary<string, CheckBox>(StringComparer.Ordinal)
        {
            ["serviceAutoStart"] = ServiceAuto, ["autoStartService"] = ServiceAuto,
            ["databaseAutoStart"] = DatabaseAuto, ["autoStartDatabase"] = DatabaseAuto,
            ["serviceAutoRestart"] = AutoRestart, ["autoRestart"] = AutoRestart,
            ["lanAccess"] = LanAccess, ["trayStartup"] = TrayStartup,
            ["desktopShortcut"] = DesktopShortcut, ["startMenuShortcut"] = StartMenuShortcut,
            ["backupDaily"] = DailyBackup, ["dailyBackup"] = DailyBackup
        };
        foreach (var property in values.EnumerateObject())
            if (controls.TryGetValue(property.Name, out var control) && property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                control.IsChecked = property.Value.GetBoolean();
        if ((root.TryGetProperty("backupKeep", out var keep) || root.TryGetProperty("retention", out keep)) &&
            keep.TryGetInt32(out var keepValue) && keepValue is >= 1 and <= 365)
            KeepInput.Text = keepValue.ToString();
    }

    private void ApplyWebLogOptions(JsonElement root)
    {
        var allowedSources = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["service"] = 0, ["setup"] = 1, ["installer"] = 2,
            ["novora-service.log"] = 0, ["initialize.log"] = 1, ["installer.log"] = 2
        };
        if (root.TryGetProperty("source", out var source) && allowedSources.TryGetValue(source.GetString() ?? "", out var sourceIndex)) LogSource.SelectedIndex = sourceIndex;
        if (root.TryGetProperty("level", out var level) && level.ValueKind == JsonValueKind.String) LogLevel.SelectedIndex = level.GetString() switch { "error" => 1, "warning" => 2, _ => 0 };
        if (root.TryGetProperty("search", out var search) && search.ValueKind == JsonValueKind.String) LogSearch.Text = (search.GetString() ?? "")[..Math.Min(200, (search.GetString() ?? "").Length)];
        if (root.TryGetProperty("paused", out var paused) && paused.ValueKind is JsonValueKind.True or JsonValueKind.False) PauseLogs.IsChecked = paused.GetBoolean();
        if (root.TryGetProperty("autoScroll", out var scroll) && scroll.ValueKind is JsonValueKind.True or JsonValueKind.False) AutoScroll.IsChecked = scroll.GetBoolean();
        FilterLogs();
    }

    private void SelectWebBackup(JsonElement root)
    {
        if (!root.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String) return;
        var requested = name.GetString();
        if (string.IsNullOrWhiteSpace(requested) || requested.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return;
        BackupList.SelectedItem = BackupList.Items.OfType<BackupFile>().FirstOrDefault(file => string.Equals(file.Name, requested, StringComparison.Ordinal));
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
            overallState = OverallState.Text,
            diagnosis = DiagnosisText.Text,
            processText = ProcessText.Text,
            canStart = StartButton.IsEnabled && !busy,
            canRestart = RestartButton.IsEnabled && !busy,
            canStop = StopButton.IsEnabled && !busy,
            canOpenWeb = OpenWebButton.IsEnabled && !busy,
            busy,
            dark = Theme.IsDark,
            message = MessageText.Text,
            operation = busy ? new { item = OperationItem.Text, detail = OperationDetail.Text, progress = OperationBar.IsIndeterminate ? 0 : OperationBar.Value / Math.Max(1, OperationBar.Maximum), failed = progressFailed } : null,
            setup = new
            {
                step = wizardStep,
                summary = InspectionSummary.Text,
                count = InspectionCount.Text,
                inspecting,
                passed = inspectionPassed,
                items = inspectionItems.Select(item => new { title = item.Title, detail = item.Detail, status = item.Status, blocking = item.Blocking }).ToArray(),
                options = ReadWebOptions(),
                port = ReadPortInput(),
                applyResult = ApplyResult.Text,
                credential = string.IsNullOrEmpty(initialPassword) ? "" : "可查看初始登录凭据"
            },
            settings = new
            {
                port = ReadPortInput(),
                retention = int.TryParse(KeepInput.Text, out var keepCount) ? Math.Clamp(keepCount, 1, 365) : 14,
                values = ReadWebOptions(),
                applyResult = ApplyResult.Text
            },
            updates = UpdatesPanel.GetWebState(),
            logs = new
            {
                source = ((LogSource.SelectedItem as ComboBoxItem)?.Tag as string) switch
                {
                    "initialize.log" => "setup",
                    "installer.log" => "installer",
                    _ => "service"
                },
                level = LogLevel.SelectedIndex switch { 1 => "error", 2 => "warning", _ => "all" },
                search = LogSearch.Text,
                paused = PauseLogs.IsChecked == true,
                autoScroll = AutoScroll.IsChecked != false,
                lines = logRows.Select(row => new { text = row.Text, level = row.Tone }).ToArray(),
                empty = logRows.Length == 0,
                hits = LogHits.Text,
                notice = LogEmpty.Text
            },
            backups = new
            {
                files = BackupList.Items.OfType<BackupFile>().Select(file => new { name = file.Name, size = file.Size, modified = file.Modified, kind = file.Kind }).ToArray(),
                selected = (BackupList.SelectedItem as BackupFile)?.Name ?? "",
                result = BackupResult.Text,
                canValidate = ValidateBackupButton.IsEnabled,
                canRestore = RestoreBackupButton.IsEnabled,
                canDelete = DeleteBackupButton.IsEnabled
            },
            about = new
            {
                status = AboutStatus.Text,
                productVersion = AboutProductVersion.Text,
                activeVersion = AboutActiveVersion.Text,
                build = AboutBuild.Text,
                buildTime = AboutBuildTime.Text,
                windows = AboutWindowsVersion.Text,
                windowsBuild = AboutWindowsBuild.Text,
                architecture = AboutArchitecture.Text,
                dotnet = AboutDotnet.Text,
                powerShell = AboutPowerShell.Text,
                node = AboutNode.Text,
                postgres = AboutPostgres.Text,
                installRoot = aboutSnapshot?.InstallRoot ?? "",
                dataRoot = aboutSnapshot?.DataRoot ?? ""
            }
        };
        OverviewWebView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "state", state }));
    }

    private int ReadPortInput() => int.TryParse(PortInput.Text, out var value) ? Math.Clamp(value, 1, 65535) : 3000;

    private Dictionary<string, bool?> ReadWebOptions() => new()
    {
        ["autoStartService"] = ServiceAuto.IsChecked,
        ["autoStartDatabase"] = DatabaseAuto.IsChecked,
        ["autoRestart"] = AutoRestart.IsChecked,
        ["lanAccess"] = LanAccess.IsChecked,
        ["trayStartup"] = TrayStartup.IsChecked,
        ["desktopShortcut"] = DesktopShortcut.IsChecked,
        ["startMenuShortcut"] = StartMenuShortcut.IsChecked,
        ["dailyBackup"] = DailyBackup.IsChecked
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

    private async Task RefreshAsync()
    {
        if (UpdatesView.OperationRunning) { MessageText.Text = "软件更新正在执行，请等待更新结束。"; return; }
        if (refreshing || busy || lifetime.IsCancellationRequested) return;
        refreshing = true;
        UpdatePassiveProgress();
        try
        {
            var pageTask = currentPage == "logs" ? RefreshLogsAsync() : currentPage == "backups" ? RefreshBackupsAsync() : Task.CompletedTask;
            var next = await Runtime.ReadAsync(lifetime.Token);
            await pageTask;
            if (lifetime.IsCancellationRequested || busy || UpdatesView.OperationRunning) return;
            snapshot = next;
            var installed = next.Service.State != "未安装" && next.Database.State != "未安装";
            ServiceState.Text = next.Service.State == "未安装" ? "待初始化注册" : next.Service.State;
            ToneDots(ServiceDot, StateTone(next.Service.State));
            DatabaseState.Text = next.Database.State == "未安装" ? "待初始化注册" : next.Database.State;
            ToneDots(DatabaseDot, StateTone(next.Database.State));
            HealthState.Text = next.Healthy ? "正常" : "未连接";
            ToneDots(HealthDot, next.Healthy ? "Success" : "Danger");
            LanState.Text = next.LanAddresses.Count > 0 ? "已检测到地址" : "未检测到";
            ToneDots(LanDot, next.LanAddresses.Count > 0 ? "Success" : "Warning");
            PortText.Text = $"端口 {next.Port}";
            LanText.Text = string.Join("\n", next.LanAddresses.Select(x => $"http://{x}:{next.Port}"));
            CheckedText.Text = $"上次检查：{next.CheckedAt:HH:mm:ss} · {next.HealthDetail}";
            var ready = next.Healthy && next.Service.State == "运行中" && next.Database.State == "运行中";
            consecutiveUnhealthyRefreshes = ready ? 0 : Math.Min(consecutiveUnhealthyRefreshes + 1, 4);
            // 读不到版本时也要像一条状态，而不是"v未知"这种占位。
            VersionText.Text = next.Version == "未知" ? (ready ? "版本待读取" : "服务未连接 · 版本待读取") : $"v{next.Version} · {(ready ? "运行中" : "未连接")}";
            RailStatusText.Text = $"上次检查 {next.CheckedAt:HH:mm:ss} · 端口 {next.Port}";
            // 系统标题栏接管了版本/状态展示的位置，任务栏和 Alt+Tab 里也能直接看出是哪台机器什么状态。
            var windowTitle = (next.Version == "未知" ? "Novora 控制中心" : $"Novora 控制中心 · v{next.Version}") + (ready ? " · 运行中" : " · 未连接");
            if (Title != windowTitle) Title = windowTitle;
            // Installation performs its own fresh initialization check when requested.
            initializedAndReady = ready && await Task.Run(Runtime.InitializationCompleted, lifetime.Token);
            UpdatesPanel.SetInstallationReady(initializedAndReady);
            OpenWebButton.IsEnabled = ready;
            BannerStartButton.IsEnabled = StartButton.IsEnabled = installed && !ready;
            RestartButton.IsEnabled = installed;
            StopButton.IsEnabled = ready;
            var starting = next.Service.State == "正在启动" || next.Database.State == "正在启动";
            var stopped = next.Service.State == "已停止" || next.Database.State == "已停止";
            var overallTone = ready ? "Success" : !installed || starting ? "Warning" : "Danger";
            OverallState.Text = ready ? "运行正常" : !installed ? "待初始化" : starting ? "正在启动" : stopped ? "服务已停止" : "健康异常";
            Tone(OverallState, overallTone);
            ToneDots(NavOverviewDot, overallTone);
            OverallBanner.Background = (Brush)FindResource(overallTone + "Soft");
            OverallBanner.BorderBrush = (Brush)FindResource(overallTone);
            ProcessText.Text = await Task.Run(() => $"Novora PID {next.Service.ProcessId} · 运行 {Runtime.ProcessUptime(next.Service.ProcessId)}   |   PostgreSQL PID {next.Database.ProcessId} · 运行 {Runtime.ProcessUptime(next.Database.ProcessId)}", lifetime.Token);
            ToneDots(VersionDot, ready ? "Success" : "Warning");
            HideOverviewSkeleton();
            DiagnosisText.Text = ready ? "本机服务和数据库健康。其他电脑访问异常时，请检查 Windows 设置中的防火墙规则及网络连接。" :
                next.Service.State == "未安装" || next.Database.State == "未安装" ? "服务尚未注册，请前往初始化；初始化会准备数据库、注册并启动服务。" :
                next.Database.State != "运行中" ? "数据库尚未运行，可尝试启动服务；首次使用请完成初始化，失败时查看初始化日志。" :
                next.Service.State != "运行中" ? "业务服务尚未运行，可尝试启动服务。" : "服务已启动但 HTTP 未就绪，请查看业务日志和端口设置。";
            PublishOverviewState();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            consecutiveUnhealthyRefreshes = Math.Min(consecutiveUnhealthyRefreshes + 1, 4);
            MessageText.Text = $"状态检查失败：{exception.Message}";
            PublishOverviewState();
        }
        finally { refreshing = false; UpdateRefreshInterval(); UpdatePassiveProgress(); }
    }

    private async Task ExecuteAsync(Func<Task> action, string message, string item = "执行操作", bool allowRetry = true)
    {
        if (UpdatesView.OperationRunning) { MessageText.Text = "软件更新正在执行，请等待更新结束。"; return; }
        if (busy || inspecting) { MessageText.Text = "请等待当前操作或系统检查完成。"; return; }
        busy = true;
        UpdatePassiveProgress();
        PublishOverviewState();
        progressFailed = false;
        retryAction = allowRetry ? action : null;
        retryMessage = message; retryItem = item;
        activeItem = item; itemTimeout = 0;
        operationWatch.Restart(); itemWatch.Restart(); progressTimer.Start();
        PageHost.IsEnabled = false;
        OpenWebButton.IsEnabled = false;
        FailureActions.Visibility = Visibility.Collapsed;
        OperationPanel.Visibility = Visibility.Visible;
        OperationItem.Text = item;
        OperationBar.IsIndeterminate = true;
        MessageText.Text = "正在执行操作…";
        UpdateProgressClock();
        try
        {
            await action();
            MessageText.Text = message;
            OperationBar.IsIndeterminate = false; OperationBar.Maximum = 1; OperationBar.Value = 1;
        }
        catch (Exception exception)
        {
            progressFailed = true;
            var error = exception is System.ComponentModel.Win32Exception { NativeErrorCode: 1223 } ? "已取消管理员授权，尚未执行此次操作。" : exception.Message;
            MessageText.Text = "操作未完成：" + (error.Length > 220 ? error[..220] + "… 请查看详细结果或日志。" : error);
            OperationItem.Text = "操作未完成 · " + activeItem;
            OperationDetail.Text = error.Length > 360 ? error[..360] + "… 请查看页面结果或日志。" : error;
            OperationBar.IsIndeterminate = false; OperationBar.Value = 0;
            RetryOperation.Visibility = retryAction is null ? Visibility.Collapsed : Visibility.Visible;
            FailureActions.Visibility = Visibility.Visible;
        }
        finally
        {
            progressTimer.Stop(); busy = false; PageHost.IsEnabled = true;
            await RefreshAsync();
            UpdatePassiveProgress();
            PublishOverviewState();
        }
    }

    private async void RetryOperation_Click(object sender, RoutedEventArgs e)
    {
        if (retryAction is { } action) await ExecuteAsync(action, retryMessage, retryItem);
    }

    private async void ExportDiagnosis_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { FileName = $"novora-diagnosis-{DateTime.Now:yyyyMMdd-HHmmss}.txt", Filter = "文本文件|*.txt" };
        if (dialog.ShowDialog(this) != true) return;
        var summary = $"Novora {VersionText.Text} · {CheckedText.Text}\n服务：{ServiceState.Text} · 数据库：{DatabaseState.Text}\n{PortText.Text}\n{DiagnosisText.Text}\n当前操作：{activeItem}\n安装目录：{Runtime.Root}\n日志目录：{Path.Combine(Runtime.Data, "logs")}\n此摘要不包含配置文件、凭据、学校业务数据或完整日志。";
        try { await File.WriteAllTextAsync(dialog.FileName, summary, lifetime.Token); MessageText.Text = "诊断摘要已导出。"; }
        catch (Exception exception) { MessageText.Text = "导出失败：" + exception.Message; }
    }

    private async Task LoadSettingsAsync()
    {
        var options = new (CheckBox Control, string Name)[]
        {
            (ServiceAuto, "serviceAutoStart"), (DatabaseAuto, "databaseAutoStart"),
            (AutoRestart, "serviceAutoRestart"), (LanAccess, "lanAccess"), (TrayStartup, "trayStartup"),
            (DesktopShortcut, "desktopShortcut"), (StartMenuShortcut, "startMenuShortcut"), (DailyBackup, "backupDaily")
        };
        try
        {
            PortInput.Text = (await Task.Run(Runtime.ReadPort, lifetime.Token)).ToString();
            var path = Path.Combine(Runtime.Data, "config", "windows-initialized.json");
            if (!File.Exists(path)) return;
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, lifetime.Token));
            var s = document.RootElement.GetProperty("settings");
            foreach (var option in options)
                option.Control.IsChecked = s.TryGetProperty(option.Name, out var value) ? value.ValueKind switch
                { JsonValueKind.True => true, JsonValueKind.False => false, _ => (bool?)null } : null;
            if (s.TryGetProperty("backupKeep", out var keep) && keep.TryGetInt32(out var count) && count is >= 1 and <= 365) KeepInput.Text = count.ToString();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            foreach (var option in options) option.Control.IsChecked = null;
            MessageText.Text = $"读取已保存设置失败：{exception.Message}";
        }
    }

    private async Task LoadAboutAsync()
    {
        if (loadingAbout) return;
        loadingAbout = true;
        var mascotPath = Path.Combine(Runtime.Root, "Web", "mascots", "mascot-1.png");
        AboutMascot.Visibility = File.Exists(mascotPath) ? Visibility.Visible : Visibility.Collapsed;
        if (AboutMascot.Visibility == Visibility.Visible)
            AboutMascot.Source = new BitmapImage(new Uri(mascotPath, UriKind.Absolute));
        AboutStatus.Text = "正在读取版本与系统信息…";
        try
        {
            var info = await Runtime.ReadAboutAsync(lifetime.Token);
            if (currentPage != "about") return;
            aboutSnapshot = info;
            AboutProductVersion.Text = $"v{info.ProductVersion}";
            AboutActiveVersion.Text = info.ActiveVersion == "未知" ? "未知" : $"v{info.ActiveVersion}";
            AboutBuild.Text = info.Build;
            AboutBuildTime.Text = info.BuildTime;
            AboutWindowsVersion.Text = info.Windows;
            AboutWindowsBuild.Text = info.WindowsBuild;
            AboutArchitecture.Text = info.Architecture;
            AboutDotnet.Text = info.Dotnet;
            AboutPowerShell.Text = info.PowerShell;
            AboutNode.Text = info.Node;
            AboutPostgres.Text = info.Postgres;
            AboutInstallRoot.Text = info.InstallRoot;
            AboutDataRoot.Text = info.DataRoot;
            AboutStatus.Text = "信息读取完成。";
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { AboutStatus.Text = "读取部分信息失败：" + exception.Message; }
        finally { loadingAbout = false; }
    }

    private async Task InspectWindowsAsync(bool readBack)
    {
        if (currentPage != "setup") return;
        if (UpdatesView.OperationRunning) { MessageText.Text = "软件更新正在执行，请等待更新结束。"; return; }
        if (inspecting || busy || lifetime.IsCancellationRequested) return;
        inspecting = true;
        inspectionPassed = false;
        inspectionItems = Array.Empty<InspectionItem>();
        InspectionItems.ItemsSource = null;
        InspectionCount.Text = "";
        InspectionProgress.Visibility = Visibility.Visible;
        InspectButton.IsEnabled = false;
        OptionsPanel.IsEnabled = false;
        WizardNext.IsEnabled = false; ApplyButton.IsEnabled = false;
        UpdatePassiveProgress();
        if (readBack)
            foreach (var option in new[] { ServiceAuto, DatabaseAuto, AutoRestart, LanAccess, TrayStartup, DesktopShortcut, StartMenuShortcut, DailyBackup }) option.IsChecked = null;
        InspectionSummary.Text = "正在检查运行文件、服务与系统配置，最多等待 45 秒…";
        try
        {
            var state = await WindowsManagement.InspectAsync(lifetime.Token);
            if (lifetime.IsCancellationRequested || currentPage != "setup") return;
            var inspection = InspectionResult.From(state);
            inspectionItems = inspection.Items.OrderBy(Severity).ToList();
            ApplyInspectionFilter();
            InspectionSummary.Text = inspection.Summary;
            inspectionPassed = inspection.CanContinue;
            if (readBack)
            {
                ServiceAuto.IsChecked = StartMode(state, "service");
                DatabaseAuto.IsChecked = StartMode(state, "database");
                if (currentPage == "setup" && !state.GetProperty("initialized").GetBoolean())
                {
                    ServiceAuto.IsChecked = true;
                    DatabaseAuto.IsChecked = true;
                }
                AutoRestart.IsChecked = state.GetProperty("service").GetProperty("recovery").GetString() switch { "已启用" => true, "未启用" => false, _ => null };
                if (currentPage == "setup" && state.GetProperty("service").GetProperty("state").GetString() == "未安装")
                    AutoRestart.IsChecked = true;
                LanAccess.IsChecked = state.GetProperty("lanAccess").ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
                TrayStartup.IsChecked = state.GetProperty("trayStartup").GetBoolean();
                DesktopShortcut.IsChecked = state.GetProperty("desktopShortcut").GetBoolean();
                StartMenuShortcut.IsChecked = state.GetProperty("startMenuShortcut").GetBoolean();
                DailyBackup.IsChecked = state.GetProperty("backupDaily").ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
                PortInput.Text = (await Task.Run(Runtime.ReadPort, lifetime.Token)).ToString();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { InspectionSummary.Text = "检查未完成：" + exception.Message + " 请点击重新检查系统。"; }
        finally { inspecting = false; InspectionProgress.Visibility = Visibility.Collapsed; InspectButton.IsEnabled = true; OptionsPanel.IsEnabled = true; WizardNext.IsEnabled = inspectionPassed; ApplyButton.IsEnabled = currentPage != "setup" || inspectionPassed; UpdatePassiveProgress(); }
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
        var hidePassed = OnlyProblems?.IsChecked == true;
        var shown = hidePassed ? inspectionItems.Where(x => Severity(x) != 3).ToList() : inspectionItems;
        if (InspectionItems is not null) InspectionItems.ItemsSource = shown;
        if (InspectionCount is null || inspectionItems.Count == 0) return;
        var needs = inspectionItems.Count(x => Severity(x) <= 1);
        var pending = inspectionItems.Count(x => Severity(x) == 2);
        var passed = inspectionItems.Count - needs - pending;
        InspectionCount.Text = $"共 {inspectionItems.Count} 项 · 需处理 {needs} · 待准备 {pending} · 通过 {passed}" + (hidePassed ? $" · 只显示 {shown.Count} 项" : "");
    }

    private void OnlyProblems_Changed(object sender, RoutedEventArgs e) { if (IsLoaded) ApplyInspectionFilter(); }

    private WindowsOptions? ReadOptions()
    {
        if (UpdatesView.OperationRunning) { MessageText.Text = "软件更新正在执行，请等待更新结束。"; return null; }
        if (inspecting) { MessageText.Text = "请等待系统检查完成。"; return null; }
        if (currentPage == "setup" && !inspectionPassed) { MessageText.Text = "请先完成环境检查并处理阻断项目。"; return null; }
        if (!int.TryParse(PortInput.Text, out var port) || port is < 1 or > 65535)
        { MessageText.Text = "端口必须为 1–65535。"; PortInput.Focus(); return null; }
        if (!int.TryParse(KeepInput.Text, out var keep) || keep is < 1 or > 365)
        { MessageText.Text = "备份保留份数必须为 1–365。"; KeepInput.Focus(); return null; }
        if (new[] { ServiceAuto, DatabaseAuto, AutoRestart, LanAccess, TrayStartup, DesktopShortcut, StartMenuShortcut, DailyBackup }.Any(x => x.IsChecked is null))
        { MessageText.Text = "部分选项未能读取，请明确勾选或取消，或前往初始化检查系统后再应用。"; return null; }
        return new(ServiceAuto.IsChecked == true, DatabaseAuto.IsChecked == true, AutoRestart.IsChecked == true,
            LanAccess.IsChecked == true, port, TrayStartup.IsChecked == true, DesktopShortcut.IsChecked == true,
            StartMenuShortcut.IsChecked == true, DailyBackup.IsChecked == true, keep);
    }

    private void RenderWizard()
    {
        var wizard = currentPage == "setup";
        SettingsTitle.Text = wizard ? $"Windows 初始化 · 第 {wizardStep + 1} 步" : "Windows 设置";
        ApplyButton.Content = wizard ? "开始初始化并验证服务" : "应用设置并验证服务";
        WizardProgress.Visibility = wizard ? Visibility.Visible : Visibility.Collapsed;
        if (wizard) RenderStepBar();
        InspectionPanel.Visibility = wizard && wizardStep == 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyButton.IsEnabled = !inspecting && (!wizard || inspectionPassed);
        OptionsPanel.Visibility = !wizard || wizardStep == 1 ? Visibility.Visible : Visibility.Collapsed;
        ReviewText.Visibility = wizard && wizardStep == 2 ? Visibility.Visible : Visibility.Collapsed;
        ApplyResult.Visibility = (!wizard && !string.IsNullOrEmpty(ApplyResult.Text)) || (wizard && wizardStep == 3) ? Visibility.Visible : Visibility.Collapsed;
        WizardBack.Visibility = wizard && wizardStep > 0 ? Visibility.Visible : Visibility.Collapsed;
        WizardNext.Visibility = wizard && wizardStep < 2 ? Visibility.Visible : Visibility.Collapsed;
        ApplyButton.Visibility = !wizard || wizardStep == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderStepBar()
    {
        var tracks = new[] { Step1, Step2, Step3, Step4 };
        var badges = new[] { Step1Badge, Step2Badge, Step3Badge, Step4Badge };
        var numbers = new[] { Step1Number, Step2Number, Step3Number, Step4Number };
        var checks = new[] { Step1Check, Step2Check, Step3Check, Step4Check };
        for (var index = 0; index < tracks.Length; index++)
        {
            var phase = index < wizardStep ? "done" : index == wizardStep ? "now" : "todo";
            Mark.SetPhase(tracks[index], phase);
            Mark.SetPhase(badges[index], phase);
            numbers[index].Visibility = phase == "done" ? Visibility.Collapsed : Visibility.Visible;
            checks[index].Visibility = phase == "done" ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void WizardBack_Click(object sender, RoutedEventArgs e) { wizardStep = Math.Max(0, wizardStep - 1); RenderWizard(); }
    private void WizardNext_Click(object sender, RoutedEventArgs e)
    {
        if (inspecting) { MessageText.Text = "请等待系统检查完成。"; return; }
        if (!inspectionPassed) { MessageText.Text = "请先完成环境检查并处理阻断项目。"; return; }
        if (wizardStep == 1)
        {
            var o = ReadOptions();
            if (o is null) return;
            static string On(bool value) => value ? "启用" : "关闭";
            ReviewText.Text = $"请确认以下设置：\n\n服务自动启动：{On(o.serviceAutoStart)}\n数据库自动启动：{On(o.databaseAutoStart)}\n异常自动重启：{On(o.serviceAutoRestart)}\n本地子网访问：{On(o.lanAccess)}\n服务端口：{o.port}\n登录托盘：{On(o.trayStartup)}\n桌面快捷方式：{On(o.desktopShortcut)}\n开始菜单：{On(o.startMenuShortcut)}\n每日 02:00 备份：{On(o.backupDaily)} · 普通备份保留 {o.backupKeep} 份\n\n初始化会准备数据库配置、注册 Windows 服务、检查连接并准备业务库，然后启动并验证业务服务。修改端口会重启正在运行的业务服务。点击应用后请求管理员权限。";
        }
        wizardStep = Math.Min(2, wizardStep + 1);
        RenderWizard();
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        var options = ReadOptions();
        if (options is null) return;
        initialPassword = null;
        CredentialButton.Visibility = Visibility.Collapsed;
        await ExecuteAsync(async () =>
        {
            try
            {
                var result = await WindowsManagement.ApplyAsync(options, lifetime.Token, operationProgress);
                ApplyResult.Text = (result.Success ? "设置已完成\n\n" : "部分设置需要处理\n\n") + result.Detail;
                if (!result.Success) throw new InvalidOperationException(result.Detail);
                initialPassword = result.InitialPassword;
                CredentialButton.Visibility = string.IsNullOrEmpty(initialPassword) ? Visibility.Collapsed : Visibility.Visible;
            }
            catch (Exception exception) { ApplyResult.Text = "设置未完成：\n" + exception.Message; throw; }
            finally { if (currentPage == "setup") wizardStep = 3; RenderWizard(); }
        }, "设置操作已结束，请查看逐项结果。", "等待管理员授权并应用 Windows 设置");
    }

    private void Credential_Click(object sender, RoutedEventArgs e)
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
        if (readingLogs || PauseLogs.IsChecked == true || lifetime.IsCancellationRequested) return;
        var file = (LogSource.SelectedItem as ComboBoxItem)?.Tag as string ?? "novora-service.log";
        readingLogs = true;
        try
        {
            var path = Path.Combine(Runtime.Data, "logs", file);
            var stamp = Runtime.ReadFileStamp(path);
            if (file == logFile && stamp == logStamp) return;
            var lines = await Task.Run(() => Runtime.ReadLogTail(path), lifetime.Token);
            if (((LogSource.SelectedItem as ComboBoxItem)?.Tag as string ?? "novora-service.log") != file) return;
            logFile = file; logStamp = stamp; logLines = lines; logNotice = null; FilterLogs();
        }
        catch (OperationCanceledException) { }
        catch (FileNotFoundException) { logFile = file; logStamp = null; logLines = Array.Empty<string>(); logNotice = "尚未生成此日志。"; FilterLogs(); }
        catch (DirectoryNotFoundException) { logStamp = null; logLines = Array.Empty<string>(); logNotice = "尚未生成日志目录。"; FilterLogs(); }
        catch (Exception exception) { MessageText.Text = $"读取日志失败：{exception.Message}"; }
        finally { readingLogs = false; }
    }

    private void FilterLogs()
    {
        if (LogLines is null) return;
        var query = LogSearch.Text.Trim();
        var level = LogLevel.SelectedIndex;
        logRows = logLines
            .Where(line => (query.Length == 0 || line.Contains(query, StringComparison.OrdinalIgnoreCase)) &&
                (level == 0 || (level == 1 ? IsErrorLine(line) : IsWarningLine(line))))
            .Select(line => new LogRow(line, IsErrorLine(line) ? "error" : IsWarningLine(line) ? "warn" : "info"))
            .ToArray();
        LogLines.ItemsSource = logRows;
        LogHits.Text = $"命中 {logRows.Length} / {logLines.Length} 行 · {logFile}";
        if (logRows.Length == 0) { LogEmpty.Text = logNotice ?? "当前筛选条件下没有匹配的日志行。"; LogEmpty.Visibility = Visibility.Visible; }
        else { LogEmpty.Visibility = Visibility.Collapsed; if (AutoScroll.IsChecked == true) LogLines.ScrollIntoView(logRows[^1]); }
    }

    private static bool IsErrorLine(string line) => line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("fail", StringComparison.OrdinalIgnoreCase) || line.Contains("错误") || line.Contains("失败");

    private static bool IsWarningLine(string line) => line.Contains("warn", StringComparison.OrdinalIgnoreCase) || line.Contains("警告");

    private async void LogOptions_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        if (sender == LogSource) { logLines = Array.Empty<string>(); logFile = ""; logStamp = null; logNotice = null; FilterLogs(); await RefreshLogsAsync(); }
        else FilterLogs();
    }
    private void LogSearch_Changed(object sender, TextChangedEventArgs e) { if (IsLoaded) { searchTimer.Stop(); searchTimer.Start(); } }
    private async void ExportLog_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { FileName = $"novora-log-{DateTime.Now:yyyyMMdd-HHmmss}.txt", Filter = "文本文件|*.txt" };
        if (dialog.ShowDialog(this) != true) return;
        var text = $"Novora 日志快照 · {logFile} · {DateTimeOffset.Now:O}{Environment.NewLine}" + string.Join(Environment.NewLine, logRows.Select(x => x.Text));
        await ExecuteAsync(() => File.WriteAllTextAsync(dialog.FileName, text, new System.Text.UTF8Encoding(true), lifetime.Token), "日志快照已导出。", "导出当前日志筛选结果");
    }

    private async Task RefreshBackupsAsync()
    {
        var selected = (BackupList.SelectedItem as BackupFile)?.Name;
        var (files, fingerprint) = await Task.Run(Runtime.ReadBackupsSnapshot, lifetime.Token);
        if (fingerprint == backupsFingerprint && BackupList.ItemsSource is not null) { UpdateBackupActions(); return; }
        backupsFingerprint = fingerprint;
        BackupList.ItemsSource = files;
        BackupEmpty.Visibility = files.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (selected is not null) BackupList.SelectedItem = BackupList.Items.Cast<BackupFile>().FirstOrDefault(x => x.Name == selected);
        UpdateBackupActions();
    }

    private void UpdateBackupActions()
    {
        if (ValidateBackupButton is null) return;
        var hasSelection = BackupList.SelectedItem is BackupFile;
        ValidateBackupButton.IsEnabled = hasSelection;
        RestoreBackupButton.IsEnabled = hasSelection;
        DeleteBackupButton.IsEnabled = hasSelection;
    }

    private void BackupList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateBackupActions();
    private async void Backup_Click(object sender, RoutedEventArgs e)
    {
        var keep = int.TryParse(KeepInput.Text, out var value) && value is >= 1 and <= 365 ? value : 14;
        await ExecuteAsync(() => RunBackupOperationAsync("backup.ps1", keep: keep), "备份已完成。", "等待管理员授权并创建备份");
    }
    private async Task SelectedBackupAsync(string script, string message, string? confirmation = null)
    {
        if (BackupList.SelectedItem is not BackupFile file) { MessageText.Text = "请先选择一份备份。"; return; }
        if (confirmation is not null && MessageBox.Show($"{confirmation}\n\n{file.Name}", "Novora", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await ExecuteAsync(() => RunBackupOperationAsync(script, file.Name), message, "等待管理员授权 · " + (script == "restore-backup.ps1" ? "恢复所选备份" : script == "remove-backup.ps1" ? "删除所选备份" : "校验所选备份"), allowRetry: script == "validate-backup.ps1");
    }
    private async Task RunBackupOperationAsync(string script, string? name = null, int keep = 14)
    {
        BackupResult.Text = "正在执行…";
        try { BackupResult.Text = await WindowsManagement.RunBackupScriptAsync(script, name, keep, operationProgress, lifetime.Token); backupsFingerprint = null; }
        catch (Exception exception) { BackupResult.Text = "操作未完成：\n" + exception.Message; throw; }
    }
    private async void ValidateBackup_Click(object sender, RoutedEventArgs e) => await SelectedBackupAsync("validate-backup.ps1", "归档结构校验通过；完整可恢复性需通过实际恢复验证。");
    private async void DeleteBackup_Click(object sender, RoutedEventArgs e) => await SelectedBackupAsync("remove-backup.ps1", "所选备份已删除。", "确定永久删除所选备份吗？");
    private async void RestoreBackup_Click(object sender, RoutedEventArgs e) => await SelectedBackupAsync("restore-backup.ps1", "数据库已恢复；恢复前保护备份已保留。请检查服务健康状态。", "恢复会覆盖当前业务数据并暂停服务。系统先创建保护备份；恢复出错时数据库事务回滚。确定继续吗？");

    private async void Inspect_Click(object sender, RoutedEventArgs e) => await InspectWindowsAsync(true);
    private void Nav_Click(object sender, RoutedEventArgs e) => ShowPage((string)((Button)sender).Tag);
    private void OpenLogs_Click(object sender, RoutedEventArgs e) => ShowPage("logs");
    private void ExitDiagnostic_Click(object sender, RoutedEventArgs e) => Close();
    private void OpenWeb_Click(object sender, RoutedEventArgs e) => OpenTarget($"http://127.0.0.1:{snapshot?.Port ?? 3000}");
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();
    private Task RunServiceOperationAsync(string action)
    {
        if (snapshot?.Service.State == "未安装" || snapshot?.Database.State == "未安装")
            throw new InvalidOperationException("服务尚未注册，请先前往初始化完成配置与注册。");
        return Runtime.RunElevatedAsync(
            $"& {Runtime.Quote(Path.Combine(Runtime.Root, "service-operation.ps1"))} -Action {Runtime.Quote(action)} -InstallRoot {Runtime.Quote(Runtime.Root)} -Port {snapshot?.Port ?? Runtime.ReadPort()}", lifetime.Token, operationProgress);
    }
    private async void Start_Click(object sender, RoutedEventArgs e) => await ExecuteAsync(() => RunServiceOperationAsync("start"), "服务与 HTTP 健康检查通过。", "等待管理员授权并启动服务");
    private async void Restart_Click(object sender, RoutedEventArgs e) => await ExecuteAsync(() => RunServiceOperationAsync("restart"), "服务重启与 HTTP 健康检查通过。", "等待管理员授权并重启服务");
    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("确定停止 Novora 服务吗？局域网访问将暂时不可用。", "Novora", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            await ExecuteAsync(() => RunServiceOperationAsync("stop"), "服务已停止。", "等待管理员授权并停止服务");
    }
    private void Copy(string text) { try { Clipboard.SetText(text); MessageText.Text = "已复制。"; } catch (Exception exception) { MessageText.Text = $"复制失败：{exception.Message}"; } }
    private void CopyLocal_Click(object sender, RoutedEventArgs e) => Copy($"http://127.0.0.1:{snapshot?.Port ?? 3000}");
    private void CopyLan_Click(object sender, RoutedEventArgs e) { if (snapshot is null || snapshot.LanAddresses.Count == 0) { MessageText.Text = "尚未检测到局域网地址。"; return; } Copy(LanText.Text); }
    private void CopyDiagnosis_Click(object sender, RoutedEventArgs e) => Copy($"Novora {VersionText.Text}\n{CheckedText.Text}\n服务：{ServiceState.Text} · 数据库：{DatabaseState.Text}\n{ProcessText.Text}\n{PortText.Text}\n{LanText.Text}\n{DiagnosisText.Text}\n安装目录：{Runtime.Root}\n数据目录：{Runtime.Data}");
    private void CopyAbout_Click(object sender, RoutedEventArgs e)
    {
        if (aboutSnapshot is null) { MessageText.Text = "版本信息尚未读取完成。"; return; }
        var info = aboutSnapshot;
        Copy($"Novora\n产品版本：{info.ProductVersion}\n当前活动版本：{info.ActiveVersion}\n构建版本：{info.Build}\n构建时间：{info.BuildTime}\n更新通道：稳定版\n系统：{info.Windows}\nWindows Build：{info.WindowsBuild}\n架构：{info.Architecture}\n.NET：{info.Dotnet}\nPowerShell：{info.PowerShell}\nNode.js：{info.Node}\nPostgreSQL：{info.Postgres}\n安装目录：{info.InstallRoot}\n数据目录：{info.DataRoot}");
    }
    private void LogsFolder_Click(object sender, RoutedEventArgs e) => OpenTarget(Path.Combine(Runtime.Data, "logs"));
    private void BackupsFolder_Click(object sender, RoutedEventArgs e) => OpenTarget(Path.Combine(Runtime.Data, "backups"));
    private void OpenTarget(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); return; }
        catch (Exception exception)
        {
            // A URL can fail here when this process runs in a token with no default-browser
            // association (elevated or non-interactive); retry with a known browser. Folder
            // opens keep the original message rather than launching a browser.
            if (target.StartsWith("http", StringComparison.OrdinalIgnoreCase) && TryOpenWithKnownBrowser(target)) return;
            MessageText.Text = $"无法打开：{exception.Message}";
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
