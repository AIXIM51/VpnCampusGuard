namespace VpnCampusGuard.Contracts;

/// <summary>
/// 后端向前端广播的线程安全状态快照。
/// </summary>
public sealed record GuardStateSnapshot
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;

    public GuardOverallStatus OverallStatus { get; init; } = GuardOverallStatus.Safe;

    public bool IsPaused { get; init; }

    public DateTimeOffset? PauseUntil { get; init; }

    public TimeSpan? PauseRemaining =>
        IsPaused && PauseUntil.HasValue && PauseUntil.Value > DateTimeOffset.Now
            ? PauseUntil.Value - DateTimeOffset.Now
            : null;

    public bool IsFullscreenAppActive { get; init; }

    public string? FullscreenAppTitle { get; init; }

    public bool IsAutoHiddenByApp { get; init; }

    public string? AutoHideReasonText { get; init; }

    public string? AutoHideMatchedApp { get; init; }

    public SpecialNetworkStatus SpecialNetwork { get; init; } = new();

    public VpnStatus Vpn { get; init; } = new();

    public PreemptiveLockStatus PreemptiveLock { get; init; } = new();

    public ConflictIncidentSummary? ActiveOrRecentConflict { get; init; }

    public bool AutoStartScheduledTaskEnabled { get; init; }

    public string AutoStartStatusText { get; init; } = "正在查询计划任务…";

    public string DataDirectory { get; init; } = string.Empty;

    public string LogsDirectory { get; init; } = string.Empty;

    public static GuardStateSnapshot CreateInitial(string dataDirectory, string logsDirectory, string emergencyScriptPath = "")
    {
        return new GuardStateSnapshot
        {
            Timestamp = DateTimeOffset.Now,
            OverallStatus = GuardOverallStatus.Safe,
            DataDirectory = dataDirectory,
            LogsDirectory = logsDirectory,
            PreemptiveLock = new PreemptiveLockStatus { EmergencyScriptPath = emergencyScriptPath },
            SpecialNetwork = new SpecialNetworkStatus { IsConnected = false, SummaryText = "正在检测..." },
            Vpn = new VpnStatus { State = VpnDetectionState.Off, SummaryText = "正在检测..." }
        };
    }
}

public sealed record LockedFirewallRuleInfo(string RuleName, string ExecutablePath, string DisplayName, DateTimeOffset LockedAt)
{
    public bool Applied { get; init; } = true;
}

public sealed class PreemptiveLockStatus
{
    public bool IsEnabled { get; init; } = true;
    public IReadOnlyList<LockedFirewallRuleInfo> LockedFirewallRules { get; init; } = Array.Empty<LockedFirewallRuleInfo>();
    public bool HasActiveLocks => LockedSsids.Count > 0 || LockedWiredAdapters.Count > 0 || LockedFirewallRules.Count > 0 || IsolatedWiredAdapters.Count > 0;
    public IReadOnlyList<string> LockedSsids { get; init; } = Array.Empty<string>();
    public IReadOnlyList<LockedWiredAdapterInfo> LockedWiredAdapters { get; init; } = Array.Empty<LockedWiredAdapterInfo>();
    public IReadOnlyList<string> SkippedWildcardSsids { get; init; } = Array.Empty<string>();
    public IReadOnlyList<IsolatedWiredAdapterInfo> IsolatedWiredAdapters { get; init; } = Array.Empty<IsolatedWiredAdapterInfo>();
    public bool IsWiredIsolated => IsolatedWiredAdapters.Count > 0;
    public bool IsManualWiredIsolationActive { get; init; }
    public string? WiredIsolationBannerText { get; init; }
    public string? DisabledWiredAdapterNotice { get; init; }
    public bool HasDisabledWiredAdapterNotice => !string.IsNullOrWhiteSpace(DisabledWiredAdapterNotice);
    public bool ManualUnlockSuppressed { get; init; }
    public string EmergencyScriptPath { get; init; } = string.Empty;
    public string SummaryText { get; init; } = "待命中（VPN 开启后自动锁定）";
}

