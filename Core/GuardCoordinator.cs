using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Text.Json;
using Microsoft.Win32;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Native;
using VpnCampusGuard.Services;

namespace VpnCampusGuard.Core;

public sealed class GuardCoordinator : IGuardCoordinator
{
    private static readonly TimeSpan RetryWindow = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SuccessDisplay = TimeSpan.FromSeconds(7);
    private readonly object _lifetime = new();
    private readonly ConfigStore _store;
    private readonly GuardLogger _logger;
    private readonly ProcessWatchdogService? _watchdog;
    private readonly AdapterClassifier _adapters = new();
    private readonly SystemProxyService _proxy;
    private readonly VpnDetector _vpn;
    private readonly ProcessTerminator _terminator;
    private readonly NetworkLockLedgerStore _lockStore;
    private readonly INetworkLockExecutor _lockExecutor;
    private readonly Func<AppConfig, IReadOnlyList<AdapterClassifier.Adapter>, CancellationToken, VpnDetector.Detection> _detectVpn;
    private readonly AutoStartTaskService _autoStart = new();
    private readonly ConcurrentQueue<Action> _notifications = new();
    private AppConfig _config = AppConfig.CreateDefault();
    private GuardStateSnapshot _snapshot;
    private IntPtr _floatingWindowHandle;
    private long _autoHideSampleSequence, _appliedAutoHideSample;
    private Session? _session;
    private Task _stopping = Task.CompletedTask;
    private DateTimeOffset? _pauseUntil;
    private long _pauseRevision, _eventSequence;
    private int _notificationScheduled;
    private volatile TaskState _task = new(false, "正在查询计划任务…");
    private volatile bool _disposed;

    public GuardCoordinator() : this(new ConfigStore(), null, null) { }

    internal GuardCoordinator(ConfigStore store, GuardLogger? logger, ProcessWatchdogService? watchdog,
        INetworkLockExecutor? lockExecutor = null,
        Func<AppConfig, IReadOnlyList<AdapterClassifier.Adapter>, CancellationToken, VpnDetector.Detection>? detectVpn = null)
    {
        _store = store;
        _logger = logger ?? new GuardLogger(_store.Paths);
        _watchdog = watchdog;
        _logger.LogAdded += RelayLog;
        _proxy = new SystemProxyService(_logger);
        _vpn = new VpnDetector(_proxy, _adapters);
        _detectVpn = detectVpn ?? _vpn.Detect;
        _terminator = new ProcessTerminator(_logger);
        _lockStore = new NetworkLockLedgerStore(_store.Paths);
        _lockExecutor = lockExecutor ?? new NetshNetworkLockExecutor();
        _snapshot = GuardStateSnapshot.CreateInitial(DataDirectory, LogsDirectory, _lockStore.EmergencyScriptPath);
    }

    public GuardStateSnapshot CurrentSnapshot => Volatile.Read(ref _snapshot);
    public AppConfig CurrentConfig => ConfigStore.Copy(Volatile.Read(ref _config));
    public string DataDirectory => _store.DataDirectory;
    public string LogsDirectory => _store.LogsDirectory;
    public event EventHandler<GuardStateSnapshot>? StateChanged;
    public event EventHandler<GuardLogEntry>? LogAdded;

    public void SetFloatingWindowHandle(IntPtr hwnd)
    {
        Interlocked.Exchange(ref _floatingWindowHandle, hwnd);
        RefreshAutoHideState();
    }

    public void RefreshAutoHideState()
    {
        if (_disposed)
            return;

        var sample = CaptureAutoHide();
        lock (_lifetime)
        {
            if (_disposed)
                return;
            var current = CurrentSnapshot;
            var updated = ApplyAutoHideSample(current, sample);
            if (updated.IsAutoHiddenByApp != current.IsAutoHiddenByApp
                || updated.AutoHideReasonText != current.AutoHideReasonText
                || updated.IsFullscreenAppActive != current.IsFullscreenAppActive)
                PublishSnapshot(updated with { Timestamp = DateTimeOffset.Now });
        }
    }

    public Task StartAsync(CancellationToken cancellationToken = default) => InSessionAsync(async (session, token) =>
    {
        if (session.Polling is not null)
            return true;

        await ScanAsync(session, forceProbe: false, allowAutomatic: true, token).ConfigureAwait(false);
        ProcessPowerNative.DisableExecutionSpeedThrottling(_logger);
        if (_watchdog is not null)
            await _watchdog.SetEnabledAsync(Volatile.Read(ref _config).KeepAliveWatchdogEnabled, token).ConfigureAwait(false);
        await SyncAutoStartAsync(token).ConfigureAwait(false);
        RefreshTaskSnapshot();

        lock (_lifetime)
        {
            token.ThrowIfCancellationRequested();
            if (session.Closing)
                throw new OperationCanceledException(session.Stop.Token);
            StartListeners(session);
            session.Polling = Task.Run(() => PollAsync(session));
        }
        _logger.Write(LogSeverity.Info, "守护", "监控已启动。");
        return true;
    }, cancellationToken);

    private async Task SyncAutoStartAsync(CancellationToken token)
    {
        var scheduled = await _autoStart.QueryAsync(token).ConfigureAwait(false);
        var status = scheduled.StatusText;
        if (scheduled.NeedsRepair)
        {
            var repaired = await _autoStart.RegisterAsync(scheduled.Enabled, token).ConfigureAwait(false);
            if (repaired.Success)
            {
                var before = scheduled;
                scheduled = await _autoStart.QueryAsync(token).ConfigureAwait(false);
                if (scheduled.Exists == true && !scheduled.NeedsRepair)
                {
                    status = scheduled.StatusText + " · 本次启动已自动修复";
                    _logger.Write(LogSeverity.Action, "自启", "已自动修复计划任务路径、启动参数及故障恢复设置。", Environment.ProcessPath);
                }
                else
                {
                    if (scheduled.Exists is null)
                    {
                        _logger.Write(LogSeverity.Warning, "自启", "无法复查已重新注册的计划任务。", scheduled.Details);
                        scheduled = before;
                    }
                    status = scheduled.StatusText + " · 自动修复后无法确认，请查看日志";
                    _logger.Write(LogSeverity.Warning, "自启", "自动修复后未能确认计划任务已同步。");
                }
            }
            else
            {
                status += " · 自动修复失败，请查看日志";
                _logger.Write(LogSeverity.Warning, "自启", $"自动修复失败：{repaired.Message}", repaired.Details);
            }
        }
        else if (scheduled.Exists is null)
            _logger.Write(LogSeverity.Warning, "自启", "无法查询计划任务。", scheduled.Details);

        var config = CurrentConfig;
        if (scheduled.Exists.HasValue && config.AutoStartEnabled != scheduled.Enabled)
        {
            config.AutoStartEnabled = scheduled.Enabled;
            Volatile.Write(ref _config, config);
            try { _store.Save(ConfigStore.Copy(config)); }
            catch (Exception ex) when (IsConfigWriteError(ex))
            {
                status += " · 配置文件同步失败，请查看日志";
                _logger.Write(LogSeverity.Warning, "自启", "已读取任务真实状态，但无法同步到配置文件。", ex.Message);
            }
        }
        _task = new(scheduled.Enabled, status);
    }

