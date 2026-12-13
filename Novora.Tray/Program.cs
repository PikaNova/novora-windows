using System.Diagnostics;
using System.Drawing;
using System.IO.Pipes;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using Novora.Ui;
using Novora.Tray;
using Novora.Update;

internal static class Program
{
    // Clipboard and other OLE operations require an STA thread; top-level
    // statements compile to an entry point without [STAThread].
    [STAThread]
    private static void Main()
    {
        Application.SetColorMode(SystemColorMode.System);
        ApplicationConfiguration.Initialize();
        using var instanceMutex = new Mutex(true, @"Local\NovoraTray.SingleInstance", out var isFirstInstance);
        if (!isFirstInstance) return;
        Application.Run(new TrayApplicationContext());
    }
}

sealed class TrayApplicationContext : ApplicationContext
{
    private readonly CancellationTokenSource updateExitLifetime = new();
    private readonly NotifyIcon icon;
    private readonly Icon trayIcon;
    private readonly NativeTrayMenu nativeMenu;
    private TrayServiceState serviceState;
    private string? operationText;
    private int statusGeneration;
    private readonly System.Windows.Forms.Timer timer;
    private readonly UpdateCheckStateStore updateCheckStore = new();
    private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(3) };
    private readonly string root = ResolveTrayRoot();
    private readonly string dataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Novora");
    private string InstallRoot => ResolveInstallRoot(root);
    private readonly string packageVersion;
    private int port = 3000;
    private bool healthy;
    private bool refreshing;
    private bool exiting;
    private bool operating;
    private bool checkingUpdates;
    private bool updateNotificationActive;
    private DateTimeOffset statusRefreshedAt;
    private readonly DateTimeOffset updateCheckNotBefore = DateTimeOffset.UtcNow.AddMinutes(1);
    private UpdateCheckState updateCheckState;
    private string version = "Novora";

    private static readonly TimeSpan StatusRefreshAge = TimeSpan.FromSeconds(15);

    public TrayApplicationContext()
    {
        packageVersion = ReadPackageVersion();
        updateCheckState = updateCheckStore.Read();
        nativeMenu = new NativeTrayMenu(updateCheckState.Enabled);
        var iconPath = Path.Combine(root, "favicon.ico");
        trayIcon = File.Exists(iconPath) ? new Icon(iconPath) : (Icon)SystemIcons.Application.Clone();
        icon = new NotifyIcon { Icon = trayIcon, Text = "Novora" };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) LaunchWinUi("--status-window");
            if (e.Button == MouseButtons.Right)
            {
                UpdateMenuState();
                nativeMenu.ShowAtCursor(HandleMenuCommand);
                if (StatusNeedsRefresh) _ = RefreshStatusAsync();
            }
        };
        icon.BalloonTipClicked += (_, _) =>
        {
            if (!updateNotificationActive) return;
            updateNotificationActive = false;
            LaunchWinUi("--updates");
        };
        icon.BalloonTipClosed += (_, _) => updateNotificationActive = false;
        ReadPort();
        timer = new System.Windows.Forms.Timer { Interval = 15000 };
        timer.Tick += async (_, _) => { await RefreshStatusAsync(); await CheckScheduledUpdateAsync(); };
        timer.Start();
        icon.Visible = true;
        _ = RefreshStatusAsync();
        _ = ListenForUpdateExitAsync();
    }

    private async Task ListenForUpdateExitAsync()
    {
        while (!updateExitLifetime.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(ClientUpdateIpc.PipeName("Tray"), PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(updateExitLifetime.Token);
                using var reader = new StreamReader(server);
                if ((await reader.ReadLineAsync(updateExitLifetime.Token)) == ClientUpdateIpc.ExitForUpdate)
                {
                    ExitThread();
                    return;
                }
            }
            catch (OperationCanceledException) when (updateExitLifetime.IsCancellationRequested) { return; }
            catch (IOException) { await Task.Delay(200, updateExitLifetime.Token); }
        }
    }

    private void LaunchWinUi(string mode)
    {
        var launcher = ResolveLauncherPath();
        if (!File.Exists(launcher))
        {
            MessageBox.Show("找不到 Novora 控制中心。", "Novora");
            return;
        }
        var start = new ProcessStartInfo(launcher) { UseShellExecute = true, WorkingDirectory = InstallRoot };
        start.ArgumentList.Add(mode);
        try { Process.Start(start); }
        catch (Exception exception) { MessageBox.Show(exception.Message, "Novora"); }
    }

    private bool StatusNeedsRefresh => statusRefreshedAt == default || DateTimeOffset.UtcNow - statusRefreshedAt >= StatusRefreshAge;

    private void HandleMenuCommand(int command)
    {
        switch (command)
        {
            case NativeTrayMenu.OpenControlCenter: LaunchWinUi("--overview"); break;
            case NativeTrayMenu.OpenBrowser: OpenNovora(); break;
            case NativeTrayMenu.CopyLanAddress: CopyLanAddress(); break;
            case NativeTrayMenu.OpenLanBrowser: OpenUrl(LanAddress()); break;
            case NativeTrayMenu.StartService: RunServiceCommand("start", "正在启动服务…"); break;
            case NativeTrayMenu.StopService: StopService(); break;
            case NativeTrayMenu.RestartService: RunServiceCommand("restart", "正在重启服务…"); break;
            case NativeTrayMenu.OpenLogs: LaunchWinUi("--logs"); break;
            case NativeTrayMenu.OpenBackups: LaunchWinUi("--backups"); break;
            case NativeTrayMenu.OpenUpdates: LaunchWinUi("--updates"); break;
            case NativeTrayMenu.CheckUpdates: _ = CheckUpdatesAsync(manual: true); break;
            case NativeTrayMenu.ToggleAutoUpdate:
                updateCheckState = updateCheckState with { Enabled = !updateCheckState.Enabled };
                updateCheckStore.Write(updateCheckState);
                nativeMenu.SetAutoUpdateChecked(updateCheckState.Enabled);
                break;
            case NativeTrayMenu.OpenSystemSettings: OpenSystemSettings(); break;
            case NativeTrayMenu.OpenWindowsSetup: OpenWindowsSetup(); break;
            case NativeTrayMenu.ExitTray: ExitThread(); break;
        }
    }

    private void UpdateMenuState()
    {
        if (exiting) return;
        var text = operationText ?? serviceState switch
        {
            TrayServiceState.Missing => "服务状态：未安装 · 请初始化或修复",
            TrayServiceState.Stopped => "服务状态：已停止",
            TrayServiceState.Starting => "服务状态：正在启动…",
            TrayServiceState.Stopping => "服务状态：正在停止…",
            TrayServiceState.Running => healthy ? "服务状态：运行正常" : "服务状态：运行中 · 健康检查未通过",
            TrayServiceState.Other => "服务状态：已暂停或状态异常",
            _ => "服务状态：无法读取"
        };
        icon.Text = "Novora · " + text;
        nativeMenu.SetServiceState(serviceState, operating);
        nativeMenu.SetAutoUpdateChecked(updateCheckState.Enabled);
    }
    private string EnvPath => Path.Combine(dataRoot, "config", ".env");
    private void ReadPort()
    {
        try { var line = File.ReadLines(EnvPath).FirstOrDefault(value => value.StartsWith("PORT=", StringComparison.OrdinalIgnoreCase)); if (line is not null && int.TryParse(line[5..].Trim().Trim('"', '\''), out var value) && value is > 0 and <= 65535) port = value; }
        catch { }
        try { using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(dataRoot, "config", "runtime.json"))); if (config.RootElement.GetProperty("port").TryGetInt32(out var value) && value is > 0 and <= 65535) port = value; } catch { }
    }

    private Task CheckScheduledUpdateAsync()
    {
        if (exiting || checkingUpdates || !updateCheckState.Enabled || DateTimeOffset.UtcNow < updateCheckNotBefore) return Task.CompletedTask;
        if (updateCheckState.LastAttempt is { } last && DateTimeOffset.UtcNow - last < TimeSpan.FromHours(24)) return Task.CompletedTask;
        return CheckUpdatesAsync(manual: false);
    }

    private async Task CheckUpdatesAsync(bool manual)
    {
        if (exiting || checkingUpdates) return;
        checkingUpdates = true;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            var trustPath = Path.Combine(InstallRoot, "updater", "trust.json");
            if (!File.Exists(trustPath)) return;
            var trust = JsonSerializer.Deserialize<UpdateTrust>(File.ReadAllText(trustPath), UpdatePackage.Json);
            if (trust is null) return;
            var clientVersion = UpdatePackage.ReadClientVersion(ResolveLauncherPath());
            var serverVersion = UpdateEngine.ReadActive(InstallRoot).Version;
            updateCheckState = updateCheckState with { LastAttempt = DateTimeOffset.UtcNow };
            updateCheckStore.Write(updateCheckState);
            using var client = new UpdateClient();
            var result = await client.CheckAsync(trust, clientVersion, serverVersion, cancellation.Token);
            if (!result.Available || result.Release is null || exiting) return;
            var release = result.Release;
            var notificationKey = release.Manifest.PayloadType + ":" + release.Manifest.Version;
            if (notificationKey == updateCheckState.LastNotification) return;
            updateCheckState = updateCheckState with { LastNotification = notificationKey };
            updateCheckStore.Write(updateCheckState);
            var kind = release.Manifest.PayloadType == UpdatePackage.ClientPayload ? "客户端" : "服务端应用";
            updateNotificationActive = true;
            icon.ShowBalloonTip(5000, "发现 Novora 更新", $"{kind}可更新到 {release.Manifest.Version}。点击此通知查看详情。", ToolTipIcon.Info);
        }
        catch (OperationCanceledException) { }
        catch (HttpRequestException) { }
        catch (IOException) { }
        finally { checkingUpdates = false; }
    }

    private async Task RefreshStatusAsync()
    {
        if (refreshing || exiting || operating) return;
        refreshing = true;
        var generation = statusGeneration;
        var state = TrayServiceState.Unknown;
        try
        {
            state = await Task.Run(TrayService.Read);
            if (exiting || operating) return;
            ReadPort();
            if (state != TrayServiceState.Running) { healthy = false; return; }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var message = await http.GetAsync($"http://127.0.0.1:{port}/api/health", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            message.EnsureSuccessStatusCode();
            await using var stream = await message.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[16 * 1024 + 1];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, timeout.Token);
            if (length == buffer.Length) throw new InvalidDataException("健康响应过大。");
            var response = JsonSerializer.Deserialize<HealthResponse>(buffer.AsSpan(0, length), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (exiting || operating || generation != statusGeneration) return;
            healthy = response?.Ok == true;
            version = response?.Version ?? "Novora";
        }
        catch { if (!exiting && !operating) healthy = false; }
        finally
        {
            refreshing = false;
            statusRefreshedAt = DateTimeOffset.UtcNow;
            if (!exiting && !operating)
            {
                if (generation != statusGeneration) await RefreshStatusAsync();
                else { serviceState = state; UpdateMenuState(); }
            }
        }
    }
    private string LanAddress() => $"http://{GetLocalIps().FirstOrDefault() ?? "127.0.0.1"}:{port}";
    private static IEnumerable<string> GetLocalIps() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(network => network.OperationalStatus == OperationalStatus.Up
            && network.NetworkInterfaceType != NetworkInterfaceType.Loopback
            && network.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
        .SelectMany(network =>
        {
            try
            {
                var properties = network.GetIPProperties();
                var hasGateway = properties.GatewayAddresses.Any(gateway => gateway.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                    && !IPAddress.IsLoopback(gateway.Address)
                    && !gateway.Address.Equals(IPAddress.Any));
                return hasGateway
                    ? properties.UnicastAddresses
                        .Where(unicast => unicast.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                            && !IPAddress.IsLoopback(unicast.Address)
                            && !unicast.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                        .Select(unicast => unicast.Address.ToString())
                    : Enumerable.Empty<string>();
            }
            catch { return Enumerable.Empty<string>(); }
        })
        .Distinct(StringComparer.OrdinalIgnoreCase);

    private string ResolveLauncherPath()
    {
        var launcher = Path.Combine(InstallRoot, "NovoraLauncher.exe");
        if (File.Exists(launcher)) return launcher;
        var processDirectory = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrWhiteSpace(processDirectory))
        {
            var parentLauncher = Path.Combine(Directory.GetParent(processDirectory)?.FullName ?? processDirectory, "NovoraLauncher.exe");
            if (File.Exists(parentLauncher)) return parentLauncher;
        }
        return launcher;
    }

    private static string ResolveTrayRoot()
    {
        var processDirectory = Path.GetDirectoryName(Environment.ProcessPath);
        return string.IsNullOrWhiteSpace(processDirectory)
            ? AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)
            : processDirectory.TrimEnd(Path.DirectorySeparatorChar);
    }

    private static string ResolveInstallRoot(string trayRoot)
    {
        var direct = Path.Combine(trayRoot, "NovoraLauncher.exe");
        if (File.Exists(direct)) return trayRoot;
        var parent = Directory.GetParent(trayRoot)?.FullName;
        return !string.IsNullOrWhiteSpace(parent) && File.Exists(Path.Combine(parent, "NovoraLauncher.exe"))
            ? parent
            : parent ?? trayRoot;
    }
    private void CopyLanAddress() { try { var address = LanAddress(); Clipboard.SetText(address); ShowToast("已复制局域网访问地址", address); } catch (Exception exception) { MessageBox.Show(exception.Message, "Novora"); } }
    private string CurrentVersion => string.IsNullOrWhiteSpace(version) || version == "Novora" ? packageVersion : version;
    private string ReadPackageVersion()
    {
        try { using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(InstallRoot, "package.json"))); return document.RootElement.TryGetProperty("version", out var value) ? value.GetString() ?? "未知" : "未知"; }
        catch { return "未知"; }
    }
    private async Task ShowStatusAsync()
    {
        await RefreshStatusAsync();
        ShowStatus();
    }
    private void ShowVersionInfo()
    {
        var text = $"Novora 学校服务端{Environment.NewLine}版本：v{CurrentVersion}{Environment.NewLine}{Environment.NewLine}服务状态：{(healthy ? "正常" : "未连接")}{Environment.NewLine}服务端口：{port}{Environment.NewLine}本机地址：http://127.0.0.1:{port}{Environment.NewLine}局域网地址：{LanAddress()}{Environment.NewLine}{Environment.NewLine}安装目录：{InstallRoot}{Environment.NewLine}数据目录：{dataRoot}{Environment.NewLine}日志目录：{Path.Combine(dataRoot, "logs")}";
        var copied = true;
        try { Clipboard.SetText(text); } catch { copied = false; }
        MessageBox.Show(text + (copied ? $"{Environment.NewLine}{Environment.NewLine}以上信息已复制到剪贴板。" : string.Empty), "Novora · 版本信息", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
    private async Task CheckForUpdateAsync()
    {
        var current = CurrentVersion;
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            using var response = await client.GetAsync($"http://127.0.0.1:{port}/api/system?sys=update-check&current={Uri.EscapeDataString(current)}");
            var body = await response.Content.ReadAsStringAsync();
            JsonElement root;
            try { using var document = JsonDocument.Parse(body); root = document.RootElement.Clone(); }
            catch
            {
                MessageBox.Show($"检查更新失败：服务没有返回结果。{Environment.NewLine}{Environment.NewLine}请确认 Novora 服务正常后重试。", "Novora · 检查更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var ok = root.TryGetProperty("ok", out var okValue) && okValue.ValueKind == JsonValueKind.True;
            var latest = ReadText(root, "latest");
            var reported = ReadText(root, "current") ?? current;
            var error = ReadText(root, "error");
            var releaseUrl = ReadText(root, "releaseUrl");
            var publishedAt = ReadText(root, "publishedAt");
            var notes = ReadText(root, "notes");
            var hasUpdate = root.TryGetProperty("hasUpdate", out var hasUpdateValue) && hasUpdateValue.ValueKind == JsonValueKind.True;
            if (!ok)
            {
                MessageBox.Show($"检查更新失败：{error ?? "更新源不可达"}{Environment.NewLine}{Environment.NewLine}学校网络通常无法直连 GitHub；如果已配置发布清单地址，请检查该地址是否可达。", "Novora · 检查更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (hasUpdate && !string.IsNullOrWhiteSpace(latest))
            {
                var text = $"发现新版本：v{latest}{Environment.NewLine}当前版本：v{reported}";
                if (!string.IsNullOrWhiteSpace(publishedAt)) text += $"{Environment.NewLine}发布时间：{publishedAt}";
                if (!string.IsNullOrWhiteSpace(notes)) text += $"{Environment.NewLine}{Environment.NewLine}更新说明：{Environment.NewLine}{notes}";
                var openRelease = !string.IsNullOrWhiteSpace(releaseUrl);
                if (openRelease) text += $"{Environment.NewLine}{Environment.NewLine}是否打开下载页面？";
                var result = MessageBox.Show(text, "Novora · 发现新版本", openRelease ? MessageBoxButtons.OKCancel : MessageBoxButtons.OK, MessageBoxIcon.Information);
                if (openRelease && result == DialogResult.OK) OpenUrl(releaseUrl!);
                return;
            }
            MessageBox.Show($"当前已是最新版本：v{reported}", "Novora · 检查更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception exception)
        {
            MessageBox.Show($"检查更新失败：{exception.Message}{Environment.NewLine}{Environment.NewLine}请确认 Novora 服务正在运行，且本机能访问更新源。", "Novora · 检查更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
    private static string? ReadText(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private void ShowLocalIps() { var ips = GetLocalIps().ToArray(); MessageBox.Show(ips.Length == 0 ? "未检测到局域网 IPv4 地址。" : string.Join(Environment.NewLine, ips.Select(ip => $"http://{ip}:{port}")), "Novora · 局域网地址"); }
    private void ShowStatus()
    {
        var screen = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
        using var flyout = new TrayFlyout(healthy, CurrentVersion, port, LanAddress()) { Left = screen.Right - 380, Top = screen.Bottom - 238 };
        flyout.ShowDialog();
    }
    private void OpenNovora() => OpenUrl($"http://127.0.0.1:{port}");
    private void OpenStartupSettings() => OpenUrl("ms-settings:startupapps");
    private void OpenWindowsSetup()
    {
        var launcher = ResolveLauncherPath();
        try { Process.Start(new ProcessStartInfo(launcher, "--windows-setup") { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(launcher)! }); }
        catch (Exception exception) { MessageBox.Show(exception.Message, "Novora"); }
    }
    private void OpenSystemSettings()
    {
        var launcher = ResolveLauncherPath();
        try { Process.Start(new ProcessStartInfo(launcher, "--system-settings") { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(launcher)! }); }
        catch (Exception exception) { MessageBox.Show(exception.Message, "Novora"); }
    }
    private void StopService()
    {
        if (operating) return;
        if (MessageBox.Show("确定停止 Novora 服务吗？局域网访问将暂时不可用。", "Novora", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        RunServiceCommand("stop", "正在停止服务…");
    }
    private static string BuildServiceCommand(string action, string installRoot, int servicePort)
    {
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        return "$ErrorActionPreference = 'Stop'; try { & " + Quote(Path.Combine(installRoot, "service-operation.ps1"))
            + " -Action " + Quote(action) + " -InstallRoot " + Quote(installRoot) + " -Port " + servicePort
            + "; if (-not $?) { exit 1 }; exit 0 } catch { exit 1 }";
    }
    private async void RunServiceCommand(string action, string progress)
    {
        if (operating) return;
        operating = true;
        statusGeneration++;
        operationText = progress;
        UpdateMenuState();
        try
        {
            if (!File.Exists(Path.Combine(InstallRoot, "service-operation.ps1")))
                throw new FileNotFoundException("缺少服务操作脚本，请使用完整安装包修复安装。");
            ReadPort();
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(BuildServiceCommand(action, InstallRoot, port)));
            using var process = Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
            if (process is null) throw new InvalidOperationException("无法启动服务操作。");
            // service-operation.ps1 bounds its own service waits; this bounds the whole
            // elevated step so the tray cannot stay stuck in "operating" forever.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(240));
            try { await process.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { }
                throw new InvalidOperationException("服务操作超过 240 秒未完成，已停止等待并结束该操作。请检查服务状态与日志。");
            }
            if (exiting) return;
            if (process.ExitCode != 0) throw new InvalidOperationException("服务操作失败，请查看日志。");
        }
        catch (Exception exception) { if (!exiting) MessageBox.Show(exception.Message, "Novora"); }
        finally { operating = false; operationText = null; if (!exiting) await RefreshStatusAsync(); }
    }
    private void ShowDiagnostics() { var log = Path.Combine(dataRoot, "logs", "installer.log"); MessageBox.Show($"版本：v{CurrentVersion}\n服务：{(healthy ? "正常" : "未连接")}\n端口：{port}\n本机地址：http://127.0.0.1:{port}\n局域网地址：{LanAddress()}\n日志：{log}", "Novora · 诊断信息"); }
    private void ShowAbout() => MessageBox.Show($"Novora 学校服务端\n版本：v{CurrentVersion}\n\n局域网服务端与管理托盘", "关于 Novora", MessageBoxButtons.OK, MessageBoxIcon.Information);
    private static void OpenFolder(string path) { Directory.CreateDirectory(path); OpenUrl(path); }
    private static void OpenUrl(string target) { try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch (Exception exception) { MessageBox.Show(exception.Message, "Novora"); } }
    private void ShowToast(string title, string text) => icon.ShowBalloonTip(3000, title, text, ToolTipIcon.Info);
    protected override void ExitThreadCore() { exiting = true; updateExitLifetime.Cancel(); timer.Stop(); timer.Dispose(); icon.Visible = false; nativeMenu.Dispose(); icon.Dispose(); trayIcon.Dispose(); http.Dispose(); updateExitLifetime.Dispose(); base.ExitThreadCore(); }
    private sealed record HealthResponse(bool Ok, string? Version);
}