public sealed class SpecialNetworkStatus
{
    public bool IsConnected { get; init; }

    /// <summary>面向悬浮窗与托盘的简洁摘要，如“已连接（校园网 · SSID: Campus-WiFi）”或“未连接”。</summary>
    public string SummaryText { get; init; } = "未连接";

    public IReadOnlyList<string> MatchedRuleNames { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> MatchedReasons { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> MatchedAdapterIds { get; init; } = Array.Empty<string>();

    /// <summary>Windows 11 定位权限关闭导致无法通过 WLAN API 读取 SSID 时为 true。</summary>
    public bool LocationPermissionRestricted { get; init; }

    public string? LocationPermissionHint { get; init; }

    public IReadOnlyList<PhysicalNetworkAdapterInfo> ActivePhysicalAdapters { get; init; } =
        Array.Empty<PhysicalNetworkAdapterInfo>();
}

public sealed class PhysicalNetworkAdapterInfo
{
    public string Id { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public string InterfaceType { get; init; } = string.Empty;

    public string? SsidOrProfileName { get; init; }

    public IReadOnlyList<string> IPv4Addresses { get; init; } = Array.Empty<string>();

    /// <summary>推算出的 CIDR 网段列表（如 10.10.0.0/16），便于一键填入规则。</summary>
    public IReadOnlyList<string> IPv4Cidrs { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> DefaultGateways { get; init; } = Array.Empty<string>();

    public string? DnsSuffix { get; init; }
}

public sealed class VpnStatus
{
    public VpnDetectionState State { get; init; } = VpnDetectionState.Off;

    /// <summary>面向悬浮窗与托盘的简洁摘要。</summary>
    public string SummaryText { get; init; } = "未开启";

    public IReadOnlyList<string> ActiveTriggers { get; init; } = Array.Empty<string>();

    public SystemProxyStatus SystemProxy { get; init; } = new();

    public IReadOnlyList<VirtualAdapterStatus> ActiveVpnAdapters { get; init; } =
        Array.Empty<VirtualAdapterStatus>();

    public IReadOnlyList<DetectedProcessInfo> MatchedProcesses { get; init; } =
        Array.Empty<DetectedProcessInfo>();
}

public sealed class SystemProxyStatus
{
    public bool IsEnabled { get; init; }

    public bool ProxyEnableFlag { get; init; }

    public string? ProxyServer { get; init; }

    public string? AutoConfigUrl { get; init; }

    public string? ProxyOverride { get; init; }
}

public sealed class VirtualAdapterStatus
{
    public string Id { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public string InterfaceType { get; init; } = string.Empty;

    public IReadOnlyList<string> IPv4Addresses { get; init; } = Array.Empty<string>();

    public string MatchReason { get; init; } = string.Empty;
}

public sealed class DetectedProcessInfo
{
    public int Pid { get; init; }

    public string ProcessName { get; init; } = string.Empty;

    public string? ExecutablePath { get; init; }

    public string MatchedPattern { get; init; } = string.Empty;

    public bool ForceTriggerByProcess { get; init; }
}

public sealed class ConflictIncidentSummary
{
    /// <summary>单调递增事件序号；前端用于识别新冲突事件并触发提示音或倒计时收起。</summary>
    public long EventSequence { get; init; }

    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.Now;

    public ConflictResolutionOutcome Outcome { get; init; } = ConflictResolutionOutcome.None;

    public string Title { get; init; } = string.Empty;

    public string Detail { get; init; } = string.Empty;

    /// <summary>
    /// true 表示需要用户持续关注并保持红框置顶告警（仅强提醒模式或 EscalatedAlert 熔断告警）；
    /// false 表示自动关闭已处置完成，前端展示 5~8 秒后可自动收起告警栏。
    /// </summary>
    public bool RequiresUserAttention { get; init; }

    public int ConsecutiveAutoKillCount { get; init; }

    public bool ProxyCleared { get; init; }

    public IReadOnlyList<string> TerminatedProcesses { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> RemainingVpnAdapters { get; init; } = Array.Empty<string>();
}
