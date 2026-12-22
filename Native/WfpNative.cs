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

internal interface IWfpOutboundBlocker : IDisposable
{
    WfpBlockResult Add(string executablePath, string ruleName);
    bool Remove(string executablePath);
    void ClearAndClose();
    IReadOnlyList<WfpBlockedEntry> Entries { get; }
}

internal sealed class WfpNative : IWfpOutboundBlocker
{
    internal const uint FwpmSessionFlagDynamic = 0x00000001;
    internal const uint FwpMatchEqual = 0;
    internal const uint FwpByteBlobType = 12;
    internal const uint FwpUint8 = 1;
    internal const uint FwpActionBlock = 0x00001001;
    internal const uint RpcCAuthnWinnt = 10;
    internal const uint FwpEFilterNotFound = 0x80320003;

    internal static readonly Guid AleAuthConnectV4 = new("c38d57d1-05a7-4c33-904f-7fbceee60e82");
    internal static readonly Guid AleAuthConnectV6 = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");
    internal static readonly Guid ConditionAleAppId = new("d78e1e87-8644-4ea5-9437-d809ecefc971");
    // 每个动态会话使用独立子层键，避免多实例并存时 FWP_E_ALREADY_EXISTS。
    private readonly Guid DynamicSubLayerKey = Guid.NewGuid();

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
    private SafeFwpmEngineHandle? _engine;
    private bool _disposed;

    public IReadOnlyList<WfpBlockedEntry> Entries
    {
        get { lock (_sync) return _entries.Values.ToArray(); }
    }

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
                if (_entries.Count == 0)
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
                if (_entries.Count == 0)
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
            {
                foreach (var entry in _entries.Values.ToArray())
                {
                    DeleteFilter(entry.FilterIdV4);
                    DeleteFilter(entry.FilterIdV6);
                }
            }
            _entries.Clear();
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
        var displayName = Marshal.StringToHGlobalUni("VpnCampusGuard WFP dynamic session");
        var displayDescription = Marshal.StringToHGlobalUni("Dynamic outbound VPN block filters");
        try
        {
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
            Marshal.FreeHGlobal(displayDescription);
            Marshal.FreeHGlobal(displayName);
        }
    }

    private (ulong V4, ulong V6) AddFilters(IntPtr appId, string path)
    {
        var conditionMemory = Marshal.AllocHGlobal(Marshal.SizeOf<FWPM_FILTER_CONDITION0>());
        var filterName = Marshal.StringToHGlobalUni("VpnCampusGuard WFP outbound block");
        var filterDescription = Marshal.StringToHGlobalUni(path);
        var began = false;
        try
        {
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
            Marshal.FreeHGlobal(filterDescription);
            Marshal.FreeHGlobal(filterName);
            Marshal.FreeHGlobal(conditionMemory);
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
        [FieldOffset(168)] public ulong Reserved;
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
