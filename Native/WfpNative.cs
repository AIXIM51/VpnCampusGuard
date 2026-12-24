using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using VpnCampusGuard.Services;

namespace VpnCampusGuard.Native;

internal enum WfpBlockOutcome
{
    Applied,
    SkippedMissingFile,
    Failed
}

internal sealed record WfpBlockResult(WfpBlockOutcome Outcome, string ExecutablePath, string? Details = null,
    ulong FilterIdV4 = 0, ulong FilterIdV6 = 0)
{
    public bool Applied => Outcome == WfpBlockOutcome.Applied;
}

internal sealed record WfpBlockedEntry(string RuleName, string ExecutablePath, DateTimeOffset LockedAt,
    ulong FilterIdV4, ulong FilterIdV6);
internal sealed record WfpIsolatedInterface(Guid AdapterId, ulong InterfaceLuid, uint InterfaceIndex, string AdapterName,
    IReadOnlyList<ulong> FilterIds);

internal interface IWfpOutboundBlocker : IDisposable
{
    WfpBlockResult Add(string executablePath, string ruleName);
    bool Remove(string executablePath);
    void ClearAndClose();
    IReadOnlyList<WfpBlockedEntry> Entries { get; }
    IReadOnlyList<WfpIsolatedInterface> IsolatedInterfaces => Array.Empty<WfpIsolatedInterface>();
    bool AddInterfaceIsolation(Guid adapterId, ulong interfaceLuid, uint interfaceIndex, string adapterName) => false;
    bool RemoveInterfaceIsolation(Guid adapterId) => true;
    void ClearInterfaceIsolations() { }
    void ClearAppBlocks() => ClearAndClose();
    void ClearAllAndClose() => ClearAndClose();
}

internal sealed class WfpNative : IWfpOutboundBlocker
{
    internal const uint FwpmSessionFlagDynamic = 0x00000001;
    internal const uint FwpMatchEqual = 0;
    internal const uint FwpByteBlobType = 12;
    internal const uint FwpUint8 = 1;
    internal const uint FwpUint16 = 2;
    internal const uint FwpUint64 = 4;
    internal const uint FwpActionBlock = 0x00001001;
    internal const uint FwpActionPermit = 0x00001002;
    internal const uint RpcCAuthnWinnt = 10;
    internal const uint FwpEFilterNotFound = 0x80320003;

    internal static readonly Guid AleAuthConnectV4 = new("c38d57d1-05a7-4c33-904f-7fbceee60e82");
    internal static readonly Guid AleAuthConnectV6 = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");
    internal static readonly Guid ConditionAleAppId = new("d78e1e87-8644-4ea5-9437-d809ecefc971");
    internal static readonly Guid ConditionIpLocalInterface = new("4cd62a49-59c3-4969-b7f3-bda5d32890a4");
    internal static readonly Guid ConditionIpProtocol = new("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7");
    internal static readonly Guid ConditionIpLocalPort = new("0c1ba1af-5765-453f-af22-a8f791ac775b");
    internal static readonly Guid ConditionIpRemotePort = new("c35a604d-d22b-4e1a-91b4-68f674ee674b");
    private static readonly Guid[] IsolationLayers = [
        new("c38d57d1-05a7-4c33-904f-7fbceee60e82"), new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4"),
        new("e1cd9fe7-f4b5-4273-96c0-592e487b8650"), new("a3b42c97-9f04-4672-b87e-cee9c483257f"),
        new("09e61aea-d214-46e2-9b21-b26b0b2f28c8"), new("e1735bde-013f-4655-b351-a49e15762df0"),
        new("5926dfc8-e3cf-4426-a283-dc393f5d0f9d"), new("634a869f-fc23-4b90-b0c1-bf620a36ae6f")];
    private static readonly Guid[] DhcpLayers = [IsolationLayers[0], IsolationLayers[2], IsolationLayers[4], IsolationLayers[6]];
    // 每个动态会话使用独立子层键，避免多实例并存时 FWP_E_ALREADY_EXISTS。
    private readonly Guid DynamicSubLayerKey = Guid.NewGuid();
    private readonly Guid InterfaceSubLayerKey = Guid.NewGuid();

