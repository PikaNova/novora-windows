using System.Text.Json;

namespace Novora.MaintenanceCore;

public sealed record RecoveryFlag(
    int SchemaVersion, Guid TransactionId, string PlanId, string JournalPath,
    string? AttemptRoot, string? InstallRoot, string? DataRoot, string? TargetVersion,
    DateTimeOffset CreatedAtUtc, bool ResumeAfterSuccess = false, bool AutomaticRetryBlocked = false);

public static class RecoveryFlagStore
{
    public static string PathFor(string journalPath) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(journalPath))!, "recovery.flag");

    public static void Write(string journalPath, MaintenanceJournal journal, bool resumeAfterSuccess = false)
    {
        var flag = new RecoveryFlag(1, journal.TransactionId, journal.PlanId, Path.GetFullPath(journalPath),
            journal.Checkpoint?.AttemptRoot, journal.Checkpoint?.InstallRoot, journal.Checkpoint?.DataRoot,
            journal.TargetVersion, DateTimeOffset.UtcNow, resumeAfterSuccess);
        WriteFlag(journalPath, flag);
    }

    public static void BlockAutomaticRetry(string journalPath, RecoveryFlag flag) => WriteFlag(journalPath, flag with { AutomaticRetryBlocked = true });

    // A successful application exit can still leave post-commit registration pending.
    // One automatic attempt is enough; the original user must resolve any remaining work.
    public static bool RecordAutomaticExit(string journalPath, Guid transactionId, int exitCode)
    {
        var current = Read(journalPath);
        if (current?.TransactionId != transactionId ||
            (exitCode is 0 or 10 && !(exitCode == 0 && current.ResumeAfterSuccess))) return false;
        BlockAutomaticRetry(journalPath, current);
        return true;
    }

    private static void WriteFlag(string journalPath, RecoveryFlag flag)
    {
        var file = PathFor(journalPath);
        var temp = file + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, flag);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, file, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static RecoveryFlag? Read(string journalPath) => File.Exists(PathFor(journalPath))
        ? JsonSerializer.Deserialize<RecoveryFlag>(File.ReadAllText(PathFor(journalPath))) : null;

    public static bool Matches(RecoveryFlag flag, MaintenanceJournal journal, string journalPath) =>
        flag.SchemaVersion == 1 && flag.TransactionId == journal.TransactionId && flag.PlanId == journal.PlanId &&
        string.Equals(Path.GetFullPath(flag.JournalPath), Path.GetFullPath(journalPath), StringComparison.OrdinalIgnoreCase) &&
        flag.AttemptRoot == journal.Checkpoint?.AttemptRoot && flag.InstallRoot == journal.Checkpoint?.InstallRoot &&
        flag.DataRoot == journal.Checkpoint?.DataRoot && flag.TargetVersion == journal.TargetVersion;

    public static void Clear(string journalPath) => File.Delete(PathFor(journalPath));
}
