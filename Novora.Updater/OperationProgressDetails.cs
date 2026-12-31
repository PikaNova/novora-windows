using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Novora.Updater;

public sealed record ProgressMetric(string Label, string Value);
public sealed record ProgressEvent(string Time, string Text);
public sealed record OperationProgressSample(
    string Phase, string Action, string Status, DateTimeOffset UpdatedAt, DateTimeOffset? PhaseStartedAt,
    long Current = 0, long? Total = null, string Unit = "items", long Bytes = 0, long? BytesTotal = null,
    long Files = 0, long? FilesTotal = null, long? BytesPerSecond = null, int TimeoutSeconds = 0,
    int HealthAttempt = 0, int HealthRemainingSeconds = 0, string? LastResponse = null,
    string? Message = null, string? CheckId = null, string? CheckState = null, IReadOnlyDictionary<string, string>? CheckResults = null)
{
    public double? Percent => BytesTotal is > 0 ? Math.Clamp(Bytes * 100d / BytesTotal.Value, 0, 100)
        : FilesTotal is > 0 ? Math.Clamp(Files * 100d / FilesTotal.Value, 0, 100)
        : Total is > 0 ? Math.Clamp(Current * 100d / Total.Value, 0, 100) : null;

    public static OperationProgressSample Read(JsonElement value, DateTimeOffset fallbackTime)
    {
        string? Text(string key) => value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        long? Number(string key) => value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var n) ? n : null;
        DateTimeOffset? Date(string key) => DateTimeOffset.TryParse(Text(key), out var date) ? date : null;
        var unit = Text("unit") ?? "items";
        var current = Number("current") ?? 0;
        var total = Number("total");
        return new(Text("phaseId") ?? Text("stage") ?? "", Text("item") ?? "等待更新事务报告状态", Text("status") ?? "running",
            Date("updatedAt") ?? fallbackTime, Date("phaseStartedAt"), current, total, unit,
            Number("bytesCurrent") ?? (unit == "bytes" ? current : 0), Number("bytesTotal") ?? (unit == "bytes" ? total : null),
            Number("filesCurrent") ?? (unit == "files" ? current : 0), Number("filesTotal") ?? (unit == "files" ? total : null),
            Number("bytesPerSecond"), (int)Math.Clamp(Number("timeoutSeconds") ?? 0, 0, int.MaxValue),
            (int)Math.Clamp(Number("healthAttempt") ?? 0, 0, int.MaxValue), (int)Math.Clamp(Number("healthRemainingSeconds") ?? 0, 0, int.MaxValue),
            Text("lastResponse"), Text("message"), Text("checkId"), Text("checkState"),
            value.TryGetProperty("checks", out var checks) && checks.ValueKind == JsonValueKind.Object
                ? checks.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!) : null);
    }
}

public sealed class OperationProgressDetails : INotifyPropertyChanged
{
    private string phase = "", lastEvent = "", activity = "等待第一条状态报告", waiting = "", phaseElapsed = "当前阶段尚未开始";
    private DateTimeOffset phaseStarted, previousAt;
    private long previousBytes;
    private long? rate;
    private OperationProgressSample? latest;
    private IReadOnlyList<ProgressMetric> metrics = [];
    public IReadOnlyList<ProgressMetric> Metrics { get => metrics; private set { metrics = value; Changed(); } }
    public ObservableCollection<ProgressEvent> Events { get; } = [];
    public ObservableCollection<ProgressMetric> Checks { get; } = [];
    public string ActivityText { get => activity; private set { activity = value; Changed(); } }
    public string WaitingText { get => waiting; private set { waiting = value; Changed(); Changed(nameof(HasWaiting)); } }
    public bool HasWaiting => WaitingText.Length > 0;
    public string PhaseElapsedText { get => phaseElapsed; private set { phaseElapsed = value; Changed(); } }

    public void Reset()
    {
        phase = ""; lastEvent = ""; latest = null; rate = null; previousAt = default; previousBytes = 0;
        Events.Clear(); Checks.Clear(); Metrics = []; ActivityText = "等待第一条状态报告"; WaitingText = ""; PhaseElapsedText = "当前阶段尚未开始";
    }