    public Task StopAsync()
    {
        lock (_lifetime)
            return BeginStop();
    }

    public Task<GuardStateSnapshot> ForceScanNowAsync(CancellationToken cancellationToken = default) => InSessionAsync(
        (session, token) => ScanAsync(session, forceProbe: true, allowAutomatic: true, token), cancellationToken);

    public Task<OperationResult> ExecuteManualCloseVpnAsync(CancellationToken cancellationToken = default) =>
        InSessionAsync(async (session, token) =>
        {
            ResetIncident(session, clearAttempts: true);
            var before = await MeasureAsync(session, forceProbe: false, token, reconcile: false).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var proxy = _proxy.ClearSystemProxy();
            var processes = _terminator.Terminate(before.Vpn.Processes, token);
            await Task.Delay(500, token).ConfigureAwait(false);
            var after = await MeasureAsync(session, forceProbe: false, token).ConfigureAwait(false);

            if (IsPaused(session))
                Publish(session, after, GuardOverallStatus.Paused);
            else if (IsConflict(before) || IsConflict(after))
                CompleteAction(session, after, proxy, processes);
            else
                PublishSafe(session, after);

            var remaining = after.Vpn.Status.State == VpnDetectionState.Active;
            var detail = ActionDetails(proxy, processes, after.Vpn.Status);
            return proxy.Success && processes.Failed.Count == 0 && !remaining
                ? OperationResult.Ok("已关闭检测到的 VPN 并清理系统代理。", detail)
                : OperationResult.Fail("VPN 关闭或代理清理未完全完成。", detail);
        }, cancellationToken);

    public Task<OperationResult> EmergencyClearSystemProxyAsync(CancellationToken cancellationToken = default) =>
        InSessionAsync(async (session, token) =>
        {
            token.ThrowIfCancellationRequested();
            var result = _proxy.ClearSystemProxy();
            await ScanAsync(session, forceProbe: false, allowAutomatic: false, token).ConfigureAwait(false);
            return result;
        }, cancellationToken);

