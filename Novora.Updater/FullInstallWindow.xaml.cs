using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Windows;
using System.Windows.Threading;

namespace Novora.Updater;

public partial class FullInstallWindow : Window
{
    private readonly FullInstallWindowOptions options;
    private readonly FullInstallWindowModel model;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DateTimeOffset startedAt;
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
        var exitCode = 1;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var application = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                var window = new FullInstallWindow(options);
                application.Run(window);
                exitCode = window.ExitCode;
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("完整安装窗口启动失败。", failure);
        return exitCode;
    }
    private async Task StartWorkerAsync()
    {
        try
        {
            var workerPath = Path.Combine(options.AttemptRoot!, "updater", "NovoraUpdater.exe");
            if (!File.Exists(workerPath)) throw new FileNotFoundException("暂存安装包缺少管理员安装程序。", workerPath);
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new UnauthorizedAccessException("请从 Novora 安装包打开安装窗口。");
            LocalInstallHandoff.ReadForFullInstallUi(options);

            var start = new ProcessStartInfo(workerPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = options.AttemptRoot!
            };
            foreach (var arg in new[]
            {
                "--offline-full-install",
                "--install-root", options.InstallRoot!,
                "--data-root", options.DataRoot!,
                "--attempt-dir", options.AttemptRoot!,
                "--version", options.TargetVersion!,
                "--install-kind", options.InstallKind!,
                "--attempt-id", options.AttemptId!
            }) start.ArgumentList.Add(arg);
            if (options.Silent) { start.ArgumentList.Add("--silent"); start.ArgumentList.Add("true"); }

            using var worker = Process.Start(start) ?? throw new InvalidOperationException("无法启动管理员安装事务。");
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
        catch (Exception error)
        {
            Fail("启动安装", error.Message, "安装未执行或未能确认结果。", 1);
        }
    }

    private void ReadProgress()
    {
        var snapshot = FullInstallProgressReader.Read(options, startedAt);
        model.Apply(snapshot);
    }

    private void Finish()
    {
        if (finished) return;
        finished = true;
        timer.Stop();
        CloseButton.Content = model.IsSuccess ? "完成" : model.IsTerminal && !model.IsFailure ? "继续" : "关闭";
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
        Close();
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
