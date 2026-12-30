using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Novora.Updater;

public enum FullInstallStage
{
    PrepareAndClose,
    ProtectData,
    ReplaceProgram,
    RestoreDataAndServices,
    VerifyAndStart
}

public enum FullInstallStageState
{
    Pending,
    Current,
    Completed,
    Failed
}

public sealed class FullInstallStageModel(FullInstallStage stage, string label) : INotifyPropertyChanged
{
    private FullInstallStageState state = FullInstallStageState.Pending;

    public FullInstallStage Stage { get; } = stage;
    public string Label { get; } = label;
    public FullInstallStageState State
    {
        get => state;
        private set
        {
            if (state == value) return;
            state = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(State)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StateText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Glyph)));
        }
    }

    public string StateText => State switch
    {
        FullInstallStageState.Current => "进行中",
        FullInstallStageState.Completed => "已完成",
        FullInstallStageState.Failed => "失败",
        _ => "待处理"
    };

    public string Glyph => State switch
    {
        FullInstallStageState.Current => "●",
        FullInstallStageState.Completed => "✓",
        FullInstallStageState.Failed => "!",
        _ => "○"
    };

    internal void SetState(FullInstallStageState value) => State = value;

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class FullInstallWindowModel : INotifyPropertyChanged
{
    private readonly List<FullInstallStageModel> stages =
    [
        new(FullInstallStage.PrepareAndClose, "准备与关闭旧版"),
        new(FullInstallStage.ProtectData, "保护数据"),
        new(FullInstallStage.ReplaceProgram, "替换程序"),
        new(FullInstallStage.RestoreDataAndServices, "恢复数据与服务"),
        new(FullInstallStage.VerifyAndStart, "验证并启动")
    ];

    private int currentStageIndex;
    private string targetVersion = "等待读取";
    private string currentAction = "正在等待安装事务开始";
    private string currentStageText = "准备与关闭旧版";
    private string statusText = "安装进行中";
    private string elapsedText = "已用时 0 秒";
    private string stepsSummary = "已完成 0 · 当前 1 · 待办 4";
    private string resultText = "";
    private string failureStage = "";
    private string failureReason = "";
    private string logPath = "";
    private string rollbackStatus = "";
    private bool hasPercent;
    private double progressValue;
    private bool isTerminal;
    private bool isSuccess;
    private bool isFailure;

    public IReadOnlyList<FullInstallStageModel> Stages => stages;
    public string TargetVersion { get => targetVersion; private set => SetField(ref targetVersion, value); }
    public string CurrentAction { get => currentAction; private set => SetField(ref currentAction, value); }
    public string CurrentStageText { get => currentStageText; private set => SetField(ref currentStageText, value); }
    public string StatusText { get => statusText; private set => SetField(ref statusText, value); }
    public string ElapsedText { get => elapsedText; private set => SetField(ref elapsedText, value); }
    public string StepsSummary { get => stepsSummary; private set => SetField(ref stepsSummary, value); }
    public string ResultText { get => resultText; private set => SetField(ref resultText, value); }
    public string FailureStage { get => failureStage; private set => SetField(ref failureStage, value); }
    public string FailureReason { get => failureReason; private set => SetField(ref failureReason, value); }
    public string LogPath { get => logPath; private set => SetField(ref logPath, value); }
    public string RollbackStatus { get => rollbackStatus; private set => SetField(ref rollbackStatus, value); }
    public bool HasPercent { get => hasPercent; private set => SetField(ref hasPercent, value); }
    public double ProgressValue { get => progressValue; private set => SetField(ref progressValue, value); }
    public string PercentText => HasPercent ? $"{ProgressValue:0}%" : "";
    public bool IsIndeterminate => !HasPercent && !IsTerminal;
    public bool IsTerminal { get => isTerminal; private set => SetField(ref isTerminal, value); }
    public bool IsSuccess { get => isSuccess; private set => SetField(ref isSuccess, value); }
    public bool IsFailure { get => isFailure; private set => SetField(ref isFailure, value); }
    public bool ShowResult => IsTerminal && !IsFailure;

    public FullInstallWindowModel(string? targetVersion = null, string? defaultLogPath = null)
    {
        if (!string.IsNullOrWhiteSpace(targetVersion)) TargetVersion = targetVersion;
        if (!string.IsNullOrWhiteSpace(defaultLogPath)) LogPath = defaultLogPath;
        ApplyStageStates(0, FullInstallStageState.Current);
    }

    public void Apply(FullInstallProgressSnapshot snapshot)
    {
        if (!string.IsNullOrWhiteSpace(snapshot.TargetVersion)) TargetVersion = snapshot.TargetVersion!;
        if (!string.IsNullOrWhiteSpace(snapshot.Action)) CurrentAction = snapshot.Action!;
        CurrentStageText = snapshot.StageLabel;
        StatusText = snapshot.Status == "awaiting-initialization" ? "等待初始化"
            : snapshot.IsSuccess ? (snapshot.MetadataPending ? "安装完成，登记待重试" : "安装完成")
            : snapshot.IsFailure ? "安装未完成" : "安装进行中";
        ElapsedText = FormatElapsed(snapshot.Elapsed);
        HasPercent = snapshot.Percent is not null;
        ProgressValue = snapshot.Percent ?? 0;
        OnPropertyChanged(nameof(PercentText));
        ResultText = snapshot.ResultText ?? "";
        FailureStage = snapshot.FailureStage ?? "";
        FailureReason = snapshot.FailureReason ?? "";
        if (!string.IsNullOrWhiteSpace(snapshot.LogPath)) LogPath = snapshot.LogPath!;
        RollbackStatus = snapshot.RollbackStatus ?? "";
        IsTerminal = snapshot.IsTerminal;
        IsSuccess = snapshot.IsSuccess;
        IsFailure = snapshot.IsFailure;
        OnPropertyChanged(nameof(IsIndeterminate));
        OnPropertyChanged(nameof(ShowResult));

        currentStageIndex = (int)snapshot.Stage;
        ApplyStageStates(currentStageIndex, snapshot.IsFailure ? FullInstallStageState.Failed : snapshot.IsSuccess ? FullInstallStageState.Completed : FullInstallStageState.Current);
        var completed = stages.Count(stage => stage.State == FullInstallStageState.Completed);
        var pending = stages.Count - completed - (IsTerminal ? 0 : 1);
        StepsSummary = IsTerminal && IsSuccess
            ? $"已完成 {stages.Count} · 当前 0 · 待办 0"
            : $"已完成 {Math.Max(0, completed)} · 当前 {(IsTerminal ? 0 : currentStageIndex + 1)} · 待办 {Math.Max(0, pending)}";
    }

    private void ApplyStageStates(int current, FullInstallStageState currentState)
    {
        for (var index = 0; index < stages.Count; index++)
        {
            var state = index < current ? FullInstallStageState.Completed : index == current ? currentState : FullInstallStageState.Pending;
            stages[index].SetState(state);
        }
    }

    private static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed.TotalHours >= 1) return $"已用时 {(int)elapsed.TotalHours} 小时 {elapsed.Minutes} 分 {elapsed.Seconds} 秒";
        if (elapsed.TotalMinutes >= 1) return $"已用时 {(int)elapsed.TotalMinutes} 分 {elapsed.Seconds} 秒";
        return $"已用时 {(int)Math.Max(0, elapsed.TotalSeconds)} 秒";
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnPropertyChanged(propertyName);
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record FullInstallWindowOptions(
    string ProgressPath,
    string? TargetVersion = null,
    string? LogPath = null,
    string? ResultPath = null,
    string? JournalPath = null,
    DateTimeOffset? StartedAt = null,
    string? InstallRoot = null,
    string? DataRoot = null,
    string? AttemptRoot = null,
    string? InstallKind = null,
    string? AttemptId = null,
    bool Silent = false)
{
    public static FullInstallWindowOptions Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var silent = false;
        for (var index = 0; index < args.Length; index++)
        {
            var name = args[index];
            if (name.Equals("--silent", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Length &&
                bool.TryParse(args[index + 1], out var parsedSilent))
            {
                silent = parsedSilent;
                index++;
                continue;
            }
            if (!name.StartsWith("--", StringComparison.Ordinal) || index + 1 >= args.Length || !values.TryAdd(name, args[++index]))
                throw new ArgumentException("完整安装窗口参数无效。");
        }
        string Required(string name) => values.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new ArgumentException("完整安装窗口缺少参数：" + name);

        var installRoot = Path.GetFullPath(Required("--install-root"));
        var dataRoot = Path.GetFullPath(Required("--data-root"));
        var hasAttempt = values.TryGetValue("--attempt-dir", out var suppliedAttemptRoot) && !string.IsNullOrWhiteSpace(suppliedAttemptRoot);
        var hasLegacy = values.TryGetValue("--staging-root", out var legacyAttemptRoot) && !string.IsNullOrWhiteSpace(legacyAttemptRoot);
        if (hasAttempt == hasLegacy) throw new ArgumentException("完整安装窗口必须且只能指定一个 attempt 目录。");
        var attemptRoot = AttemptDirectory.Validate(dataRoot, hasAttempt ? suppliedAttemptRoot! : legacyAttemptRoot!);
        var version = Required("--version");
        var installKind = Required("--install-kind");
        var attemptId = values.TryGetValue("--attempt-id", out var suppliedAttempt) && Guid.TryParse(suppliedAttempt, out var parsedAttempt)
            ? parsedAttempt.ToString("D") : Guid.NewGuid().ToString("D");
        if (values.Keys.Any(key => key is not ("--install-root" or "--data-root" or "--attempt-dir" or "--staging-root" or "--version" or "--install-kind" or "--attempt-id")) ||
            installKind is not ("fresh" or "existing")) throw new ArgumentException("完整安装窗口参数无效。");

        var updaterDirectory = Path.Combine(attemptRoot, "updater");
        return new FullInstallWindowOptions(
            Path.Combine(updaterDirectory, "progress.json"), version,
            Path.Combine(dataRoot, "logs", "maintenance.log"),
            Path.Combine(updaterDirectory, "result.json"),
            Path.Combine(dataRoot, "config", "maintenance-transaction.json"),
            DateTimeOffset.UtcNow, installRoot, dataRoot, attemptRoot, installKind, attemptId, silent);
    }
}

