using System.Diagnostics;
using Novora.Update;

try
{
    var root = Path.GetFullPath(AppContext.BaseDirectory);
    var tray = args.Contains("--tray-host", StringComparer.OrdinalIgnoreCase);
    var executable = ClientLayout.ResolveExecutable(root, tray ? "tray/NovoraTray.exe" : "NovoraLauncher.exe");
    if (Path.GetFullPath(executable).Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("活动客户端目录缺失，请使用安装器修复。");
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)! };
    foreach (var argument in args.Where(a => !a.Equals("--tray-host", StringComparison.OrdinalIgnoreCase))) start.ArgumentList.Add(argument);
    using var child = Process.Start(start) ?? throw new InvalidOperationException("无法启动活动客户端。");
    return 0;
}
catch (Exception error)
{
    MessageBox.Show(error.Message, "Novora 启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
    return 1;
}
