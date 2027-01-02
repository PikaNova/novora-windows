using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Novora.Updater;

public enum FullInstallStage
{
    PrepareAndClose,
    StopWrites,
    ProtectData,
    ReplaceProgram,
    RestoreDataAndServices,
    VerifyAndStart,
    CommitAndLaunch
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
        new(FullInstallStage.PrepareAndClose, "准备与校验"),
        new(FullInstallStage.StopWrites, "停止写入"),
        new(FullInstallStage.ProtectData, "保护数据"),
        new(FullInstallStage.ReplaceProgram, "部署与自检"),
        new(FullInstallStage.RestoreDataAndServices, "迁移与激活"),
        new(FullInstallStage.VerifyAndStart, "启动与验证"),
        new(FullInstallStage.CommitAndLaunch, "提交与启动界面")
    ];

    public OperationProgressDetails Details { get; } = new();
    private IReadOnlyList<InstallStepView> steps = [];
    public IReadOnlyList<InstallStepView> Steps { get => steps; private set => SetField(ref steps, value); }
    private string targetVersion = "等待读取";
    private string currentAction = "正在等待安装事务开始";
    private string currentStageText = "准备与校验";
    private string statusText = "安装进行中";
    private string elapsedText = "已用时 0 秒";
    private string stepsSummary = "等待实际安装计划";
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
    public string PercentText => HasPercent ? $"本步骤 {ProgressValue:0}%" : "";
    public bool IsIndeterminate => !HasPercent && !IsTerminal;
    public bool IsTerminal { get => isTerminal; private set => SetField(ref isTerminal, value); }
    public bool IsSuccess { get => isSuccess; private set => SetField(ref isSuccess, value); }
    public bool IsFailure { get => isFailure; private set => SetField(ref isFailure, value); }
    public bool ShowResult => IsTerminal && !IsFailure;

    public FullInstallWindowModel(string? targetVersion = null, string? defaultLogPath = null)
    {
        if (!string.IsNullOrWhiteSpace(targetVersion)) TargetVersion = targetVersion;
        if (!string.IsNullOrWhiteSpace(defaultLogPath)) LogPath = defaultLogPath;
        stages[0].SetState(FullInstallStageState.Current);
    }

    public void Apply(FullInstallProgressSnapshot snapshot)
    {
        if (!string.IsNullOrWhiteSpace(snapshot.TargetVersion)) TargetVersion = snapshot.TargetVersion!;
        if (!string.IsNullOrWhiteSpace(snapshot.Action)) CurrentAction = OperationProgressDetails.Clean(snapshot.Action!);
        CurrentStageText = snapshot.StageLabel;
        StatusText = snapshot.Status == "awaiting-initialization" ? "等待初始化"
            : snapshot.Status == "awaiting-client-launch" ? "等待启动界面"
            : snapshot.Status == "client-launch-failed" ? "应用已提交，界面启动失败"
            : snapshot.Status == "rolled-back" ? "安装未完成，已回滚"
            : snapshot.Status == "rollback-failed" ? "自动恢复未完成"
            : snapshot.IsSuccess ? (snapshot.MetadataPending ? "安装完成，登记待重试" : "安装完成")
            : snapshot.IsFailure ? "安装未完成" : "安装进行中";
        ElapsedText = FormatElapsed(snapshot.Elapsed);
        HasPercent = snapshot.Percent is not null && !snapshot.IsTerminal;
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

        Details.Apply(snapshot.Sample, DateTimeOffset.UtcNow, snapshot.IsTerminal);
        Steps = snapshot.Steps ?? [];
        foreach (var group in stages)
        {
            var members = Steps.Where(step => InstallStageCatalog.Group(step.Id) == group.Stage).ToArray();
            var state = members.Any(step => step.StateText == "失败") ? FullInstallStageState.Failed
                : members.Length > 0 && members.All(step => step.StateText is "已完成" or "已跳过") ? FullInstallStageState.Completed
                : group.Stage == snapshot.Stage && !snapshot.IsTerminal ? FullInstallStageState.Current
                : group.Stage == snapshot.Stage && snapshot.IsFailure ? FullInstallStageState.Failed : FullInstallStageState.Pending;
            group.SetState(state);
        }
        StepsSummary = Steps.Count == 0 ? "等待事务阶段记录"
            : $"已完成 {Steps.Count(s => s.StateText == "已完成")} · 跳过 {Steps.Count(s => s.StateText == "已跳过")} · 共 {Steps.Count} 步";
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
    bool Silent = false,
    bool ObserveOnly = false,
    int? OwnerProcessId = null,
    long? OwnerStartTicks = null)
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
        var observeOnly = values.TryGetValue("--observe-only", out var observeValue) && observeValue == "true";
        int? ownerId = values.TryGetValue("--owner-pid", out var pidValue) && int.TryParse(pidValue, out var pid) && pid > 0 ? pid : null;
        long? ownerTicks = values.TryGetValue("--owner-start-ticks", out var ticksValue) && long.TryParse(ticksValue, out var ticks) && ticks > 0 ? ticks : null;
        if ((values.ContainsKey("--observe-only") && !observeOnly) ||
            (observeOnly && (ownerId is null || ownerTicks is null || !Guid.TryParse(suppliedAttempt, out _))) ||
            (!observeOnly && (values.ContainsKey("--owner-pid") || values.ContainsKey("--owner-start-ticks"))))
            throw new ArgumentException("重连窗口必须指定原事务及后台进程身份。");
        if (values.Keys.Any(key => key is not ("--observe-only" or "--owner-pid" or "--owner-start-ticks" or "--install-root" or "--data-root" or "--attempt-dir" or "--staging-root" or "--version" or "--install-kind" or "--attempt-id")) ||
            installKind is not ("fresh" or "existing")) throw new ArgumentException("完整安装窗口参数无效。");

        var updaterDirectory = Path.Combine(attemptRoot, "updater");
        return new FullInstallWindowOptions(
            Path.Combine(updaterDirectory, "progress.json"), version,
            Path.Combine(dataRoot, "logs", "maintenance.log"),
            Path.Combine(updaterDirectory, "result.json"),
            Path.Combine(dataRoot, "config", "maintenance-transaction.json"),
            DateTimeOffset.UtcNow, installRoot, dataRoot, attemptRoot, installKind, attemptId, silent, observeOnly, ownerId, ownerTicks);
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
    bool MetadataPending = false,
    OperationProgressSample? Sample = null,
    IReadOnlyList<InstallStepView>? Steps = null);