public sealed record FullInstallProgressSnapshot(
    FullInstallStage Stage,
    string StageLabel,
    string? Action,
    string? TargetVersion,
    string? Status,
    TimeSpan Elapsed,
    double? Percent,
    bool IsTerminal,
    bool IsSuccess,
    bool IsFailure,
    string? ResultText,
    string? FailureStage,
    string? FailureReason,
    string? LogPath,
    string? RollbackStatus,
    bool MetadataPending = false);

public static class FullInstallProgressReader
{
    public static FullInstallProgressSnapshot Read(FullInstallWindowOptions options, DateTimeOffset startedAt)
    {
        ArgumentNullException.ThrowIfNull(options);
        var progress = ReadObject(options.ProgressPath, startedAt.UtcDateTime, options.AttemptId);
        var result = ReadObject(options.ResultPath, startedAt.UtcDateTime, options.AttemptId);
        var rawStage = GetString(progress, "stage") ?? "";
        var action = GetString(progress, "item") ?? GetString(progress, "message");
        var stage = MapStage(rawStage, action, null);
        var status = GetString(result, "status") ?? GetString(progress, "status") ?? "running";
        var percent = ReadPercent(progress);
        var elapsedSeconds = GetInt64(progress, "elapsedSeconds");
        var elapsed = elapsedSeconds is >= 0 ? TimeSpan.FromSeconds(elapsedSeconds.Value) : DateTimeOffset.UtcNow - startedAt;
        var resultOk = GetBool(result, "ok");
        var isSuccess = resultOk == true;
        var awaitingInitialization = status == "awaiting-initialization";
        var awaitingClientLaunch = status == "awaiting-client-launch";
        var isFailure = resultOk == false && !awaitingInitialization && !awaitingClientLaunch;
        var terminal = isSuccess || isFailure || awaitingInitialization || awaitingClientLaunch;
        var targetVersion = GetString(result, "version") ?? options.TargetVersion;
        var failureReason = GetString(result, "error") ?? (status == "failed" ? GetString(progress, "message") : null);
        var rollback = GetRollbackStatus(result);
        var metadataPending = GetBool(result, "metadataPending") == true;
        var resultText = isSuccess ? DescribeSuccess(result, targetVersion) : awaitingInitialization ? DescribeInitialization() : awaitingClientLaunch ? "程序已提交，正在启动控制中心和托盘。" : null;
        if (isSuccess || awaitingInitialization || awaitingClientLaunch) stage = FullInstallStage.VerifyAndStart;
        if (awaitingInitialization) action = "完成初始化后验证服务与数据库";
        if (awaitingClientLaunch) action = "安装器正在启动控制中心和托盘";

        return new FullInstallProgressSnapshot(
            stage, StageLabel(stage), action, targetVersion, status,
            elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed, percent, terminal, isSuccess, isFailure,
            resultText, isFailure ? StageLabel(MapFailureStage(failureReason)) : null,
            failureReason, options.LogPath, rollback, metadataPending);
    }

