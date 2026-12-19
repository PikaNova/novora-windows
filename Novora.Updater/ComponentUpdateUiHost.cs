using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Novora.Update;

namespace Novora.Updater;

public static class ComponentUpdateUiHost
{
    public static int Run(string root)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        var host = new Session(root);
        app.MainWindow = host.Window;
        app.Run(host.Window);
        return host.ExitCode;
    }

    private sealed class Session
    {
        private readonly string root;
        private readonly string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Novora");
        private readonly string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Novora", "updates", "components");
        private readonly ComponentUpdateWindowModel model;
        private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
        private readonly Dictionary<string, VerifiedComponentRelease> releases = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> current = new(StringComparer.Ordinal);
        private UpdateTrust? trust;
        private Process? worker;
        private bool busy;

        public Session(string root)
        {
            this.root = Path.GetFullPath(root);
            var clientVersion = TryReadClientVersion();
            var components = TryReadComponents();
            var nodeVersion = TryReadNodeVersion();
            current["control-center"] = clientVersion;
            current["web"] = components?.Web.Version;
            current["api"] = components?.Api.Version;
            current["web-api"] = Max(components?.Web.Version, components?.Api.Version);
            current["node-runtime"] = nodeVersion;
            foreach (var item in new[] { "launcher", "service-host", "updater" }) current[item] = TryReadFileVersion(item);

            var rows = new[]
            {
                Row("control-center", "Windows 控制中心", "管理组件的独立部署包尚未发布。"),
                Row("web", "Web", "等待检查。"),
                Row("api", "API / Novora 服务端", "等待检查。"),
                Row("web-api", "Web + API 组合", "等待检查。"),
                Row("launcher", "Launcher", "此组件暂没有独立的在线部署计划。"),
                Row("service-host", "ServiceHost", "此组件暂没有独立的在线部署计划。"),
                Row("updater", "Updater", "Updater 自身替换交接尚未接通。"),
                Row("node-runtime", "Node.js runtime", "运行时签名发布入口尚未接入。")
            };
            model = new ComponentUpdateWindowModel(clientVersion, components?.Web.Version, components?.Api.Version, nodeVersion, rows);
            Window = new ComponentUpdateWindow(model);
            Window.InstallRequested += async (_, _) => await InstallSelectedAsync();
            Window.ChannelChanged += async (_, _) => await CheckAsync();
            Window.LaterRequested += (_, _) => { ExitCode = 0; };
            Window.CloseRequested += (_, _) => { if (worker is { HasExited: false }) worker.Kill(true); };
            Window.Loaded += async (_, _) => await CheckAsync();
            timer.Tick += (_, _) => ReadWorkerProgress();
        }

        public ComponentUpdateWindow Window { get; }
        public int ExitCode { get; private set; } = 1;

        private ComponentUpdateRowModel Row(string id, string label, string notes) =>
            new(id, label, current.GetValueOrDefault(id), null, "尚未检查", notes);

        private async Task CheckAsync()
        {
            if (busy) return;
            busy = true;
            try
            {
                model.SetState(new ComponentUpdateWindowState { Stage = "正在检查组件更新", StageDetail = "验证发布清单签名和组件兼容关系。" });
                trust = ReadTrust();
                using var client = new ComponentReleaseClient();
                var versions = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var pair in current)
                    if (pair.Value is { } version && pair.Key is "web" or "api" or "web-api" or "control-center" or "launcher" or "service-host" or "updater" or "node-runtime")
                        versions[pair.Key] = version;
                var channel = model.Channel == UpdateChannel.Stable ? "stable" : "beta";
                foreach (var component in new[] { "web", "api", "web-api" })
                {
                    var version = current.GetValueOrDefault(component);
                    if (component == "web-api") version = current["web-api"];
                    try
                    {
                        var release = await client.QueryAsync(trust, component, channel, version, UpdatePackage.UpdaterVersion, versions);
                        if (release is null)
                        {
                            var row = Find(component);
                            row.TargetVersion = null;
                            row.Status = "当前已是最新版本";
                            row.Notes = "发布端没有更高的签名版本。";
                            continue;
                        }
                        releases[component] = release;
                        var rowAvailable = Find(component);
                        rowAvailable.TargetVersion = release.Manifest.Version;
                        rowAvailable.Status = release.IsCompatible ? "可更新" : "兼容条件未满足";
                        rowAvailable.Notes = release.CompatibilityIssue ?? release.Manifest.Notes ?? "签名清单验证通过。";
                    }
                    catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
                    {
                        var row = Find(component);
                        row.TargetVersion = null;
                        row.Status = "检查失败";
                        row.Notes = error.Message;
                    }
                }
                foreach (var component in new[] { "control-center", "launcher", "service-host", "updater", "node-runtime" })
                {
                    var row = Find(component);
                    try
                    {
                        var release = await client.QueryAsync(trust, component, channel, current.GetValueOrDefault(component), UpdatePackage.UpdaterVersion, versions);
                        if (release is null)
                        {
                            row.TargetVersion = null;
                            row.Status = "当前已是最新版本";
                            row.Notes = "发布端没有更高的签名版本。";
                        }
                        else
                        {
                            releases[component] = release;
                            row.TargetVersion = release.Manifest.Version;
                            row.Status = release.IsCompatible ? "有更新，部署器未接通" : "兼容条件未满足";
                            row.Notes = release.CompatibilityIssue ?? release.Manifest.Notes ?? "此类组件的安装交接尚未接入。";
                        }
                    }
                    catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
                    {
                        row.Status = "检查失败";
                        row.Notes = error.Message;
                    }
                }
                model.SelectedComponent = model.Components.FirstOrDefault(row => row.Status == "可更新") ?? model.Components.FirstOrDefault();
                model.SetState(new ComponentUpdateWindowState
                {
                    Stage = "检查完成",
                    StageDetail = "Web/API 单组件及组合包已通过客户端验签和版本检查；管理组件与 Node runtime 仍显示各自的部署状态。",
                    IsIndeterminate = false,
                    ProgressPercent = 100
                });
            }
            catch (Exception error)
            {
                model.SetState(new ComponentUpdateWindowState { Stage = "检查失败", StageDetail = error.Message, IsIndeterminate = false });
            }
            finally { busy = false; }
        }

        private async Task InstallSelectedAsync()
        {
            if (busy || trust is null || model.SelectedComponent is not { } selected || selected.Id is not ("web" or "api" or "web-api") || !releases.TryGetValue(selected.Id, out var release))
            {
                model.SetState(new ComponentUpdateWindowState { Stage = "请选择可更新组件", StageDetail = "只有显示“可更新”的 Web、API 或组合包可以安装。", IsIndeterminate = false });
                return;
            }
            if (!release.IsCompatible)
            {
                model.SetState(new ComponentUpdateWindowState { Stage = "组件版本不兼容", StageDetail = release.CompatibilityIssue ?? "当前组件版本不满足签名清单要求。", IsIndeterminate = false });
                return;
            }
            busy = true;
            var channel = release.Manifest.Channel;
            var packageDirectory = Path.Combine(cache, selected.Id, release.Manifest.Version);
            var artifact = Path.Combine(packageDirectory, "release.nvu");
            try
            {
                Directory.CreateDirectory(packageDirectory);
                using (var client = new ComponentReleaseClient())
                {
                    model.SetState(new ComponentUpdateWindowState { Stage = "正在下载", StageDetail = "下载签名清单指定的组件包。" });
                    await client.DownloadAsync(release, artifact, new InlineProgress(progress =>
                        model.SetState(new ComponentUpdateWindowState { Stage = progress.Item, StageDetail = $"{progress.Current:N0} / {progress.Total:N0} 字节", ProgressPercent = progress.Total is > 0 ? progress.Current * 100d / progress.Total.Value : 0, IsIndeterminate = progress.Total is null })), CancellationToken.None);
                }
                var packageRoot = await ImportPackageAsync(selected.Id, artifact, packageDirectory, trust);
                var start = new ProcessStartInfo(Environment.ProcessPath ?? Path.Combine(root, "updater", "NovoraUpdater.exe"))
                {
                    UseShellExecute = true, Verb = "runas", WorkingDirectory = root, WindowStyle = ProcessWindowStyle.Hidden
                };
                start.ArgumentList.Add("--install-components");
                start.ArgumentList.Add("--component-package-root");
                start.ArgumentList.Add(packageRoot);
                worker = Process.Start(start) ?? throw new InvalidOperationException("无法启动管理员组件更新进程。");
                model.SetState(new ComponentUpdateWindowState { Stage = "正在部署", StageDetail = "共享维护事务正在处理组件部署。" });
                timer.Start();
                await worker.WaitForExitAsync();
                timer.Stop();
                ReadWorkerProgress();
                var resultPath = Path.Combine(root, "updater", "result.json");
                var resultText = File.Exists(resultPath) ? await File.ReadAllTextAsync(resultPath) : "更新程序未返回结果文件。";
                if (worker.ExitCode != 0) throw new InvalidOperationException(resultText);
                ExitCode = 0;
                model.SetState(new ComponentUpdateWindowState { Stage = "更新完成", StageDetail = resultText, IsIndeterminate = false, ProgressPercent = 100, RecoveryResult = "共享事务已提交。" });
                Find(selected.Id).Status = "已安装";
                Find(selected.Id).CurrentVersion = release.Manifest.Version;
            }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223)
            {
                model.SetState(new ComponentUpdateWindowState { Stage = "已取消管理员授权", StageDetail = "没有部署组件。", IsIndeterminate = false });
            }
            catch (Exception error)
            {
                model.SetState(new ComponentUpdateWindowState { Stage = "更新失败或已回退", StageDetail = error.Message, IsIndeterminate = false, RecoveryResult = "请查看 updater/result.json 与维护日志。" });
            }
            finally { timer.Stop(); busy = false; }
        }

        private async Task<string> ImportPackageAsync(string component, string artifact, string destinationRoot, UpdateTrust trust)
        {
            var singleDir = Path.Combine(destinationRoot, "worker-package");
            if (Directory.Exists(singleDir)) Directory.Delete(singleDir, true);
            Directory.CreateDirectory(singleDir);
            var manifestCurrent = component switch
            {
                "web" => current["web"]!,
                "api" => current["api"]!,
                _ => current["web-api"]!
            };
            using var archive = ZipFile.OpenRead(artifact);
            if (archive.Entries.Count != 3 || archive.Entries.Any(entry => entry.FullName is not ("release-manifest.json" or "release-manifest.sig" or "payload.zip")))
                throw new InvalidDataException("组件 artifact 必须是标准 .nvu 包。" );
            async Task<byte[]> ReadEntry(string name, int maximum)
            {
                var entry = archive.GetEntry(name) ?? throw new InvalidDataException("组件 artifact 缺少 " + name);
                if (entry.Length > maximum) throw new InvalidDataException("组件 artifact 元数据过大。");
                await using var input = entry.Open();
                using var output = new MemoryStream();
                await input.CopyToAsync(output);
                if (output.Length > maximum) throw new InvalidDataException("组件 artifact 元数据过大。");
                return output.ToArray();
            }
            var manifestBytes = await ReadEntry("release-manifest.json", 64 * 1024);
            var signatureBytes = await ReadEntry("release-manifest.sig", 1024);
            var manifest = UpdatePackage.VerifyManifest(manifestBytes, signatureBytes, trust, manifestCurrent);
            var expectedPayload = component switch { "web" => UpdatePackage.WebPayload, "api" => UpdatePackage.ApiPayload, _ => UpdatePackage.WebApiPayload };
            if (manifest.PayloadType != expectedPayload || manifest.Version != releases[component].Manifest.Version)
                throw new InvalidDataException("组件 artifact 内部清单版本或类型与发布清单不一致。");
            var payload = await ReadEntry("payload.zip", checked((int)Math.Min(int.MaxValue, manifest.Size)));
            var payloadPath = Path.Combine(singleDir, "payload.zip");
            await File.WriteAllBytesAsync(Path.Combine(singleDir, "release-manifest.json"), manifestBytes);
            await File.WriteAllBytesAsync(Path.Combine(singleDir, "release-manifest.sig"), signatureBytes);
            await File.WriteAllBytesAsync(payloadPath, payload);
            await UpdatePackage.VerifyPayloadAsync(payloadPath, manifest, CancellationToken.None);
            if (component == "web-api")
            {
                var combinedDirectory = Path.Combine(destinationRoot, "web-api");
                Directory.CreateDirectory(combinedDirectory);
                foreach (var file in Directory.EnumerateFiles(singleDir)) File.Copy(file, Path.Combine(combinedDirectory, Path.GetFileName(file)), true);
                return destinationRoot;
            }
            Directory.CreateDirectory(Path.Combine(destinationRoot, component));
            foreach (var file in Directory.EnumerateFiles(singleDir)) File.Copy(file, Path.Combine(destinationRoot, component, Path.GetFileName(file)), true);
            return destinationRoot;
        }

        private void ReadWorkerProgress()
        {
            try
            {
                var path = Path.Combine(root, "updater", "progress.json");
                if (!File.Exists(path)) return;
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                var item = document.RootElement.TryGetProperty("item", out var value) ? value.GetString() : null;
                if (!string.IsNullOrWhiteSpace(item))
                    model.SetState(new ComponentUpdateWindowState { Stage = "正在部署", StageDetail = item, IsIndeterminate = true });
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { }
        }

        private UpdateTrust ReadTrust()
        {
            var path = Path.Combine(root, "updater", "trust.json");
            return JsonSerializer.Deserialize<UpdateTrust>(File.ReadAllText(path), UpdatePackage.Json)
                ?? throw new InvalidDataException("缺少组件更新信任配置。请运行带正式签名公钥的完整安装包。");
        }

        private ComponentUpdateRowModel Find(string id) => model.Components.First(row => row.Id == id);
        private ComponentVersionState? TryReadComponents()
        {
            try { return ComponentVersionState.Read(root); }
            catch { return null; }
        }
        private string? TryReadClientVersion()
        {
            try { return UpdatePackage.ReadClientVersion(Path.Combine(root, "NovoraLauncher.exe")); }
            catch { return null; }
        }
        private string? TryReadNodeVersion()
        {
            try
            {
                var path = RuntimeVersionState.ResolveNodePath(root);
                using var process = Process.Start(new ProcessStartInfo(path, "--version") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true });
                if (process is null) return null;
                var value = process.StandardOutput.ReadToEnd().Trim().TrimStart('v');
                process.WaitForExit(5000);
                return value;
            }
            catch { return null; }
        }
        private string? TryReadFileVersion(string component)
        {
            var path = component switch
            {
                "service-host" => Path.Combine(root, "NovoraServiceHost.exe"),
                "updater" => Path.Combine(root, "updater", "NovoraUpdater.exe"),
                _ => Path.Combine(root, "NovoraLauncher.exe")
            };
            if (!File.Exists(path)) return null;
            var version = FileVersionInfo.GetVersionInfo(path).ProductVersion ?? FileVersionInfo.GetVersionInfo(path).FileVersion;
            var match = System.Text.RegularExpressions.Regex.Match(version ?? "", @"\d+\.\d+\.\d+");
            return match.Success ? match.Value : null;
        }
        private static string? Max(string? left, string? right) => left is null ? right : right is null ? left : UpdatePackage.ParseVersion(left) >= UpdatePackage.ParseVersion(right) ? left : right;
    }

    private sealed class InlineProgress(Action<UpdateProgress> report) : IProgress<UpdateProgress>
    {
        public void Report(UpdateProgress value) => report(value);
    }
}
