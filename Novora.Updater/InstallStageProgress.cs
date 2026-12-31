using System.Text.Json;
using System.Text.Json.Nodes;
using Novora.MaintenanceCore;

namespace Novora.Updater;

// Display-only metadata; never participates in transaction decisions.
internal static class InstallStageProgress
{
    private static readonly AsyncLocal<(string Id, string Started, string Plan, string Skipped)?> current = new();
    public static void AddEnvironment(System.Diagnostics.ProcessStartInfo start)
    {
        if (current.Value is not { } phase) return;
        start.Environment["NOVORA_PHASE_ID"] = phase.Id;
        start.Environment["NOVORA_PHASE_STARTED_AT"] = phase.Started;
        start.Environment["NOVORA_PLAN_STAGES"] = phase.Plan;
        start.Environment["NOVORA_SKIPPED_STAGES"] = phase.Skipped;
    }
    public static Action<string, int, int> ValidationProgress(string path, string attemptId)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var started = DateTimeOffset.UtcNow;
        return (file, count, total) =>
        {
            if (count != total && watch.ElapsedMilliseconds < 250) return;
            watch.Restart();
            try
            {
                var value = new JsonObject();
                if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject prior && prior["attemptId"]?.GetValue<string>() == attemptId) value = prior;
                value["attemptId"] = attemptId;
                value["phaseId"] = "verify-package";
                value["phaseStartedAt"] = started.ToString("O");
                value["updatedAt"] = DateTimeOffset.UtcNow.ToString("O");
                value["item"] = "验证安装包：" + file;
                value["status"] = "running";
                value["filesCurrent"] = count;
                value["filesTotal"] = total;
                Novora.Update.UpdatePackage.WriteAtomic(path, value);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        };
    }
    public static IReadOnlyList<MaintenanceStage> Observe(IReadOnlyList<MaintenanceStage> stages, string path, string attemptId)
    {
        var skipped = new HashSet<string>();
        try
        {
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject prior && prior["attemptId"]?.GetValue<string>() == attemptId && prior["skippedStages"] is JsonArray list)
                foreach (var entry in list) if (entry?.GetValue<string>() is { } id) skipped.Add(id);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        void Publish(string id, string status, bool preserve)
        {
            try
            {
                JsonObject value = new();
                if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject prior && prior["attemptId"]?.GetValue<string>() == attemptId)
                {
                    if (preserve && prior["phaseId"]?.GetValue<string>() == id) value = prior;
                    else if (prior["checks"] is { } checks) value["checks"] = checks.DeepClone();
                }
                if (value["status"]?.GetValue<string>() == "skipped") skipped.Add(id);
                value["attemptId"] = attemptId;
                value["phaseId"] = id;
                value["phaseStartedAt"] = current.Value?.Started;
                value["updatedAt"] = DateTimeOffset.UtcNow.ToString("O");
                value["item"] ??= InstallStageCatalog.Label(id);
                value["status"] = skipped.Contains(id) && status == "succeeded" ? "skipped" : status;
                value["planStages"] = JsonSerializer.SerializeToNode(stages.Select(s => s.Id));
                value["skippedStages"] = JsonSerializer.SerializeToNode(skipped);
                Novora.Update.UpdatePackage.WriteAtomic(path, value);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        }
        return stages.Select(stage => stage with { ExecuteAsync = async token =>
        {
            current.Value = (stage.Id, DateTimeOffset.UtcNow.ToString("O"), JsonSerializer.Serialize(stages.Select(s => s.Id)), JsonSerializer.Serialize(skipped));
            Publish(stage.Id, "running", false);
            try { await stage.ExecuteAsync(token); Publish(stage.Id, "succeeded", true); }
            catch { Publish(stage.Id, "failed", true); throw; }
            finally { current.Value = null; }
        }}).ToArray();
    }
}

