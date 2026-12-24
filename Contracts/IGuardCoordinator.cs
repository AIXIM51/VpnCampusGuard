namespace VpnCampusGuard.Contracts;

/// <summary>
/// 后端核心守护协调器契约。
/// 约定：后端在 VpnCampusGuard.Core 命名空间中提供公开的无参可实例化类
/// <c>public sealed class GuardCoordinator : IGuardCoordinator</c>。
/// </summary>
public interface IGuardCoordinator : IDisposable
{
    void SetFloatingWindowHandle(IntPtr hwnd);

    void RefreshAutoHideState();

    GuardStateSnapshot CurrentSnapshot { get; }

    AppConfig CurrentConfig { get; }

    string DataDirectory { get; }

    string LogsDirectory { get; }

    /// <summary>
    /// 状态变化时广播最新快照。注意：事件可能在后台线程触发，UI 层须切回 Dispatcher 线程更新界面。
    /// </summary>
    event EventHandler<GuardStateSnapshot>? StateChanged;

    /// <summary>
    /// 新增一条运行/处置日志时触发。注意：事件可能在后台线程触发。
    /// </summary>
    event EventHandler<GuardLogEntry>? LogAdded;

    /// <summary>启动配置加载、系统事件监听（网络/注册表/定时巡检）并完成首次扫描。</summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>停止全部后台监听与定时任务，释放非托管句柄，确保进程可干净退出。</summary>
    Task StopAsync();

    /// <summary>立即执行一次串行防抖全量扫描并返回最新状态快照。</summary>
    Task<GuardStateSnapshot> ForceScanNowAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 手动触发一次 VPN 关闭处置（安全清理系统代理并刷新 WinINet + 结束命中监控名单的 VPN 进程 + 重置熔断状态 + 立即重扫）。
    /// 供悬浮窗 [立即关闭 VPN] 按钮调用。
    /// </summary>
    Task<OperationResult> ExecuteManualCloseVpnAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 急救：一键清理系统代理（ProxyEnable=0，可选清理异常代理残留）并通过 WinINet 立即广播刷新。
    /// </summary>
    Task<OperationResult> EmergencyClearSystemProxyAsync(CancellationToken cancellationToken = default);

    /// <summary>临时暂停互斥监控指定时长（如 10 分钟 / 30 分钟 / 1 小时）。</summary>
    void PauseMonitoring(TimeSpan duration);

    /// <summary>立即恢复监控并触发重新扫描。</summary>
    void ResumeMonitoring();

    /// <summary>
    /// 持久化保存新配置并立即热生效（包含巡检间隔调整、计划任务状态同步及重扫）。
    /// </summary>
    Task<OperationResult> UpdateConfigAsync(AppConfig newConfig, CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? removedVpnPaths = null);

    /// <summary>独立切换 Windows 计划任务免 UAC 自启状态，并同步持久化到当前配置。</summary>
    Task<OperationResult> SetAutoStartAsync(bool enabled, CancellationToken cancellationToken = default);

    /// <summary>查询计划任务 VpnCampusGuard_AutoStart 当前是否存在。</summary>
    bool QueryAutoStartTaskExists();

    /// <summary>实时采集当前活动的真实物理网卡信息，供前端“一键提取当前连接的网络信息”使用。</summary>
    CurrentNetworkProfileSnapshot CaptureCurrentPhysicalNetworks();

    /// <summary>枚举本机全部网络适配器及其当前分类/覆写状态，供前端网卡黑白名单管理使用。</summary>
    IReadOnlyList<NetworkAdapterInventoryItem> GetAllNetworkAdapters();

    IReadOnlyList<WiredAdapterCandidate> GetPhysicalWiredAdapters();

    Task<OperationResult> UnlockAllNetworkLocksAsync(CancellationToken cancellationToken = default);

    Task<OperationResult> SetManualWiredIsolationAsync(bool isolated, CancellationToken cancellationToken = default);

    /// <summary>枚举当前运行中的去重进程列表，供前端“从当前运行进程列表勾选添加”使用。</summary>
    IReadOnlyList<RunningProcessCandidate> GetRunningProcessCandidates(bool distinguishExecutablePaths = false);

    /// <summary>获取最近 N 条日志（默认最多 200 条，按时间升序或最新在后由调用方/前端控制，约定返回按 Sequence 升序的最近 maxCount 条）。</summary>
    IReadOnlyList<GuardLogEntry> GetRecentLogs(int maxCount = 200);

    /// <summary>清空内存中的最近日志列表并记录一条“日志已清空”审计记录。</summary>
    void ClearLogs();
}
