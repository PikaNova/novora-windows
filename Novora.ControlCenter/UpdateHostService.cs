using System.Diagnostics;
using System.IO;

namespace Novora.ControlCenter;

public sealed class UpdateHostService
{
    private readonly Func<Task<bool>>? canInstallAsync;

    public UpdateHostService(Func<Task<bool>>? canInstallAsync = null)
    {
        this.canInstallAsync = canInstallAsync;
    }

    public Task<bool> CanInstallAsync() => canInstallAsync?.Invoke() ?? Task.FromResult(false);

    public static Process StartElevated(string executablePath, IEnumerable<string> arguments, string workingDirectory)
    {
        var start = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = workingDirectory,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("无法启动更新程序。");
    }

    public static void RevealFile(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("文件不存在。", path);
        Process.Start(new ProcessStartInfo("explorer.exe")
        {
            UseShellExecute = false,
            ArgumentList = { "/select,", path }
        });
    }
}
