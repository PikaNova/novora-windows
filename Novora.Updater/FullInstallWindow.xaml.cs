using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace Novora.Updater;

public partial class FullInstallWindow : Window
{
    private readonly FullInstallWindowOptions options;
    private readonly FullInstallWindowModel model;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DateTimeOffset startedAt;
    private Process? worker;
    private bool finished;
    private bool finalizing;
    private bool waitingForSetup;
    private string? requestedTheme;

    public int ExitCode { get; private set; } = 1;
    public FullInstallWindowModel Model => model;

    public FullInstallWindow(FullInstallWindowOptions options)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        startedAt = options.StartedAt ?? DateTimeOffset.UtcNow;
        model = new FullInstallWindowModel(options.TargetVersion, options.LogPath);
        InitializeComponent();
        DataContext = model;
        requestedTheme = Environment.GetEnvironmentVariable("NOVORA_UI_THEME");
        ApplyTheme();
        ContentRendered += (_, _) => WriteUiReadyMarker();
        Loaded += async (_, _) =>
        {
            ReadProgress();
            timer.Start();
            await StartWorkerAsync();
        };
        timer.Tick += (_, _) => ReadProgress();
    }

    public static int Run(FullInstallWindowOptions options)
    {
        var arguments = Environment.GetCommandLineArgs().Skip(1).ToArray();
        if (arguments.Any(argument => argument.Equals("--full-install-ui", StringComparison.OrdinalIgnoreCase)))
            options = FullInstallWindowOptions.Parse(arguments);
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new FullInstallWindow(options);
        application.MainWindow = window;
        application.Run(window);
        return window.ExitCode;
    }

    public static int Run(string[] arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return Run(FullInstallWindowOptions.Parse(["--full-install-ui", .. arguments]));
    }
    private void WriteUiReadyMarker()
    {
        if (string.IsNullOrWhiteSpace(options.UiReadyPath)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(options.UiReadyPath)!);
        File.WriteAllText(options.UiReadyPath, JsonSerializer.Serialize(new { ready = true, time = DateTimeOffset.UtcNow, processId = Environment.ProcessId }));
    }

    private async Task StartWorkerAsync()
    {
        try
        {
            if (options.SetupProcessId is int setupPid)
            {
                waitingForSetup = true;
                model.Apply(new FullInstallProgressSnapshot(FullInstallStage.PrepareAndClose, "准备与关闭旧版",
                    "安装窗口已打开，正在由 Inno 准备新版安装载荷", options.TargetVersion, "running", TimeSpan.Zero,
                    null, false, false, false, null, null, null, options.LogPath, null));
                using var setup = Process.GetProcessById(setupPid);
                await setup.WaitForExitAsync();
                if (setup.ExitCode != 0) throw new InvalidOperationException($"Inno 安装载荷准备失败（退出码 {setup.ExitCode}），旧版未卸载。");
                waitingForSetup = false;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(options.ProgressPath)!);
            TryDelete(options.ProgressPath);
            TryDelete(options.ResultPath!);
            var workerPath = Path.Combine(options.StagingRoot!, "updater", "NovoraUpdater.exe");
            if (!File.Exists(workerPath)) throw new FileNotFoundException("暂存安装包缺少管理员安装程序。", workerPath);

            var start = new ProcessStartInfo(workerPath)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = options.StagingRoot!
            };
            foreach (var arg in new[]
            {
                "--offline-full-install",
                "--install-root", options.InstallRoot!,
                "--data-root", options.DataRoot!,
                "--staging-root", options.StagingRoot!,
                "--version", options.TargetVersion!,
                "--install-kind", options.InstallKind!,
                "--attempt-id", options.AttemptId!
            }) start.ArgumentList.Add(arg);
            if (options.Silent) { start.ArgumentList.Add("--silent"); start.ArgumentList.Add("true"); }

            worker = Process.Start(start) ?? throw new InvalidOperationException("无法启动管理员安装事务。");
            await worker.WaitForExitAsync();
            finalizing = true;
            ReadProgress();
            var snapshot = FullInstallProgressReader.Read(options, startedAt);
            if (!snapshot.IsTerminal)
            {
                var result = FullInstallProgressReader.ReadResult(options);
                if (result is null)
                    throw new InvalidOperationException($"安装程序已退出（代码 {worker.ExitCode}），但未写入本次安装结果。");
                model.Apply(result);
                snapshot = result;
            }
            if (snapshot.IsSuccess)
            {
                model.Apply(snapshot with { Stage = FullInstallStage.VerifyAndStart, StageLabel = "验证并启动",
                    Action = "正在启动新版控制中心与托盘", Status = "running", Elapsed = DateTimeOffset.UtcNow - startedAt,
                    Percent = null, IsTerminal = false, IsSuccess = false, IsFailure = false, ResultText = null,
                    FailureStage = null, FailureReason = null });
                try
                {
                    await StartNovoraClientsAsync();
                    snapshot = snapshot with { Stage = FullInstallStage.VerifyAndStart, StageLabel = "验证并启动",
                        Action = "新版控制中心与托盘已启动", Elapsed = DateTimeOffset.UtcNow - startedAt };
                }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    snapshot = snapshot with { Stage = FullInstallStage.VerifyAndStart, StageLabel = "验证并启动",
                        Action = "新版安装已完成，但启动未确认", Status = "failed", IsSuccess = false, IsFailure = true,
                        FailureStage = "验证并启动", FailureReason = error.Message, Elapsed = DateTimeOffset.UtcNow - startedAt };
                }
                model.Apply(snapshot);
                CleanupStaging();
                ExitCode = snapshot.IsSuccess ? 0 : 1;
            }
            else ExitCode = worker.ExitCode == 0 ? 1 : worker.ExitCode;
            Finish();
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            Fail("管理员授权", "用户取消了管理员授权，安装尚未开始。", "安装未执行。", 1);
        }
        catch (Exception error)
        {
            Fail("启动安装", error.Message, "安装未执行或未能确认结果。", 1);
        }
    }

    private void ReadProgress()
    {
        if (finalizing) return;
        if (waitingForSetup) {
            model.Apply(new FullInstallProgressSnapshot(FullInstallStage.PrepareAndClose, "准备与关闭旧版",
                "安装窗口已打开，正在由 Inno 准备新版安装载荷", options.TargetVersion, "running", DateTimeOffset.UtcNow - startedAt,
                null, false, false, false, null, null, null, options.LogPath, null));
            return;
        }
        var snapshot = FullInstallProgressReader.Read(options, startedAt);
        model.Apply(snapshot);
        if (snapshot.IsTerminal) Finish();
    }

    private void CleanupStaging()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(options.UiReadyPath)) File.Delete(options.UiReadyPath);
            if (Directory.Exists(options.StagingRoot)) Directory.Delete(options.StagingRoot, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            model.Apply(new FullInstallProgressSnapshot(FullInstallStage.VerifyAndStart, "验证并启动",
                "安装已完成，临时安装载荷清理未完成", options.TargetVersion, "succeeded", DateTimeOffset.UtcNow - startedAt,
                null, true, true, false, "Novora 已安装；部分临时安装文件未能清理。", null, null, options.LogPath, null));
        }
    }

    private void Finish()
    {
        if (finished) return;
        finished = true;
        timer.Stop();
        CloseButton.Content = model.IsSuccess || model.FailureStage == "验证并启动" ? "打开 Novora" : "关闭";
        CloseButton.IsEnabled = true;
        CloseButton.Focus();
    }

    private void Fail(string stage, string reason, string rollback, int exitCode)
    {
        model.Apply(new FullInstallProgressSnapshot(
            FullInstallStage.PrepareAndClose, stage, reason, options.TargetVersion, "failed", DateTimeOffset.UtcNow - startedAt,
            null, true, false, true, null, stage, reason, options.LogPath, rollback));
        ExitCode = exitCode;
        Finish();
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

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (model.IsSuccess || model.FailureStage == "验证并启动") TryOpenNovora();
        Close();
    }

    private void TryOpenNovora()
    {
        if (string.IsNullOrWhiteSpace(options.InstallRoot)) return;
        var launcher = Path.Combine(options.InstallRoot, "NovoraLauncher.exe");
        if (!File.Exists(launcher)) return;
        try
        {
            Process.Start(new ProcessStartInfo(launcher, "--tray-host") { UseShellExecute = true, WorkingDirectory = options.InstallRoot });
            Process.Start(new ProcessStartInfo(launcher) { UseShellExecute = true, WorkingDirectory = options.InstallRoot });
        }
        catch (Win32Exception) { }
    }


    private async Task StartNovoraClientsAsync()
    {
        var installRoot = options.InstallRoot ?? throw new InvalidOperationException("安装目录缺失。");
        var launcher = Path.Combine(installRoot, "NovoraLauncher.exe");
        var tray = Path.Combine(installRoot, "tray", "NovoraTray.exe");
        if (!File.Exists(launcher) || !File.Exists(tray))
            throw new FileNotFoundException("新版控制中心或托盘程序不存在，无法确认启动。");

        using var controlCenter = Process.Start(new ProcessStartInfo(launcher)
        {
            UseShellExecute = true,
            WorkingDirectory = installRoot
        }) ?? throw new InvalidOperationException("无法启动新版控制中心。");
        try { controlCenter.WaitForInputIdle(15000); }
        catch (InvalidOperationException) when (controlCenter.HasExited) { throw new InvalidOperationException("新版控制中心启动后立即退出。"); }

        Process.Start(new ProcessStartInfo(launcher, "--tray-host")
        {
            UseShellExecute = true,
            WorkingDirectory = installRoot
        })?.Dispose();

        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            foreach (var process in Process.GetProcessesByName("NovoraTray"))
            {
                using (process)
                {
                    try
                    {
                        if (string.Equals(Path.GetFullPath(process.MainModule?.FileName ?? ""), Path.GetFullPath(tray), StringComparison.OrdinalIgnoreCase))
                            return;
                    }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }
                }
            }
            await Task.Delay(250);
        }
        throw new InvalidOperationException("新版控制中心已启动，但未确认新版托盘进程。");
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (FileNotFoundException) { }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!finished)
        {
            e.Cancel = true;
            WindowState = WindowState.Minimized;
        }
        base.OnClosing(e);
    }
}
