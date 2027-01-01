using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Novora.Update;

namespace Novora.Updater;

// This standalone user-session window observes the elevated worker. It does not
// own the maintenance transaction and remains alive if the control center exits.
public partial class ClientUpdateWindow : Window
{
    private readonly OperationProgressDetails details = new();
    private readonly string root;
    private readonly string[] workerArguments;
    private readonly bool applicationMode;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private Process? worker;
    private bool finished;
    private DateTimeOffset workerStartedAt;
    private Guid attemptId;
    private string? acknowledgmentPath;
    private string? targetVersion;
    private bool restartRequested;
    private bool exitRequested;
    private string? requestedTheme;

    public int ExitCode { get; private set; } = 1;

    private ClientUpdateWindow(string root, string[] workerArguments, bool applicationMode)
    {
        this.root = root;
        this.workerArguments = workerArguments;
        this.applicationMode = applicationMode;
        InitializeComponent();
        ProgressDetails.DataContext = details;
        Title = applicationMode ? "Novora 应用更新" : "Novora 客户端更新";
        Heading.Text = applicationMode ? "正在准备 Novora 应用更新" : "正在准备客户端更新";
        requestedTheme = Environment.GetEnvironmentVariable("NOVORA_UI_THEME");
        ApplyTheme();
        Loaded += async (_, _) => await StartWorkerAsync();
        timer.Tick += (_, _) => ReadProgress();
    }

    public static int Run(string root, string[] workerArguments, bool clientMode = true)
    {
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new ClientUpdateWindow(root, workerArguments, !clientMode);
        application.MainWindow = window;
        application.Run(window);
        return window.ExitCode;
    }