    public void Apply(OperationProgressSample? sample, DateTimeOffset now, bool terminal = false)
    {
        sample ??= latest;
        if (sample is null) return;
        latest = sample;
        var key = sample.Phase.Length > 0 ? sample.Phase : sample.Action;
        if (key != phase)
        {
            phase = key; phaseStarted = sample.PhaseStartedAt ?? sample.UpdatedAt;
            previousAt = default; previousBytes = 0; rate = null;
        }
        if (sample.PhaseStartedAt is { } start) phaseStarted = start;
        if (sample.Bytes < previousBytes) { previousAt = default; previousBytes = 0; rate = null; }
        if (sample.UpdatedAt > previousAt && sample.Bytes >= previousBytes)
        {
            if (previousAt != default && sample.Bytes > previousBytes)
                rate = (long)((sample.Bytes - previousBytes) / (sample.UpdatedAt - previousAt).TotalSeconds);
            if (sample.Bytes == previousBytes) rate = null;
            previousAt = sample.UpdatedAt; previousBytes = sample.Bytes;
        }
        var rows = new List<ProgressMetric>();
        if (sample.Files > 0 || sample.FilesTotal is > 0)
            rows.Add(new("文件", sample.FilesTotal is > 0 ? $"{sample.Files:N0} / {sample.FilesTotal:N0}" : $"已处理 {sample.Files:N0} 个"));
        if (sample.Bytes > 0 || sample.BytesTotal is > 0)
            rows.Add(new(sample.BytesTotal is > 0 ? "数据" : "已生成 / 已处理", sample.BytesTotal is > 0 ? $"{Size(sample.Bytes)} / {Size(sample.BytesTotal.Value)}" : Size(sample.Bytes)));
        if (sample.Unit == "items" && sample.Total is > 0) rows.Add(new("项目", $"{sample.Current:N0} / {sample.Total:N0}"));
        var speed = sample.BytesPerSecond ?? rate;
        if (!terminal && sample.Status == "running" && speed is > 0 && (now - sample.UpdatedAt).TotalSeconds < 3)
            rows.Add(new("速度", Size(speed.Value) + "/s"));
        if (sample.HealthAttempt > 0)
        {
            rows.Add(new("健康检查", $"已检查 {sample.HealthAttempt} 次"));
            if (!string.IsNullOrEmpty(sample.LastResponse)) rows.Add(new("最近响应", Clean(sample.LastResponse)));
        }
        if (sample.TimeoutSeconds > 0 && !terminal && sample.Status == "running")
        {
            rows.Add(new("等待上限", sample.HealthAttempt > 0 ? $"最近报告剩余 {sample.HealthRemainingSeconds} 秒" : $"本次等待上限 {sample.TimeoutSeconds} 秒"));
        }
        Metrics = rows;
        var age = Math.Max(0, (int)(now - sample.UpdatedAt).TotalSeconds);
        ActivityText = terminal ? "已收到本次操作结果" : age < 2 ? "刚刚收到状态报告" : $"最近状态报告：{age} 秒前";
        WaitingText = terminal ? "" : age >= 5 ? "暂未收到新的工作进度；等待当前操作返回，尚未判定超时。"
            : sample.Status == "running" && sample.Percent is null ? "此步骤没有可靠总量，完成后会自动进入下一步。" : "";
        PhaseElapsedText = $"当前阶段 {Duration(now - phaseStarted)}";
        var text = Clean(sample.Action + " [" + (sample.Status switch { "succeeded" => "完成", "failed" => "失败", "skipped" => "跳过", _ => "进行中" }) + "]" + (string.IsNullOrWhiteSpace(sample.Message) ? "" : " · " + sample.Message));
        var eventKey = sample.Phase + "|" + sample.Action + "|" + sample.Status + "|" + sample.Message;
        if (eventKey != lastEvent)
        {
            lastEvent = eventKey;
            Events.Insert(0, new(sample.UpdatedAt.ToLocalTime().ToString("HH:mm:ss"), text));
            if (Events.Count > 50) Events.RemoveAt(Events.Count - 1);
        }
        var results = new Dictionary<string, string>(sample.CheckResults ?? new Dictionary<string, string>());
        if (sample.CheckId is { Length: > 0 } checkId && sample.CheckState is { Length: > 0 } checkState) results[checkId] = checkState;
        foreach (var (id, state) in results)
        {
            var label = id switch { "NovoraPostgreSQL-Running" => "数据库服务启动", "NovoraPostgreSQL-Stopped" => "数据库服务停止", "Novora-Running" => "应用服务启动", "Novora-Stopped" => "应用服务停止", "database-connection" => "数据库连接与身份", "http-health" => "应用健康与版本", _ => Clean(id) };
            var check = new ProgressMetric(label, state == "succeeded" ? "✓ 已通过" : state == "failed" ? "! 未通过" : Clean(state));
            var existing = Checks.FirstOrDefault(row => row.Label == label);
            if (existing != check) { if (existing is not null) Checks.Remove(existing); Checks.Add(check); }
        }
    }

    public static string Size(long value) => value >= 1024L * 1024 * 1024 ? $"{value / (1024d * 1024 * 1024):0.00} GiB"
        : value >= 1024L * 1024 ? $"{value / (1024d * 1024):0.0} MiB" : value >= 1024 ? $"{value / 1024d:0.0} KiB" : $"{Math.Max(0, value)} B";
    public static string Duration(TimeSpan value) => TimeSpan.FromSeconds(Math.Max(0, value.TotalSeconds)).ToString(@"hh\:mm\:ss");
    public static string Clean(string text)
    {
        text = Regex.Replace(text, @"(?i)postgres(?:ql)?://[^\s]+", "[数据库连接已隐藏]");
        text = Regex.Replace(text, @"(?i)(password|passwd|pwd|token|secret|api[_-]?key|connection[_ -]?string)(\s*[:=]\s*)[^\s;]+", "$1$2[已隐藏]");
        return text.Length > 400 ? text[..400] + "…" : text;
    }
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    public event PropertyChangedEventHandler? PropertyChanged;
}
