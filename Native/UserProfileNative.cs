using System.Runtime.InteropServices;
using System.Text;

namespace VpnCampusGuard.Native;

/// <summary>
/// 当进程意外在 SYSTEM/服务上下文中解析到 systemprofile 时，
/// 通过 Windows Terminal Services 与 UserEnv API 尝试定位当前交互登录用户的真实 Profile 目录。
/// </summary>
internal static class UserProfileNative
{
    private const uint InvalidSessionId = 0xFFFFFFFF;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("userenv.dll", EntryPoint = "GetUserProfileDirectoryW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserProfileDirectory(IntPtr hToken, StringBuilder? lpProfileDir, ref uint lpcchSize);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    public static string? TryGetActiveConsoleUserProfileDirectory()
    {
        IntPtr token = IntPtr.Zero;
        try
        {
            uint sessionId = WTSGetActiveConsoleSessionId();
            if (sessionId == InvalidSessionId || !WTSQueryUserToken(sessionId, out token) || token == IntPtr.Zero)
            {
                return null;
            }

            uint size = 0;
            GetUserProfileDirectory(token, null, ref size);
            if (size == 0 || size > 32768)
            {
                return null;
            }

            var buffer = new StringBuilder((int)size);
            if (!GetUserProfileDirectory(token, buffer, ref size) || buffer.Length == 0)
            {
                return null;
            }

            return buffer.ToString();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            if (token != IntPtr.Zero)
            {
                CloseHandle(token);
            }
        }
    }
}