    private async Task StartWorkerAsync()
    {
        attemptId = Guid.NewGuid();
        var sourceFlag = applicationMode ? "--application-ui" : "--install-client";
        var source = workerArguments.SkipWhile(x => x != sourceFlag).Skip(1).FirstOrDefault();
        if (source is null) { Finish(64, "更新参数无效", "找不到已验证的客户端更新目录。", "error"); return; }
        using (var manifest = JsonDocument.Parse(UpdatePackage.ReadBounded(Path.Combine(source, "release-manifest.json"), 64 * 1024)))
            targetVersion = manifest.RootElement.GetProperty("version").GetString();
        var suppliedAttempt = workerArguments.SkipWhile(x => x != "--attempt-id").Skip(1).FirstOrDefault();
        if (suppliedAttempt is not null && Guid.TryParseExact(suppliedAttempt, "D", out var parsedAttempt)) attemptId = parsedAttempt;
        var arguments = workerArguments
            .Where((_, index) => index == 0 || !workerArguments[index].Equals(applicationMode ? "--application-ui" : "--install-client", StringComparison.OrdinalIgnoreCase))
            .ToList();
        arguments[0] = applicationMode ? "--application-fast-worker" : "--install-client";
        if (suppliedAttempt is null) { arguments.Add("--attempt-id"); arguments.Add(attemptId.ToString("D")); }
        if (!applicationMode)
        {
            acknowledgmentPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Novora", "updates", $"client-ack-{attemptId:N}.json");
            Directory.CreateDirectory(Path.GetDirectoryName(acknowledgmentPath)!);
            try { File.Delete(acknowledgmentPath); } catch { }
            arguments.Add("--client-ack-file"); arguments.Add(acknowledgmentPath);
        }
        workerStartedAt = DateTimeOffset.UtcNow;
        await RequestClientExitAsync();
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("无法定位更新程序。"))
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = root
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            worker = Process.Start(start) ?? throw new InvalidOperationException("无法启动管理员更新程序。请重试。 ");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            await RestartUserClientsAsync(restartControlCenter: true);
            Finish(1, "已取消管理员授权", "没有替换客户端文件，当前版本仍可使用。", "warning");
            return;
        }
        catch (Exception error)
        {
            await RestartUserClientsAsync(restartControlCenter: true);
            Finish(1, "更新程序未启动", error.Message, "error");
            return;
        }

        timer.Start();
        await worker.WaitForExitAsync();
        timer.Stop();
        ReadProgress();
        var state = applicationMode ? ReadApplicationState() : ReadClientState();
        var result = ReadResult();
        ExitCode = worker.ExitCode;
        if (worker.ExitCode == 0 && state?.Phase == "succeeded" && state.AttemptId == attemptId.ToString("D"))
        {
            try { await RestartUserClientsAsync(restartControlCenter: applicationMode); }
            catch (Exception error)
            {
                Finish(1, "控制中心未能重新启动", error.Message, "error");
                return;
            }
            Finish(0, applicationMode ? "Novora 应用更新完成" : "客户端更新完成", state?.Detail ?? "新版程序已启动并确认版本。", "success");
        }
        else if (worker.ExitCode == 2 || state?.Phase == "repair-required")
            Finish(worker.ExitCode, "客户端需要修复", result ?? state?.Detail ?? "旧文件恢复未完成，请使用恢复入口。", "error");
        else if (state?.Phase is "failed" or "rolled-back")
        {
            await RestartUserClientsAsync(restartControlCenter: true);
            Finish(worker.ExitCode, "客户端更新未完成", result ?? state.Detail, "warning");
        }
        else
        {
            await RestartUserClientsAsync(restartControlCenter: true);
            Finish(worker.ExitCode, "客户端更新失败", result ?? "请查看更新记录并重试。", "error");
        }
    }

    private void StartTargetControlCenter(string version)
    {
        var launcher = ClientLayout.IsVersioned(root) ? ClientLayout.StableLauncher(root)
            : workerArguments.SkipWhile(x => x != "--restart-launcher").Skip(1).FirstOrDefault();
        if (launcher is null || !File.Exists(launcher)) return;
        targetVersion = version;
        var start = new ProcessStartInfo(launcher) { UseShellExecute = true, WorkingDirectory = root };
        start.ArgumentList.Add("--updates");
        start.ArgumentList.Add("--update-target-version");
        start.ArgumentList.Add(version);
        start.ArgumentList.Add("--update-attempt-id");
        start.ArgumentList.Add(attemptId.ToString("D"));
        start.ArgumentList.Add("--update-ack-file");
        start.ArgumentList.Add(acknowledgmentPath!);
        try { Process.Start(start); restartRequested = true; }
        catch (Exception error) { Detail.Text = "新版控制中心启动失败，更新器将回滚旧版：" + error.Message; }
    }

    private async Task RequestClientExitAsync()
    {
        foreach (var application in new[] { "ControlCenter", "Tray" })
        {
            try { await ClientUpdateIpc.RequestExitAsync(application, CancellationToken.None); }
            catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException) { }
        }
    }

    private async Task RestartUserClientsAsync(bool restartControlCenter = false)
    {
        var launcher = ClientLayout.IsVersioned(root) ? ClientLayout.StableLauncher(root)
            : workerArguments.SkipWhile(x => x != "--restart-launcher").Skip(1).FirstOrDefault();
        var tray = ClientLayout.IsVersioned(root) ? ClientLayout.ResolveExecutable(root, "tray/NovoraTray.exe")
            : workerArguments.SkipWhile(x => x != "--restart-tray").Skip(1).FirstOrDefault();
        if (restartControlCenter && launcher is not null && File.Exists(launcher))
            Process.Start(new ProcessStartInfo(launcher) { UseShellExecute = true, WorkingDirectory = root });
        if (tray is not null && File.Exists(tray))
            Process.Start(new ProcessStartInfo(tray) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(tray)! });
        await Task.CompletedTask;
    }

    private void ReadProgress()
    {
        _ = applicationMode ? ReadApplicationState() : ReadClientState();
        try
        {
            var path = Path.Combine(root, "updater", "progress.json");
            if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) < workerStartedAt.UtcDateTime) return;
            using var document = JsonDocument.Parse(UpdatePackage.ReadBounded(path, 16 * 1024));
            if (!document.RootElement.TryGetProperty("attemptId", out var id) || id.GetString() != attemptId.ToString("D")) return;
            var sample = OperationProgressSample.Read(document.RootElement, File.GetLastWriteTimeUtc(path));
            details.Apply(sample, DateTimeOffset.UtcNow);
            Heading.Text = OperationProgressDetails.Clean(sample.Action);
            Status.Text = sample.Percent is { } percent ? $"本步骤 {percent:0}%" : "正在处理 · 总量暂不可用";
            Progress.IsIndeterminate = sample.Percent is null;
            Progress.Maximum = 100;
            Progress.Value = sample.Percent ?? 0;
            Detail.Text = applicationMode
                ? "控制中心和托盘会在更新期间退出；Novora 业务服务短暂停止后恢复，PostgreSQL 保持运行。"
                : "控制中心和托盘会在替换前退出；Novora 业务服务和 PostgreSQL 保持运行。";
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException) { }
    }

    private UpdateState? ReadClientState()
    {
        try
        {
            var path = Path.Combine(root, "updater", "client-state.json");
            if (!File.Exists(path)) return null;
            var state = JsonSerializer.Deserialize<UpdateState>(UpdatePackage.ReadBounded(path, 64 * 1024), UpdatePackage.Json);
            if (state?.Time >= workerStartedAt && state.AttemptId == attemptId.ToString("D"))
            {
                if (state.Phase == "verified" && !exitRequested)
                {
                    exitRequested = true;
                    _ = RequestClientExitAsync();
                }
                if (state.Phase == "verifying" && !restartRequested) StartTargetControlCenter(state.TargetVersion);
                return state;
            }
            return null;
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException) { return null; }
    }

    private UpdateState? ReadApplicationState()
    {
        try
        {
            var path = Path.Combine(root, "updater", "state.json");
            if (!File.Exists(path)) return null;
            var state = JsonSerializer.Deserialize<UpdateState>(UpdatePackage.ReadBounded(path, 64 * 1024), UpdatePackage.Json);
            return state?.Time >= workerStartedAt && state.AttemptId == attemptId.ToString("D") ? state : null;
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException) { return null; }
    }

    private string? ReadResult()
    {
        try
        {
            var path = Path.Combine(root, "updater", "result.json");
            if (!File.Exists(path)) return null;
            using var document = JsonDocument.Parse(UpdatePackage.ReadBounded(path, 32 * 1024));
            if (!document.RootElement.TryGetProperty("attemptId", out var attempt) || attempt.GetString() != attemptId.ToString("D") ||
                !document.RootElement.TryGetProperty("time", out var time) ||
                !time.TryGetDateTimeOffset(out var writtenAt) || writtenAt < workerStartedAt) return null;
            return document.RootElement.TryGetProperty("error", out var error) ? error.GetString() : null;
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException) { return null; }
    }

    private void ApplyTheme()
    {
        var dark = requestedTheme?.Equals("dark", StringComparison.OrdinalIgnoreCase) == true;
        if (requestedTheme is null or "")
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                dark = key?.GetValue("AppsUseLightTheme") is int value && value == 0;
            }
            catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException or ArgumentException) { }
        }
        Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            Source = new Uri(dark ? "/Themes/Tokens.Dark.xaml" : "/Themes/Tokens.Light.xaml", UriKind.Relative)
        };
    }

    private void Finish(int exitCode, string title, string message, string tone)
    {
        finished = true;
        details.Apply(null, DateTimeOffset.UtcNow, true);
        ExitCode = exitCode;
        Heading.Text = title;
        Status.Text = tone switch { "success" => "已完成", "warning" => "已回退或取消", _ => "需要处理" };
        Detail.Text = message;
        Progress.IsIndeterminate = false;
        Progress.Value = tone == "success" ? 100 : 0;
        CloseButton.IsEnabled = true;
        CloseButton.Focus();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!finished)
        {
            e.Cancel = true;
            WindowState = WindowState.Minimized;
            Status.Text = "更新仍在进行，窗口已最小化；请从任务栏恢复查看。";
        }
        base.OnClosing(e);
    }
}