    internal const int FwpmDisplayDataSize = 16;
    internal const int FwpByteBlobSize = 16;
    internal const int FwpmSessionSize = 72;
    internal const int FwpmSubLayerSize = 72;
    internal const int FwpValueSize = 16;
    internal const int FwpmFilterConditionSize = 40;
    internal const int FwpmActionSize = 20;
    internal const int FwpmFilterSize = 200;
    internal const int FwpmFilterRawContextOffset = 152;
    internal const int FwpmFilterReservedOffset = 168;
    internal const int FwpmFilterIdOffset = 176;
    internal const int FwpmFilterEffectiveWeightOffset = 184;

    private readonly object _sync = new();
    private readonly Dictionary<string, WfpBlockedEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, WfpIsolatedInterface> _isolated = [];
    private SafeFwpmEngineHandle? _engine;
    private bool _disposed;
    internal string? LastError { get; private set; }

    public IReadOnlyList<WfpBlockedEntry> Entries
    {
        get { lock (_sync) return _entries.Values.ToArray(); }
    }
    public IReadOnlyList<WfpIsolatedInterface> IsolatedInterfaces { get { lock (_sync) return _isolated.Values.ToArray(); } }

    public WfpBlockResult Add(string executablePath, string ruleName)
    {
        var normalized = VpnExecutablePathPolicy.TryNormalize(executablePath);
        if (normalized is null)
            return new(WfpBlockOutcome.Failed, executablePath, "VPN executable path is invalid or protected.");
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue(normalized, out var existing))
                return new(WfpBlockOutcome.Applied, normalized, null, existing.FilterIdV4, existing.FilterIdV6);
            if (!File.Exists(normalized))
                return new(WfpBlockOutcome.SkippedMissingFile, normalized, "VPN executable file is missing.");

