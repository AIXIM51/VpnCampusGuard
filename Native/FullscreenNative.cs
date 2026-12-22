using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Services;

namespace VpnCampusGuard.Native;

internal static class FullscreenNative
{
    private const uint MonitorDefaultToNearest = 2;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private static readonly HashSet<string> ExcludedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"
    };

    // 保留旧调用方使用的矩形全屏查询入口。
    public static bool TryGetFullscreenApp(out string? title)
    {
        var environment = Capture(IntPtr.Zero, detectFullscreen: true, runningProcessNames: null);
        title = environment.ForegroundTitle;
        return environment.IsForegroundFullscreen;
    }

    public static AutoHideEnvironment Capture(IntPtr floatingWindow, bool detectFullscreen,
        IReadOnlyCollection<string>? runningProcessNames)
    {
        var state = FullscreenNotificationState.None;
        if (detectFullscreen && SHQueryUserNotificationState(out var queried) == 0)
            state = queried;

        var environment = new AutoHideEnvironment(NotificationState: state,
            FloatingWindowMonitor: GetMonitorForWindow(floatingWindow), RunningProcessNames: runningProcessNames);
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero)
        {
            return state is FullscreenNotificationState.RunningD3DFullscreen or FullscreenNotificationState.PresentationMode
                ? environment
                : environment with { NotificationState = FullscreenNotificationState.None };
        }
        if (window == GetDesktopWindow() || window == GetShellWindow()
            || !IsWindowVisible(window) || IsIconic(window))
            return environment with { NotificationState = FullscreenNotificationState.None };

        if (GetWindowThreadProcessId(window, out var pid) == 0 || pid == (uint)Environment.ProcessId)
            return environment with { NotificationState = FullscreenNotificationState.None };

        var windowClass = new StringBuilder(256);
        if (GetClassName(window, windowClass, windowClass.Capacity) == 0 || ExcludedClasses.Contains(windowClass.ToString()))
            return environment with { NotificationState = FullscreenNotificationState.None };

        var monitor = GetMonitorForWindow(window);
        var processName = GetProcessName(pid);
        bool fullscreen = detectFullscreen && IsFullscreen(window, monitor);
        var title = detectFullscreen && (fullscreen || state is FullscreenNotificationState.Busy
            or FullscreenNotificationState.RunningD3DFullscreen or FullscreenNotificationState.PresentationMode)
            ? ReadTitle(window) : null;
        return environment with
        {
            IsForegroundEligible = true,
            IsForegroundFullscreen = fullscreen,
            ForegroundProcessName = processName,
            ForegroundTitle = title,
            ForegroundMonitor = monitor
        };
    }

    public static IntPtr GetMonitorForWindow(IntPtr hwnd) =>
        hwnd == IntPtr.Zero ? IntPtr.Zero : MonitorFromWindow(hwnd, MonitorDefaultToNearest);

    private static bool IsFullscreen(IntPtr window, IntPtr monitor)
    {
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetWindowRect(window, out var rect) || !GetMonitorInfo(monitor, ref info))
            return false;

        var bounds = info.Monitor;
        return Close(rect.Left, bounds.Left) && Close(rect.Top, bounds.Top)
            && Close(rect.Right, bounds.Right) && Close(rect.Bottom, bounds.Bottom);
    }

    private static string? ReadTitle(IntPtr window)
    {
        var length = Math.Min(GetWindowTextLength(window), 4095);
        if (length <= 0)
            return null;
        var text = new StringBuilder(length + 1);
        return GetWindowText(window, text, text.Capacity) > 0 ? text.ToString() : null;
    }

    private static string? GetProcessName(uint pid)
    {
        var processHandle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (processHandle != IntPtr.Zero)
        {
            try
            {
                var path = new StringBuilder(260);
                var size = path.Capacity;
                bool found = QueryFullProcessImageName(processHandle, 0, path, ref size);
                if (!found && Marshal.GetLastWin32Error() == 122)
                {
                    path = new StringBuilder(32768);
                    size = path.Capacity;
                    found = QueryFullProcessImageName(processHandle, 0, path, ref size);
                }
                if (found)
                    return AppConfig.NormalizeAutoHideProcessName(Path.GetFileName(path.ToString()));
            }
            finally { CloseHandle(processHandle); }
        }

        try
        {
            using var process = Process.GetProcessById((int)pid);
            return AppConfig.NormalizeAutoHideProcessName(process.ProcessName);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    private static bool Close(int left, int right) => Math.Abs((long)left - right) <= 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public Rect Monitor, Work;
        public uint Flags;
    }

    [DllImport("user32.dll", ExactSpelling = true)] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", ExactSpelling = true)] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll", ExactSpelling = true)] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll", ExactSpelling = true)] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int length);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowText(IntPtr window, StringBuilder title, int length);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextLengthW", ExactSpelling = true)]
    private static extern int GetWindowTextLength(IntPtr window);
    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHQueryUserNotificationState(out FullscreenNotificationState state);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>在有消息循环的界面线程创建，并在同一线程释放。</summary>
internal sealed class ForegroundWindowWatcher : IDisposable
{
    private const uint EventSystemForeground = 0x0003;
    private const uint EventSystemMinimizeStart = 0x0016;
    private const uint EventSystemMinimizeEnd = 0x0017;
    private const uint WinEventOutOfContext = 0;
    private const uint WinEventSkipOwnProcess = 2;
    private readonly WinEventProc _callback;
    private readonly Action _onChanged;
    private IntPtr _foregroundHook;
    private IntPtr _minimizeHook;
    private bool _disposed;

    public ForegroundWindowWatcher(Action onChanged)
    {
        _onChanged = onChanged;
        _callback = OnWinEvent;
        try
        {
            _foregroundHook = SetWinEventHook(EventSystemForeground, EventSystemForeground,
                IntPtr.Zero, _callback, 0, 0, WinEventOutOfContext | WinEventSkipOwnProcess);
            _minimizeHook = SetWinEventHook(EventSystemMinimizeStart, EventSystemMinimizeEnd,
                IntPtr.Zero, _callback, 0, 0, WinEventOutOfContext | WinEventSkipOwnProcess);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void OnWinEvent(IntPtr hook, uint type, IntPtr window, int objectId, int childId, uint threadId, uint time)
    {
        if (!_disposed)
            _onChanged();
    }

    public void Dispose()
    {
        _disposed = true;
        if (_foregroundHook != IntPtr.Zero)
        {
            UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }
        if (_minimizeHook != IntPtr.Zero)
        {
            UnhookWinEvent(_minimizeHook);
            _minimizeHook = IntPtr.Zero;
        }
    }

    private delegate void WinEventProc(IntPtr hook, uint type, IntPtr window, int objectId, int childId, uint threadId, uint time);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module,
        WinEventProc callback, uint processId, uint threadId, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hook);
}