    public static FullInstallProgressSnapshot? ReadResult(FullInstallWindowOptions options)
    {
        var result = ReadObject(options.ResultPath, options.StartedAt?.UtcDateTime, options.AttemptId);
        if (result is null) return null;
        var ok = GetBool(result, "ok");
        if (ok is null) return null;
        var status = GetString(result, "status") ?? (ok == true ? "succeeded" : "failed");
        var awaitingInitialization = status == "awaiting-initialization";
        var awaitingClientLaunch = status == "awaiting-client-launch";
        var failure = ok == false && !awaitingInitialization && !awaitingClientLaunch;
        var stage = failure ? MapFailureStage(GetString(result, "error")) : FullInstallStage.VerifyAndStart;
        var error = GetString(result, "error");
        return new FullInstallProgressSnapshot(
            stage, StageLabel(stage), awaitingInitialization ? "完成初始化后验证服务与数据库" : awaitingClientLaunch ? "正在启动控制中心和托盘" : ok == true ? "安装完成" : "安装事务失败",
            GetString(result, "version") ?? options.TargetVersion,
            status, TimeSpan.Zero, null, true, ok == true, failure,
            ok == true ? DescribeSuccess(result, GetString(result, "version") ?? options.TargetVersion) : awaitingInitialization ? DescribeInitialization() : awaitingClientLaunch ? "程序已提交，正在启动控制中心和托盘。" : null,
            failure ? StageLabel(stage) : null, error, options.LogPath, GetRollbackStatus(result), GetBool(result, "metadataPending") == true);
    }
    private static string DescribeInitialization() => "程序已部署。请在 Novora 初始化向导完成配置；服务与数据库验证通过后才会完成安装。";
    private static string DescribeSuccess(JsonElement? result, string? version)
    {
        var details = GetString(result, "healthStatus") switch
        {
            "deferred-initialization" => "请完成初始化以验证服务和数据库。",
            "deferred-stopped" => "服务保持原停止状态；运行健康待启动后验证。",
            _ => ""
        };
        if (GetBool(result, "metadataPending") == true)
            details += "应用和卸载登记待下次运行安装器重试。";
        return $"Novora {version ?? "新版"} 已完成安装。{details}";
    }

