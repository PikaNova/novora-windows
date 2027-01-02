using System.Diagnostics;

namespace Novora.Updater;

internal static class FullInstallObserver
{
    internal static bool CanFinish(FullInstallProgressSnapshot snapshot) =>
        snapshot.IsTerminal && snapshot.Status != "awaiting-client-launch";

    internal static bool IsOwnerRunning(int processId, long startTicks)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == startTicks;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }
}
