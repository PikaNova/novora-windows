using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Novora.Maintenance;

internal static class ProcessTree
{
    private const uint SnapshotProcesses = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExecutableFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(nint snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(nint snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);

    public static IReadOnlyCollection<ProcessIdentity> Descendants(int rootProcessId)
    {
        var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
        if (snapshot == (nint)(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var children = new Dictionary<int, List<int>>();
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            if (Process32First(snapshot, ref entry))
            {
                do
                {
                    var parent = (int)entry.ParentProcessId;
                    if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
                    list.Add((int)entry.ProcessId);
                    entry.Size = (uint)Marshal.SizeOf<ProcessEntry>();
                } while (Process32Next(snapshot, ref entry));
            }

            var result = new HashSet<int>();
            var pending = new Queue<int>();
            pending.Enqueue(rootProcessId);
            while (pending.TryDequeue(out var parent))
            {
                if (!children.TryGetValue(parent, out var descendants)) continue;
                foreach (var child in descendants)
                    if (result.Add(child)) pending.Enqueue(child);
            }
            return result
                .Select(TryGetIdentity)
                .Where(identity => identity is not null)
                .Select(identity => identity!)
                .ToArray();
        }
        finally { CloseHandle(snapshot); }
    }

    public static bool IsRunning(ProcessIdentity identity)
    {
        var current = TryGetIdentity(identity.ProcessId);
        return current is not null && current.StartTimeUtc == identity.StartTimeUtc &&
            (identity.ExecutablePath is null || current.ExecutablePath is null ||
             string.Equals(identity.ExecutablePath, current.ExecutablePath, StringComparison.OrdinalIgnoreCase));
    }

    private static ProcessIdentity? TryGetIdentity(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited) return null;
            var startTime = process.StartTime.ToUniversalTime();
            string? executablePath = null;
            try { executablePath = process.MainModule?.FileName; }
            catch (System.ComponentModel.Win32Exception) { }
            catch (InvalidOperationException) { }
            catch (NotSupportedException) { }
            return new ProcessIdentity(processId, startTime, executablePath);
        }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }
}

internal sealed record ProcessIdentity(int ProcessId, DateTime StartTimeUtc, string? ExecutablePath);