    private static double? ReadPercent(JsonElement? progress)
    {
        if (progress is null) return null;
        var value = progress.Value;
        var current = GetInt64(value, "current") ?? 0;
        var total = GetInt64(value, "total") ?? 0;
        var bytesCurrent = GetInt64(value, "bytesCurrent") ?? 0;
        var bytesTotal = GetInt64(value, "bytesTotal") ?? 0;
        var filesCurrent = GetInt64(value, "filesCurrent") ?? 0;
        var filesTotal = GetInt64(value, "filesTotal") ?? 0;
        if (bytesTotal > 0) return ToPercent(bytesCurrent, bytesTotal);
        if (filesTotal > 0) return ToPercent(filesCurrent, filesTotal);
        if (total > 0) return ToPercent(current, total);
        return null;
    }

    private static double ToPercent(long current, long total) => Math.Clamp(current * 100d / total, 0, 100);

    private static FullInstallStage MapStage(string rawStage, string? action, string? journalPhase)
    {
        var value = $"{rawStage} {action} {journalPhase}".ToLowerInvariant();
        if (Contains(value, "回滚", "rollback", "恢复旧程序", "恢复旧版本")) return FullInstallStage.RestoreDataAndServices;
        if (Contains(value, "健康", "health", "验证并启动", "verify", "验证", "启动新版", "launch", "completed")) return FullInstallStage.VerifyAndStart;
        if (Contains(value, "恢复数据", "恢复服务", "database-restored", "restore", "provision", "register", "服务", "启动服务")) return FullInstallStage.RestoreDataAndServices;
        if (Contains(value, "替换程序", "切换暂存", "deploy", "replace", "cleanup", "staging", "程序文件", "基础安装")) return FullInstallStage.ReplaceProgram;
        if (Contains(value, "备份", "backup", "database", "snapshot", "保护数据", "dump")) return FullInstallStage.ProtectData;
        return FullInstallStage.PrepareAndClose;
    }

