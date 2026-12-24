namespace VpnCampusGuard.Contracts;

public enum WiredLockReason
{
    PreemptiveWiredIdle,
    WiredLinkDownDuringVpn
}

public sealed record LockedWiredAdapterInfo(
    string Id, string Name, string Description, WiredLockReason Reason, DateTimeOffset LockedAt);

public sealed record IsolatedWiredAdapterInfo(
    string Id, string Name, string Description, uint InterfaceIndex, bool IsManual, DateTimeOffset LockedAt);

public sealed record WiredAdapterCandidate(
    string Id, string Name, string Description, string OperationalStatus,
    bool IsUp, bool IsLockedByGuard, bool IsManaged);

/// <summary>
/// 供前端“一键提取当前连接的网络信息”功能使用的物理网络实测快照。
/// </summary>
public sealed class CurrentNetworkProfileSnapshot
{
    public DateTimeOffset CapturedAt { get; init; } = DateTimeOffset.Now;

    public bool LocationPermissionRestricted { get; init; }

    public string? LocationPermissionHint { get; init; }

    public IReadOnlyList<PhysicalNetworkAdapterInfo> PhysicalAdapters { get; init; } =
        Array.Empty<PhysicalNetworkAdapterInfo>();
}

/// <summary>
/// 供前端“网卡黑白名单”展示的本机全量网卡清单项。
/// </summary>
public sealed class NetworkAdapterInventoryItem
{
    public string Id { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public string InterfaceType { get; init; } = string.Empty;

    public string OperationalStatus { get; init; } = string.Empty;

    public IReadOnlyList<string> IPv4Addresses { get; init; } = Array.Empty<string>();

    public bool IsPhysical { get; init; }

    public bool IsBuiltInVpnCandidate { get; init; }

    public bool IsBuiltInIgnored { get; init; }

    public AdapterOverrideAction CurrentOverride { get; init; } = AdapterOverrideAction.Auto;

    public string EffectiveClassification { get; init; } = string.Empty;
}

/// <summary>
/// 供前端“从当前运行进程列表勾选添加”使用的去重进程候选项。
/// </summary>
public sealed class RunningProcessCandidate
{
    public string ProcessName { get; init; } = string.Empty;

    public int InstanceCount { get; init; }

    public string? SampleWindowTitle { get; init; }

    public string? ExecutablePath { get; init; }

    public bool AlreadyMonitored { get; init; }
}

/// <summary>
/// 单条处置/状态日志记录。
/// </summary>
public sealed class GuardLogEntry
{
    public long Sequence { get; init; }

    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;

    public LogSeverity Severity { get; init; } = LogSeverity.Info;

    public string Category { get; init; } = string.Empty;

    public string Message { get; init; } = string.Empty;

    public string? Details { get; init; }
}

/// <summary>
/// 通用操作结果。
/// </summary>
public sealed class OperationResult
{
    public bool Success { get; init; }

    public string Message { get; init; } = string.Empty;

    public string? Details { get; init; }

    public static OperationResult Ok(string message, string? details = null) =>
        new() { Success = true, Message = message, Details = details };

    public static OperationResult Fail(string message, string? details = null) =>
        new() { Success = false, Message = message, Details = details };
}
