namespace VpnCampusGuard.Contracts;

public enum AppDistributionKind
{
    Portable = 0,
    Installed = 1
}

public enum UpdateDownloadRouteMode
{
    AutoMirrorFallback = 0,
    DomesticMirrorFirst = 1,
    OfficialOnly = 2
}

public enum FullscreenHideScope
{
    AnyScreen = 0,
    SameScreenAsFloatingWindow = 1
}

public enum AutoHideAppMatchMode
{
    WhenRunning = 0,
    WhenForeground = 1
}

public enum AppThemeMode
{
    Dark,
    Light
}

/// <summary>
/// 守护卫士的全局综合运行状态（决定悬浮窗与托盘图标的视觉编码）。
/// </summary>
public enum GuardOverallStatus
{
    /// <summary>正常安全（专门网络与激活态 VPN 未同时存在）。</summary>
    Safe = 0,

    /// <summary>临时暂停监控中。</summary>
    Paused = 1,

    /// <summary>检测到冲突且正在自动处置或刚完成自动处置（前端短暂显示处置摘要后自动收起）。</summary>
    ConflictAutoHandling = 2,

    /// <summary>仅强提醒模式下检测到冲突（持续置顶红框告警）。</summary>
    ConflictAlert = 3,

    /// <summary>自动关闭模式触发防死循环熔断或存在无法通过杀进程消除的虚拟网卡，升级为持续置顶强告警。</summary>
    EscalatedAlert = 4
}

/// <summary>
/// VPN / 代理软件的三态判定结果。
/// </summary>
public enum VpnDetectionState
{
    /// <summary>未检测到代理、VPN 虚拟网卡或监控进程。</summary>
    Off = 0,

    /// <summary>待机态：仅检测到普通代理客户端进程在后台运行，但未启用系统代理且未激活 VPN 虚拟网卡。</summary>
    Standby = 1,

    /// <summary>已开启：确认处于激活态，将与专门网络形成互斥冲突。</summary>
    Active = 2
}

/// <summary>
/// VPN 判定口径模式。
/// </summary>
public enum VpnDetectionMode
{
    /// <summary>实际接管流量才算开启（系统代理激活、VPN 虚拟网卡激活或命中强制按进程判定的专有进程）。</summary>
    TrafficTakeoverOnly = 0,

    /// <summary>进程启动即算开启（系统代理、VPN 虚拟网卡或监控进程任一命中即判为 Active）。</summary>
    ProcessPresenceTriggers = 1
}

/// <summary>
/// 互斥冲突处置策略。
/// </summary>
public enum ConflictActionMode
{
    /// <summary>自动关闭 VPN 并安全清理系统代理（默认）。</summary>
    AutoCloseVpnAndClearProxy = 0,

    /// <summary>仅置顶强提醒，不修改系统代理也不结束进程。</summary>
    AlertOnly = 1
}

/// <summary>
/// 用户对单个网络适配器的自定义覆写策略。
/// </summary>
public enum AdapterOverrideAction
{
    /// <summary>按内置识别与排除白名单规则自动判定。</summary>
    Auto = 0,

    /// <summary>强制视为 VPN 虚拟网卡。</summary>
    TreatAsVpn = 1,

    /// <summary>强制忽略此网卡（不视为 VPN，也不参与专门网络匹配）。</summary>
    Ignore = 2
}

/// <summary>
/// 处置与运行日志级别。
/// </summary>
public enum LogSeverity
{
    Info = 0,
    Warning = 1,
    Action = 2,
    Error = 3
}

/// <summary>
/// 单次冲突处置的结果分类。
/// </summary>
public enum ConflictResolutionOutcome
{
    None = 0,
    AlertOnlyTriggered = 1,
    AutoClosedSuccess = 2,
    AutoClosedPartial = 3,
    EscalatedAfterRetries = 4,
    EscalatedUnkillableAdapter = 5
}
