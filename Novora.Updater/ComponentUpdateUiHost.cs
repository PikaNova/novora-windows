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
    public static int Run(string root, string[] args)
    {
        var exitCode = 1;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                var host = new Session(root, args);
                app.MainWindow = host.Window;
                app.Run(host.Window);
                exitCode = host.ExitCode;
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("组件更新窗口启动失败。", failure);
        return exitCode;
    }

    private sealed record WebApiControlCenterCompositeJournal(string Id, string Component, string ControlCenterVersion,
        string WebApiVersion, string Phase, string? Detail, DateTimeOffset UpdatedAt);

    private sealed class Session
    {
        private readonly string root;
        private readonly string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Novora");
        private readonly string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Novora", "updates", "components");
        private readonly ComponentUpdateWindowModel model;
        private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
        private readonly Dictionary<string, VerifiedComponentRelease> releases = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> current = new(StringComparer.Ordinal);
        private readonly string compositeJournalPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Novora", "updates", "components", "web-api-control-center-composite.json");
        private readonly int? controlCenterProcessId;
        private UpdateTrust? trust;
        private Process? worker;
        private string? activeAttemptId;
        private bool busy;

        public Session(string root, string[] args)
        {
            this.root = Path.GetFullPath(root);
            if (args.Length > 2 || args.Length == 1 || args.Length == 2 && (args[0] != "--parent-pid" || !int.TryParse(args[1], out var parentPid) || parentPid <= 0))
                throw new ArgumentException("组件更新窗口启动参数无效。");
            controlCenterProcessId = args.Length == 2 ? int.Parse(args[1]) : null;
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
                Row("control-center", "Windows 控制中心", "等待检查。"),
                Row("web", "Web", "等待检查。"),
                Row("api", "API / Novora 服务端", "等待检查。"),
                Row("web-api", "Web + API 组合", "等待检查。"),
                Row("launcher", "Launcher", "等待检查。"),
                Row("service-host", "ServiceHost", "等待检查。"),
                Row("updater", "Updater", "等待检查。"),
                Row("node-runtime", "Node.js runtime", "等待检查。")
            };
            model = new ComponentUpdateWindowModel(clientVersion, components?.Web.Version, components?.Api.Version, nodeVersion, rows,
                managementVersions: current);
            Window = new ComponentUpdateWindow(model);
            Window.InstallRequested += async (_, _) => await InstallSelectedAsync();
            Window.ChannelChanged += async (_, _) => await CheckAsync();
            Window.LaterRequested += (_, _) => { ExitCode = 0; };
            Window.CloseRequested += (_, _) => { if (worker is { HasExited: false }) worker.Kill(true); };
            Window.Loaded += async (_, _) => await CheckAsync();
            timer.Tick += (_, _) => { model.Details.Apply(null, DateTimeOffset.UtcNow); ReadWorkerProgress(); };
        }

        public ComponentUpdateWindow Window { get; }
        public int ExitCode { get; private set; } = 1;

        private ComponentUpdateRowModel Row(string id, string label, string notes) =>
            new(id, label, current.GetValueOrDefault(id), null, "尚未检查", notes,
                availableMethods: [ComponentUpdateMethod.Full]);

        private async Task CheckAsync()
        {
            if (busy) return;
            busy = true;
            try
            {
                releases.Clear();
                model.SetState(new ComponentUpdateWindowState { Stage = "正在检查组件更新", StageDetail = "验证发布清单签名和组件兼容关系。" });
                trust = ReadTrust();
                using var client = new ComponentReleaseClient();
                var versions = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var pair in current)
                    if (pair.Value is { } version && pair.Key is "web" or "api" or "web-api" or "control-center" or "launcher" or "service-host" or "updater" or "node-runtime")
                        versions[pair.Key] = version;
                var channel = model.Channel == UpdateChannel.Stable ? "stable" : "beta";
                foreach (var component in new[] { "web", "api", "web-api", "control-center", "launcher", "service-host", "updater", "node-runtime" })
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
                            row.Status = release.IsCompatible ? "可更新" : "兼容条件未满足";
                            row.Notes = release.CompatibilityIssue ?? release.Manifest.Notes ?? "签名清单验证通过。";
                        }
                    }
                    catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
                    {
                        row.TargetVersion = null;
                        row.Status = "检查失败";
                        row.Notes = error.Message;
                    }
                }
                var composite = ReadCompositeJournal();
                if (composite is { Phase: "web-api-pending" } &&
                    string.Equals(current.GetValueOrDefault("control-center"), composite.ControlCenterVersion, StringComparison.Ordinal) &&
                    string.Equals(current.GetValueOrDefault("web-api"), composite.WebApiVersion, StringComparison.Ordinal))
                {
                    DeleteCompositeJournal();
                    composite = null;
                }
                if (composite is { Phase: "control-center-pending" } &&
                    string.Equals(current.GetValueOrDefault("control-center"), composite.ControlCenterVersion, StringComparison.Ordinal))
                {
                    composite = composite with { Phase = "web-api-pending", UpdatedAt = DateTimeOffset.UtcNow };
                    WriteCompositeJournal(composite);
                }
                if (composite is { Phase: "web-api-pending" } && releases.TryGetValue("web-api", out var resumedWebApi) &&
                    resumedWebApi.IsCompatible && string.Equals(resumedWebApi.Manifest.Version, composite.WebApiVersion, StringComparison.Ordinal) &&
                    string.Equals(current.GetValueOrDefault("control-center"), composite.ControlCenterVersion, StringComparison.Ordinal))
                {
                    var webApiRow = Find("web-api");
                    webApiRow.Status = "组合更新待续作";
                    webApiRow.TargetVersion = composite.WebApiVersion;
                    webApiRow.Notes = $"控制中心 {composite.ControlCenterVersion} 已提交；可继续部署 Web/API {composite.WebApiVersion}。";
                }
                if (releases.TryGetValue("web-api", out var webApiRelease) && !webApiRelease.IsCompatible &&
                    webApiRelease.Manifest.Requires is { } webApiRequirements &&
                    webApiRequirements.TryGetValue("control-center", out var requiredControlCenter) &&
                    releases.TryGetValue("control-center", out var controlCenterRelease) && controlCenterRelease.IsCompatible &&
                    string.Equals(controlCenterRelease.Manifest.Version, requiredControlCenter, StringComparison.Ordinal))
                {
                    var webApiRow = Find("web-api");
                    webApiRow.Status = "组合更新可用";
                    webApiRow.Notes = $"将先更新控制中心至 {requiredControlCenter}，再更新 Web/API。若第二步失败，控制中心更新保留，可重新执行 Web/API 更新。";
                }
                model.SelectedComponent = model.Components.FirstOrDefault(row => row.Status == "组合更新可用") ?? model.Components.FirstOrDefault(row => row.Status == "可更新") ?? model.Components.FirstOrDefault();
                model.SetState(new ComponentUpdateWindowState
                {
                    Stage = "检查完成",
                    StageDetail = "组件发布清单已验签并完成版本/兼容检查；“可更新”和“组合更新可用”状态允许继续部署。",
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
            if (busy || trust is null || model.SelectedComponent is not { } selected || !releases.TryGetValue(selected.Id, out var release))
            {
                model.SetState(new ComponentUpdateWindowState { Stage = "请选择可更新组件", StageDetail = "请选择状态为“可更新”的组件。", IsIndeterminate = false });
                return;
            }
            var component = selected.Id;
            VerifiedComponentRelease? pairedControlCenter = null;
            var pendingComposite = ReadCompositeJournal();
            var resumeComposite = component == "web-api" && pendingComposite is { Phase: "web-api-pending" } &&
                string.Equals(pendingComposite.WebApiVersion, release.Manifest.Version, StringComparison.Ordinal) &&
                string.Equals(pendingComposite.ControlCenterVersion, current.GetValueOrDefault("control-center"), StringComparison.Ordinal);
            if (component == "web-api" && !resumeComposite && release.Manifest.Requires is { } requirements &&
                requirements.TryGetValue("control-center", out var requiredVersion) &&
                releases.TryGetValue("control-center", out var candidateControlCenter) && candidateControlCenter.IsCompatible &&
                string.Equals(candidateControlCenter.Manifest.Version, requiredVersion, StringComparison.Ordinal))
                pairedControlCenter = candidateControlCenter;
            if (!release.IsCompatible && pairedControlCenter is null)
            {
                model.SetState(new ComponentUpdateWindowState { Stage = "组件版本不兼容", StageDetail = release.CompatibilityIssue ?? "当前组件版本不满足签名清单要求。", IsIndeterminate = false });
                return;
            }
            busy = true;
            activeAttemptId = null;
            model.Details.Reset();
            timer.Start();
            var controlCenterCommitted = false;
            var controlCenterAttempted = false;
            var packageDirectory = Path.Combine(cache, component, release.Manifest.Version);
            var artifact = Path.Combine(packageDirectory, "release.package");
            try
            {
                Directory.CreateDirectory(packageDirectory);
                if (component != "node-runtime")
                {
                    using var client = new ComponentReleaseClient();
                    model.SetState(new ComponentUpdateWindowState { Stage = "正在下载", StageDetail = "下载签名清单指定的组件包。" });
                    await client.DownloadAsync(release, artifact, new InlineProgress(ReportDownload), CancellationToken.None);
                }
                string? packageRoot = null;
                if (component is "web" or "api" or "web-api")
                    packageRoot = await ImportPackageAsync(component, artifact, packageDirectory, trust);
                if (pairedControlCenter is not null)
                {
                    var controlCenterDirectory = Path.Combine(cache, "control-center", pairedControlCenter.Manifest.Version);
                    Directory.CreateDirectory(controlCenterDirectory);
                    var controlCenterArtifact = Path.Combine(controlCenterDirectory, "release.package");
                    using (var client = new ComponentReleaseClient())
                    {
                        model.SetState(new ComponentUpdateWindowState { Stage = "正在准备组合更新", StageDetail = "先下载签名控制中心包，再开始分步部署。" });
                        await client.DownloadAsync(pairedControlCenter, controlCenterArtifact, new InlineProgress(ReportDownload), CancellationToken.None);
                    }
                    WriteCompositeJournal(new WebApiControlCenterCompositeJournal(Guid.NewGuid().ToString("N"), "web-api", pairedControlCenter.Manifest.Version,
                        release.Manifest.Version, "control-center-pending", null, DateTimeOffset.UtcNow));
                    controlCenterAttempted = true;
                    var controlCenterResult = await RunManagementComponentAsync("control-center", pairedControlCenter, controlCenterArtifact);
                    if (controlCenterResult.ExitCode != 0)
                        throw new InvalidOperationException("组合更新第 1 步（控制中心）未完成：" + controlCenterResult.Result);
                    controlCenterCommitted = true;
                    WriteCompositeJournal(ReadCompositeJournal()! with { Phase = "web-api-pending", UpdatedAt = DateTimeOffset.UtcNow });
                }

                var start = new ProcessStartInfo(Environment.ProcessPath ?? Path.Combine(root, "updater", "NovoraUpdater.exe"))
                {
                    UseShellExecute = true, Verb = "runas", WorkingDirectory = root, WindowStyle = ProcessWindowStyle.Hidden
                };
                var workerAttemptId = Guid.NewGuid().ToString("D");
                activeAttemptId = workerAttemptId;
                if (packageRoot is not null)
                {
                    start.ArgumentList.Add("--install-components");
                    start.ArgumentList.Add("--component-package-root");
                    start.ArgumentList.Add(packageRoot);
                    start.ArgumentList.Add("--attempt-id");
                    start.ArgumentList.Add(workerAttemptId);
                }
                else
                {
                    start.ArgumentList.Add("--install-release-component");
                    start.ArgumentList.Add("--component");
                    start.ArgumentList.Add(component);
                    start.ArgumentList.Add("--channel");
                    start.ArgumentList.Add(release.Manifest.Channel);
                    start.ArgumentList.Add("--version");
                    start.ArgumentList.Add(release.Manifest.Version);
                    if (component != "node-runtime")
                    {
                        start.ArgumentList.Add("--artifact");
                        start.ArgumentList.Add(artifact);
                    }
                    start.ArgumentList.Add("--attempt-id");
                    start.ArgumentList.Add(workerAttemptId);
                    if (component is "control-center" or "launcher")
                    {
                        if (controlCenterProcessId is not > 0)
                            throw new InvalidOperationException("更新控制中心组件需要从控制中心启动更新窗口，以便安全关闭并恢复程序。");
                        start.ArgumentList.Add("--parent-pid");
                        start.ArgumentList.Add(controlCenterProcessId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                }
                worker = Process.Start(start) ?? throw new InvalidOperationException("无法启动管理员组件更新进程。");
                if (component is "control-center" or "launcher")
                    Process.GetProcessById(controlCenterProcessId!.Value).CloseMainWindow();
                model.SetState(new ComponentUpdateWindowState { Stage = "正在部署", StageDetail = controlCenterCommitted ? "控制中心已提交，正在部署 Web/API。" : "共享维护事务正在处理组件部署。" });
                timer.Start();
                await worker.WaitForExitAsync();
                timer.Stop();
                ReadWorkerProgress();
                var resultText = await ReadWorkerResultAsync(workerAttemptId);
                if (worker.ExitCode != 0) throw new InvalidOperationException(resultText);
                if (component == "updater")
                {
                    using var resultDocument = JsonDocument.Parse(resultText);
                    var transactionId = resultDocument.RootElement.TryGetProperty("transactionId", out var transaction) ? transaction.GetString() : null;
                    if (transactionId is null) throw new InvalidDataException("Updater 更新结果缺少事务 ID。");
                    await WaitForUpdaterReplacementAsync(release.Manifest.Version, transactionId);
                }
                if (resumeComposite || controlCenterCommitted) DeleteCompositeJournal();
                if (component is "control-center" or "launcher" || controlCenterCommitted)
                {
                    if (controlCenterCommitted)
                    {
                        Find("control-center").CurrentVersion = pairedControlCenter!.Manifest.Version;
                        Find("control-center").Status = "已安装";
                    }
                    _ = TryRestartControlCenter();
                }
                ExitCode = 0;
                model.SetState(new ComponentUpdateWindowState { Stage = "更新完成", StageDetail = resultText, IsIndeterminate = false, ProgressPercent = 100, RecoveryResult = "共享事务已提交。" });
                selected.Status = "已安装";
                selected.CurrentVersion = release.Manifest.Version;
            }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223)
            {
                model.SetState(new ComponentUpdateWindowState { Stage = "已取消管理员授权", StageDetail = "没有部署组件。", IsIndeterminate = false });
            }
            catch (Exception error)
            {
                var restartFailure = controlCenterAttempted || controlCenterCommitted || component is "control-center" or "launcher"
                    ? TryRestartControlCenter() : null;
                model.SetState(controlCenterCommitted
                    ? new ComponentUpdateWindowState { Stage = "组合更新部分完成", StageDetail = $"控制中心已更新；Web/API 未完成：{error.Message}。可重新检查并重试 Web/API。", IsIndeterminate = false, RecoveryResult = restartFailure is null ? "已提交的控制中心版本保留，Web/API 事务按自身恢复结果处理。" : "控制中心已更新但未能重新启动：" + restartFailure }
                    : new ComponentUpdateWindowState { Stage = "更新失败或已回退", StageDetail = restartFailure is null ? error.Message : error.Message + "；恢复启动控制中心也失败：" + restartFailure, IsIndeterminate = false, RecoveryResult = "请查看 updater/result.json 与维护日志。" });
            }
            finally { timer.Stop(); model.Details.Apply(null, DateTimeOffset.UtcNow, true); busy = false; }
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
            model.SetState(new ComponentUpdateWindowState { Stage = "正在校验组件包", StageDetail = "验证签名并读取组件载荷。" });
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

        private string? TryRestartControlCenter()
        {
            try
            {
                Process.Start(new ProcessStartInfo(ClientLayout.ResolveExecutable(root, "NovoraLauncher.exe")) { UseShellExecute = true, WorkingDirectory = root });
                return null;
            }
            catch (Exception error) { return error.Message; }
        }

        private async Task<(int ExitCode, string Result)> RunManagementComponentAsync(string component, VerifiedComponentRelease release, string artifact)
        {
            if (controlCenterProcessId is not > 0)
                throw new InvalidOperationException("更新控制中心组件需要从控制中心启动更新窗口。");
            var start = new ProcessStartInfo(Environment.ProcessPath ?? Path.Combine(root, "updater", "NovoraUpdater.exe"))
            {
                UseShellExecute = true, Verb = "runas", WorkingDirectory = root, WindowStyle = ProcessWindowStyle.Hidden
            };
            var attemptId = Guid.NewGuid().ToString("D");
            activeAttemptId = attemptId;
            foreach (var value in new[] { "--install-release-component", "--component", component, "--channel", release.Manifest.Channel,
                         "--version", release.Manifest.Version, "--artifact", artifact, "--parent-pid", controlCenterProcessId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), "--attempt-id", attemptId })
                start.ArgumentList.Add(value);
            worker = Process.Start(start) ?? throw new InvalidOperationException("无法启动管理员组件更新进程。");
            Process.GetProcessById(controlCenterProcessId.Value).CloseMainWindow();
            timer.Start();
            await worker.WaitForExitAsync();
            timer.Stop();
            return (worker.ExitCode, await ReadWorkerResultAsync(attemptId));
        }

        private async Task WaitForUpdaterReplacementAsync(string expectedVersion, string transactionId)
        {
            if (!Guid.TryParseExact(transactionId, "N", out _)) throw new InvalidDataException("Updater 事务 ID 无效。");
            var journalPath = Path.Combine(root, "updater", "windows-component-transactions", transactionId, "transaction.json");
            var deadline = DateTimeOffset.UtcNow.AddMinutes(2);
            while (DateTimeOffset.UtcNow < deadline)
            {
                try
                {
                    if (File.Exists(journalPath))
                    {
                        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(journalPath));
                        var journal = document.RootElement;
                        if (journal.GetProperty("transactionId").GetString() != transactionId ||
                            journal.GetProperty("component").GetString() != "updater" ||
                            journal.GetProperty("version").GetString() != expectedVersion)
                            throw new InvalidDataException("Updater helper journal 与本次更新事务不匹配。");
                        var phase = journal.GetProperty("phase").GetString();
                        if (phase == "succeeded") return;
                        if (phase is "rolled-back" or "blocked" or "recovery-required")
                            throw new InvalidOperationException("Updater 替换未提交，helper 状态：" + phase);
                    }
                }
                catch (IOException) { }
                model.SetState(new ComponentUpdateWindowState { Stage = "等待 Updater 安全替换", StageDetail = "独立 helper 正在完成本次事务并回写状态。", IsIndeterminate = true });
                await Task.Delay(TimeSpan.FromMilliseconds(400));
            }
            throw new TimeoutException("Updater helper 未在两分钟内提交本次事务；请检查维护 journal。");
        }
        private WebApiControlCenterCompositeJournal? ReadCompositeJournal()
        {
            if (!File.Exists(compositeJournalPath)) return null;
            var journal = JsonSerializer.Deserialize<WebApiControlCenterCompositeJournal>(File.ReadAllText(compositeJournalPath), UpdatePackage.Json);
            if (journal is null || !Guid.TryParseExact(journal.Id, "N", out _) || journal.Component != "web-api" ||
                journal.Phase is not ("control-center-pending" or "web-api-pending") ||
                !System.Text.RegularExpressions.Regex.IsMatch(journal.ControlCenterVersion, @"^\d+\.\d+\.\d+$") ||
                !System.Text.RegularExpressions.Regex.IsMatch(journal.WebApiVersion, @"^\d+\.\d+\.\d+$"))
                throw new InvalidDataException("Web/API 与控制中心组合更新记录无效；请保留记录并进入维护修复。");
            return journal;
        }

        private void WriteCompositeJournal(WebApiControlCenterCompositeJournal journal)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(compositeJournalPath)!);
            var temporary = compositeJournalPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(journal, UpdatePackage.Json));
            File.Move(temporary, compositeJournalPath, overwrite: true);
        }

        private void DeleteCompositeJournal()
        {
            if (File.Exists(compositeJournalPath)) File.Delete(compositeJournalPath);
        }

        private async Task<string> ReadWorkerResultAsync(string attemptId)
        {
            var path = Path.Combine(root, "updater", "result.json");
            if (!File.Exists(path)) return "更新程序未返回结果文件。";
            var result = await File.ReadAllTextAsync(path);
            using var document = JsonDocument.Parse(result);
            if (!document.RootElement.TryGetProperty("attemptId", out var attempt) ||
                attempt.ValueKind != JsonValueKind.String || !string.Equals(attempt.GetString(), attemptId, StringComparison.OrdinalIgnoreCase))
                return "更新程序未返回与本次任务匹配的结果文件。";
            return result;
        }

        private void ReportDownload(UpdateProgress progress)
        {
            var sample = new OperationProgressSample(progress.PhaseId ?? "downloading", progress.Item, "running", DateTimeOffset.UtcNow, null,
                progress.Current, progress.Total, "bytes", progress.Current, progress.Total, BytesPerSecond: progress.BytesPerSecond);
            model.Details.Apply(sample, DateTimeOffset.UtcNow);
            model.SetState(new ComponentUpdateWindowState { Stage = progress.Item, StageDetail = "正在下载签名清单指定的组件包。",
                ProgressPercent = sample.Percent ?? 0, IsIndeterminate = sample.Percent is null });
        }

        private void ReadWorkerProgress()
        {
            try
            {
                var path = Path.Combine(root, "updater", "progress.json");
                if (!File.Exists(path) || activeAttemptId is null) return;
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (!document.RootElement.TryGetProperty("attemptId", out var attempt) || attempt.ValueKind != JsonValueKind.String ||
                    !string.Equals(attempt.GetString(), activeAttemptId, StringComparison.OrdinalIgnoreCase)) return;
                var sample = OperationProgressSample.Read(document.RootElement, File.GetLastWriteTimeUtc(path));
                model.Details.Apply(sample, DateTimeOffset.UtcNow);
                model.SetState(new ComponentUpdateWindowState { Stage = "正在部署", StageDetail = OperationProgressDetails.Clean(sample.Action),
                    IsIndeterminate = sample.Percent is null, ProgressPercent = sample.Percent ?? 0 });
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
            try { return UpdatePackage.ReadClientVersion(ClientLayout.ResolveExecutable(root, "NovoraLauncher.exe")); }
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
                "service-host" => EnvironmentPreflight.GetRegisteredNovoraServiceExecutable(root) ?? Path.Combine(root, "NovoraServiceHost.exe"),
                "updater" => Path.Combine(root, "updater", "NovoraUpdater.exe"),
                _ => ClientLayout.ResolveExecutable(root, "NovoraLauncher.exe")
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
