using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VpnCampusGuard.Native;

internal static class ProcessTreeNative
{
    private const uint SnapshotProcesses = 0x00000002;
    private const int NoMoreFiles = 18;

    public static bool TryGetProtectedTrees(string name, out HashSet<uint> protectedTrees, out string? error)
    {
        protectedTrees = new HashSet<uint>();
        error = null;
        using var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
        if (snapshot.IsInvalid)
        {
            error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        var parents = new Dictionary<uint, uint>();
        var protectedProcesses = new HashSet<uint> { (uint)Environment.ProcessId };
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32First(snapshot, ref entry))
        {
            error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }
        do
        {
            parents[entry.Pid] = entry.ParentPid;
            var executable = entry.Executable;
            if (executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                executable = executable[..^4];
            if (string.Equals(executable, name, StringComparison.OrdinalIgnoreCase))
                protectedProcesses.Add(entry.Pid);
        } while (Process32Next(snapshot, ref entry));

        var status = Marshal.GetLastWin32Error();
        if (status != NoMoreFiles || !parents.ContainsKey((uint)Environment.ProcessId))
        {
            error = status != NoMoreFiles ? new Win32Exception(status).Message : "进程快照中没有当前进程。";
            return false;
        }

        foreach (var pid in protectedProcesses)
        {
            var current = pid;
            while (current != 0 && protectedTrees.Add(current) && parents.TryGetValue(current, out var parent))
                current = parent;
        }
        return true;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, UsageCount, Pid;
        public UIntPtr DefaultHeapId;
        public uint ModuleId, ThreadCount, ParentPid;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Executable;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);
}
