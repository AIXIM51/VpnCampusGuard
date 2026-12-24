using System.IO;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Native;

namespace VpnCampusGuard.Services;

// 所有变更在 GuardCoordinator.Session.Serial 内执行。
// 1) 有线网口采用 WFP 单接口双栈软隔离（豁免 IPv4 DHCP 68<->67）+ 路由跃点 9999 降级 + DNS 刷新；
//    原始跃点信息写入账本与离线急救脚本以防崩溃残留，WFP 动态规则随进程退出自动销毁。
// 2) 连校园网时的 VPN 进程出站阻断使用 WFP 动态会话，仅存内存，不写账本与急救脚本。
// 3) 账本中的旧版 Wired（admin=disabled）与 Firewall（netsh advfirewall）条目仅用于升级后一次性自愈清理。
internal sealed class PreemptiveNetworkLockService(NetworkLockLedgerStore store, INetworkLockExecutor executor,
    GuardLogger logger, IWfpOutboundBlocker? wfp = null, Action? restoreSystemProxy = null,
    Func<DateTimeOffset>? utcNow = null) : IDisposable
{
    private static readonly TimeSpan[] IsolationRetryDelays =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60)
    ];

    private NetworkLockLedger _ledger = NetworkLockLedger.Empty;
    private readonly HashSet<string> _wfpIssues = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, (int Failures, DateTimeOffset NextRetryUtc)> _isolationRetryBackoff = new();
    private readonly Dictionary<Guid, (int Failures, DateTimeOffset NextRetryUtc)> _unlockRetryBackoff = new();
    private readonly IWfpOutboundBlocker _wfp = wfp ?? new WfpNative();
    private readonly Func<DateTimeOffset> _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    private bool _loaded, _manualUnlockSuppressed;
    private bool _manualWiredIsolationRequested;
    private string? _disabledWiredAdapterNotice;
    private bool _firewallManualUnlockSuppressed;
    private bool _scriptDirty;
    private bool _disposed;

    public static bool IsVpnTrigger(PreemptiveLockSettings settings, VpnDetectionState state) =>
        state == VpnDetectionState.Active || (settings.LockOnVpnStandby && state == VpnDetectionState.Standby);

    public void ConfigurationChanged()
    {
        _manualUnlockSuppressed = false;
        _firewallManualUnlockSuppressed = false;
        _wfpIssues.Clear();
        _isolationRetryBackoff.Clear();
        _unlockRetryBackoff.Clear();
    }

    public IReadOnlySet<Guid> GetActiveIsolatedWiredIds() => _ledger.WiredIsolationEntries
        .Where(e => e.Applied && Guid.TryParse(e.AdapterId, out var id)
            && _wfp.IsolatedInterfaces.Any(i => i.AdapterId == id))
        .Select(e => Guid.Parse(e.AdapterId))
        .ToHashSet();

    public async Task<OperationResult> SetManualWiredIsolationAsync(AppConfig config,
        IReadOnlyList<AdapterClassifier.WiredAdapter> wired, bool isolated, VpnDetectionState vpn, CancellationToken token)
    {
        if (!EnsureLoaded())
            return OperationResult.Fail("无法读取网络锁定账本，请检查目录权限。", store.EmergencyScriptPath);

        UpdateDisabledWiredNotice(wired);
        _manualWiredIsolationRequested = isolated;
        _isolationRetryBackoff.Clear();
        _unlockRetryBackoff.Clear();
        if (isolated)
            _manualUnlockSuppressed = false;

        await CleanLegacyWiredEntriesAsync(token).ConfigureAwait(false);
        await ReconcileSoftIsolationAsync(config, vpn, paused: false, wired, hasNonCampusWifi: false, token).ConfigureAwait(false);

        if (isolated)
        {
            var targets = SelectTargetWiredAdapters(config.PreemptiveLock, wired);
            if (targets.Length == 0)
            {
                _manualWiredIsolationRequested = false;
                return OperationResult.Fail("当前未检测到可用的已启用物理有线网口。");
            }
            return GetActiveIsolatedWiredIds().Count > 0
                ? OperationResult.Ok("已软隔离有线网口，校园网网页登录保持在线，流量已切至无线网络。")
                : OperationResult.Fail("有线网口软隔离未能生效，请查看运行日志。");
        }

        return OperationResult.Ok("已恢复有线网口正常通行。");
    }

    public async Task ReconcileAsync(AppConfig config, VpnDetectionState vpn, bool paused,
        IReadOnlyList<AdapterClassifier.WiredAdapter> wired, bool hasNonCampusWifi, CancellationToken token,
        Func<bool>? canLock = null)
    {
        if (!EnsureLoaded())
            return;

        UpdateDisabledWiredNotice(wired);
        await CleanLegacyFirewallEntriesAsync(token).ConfigureAwait(false);
        await CleanLegacyWiredEntriesAsync(token).ConfigureAwait(false);

        var settings = config.PreemptiveLock;
        var vpnTrigger = settings.Enabled && IsVpnTrigger(settings, vpn);
        if (!vpnTrigger)
            _manualUnlockSuppressed = false;

        await ReconcileSoftIsolationAsync(config, vpn, paused, wired, hasNonCampusWifi, token, canLock).ConfigureAwait(false);

        if (!vpnTrigger || !settings.LockWifiEnabled)
        {
            await UnlockEntriesAsync(_ledger.Wifi, Array.Empty<WiredLockEntry>(), token).ConfigureAwait(false);
            return;
        }

        var (desiredSsids, _) = SelectSsids(config);
        var obsoleteWifi = _ledger.Wifi.Where(entry => _manualUnlockSuppressed || !desiredSsids.Contains(entry.Ssid)).ToArray();
        if (obsoleteWifi.Length != 0)
            await UnlockEntriesAsync(obsoleteWifi, Array.Empty<WiredLockEntry>(), token).ConfigureAwait(false);

        bool MayLock() => !paused && !_manualUnlockSuppressed && (canLock?.Invoke() ?? true);
        if (!MayLock())
            return;

        foreach (var ssid in desiredSsids)
        {
            if (!MayLock())
                break;
            var pending = _ledger.Wifi.FirstOrDefault(e => e.Ssid == ssid);
            if (pending is { Applied: true })
                continue;
            var entry = pending ?? new WifiLockEntry(ssid);
            if (!PrepareLock(_ledger with { Wifi = pending is null ? [.. _ledger.Wifi, entry] : _ledger.Wifi }))
                continue;
            var result = await executor.SetWifiBlockAsync(ssid, true, token).ConfigureAwait(false);
            FinishLock(result, ssid,
                _ledger with { Wifi = _ledger.Wifi.Select(e => e == entry ? e with { Applied = true } : e).ToArray() },
                _ledger with { Wifi = _ledger.Wifi.Where(e => e != entry).ToArray() });
        }
    }

    private async Task ReconcileSoftIsolationAsync(AppConfig config, VpnDetectionState vpn, bool paused,
        IReadOnlyList<AdapterClassifier.WiredAdapter> wired, bool hasNonCampusWifi, CancellationToken token,
        Func<bool>? canLock = null)
    {
        var settings = config.PreemptiveLock;
        var selected = SelectTargetWiredAdapters(settings, wired);
        var autoTrigger = settings.Enabled && settings.LockWiredEnabled && !paused && !_manualUnlockSuppressed
            && IsVpnTrigger(settings, vpn);
        var manualActive = _manualWiredIsolationRequested && !paused;

        var desired = selected.Where(row => manualActive || autoTrigger &&
            ((row.IsActive && hasNonCampusWifi) || (!row.IsActive && (!row.IsUp || row.IpStateKnown)))).ToDictionary(w => w.Id);

        var now = _utcNow();
        foreach (var staleId in _isolationRetryBackoff.Keys.Where(id => !desired.ContainsKey(id)).ToArray())
            _isolationRetryBackoff.Remove(staleId);

        var unlockedAny = false;
        foreach (var entry in _ledger.WiredIsolationEntries.ToArray())
        {
            var id = Guid.Parse(entry.AdapterId);
            if (!desired.ContainsKey(id))
            {
                if (_unlockRetryBackoff.TryGetValue(id, out var unlockBackoff) && now < unlockBackoff.NextRetryUtc)
                    continue;
                if (await UnlockIsolationAsync(entry, token).ConfigureAwait(false))
                {
                    _unlockRetryBackoff.Remove(id);
                    unlockedAny = true;
                }
                else
                {
                    RecordBackoff(_unlockRetryBackoff, id, now);
                }
            }
        }

        // 清理可能存在于 WFP 内存但不在目标集合内的孤立接口过滤。
        foreach (var isolated in _wfp.IsolatedInterfaces.ToArray())
        {
            if (!desired.ContainsKey(isolated.AdapterId))
                _wfp.RemoveInterfaceIsolation(isolated.AdapterId);
        }

        foreach (var row in desired.Values)
        {
            _unlockRetryBackoff.Remove(row.Id);
            var existing = _ledger.WiredIsolationEntries.FirstOrDefault(e => Guid.Parse(e.AdapterId) == row.Id);
            var hasWfp = _wfp.IsolatedInterfaces.Any(i => i.AdapterId == row.Id);
            if (existing is { Applied: true } && hasWfp)
            {
                _isolationRetryBackoff.Remove(row.Id);
                continue;
            }
            if (!manualActive && _isolationRetryBackoff.TryGetValue(row.Id, out var lockBackoff) && now < lockBackoff.NextRetryUtc)
                continue;
            if (!manualActive && canLock is not null && !canLock())
                break;
            await LockOrReapplyIsolationAsync(row, existing, manualActive, token).ConfigureAwait(false);
        }

        if (unlockedAny && vpn != VpnDetectionState.Active)
            RestoreProxyAfterWiredUnlock();
    }

    private async Task LockOrReapplyIsolationAsync(AdapterClassifier.WiredAdapter row, WiredIsolationLockEntry? existing,
        bool manual, CancellationToken token)
    {
        WiredIsolationLockEntry entry;
        bool isNewEntry;
        if (existing is not null)
        {
            // 崩溃重启接管：保留账本中保存的原始跃点，切勿用当前的 9999 覆盖原始值！
            entry = existing with { AdapterName = row.Name, AdapterDescription = row.Description, InterfaceIndex = row.Index, InterfaceLuid = row.Luid, IsManual = manual };
            isNewEntry = false;
        }
        else
        {
            var metrics = executor.ReadInterfaceMetric(row.Luid, row.Index);
            var hasV4 = metrics.HasV4 || !metrics.HasV6;
            var v4Auto = metrics.HasV4 ? metrics.V4Auto : true;
            var v4Metric = metrics.HasV4 ? metrics.V4Metric : 0u;
            entry = new WiredIsolationLockEntry(row.Id.ToString("D"), row.Name, row.Description, row.Index, row.Luid,
                hasV4, v4Auto, v4Metric, metrics.HasV6, metrics.V6Auto, metrics.V6Metric, manual, DateTimeOffset.Now, Applied: false);
            isNewEntry = true;
        }

        var prepared = _ledger with
        {
            WiredIsolations = isNewEntry
                ? [.. _ledger.WiredIsolationEntries, entry]
                : _ledger.WiredIsolationEntries.Select(e => e == existing ? entry : e).ToArray()
        };
        if (!PrepareLock(prepared))
            return;

        var metricTouched = false;
        try
        {
            if (!_wfp.AddInterfaceIsolation(row.Id, row.Luid, row.Index, row.Name))
                throw new InvalidOperationException("WFP 有线接口隔离过滤器下发失败。");
            metricTouched = true;
            var result = await executor.SetInterfaceMetricAsync(row.Index, row.Luid,
                entry.V4Present, false, 9999, entry.V6Present, false, 9999, token).ConfigureAwait(false);
            if (result.Outcome != LockCommandOutcome.Succeeded)
                throw new InvalidOperationException(result.Details ?? "接口跃点设置为 9999 失败。");
            if (!executor.FlushDnsCache())
                logger.Write(LogSeverity.Warning, "网络锁定", "DNS 缓存刷新失败。", row.Name);

            var applied = _ledger with
            {
                WiredIsolations = _ledger.WiredIsolationEntries.Select(e => e == entry ? e with { Applied = true } : e).ToArray()
            };
            if (!SaveLedger(applied))
                _ledger = applied;
            RefreshScript();
            _isolationRetryBackoff.Remove(row.Id);
            logger.Write(LogSeverity.Action, "网络锁定", $"已软隔离有线网口：{row.Name}（保留 DHCP 续租，跃点 9999）");
        }
        catch (Exception ex)
        {
            _wfp.RemoveInterfaceIsolation(row.Id);
            if (metricTouched)
            {
                await executor.SetInterfaceMetricAsync(row.Index, row.Luid,
                    entry.V4Present, entry.V4AutomaticMetric, entry.V4Metric,
                    entry.V6Present, entry.V6AutomaticMetric, entry.V6Metric, CancellationToken.None).ConfigureAwait(false);
            }
            SaveLedger(_ledger with { WiredIsolations = _ledger.WiredIsolationEntries.Where(e => e != entry).ToArray() });
            RefreshScript();
            var delay = RecordBackoff(_isolationRetryBackoff, row.Id, _utcNow());
            logger.Write(LogSeverity.Warning, "网络锁定",
                $"有线接口软隔离失败并已回滚：{row.Name}（{(int)delay.TotalSeconds} 秒后自动重试）", ex.Message);
        }
    }

    private static TimeSpan RecordBackoff(Dictionary<Guid, (int Failures, DateTimeOffset NextRetryUtc)> map, Guid id, DateTimeOffset now)
    {
        var failures = map.TryGetValue(id, out var current) ? current.Failures + 1 : 1;
        var delay = IsolationRetryDelays[Math.Min(failures - 1, IsolationRetryDelays.Length - 1)];
        map[id] = (failures, now + delay);
        return delay;
    }

    private async Task<bool> UnlockIsolationAsync(WiredIsolationLockEntry entry, CancellationToken token)
    {
        var wfpOk = !Guid.TryParse(entry.AdapterId, out var id) || _wfp.RemoveInterfaceIsolation(id);
        var result = await executor.SetInterfaceMetricAsync(entry.InterfaceIndex, entry.InterfaceLuid,
            entry.V4Present, entry.V4AutomaticMetric, entry.V4Metric,
            entry.V6Present, entry.V6AutomaticMetric, entry.V6Metric, token).ConfigureAwait(false);
        if (wfpOk && result.Outcome == LockCommandOutcome.Succeeded)
        {
            var saved = SaveLedger(_ledger with { WiredIsolations = _ledger.WiredIsolationEntries.Where(e => e != entry).ToArray() });
            RefreshScript();
            executor.FlushDnsCache();
            logger.Write(LogSeverity.Action, "网络锁定", $"已解除有线网口软隔离并还原跃点：{entry.AdapterName}");
            return saved;
        }
        logger.Write(LogSeverity.Warning, "网络锁定", $"未能完整解除有线网口软隔离，已保留恢复记录：{entry.AdapterName}", result.Details);
        return false;
    }

    public async Task ReconcileFirewallAsync(AppConfig config, bool campusConnected, bool paused,
        CancellationToken token, Func<bool>? canLock = null)
    {
        if (!EnsureLoaded())
            return;

        await CleanLegacyFirewallEntriesAsync(token).ConfigureAwait(false);

        var settings = config.PreemptiveLock;
        if (!settings.Enabled || !settings.LockVpnOutboundOnCampus || !campusConnected)
        {
            _firewallManualUnlockSuppressed = false;
            _wfpIssues.Clear();
            ClearAppWfp();
            return;
        }
        if (paused)
        {
            ClearAppWfp();
            return;
        }

        var desired = VpnExecutablePathPolicy.Normalize(settings.KnownVpnExecutablePaths)
            .ToDictionary(NetshNetworkLockExecutor.FirewallRuleName, StringComparer.Ordinal);
        foreach (var entry in _wfp.Entries.Where(e =>
            _firewallManualUnlockSuppressed || !desired.ContainsKey(e.RuleName)).ToArray())
        {
            if (_wfp.Remove(entry.ExecutablePath))
                logger.Write(LogSeverity.Action, "网络锁定", $"已解除 WFP 出站阻断：{entry.ExecutablePath}");
        }

        foreach (var (ruleName, path) in desired)
        {
            if (_firewallManualUnlockSuppressed || !(canLock?.Invoke() ?? true))
                break;
            if (_wfp.Entries.Any(e => string.Equals(e.ExecutablePath, path, StringComparison.OrdinalIgnoreCase)))
                continue;
            var result = _wfp.Add(path, ruleName);
            if (result.Outcome == WfpBlockOutcome.Applied)
            {
                _wfpIssues.Remove(path);
                logger.Write(LogSeverity.Action, "网络锁定", $"已施加 WFP 出站阻断：{path}");
            }
            else if (_wfpIssues.Add(path))
            {
                // 缺失文件只记录一次，不影响其余有效路径。
                logger.Write(LogSeverity.Warning, "网络锁定",
                    result.Outcome == WfpBlockOutcome.SkippedMissingFile
                        ? $"已跳过不存在的 VPN 文件：{path}" : $"无法施加 WFP 出站阻断：{path}", result.Details);
            }
        }
    }

    public async Task<OperationResult> UnlockAllAsync(PreemptiveLockSettings settings, VpnDetectionState vpn,
        CancellationToken token, bool campusConnected = false)
    {
        _manualUnlockSuppressed = settings.Enabled && IsVpnTrigger(settings, vpn);
        _firewallManualUnlockSuppressed = campusConnected;
        _manualWiredIsolationRequested = false;
        return await RestoreAsync(vpn, token).ConfigureAwait(false);
    }

    public Task<OperationResult> StopAsync(CancellationToken token) => RestoreAsync(VpnDetectionState.Off, token);

    private async Task<OperationResult> RestoreAsync(VpnDetectionState vpn, CancellationToken token)
    {
        if (!EnsureLoaded())
            return OperationResult.Fail("无法读取网络锁定账本，请使用离线急救脚本。", store.EmergencyScriptPath);

        _manualWiredIsolationRequested = false;
        _isolationRetryBackoff.Clear();
        _unlockRetryBackoff.Clear();
        var success = ClearAppWfp();
        var hadIsolation = _ledger.WiredIsolationEntries.Length != 0 || _wfp.IsolatedInterfaces.Count != 0;
        foreach (var entry in _ledger.WiredIsolationEntries.ToArray())
            success &= await UnlockIsolationAsync(entry, token).ConfigureAwait(false);
        _wfp.ClearInterfaceIsolations();
        if (hadIsolation && vpn != VpnDetectionState.Active)
            RestoreProxyAfterWiredUnlock();

        success &= await UnlockFirewallEntriesAsync(_ledger.FirewallEntries, token).ConfigureAwait(false);
        success &= await UnlockEntriesAsync(_ledger.Wifi, _ledger.Wired, token).ConfigureAwait(false);
        return success
            ? OperationResult.Ok("已解除全部网络锁定。")
            : OperationResult.Fail("部分网络锁定未解除，请查看日志或使用离线急救脚本。", store.EmergencyScriptPath);
    }

    public PreemptiveLockStatus GetStatus(AppConfig config, VpnDetectionState vpn, bool paused, bool campusConnected = false)
    {
        var (_, skipped) = SelectSsids(config);
        var settings = config.PreemptiveLock;
        var isolatedEntries = _ledger.WiredIsolationEntries
            .Where(e => e.Applied && Guid.TryParse(e.AdapterId, out var id) && _wfp.IsolatedInterfaces.Any(i => i.AdapterId == id))
            .ToArray();
        var pendingIsolations = _ledger.WiredIsolationEntries.Any(e => !e.Applied);
        var legacyWired = _ledger.Wired;
        var forward = legacyWired.Length != 0 || _ledger.Wifi.Length != 0 || isolatedEntries.Length != 0 || pendingIsolations;
        // 旧版账本残留（待清理）与当前 WFP 内存规则合并展示，保持界面契约不变。
        var firewall = _ledger.FirewallEntries
            .Concat(_wfp.Entries.Select(e => new FirewallLockEntry(e.RuleName, e.ExecutablePath, true)
                { LockedAt = e.LockedAt }))
            .DistinctBy(e => e.ExecutablePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var hasEntries = forward || firewall.Length != 0;
        var wifiOrLegacyUncertain = (legacyWired.Length != 0 || _ledger.Wifi.Length != 0)
                && (_manualUnlockSuppressed || !IsVpnTrigger(settings, vpn) || legacyWired.Any(e => !e.Applied) || _ledger.Wifi.Any(e => !e.Applied));
        var isolationUncertain = pendingIsolations
            || (isolatedEntries.Length != 0 && !_manualWiredIsolationRequested && (_manualUnlockSuppressed || !IsVpnTrigger(settings, vpn) || !settings.Enabled));
        var firewallUncertain = firewall.Length != 0
            && (!campusConnected || !settings.LockVpnOutboundOnCampus || _firewallManualUnlockSuppressed || firewall.Any(e => !e.Applied));
        var uncertain = wifiOrLegacyUncertain || isolationUncertain || firewallUncertain;

        var summary = !_loaded ? "网络锁定账本尚未读取"
            : hasEntries ? uncertain || (!settings.Enabled && !_manualWiredIsolationRequested)
                ? "存在待确认或待恢复的网络锁定，请查看日志"
                : isolatedEntries.Length != 0 && _ledger.Wifi.Length != 0
                ? $"已软隔离 {isolatedEntries.Length} 个有线口，并锁定 {_ledger.Wifi.Length} 个校园 Wi-Fi"
                : isolatedEntries.Length != 0
                ? (_manualWiredIsolationRequested ? "已手动软隔离有线网 · 网页登录保持在线" : "有线网已软隔离 · 网页登录保持在线")
                : forward && firewall.Length != 0
                ? $"已锁定 {_ledger.Wifi.Length} 个 Wi-Fi、{firewall.Length} 个已知 VPN"
                : firewall.Length != 0 ? $"校园网在线 · 已禁止 {firewall.Length} 个已知 VPN 联网"
                : $"校园网已前置锁定（{_ledger.Wifi.Length} 个 Wi-Fi）"
            : _manualUnlockSuppressed || _firewallManualUnlockSuppressed ? "已手动解除本次锁定"
            : !settings.Enabled ? "未启用"
            : paused ? "监控已暂停"
            : IsVpnTrigger(settings, vpn) ? "VPN 运行中（当前没有网络锁定）"
            : "待命中（按校园网和 VPN 状态自动保护）";

        return new()
        {
            IsEnabled = settings.Enabled,
            ManualUnlockSuppressed = _manualUnlockSuppressed || _firewallManualUnlockSuppressed,
            LockedSsids = Array.AsReadOnly(_ledger.Wifi.Select(e => e.Ssid).ToArray()),
            LockedWiredAdapters = Array.AsReadOnly(legacyWired.Select(e => e.Adapter).ToArray()),
            LockedFirewallRules = Array.AsReadOnly(firewall.Select(e =>
                new LockedFirewallRuleInfo(e.RuleName, e.ExecutablePath, Path.GetFileName(e.ExecutablePath), e.LockedAt)
                    { Applied = e.Applied }).ToArray()),
            SkippedWildcardSsids = Array.AsReadOnly(skipped),
            EmergencyScriptPath = store.EmergencyScriptPath,
            IsolatedWiredAdapters = Array.AsReadOnly(isolatedEntries.Select(e =>
                new IsolatedWiredAdapterInfo(e.AdapterId, e.AdapterName, e.AdapterDescription, e.InterfaceIndex, e.IsManual, e.LockedAt)).ToArray()),
            IsManualWiredIsolationActive = _manualWiredIsolationRequested && isolatedEntries.Length > 0,
            WiredIsolationBannerText = isolatedEntries.Length > 0
                ? "有线网已软隔离 · 网页登录保持在线，流量已切至无线网络" : null,
            DisabledWiredAdapterNotice = _disabledWiredAdapterNotice,
            SummaryText = summary
        };
    }

    private static AdapterClassifier.WiredAdapter[] SelectTargetWiredAdapters(PreemptiveLockSettings settings,
        IReadOnlyList<AdapterClassifier.WiredAdapter> wired)
    {
        var enabled = wired.Where(w => w.AdminEnabled).ToArray();
        if (string.IsNullOrWhiteSpace(settings.SelectedWiredAdapterId) || enabled.Length <= 1)
            return enabled;
        var matched = enabled.Where(w => string.Equals(w.Id.ToString("D"), settings.SelectedWiredAdapterId, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matched.Length != 0 ? matched : enabled;
    }

    private void UpdateDisabledWiredNotice(IReadOnlyList<AdapterClassifier.WiredAdapter> wired)
    {
        var disabled = wired.FirstOrDefault(w => !w.AdminEnabled);
        _disabledWiredAdapterNotice = disabled is null
            ? null
            : $"检测到有线网卡「{disabled.Name}」在 Windows 中已被手动禁用。无需手动禁用网卡，启用后交由本软件软隔离即可保持校园网网页登录不断线。";
    }

    private void RestoreProxyAfterWiredUnlock()
    {
        try
        {
            if (restoreSystemProxy is not null)
                restoreSystemProxy();
            else
                executor.RestoreSystemProxyIfNeeded();
        }
        catch (Exception ex)
        {
            logger.Write(LogSeverity.Warning, "系统代理", "解除有线软隔离后刷新系统代理失败。", ex.Message);
        }
    }

    private static (HashSet<string> Exact, string[] Skipped) SelectSsids(AppConfig config)
    {
        var exact = new HashSet<string>(StringComparer.Ordinal);
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        if (config.PreemptiveLock.LockWifiEnabled && config.SpecialNetwork.Enabled)
            foreach (var ssid in config.SpecialNetwork.Rules.Where(rule => rule.Enabled).SelectMany(rule => rule.Ssids))
            {
                if (!NetworkLockTarget.IsValid(ssid))
                    continue;
                var name = ssid.Trim();
                (name.IndexOfAny(['*', '?']) >= 0 ? skipped : exact).Add(name);
            }
        return (exact, skipped.ToArray());
    }

    private bool EnsureLoaded()
    {
        if (_loaded)
            return true;
        try
        {
            _ledger = store.Load();
            _loaded = true;
            _scriptDirty = true;
            RefreshScript();
            if (_ledger.HasEntries)
                logger.Write(LogSeverity.Info, "网络锁定", "已读取上次运行的锁定账本，将按当前网络和 VPN 状态恢复或接管。");
            return true;
        }
        catch (Exception ex) when (NetworkLockLedgerStore.IsStorageError(ex))
        {
            logger.Write(LogSeverity.Error, "网络锁定", "无法读取账本，已停止新增锁定。", ex.Message);
            return false;
        }
    }

    private bool PrepareLock(NetworkLockLedger next)
    {
        var before = _ledger;
        if (!SaveLedger(next))
            return false;
        if (RefreshScript())
            return true;
        // 脚本写入失败时不发出锁定命令。
        SaveLedger(before);
        RefreshScript();
        return false;
    }

    private bool FinishLock(LockCommandResult result, string target, NetworkLockLedger applied, NetworkLockLedger rolledBack)
    {
        if (result.Outcome == LockCommandOutcome.Succeeded)
        {
            if (!SaveLedger(applied))
                _ledger = applied; // 写前账本仍留在磁盘；同一次运行立即展示已生效的锁。
            RefreshScript();
            logger.Write(LogSeverity.Action, "网络锁定", $"已事前锁定：{target}");
            return true;
        }
        if (result.Outcome == LockCommandOutcome.Failed)
            SaveLedger(rolledBack);
        RefreshScript();
        logger.Write(LogSeverity.Warning, "网络锁定", $"未能确认锁定：{target}", result.Details);
        return false;
    }

    private async Task<bool> UnlockEntriesAsync(IEnumerable<WifiLockEntry> wifi, IEnumerable<WiredLockEntry> wired, CancellationToken token)
    {
        bool success = true;
        try
        {
            foreach (var entry in wired.ToArray())
                success &= await UnlockWiredAsync(entry, token).ConfigureAwait(false);
            foreach (var entry in wifi.ToArray())
            {
                var result = await executor.SetWifiBlockAsync(entry.Ssid, false, token).ConfigureAwait(false);
                if (!UnlockSucceeded(result, entry.Ssid))
                {
                    success = false;
                    continue;
                }
                success &= SaveLedger(_ledger with { Wifi = _ledger.Wifi.Where(e => e != entry).ToArray() });
            }
        }
        finally
        {
            success &= RefreshScript();
        }
        return success;
    }

    private async Task<bool> UnlockWiredAsync(WiredLockEntry entry, CancellationToken token)
    {
        var result = await executor.SetWiredEnabledAsync(entry.Adapter, true, token).ConfigureAwait(false);
        if (!UnlockSucceeded(result, entry.Adapter.Name))
            return false;
        var saved = SaveLedger(_ledger with { Wired = _ledger.Wired.Where(e => e != entry).ToArray() });
        RefreshScript();
        return saved;
    }

    // 一次性清理旧版本遗留的 admin=disabled 有线网卡记录；成功后自动恢复并移除账本项。
    private async Task CleanLegacyWiredEntriesAsync(CancellationToken token)
    {
        if (_ledger.Wired.Length != 0)
            await UnlockEntriesAsync(Array.Empty<WifiLockEntry>(), _ledger.Wired, token).ConfigureAwait(false);
    }

    // 一次性清理旧版本遗留的 netsh 防火墙规则；成功后从账本和急救脚本中移除。
    private async Task CleanLegacyFirewallEntriesAsync(CancellationToken token)
    {
        if (_ledger.FirewallEntries.Length != 0)
            await UnlockFirewallEntriesAsync(_ledger.FirewallEntries, token).ConfigureAwait(false);
    }

    private async Task<bool> UnlockFirewallEntriesAsync(IEnumerable<FirewallLockEntry> entries, CancellationToken token)
    {
        var success = true;
        try
        {
            foreach (var entry in entries.ToArray())
            {
                var result = await executor.SetFirewallBlockAsync(entry.RuleName, entry.ExecutablePath, false, token).ConfigureAwait(false);
                if (UnlockSucceeded(result, entry.ExecutablePath))
                    success &= SaveLedger(_ledger with { Firewall = _ledger.FirewallEntries.Where(e => e != entry).ToArray() });
                else
                    success = false;
            }
        }
        finally
        {
            success &= RefreshScript();
        }
        return success;
    }

    private bool ClearAppWfp()
    {
        try
        {
            var had = _wfp.Entries.Count != 0;
            _wfp.ClearAppBlocks();
            if (had)
                logger.Write(LogSeverity.Action, "网络锁定", "已解除全部 WFP 出站阻断。");
            return true;
        }
        catch (Exception ex)
        {
            logger.Write(LogSeverity.Warning, "网络锁定", "无法完整清理 WFP 出站阻断。", ex.Message);
            return false;
        }
    }

    private bool UnlockSucceeded(LockCommandResult result, string target)
    {
        if (result.Outcome == LockCommandOutcome.Succeeded)
        {
            logger.Write(LogSeverity.Action, "网络锁定", $"已解除锁定：{target}");
            return true;
        }
        logger.Write(LogSeverity.Warning, "网络锁定", $"未能解除锁定，已保留账本：{target}", result.Details);
        return false;
    }

    private bool SaveLedger(NetworkLockLedger ledger)
    {
        try
        {
            store.SaveLedger(ledger);
            _ledger = ledger;
            _scriptDirty = true;
            return true;
        }
        catch (Exception ex) when (NetworkLockLedgerStore.IsStorageError(ex))
        {
            logger.Write(LogSeverity.Error, "网络锁定", "无法保存锁定账本。", ex.Message);
            return false;
        }
    }

    private bool RefreshScript()
    {
        if (!_scriptDirty)
            return true;
        try
        {
            store.SaveScript(_ledger);
            _scriptDirty = false;
            return true;
        }
        catch (Exception ex) when (NetworkLockLedgerStore.IsStorageError(ex))
        {
            logger.Write(LogSeverity.Error, "网络锁定", "无法更新离线急救脚本。", ex.Message);
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { _wfp.ClearAllAndClose(); }
        finally { _wfp.Dispose(); }
    }
}
