using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Novora.ControlCenter;

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAIL: " + name);
    Console.WriteLine("PASS: " + name);
}

var versionRoot = Path.Combine(Path.GetTempPath(), "novora-version-entry-" + Guid.NewGuid().ToString("N"));
try
{
    var activeRoot = Path.Combine(versionRoot, "install");
    var activeDirectory = Path.Combine(activeRoot, "versions", "2.8.4-111111111111", "desktop");
    Directory.CreateDirectory(Path.Combine(activeDirectory, "tray"));
    File.WriteAllText(Path.Combine(activeDirectory, "NovoraLauncher.exe"), "versioned launcher");
    File.WriteAllText(Path.Combine(activeDirectory, "tray", "NovoraTray.exe"), "versioned tray");
    File.WriteAllText(Path.Combine(activeRoot, "active-version.json"), "{\"version\":\"2.8.4\",\"directory\":\"versions/2.8.4-111111111111\",\"buildId\":\"111111111111\"}");
    Directory.CreateDirectory(Path.Combine(activeRoot, "tray"));
    File.WriteAllText(Path.Combine(activeRoot, "NovoraLauncher.exe"), "old root launcher");
    File.WriteAllText(Path.Combine(activeRoot, "tray", "NovoraTray.exe"), "old root tray");
    Check(Runtime.ResolveClientExecutable(activeRoot, "NovoraLauncher.exe") == Path.Combine(activeDirectory, "NovoraLauncher.exe"), "Full build selects its versioned control center, not the old flat client");
    Check(Runtime.ResolveClientExecutable(activeRoot, Path.Combine("tray", "NovoraTray.exe")) == Path.Combine(activeDirectory, "tray", "NovoraTray.exe"), "Full build selects its versioned tray");
    Directory.CreateDirectory(Path.Combine(activeDirectory, "Web"));
    File.WriteAllText(Path.Combine(activeDirectory, "Web", "index.html"), "versioned ui");
    Directory.CreateDirectory(Path.Combine(activeRoot, "Web"));
    File.WriteAllText(Path.Combine(activeRoot, "Web", "index.html"), "obsolete root ui");
    Check(File.ReadAllText(Path.Combine(Runtime.ResolveWebRoot(activeDirectory), "index.html")) == "versioned ui",
        "Versioned control center loads its own Web assets instead of stale install-root assets");
    var independentClient = Path.Combine(activeRoot, "versions", "client-2.8.5-222222222222");
    Directory.CreateDirectory(Path.Combine(independentClient, "Web"));
    File.WriteAllText(Path.Combine(independentClient, "Web", "index.html"), "independent ui");
    Check(File.ReadAllText(Path.Combine(Runtime.ResolveWebRoot(independentClient), "index.html")) == "independent ui" &&
          File.ReadAllText(Path.Combine(Runtime.ResolveWebRoot(activeDirectory), "index.html")) == "versioned ui",
        "Independent client assets follow the running executable, not another active client");
    File.Delete(Path.Combine(activeDirectory, "Web", "index.html"));
    Check(!File.Exists(Path.Combine(Runtime.ResolveWebRoot(activeDirectory), "index.html")),
        "Missing current UI assets do not silently fall back to obsolete install-root assets");
    File.Delete(Path.Combine(activeDirectory, "tray", "NovoraTray.exe"));
    try { Runtime.ResolveClientExecutable(activeRoot, Path.Combine("tray", "NovoraTray.exe")); throw new Exception("Missing versioned tray accepted"); }
    catch (FileNotFoundException) { Check(true, "Missing active tray cannot silently fall back to an old root client"); }
    var flatRoot = Path.Combine(versionRoot, "flat");
    Directory.CreateDirectory(Path.Combine(flatRoot, "tray"));
    File.WriteAllText(Path.Combine(flatRoot, "tray", "NovoraTray.exe"), "fixture");
    File.WriteAllText(Path.Combine(flatRoot, "active-version.json"), "{\"version\":\"2.8.3\",\"directory\":\".\"}");
    Check(Runtime.ResolveClientExecutable(flatRoot, Path.Combine("tray", "NovoraTray.exe")) == Path.Combine(flatRoot, "tray", "NovoraTray.exe"), "Legacy flat install resolves root tray");
    Directory.CreateDirectory(Path.Combine(flatRoot, "Web"));
    File.WriteAllText(Path.Combine(flatRoot, "Web", "index.html"), "legacy ui");
    Check(File.ReadAllText(Path.Combine(Runtime.ResolveWebRoot(flatRoot), "index.html")) == "legacy ui",
        "Legacy flat control center keeps its adjacent Web assets without a new pointer requirement");
    try { Runtime.ResolveClientExecutable(activeRoot, "../outside.exe"); throw new Exception("Traversal client accepted"); }
    catch (InvalidDataException) { Check(true, "Client path cannot escape install root"); }
    try { Runtime.ResolveClientExecutable(activeRoot, "tray/missing.exe"); throw new Exception("Missing executable accepted"); }
    catch (FileNotFoundException) { Check(true, "Missing installed executable rejected"); }
}
finally { if (Directory.Exists(versionRoot)) Directory.Delete(versionRoot, true); }
Check(Runtime.ParsePort(new[] { "DATABASE_URL=private", "PORT='3111'" }) == 3111, "Configured port");
Check(Runtime.ParsePort(new[] { "PORT=99999" }) == 3000, "Invalid port fallback");
Check(RefreshIntervalPolicy.Get("overview", healthy: true, consecutiveUnhealthyRefreshes: 0) == TimeSpan.FromSeconds(10), "Healthy overview refreshes at the normal interval");
Check(RefreshIntervalPolicy.Get("logs", healthy: true, consecutiveUnhealthyRefreshes: 0) == TimeSpan.FromSeconds(30) &&
      RefreshIntervalPolicy.Get("backups", healthy: true, consecutiveUnhealthyRefreshes: 0) == TimeSpan.FromSeconds(30), "Log and backup pages refresh less often");
