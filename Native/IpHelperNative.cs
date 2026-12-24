using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace VpnCampusGuard.Native;

internal static class IpHelperNative
{
    internal sealed record HardwareRow(Guid Id, string Name, string Description, OperationalStatus Status,
        bool AdminEnabled, bool MediaDisconnected, ulong Luid = 0, uint Index = 0);

    public static IReadOnlyList<HardwareRow> GetHardwareEthernet()
    {
        if (GetIfTable2(out var table) != 0 || table == IntPtr.Zero)
            return Array.Empty<HardwareRow>();
        try
        {
            var count = Marshal.ReadInt32(table);
            var result = new List<HardwareRow>();
            for (var i = 0; i < count; i++)
            {
                var address = IntPtr.Add(table, checked(TableRowOffset + i * RowSize));
                var row = Marshal.PtrToStructure<InterfaceRow>(address);
                if (!IsHardware(row) || !IsEthernet(row.Type) || row.Id == Guid.Empty)
                    continue;
                result.Add(new(row.Id, ReadRowText(address, AliasOffset), ReadRowText(address, DescriptionOffset),
                    row.OperStatus, row.AdminStatus == 1, IsMediaDisconnected(row), row.Luid, row.Index));
            }
            return result;
        }
        finally { FreeMibTable(table); }
    }

    private static bool IsEthernet(uint type) => type is 6 or 26 or 62 or 69 or 117;
    private static bool IsHardware(InterfaceRow row) => (row.Flags & 0x03) == 0x01 && row.TunnelType == 0;
    private static bool IsMediaDisconnected(InterfaceRow row) => row.MediaConnectState == 2 || (row.Flags & 0x10) != 0;
    private static string ReadRowText(IntPtr address, int offset) =>
        (Marshal.PtrToStringUni(IntPtr.Add(address, offset), 257) ?? "").Split('\0', 2)[0];

    // 使用 LUID 重新查物理链路。回调中的 IP 接口行不提供媒体连接状态。
    public static IDisposable? WatchEthernetLink(Action<Guid?> onChange) => LinkWatcher.Create(onChange);

    private sealed class LinkWatcher
        : IDisposable
    {
        private readonly IpInterfaceChangeCallback _callback;
        private IntPtr _handle;

        private LinkWatcher(Action<Guid?> onChange)
        {
            _callback = (_, ipRow, _) =>
            {
                try
                {
                    Guid? disconnected = null;
                    if (ipRow != IntPtr.Zero)
                    {
                        // MIB_IPINTERFACE_ROW 的 ADDRESS_FAMILY 后对齐到 NET_LUID（偏移 8）。
                        var row = new InterfaceRow { Luid = unchecked((ulong)Marshal.ReadInt64(ipRow, 8)) };
                        if (GetIfEntry2(ref row) == 0 && IsHardware(row) && IsEthernet(row.Type)
                            && row.AdminStatus == 1 && (row.OperStatus != OperationalStatus.Up || IsMediaDisconnected(row)))
                            disconnected = row.Id;
                    }
                    onChange(disconnected);
                }
                catch (Exception) { /* 不让托管异常越过系统回调。 */ }
            };
        }

        public static LinkWatcher? Create(Action<Guid?> onChange)
        {
            var watcher = new LinkWatcher(onChange);
            return NotifyIpInterfaceChange(0, watcher._callback, IntPtr.Zero, false, out watcher._handle) == 0
                ? watcher : null;
        }

        public void Dispose()
        {
            if (_handle != IntPtr.Zero)
                CancelMibChangeNotify2(Interlocked.Exchange(ref _handle, IntPtr.Zero));
            GC.KeepAlive(_callback);
        }
    }

    public static bool IsHardwareInterface(string id)
    {
        if (!Guid.TryParse(id, out var guid) || ConvertInterfaceGuidToLuid(in guid, out var luid) != 0)
            return false;

        var row = new InterfaceRow { Luid = luid };
        // HardwareInterface 位必须置位，FilterInterface 位必须清零。
        return GetIfEntry2(ref row) == 0 && IsHardware(row);
    }

