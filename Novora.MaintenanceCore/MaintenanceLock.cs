using System.Diagnostics;
using System.Text.Json;

namespace Novora.MaintenanceCore;

/// <summary>
/// Crash-readable identity for the process that owns the named maintenance mutex.
/// The mutex remains the authority for exclusion; this file is evidence for recovery
/// and is never treated as a command or executable source.
/// </summary>
public sealed record MaintenanceLockIdentity(
    int SchemaVersion,
    Guid OperationId,
    string? AttemptId,
    int ProcessId,
    DateTimeOffset ProcessStartTimeUtc,
    string ExecutablePath,
    string JournalPath,
    DateTimeOffset AcquiredAtUtc);

public sealed class MaintenanceLockLease : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private bool disposed;
    private MaintenanceLockLease(string path) => Path = path;
    public string Path { get; }

    public static MaintenanceLockLease Acquire(string journalPath, MaintenanceJournal journal)
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(journalPath)!, "current.lock");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var process = Process.GetCurrentProcess();
        var identity = new MaintenanceLockIdentity(
            1,
            journal.TransactionId,
            journal.Checkpoint?.AttemptId,
            process.Id,
            process.StartTime.ToUniversalTime(),
            System.IO.Path.GetFullPath(Environment.ProcessPath ?? process.MainModule?.FileName ?? "unknown"),
            System.IO.Path.GetFullPath(journalPath),
            DateTimeOffset.UtcNow);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(identity, JsonOptions));
            File.Move(temp, path, true);
            return new MaintenanceLockLease(path);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            var current = Read(Path);
            using var process = Process.GetCurrentProcess();
            var start = process.StartTime.ToUniversalTime();
            if (current is not null && current.ProcessId == process.Id && current.ProcessStartTimeUtc == start)
                File.Delete(Path);
        }
        catch { /* stale crash evidence is intentionally retained */ }
    }

    public static MaintenanceLockIdentity? Read(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<MaintenanceLockIdentity>(File.ReadAllText(path))
                : null;
        }
        catch (IOException) { return null; }
        catch (JsonException) { return null; }
    }

    public static bool IsOwnedByLiveProcess(MaintenanceLockIdentity identity)
    {
        try
        {
            using var process = Process.GetProcessById(identity.ProcessId);
            var start = process.StartTime.ToUniversalTime();
            return identity.SchemaVersion == 1 && start == identity.ProcessStartTimeUtc;
        }
        catch { return false; }
    }
}