Check(RefreshIntervalPolicy.Get("about", healthy: true, consecutiveUnhealthyRefreshes: 0) == TimeSpan.FromSeconds(60) &&
      RefreshIntervalPolicy.Get("settings", healthy: true, consecutiveUnhealthyRefreshes: 0) == TimeSpan.FromSeconds(60), "Static pages use a low polling rate");
Check(RefreshIntervalPolicy.Get("overview", healthy: false, consecutiveUnhealthyRefreshes: 1) == TimeSpan.FromSeconds(5) &&
      RefreshIntervalPolicy.Get("overview", healthy: false, consecutiveUnhealthyRefreshes: 2) == TimeSpan.FromSeconds(10) &&
      RefreshIntervalPolicy.Get("overview", healthy: false, consecutiveUnhealthyRefreshes: 3) == TimeSpan.FromSeconds(20) &&
      RefreshIntervalPolicy.Get("overview", healthy: false, consecutiveUnhealthyRefreshes: 8) == TimeSpan.FromSeconds(30), "Unhealthy refreshes back off to a bounded interval");
var path = Path.Combine(Path.GetTempPath(), "novora-log-test-" + Guid.NewGuid().ToString("N"));
try
{
    File.WriteAllLines(path, Enumerable.Range(0, 1000).Select(x => $"日志 {x}: " + new string('x', 500)), Encoding.UTF8);
    var tail = Runtime.ReadLogTail(path);
    Check(tail.Length <= 300 && tail[^1].StartsWith("日志 999:") && tail.Sum(x => Encoding.UTF8.GetByteCount(x)) <= 128 * 1024, "Large log has bounded tail and latest entry");
    File.WriteAllLines(path, Enumerable.Range(0, 400).Select(x => x.ToString()));
    tail = Runtime.ReadLogTail(path);
    Check(tail.Length == 300 && tail[0] == "100" && tail[^1] == "399", "Log line limit");
    var utf16Lines = new[] { "中文日志一", "中文日志二" };
    File.WriteAllLines(path, utf16Lines, Encoding.Unicode);
    tail = Runtime.ReadLogTail(path);
    Check(tail.SequenceEqual(utf16Lines), "UTF-16 log decoded");
    var oem = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
    var oemBytes = new byte[] { 0xB1, 0xED, 0xCA, 0xD4, 0x0D, 0x0A };
    File.WriteAllBytes(path, oemBytes);
    tail = Runtime.ReadLogTail(path);
    Check(tail.Length == 1 && tail[0] == oem.GetString(oemBytes).TrimEnd('\r', '\n'), "OEM log decoded");
    File.WriteAllLines(path, Enumerable.Range(0, 1000).Select(x => $"日志 {x}: " + new string('汉', 300)), Encoding.Unicode);
    tail = Runtime.ReadLogTail(path);
    Check(tail.Length <= 300 && tail[^1].StartsWith("日志 999:"), "Large UTF-16 log has bounded tail");
    var partialUtf8 = Encoding.UTF8.GetBytes("完整行\n中文");
    File.WriteAllBytes(path, partialUtf8[..^1]);
    tail = Runtime.ReadLogTail(path);
    Check(tail[0] == "完整行", "Partial UTF-8 trailing line does not force OEM decoding");
}
finally { File.Delete(path); }

