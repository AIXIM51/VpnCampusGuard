using System.Runtime.InteropServices;

namespace VpnCampusGuard.Native;

internal static class DnsNative
{
    public static bool FlushResolverCache()
    {
        try { return DnsFlushResolverCache(); }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DnsFlushResolverCache();
}