            IntPtr appId = IntPtr.Zero;
            try
            {
                var status = FwpmGetAppIdFromFileName0(normalized, out appId);
                if (status != 0)
                {
                    if (IsMissingFileStatus(status))
                        return new(WfpBlockOutcome.SkippedMissingFile, normalized, $"FwpmGetAppIdFromFileName0: 0x{status:X8}");
                    return new(WfpBlockOutcome.Failed, normalized, $"FwpmGetAppIdFromFileName0: 0x{status:X8}");
                }

                EnsureEngine();
                var ids = AddFilters(appId, normalized);
                _entries[normalized] = new(ruleName, normalized, DateTimeOffset.Now, ids.V4, ids.V6);
                return new(WfpBlockOutcome.Applied, normalized, null, ids.V4, ids.V6);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ExternalException
                or InvalidOperationException)
            {
                if (_entries.Count == 0 && _isolated.Count == 0)
                {
                    _engine?.Dispose();
                    _engine = null;
                }
                return new(WfpBlockOutcome.Failed, normalized, ex.Message);
            }
            finally
            {
                if (appId != IntPtr.Zero)
                    FwpmFreeMemory0(ref appId);
            }
        }
    }

    public bool Remove(string executablePath)
    {
        var normalized = VpnExecutablePathPolicy.TryNormalize(executablePath) ?? executablePath;
        lock (_sync)
        {
            if (!_entries.TryGetValue(normalized, out var entry))
                return true;
            var success = true;
            if (_engine is { IsInvalid: false })
            {
                var began = false;
                try
                {
                    Check(FwpmTransactionBegin0(_engine, 0), "FwpmTransactionBegin0");
                    began = true;
                    success &= DeleteFilter(entry.FilterIdV4);
                    success &= DeleteFilter(entry.FilterIdV6);
                    if (!success)
                    {
                        FwpmTransactionAbort0(_engine);
                        began = false;
                    }
                    if (success)
                    {
                        Check(FwpmTransactionCommit0(_engine), "FwpmTransactionCommit0");
                        began = false;
                    }
                }
                catch
                {
                    if (began)
                        FwpmTransactionAbort0(_engine);
                    success = false;
                }
            }
            if (success)
            {
                _entries.Remove(normalized);
                if (_entries.Count == 0 && _isolated.Count == 0)
                {
                    _engine?.Dispose();
                    _engine = null;
                }
            }
            return success;
        }
    }

    public void ClearAndClose()
    {
        lock (_sync)
        {
            if (_engine is { IsInvalid: false })
                foreach (var isolated in _isolated.Values.ToArray())
                    foreach (var id in isolated.FilterIds)
                        DeleteFilter(id);
            if (_engine is { IsInvalid: false })
            {
                foreach (var entry in _entries.Values.ToArray())
                {
                    DeleteFilter(entry.FilterIdV4);
                    DeleteFilter(entry.FilterIdV6);
                }
            }
            _entries.Clear();
            _isolated.Clear();
            _engine?.Dispose();
            _engine = null;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            ClearAndClose();
        }
    }

    private void EnsureEngine()
    {
        if (_engine is { IsInvalid: false })
            return;
        IntPtr displayName = IntPtr.Zero;
        IntPtr displayDescription = IntPtr.Zero;
        try
        {
            displayName = Marshal.StringToHGlobalUni("VpnCampusGuard WFP dynamic session");
            displayDescription = Marshal.StringToHGlobalUni("Dynamic outbound VPN block and wired soft-isolation filters");
            var session = new FWPM_SESSION0
            {
                DisplayData = new FWPM_DISPLAY_DATA0 { Name = displayName, Description = displayDescription },
                Flags = FwpmSessionFlagDynamic
            };
            Check(FwpmEngineOpen0(null, RpcCAuthnWinnt, IntPtr.Zero, ref session, out var handle), "FwpmEngineOpen0");
            _engine = new SafeFwpmEngineHandle(handle);
            try
            {
                var subLayer = new FWPM_SUBLAYER0
                {
                    SubLayerKey = DynamicSubLayerKey,
                    DisplayData = new FWPM_DISPLAY_DATA0 { Name = displayName, Description = displayDescription },
                    Weight = 0xFFFF
                };
                Check(FwpmSubLayerAdd0(_engine, ref subLayer, IntPtr.Zero), "FwpmSubLayerAdd0");
                subLayer.SubLayerKey = InterfaceSubLayerKey;
                subLayer.Weight = 0xFFFE;
                Check(FwpmSubLayerAdd0(_engine, ref subLayer, IntPtr.Zero), "FwpmSubLayerAdd0(interface)");
            }
            catch
            {
                _engine.Dispose();
                _engine = null;
                throw;
            }
        }
        finally
        {
            if (displayDescription != IntPtr.Zero) Marshal.FreeHGlobal(displayDescription);
            if (displayName != IntPtr.Zero) Marshal.FreeHGlobal(displayName);
        }
    }

    private (ulong V4, ulong V6) AddFilters(IntPtr appId, string path)
    {
        IntPtr conditionMemory = IntPtr.Zero;
        IntPtr filterName = IntPtr.Zero;
        IntPtr filterDescription = IntPtr.Zero;
        var began = false;
        try
        {
            conditionMemory = Marshal.AllocHGlobal(Marshal.SizeOf<FWPM_FILTER_CONDITION0>());
            filterName = Marshal.StringToHGlobalUni("VpnCampusGuard WFP outbound block");
            filterDescription = Marshal.StringToHGlobalUni(path);
            var condition = new FWPM_FILTER_CONDITION0
            {
                FieldKey = ConditionAleAppId,
                MatchType = FwpMatchEqual,
                ConditionValue = new FWP_CONDITION_VALUE0 { Type = FwpByteBlobType, Value = appId }
            };
            Marshal.StructureToPtr(condition, conditionMemory, false);
            Check(FwpmTransactionBegin0(_engine!, 0), "FwpmTransactionBegin0");
            began = true;
            var v4 = AddFilter(AleAuthConnectV4, conditionMemory, filterName, filterDescription, out var id4);
            _ = v4;
            var v6 = AddFilter(AleAuthConnectV6, conditionMemory, filterName, filterDescription, out var id6);
            _ = v6;
            Check(FwpmTransactionCommit0(_engine!), "FwpmTransactionCommit0");
            began = false;
            return (id4, id6);
        }
        catch
        {
            if (began)
                FwpmTransactionAbort0(_engine!);
            throw;
        }
        finally
        {
            if (filterDescription != IntPtr.Zero) Marshal.FreeHGlobal(filterDescription);
            if (filterName != IntPtr.Zero) Marshal.FreeHGlobal(filterName);
            if (conditionMemory != IntPtr.Zero) Marshal.FreeHGlobal(conditionMemory);
        }
    }

    private bool AddFilter(Guid layerKey, IntPtr conditionMemory, IntPtr name, IntPtr description, out ulong id)
    {
        var filter = new FWPM_FILTER0
        {
            FilterKey = Guid.NewGuid(),
            DisplayData = new FWPM_DISPLAY_DATA0 { Name = name, Description = description },
            LayerKey = layerKey,
            SubLayerKey = DynamicSubLayerKey,
            Weight = new FWP_VALUE0 { Type = FwpUint8, Value = 15 },
            NumFilterConditions = 1,
            FilterCondition = conditionMemory,
            Action = new FWPM_ACTION0 { Type = FwpActionBlock }
        };
        Check(FwpmFilterAdd0(_engine!, ref filter, IntPtr.Zero, out id), "FwpmFilterAdd0");
        return true;
    }

    private bool DeleteFilter(ulong id)
    {
        if (id == 0)
            return true;
        var status = FwpmFilterDeleteById0(_engine!, id);
        return status == 0 || status == FwpEFilterNotFound;
    }

    public bool AddInterfaceIsolation(Guid adapterId, ulong interfaceLuid, uint interfaceIndex, string adapterName)
    {
        if (adapterId == Guid.Empty || interfaceLuid == 0)
            return false;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_isolated.ContainsKey(adapterId)) return true;
            var allocated = new List<IntPtr>();
            var ids = new List<ulong>();
            var began = false;
            try
            {
                EnsureEngine();
                var blockName = Marshal.StringToHGlobalUni("VpnCampusGuard wired soft-isolation block");
                allocated.Add(blockName);
                var dhcpName = Marshal.StringToHGlobalUni("VpnCampusGuard wired soft-isolation DHCP permit");
                allocated.Add(dhcpName);
                var description = Marshal.StringToHGlobalUni(string.IsNullOrWhiteSpace(adapterName) ? adapterId.ToString("D") : adapterName);
                allocated.Add(description);
                var luidMemory = Marshal.AllocHGlobal(sizeof(ulong));
                allocated.Add(luidMemory);
                Marshal.WriteInt64(luidMemory, unchecked((long)interfaceLuid));

                var conditionSize = Marshal.SizeOf<FWPM_FILTER_CONDITION0>();
                var blockCondition = Marshal.AllocHGlobal(conditionSize);
                allocated.Add(blockCondition);
                Marshal.StructureToPtr(Condition(ConditionIpLocalInterface, FwpUint64, luidMemory), blockCondition, false);

                var dhcpConditions = Marshal.AllocHGlobal(conditionSize * 4);
                allocated.Add(dhcpConditions);
                Marshal.StructureToPtr(Condition(ConditionIpLocalInterface, FwpUint64, luidMemory), dhcpConditions, false);
                Marshal.StructureToPtr(Condition(ConditionIpProtocol, FwpUint8, (IntPtr)17), IntPtr.Add(dhcpConditions, conditionSize), false);
                Marshal.StructureToPtr(Condition(ConditionIpLocalPort, FwpUint16, (IntPtr)68), IntPtr.Add(dhcpConditions, conditionSize * 2), false);
                Marshal.StructureToPtr(Condition(ConditionIpRemotePort, FwpUint16, (IntPtr)67), IntPtr.Add(dhcpConditions, conditionSize * 3), false);

                Check(FwpmTransactionBegin0(_engine!, 0), "FwpmTransactionBegin0(interface)");
                began = true;
                foreach (var layer in IsolationLayers)
                {
                    AddInterfaceFilter(layer, blockCondition, 1, FwpActionBlock, 10, blockName, description, out var id);
                    ids.Add(id);
                }
                foreach (var layer in DhcpLayers)
                {
                    AddInterfaceFilter(layer, dhcpConditions, 4, FwpActionPermit, 15, dhcpName, description, out var id);
                    ids.Add(id);
                }
                Check(FwpmTransactionCommit0(_engine!), "FwpmTransactionCommit0(interface)");
                began = false;
                _isolated[adapterId] = new(adapterId, interfaceLuid, interfaceIndex, adapterName, ids);
                LastError = null;
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                if (began && _engine is { IsInvalid: false })
                    FwpmTransactionAbort0(_engine);
                if (_entries.Count == 0 && _isolated.Count == 0) { _engine?.Dispose(); _engine = null; }
                return false;
            }
            finally { foreach (var ptr in allocated) if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr); }
        }
    }

    public bool RemoveInterfaceIsolation(Guid adapterId)
    {
        lock (_sync)
        {
            if (!_isolated.TryGetValue(adapterId, out var entry)) return true;
            var ok = true;
            if (_engine is { IsInvalid: false })
            {
                var began = false;
                try
                {
                    Check(FwpmTransactionBegin0(_engine, 0), "FwpmTransactionBegin0(remove-interface)");
                    began = true;
                    foreach (var id in entry.FilterIds)
                        ok &= DeleteFilter(id);
                    if (ok)
                    {
                        Check(FwpmTransactionCommit0(_engine), "FwpmTransactionCommit0(remove-interface)");
                        began = false;
                    }
                    else
                    {
                        FwpmTransactionAbort0(_engine);
                        began = false;
                    }
                }
                catch
                {
                    if (began) FwpmTransactionAbort0(_engine);
                    ok = false;
                }
            }
            if (ok) _isolated.Remove(adapterId);
            if (_entries.Count == 0 && _isolated.Count == 0) { _engine?.Dispose(); _engine = null; }
            return ok;
        }
    }

    public void ClearInterfaceIsolations()
    {
        foreach (var id in IsolatedInterfaces.Select(x => x.AdapterId).ToArray()) RemoveInterfaceIsolation(id);
    }

    public void ClearAppBlocks()
    {
        lock (_sync)
        {
            if (_engine is { IsInvalid: false })
                foreach (var entry in _entries.Values.ToArray()) { DeleteFilter(entry.FilterIdV4); DeleteFilter(entry.FilterIdV6); }
            _entries.Clear();
            if (_isolated.Count == 0) { _engine?.Dispose(); _engine = null; }
        }
    }

    public void ClearAllAndClose() => ClearAndClose();

    private static FWPM_FILTER_CONDITION0 Condition(Guid key, uint type, IntPtr value) => new()
    {
        FieldKey = key, MatchType = FwpMatchEqual, ConditionValue = new FWP_CONDITION_VALUE0 { Type = type, Value = value }
    };

    private void AddInterfaceFilter(Guid layer, IntPtr conditions, uint conditionCount, uint action, byte weight,
        IntPtr name, IntPtr description, out ulong id)
    {
        var filter = new FWPM_FILTER0
        {
            FilterKey = Guid.NewGuid(),
            DisplayData = new FWPM_DISPLAY_DATA0 { Name = name, Description = description },
            LayerKey = layer, SubLayerKey = InterfaceSubLayerKey,
            Weight = new FWP_VALUE0 { Type = FwpUint8, Value = weight }, NumFilterConditions = conditionCount,
            FilterCondition = conditions, Action = new FWPM_ACTION0 { Type = action }, Reserved = IntPtr.Zero
        };
        Check(FwpmFilterAdd0(_engine!, ref filter, IntPtr.Zero, out id), $"FwpmFilterAdd0(layer={layer},action=0x{action:X},conds={conditionCount})");
    }

    private static void Check(uint status, string operation)
    {
        if (status != 0)
            throw new Win32Exception(unchecked((int)status), $"{operation} failed: 0x{status:X8}");
    }

    private static bool IsMissingFileStatus(uint status) => status is 2 or 3 or 15 or 21
        or 0x80070002 or 0x80070003 or 0x8007000F or 0x80070015;

    [StructLayout(LayoutKind.Sequential)]
    internal struct FWPM_DISPLAY_DATA0
    {
        public IntPtr Name;
        public IntPtr Description;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FWP_BYTE_BLOB
    {
        public uint Size;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FWPM_SESSION0
    {
        public Guid SessionKey;
        public FWPM_DISPLAY_DATA0 DisplayData;
        public uint Flags;
        public uint TxnWaitTimeoutInMSec;
        public uint ProcessId;
        public IntPtr Sid;
        public IntPtr Username;
        public int KernelMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FWPM_SUBLAYER0
    {
        public Guid SubLayerKey;
        public FWPM_DISPLAY_DATA0 DisplayData;
        public uint Flags;
        public IntPtr ProviderKey;
        public FWP_BYTE_BLOB ProviderData;
        public ushort Weight;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    internal struct FWP_VALUE0
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ulong Value;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    internal struct FWP_CONDITION_VALUE0
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public IntPtr Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FWPM_FILTER_CONDITION0
    {
        public Guid FieldKey;
        public uint MatchType;
        public FWP_CONDITION_VALUE0 ConditionValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FWPM_ACTION0
    {
        public uint Type;
        public Guid FilterType;
    }

    [StructLayout(LayoutKind.Explicit, Size = 200)]
    internal struct FWPM_FILTER0
    {
        [FieldOffset(0)] public Guid FilterKey;
        [FieldOffset(16)] public FWPM_DISPLAY_DATA0 DisplayData;
        [FieldOffset(32)] public uint Flags;
        [FieldOffset(40)] public IntPtr ProviderKey;
        [FieldOffset(48)] public FWP_BYTE_BLOB ProviderData;
        [FieldOffset(64)] public Guid LayerKey;
        [FieldOffset(80)] public Guid SubLayerKey;
        [FieldOffset(96)] public FWP_VALUE0 Weight;
        [FieldOffset(112)] public uint NumFilterConditions;
        [FieldOffset(120)] public IntPtr FilterCondition;
        [FieldOffset(128)] public FWPM_ACTION0 Action;
        [FieldOffset(152)] public ulong RawContext;
        [FieldOffset(152)] public Guid ProviderContextKey;
        [FieldOffset(168)] public IntPtr Reserved;
        [FieldOffset(176)] public ulong FilterId;
        [FieldOffset(184)] public FWP_VALUE0 EffectiveWeight;
    }

    internal sealed class SafeFwpmEngineHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal SafeFwpmEngineHandle() : base(true) { }
        internal SafeFwpmEngineHandle(IntPtr handle) : base(true) => SetHandle(handle);
        protected override bool ReleaseHandle() => FwpmEngineClose0(handle) == 0;
    }

    [DllImport("fwpuclnt.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint FwpmEngineOpen0(string? serverName, uint authnService, IntPtr authIdentity,
        ref FWPM_SESSION0 session, out IntPtr engineHandle);
    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmEngineClose0(IntPtr engineHandle);
    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmSubLayerAdd0(SafeFwpmEngineHandle engineHandle, ref FWPM_SUBLAYER0 subLayer, IntPtr sd);
    [DllImport("fwpuclnt.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint FwpmGetAppIdFromFileName0(string fileName, out IntPtr appId);
    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern void FwpmFreeMemory0(ref IntPtr p);
    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmTransactionBegin0(SafeFwpmEngineHandle engineHandle, uint flags);
    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmTransactionCommit0(SafeFwpmEngineHandle engineHandle);
    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmTransactionAbort0(SafeFwpmEngineHandle engineHandle);
    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmFilterAdd0(SafeFwpmEngineHandle engineHandle, ref FWPM_FILTER0 filter, IntPtr sd,
        out ulong id);
    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmFilterDeleteById0(SafeFwpmEngineHandle engineHandle, ulong id);
}
