using System.Diagnostics;
using Novora.Update;

namespace Novora.Updater;

/// <summary>Adapts Node runtime replacement to Novora's Windows service lifecycle.</summary>
internal sealed class NodeRuntimeUpdatePlatform : IUpdatePlatform
{
    private readonly string root;
    private readonly WindowsPlatform health;
    private readonly long requiredBytes;
    private readonly bool recovery;
    private bool serviceWasRunning;

    public NodeRuntimeUpdatePlatform(string installRoot, string dataRoot, long artifactSize,
        IProgress<UpdateProgress>? progress, bool recovery = false)
    {
        if (artifactSize < 0) throw new ArgumentOutOfRangeException(nameof(artifactSize));
        root = Path.GetFullPath(installRoot);
        health = new WindowsPlatform(root, Path.GetFullPath(dataRoot), progress ?? new SilentProgress());
        requiredBytes = checked(artifactSize * 4);
        this.recovery = recovery;
    }

    public bool ServiceWasRunning => serviceWasRunning;

    public async Task PreflightAsync()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Node.js 运行时更新仅支持 Windows。");
        if (!Environment.Is64BitProcess) throw new InvalidOperationException("更新程序需要 Windows x64。");
        var state = (await RunPowerShellAsync("$s=Get-Service Novora; if ($s.Status -notin @('Running','Stopped')) { throw 'Novora 服务正在切换状态，请稍后重试。' }; $s.Status.ToString()", TimeSpan.FromSeconds(15))).Trim();
        serviceWasRunning = state.Equals("Running", StringComparison.OrdinalIgnoreCase);
        var driveRoot = Path.GetPathRoot(root) ?? throw new InvalidOperationException("无法确定安装磁盘。");
        if (!recovery && new DriveInfo(driveRoot).AvailableFreeSpace < Math.Max(requiredBytes, 256L * 1024 * 1024))
            throw new IOException("安装磁盘可用空间不足，无法安全暂存 Node.js 运行时。");
        if (!recovery && serviceWasRunning)
        {
            var appVersion = File.Exists(ComponentVersionState.PathFor(root))
                ? ComponentVersionState.Read(root).Api.Version
                : UpdateEngine.ReadActive(root).Version;
            if (!await health.HealthyAsync(appVersion))
                throw new InvalidOperationException("当前 Novora 服务健康检查未通过，请先修复服务。");
        }
    }

    public Task BackupAsync() => Task.CompletedTask;
    public Task MigrateAsync(string directory, ReleaseManifest manifest) => Task.CompletedTask;

    public async Task StopAsync() => _ = await RunPowerShellAsync(
        "Stop-Service Novora -Force; (Get-Service Novora).WaitForStatus('Stopped',[TimeSpan]::FromSeconds(45))",
        TimeSpan.FromSeconds(60));

    public async Task StartAsync() => _ = await RunPowerShellAsync(
        "Start-Service Novora; (Get-Service Novora).WaitForStatus('Running',[TimeSpan]::FromSeconds(45))",
        TimeSpan.FromSeconds(60));

    public Task<bool> HealthyAsync(string expectedVersion) => health.HealthyAsync(expectedVersion);

    private static async Task<string> RunPowerShellAsync(string command, TimeSpan timeout)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", command })
            process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            var output = await outputTask;
            var error = await errorTask;
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Novora 服务操作失败（{process.ExitCode}）：{error.Trim()}");
            return output;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            throw new TimeoutException("Novora 服务操作超时。");
        }
    }

    private sealed class SilentProgress : IProgress<UpdateProgress>
    {
        public void Report(UpdateProgress value) { }
    }
}
