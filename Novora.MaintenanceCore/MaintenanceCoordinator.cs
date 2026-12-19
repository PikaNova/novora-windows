using System.Text.Json;
using System.Text.Json.Serialization;

namespace Novora.MaintenanceCore;

/// <summary>Terminal and in-flight states shared by maintenance operation plans.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MaintenanceStatus>))]
public enum MaintenanceStatus
{
    Running,
    RollingBack,
    Succeeded,
    Failed,
    RolledBack,
    RecoveryRequired
}

/// <summary>A named operation step. Rollback compensates effects of ExecuteAsync.</summary>
public sealed record MaintenanceStage(
    string Id,
    Func<CancellationToken, Task> ExecuteAsync,
    Func<CancellationToken, Task>? RollbackAsync = null);

/// <summary>Operation-specific ordered steps; the coordinator owns transaction mechanics only.</summary>
public sealed record MaintenancePlan(
    string Id,
    string? TargetVersion,
    IReadOnlyList<MaintenanceStage> Stages,
    bool IsRecovery = false,
    string[]? RecoverablePlanIds = null);

/// <summary>Durable recovery summary. Stage callbacks and sensitive payload are never serialized.</summary>
public sealed record MaintenanceJournal(
    int SchemaVersion,
    Guid TransactionId,
    string PlanId,
    string? TargetVersion,
    MaintenanceStatus Status,
    string? CurrentStage,
    string[] CompletedStages,
    string? FailedStage,
    string? Failure,
    string? RecoveryFailure,
    bool AbandonedLockObserved,
    DateTimeOffset UpdatedAt);

public sealed class MaintenanceBusyException(string lockName)
    : InvalidOperationException($"维护操作正在运行（{lockName}）。");

public sealed class MaintenanceRecoveryRequiredException(MaintenanceJournal journal)
    : InvalidOperationException("检测到未完成的维护事务；必须先执行对应恢复计划。")
{
    public MaintenanceJournal Journal { get; } = journal;
}

