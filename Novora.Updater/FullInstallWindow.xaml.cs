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
    private async Task StartWorkerAsync()
    {
        try
        {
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
            ExitCode = worker.ExitCode == 0 && snapshot.IsSuccess ? 0 : worker.ExitCode == 0 ? 1 : worker.ExitCode;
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
        var snapshot = FullInstallProgressReader.Read(options, startedAt);
        model.Apply(snapshot);
        if (snapshot.IsTerminal) Finish();
    }

    private void Finish()
    {
        if (finished) return;
        finished = true;
        timer.Stop();
        CloseButton.Content = model.IsSuccess ? "打开 Novora" : "关闭";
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
        if (model.IsSuccess) TryOpenNovora();
        Close();
    }

    private void TryOpenNovora()
    {
        if (string.IsNullOrWhiteSpace(options.InstallRoot)) return;
        var candidates = new[] { "Novora.Launcher.exe", "Novora.ControlCenter.exe" };
        var executable = candidates.Select(name => Path.Combine(options.InstallRoot, name)).FirstOrDefault(File.Exists);
        if (executable is null) return;
        try { Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true, WorkingDirectory = options.InstallRoot }); }
        catch (Win32Exception) { }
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
