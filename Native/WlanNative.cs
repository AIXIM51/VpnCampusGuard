using System.Runtime.InteropServices;
using System.Text;

namespace VpnCampusGuard.Native;

internal static class WlanNative
{
    private const uint AccessDenied = 5;
    private const uint CurrentConnection = 7;
    private const int ConnectedState = 1;
    internal const string LocationHint = "无法读取 Wi-Fi 名称。请在 Windows 设置中开启位置服务和桌面应用位置访问，或改用 IP 网段、默认网关、DNS 后缀规则。";

    internal sealed record Connection(string? Ssid, string? ProfileName);
    internal sealed record Result(IReadOnlyDictionary<Guid, Connection> Connections, bool LocationPermissionRestricted);

    public static Result GetConnections(IReadOnlySet<Guid> physicalWirelessIds)
    {
        var connections = new Dictionary<Guid, Connection>();
        var restricted = false;
        var client = IntPtr.Zero;
        if (physicalWirelessIds.Count == 0)
            return new(connections, false);

        try
        {
            var status = WlanOpenHandle(2, IntPtr.Zero, out _, out client);
            if (status != 0)
                return new(connections, status == AccessDenied);

            var interfaces = IntPtr.Zero;
            try
            {
                status = WlanEnumInterfaces(client, IntPtr.Zero, out interfaces);
                if (status != 0 || interfaces == IntPtr.Zero)
                    return new(connections, status == AccessDenied);

                var header = Marshal.PtrToStructure<WlanInterfaceInfoListHeader>(interfaces);
                var offset = Marshal.SizeOf<WlanInterfaceInfoListHeader>();
                var size = Marshal.SizeOf<WlanInterfaceInfo>();
                for (var i = 0u; i < header.NumberOfItems; i++, offset += size)
                {
                    var info = Marshal.PtrToStructure<WlanInterfaceInfo>(IntPtr.Add(interfaces, offset));
                    if (info.State != ConnectedState || !physicalWirelessIds.Contains(info.InterfaceGuid))
                        continue;

                    var data = IntPtr.Zero;
                    try
                    {
                        status = WlanQueryInterface(client, in info.InterfaceGuid, CurrentConnection, IntPtr.Zero,
                            out var dataSize, out data, out _);
                        restricted |= status == AccessDenied;
                        if (status != 0 || data == IntPtr.Zero || dataSize < Marshal.SizeOf<WlanConnectionAttributes>())
                            continue;

                        var attributes = Marshal.PtrToStructure<WlanConnectionAttributes>(data);
                        if (attributes.State != ConnectedState)
                            continue;
                        var ssid = attributes.Association.Ssid;
                        var name = ssid.Length is > 0 and <= 32
                            ? Encoding.UTF8.GetString(ssid.Bytes, 0, (int)ssid.Length)
                            : null;
                        connections[info.InterfaceGuid] = new(name,
                            string.IsNullOrWhiteSpace(attributes.ProfileName) ? null : attributes.ProfileName);
                    }
                    finally
                    {
                        if (data != IntPtr.Zero)
                            WlanFreeMemory(data);
                    }
                }
            }
            finally
            {
                if (interfaces != IntPtr.Zero)
                    WlanFreeMemory(interfaces);
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        finally
        {
            if (client != IntPtr.Zero)
                WlanCloseHandle(client, IntPtr.Zero);
        }

        return new(connections, restricted);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WlanInterfaceInfoListHeader
    {
        public uint NumberOfItems;
        public uint Index;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanInterfaceInfo
    {
        public Guid InterfaceGuid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Description;
        public int State;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Dot11Ssid
    {
        public uint Length;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32, ArraySubType = UnmanagedType.U1)] public byte[] Bytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WlanAssociationAttributes
    {
        public Dot11Ssid Ssid;
        public int BssType;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6, ArraySubType = UnmanagedType.U1)] public byte[] Bssid;
        public int PhyType;
        public uint PhyIndex;
        public uint SignalQuality;
        public uint RxRate;
        public uint TxRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WlanSecurityAttributes
    {
        public int SecurityEnabled;
        public int OneXEnabled;
        public int AuthAlgorithm;
        public int CipherAlgorithm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanConnectionAttributes
    {
        public int State;
        public int ConnectionMode;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string ProfileName;
        public WlanAssociationAttributes Association;
        public WlanSecurityAttributes Security;
    }

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    private static extern uint WlanOpenHandle(uint version, IntPtr reserved, out uint negotiatedVersion, out IntPtr client);

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    private static extern uint WlanCloseHandle(IntPtr client, IntPtr reserved);

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    private static extern uint WlanEnumInterfaces(IntPtr client, IntPtr reserved, out IntPtr interfaces);

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    private static extern uint WlanQueryInterface(IntPtr client, in Guid interfaceGuid, uint opcode, IntPtr reserved,
        out uint dataSize, out IntPtr data, out int valueType);

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    private static extern void WlanFreeMemory(IntPtr memory);
}
