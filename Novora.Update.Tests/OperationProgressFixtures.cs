using System.Text.Json;
using System.Text.Json.Nodes;
using Novora.Update;
using Novora.Updater;
using Novora.MaintenanceCore;

internal static class OperationProgressFixtures
{
    public static async Task RunAsync()
    {
        void Check(bool pass, string name) { if (!pass) throw new Exception("FAIL: " + name); Console.WriteLine("PASS: " + name); }
        var now = DateTimeOffset.UtcNow;
        using var json = JsonDocument.Parse("{\"phaseId\":\"deploy-version\",\"item\":\"部署文件\",\"current\":0,\"total\":10,\"unit\":\"files\"}");
        var zero = OperationProgressSample.Read(json.RootElement, now);
        Check(zero.Percent == 0 && zero.FilesTotal == 10 && zero.Files == 0, "known zero progress is determinate and keeps file units");
        var unknown = zero with { Total = null, FilesTotal = null, Files = 0, Bytes = 1024, BytesTotal = null, Message = "password=sample token=sample" };
        var details = new OperationProgressDetails();
        details.Apply(unknown, now);
        Check(unknown.Percent is null && details.Metrics.Any(m => m.Value == "1.0 KiB") && details.HasWaiting, "unknown backup total shows measured bytes without invented percentage");
        details.Apply(null, now.AddSeconds(8));
        Check(details.ActivityText.Contains("8 秒") && details.WaitingText.Contains("暂未收到"), "unchanged report ages without pretending work is progressing");
        Check(details.Events.All(e => !e.Text.Contains("=sample")), "recent progress events redact credential values");
        var health = new OperationProgressSample("health-check", "验证服务", "running", now, now,
            TimeoutSeconds: 90, HealthAttempt: 3, HealthRemainingSeconds: 82, LastResponse: "HTTP 503",
            CheckResults: new Dictionary<string,string> { ["Novora-Stopped"] = "succeeded", ["http-health"] = "Running" });
        details.Apply(health, now);
        Check(details.Metrics.Any(m => m.Value == "HTTP 503") && details.Metrics.Any(m => m.Value.Contains("82 秒")) &&
            details.Checks.Single(m => m.Label == "应用健康与版本").Value != "✓ 已通过", "health details use real attempts, response, deadline and explicit check success");
        details.Apply(health with { Status = "succeeded" }, now, true);
        Check(!details.HasWaiting && details.ActivityText.Contains("结果"), "terminal display stops the pending-wait message");

        var dir = Path.Combine(Path.GetTempPath(), "novora-progress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "progress.json"); var journalPath = Path.Combine(dir, "maintenance.json"); var result = Path.Combine(dir, "result.json");
        var id = Guid.NewGuid().ToString("D");
        var plan = new[] { "init", "db-backup", "snapshot-program", "health-check", "done" };
        UpdatePackage.WriteAtomic(path, new { attemptId = id, phaseId = "snapshot-program", item = "创建程序快照", status = "running", updatedAt = now,
            planStages = plan, skippedStages = new[] { "db-backup" }, filesCurrent = 2, filesTotal = 10 });
        var journal = new MaintenanceJournal(1, Guid.NewGuid(), "full-install-existing", "2.8.5", MaintenanceStatus.Running,
            "snapshot-program", ["init", "db-backup"], null, null, null, false, now, new(id, dir, dir, dir, "abcdef123456", "fixture"));
        File.WriteAllText(journalPath, JsonSerializer.Serialize(journal));
        var options = new FullInstallWindowOptions(path, "2.8.5", ResultPath: result, JournalPath: journalPath, AttemptId: id);
        var snapshot = FullInstallProgressReader.Read(options, now.AddSeconds(-1));
        var model = new FullInstallWindowModel(); model.Apply(snapshot);
        Check(snapshot.Stage == FullInstallStage.ProtectData && snapshot.Percent == 20 && snapshot.Steps!.Single(s => s.Id == "db-backup").StateText == "已跳过" && snapshot.Steps.Single(s => s.Id == "init").StateText == "已完成", "stable phase and correlated journal drive actual steps and skip state");
        Check(model.Stages.Single(s => s.Stage == FullInstallStage.StopWrites).State == FullInstallStageState.Pending &&
            snapshot.Steps!.Single(s => s.Id == "done").StateText == "待处理", "unrecorded earlier and later stages are never marked completed by index");
        File.WriteAllText(journalPath, JsonSerializer.Serialize(journal with { Checkpoint = journal.Checkpoint! with { AttemptId = Guid.NewGuid().ToString("D") } }));
        snapshot = FullInstallProgressReader.Read(options, now.AddSeconds(-1));
        Check(snapshot.Steps!.Single(s => s.Id == "init").StateText == "待处理", "journal from another attempt cannot provide completion evidence");
        File.WriteAllText(journalPath, JsonSerializer.Serialize(journal with { Status = MaintenanceStatus.RolledBack, FailedStage = "snapshot-program" }));
        UpdatePackage.WriteAtomic(result, new { attemptId = id, ok = false, status = "failed", error = "fixture failure" });
        snapshot = FullInstallProgressReader.Read(options, now.AddSeconds(-1));
        Check(snapshot.IsFailure && snapshot.Status == "rolled-back" && snapshot.Percent is null && snapshot.FailureStage == "创建程序快照", "rollback result retains the exact failed step and clears stale numeric progress");
        File.Delete(result);

        var observed = InstallStageProgress.Observe([
            new MaintenanceStage("db-backup", _ => { UpdatePackage.WriteAtomic(path, new { attemptId = id, phaseId = "db-backup", status = "skipped", item = "无需备份" }); return Task.CompletedTask; }),
            new MaintenanceStage("deploy-version", _ => Task.CompletedTask)
        ], path, id);
        await observed[0].ExecuteAsync(default);
        await observed[1].ExecuteAsync(default);
        using var final = JsonDocument.Parse(File.ReadAllText(path));
        Check(final.RootElement.GetProperty("planStages").GetArrayLength() == 2 && final.RootElement.GetProperty("skippedStages")[0].GetString() == "db-backup", "producer publishes actual plan and preserves skip evidence between stages");
        var failing = InstallStageProgress.Observe([new MaintenanceStage("health-check", _ => throw new InvalidOperationException("fixture"))], path, id);
        try { await failing[0].ExecuteAsync(default); } catch (InvalidOperationException) { }
        using var failed = JsonDocument.Parse(File.ReadAllText(path));
        Check(failed.RootElement.GetProperty("status").GetString() == "failed", "progress observation never swallows a real transaction failure");
        Console.WriteLine("Progress fixtures: " + dir);
    }
}