/// <summary>
/// Coordinates shared lock, crash-readable journal, ordered stages and reverse compensation.
/// RunAsync owns the named mutex on a dedicated blocking worker because Windows mutex
/// ownership is thread-affine; stage callbacks may still use async I/O.
/// </summary>
public sealed class MaintenanceCoordinator(string journalPath, string mutexName = @"Global\Novora.DatabaseMaintenance")
{
    public const string DefaultMutexName = @"Global\Novora.DatabaseMaintenance";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<MaintenanceStatus>() }
    };

    public string JournalPath { get; } = Path.GetFullPath(journalPath);
    public string MutexName { get; } = string.IsNullOrWhiteSpace(mutexName)
        ? throw new ArgumentException("Mutex name is required.", nameof(mutexName))
        : mutexName;

    public MaintenanceJournal? ReadJournal()
    {
        if (!File.Exists(JournalPath)) return null;
        return JsonSerializer.Deserialize<MaintenanceJournal>(File.ReadAllText(JournalPath), JsonOptions)
            ?? throw new InvalidDataException("Maintenance journal is empty or invalid.");
    }

    public static bool NeedsRecovery(MaintenanceJournal? journal) =>
        journal?.Status is MaintenanceStatus.Running or MaintenanceStatus.RollingBack or MaintenanceStatus.RecoveryRequired;

    public Task<MaintenanceJournal> RunAsync(MaintenancePlan plan, CancellationToken cancellationToken = default)
    {
        Validate(plan);
        return Task.Run(() => RunOnOwningThread(plan, cancellationToken), CancellationToken.None);
    }

    private MaintenanceJournal RunOnOwningThread(MaintenancePlan plan, CancellationToken token)
    {
        using var mutex = new Mutex(false, MutexName);
        var abandoned = false;
        try
        {
            try
            {
                if (!mutex.WaitOne(0)) throw new MaintenanceBusyException(MutexName);
            }
            catch (AbandonedMutexException)
            {
                abandoned = true; // The current thread owns the mutex after this exception.
            }

            var previous = ReadJournal();
            if (plan.IsRecovery && NeedsRecovery(previous) && plan.RecoverablePlanIds is { } allowed &&
                !allowed.Contains(previous!.PlanId, StringComparer.Ordinal))
                throw new MaintenanceRecoveryRequiredException(previous);
            if ((abandoned || NeedsRecovery(previous)) && !plan.IsRecovery)
            {
                var interrupted = previous is { Status: MaintenanceStatus.Running or MaintenanceStatus.RollingBack }
                    ? previous with
                    {
                        Status = MaintenanceStatus.RecoveryRequired,
                        Failure = previous.Failure ?? "The prior process exited while this transaction was active.",
                        AbandonedLockObserved = abandoned,
                        UpdatedAt = DateTimeOffset.UtcNow
                    }
                    : NewJournal(plan, MaintenanceStatus.RecoveryRequired) with
                    {
                        Failure = abandoned
                            ? "An abandoned maintenance lock was observed; inspect prior operation state before continuing."
                            : "A previous transaction still requires recovery.",
                        AbandonedLockObserved = abandoned
                    };
                WriteAtomic(JournalPath, interrupted);
                throw new MaintenanceRecoveryRequiredException(interrupted);
            }

            var journal = NewJournal(plan, MaintenanceStatus.Running);
            WriteAtomic(JournalPath, journal);
            var completed = new List<MaintenanceStage>();
            MaintenanceStage? current = null;
            try
            {
                foreach (var stage in plan.Stages)
                {
                    token.ThrowIfCancellationRequested();
                    current = stage;
                    journal = journal with { CurrentStage = stage.Id, UpdatedAt = DateTimeOffset.UtcNow };
                    WriteAtomic(JournalPath, journal);
                    stage.ExecuteAsync(token).GetAwaiter().GetResult();
                    completed.Add(stage);
                    current = null;
                    journal = journal with
                    {
                        CompletedStages = completed.Select(x => x.Id).ToArray(),
                        CurrentStage = null,
                        UpdatedAt = DateTimeOffset.UtcNow
                    };
                    WriteAtomic(JournalPath, journal);
                }

                journal = journal with { Status = MaintenanceStatus.Succeeded, CurrentStage = null, UpdatedAt = DateTimeOffset.UtcNow };
                WriteAtomic(JournalPath, journal);
                return journal;
            }
            catch (Exception failure)
            {
                journal = journal with
                {
                    Status = MaintenanceStatus.RollingBack,
                    FailedStage = current?.Id,
                    Failure = SafeMessage(failure),
                    CurrentStage = current?.Id,
                    UpdatedAt = DateTimeOffset.UtcNow
                };
                WriteAtomic(JournalPath, journal);

                // A failing stage may have made partial changes, so compensate it first.
                var rollbackStages = current is null ? completed.AsEnumerable().Reverse() : new[] { current }.Concat(completed.AsEnumerable().Reverse());
                try
                {
                    foreach (var stage in rollbackStages)
                    {
                        journal = journal with { CurrentStage = stage.Id, UpdatedAt = DateTimeOffset.UtcNow };
                        WriteAtomic(JournalPath, journal);
                        if (stage.RollbackAsync is null)
                            throw new InvalidOperationException($"Stage '{stage.Id}' has no automatic rollback action.");
                        stage.RollbackAsync(CancellationToken.None).GetAwaiter().GetResult();
                    }

                    journal = journal with { Status = MaintenanceStatus.RolledBack, CurrentStage = null, UpdatedAt = DateTimeOffset.UtcNow };
                }
                catch (Exception rollbackFailure)
                {
                    journal = journal with
                    {
                        Status = MaintenanceStatus.RecoveryRequired,
                        RecoveryFailure = SafeMessage(rollbackFailure),
                        UpdatedAt = DateTimeOffset.UtcNow
                    };
                }

                WriteAtomic(JournalPath, journal);
                return journal;
            }
        }
        finally
        {
            // WaitOne/AbandonedMutexException acquired ownership on this worker thread.
            try { mutex.ReleaseMutex(); }
            catch (ApplicationException) { /* WaitOne returned busy before ownership was acquired. */ }
        }
    }

    private static MaintenanceJournal NewJournal(MaintenancePlan plan, MaintenanceStatus status) => new(
        SchemaVersion: 1,
        TransactionId: Guid.NewGuid(),
        PlanId: plan.Id,
        TargetVersion: plan.TargetVersion,
        Status: status,
        CurrentStage: null,
        CompletedStages: [],
        FailedStage: null,
        Failure: null,
        RecoveryFailure: null,
        AbandonedLockObserved: false,
        UpdatedAt: DateTimeOffset.UtcNow);

    private static void Validate(MaintenancePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (string.IsNullOrWhiteSpace(plan.Id)) throw new ArgumentException("Plan id is required.", nameof(plan));
        if (plan.Stages is null || plan.Stages.Count == 0) throw new ArgumentException("A plan must contain at least one stage.", nameof(plan));
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var stage in plan.Stages)
        {
            if (stage is null || string.IsNullOrWhiteSpace(stage.Id) || stage.ExecuteAsync is null)
                throw new ArgumentException("Every stage requires an id and execute callback.", nameof(plan));
            if (!ids.Add(stage.Id)) throw new ArgumentException($"Duplicate stage id '{stage.Id}'.", nameof(plan));
        }
    }

    private static string SafeMessage(Exception error) =>
        string.IsNullOrWhiteSpace(error.Message) ? error.GetType().Name : error.Message;

    private static void WriteAtomic(string path, MaintenanceJournal journal)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, journal, JsonOptions);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
