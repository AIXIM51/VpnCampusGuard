using System.Runtime.InteropServices;

namespace VpnCampusGuard.Native;

internal static class WinInetNative
{
    [DllImport("wininet.dll", EntryPoint = "InternetSetOptionW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    public static bool RefreshSystemProxy()
    {
        var changed = InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0);
        var refreshed = InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0);
        return changed && refreshed;
    }
}