public static class FullInstallProgressReader
{
    public static FullInstallProgressSnapshot Read(FullInstallWindowOptions options, DateTimeOffset startedAt)
    {
        ArgumentNullException.ThrowIfNull(options);
        var progress = ReadObject(options.ProgressPath, startedAt.UtcDateTime, options.AttemptId);
        var result = ReadObject(options.ResultPath, startedAt.UtcDateTime, options.AttemptId);
        var journal = ReadJournal(options.JournalPath, options.AttemptId);
        var phaseId = GetString(progress, "phaseId");
        var journalPhase = GetString(journal, "CurrentStage");
        var rawStage = GetString(progress, "stage") ?? "";
        var action = GetString(progress, "item") ?? GetString(progress, "message");
        var stage = phaseId is { Length: > 0 } ? InstallStageCatalog.Group(phaseId)
            : journalPhase is { Length: > 0 } ? InstallStageCatalog.Group(journalPhase) : MapStage(rawStage, action, null);
        var sample = progress is { } p ? OperationProgressSample.Read(p, File.GetLastWriteTimeUtc(options.ProgressPath)) : null;
        var plan = ReadArray(progress, "planStages");
        var completed = ReadArray(journal, "CompletedStages");
        var skipped = ReadArray(progress, "skippedStages");
        var failed = GetString(journal, "FailedStage");
        var steps = plan.Select(id => new InstallStepView(id, InstallStageCatalog.Label(id),
            id == failed ? "失败" : skipped.Contains(id) ? "已跳过" : completed.Contains(id) ? "已完成"
            : id == journalPhase ? "进行中" : "待处理")).ToArray();
        if (GetString(journal, "Status") is "RollingBack" or "RolledBack" or "RecoveryRequired")
        {
            action = GetString(journal, "Status") switch { "RollingBack" => "正在恢复原程序与服务", "RolledBack" => "已回滚原程序与服务", _ => "恢复未完成，请保留恢复记录" };
            if (sample is not null) sample = sample with { Action = action, Current = 0, Total = null, Bytes = 0, BytesTotal = null, Files = 0, FilesTotal = null, Status = "recovery" };
        }
        var status = GetString(result, "status") ?? GetString(progress, "status") ?? "running";
        var percent = sample?.Percent;
        var elapsed = DateTimeOffset.UtcNow - startedAt;
        var resultOk = GetBool(result, "ok");
        var isSuccess = resultOk == true;
        var awaitingInitialization = status == "awaiting-initialization";
        var awaitingClientLaunch = status == "awaiting-client-launch";
        var isFailure = resultOk == false && !awaitingInitialization && !awaitingClientLaunch;
        var terminal = isSuccess || isFailure || awaitingInitialization || awaitingClientLaunch;
        var targetVersion = GetString(result, "version") ?? options.TargetVersion;
        var failureReason = GetString(result, "error") ?? (status == "failed" ? GetString(progress, "message") : null);
        var rollback = GetString(journal, "Status") switch
        {
            "RolledBack" => "已恢复原程序与服务。",
            "RecoveryRequired" => "自动恢复未完成；请保留恢复记录并查看日志。",
            "RollingBack" => "正在恢复原程序与服务。", _ => GetRollbackStatus(result)
        };
        if (isFailure && GetString(journal, "Status") == "RolledBack") status = "rolled-back";
        if (isFailure && GetString(journal, "Status") == "RecoveryRequired") status = "rollback-failed";
        var metadataPending = GetBool(result, "metadataPending") == true;
        var resultText = isSuccess ? DescribeSuccess(result, targetVersion) : awaitingInitialization ? DescribeInitialization() : awaitingClientLaunch ? "程序已提交，正在启动控制中心和托盘。" : null;
        if (isSuccess || awaitingClientLaunch) stage = FullInstallStage.CommitAndLaunch;
        if (awaitingInitialization) stage = FullInstallStage.VerifyAndStart;
        if (awaitingInitialization) action = "完成初始化后验证服务与数据库";
        if (awaitingClientLaunch) action = "安装器正在启动控制中心和托盘";

        return new FullInstallProgressSnapshot(
            stage, StageLabel(stage), action, targetVersion, status,
            elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed, percent, terminal, isSuccess, isFailure,
            resultText, isFailure ? failed is { Length: > 0 } ? InstallStageCatalog.Label(failed) : StageLabel(MapFailureStage(failureReason)) : null,
            failureReason, options.LogPath, rollback, metadataPending, sample, steps);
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
        var details = GetString(result, "status") == "client-launch-failed" ? "应用已提交，但控制中心或托盘启动失败；请查看安装交接日志。" : GetString(result, "healthStatus") switch
        {
            "deferred-initialization" => "请完成初始化以验证服务和数据库。",
            "deferred-stopped" => "服务保持原停止状态；运行健康待启动后验证。",
            _ => ""
        };
        if (GetBool(result, "metadataPending") == true)
            details += "应用和卸载登记待下次运行安装器重试。";
        return $"Novora {version ?? "新版"} 已完成安装。{details}";
    }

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
        FullInstallStage.PrepareAndClose => "准备与校验",
        FullInstallStage.StopWrites => "停止写入",
        FullInstallStage.CommitAndLaunch => "提交与启动界面",
        FullInstallStage.ProtectData => "保护数据",
        FullInstallStage.ReplaceProgram => "部署与自检",
        FullInstallStage.RestoreDataAndServices => "迁移与激活",
        _ => "启动与验证"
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
    private static string[] ReadArray(JsonElement? element, string name) =>
        element is { } e && e.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray() : [];

    private static JsonElement? ReadJournal(string? path, string? attemptId)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(attemptId) || !File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("Checkpoint", out var checkpoint) ||
                !string.Equals(GetString(checkpoint, "AttemptId"), attemptId, StringComparison.OrdinalIgnoreCase)) return null;
            return doc.RootElement.Clone();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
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
        if (element is null || !element.Value.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number) return null;
        return value.TryGetInt64(out var number) ? number : null;
    }

    private static bool? GetBool(JsonElement? element, string name)
    {
        if (element is null || !element.Value.TryGetProperty(name, out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
        return value.GetBoolean();
    }
}
