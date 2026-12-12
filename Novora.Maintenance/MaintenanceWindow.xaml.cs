using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using System.Windows.Threading;

namespace Novora.Maintenance;

internal sealed partial class MaintenanceWindow : Window
{
    private readonly MaintenanceOperation operation;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    public int ExitCode { get; private set; } = 1;

    internal MaintenanceWindow(MaintenanceOperation operation)
    {
        InitializeComponent();
        ApplyTheme();
        this.operation = operation;
        timer.Tick += (_, _) => UpdateView();
        Loaded += (_, _) =>
        {
            try { operation.Start(); timer.Start(); UpdateView(); }
            catch (Exception error) { operation.FailStart(error); UpdateView(); }
        };
    }

    private void ApplyTheme()
    {
        var dark = SystemPrefersDark();
        Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            Source = new Uri(dark ? "/Themes/Tokens.Dark.xaml" : "/Themes/Tokens.Light.xaml", UriKind.Relative)
        };
    }

    private static bool SystemPrefersDark()
    {
        var requested = Environment.GetEnvironmentVariable("NOVORA_UI_THEME");
        if (requested?.Equals("dark", StringComparison.OrdinalIgnoreCase) == true) return true;
        if (requested?.Equals("light", StringComparison.OrdinalIgnoreCase) == true) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    private void Logs_Click(object sender, RoutedEventArgs e)
    {
        var path = Path.Combine(operation.DataRoot, "logs");
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        RetryButton.IsEnabled = false;
        operation.RetryCurrentStep();
        timer.Start();
        UpdateView();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (operation.AwaitingDecision) operation.ExitAfterFailure();
        else if (operation.Finished) Close();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!operation.Finished) e.Cancel = true;
    }

    private void FailureDetails_Expanded(object sender, RoutedEventArgs e) => Height = 420;

    private void FailureDetails_Collapsed(object sender, RoutedEventArgs e) => Height = 280;

    private void UpdateView()
    {
        operation.Refresh();
        Heading.Text = StageTitle(operation.Stage);
        var progressTotal = operation.BytesTotal > 0 ? operation.BytesTotal :
            operation.FilesTotal > 0 ? operation.FilesTotal : operation.Total;
        var progressCurrent = operation.BytesTotal > 0 ? operation.BytesCurrent :
            operation.FilesTotal > 0 ? operation.FilesCurrent : operation.Current;
        Progress.IsIndeterminate = progressTotal <= 0;
        if (!Progress.IsIndeterminate) Progress.Value = Math.Clamp(progressCurrent * 100d / progressTotal, 0, 100);

        var count = operation.FilesTotal > 0
            ? $" · 文件 {operation.FilesCurrent} / {operation.FilesTotal}"
            : operation.Total > 0 ? $" · {operation.Current} / {operation.Total}" : "";
        var size = operation.BytesCurrent > 0 && operation.Stage == "backup"
            ? $" · 已处理 {FormatBytes(operation.BytesCurrent)}"
            : operation.Stage == "deploy" && operation.BytesTotal > 0
                ? $" · {FormatBytes(operation.BytesCurrent)} / {FormatBytes(operation.BytesTotal)}"
                : operation.BytesTotal > 0
                    ? $" · {FormatBytes(operation.BytesCurrent)} / {FormatBytes(operation.BytesTotal)}" : "";
        var failed = operation.Status == "failed" || operation.AwaitingDecision;
        Status.Text = $"{(operation.AwaitingDecision ? "需要处理" : StatusTitle(operation.Status))}{count}{size}";
        Detail.Text = operation.Item;

        FailureDetails.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        if (failed)
        {
            FailureMessage.Text = string.IsNullOrWhiteSpace(operation.Message)
                ? "请查看日志了解原因。"
                : operation.Message;
            PreflightReport.Text = operation.PreflightReport;
            PreflightReport.Visibility = string.IsNullOrWhiteSpace(operation.PreflightReport)
                ? Visibility.Collapsed : Visibility.Visible;
            LogPath.Text = $"日志：{Path.Combine(operation.DataRoot, "logs")}";
            var hasRecoveryCommand = operation.HasRecoveryCommand && !string.IsNullOrWhiteSpace(operation.RecoveryCommand);
            RecoveryLabel.Visibility = hasRecoveryCommand ? Visibility.Visible : Visibility.Collapsed;
            RecoveryCommand.Visibility = hasRecoveryCommand ? Visibility.Visible : Visibility.Collapsed;
            RecoveryCommand.Text = hasRecoveryCommand ? operation.RecoveryCommand : "";
        }
        Logs.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        RetryButton.IsEnabled = operation.CanRetry;
        CloseButton.Content = operation.AwaitingDecision ? "结束操作" : "关闭";
        CloseButton.IsEnabled = operation.AwaitingDecision || operation.Finished && operation.Status == "failed";
        if (operation.Finished)
        {
            ExitCode = operation.ExitCode;
            timer.Stop();
            if (operation.Status == "succeeded") Close();
        }
    }

    private static string FormatBytes(long bytes) => bytes < 1024 * 1024
        ? $"{bytes / 1024d:0.0} KB" : $"{bytes / (1024d * 1024):0.0} MB";

    private static string StageTitle(string stage) => stage switch
    {
        "preflight" => "正在准备", "protection" or "backup" => "正在保护现有数据",
        "upgrade" => "正在关闭 Novora", "snapshot" => "正在保存当前版本",
        "deploy" => "正在安装程序文件", "repair" => "正在修复 Novora",
        "recovery" => "正在恢复 Novora", "health" => "正在检查 Novora",
        "runtime" => "正在准备运行环境", "database" => "正在准备数据库",
        "service" => "正在启动 Novora", "shortcuts" => "正在完成设置",
        "cleanup" => "正在清理临时文件", "complete" => "已完成",
        "install" => "正在安装 Novora", _ => "正在进行维护操作"
    };

    private static string StatusTitle(string status) => status switch
    {
        "running" => "进行中", "succeeded" => "已完成", "failed" => "未完成", _ => "等待状态"
    };
}