    private static bool Contains(string value, params string[] terms) => terms.Any(value.Contains);

    private static string StageLabel(FullInstallStage stage) => stage switch
    {
        FullInstallStage.PrepareAndClose => "准备与关闭旧版",
        FullInstallStage.ProtectData => "保护数据",
        FullInstallStage.ReplaceProgram => "替换程序",
        FullInstallStage.RestoreDataAndServices => "恢复数据与服务",
        _ => "验证并启动"
    };

    private static FullInstallStage MapFailureStage(string? error)
    {
        var value = error?.ToLowerInvariant() ?? "";
        if (Contains(value, "回滚", "恢复", "rollback", "restore")) return FullInstallStage.RestoreDataAndServices;
        if (Contains(value, "备份", "数据库", "postgres", "backup")) return FullInstallStage.ProtectData;
        if (Contains(value, "部署", "程序文件", "install-runner", "deploy")) return FullInstallStage.ReplaceProgram;
        return FullInstallStage.PrepareAndClose;
    }

    private static string GetRollbackStatus(JsonElement? result)
    {
        var state = GetString(result, "status");
        if (state == "rolled-back") return "已恢复原程序与服务。";
        if (state == "rollback-failed") return "自动恢复未完成；请保留恢复记录并查看日志。";
        var status = GetString(result, "rollbackStatus");
        return string.IsNullOrWhiteSpace(status) ? "结果文件未记录回滚状态。" : status;
    }
    private static JsonElement? ReadObject(string? path, DateTime? notBefore, string? attemptId)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(attemptId) || !File.Exists(path)) return null;
        try
        {
            if (notBefore is not null && File.GetLastWriteTimeUtc(path) < notBefore.Value) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (!string.Equals(GetString(document.RootElement, "attemptId"), attemptId, StringComparison.OrdinalIgnoreCase)) return null;
            return document.RootElement.Clone();
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (JsonException) { return null; }
    }
    private static string? GetString(JsonElement? element, string name)
    {
        if (element is null || !element.Value.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        return value.GetString();
    }

    private static long? GetInt64(JsonElement? element, string name)
    {
        if (element is null || !element.Value.TryGetProperty(name, out var value)) return null;
        return value.TryGetInt64(out var number) ? number : null;
    }

    private static bool? GetBool(JsonElement? element, string name)
    {
        if (element is null || !element.Value.TryGetProperty(name, out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
        return value.GetBoolean();
    }
}