    public void PauseMonitoring(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            ResumeMonitoring();
            return;
        }
        var now = DateTimeOffset.Now;
        SetPause(duration >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now.Add(duration));
    }

    public void ResumeMonitoring() => SetPause(null);

    public Task<OperationResult> UpdateConfigAsync(AppConfig newConfig, CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? removedVpnPaths = null)
    {
        ArgumentNullException.ThrowIfNull(newConfig);
        AppConfig copy;
        try { copy = ConfigStore.Copy(newConfig); }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException)
        {
            return Task.FromResult(OperationResult.Fail("配置无效。", ex.Message));
        }
        var removed = VpnExecutablePathPolicy.Normalize(removedVpnPaths);
        return InSessionAsync((session, token) =>
        {
            // 在巡检使用的同一串行区内合并，保留用户点保存后才发现的程序。
            var current = Volatile.Read(ref _config).PreemptiveLock;
            var draft = copy.PreemptiveLock;
            var comparer = StringComparer.OrdinalIgnoreCase;
            draft.ExcludedVpnExecutablePaths = current.ExcludedVpnExecutablePaths.Union(removed, comparer)
                .Except(draft.KnownVpnExecutablePaths.Except(removed, comparer), comparer).ToList();
            draft.KnownVpnExecutablePaths = draft.KnownVpnExecutablePaths.Union(current.KnownVpnExecutablePaths, comparer)
                .Except(draft.ExcludedVpnExecutablePaths, comparer).ToList();
            return ApplyConfigAsync(session, copy, explicitAutoStart: false, token);
        }, cancellationToken);
    }

    public Task<OperationResult> SetAutoStartAsync(bool enabled, CancellationToken cancellationToken = default) =>
        InSessionAsync((session, token) =>
        {
            var config = CurrentConfig;
            config.AutoStartEnabled = enabled;
            return ApplyConfigAsync(session, config, explicitAutoStart: true, token);
        }, cancellationToken);

    public bool QueryAutoStartTaskExists()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var queried = _autoStart.QueryAsync(CancellationToken.None).GetAwaiter().GetResult();
        if (queried.Exists is { } exists)
            return exists;
        _logger.Write(LogSeverity.Warning, "自启", "无法查询计划任务。", queried.Details);
        return false;
    }

    public CurrentNetworkProfileSnapshot CaptureCurrentPhysicalNetworks()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return SpecialNetworkDetector.CaptureCurrentPhysicalNetworks(_adapters, Volatile.Read(ref _config).VpnDetection);
    }

    public IReadOnlyList<NetworkAdapterInventoryItem> GetAllNetworkAdapters()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _adapters.GetAllNetworkAdapters(Volatile.Read(ref _config).VpnDetection);
    }

    public IReadOnlyList<WiredAdapterCandidate> GetPhysicalWiredAdapters()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var config = Volatile.Read(ref _config);
        var locked = CurrentSnapshot.PreemptiveLock.LockedWiredAdapters.ToDictionary(a => Guid.Parse(a.Id));
        var managed = config.PreemptiveLock.ManagedWiredAdapters.ToDictionary(a => Guid.Parse(a.Id));
        var wired = _adapters.CaptureWired(config.VpnDetection, _adapters.Capture(config.VpnDetection));
        var items = wired.ToDictionary(a => a.Id, a => new WiredAdapterCandidate(a.Id.ToString("D"), a.Name, a.Description,
            !a.AdminEnabled ? "已禁用" : a.IsUp ? "已连接" : a.MediaDisconnected || a.Status == OperationalStatus.Down
                ? "未插线" : "链路不可用", a.IsUp, locked.ContainsKey(a.Id), managed.ContainsKey(a.Id)));
        foreach (var (id, item) in managed)
            items.TryAdd(id, new(item.Id, item.Name, item.Description, "已禁用或不可用", false, locked.ContainsKey(id), true));
        foreach (var (id, item) in locked)
            items.TryAdd(id, new(item.Id, item.Name, item.Description, "已锁定或待恢复", false, true, managed.ContainsKey(id)));
        return items.Values.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public Task<OperationResult> UnlockAllNetworkLocksAsync(CancellationToken cancellationToken = default) =>
        InSessionAsync(async (session, token) =>
        {
            var config = Volatile.Read(ref _config);
            var vpn = _detectVpn(config, _adapters.Capture(config.VpnDetection), token);
            var result = await session.NetworkLock.UnlockAllAsync(config.PreemptiveLock, vpn.Status.State, token,
                CurrentSnapshot.SpecialNetwork.IsConnected).ConfigureAwait(false);
            PublishLockChanges(session, config, vpn.Status);
            session.Signal();
            return result;
        }, cancellationToken);

    public Task<OperationResult> ResolveWiredLinkDownAsync(bool closeVpn, CancellationToken cancellationToken = default)
    {
        // 两个界面若同时点击，过期的请求不能误处置排队的另一个网口。
        var adapterId = CurrentSnapshot.PreemptiveLock.WiredLinkDownAdapterId;
        if (adapterId is null)
            return Task.FromResult(OperationResult.Fail("当前没有待确认的有线网口。"));
        return InSessionAsync(async (session, token) =>
        {
            var config = Volatile.Read(ref _config);
            var vpn = _detectVpn(config, _adapters.Capture(config.VpnDetection), token);
            var result = await session.NetworkLock.ResolveWiredLinkDownAsync(adapterId, closeVpn ? CloseVpn : null, token)
                .ConfigureAwait(false);
            PublishLockChanges(session, config, vpn.Status);
            await ScanAsync(session, forceProbe: false, allowAutomatic: true, token).ConfigureAwait(false);
            if (closeVpn && PreemptiveNetworkLockService.IsVpnTrigger(config.PreemptiveLock, CurrentSnapshot.Vpn.State))
                return OperationResult.Fail("VPN 仍处于触发状态，请检查 VPN 客户端和网口状态。", result.Details ?? result.Message);
            return result;

            Task<OperationResult> CloseVpn(CancellationToken ct)
            {
                ResetIncident(session, clearAttempts: true);
                var proxy = _proxy.ClearSystemProxy();
                var stopped = _terminator.Terminate(vpn.Processes, ct);
                var detail = ActionDetails(proxy, stopped, new VpnStatus());
                return Task.FromResult(proxy.Success && stopped.Failed.Count == 0
                    ? OperationResult.Ok("已清理代理并结束命中的 VPN 进程。", detail)
                    : OperationResult.Fail("VPN 关闭或代理清理未完全完成。", detail));
            }
        }, cancellationToken);
    }

    public IReadOnlyList<RunningProcessCandidate> GetRunningProcessCandidates(bool distinguishExecutablePaths = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _vpn.GetRunningProcessCandidates(Volatile.Read(ref _config).VpnDetection, distinguishExecutablePaths);
    }

    public IReadOnlyList<GuardLogEntry> GetRecentLogs(int maxCount = 200) => _logger.GetRecentLogs(maxCount);
    public void ClearLogs() => _logger.ClearLogs();

    private async Task<OperationResult> ApplyConfigAsync(Session session, AppConfig config, bool explicitAutoStart, CancellationToken token)
    {
        var previous = Volatile.Read(ref _config);
        AutoStartTaskService.QueryResult? previousTask = null;
        OperationResult? taskResult = null;
        if (explicitAutoStart || previous.AutoStartEnabled != config.AutoStartEnabled)
        {
            var queried = await _autoStart.QueryAsync(token).ConfigureAwait(false);
            if (config.AutoStartEnabled
                ? !queried.Enabled || queried.NeedsRepair
                : queried.Exists != false)
            {
                token.ThrowIfCancellationRequested();
                // 修改计划任务和持久化配置是一组操作；开始后完成写入或执行回滚。
                taskResult = await _autoStart.SetEnabledAsync(config.AutoStartEnabled, CancellationToken.None).ConfigureAwait(false);
                if (!taskResult.Success)
                {
                    _logger.Write(LogSeverity.Warning, "自启", taskResult.Message, taskResult.Details);
                    var actual = await _autoStart.QueryAsync(CancellationToken.None).ConfigureAwait(false);
                    _task = new(actual.Exists.HasValue ? actual.Enabled : _task.Enabled, $"{actual.StatusText} · {taskResult.Message}");
                    RefreshTaskSnapshot();
                    return taskResult;
                }
                previousTask = queried;
                _task = new(config.AutoStartEnabled, config.AutoStartEnabled
                    ? "已开启 · 路径已同步" : "未开启 · 计划任务不存在");
            }
            else
                _task = new(queried.Enabled, queried.StatusText);
        }

        try { _store.Save(config); }
        catch (Exception ex) when (IsConfigWriteError(ex))
        {
            var error = ex.Message;
            if (previousTask is { } before)
            {
                var rollback = before switch
                {
                    { Definition: { } definition } => await _autoStart.RegisterDefinitionAsync(definition, CancellationToken.None).ConfigureAwait(false),
                    { Exists: false } => await _autoStart.SetEnabledAsync(false, CancellationToken.None).ConfigureAwait(false),
                    _ => OperationResult.Fail("修改前的计划任务状态未知，无法安全回滚。")
                };
                var actual = await _autoStart.QueryAsync(CancellationToken.None).ConfigureAwait(false);
                if (!rollback.Success)
                    error += $" | 计划任务回滚失败：{rollback.Details ?? rollback.Message}";
                _task = new(actual.Exists.HasValue ? actual.Enabled : _task.Enabled,
                    actual.StatusText + (rollback.Success ? "" : " · 回滚失败，请查看日志"));
            }
            _logger.Write(LogSeverity.Error, "配置", "无法保存配置。", error);
            RefreshTaskSnapshot();
            return OperationResult.Fail("无法保存配置。", error);
        }

        Volatile.Write(ref _config, config);
        if (!EquivalentLockConfiguration(previous, config))
            session.NetworkLock.ConfigurationChanged();
        var watchdogResult = _watchdog is not null && previous.KeepAliveWatchdogEnabled != config.KeepAliveWatchdogEnabled
            ? await _watchdog.SetEnabledAsync(config.KeepAliveWatchdogEnabled, CancellationToken.None).ConfigureAwait(false)
            : null;
        if (previous.ConflictMode != config.ConflictMode)
            ResetIncident(session, clearAttempts: true);
        _logger.Write(LogSeverity.Info, "配置", "配置已保存并生效。");
        if (taskResult is { } applied)
            _logger.Write(LogSeverity.Action, "自启", applied.Message, applied.Details);

        session.Signal(); // 唤醒使用旧巡检间隔的等待。
        try
        {
            await ScanAsync(session, forceProbe: false, allowAutomatic: true, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { RefreshTaskSnapshot(); }
        catch (Exception ex)
        {
            RefreshTaskSnapshot();
            _logger.Write(LogSeverity.Warning, "守护", "配置已保存，重新扫描失败。", ex.Message);
        }
        return OperationResult.Ok(explicitAutoStart ? config.AutoStartEnabled ? "已开启计划任务自启。" : "已关闭计划任务自启。"
            : watchdogResult is { Success: false } ? $"配置已保存。{watchdogResult.Message}" : "配置已保存。",
            taskResult?.Details);
    }

    private static bool IsConfigWriteError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or JsonException;

    private static bool EquivalentLockConfiguration(AppConfig a, AppConfig b) =>
        a.VpnDetectionMode == b.VpnDetectionMode
        && JsonSerializer.Serialize(a.PreemptiveLock) == JsonSerializer.Serialize(b.PreemptiveLock)
        && a.SpecialNetwork.Enabled == b.SpecialNetwork.Enabled
        && a.SpecialNetwork.Rules.Where(r => r.Enabled).SelectMany(r => r.Ssids)
            .SequenceEqual(b.SpecialNetwork.Rules.Where(r => r.Enabled).SelectMany(r => r.Ssids), StringComparer.Ordinal)
        && JsonSerializer.Serialize(a.VpnDetection) == JsonSerializer.Serialize(b.VpnDetection);

    private async Task<GuardStateSnapshot> ScanAsync(Session session, bool forceProbe, bool allowAutomatic, CancellationToken token)
    {
        var state = await MeasureAsync(session, forceProbe, token).ConfigureAwait(false);
        if (IsPaused(session))
            return Publish(session, state, GuardOverallStatus.Paused);
        if (!IsConflict(state))
            return PublishSafe(session, state);

        var config = Volatile.Read(ref _config);
        // 稳定的告警无需重新防抖，也不会产生新的事件序号。
        if (session.Incident is { Outcome: ConflictResolutionOutcome.AlertOnlyTriggered } && config.ConflictMode == ConflictActionMode.AlertOnly)
            return Publish(session, state, GuardOverallStatus.ConflictAlert);
        if (session.Incident is { Outcome: ConflictResolutionOutcome.EscalatedAfterRetries or ConflictResolutionOutcome.EscalatedUnkillableAdapter })
            return Publish(session, state, GuardOverallStatus.EscalatedAlert);

        var pauseRevision = session.ObservedPauseRevision;
        var debounceStarted = Stopwatch.GetTimestamp();
        while (true)
        {
            var remaining = TimeSpan.FromMilliseconds(config.DebounceConfirmMs) - Stopwatch.GetElapsedTime(debounceStarted);
            if (remaining <= TimeSpan.Zero || !await session.LinkWake.WaitAsync(remaining, token).ConfigureAwait(false))
                break;
            await MeasureLockStateAsync(session, token).ConfigureAwait(false);
        }
        state = await MeasureAsync(session, forceProbe: false, token).ConfigureAwait(false);
        if (IsPaused(session))
            return Publish(session, state, GuardOverallStatus.Paused);
        if (!IsConflict(state))
            return PublishSafe(session, state);
        if (pauseRevision != session.ObservedPauseRevision)
        {
            session.Signal();
            return CurrentSnapshot;
        }

        PruneAttempts(session);
        if (config.ConflictMode == ConflictActionMode.AlertOnly)
            return AlertOnly(session, state);
        if (!allowAutomatic)
        {
            EnsureIncident(session);
            return Publish(session, state, GuardOverallStatus.ConflictAutoHandling);
        }
        if (session.Attempts.Count >= 3)
            return Escalate(session, state, ConflictResolutionOutcome.EscalatedAfterRetries,
                "VPN 多次恢复，已停止自动关闭。", "15 秒内已执行 3 次自动关闭，VPN 仍然与专门网络冲突。");

        token.ThrowIfCancellationRequested();
        if (!CanAct(session, pauseRevision))
            return IsPaused(session) ? Publish(session, state, GuardOverallStatus.Paused) : CurrentSnapshot;
        session.Attempts.Enqueue(Stopwatch.GetTimestamp());
        EnsureIncident(session);
        SetIncident(session, ConflictResolutionOutcome.None, "正在自动关闭 VPN", "已确认专门网络与 VPN 同时启用。", attention: false);
        Publish(session, state, GuardOverallStatus.ConflictAutoHandling);

        token.ThrowIfCancellationRequested();
        if (!CanAct(session, pauseRevision))
            return IsPaused(session) ? Publish(session, state, GuardOverallStatus.Paused) : CurrentSnapshot;
        var proxy = _proxy.ClearSystemProxy();
        var processes = _terminator.Terminate(state.Vpn.Processes, token, () => CanAct(session, pauseRevision));
        await Task.Delay(500, token).ConfigureAwait(false);
        var after = await MeasureAsync(session, forceProbe: false, token).ConfigureAwait(false);
        if (IsPaused(session))
            return Publish(session, after, GuardOverallStatus.Paused);
        if (pauseRevision != session.ObservedPauseRevision)
        {
            session.Signal();
            return CurrentSnapshot;
        }
        return CompleteAction(session, after, proxy, processes);
    }

    private GuardStateSnapshot CompleteAction(Session session, Measurement after, OperationResult proxy, ProcessTerminator.Result processes)
    {
        PruneAttempts(session);
        var detail = ActionDetails(proxy, processes, after.Vpn.Status);
        if (!IsConflict(after))
        {
            EnsureIncident(session);
            SetIncident(session, ConflictResolutionOutcome.AutoClosedSuccess, "VPN 冲突已解除", detail,
                attention: false, proxy.Success, processes.Terminated, AdapterNames(after));
            Volatile.Write(ref session.ShowSuccessUntil, Stopwatch.GetTimestamp() + (long)(SuccessDisplay.TotalSeconds * Stopwatch.Frequency));
            if (!after.SpecialNetwork.IsConnected)
                session.Attempts.Clear();
            _logger.Write(LogSeverity.Action, "守护", "VPN 冲突已解除。", detail);
            return Publish(session, after, GuardOverallStatus.ConflictAutoHandling);
        }

        if (Volatile.Read(ref _config).ConflictMode == ConflictActionMode.AlertOnly)
            return AlertOnly(session, after);

        if (after.Vpn.Status.ActiveVpnAdapters.Count != 0 && after.Vpn.Processes.Count == 0
            && _proxy.TryReadStatus(out var actualProxy) && !actualProxy.IsEnabled)
            return Escalate(session, after, ConflictResolutionOutcome.EscalatedUnkillableAdapter,
                "VPN 虚拟网卡仍然活动", $"未发现可关闭的监控进程，系统代理已关闭。请手动断开 VPN 虚拟网卡。{Environment.NewLine}{detail}",
                proxyCleared: true, terminated: processes.Terminated);

        if (session.Attempts.Count >= 3)
            return Escalate(session, after, ConflictResolutionOutcome.EscalatedAfterRetries,
                "VPN 多次恢复，已停止自动关闭。", $"15 秒内已执行 3 次自动关闭，VPN 仍然与专门网络冲突。{Environment.NewLine}{detail}",
                proxyCleared: proxy.Success, terminated: processes.Terminated);

        EnsureIncident(session);
        SetIncident(session, ConflictResolutionOutcome.AutoClosedPartial, "VPN 冲突仍然存在", detail,
            attention: false, proxy.Success, processes.Terminated, AdapterNames(after));
        _logger.Write(LogSeverity.Warning, "守护", "处置后仍存在 VPN 冲突。", detail);
        return Publish(session, after, GuardOverallStatus.ConflictAutoHandling);
    }

    private GuardStateSnapshot AlertOnly(Session session, Measurement state)
    {
        var detail = $"{state.SpecialNetwork.SummaryText}；VPN {state.Vpn.Status.SummaryText}。";
        SetIncident(session, ConflictResolutionOutcome.AlertOnlyTriggered, "专门网络与 VPN 冲突", detail,
            attention: true, adapters: AdapterNames(state), newSequence: session.Incident is { RequiresUserAttention: false });
        _logger.Write(LogSeverity.Warning, "守护", "检测到专门网络与 VPN 冲突。", detail);
        return Publish(session, state, GuardOverallStatus.ConflictAlert);
    }

    private GuardStateSnapshot Escalate(Session session, Measurement state, ConflictResolutionOutcome outcome, string title,
        string detail, bool? proxyCleared = null, IReadOnlyList<string>? terminated = null)
    {
        SetIncident(session, outcome, title, detail, attention: true,
            proxyCleared ?? session.Incident?.ProxyCleared ?? false, terminated ?? session.Incident?.TerminatedProcesses,
            AdapterNames(state), newSequence: true);
        _logger.Write(LogSeverity.Warning, "守护", title, detail);
        return Publish(session, state, GuardOverallStatus.EscalatedAlert);
    }

    private void EnsureIncident(Session session)
    {
        if (session.Incident is null)
            SetIncident(session, ConflictResolutionOutcome.None, "专门网络与 VPN 冲突", "检测到已确认的冲突。", attention: false);
    }

    private void SetIncident(Session session, ConflictResolutionOutcome outcome, string title, string detail, bool attention,
        bool proxyCleared = false, IReadOnlyList<string>? terminated = null, IReadOnlyList<string>? adapters = null,
        bool newSequence = false)
    {
        var previous = newSequence ? null : session.Incident;
        if (outcome != ConflictResolutionOutcome.AutoClosedSuccess)
            Volatile.Write(ref session.ShowSuccessUntil, 0);
        session.Incident = new ConflictIncidentSummary
        {
            EventSequence = previous?.EventSequence ?? Interlocked.Increment(ref _eventSequence), OccurredAt = previous?.OccurredAt ?? DateTimeOffset.Now,
            Outcome = outcome, Title = title, Detail = detail, RequiresUserAttention = attention,
            ConsecutiveAutoKillCount = session.Attempts.Count, ProxyCleared = proxyCleared,
            TerminatedProcesses = terminated ?? Array.Empty<string>(), RemainingVpnAdapters = adapters ?? Array.Empty<string>()
        };
    }

    private GuardStateSnapshot PublishSafe(Session session, Measurement state)
    {
        PruneAttempts(session);
        if (!state.SpecialNetwork.IsConnected)
            session.Attempts.Clear();
        // 短暂的安全状态可能是自动关闭到 VPN 守护进程重启之间的间隙。
        if (session.Incident is { Outcome: ConflictResolutionOutcome.AutoClosedSuccess }
            && Stopwatch.GetTimestamp() < Volatile.Read(ref session.ShowSuccessUntil))
            return Publish(session, state, GuardOverallStatus.ConflictAutoHandling);

        ResetIncident(session, clearAttempts: false);
        return Publish(session, state, GuardOverallStatus.Safe);
    }

    private GuardStateSnapshot Publish(Session session, Measurement state, GuardOverallStatus status)
    {
        var autoHide = CaptureAutoHide();
        lock (_lifetime)
        {
            if (_disposed || session.Closing)
                return CurrentSnapshot;
            var pause = ActivePause();
            if (status == GuardOverallStatus.Paused && pause is null)
                status = GuardOverallStatus.Safe;
            if (pause is not null)
                status = GuardOverallStatus.Paused;
            return PublishLocked(state.SpecialNetwork, state.Vpn.Status, status, pause,
                status is GuardOverallStatus.Safe or GuardOverallStatus.Paused ? null : session.Incident,
                session.NetworkLock.GetStatus(Volatile.Read(ref _config), state.Vpn.Status.State, pause.HasValue,
                    state.SpecialNetwork.IsConnected), autoHide);
        }
    }

    private GuardStateSnapshot PublishLocked(SpecialNetworkStatus specialNetwork, VpnStatus vpn,
        GuardOverallStatus status, DateTimeOffset? pause, ConflictIncidentSummary? incident,
        PreemptiveLockStatus? networkLock = null, AutoHideSample? autoHide = null)
    {
        var task = _task;
        var current = CurrentSnapshot;
        var snapshot = current with
        {
            Timestamp = DateTimeOffset.Now,
            OverallStatus = status, IsPaused = pause.HasValue, PauseUntil = pause,
            SpecialNetwork = specialNetwork, Vpn = vpn, ActiveOrRecentConflict = incident,
            PreemptiveLock = networkLock ?? current.PreemptiveLock,
            AutoStartScheduledTaskEnabled = task.Enabled, AutoStartStatusText = task.Status
        };
        return PublishSnapshot(autoHide is { } sample ? ApplyAutoHideSample(snapshot, sample) : snapshot);
    }

    private GuardStateSnapshot PublishSnapshot(GuardStateSnapshot snapshot)
    {
        Volatile.Write(ref _snapshot, snapshot);
        if (StateChanged is { } handlers)
            EnqueueNotification(() => Deliver(handlers, snapshot));
        return snapshot;
    }

    private AutoHideSample CaptureAutoHide()
    {
        long sequence = Interlocked.Increment(ref _autoHideSampleSequence);
        var settings = Volatile.Read(ref _config).AutoHide;
        var hwnd = Interlocked.CompareExchange(ref _floatingWindowHandle, IntPtr.Zero, IntPtr.Zero);
        var enabledRules = settings.EnableCustomBlockList ? settings.CustomBlockRules : [];
        bool needsRunning = enabledRules.Exists(rule => rule.Enabled && rule.MatchMode == AutoHideAppMatchMode.WhenRunning);
        bool needsForeground = settings.HideOnFullscreenOrGame
            || enabledRules.Exists(rule => rule.Enabled && rule.MatchMode == AutoHideAppMatchMode.WhenForeground);
        var runningNames = needsRunning ? GetRunningAutoHideProcessNames() : null;
        var environment = needsForeground
            ? FullscreenNative.Capture(hwnd, settings.HideOnFullscreenOrGame, runningNames)
            : new AutoHideEnvironment(RunningProcessNames: runningNames);
        return new(sequence, settings, hwnd, AutoHideEvaluator.Evaluate(settings, environment));
    }

    private GuardStateSnapshot ApplyAutoHideSample(GuardStateSnapshot snapshot, AutoHideSample sample)
    {
        // 切窗与巡检可以并行采样，避免较早的结果覆盖更新的快照。
        if (sample.Sequence <= _appliedAutoHideSample
            || !ReferenceEquals(sample.Settings, Volatile.Read(ref _config).AutoHide)
            || sample.Window != Interlocked.CompareExchange(ref _floatingWindowHandle, IntPtr.Zero, IntPtr.Zero))
            return snapshot;

        _appliedAutoHideSample = sample.Sequence;
        var decision = sample.Decision;
        return snapshot with
        {
            IsAutoHiddenByApp = decision.IsHidden,
            AutoHideReasonText = decision.ReasonText,
            AutoHideMatchedApp = decision.MatchedApp,
            IsFullscreenAppActive = decision.IsFullscreenOrGame,
            FullscreenAppTitle = decision.IsFullscreenOrGame ? decision.MatchedApp : null
        };
    }

    private static IReadOnlyCollection<string> GetRunningAutoHideProcessNames()
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch (System.ComponentModel.Win32Exception) { return names; }

        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (process.Id != Environment.ProcessId)
                    {
                        var name = AppConfig.NormalizeAutoHideProcessName(process.ProcessName);
                        if (name.Length > 0) names.Add(name);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
        return names;
    }

    private readonly record struct AutoHideSample(long Sequence, AutoHideSettings Settings, IntPtr Window, AutoHideDecision Decision);

    private void PublishLockChanges(Session session, AppConfig config, VpnStatus vpn)
    {
        lock (_lifetime)
        {
            if (_disposed || session.Closing)
                return;
            var current = CurrentSnapshot;
            var pause = ActivePause();
            PublishLocked(current.SpecialNetwork, vpn,
                pause.HasValue ? GuardOverallStatus.Paused : current.OverallStatus, pause, current.ActiveOrRecentConflict,
                session.NetworkLock.GetStatus(config, vpn.State, pause.HasValue, current.SpecialNetwork.IsConnected));
        }
    }

    private async Task<(AppConfig Config, IReadOnlyList<AdapterClassifier.Adapter> Adapters, VpnDetector.Detection Vpn)>
        MeasureLockStateAsync(Session session, CancellationToken token, bool reconcile = true)
    {
        token.ThrowIfCancellationRequested();
        session.LinkWake.Wait(0);
        var linkEvents = session.TakeLinkDownEvents();
        var config = Volatile.Read(ref _config);
        var adapters = _adapters.Capture(config.VpnDetection);
        var wired = reconcile ? _adapters.CaptureWired(config.VpnDetection, adapters) : [];
        var vpn = _detectVpn(config, adapters, token);
        if (reconcile)
        {
            var paused = IsPaused(session);
            var revision = session.ObservedPauseRevision;
            await session.NetworkLock.ReconcileAsync(config, vpn.Status.State, paused, wired, linkEvents,
                () => PublishLockChanges(session, config, vpn.Status), token, () => CanAct(session, revision)).ConfigureAwait(false);
        }
        return (config, adapters, vpn);
    }

    private async Task<Measurement> MeasureAsync(Session session, bool forceProbe, CancellationToken token, bool reconcile = true)
    {
        var fast = await MeasureLockStateAsync(session, token, reconcile).ConfigureAwait(false);
        var probe = session.SpecialNetwork.DetectAsync(fast.Config.SpecialNetwork, fast.Adapters, forceProbe, token);
        // 慢速 WLAN 查询或内网探测期间仍消费物理链路通知。探测本身只运行一次。
        while (reconcile && !probe.IsCompleted)
        {
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
            var link = session.LinkWake.WaitAsync(waiting.Token);
            if (await Task.WhenAny(probe, link).ConfigureAwait(false) == probe)
            {
                await waiting.CancelAsync().ConfigureAwait(false);
                try { await link.ConfigureAwait(false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                if (link.IsCompletedSuccessfully)
                    fast = await MeasureLockStateAsync(session, token).ConfigureAwait(false);
                break;
            }
            await link.ConfigureAwait(false);
            fast = await MeasureLockStateAsync(session, token).ConfigureAwait(false);
        }
        var network = await probe.ConfigureAwait(false);
        if (reconcile)
        {
            token.ThrowIfCancellationRequested();
            var config = LearnVpnExecutablePaths(fast.Config, fast.Vpn);
            var paused = IsPaused(session);
            var revision = session.ObservedPauseRevision;
            await session.NetworkLock.ReconcileFirewallAsync(config, network.IsConnected, paused, token,
                () => CanAct(session, revision)).ConfigureAwait(false);
        }
        return new(network, fast.Vpn);
    }

    private AppConfig LearnVpnExecutablePaths(AppConfig config, VpnDetector.Detection vpn)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var settings = config.PreemptiveLock;
        var added = VpnExecutablePathPolicy.Normalize(vpn.Processes.Select(p => p.Info.ExecutablePath))
            .Except(settings.KnownVpnExecutablePaths, comparer).Except(settings.ExcludedVpnExecutablePaths, comparer).ToArray();
        if (added.Length == 0)
            return config;

        var updated = ConfigStore.Copy(config);
        updated.PreemptiveLock.KnownVpnExecutablePaths.AddRange(added);
        try
        {
            _store.Save(updated);
            Volatile.Write(ref _config, updated);
            _logger.Write(LogSeverity.Info, "网络锁定", $"已自动记住 {added.Length} 个 VPN 程序路径。");
            return updated;
        }
        catch (Exception ex) when (IsConfigWriteError(ex))
        {
            _logger.Write(LogSeverity.Warning, "配置", "无法保存自动发现的 VPN 程序。", ex.Message);
            // 保存失败也可使用本次发现的路径；防火墙操作有独立恢复账本。
            return updated;
        }
    }

    private static bool IsConflict(Measurement state) => state.SpecialNetwork.IsConnected && state.Vpn.Status.State == VpnDetectionState.Active;

    private static IReadOnlyList<string> AdapterNames(Measurement state) =>
        Array.AsReadOnly(state.Vpn.Status.ActiveVpnAdapters.Select(a => a.Name).ToArray());

    private static string ActionDetails(OperationResult proxy, ProcessTerminator.Result processes, VpnStatus status)
    {
        var detail = new List<string> { proxy.Message };
        if (!string.IsNullOrWhiteSpace(proxy.Details))
            detail.Add(proxy.Details);
        if (processes.Terminated.Count != 0)
            detail.Add($"已结束：{string.Join("、", processes.Terminated)}");
        if (processes.Failed.Count != 0)
            detail.Add($"未结束：{string.Join("；", processes.Failed)}");
        if (status.ActiveVpnAdapters.Count != 0)
            detail.Add($"仍活动的网卡：{string.Join("、", status.ActiveVpnAdapters.Select(a => a.Name))}");
        if (status.MatchedProcesses.Count != 0)
            detail.Add($"仍命中的进程：{string.Join("、", status.MatchedProcesses.Select(p => $"{p.ProcessName} (PID {p.Pid})"))}");
        return string.Join(" | ", detail);
    }

    private void SetPause(DateTimeOffset? until)
    {
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _pauseUntil = until;
            _pauseRevision++;
            var current = CurrentSnapshot;
            PublishLocked(current.SpecialNetwork, current.Vpn,
                until.HasValue ? GuardOverallStatus.Paused : GuardOverallStatus.Safe, until, null);
            _session?.Signal();
        }
    }

    private bool CanAct(Session session, long revision)
    {
        lock (_lifetime)
            return !_disposed && !session.Closing && _pauseRevision == revision && ActivePause() is null;
    }

    private DateTimeOffset? ActivePause() => _pauseUntil is { } until && until > DateTimeOffset.Now ? until : null;

    private bool IsPaused(Session session)
    {
        lock (_lifetime)
        {
            if (session.ObservedPauseRevision != _pauseRevision)
            {
                session.ObservedPauseRevision = _pauseRevision;
                ResetIncident(session, clearAttempts: true);
            }
            return ActivePause() is not null;
        }
    }

    private static void ResetIncident(Session session, bool clearAttempts)
    {
        session.Incident = null;
        Volatile.Write(ref session.ShowSuccessUntil, 0);
        if (clearAttempts)
            session.Attempts.Clear();
    }

    private static void PruneAttempts(Session session)
    {
        var now = Stopwatch.GetTimestamp();
        while (session.Attempts.TryPeek(out var attempt) && Stopwatch.GetElapsedTime(attempt, now) >= RetryWindow)
            session.Attempts.Dequeue();
    }

    private void RefreshTaskSnapshot()
    {
        lock (_lifetime)
        {
            var current = CurrentSnapshot;
            var task = _task;
            if (!_disposed && (current.AutoStartScheduledTaskEnabled != task.Enabled || current.AutoStartStatusText != task.Status))
                PublishLocked(current.SpecialNetwork, current.Vpn,
                    current.OverallStatus, current.PauseUntil, current.ActiveOrRecentConflict);
        }
    }

    private void StartListeners(Session session)
    {
        session.WiredLinkMonitor ??= IpHelperNative.WatchEthernetLink(session.LinkChanged);
        if (session.WiredLinkMonitor is null)
            _logger.Write(LogSeverity.Warning, "网络锁定", "无法订阅有线链路通知，将使用系统网络事件与巡检。");
        if (!session.AddressListening)
            session.AddressListening = ChangeListener(() => NetworkChange.NetworkAddressChanged += session.AddressChanged, "订阅网络地址变更");
        if (!session.AvailabilityListening)
            session.AvailabilityListening = ChangeListener(() => NetworkChange.NetworkAvailabilityChanged += session.AvailabilityChanged, "订阅网络可用性变更");
        session.PowerListening = ChangeListener(() => SystemEvents.PowerModeChanged += session.PowerChanged, "订阅系统电源变更");
        session.SwitchListening = ChangeListener(() => SystemEvents.SessionSwitch += session.SessionChanged, "订阅会话变更");
        RebuildRegistryMonitor(session);
    }

    private void RebuildRegistryMonitor(Session session)
    {
        StopRegistryMonitor(session);
        try
        {
            var registry = new RegistryProxyMonitor(_logger);
            registry.ProxySettingsChanged += session.AddressChanged;
            session.RegistryMonitor = registry;
        }
        catch (Exception ex)
        {
            _logger.Write(LogSeverity.Warning, "系统代理", "无法启动代理注册表监听，将继续巡检。", ex.Message);
        }
    }

    private static void StopWiredLinkMonitor(Session session)
    {
        if (Interlocked.Exchange(ref session.WiredLinkMonitor, null) is { } monitor)
            monitor.Dispose();
    }

    private static void StopRegistryMonitor(Session session)
    {
        if (session.RegistryMonitor is not { } registry)
            return;
        session.RegistryMonitor = null;
        registry.ProxySettingsChanged -= session.AddressChanged;
        registry.Dispose();
    }

    private async Task PollAsync(Session session)
    {
        var token = session.Stop.Token;
        try
        {
            while (true)
            {
                if (await session.Wake.WaitAsync(PollDelay(session), token).ConfigureAwait(false))
                    await Task.Delay(80, token).ConfigureAwait(false);
                await session.Serial.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var recoveryAt = Volatile.Read(ref session.RecoveryAt);
                    bool recovering = recoveryAt != 0 && Stopwatch.GetTimestamp() >= recoveryAt &&
                        Interlocked.CompareExchange(ref session.RecoveryAt, 0, recoveryAt) == recoveryAt;
                    if (recovering)
                    {
                        RebuildRegistryMonitor(session);
                        _logger.Write(LogSeverity.Info, "守护", "会话已恢复，检查代理监听并重新扫描网络与 VPN。");
                    }
                    await ScanAsync(session, forceProbe: recovering, allowAutomatic: true, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) { _logger.Write(LogSeverity.Warning, "守护", "巡检扫描失败。", ex.Message); }
                finally { session.Serial.Release(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private int PollDelay(Session session)
    {
        var interval = (double)Volatile.Read(ref _config).PollingIntervalMs;
        lock (_lifetime)
        {
            if (ActivePause() is { } until)
                interval = Math.Min(interval, (until - DateTimeOffset.Now).TotalMilliseconds);
        }
        var deadline = Volatile.Read(ref session.ShowSuccessUntil);
        if (deadline != 0)
            interval = Math.Min(interval, Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline).TotalMilliseconds);
        var recoveryAt = Volatile.Read(ref session.RecoveryAt);
        if (recoveryAt != 0)
            interval = Math.Min(interval, Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), recoveryAt).TotalMilliseconds);
        return (int)Math.Max(1, Math.Ceiling(interval));
    }

    private async Task<T> InSessionAsync<T>(Func<Session, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        Session session;
        while (true)
        {
            Task stopping;
            lock (_lifetime)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                stopping = _stopping;
                if (stopping.IsCompleted)
                {
                    session = _session ??= new Session(new PreemptiveNetworkLockService(_lockStore, _lockExecutor, _logger));
                    session.Users++;
                    break;
                }
            }
            await stopping.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Stop.Token);
            await session.Serial.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                return await Task.Run(async () =>
                {
                    if (!session.Loaded)
                    {
                        Volatile.Write(ref _config, _store.Load(_logger));
                        session.Loaded = true;
                    }
                    return await action(session, linked.Token).ConfigureAwait(false);
                }, linked.Token).ConfigureAwait(false);
            }
            finally { session.Serial.Release(); }
        }
        finally
        {
            lock (_lifetime)
            {
                if (--session.Users == 0 && session.Closing)
                    session.Drained.TrySetResult(true);
            }
        }
    }

    // 仅在持有 _lifetime 时调用；取消和等待交给后台任务执行。
    private Task BeginStop()
    {
        if (_session is not { } session)
            return _stopping;
        _session = null;
        session.Closing = true;
        if (session.Users == 0)
            session.Drained.TrySetResult(true);
        _stopping = Task.Run(() => ShutdownAsync(session));
        return _stopping;
    }

    private async Task ShutdownAsync(Session session)
    {
        session.Stop.Cancel();
        try
        {
            if (session.AddressListening)
                ChangeListener(() => NetworkChange.NetworkAddressChanged -= session.AddressChanged, "注销网络地址变更");
            if (session.AvailabilityListening)
                ChangeListener(() => NetworkChange.NetworkAvailabilityChanged -= session.AvailabilityChanged, "注销网络可用性变更");
            if (session.PowerListening)
                ChangeListener(() => SystemEvents.PowerModeChanged -= session.PowerChanged, "注销系统电源变更");
            if (session.SwitchListening)
                ChangeListener(() => SystemEvents.SessionSwitch -= session.SessionChanged, "注销会话变更");
        }
        finally
        {
            try
            {
                if (session.Polling is { } polling)
                    await polling.ConfigureAwait(false);
            }
            finally
            {
                await session.Drained.Task.ConfigureAwait(false);
                try
                {
                    StopWiredLinkMonitor(session);
                    StopRegistryMonitor(session);
                    // 使用独立退出期限，不能继承已取消的会话令牌。
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None, CancellationToken.None);
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    await session.Serial.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        var result = await session.NetworkLock.StopAsync(deadline.Token).ConfigureAwait(false);
                        if (!result.Success)
                            _logger.Write(LogSeverity.Warning, "网络锁定", result.Message, result.Details);
                    }
                    catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                    {
                        _logger.Write(LogSeverity.Warning, "网络锁定", "退出时恢复网络锁定已超时，剩余项已保留。", _lockStore.EmergencyScriptPath);
                    }
                    finally { session.Serial.Release(); }
                }
                finally { session.Dispose(); }
            }
        }
    }

    private bool ChangeListener(Action action, string operation)
    {
        try { action(); return true; }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.ExternalException)
        {
            _logger.Write(LogSeverity.Warning, "守护", $"无法{operation}。", ex.Message);
            return false;
        }
    }

    private void RelayLog(object? sender, GuardLogEntry entry)
    {
        if (LogAdded is { } handlers)
            EnqueueNotification(() => Deliver(handlers, entry));
    }

    private void EnqueueNotification(Action action)
    {
        if (_disposed)
            return;
        _notifications.Enqueue(action);
        if (Interlocked.CompareExchange(ref _notificationScheduled, 1, 0) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(static owner => owner.DrainNotifications(), this, preferLocal: false);
    }

    private void DrainNotifications()
    {
        do
        {
            while (_notifications.TryDequeue(out var notification))
            {
                if (!_disposed)
                    notification();
            }
            Volatile.Write(ref _notificationScheduled, 0);
        } while (!_notifications.IsEmpty && Interlocked.CompareExchange(ref _notificationScheduled, 1, 0) == 0);
    }

    private void Deliver<T>(EventHandler<T> handlers, T entry)
    {
        foreach (EventHandler<T> handler in handlers.GetInvocationList())
        {
            if (_disposed)
                break;
            try { handler(this, entry); }
            catch (Exception) { }
        }
    }

    public void Dispose()
    {
        Task stopping;
        lock (_lifetime)
        {
            if (!_disposed)
            {
                _disposed = true;
                _logger.LogAdded -= RelayLog;
                StateChanged = null;
                LogAdded = null;
                _notifications.Clear();
            }
            stopping = BeginStop();
        }
        stopping.GetAwaiter().GetResult();
    }

    private sealed record Measurement(SpecialNetworkStatus SpecialNetwork, VpnDetector.Detection Vpn);
    private sealed record TaskState(bool Enabled, string Status);

    private sealed class Session(PreemptiveNetworkLockService networkLock) : IDisposable
    {
        public PreemptiveNetworkLockService NetworkLock { get; } = networkLock;
        public readonly SemaphoreSlim Serial = new(1, 1);
        public readonly SemaphoreSlim Wake = new(0, 1);
        public readonly SemaphoreSlim LinkWake = new(0, 1);
        private readonly ConcurrentDictionary<Guid, byte> _linkDownEvents = new();
        public readonly CancellationTokenSource Stop = new();
        public readonly TaskCompletionSource<bool> Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly SpecialNetworkDetector SpecialNetwork = new();
        public readonly Queue<long> Attempts = new();
        public int Users;
        public bool Closing, Loaded, AddressListening, AvailabilityListening, PowerListening, SwitchListening;
        public RegistryProxyMonitor? RegistryMonitor;
        public IDisposable? WiredLinkMonitor;
        public Task? Polling;
        public ConflictIncidentSummary? Incident;
        public long ObservedPauseRevision, ShowSuccessUntil, RecoveryAt;

        public void AddressChanged(object? sender, EventArgs args) => LinkChanged(null);
        public void AvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args) => LinkChanged(null);

        public void LinkChanged(Guid? disconnected)
        {
            if (disconnected is { } id)
                _linkDownEvents.TryAdd(id, 0);
            try { LinkWake.Release(); }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
            Signal();
        }

        public IReadOnlySet<Guid> TakeLinkDownEvents()
        {
            var ids = new HashSet<Guid>();
            foreach (var id in _linkDownEvents.Keys)
                if (_linkDownEvents.TryRemove(id, out _))
                    ids.Add(id);
            return ids;
        }

        public void PowerChanged(object sender, PowerModeChangedEventArgs args)
        {
            if (args.Mode == PowerModes.Resume)
                ScheduleRecovery();
        }

        public void SessionChanged(object sender, SessionSwitchEventArgs args)
        {
            if (args.Reason == SessionSwitchReason.SessionUnlock)
                ScheduleRecovery();
        }

        private void ScheduleRecovery()
        {
            Interlocked.Exchange(ref RecoveryAt, Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3 / 2);
            Signal();
        }

        public void Signal()
        {
            try { Wake.Release(); }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref WiredLinkMonitor, null)?.Dispose();
            NetworkLock.Dispose();
            SpecialNetwork.Dispose();
            Serial.Dispose();
            Wake.Dispose();
            LinkWake.Dispose();
            Stop.Dispose();
        }
    }
}
