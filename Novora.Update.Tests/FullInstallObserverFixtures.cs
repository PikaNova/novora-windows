using System.Diagnostics;
using System.Text.Json;
using Novora.Updater;

internal static class FullInstallObserverFixtures
{
    public static void Run()
    {
        void Check(bool pass, string name) { if (!pass) throw new Exception("FAIL: " + name); Console.WriteLine("PASS: " + name); }
        using var self = Process.GetCurrentProcess();
        var ticks = self.StartTime.ToUniversalTime().Ticks;
        Check(FullInstallObserver.IsOwnerRunning(self.Id, ticks), "observer identifies the live original handoff owner");
        Check(!FullInstallObserver.IsOwnerRunning(self.Id, ticks - 1), "reused process ID cannot stand in for the original handoff owner");
        var dir = Directory.CreateTempSubdirectory("novora-install-observer-").FullName;
        try
        {
            var attempt = Directory.CreateDirectory(Path.Combine(dir, "Updates", "attempt-fixture")).FullName;
            var id = Guid.NewGuid().ToString("D");
            string[] legacy = ["--install-root", Path.Combine(dir, "program"), "--data-root", dir,
                "--attempt-dir", attempt, "--version", "2.8.5", "--install-kind", "existing", "--attempt-id", id];
            var old = FullInstallWindowOptions.Parse(legacy);
            Check(!old.ObserveOnly && old.AttemptId == id, "legacy installer invocation keeps its worker-start contract");
            string[] observer = [..legacy, "--observe-only", "true", "--owner-pid", self.Id.ToString(), "--owner-start-ticks", ticks.ToString()];
            var options = FullInstallWindowOptions.Parse(observer);
            Check(options.ObserveOnly && options.AttemptId == id && options.OwnerProcessId == self.Id && options.OwnerStartTicks == ticks,
                "reconnection preserves attempt and process identity without selecting a new transaction");
            try { FullInstallWindowOptions.Parse([..legacy, "--observe-only", "true"]); throw new Exception("accepted missing handoff owner identity"); }
            catch (ArgumentException) { Check(true, "observer rejects missing handoff owner identity"); }
            var invalid = (string[])observer.Clone(); invalid[Array.IndexOf(invalid, "--attempt-id") + 1] = "invalid";
            try { FullInstallWindowOptions.Parse(invalid); throw new Exception("accepted invalid attempt identity"); }
            catch (ArgumentException) { Check(true, "observer cannot generate a new attempt ID to reconnect"); }
            Directory.CreateDirectory(Path.GetDirectoryName(options.ProgressPath)!);
            var began = DateTimeOffset.UtcNow.AddMinutes(-5);
            File.WriteAllText(options.ProgressPath, JsonSerializer.Serialize(new { attemptId = id, stage = "deploy", item = "部署文件", status = "running", current = 2, total = 4 }));
            var progress = FullInstallProgressReader.Read(options, began);
            Check(!progress.IsTerminal && progress.Action == "部署文件", "reopened observer reads progress created before it opened");
            File.WriteAllText(options.ResultPath!, JsonSerializer.Serialize(new { attemptId = id, ok = true, status = "succeeded", exitCode = 0, version = "2.8.5" }));
            var complete = FullInstallProgressReader.Read(options, began);
            Check(complete.IsSuccess && FullInstallObserver.CanFinish(complete), "reopened observer reads and finishes the same completed attempt");
            File.WriteAllText(options.ResultPath!, JsonSerializer.Serialize(new { attemptId = Guid.NewGuid().ToString("D"), ok = true, status = "succeeded" }));
            Check(!FullInstallProgressReader.Read(options, began).IsTerminal, "another attempt cannot supply a successful receipt");
            File.WriteAllText(options.ResultPath!, JsonSerializer.Serialize(new { attemptId = id, ok = false, status = "awaiting-client-launch", exitCode = 10 }));
            var pending = FullInstallProgressReader.Read(options, began);
            Check(pending.IsTerminal && !pending.IsFailure && !pending.IsSuccess && !FullInstallObserver.CanFinish(pending), "client-launch handoff keeps observing until the final receipt, without reporting success or failure");
        }
        finally { Directory.Delete(dir, true); }
    }
}
