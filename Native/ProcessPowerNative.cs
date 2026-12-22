using System.ComponentModel;
using System.Runtime.InteropServices;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Services;

namespace VpnCampusGuard.Native;

internal static class ProcessPowerNative
{
    private const int ProcessPowerThrottling = 4;
    private const uint ExecutionSpeed = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version, ControlMask, StateMask;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(IntPtr hProcess, int processInformationClass,
        ref ProcessPowerThrottlingState info, int size);

    public static void DisableExecutionSpeedThrottling(GuardLogger logger)
    {
        try
        {
            var state = new ProcessPowerThrottlingState { Version = 1, ControlMask = ExecutionSpeed, StateMask = 0 };
            if (!SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, Marshal.SizeOf<ProcessPowerThrottlingState>()))
            {
                int error = Marshal.GetLastWin32Error();
                logger.Write(LogSeverity.Info, "电源", "无法关闭进程执行速度节流，继续正常监控。",
                    $"Win32 {error}: {new Win32Exception(error).Message}");
            }
        }
        catch (EntryPointNotFoundException ex)
        {
            logger.Write(LogSeverity.Info, "电源", "系统不支持进程节流设置，继续正常监控。", ex.Message);
        }
    }
}
