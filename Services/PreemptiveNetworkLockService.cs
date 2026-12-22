using System.IO;
using System.Net.NetworkInformation;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Native;

namespace VpnCampusGuard.Services;

// 所有变更在 GuardCoordinator.Session.Serial 内执行。账本记录也包括结果不确定但仍需恢复的操作。
// 连校园网时的 VPN 出站阻断使用 WFP 动态会话：规则只存在于内核内存，进程退出或崩溃时由系统自动销毁，
// 因此不写入账本与急救脚本；账本中的 Firewall 条目仅用于一次性清理旧版本遗留的 netsh 规则。
internal sealed class PreemptiveNetworkLockService(NetworkLockLedgerStore store, INetworkLockExecutor executor,
    GuardLogger logger, IWfpOutboundBlocker? wfp = null) : IDisposable
{
    internal const string LinkDownMessage = "VPN 运行中检测到有线网断开，为防误插校园网已锁定网口";

    private NetworkLockLedger _ledger = NetworkLockLedger.Empty;
    private readonly HashSet<Guid> _armedForLinkDown = [];
    private readonly HashSet<Guid> _keepVpnUnlockedAdapterIds = [];
    private readonly HashSet<string> _wfpIssues = new(StringComparer.OrdinalIgnoreCase);
    private readonly IWfpOutboundBlocker _wfp = wfp ?? new WfpNative();
    private bool _loaded, _manualUnlockSuppressed, _hidePending;
    private bool _firewallManualUnlockSuppressed;
    private bool _scriptDirty;
    private bool _disposed;

    public static bool IsVpnTrigger(PreemptiveLockSettings settings, VpnDetectionState state) =>
        state == VpnDetectionState.Active || (settings.LockOnVpnStandby && state == VpnDetectionState.Standby);

    public void ConfigurationChanged()
    {
        _manualUnlockSuppressed = false;
        _firewallManualUnlockSuppressed = false;
        _hidePending = false;
    }

    public async Task ReconcileAsync(AppConfig config, VpnDetectionState vpn, bool paused,
        IReadOnlyList<AdapterClassifier.WiredAdapter> wired, IReadOnlySet<Guid> linkDownEvents,
        Action onLinkLock, CancellationToken token, Func<bool>? canLock = null)
    {
        if (!EnsureLoaded())
            return;

        await CleanLegacyFirewallEntriesAsync(token).ConfigureAwait(false);

        var settings = config.PreemptiveLock;
        var trigger = settings.Enabled && IsVpnTrigger(settings, vpn);
        if (!trigger)
        {
            _manualUnlockSuppressed = _hidePending = false;
            _keepVpnUnlockedAdapterIds.Clear();
            _armedForLinkDown.Clear();
            await UnlockEntriesAsync(_ledger.Wifi, _ledger.Wired, token).ConfigureAwait(false);
            return;
        }

        var (desiredSsids, _) = SelectSsids(config);
        var desiredWired = settings.LockWiredEnabled
            ? settings.ManagedWiredAdapters.Where(a =>
                AdapterClassifier.IsEligibleWired(a.Id, a.Name, a.Description, config.VpnDetection))
                .Select(a => Guid.Parse(a.Id)).ToHashSet()
            : [];
        var observed = wired.ToDictionary(a => a.Id);
        _armedForLinkDown.IntersectWith(desiredWired);
        _keepVpnUnlockedAdapterIds.IntersectWith(desiredWired);

        var obsoleteWired = _ledger.Wired.Where(entry =>
        {
            var id = Guid.Parse(entry.Adapter.Id);
            return _manualUnlockSuppressed || !desiredWired.Contains(id)
                || (!entry.Applied && observed.TryGetValue(id, out var row) && row.IsActive
                    && entry.Adapter.Reason != WiredLockReason.WiredLinkDownDuringVpn);
        }).ToArray();
        var obsoleteWifi = _ledger.Wifi.Where(entry => _manualUnlockSuppressed || !desiredSsids.Contains(entry.Ssid)).ToArray();
        bool MayLock() => !paused && !_manualUnlockSuppressed && (canLock?.Invoke() ?? true);

        // 先处理已布防接口的断线，其他恢复、Wi-Fi 过滤和探测都在其后。
        if (MayLock())
        {
            foreach (var row in wired.Where(row => _armedForLinkDown.Contains(row.Id)
                && (!row.IsUp || linkDownEvents.Contains(row.Id))))
            {
                if (!MayLock())
                    break;
                if (row.AdminEnabled && await LockWiredAsync(row, WiredLockReason.WiredLinkDownDuringVpn, token).ConfigureAwait(false))
                {
                    _armedForLinkDown.Remove(row.Id);
                    onLinkLock();
                }
                else if (!row.AdminEnabled)
                    _armedForLinkDown.Remove(row.Id);
            }

            // 若上次禁用成功但程序在确认前中断，保守接管恢复记录并展示待确认。
            foreach (var entry in _ledger.Wired.Where(e => !e.Applied && e.Adapter.Reason == WiredLockReason.WiredLinkDownDuringVpn
                         && desiredWired.Contains(Guid.Parse(e.Adapter.Id))).ToArray())
            {
                if (!MayLock())
                    break;
                if (observed.TryGetValue(Guid.Parse(entry.Adapter.Id), out var row)
                    && (!row.AdminEnabled || !row.IsUp)
                    && await LockWiredAsync(row, entry.Adapter.Reason, token).ConfigureAwait(false))
                    onLinkLock();
            }
        }

        await UnlockEntriesAsync(obsoleteWifi, obsoleteWired, token).ConfigureAwait(false);
        if (!MayLock())
            return;

        foreach (var row in wired.Where(a => desiredWired.Contains(a.Id)))
        {
            if (!MayLock())
                break;
            if (_keepVpnUnlockedAdapterIds.Contains(row.Id))
            {
                if (row.IsUp)
                {
                    _keepVpnUnlockedAdapterIds.Remove(row.Id);
                    _armedForLinkDown.Add(row.Id);
                }
                continue;
            }
            if (row.IsActive)
                _armedForLinkDown.Add(row.Id);
            else if (row.AdminEnabled && (!row.IsUp || row.IpStateKnown) && !_armedForLinkDown.Contains(row.Id))
                await LockWiredAsync(row, WiredLockReason.PreemptiveWiredIdle, token).ConfigureAwait(false);
            else if (!row.AdminEnabled && _ledger.Wired.Any(e => !e.Applied
                && Guid.Parse(e.Adapter.Id) == row.Id && e.Adapter.Reason == WiredLockReason.PreemptiveWiredIdle))
                await LockWiredAsync(row, WiredLockReason.PreemptiveWiredIdle, token).ConfigureAwait(false);
        }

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
            ClearWfp();
            return;
        }
        if (paused)
        {
            ClearWfp();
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
        _hidePending = true;
        _armedForLinkDown.Clear();
        _keepVpnUnlockedAdapterIds.Clear();
        return await RestoreAsync(token).ConfigureAwait(false);
    }

    public Task<OperationResult> StopAsync(CancellationToken token) => RestoreAsync(token);

    private async Task<OperationResult> RestoreAsync(CancellationToken token)
    {
        if (!EnsureLoaded())
            return OperationResult.Fail("无法读取网络锁定账本，请使用离线急救脚本。", store.EmergencyScriptPath);
        var success = ClearWfp();
        success &= await UnlockFirewallEntriesAsync(_ledger.FirewallEntries, token).ConfigureAwait(false);
        success &= await UnlockEntriesAsync(_ledger.Wifi, _ledger.Wired, token).ConfigureAwait(false);
        return success
            ? OperationResult.Ok("已解除全部网络锁定。")
            : OperationResult.Fail("部分网络锁定未解除，请查看日志或使用离线急救脚本。", store.EmergencyScriptPath);
    }

    public async Task<OperationResult> ResolveWiredLinkDownAsync(string adapterId, Func<CancellationToken, Task<OperationResult>>? closeVpn,
        CancellationToken token)
    {
        var pending = PendingLinkDown();
        if (pending is null || !string.Equals(pending.Adapter.Id, adapterId, StringComparison.OrdinalIgnoreCase))
            return OperationResult.Fail("该网口已无需确认，请查看当前状态。");
        var closed = closeVpn is null ? null : await closeVpn(token).ConfigureAwait(false);
        if (!await UnlockWiredAsync(pending, token).ConfigureAwait(false))
            return OperationResult.Fail("未能恢复有线网口，已保留恢复记录。", pending.Adapter.Name);

        // 即使 VPN 关闭失败，也尊重用户此次明确要求启用网口的操作。
        var id = Guid.Parse(pending.Adapter.Id);
        _armedForLinkDown.Remove(id);
        _keepVpnUnlockedAdapterIds.Add(id);
        return closed is { Success: false } ? OperationResult.Fail("网口已解锁，但 VPN 关闭或代理清理未完全完成。", closed.Details)
            : OperationResult.Ok(closeVpn is null ? "网口已解锁，VPN 保持运行。" : "已清理代理并解锁网口。", closed?.Details);
    }

    public PreemptiveLockStatus GetStatus(AppConfig config, VpnDetectionState vpn, bool paused, bool campusConnected = false)
    {
        var pending = PendingLinkDown()?.Adapter;
        var (_, skipped) = SelectSsids(config);
        var settings = config.PreemptiveLock;
        var forward = _ledger.Wired.Length != 0 || _ledger.Wifi.Length != 0;
        // 旧版账本残留（待清理）与当前 WFP 内存规则合并展示，保持界面契约不变。
        var firewall = _ledger.FirewallEntries
            .Concat(_wfp.Entries.Select(e => new FirewallLockEntry(e.RuleName, e.ExecutablePath, true)
                { LockedAt = e.LockedAt }))
            .DistinctBy(e => e.ExecutablePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var hasEntries = forward || firewall.Length != 0;
        var uncertain = forward && (_manualUnlockSuppressed || !IsVpnTrigger(settings, vpn)
                || _ledger.Wired.Any(e => !e.Applied) || _ledger.Wifi.Any(e => !e.Applied))
            || firewall.Length != 0 && (!campusConnected || !settings.LockVpnOutboundOnCampus
                || _firewallManualUnlockSuppressed || firewall.Any(e => !e.Applied));
        var summary = !_loaded ? "网络锁定账本尚未读取"
            : pending is not null ? "有线网已断开并锁定网口，请确认操作"
            : hasEntries ? uncertain || !settings.Enabled
                ? "存在待确认或待恢复的网络锁定，请查看日志"
                : forward && firewall.Length != 0
                ? $"已锁定 {_ledger.Wifi.Length} 个 Wi-Fi、{_ledger.Wired.Length} 个有线口、{firewall.Length} 个已知 VPN"
                : firewall.Length != 0 ? $"校园网在线 · 已禁止 {firewall.Length} 个已知 VPN 联网"
                : $"校园网已前置锁定（{_ledger.Wifi.Length} 个 Wi-Fi、{_ledger.Wired.Length} 个有线口）"
            : _manualUnlockSuppressed || _firewallManualUnlockSuppressed ? "已手动解除本次锁定"
            : !settings.Enabled ? "未启用"
            : paused ? "监控已暂停"
            : IsVpnTrigger(settings, vpn) ? "VPN 运行中（当前没有网络锁定）"
            : "待命中（按校园网和 VPN 状态自动锁定）";
        return new()
        {
            IsEnabled = settings.Enabled, ManualUnlockSuppressed = _manualUnlockSuppressed || _firewallManualUnlockSuppressed,
            LockedSsids = Array.AsReadOnly(_ledger.Wifi.Select(e => e.Ssid).ToArray()),
            LockedWiredAdapters = Array.AsReadOnly(_ledger.Wired.Select(e => e.Adapter).ToArray()),
            LockedFirewallRules = Array.AsReadOnly(firewall.Select(e =>
                new LockedFirewallRuleInfo(e.RuleName, e.ExecutablePath, Path.GetFileName(e.ExecutablePath), e.LockedAt)
                    { Applied = e.Applied }).ToArray()),
            SkippedWildcardSsids = Array.AsReadOnly(skipped), EmergencyScriptPath = store.EmergencyScriptPath,
            WiredLinkDownAdapterId = pending?.Id, WiredLinkDownAdapterName = pending?.Name,
            WiredLinkDownMessage = pending is null ? null : LinkDownMessage, SummaryText = summary
        };
    }

    private WiredLockEntry? PendingLinkDown() => _hidePending ? null : _ledger.Wired.FirstOrDefault(
        entry => entry.Applied && entry.Adapter.Reason == WiredLockReason.WiredLinkDownDuringVpn);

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

    private async Task<bool> LockWiredAsync(AdapterClassifier.WiredAdapter row, WiredLockReason reason, CancellationToken token)
    {
        var existing = _ledger.Wired.FirstOrDefault(e => Guid.Parse(e.Adapter.Id) == row.Id);
        if (existing is { Applied: true })
            return existing.Adapter.Reason == reason;
        // 如 Windows 已改名，先保存新别名，离线脚本才能恢复正确的网口。
        var entry = new WiredLockEntry(new(row.Id.ToString("D"), row.Name, row.Description, reason,
            existing?.Adapter.LockedAt ?? DateTimeOffset.Now));
        var next = _ledger with { Wired = [.. _ledger.Wired.Where(e => e != existing), entry] };
        if (!PrepareLock(next))
            return false;
        var result = await executor.SetWiredEnabledAsync(entry.Adapter, false, token).ConfigureAwait(false);
        return FinishLock(result, row.Name,
            next with { Wired = next.Wired.Select(e => e == entry ? e with { Applied = true } : e).ToArray() },
            next with { Wired = next.Wired.Where(e => e != entry).ToArray() });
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
            foreach (var entry in wired)
                success &= await UnlockWiredAsync(entry, token).ConfigureAwait(false);
            foreach (var entry in wifi)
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

    private bool ClearWfp()
    {
        try
        {
            var had = _wfp.Entries.Count != 0;
            _wfp.ClearAndClose();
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
        try { _wfp.ClearAndClose(); }
        finally { _wfp.Dispose(); }
    }
}