async Task<(bool Healthy, string Detail, string Version)> Health(string body, bool stall = false, CancellationToken cancellationToken = default)
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    using var stop = new CancellationTokenSource();
    var server = Task.Run(async () =>
    {
        using var client = await listener.AcceptTcpClientAsync(stop.Token);
        await using var stream = client.GetStream();
        var request = new byte[4096];
        await stream.ReadAsync(request, stop.Token);
        var data = Encoding.UTF8.GetBytes(body);
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {(stall ? 100 : data.Length)}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, stop.Token);
        if (stall) await Task.Delay(Timeout.Infinite, stop.Token);
        else await stream.WriteAsync(data, stop.Token);
    });
    try { return await Runtime.ReadHealthAsync(port, cancellationToken); }
    finally
    {
        stop.Cancel();
        try { await server; } catch (OperationCanceledException) { }
    }
}

Check((await Health("{\"ok\":true,\"version\":\"test\"}")).Healthy, "Healthy JSON response");
Check(!(await Health("<html>error</html>")).Healthy, "Invalid JSON rejected");
Check((await Health(new string('x', 17 * 1024))).Detail == "健康响应过大", "Health body size limit");
var watch = Stopwatch.StartNew();
Check((await Health("", stall: true)).Detail == "健康检查超时" && watch.Elapsed < TimeSpan.FromSeconds(5), "Stalled body deadline");
using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
try { await Health("", stall: true, cancel.Token); throw new Exception("Cancellation ignored"); }
catch (OperationCanceledException) { Check(true, "Shutdown cancels pending health request"); }

var progressPath = Path.Combine(Path.GetTempPath(), "novora-progress-test-" + Guid.NewGuid().ToString("N"));
try
{
    File.WriteAllText(progressPath, "{\"stage\":\"database\",\"item\":\"等待数据库\",\"status\":\"running\",\"current\":0,\"total\":null,\"elapsedSeconds\":7,\"timeoutSeconds\":30}");
    Check(Runtime.TryReadProgress(progressPath, out var progress) && progress.Total is null && progress.Item == "等待数据库" && progress.TimeoutSeconds == 30, "Unknown duration progress does not fabricate a percentage");
    File.WriteAllText(progressPath, "{\"stage\":");
    Check(!Runtime.TryReadProgress(progressPath, out _), "Partial progress snapshot ignored");
    File.WriteAllText(progressPath, "{\"current\":null}");
    Check(!Runtime.TryReadProgress(progressPath, out _), "Malformed progress field ignored");
    File.WriteAllText(progressPath, new string('x', 17000));
    Check(!Runtime.TryReadProgress(progressPath, out _), "Oversized progress snapshot ignored");
}
finally { File.Delete(progressPath); }


