using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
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
    private bool extractingPayload;
    private int payloadFilesCompleted;
    private int payloadFilesTotal;
    private string currentPhase = "启动安装";
    private string? requestedTheme;

    public int ExitCode { get; private set; } = 1;
    public FullInstallWindowModel Model => model;

    public FullInstallWindow(FullInstallWindowOptions options)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        startedAt = options.ObserveOnly
            ? LocalInstallHandoff.ReadForFullInstallUi(options).ConfirmedAt
            : options.StartedAt ?? DateTimeOffset.UtcNow;
        model = new FullInstallWindowModel(options.TargetVersion, options.LogPath);
        InitializeComponent();
        DataContext = model;
        if (options.ObserveOnly)
        {
            CloseButton.Content = "关闭进度窗口";
            CloseButton.IsEnabled = true;
            WindowHint.Text = $"关闭窗口不会停止后台安装。可在 {Path.Combine(options.DataRoot!, "Updates")} 中双击本次“安装进度”快捷方式重连。";
        }
        requestedTheme = Environment.GetEnvironmentVariable("NOVORA_UI_THEME");
        ApplyTheme();
        Loaded += async (_, _) =>
        {
            timer.Start();
            ReadProgress();
            if (!options.ObserveOnly) await StartWorkerAsync();
        };
        ContentRendered += (_, _) => NotifySetupWindowReady();
        timer.Tick += (_, _) => ReadProgress();
    }

    private static void NotifySetupWindowReady()
    {
        var eventName = Environment.GetEnvironmentVariable("NOVORA_SETUP_WINDOW_READY_EVENT");
        if (string.IsNullOrEmpty(eventName)) return;
        try
        {
            if (EventWaitHandle.TryOpenExisting(eventName, out var ready))
            {
                using (ready) ready.Set();
            }
        }
        catch (UnauthorizedAccessException error) { Trace.TraceWarning($"Setup window acknowledgement failed: {error.Message}"); }
    }

    public static int Run(FullInstallWindowOptions options)
    {
        var exitCode = 1;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                // One observer per attempt. Its mutex is independent from the Host's
                // transaction lock; closing this window never cancels the Host.
                using var observer = new Mutex(false, "Local\\Novora.FullInstallObserver." + options.AttemptId);
                bool acquired;
                try { acquired = observer.WaitOne(0); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired)
                {
                    MessageBox.Show("本次安装的进度窗口已打开，请从任务栏切换查看。", "Novora", MessageBoxButton.OK, MessageBoxImage.Information);
                    exitCode = 11;
                    return;
                }
                try
                {
                    var application = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                    var window = new FullInstallWindow(options);
                    application.Run(window);
                    exitCode = window.ExitCode;
                }
                finally { observer.ReleaseMutex(); }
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
            // Compatibility only: new installers stage all files through Inno before handoff.
            // Retain extraction for attempts created by older installers.
            if (options.InstallKind == "existing" && File.Exists(Path.Combine(options.AttemptRoot!, "installer-payload.zip")))
            {
                currentPhase = "展开新版载荷";
                extractingPayload = true;
                var extractionProgress = new Progress<PayloadExtractionProgress>(progress =>
                {
                    payloadFilesCompleted = progress.Current;
                    payloadFilesTotal = progress.Total;
                });
                try { await Task.Run(() => ExtractPayloadArchive(options.AttemptRoot!, extractionProgress)); }
                finally { extractingPayload = false; }
            }

            currentPhase = "启动管理员事务";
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
            Fail(currentPhase, error.Message, "安装未执行或未能确认结果。", 1);
        }
    }

    private sealed record PayloadExtractionProgress(int Current, int Total, string EntryName);

    private static void ExtractPayloadArchive(string attemptRoot, IProgress<PayloadExtractionProgress> progress)
    {
        var root = Path.GetFullPath(attemptRoot);
        var archivePath = Path.Combine(root, "installer-payload.zip");
        if (!File.Exists(archivePath)) throw new FileNotFoundException("安装暂存目录缺少新版载荷归档。", archivePath);
        using var archive = ZipFile.OpenRead(archivePath);
        var files = archive.Entries.Where(entry => !string.IsNullOrEmpty(entry.Name)).ToArray();
        if (files.Length == 0) throw new InvalidDataException("新版安装载荷为空。");
        var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var completed = 0;
        progress.Report(new PayloadExtractionProgress(0, files.Length, ""));
        foreach (var entry in archive.Entries)
        {
            var relative = entry.FullName.Replace('\\', '/');
            var segments = relative.TrimEnd('/').Split('/');
            if (relative.Length == 0 || relative.StartsWith("/", StringComparison.Ordinal) || Path.IsPathRooted(relative) ||
                segments.Any(segment => segment is "" or "." or ".." || segment.Contains(':')) ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException("新版载荷包含无效或越界路径，未开始移除旧版本。");
            relative = relative.Replace('/', Path.DirectorySeparatorChar);
            var destination = Path.GetFullPath(Path.Combine(root, relative));
            if (!destination.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) || !seen.Add(relative))
                throw new InvalidDataException("新版载荷包含重复或越界文件，未开始移除旧版本。");
            if (entry.FullName.EndsWith("/", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(destination);
                continue;
            }
            var parent = Path.GetDirectoryName(destination)!;
            Directory.CreateDirectory(parent);
            for (var current = parent; current.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                !current.Equals(root, StringComparison.OrdinalIgnoreCase); current = Path.GetDirectoryName(current)!)
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("新版载荷目标目录包含重解析点，未开始移除旧版本。");
            using var source = entry.Open();
            using var target = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
            source.CopyTo(target);
            progress.Report(new PayloadExtractionProgress(++completed, files.Length, relative));
        }
        if (completed != files.Length) throw new InvalidDataException("新版载荷解包不完整，未开始移除旧版本。");
        File.Delete(archivePath);
        if (File.Exists(archivePath)) throw new IOException("新版载荷归档无法清理，未开始移除旧版本。");
    }

    private void ReadProgress()
    {
        if (extractingPayload)
        {
            var action = payloadFilesTotal > 0
                ? $"正在展开新版载荷（{payloadFilesCompleted}/{payloadFilesTotal}）"
                : "正在读取新版安装载荷";
            var percent = payloadFilesTotal > 0 ? payloadFilesCompleted * 100d / payloadFilesTotal : (double?)null;
            model.Apply(new FullInstallProgressSnapshot(FullInstallStage.ReplaceProgram, "替换程序", action,
                options.TargetVersion, "running", DateTimeOffset.UtcNow - startedAt, percent, false, false, false,
                null, null, null, options.LogPath, null));
            return;
        }
        var snapshot = FullInstallProgressReader.Read(options, startedAt);
        model.Apply(snapshot);
        if (!options.ObserveOnly) return;
        if (FullInstallObserver.CanFinish(snapshot))
        {
            ExitCode = snapshot.IsSuccess ? 0 : snapshot.IsFailure ? 1 : 10;
            Finish();
        }
        else if (!FullInstallObserver.IsOwnerRunning(options.OwnerProcessId!.Value, options.OwnerStartTicks!.Value))
            Fail("后台安装事务", "后台交接已退出，但尚未确认本次安装终态。请保留恢复材料并查看维护日志。", "可通过原安装包执行恢复。", 1);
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
        // Older installers still let this window extract/start the worker.
        if (!finished && !options.ObserveOnly)
        {
            e.Cancel = true;
            WindowState = WindowState.Minimized;
        }
        else
        {
            if (!finished) ExitCode = 11; // Detached, never a success receipt.
            timer.Stop();
        }
        base.OnClosing(e);
    }
}
