using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Novora.Update;

namespace Novora.Updater;

/// <summary>Windows service and process coordination for signed management-component deployment.</summary>
public sealed class WindowsComponentUpdatePlatform : IWindowsComponentUpdatePlatform, IUpdaterReplacementHandoff
{
    private readonly string root;
    private readonly string dataRoot;
    private readonly IProgress<UpdateProgress>? progress;

    public WindowsComponentUpdatePlatform(string root, IProgress<UpdateProgress>? progress = null, string? dataRoot = null)
    {
        this.root = Path.GetFullPath(root);
        this.dataRoot = Path.GetFullPath(dataRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Novora"));
        this.progress = progress;
    }

    public async Task<bool> IsServiceRunningAsync(string serviceName, CancellationToken token)
    {
        var output = await PowerShellAsync($"$service=Get-Service -Name '{Escape(serviceName)}' -ErrorAction Stop; $service.Status", token);
        return output.Trim().Equals("Running", StringComparison.OrdinalIgnoreCase);
    }

    public Task StopServiceAsync(string serviceName, CancellationToken token) =>
        PowerShellAsync($"$service=Get-Service -Name '{Escape(serviceName)}' -ErrorAction Stop; if ($service.Status -ne 'Stopped') {{ Stop-Service -InputObject $service -Force -ErrorAction Stop; $service.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(45)) }}", token);

    public Task StartServiceAsync(string serviceName, CancellationToken token) =>
        PowerShellAsync($"$service=Get-Service -Name '{Escape(serviceName)}' -ErrorAction Stop; if ($service.Status -ne 'Running') {{ Start-Service -InputObject $service -ErrorAction Stop; $service.WaitForStatus('Running',[TimeSpan]::FromSeconds(45)) }}", token);

    public async Task<bool> WaitForServiceHealthyAsync(string serviceName, TimeSpan timeout, CancellationToken token)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (await IsServiceRunningAsync(serviceName, token) && await IsBusinessHealthEndpointHealthyAsync(token)) return true;
            }
            catch (Exception error) when (DateTimeOffset.UtcNow < deadline && error is InvalidOperationException or HttpRequestException or TaskCanceledException or JsonException or IOException) { }
            progress?.Report(new UpdateProgress($"等待 {serviceName} 服务恢复"));
            await Task.Delay(TimeSpan.FromMilliseconds(500), token);
        }
        return false;
    }

    private async Task<bool> IsBusinessHealthEndpointHealthyAsync(CancellationToken token)
    {
        var port = 3000;
        var envPath = Path.Combine(dataRoot, "config", ".env");
        if (File.Exists(envPath))
        {
            var setting = File.ReadLines(envPath).FirstOrDefault(line => line.StartsWith("PORT=", StringComparison.Ordinal));
            if (setting is not null && int.TryParse(setting[5..].Trim().Trim('"', (char)39), out var configured) && configured is > 0 and <= 65535)
                port = configured;
        }

        using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
        using var response = await client.GetAsync($"http://127.0.0.1:{port}/api/health", HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode) return false;
        await using var body = await response.Content.ReadAsStreamAsync(token);
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: token);
        return document.RootElement.TryGetProperty("ok", out var healthy) && healthy.ValueKind == JsonValueKind.True;
    }

    public Task ScheduleAsync(PendingUpdaterReplacement replacement, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var requestedRoot = Path.GetFullPath(replacement.InstallRoot).TrimEnd('\\');
        var currentRoot = root.TrimEnd('\\');
        if (!requestedRoot.Equals(currentRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Updater helper 安装目录与当前安装目录不一致。");
        var helperPath = Path.Combine(root, "updater", "NovoraUpdateHelper.exe");
        if (!File.Exists(helperPath) || (File.GetAttributes(helperPath) & FileAttributes.ReparsePoint) != 0)
            throw new FileNotFoundException("受管更新 helper 不存在或是 reparse point。", helperPath);
        var start = new ProcessStartInfo(helperPath) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.Combine(root, "updater") };
        start.ArgumentList.Add("--journal");
        start.ArgumentList.Add(Path.GetFullPath(replacement.JournalPath));
        start.ArgumentList.Add("--install-root");
        start.ArgumentList.Add(root);
        start.ArgumentList.Add("--parent-pid");
        start.ArgumentList.Add((replacement.ParentProcessId ?? Environment.ProcessId).ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var helper = Process.Start(start) ?? throw new InvalidOperationException("无法启动 NovoraUpdateHelper.exe。");
        return Task.CompletedTask;
    }

    public async Task WaitForParentClosedAsync(int processId, CancellationToken token)
    {
        if (processId <= 0 || processId == Environment.ProcessId)
            throw new ArgumentOutOfRangeException(nameof(processId), "管理组件更新的父进程 PID 无效。", null);

        var deadline = DateTimeOffset.UtcNow.AddMinutes(2);
        while (DateTimeOffset.UtcNow < deadline)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var process = Process.GetProcessById(processId);
                if (process.HasExited) return;
            }
            catch (ArgumentException) { return; }
            catch (InvalidOperationException) { return; }
            await Task.Delay(TimeSpan.FromMilliseconds(250), token);
        }
        throw new TimeoutException("控制中心未在两分钟内退出，已停止部署。");
    }

    private static string Escape(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) || value.Contains('\''))
            throw new ArgumentException("Windows 服务名无效。", nameof(value));
        return value;
    }

    private static async Task<string> PowerShellAsync(string script, CancellationToken token)
    {
        var executable = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        process.StartInfo.ArgumentList.Add("-NoProfile");
        process.StartInfo.ArgumentList.Add("-NonInteractive");
        process.StartInfo.ArgumentList.Add("-ExecutionPolicy");
        process.StartInfo.ArgumentList.Add("Bypass");
        process.StartInfo.ArgumentList.Add("-Command");
        process.StartInfo.ArgumentList.Add("$ErrorActionPreference='Stop'; " + script);
        if (!process.Start()) throw new InvalidOperationException("无法启动 Windows PowerShell。 ");
        var outputTask = process.StandardOutput.ReadToEndAsync(token);
        var errorTask = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "Windows 服务操作失败。" : error.Trim());
        return output;
    }
}
