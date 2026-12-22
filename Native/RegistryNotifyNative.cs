using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VpnCampusGuard.Native;

internal static class RegistryNotifyNative
{
    private static readonly IntPtr CurrentUser = new(unchecked((int)0x80000001));
    private const int KeyNotify = 0x0010;
    private const uint NotifyChangeLastSet = 0x00000004;

    public static int OpenCurrentUserKey(string path, out IntPtr key) =>
        RegOpenKeyEx(CurrentUser, path, 0, KeyNotify, out key);

    public static int WatchLastSet(IntPtr key, SafeWaitHandle changeEvent) =>
        RegNotifyChangeKeyValue(key, false, NotifyChangeLastSet, changeEvent, true);

    [DllImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyEx(IntPtr key, string subKey, uint options, int access, out IntPtr result);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    internal static extern int RegCloseKey(IntPtr key);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegNotifyChangeKeyValue(IntPtr key, [MarshalAs(UnmanagedType.Bool)] bool watchSubtree,
        uint notifyFilter, SafeWaitHandle changeEvent, [MarshalAs(UnmanagedType.Bool)] bool asynchronous);
}