InspectionResult InspectFixture(bool corePresent, string serviceState = "未安装", bool optionalPresent = true)
{
    var payload = System.Text.Json.JsonSerializer.Serialize(new {
        service = new { state = serviceState }, database = new { state = "未安装" },
        files = new[] { new { name = "runtime/node.exe", exists = corePresent, required = true }, new { name = "tray/NovoraTray.exe", exists = optionalPresent, required = false } },
        initialized = false, lanAccess = (bool?)null, backupDaily = (bool?)false, warnings = Array.Empty<string>()
    });
    using var document = System.Text.Json.JsonDocument.Parse(payload);
    return InspectionResult.From(document.RootElement);
}
Check(InspectFixture(true).CanContinue && InspectFixture(true).Items[0].Status == "待初始化", "Missing services allow first initialization");
Check(!InspectFixture(false).CanContinue && InspectFixture(false).Items.Any(x => x.Blocking && x.Status == "需要处理"), "Missing core file blocks initialization");
Check(!InspectFixture(true, "无法读取").CanContinue, "Unreadable service state requires retry");
Check(InspectFixture(true, optionalPresent: false).CanContinue, "Optional tray and unreadable optional settings do not block initialization");


// Exercise the production PS5.1 startup configuration using a disposable script, not real inspection.
var inspectionDirectory = Path.Combine(Path.GetTempPath(), $"novora-inspection-encoding-{Guid.NewGuid():N}");
Directory.CreateDirectory(inspectionDirectory);
try
{
    var script = Path.Combine(inspectionDirectory, "inspect.ps1");
    const string chinese = "正在读取 Windows 服务状态";
    File.WriteAllText(script, "param($InstallRoot, $DataRoot)\n[Console]::Error.WriteLine('NOVORA_INSPECT_PROGRESS|1|7|" + chinese + "')\n[Console]::Out.WriteLine('{\"message\":\"检查完成\"}')", new UTF8Encoding(true));
    using var process = new Process { StartInfo = WindowsManagement.CreateInspectionStart(script, inspectionDirectory, inspectionDirectory) };
    process.Start();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
    var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
    await process.WaitForExitAsync(timeout.Token);
    Check(process.ExitCode == 0 && (await stderr).Trim() == "NOVORA_INSPECT_PROGRESS|1|7|" + chinese,
        "PS5.1 inspection progress preserves Chinese stderr as UTF-8");
    using var json = System.Text.Json.JsonDocument.Parse(await stdout);
    Check(json.RootElement.GetProperty("message").GetString() == "检查完成", "PS5.1 inspection JSON stdout remains valid UTF-8");
}
finally { Directory.Delete(inspectionDirectory, true); }
var task = new ControlCenterTaskState();
task.Begin("环境检查", "启动检查脚本", 45);
var fraction = ControlCenterTaskState.Fraction(new("inspection", "读取服务", "running", 1, 7, 0, 45, "读取中"));
task.Update("读取服务", "读取中", 45, fraction);
Check(task.Active && Math.Abs(task.Progress!.Value - 1.0 / 7) < 0.00001, "Task progress uses a fractional ratio before the final step");
task.Update("注册服务", "等待系统操作");
Check(task.Active && task.Progress is null && task.TimeoutSeconds is null, "A stage with no total resets the previous percentage to indeterminate");
task.Update("正在刷新最终状态", "读取健康结果");
Check(task.Active && task.Progress is null, "Task stays active through the final status refresh");
task.End();
Check(!task.Active, "Task ends only after finalization");