    public static bool TryGetBestInterface(IPAddress address, out uint index)
    {
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return GetBestInterface(BitConverter.ToUInt32(bytes), out index) == 0;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var destination = new SocketAddressV6
            {
                Family = (ushort)AddressFamily.InterNetworkV6, AddressLow = BitConverter.ToUInt64(bytes, 0),
                AddressHigh = BitConverter.ToUInt64(bytes, 8), ScopeId = (uint)address.ScopeId
            };
            return GetBestInterfaceEx(in destination, out index) == 0;
        }
        index = 0;
        return false;
    }

    [StructLayout(LayoutKind.Explicit, Size = 28)]
    private struct SocketAddressV6
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(8)] public ulong AddressLow;
        [FieldOffset(16)] public ulong AddressHigh;
        [FieldOffset(24)] public uint ScopeId;
    }

    // Windows SDK 默认 8 字节打包；这些原生结构不含指针，在 x86 与 x64 布局相同。
    // MIB_IF_TABLE2: ULONG NumEntries + 4 字节填充；MIB_IF_ROW2 的 20 个计数器从 1192 开始。
    internal const int TableRowOffset = 8, RowSize = 1352, AliasOffset = 28, DescriptionOffset = 542;
    [StructLayout(LayoutKind.Explicit, Pack = 8, Size = RowSize)]
    internal struct InterfaceRow
    {
        [FieldOffset(0)] public ulong Luid;
        [FieldOffset(8)] public uint Index;
        [FieldOffset(12)] public Guid Id;
        [FieldOffset(1128)] public uint Type;
        [FieldOffset(1132)] public uint TunnelType;
        [FieldOffset(1152)] public byte Flags;
        [FieldOffset(1156)] public OperationalStatus OperStatus;
        [FieldOffset(1160)] public uint AdminStatus;
        [FieldOffset(1164)] public uint MediaConnectState;
    }

    public static bool TryGetInterfaceMetric(ulong luid, ushort addressFamily, out bool automaticMetric, out uint metric)
    {
        automaticMetric = false;
        metric = 0;
        try
        {
            var row = new MibIpInterfaceRow();
            InitializeIpInterfaceEntry(ref row);
            row.Family = addressFamily;
            row.InterfaceLuid = luid;
            var status = GetIpInterfaceEntry(ref row);
            if (status != 0)
                return false;
            automaticMetric = row.UseAutomaticMetric != 0;
            metric = row.Metric;
            return true;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch (ExternalException) { return false; }
    }

    public static bool TryConvertInterfaceIndexToLuid(uint interfaceIndex, out ulong luid)
    {
        luid = 0;
        try { return ConvertInterfaceIndexToLuid(interfaceIndex, out luid) == 0 && luid != 0; }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch (ExternalException) { return false; }
    }

    public static bool TrySetInterfaceMetric(ulong luid, ushort addressFamily, bool automaticMetric, uint metric) =>
        TrySetInterfaceMetric(luid, addressFamily, automaticMetric, metric, out _);

    public static bool TrySetInterfaceMetric(ulong luid, ushort addressFamily, bool automaticMetric, uint metric, out string? error)
    {
        error = null;
        try
        {
            var row = new MibIpInterfaceRow();
            InitializeIpInterfaceEntry(ref row);
            row.Family = addressFamily;
            row.InterfaceLuid = luid;
            var getStatus = GetIpInterfaceEntry(ref row);
            if (getStatus != 0)
            {
                error = $"GetIpInterfaceEntry 失败 (Win32={getStatus})";
                return false;
            }
            // Windows SetIpInterfaceEntry 要求 IPv4 行的 SitePrefixLength 必须清零，否则返回 ERROR_INVALID_PARAMETER。
            if (addressFamily == 2)
                row.SitePrefixLength = 0;
            row.UseAutomaticMetric = automaticMetric ? (byte)1 : (byte)0;
            row.Metric = automaticMetric ? 0u : metric;
            var setStatus = SetIpInterfaceEntry(ref row);
            if (setStatus != 0)
            {
                error = $"SetIpInterfaceEntry 失败 (Win32={setStatus})";
                return false;
            }
            if (!TryGetInterfaceMetric(luid, addressFamily, out var auto, out var value))
            {
                error = "设置后无法读回接口跃点";
                return false;
            }
            if (auto != automaticMetric || (!automaticMetric && value != metric))
            {
                error = $"读回跃点不匹配 (期望 auto={automaticMetric}, metric={metric}; 实际 auto={auto}, metric={value})";
                return false;
            }
            return true;
        }
        catch (DllNotFoundException ex) { error = ex.Message; return false; }
        catch (EntryPointNotFoundException ex) { error = ex.Message; return false; }
        catch (ExternalException ex) { error = ex.Message; return false; }
    }

    [StructLayout(LayoutKind.Explicit, Size = 168)]
    internal struct MibIpInterfaceRow
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(8)] public ulong InterfaceLuid;
        [FieldOffset(44)] public byte UseAutomaticMetric;
        [FieldOffset(144)] public uint SitePrefixLength;
        [FieldOffset(148)] public uint Metric;
        [FieldOffset(152)] public uint NlMtu;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void IpInterfaceChangeCallback(IntPtr context, IntPtr row, uint notificationType);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIfTable2(out IntPtr table);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void FreeMibTable(IntPtr table);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint NotifyIpInterfaceChange(ushort family, IpInterfaceChangeCallback callback,
        IntPtr context, [MarshalAs(UnmanagedType.U1)] bool initialNotification, out IntPtr handle);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint CancelMibChangeNotify2(IntPtr handle);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceGuidToLuid(in Guid interfaceGuid, out ulong luid);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceIndexToLuid(uint interfaceIndex, out ulong luid);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIfEntry2(ref InterfaceRow row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void InitializeIpInterfaceEntry(ref MibIpInterfaceRow row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIpInterfaceEntry(ref MibIpInterfaceRow row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint SetIpInterfaceEntry(ref MibIpInterfaceRow row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetBestInterface(uint destination, out uint index);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetBestInterfaceEx(in SocketAddressV6 destination, out uint index);
}
