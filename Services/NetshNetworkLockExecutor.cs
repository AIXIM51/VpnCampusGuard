using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Native;

namespace VpnCampusGuard.Services;

internal enum LockCommandOutcome { Succeeded, Failed, Unknown }
internal sealed record LockCommandResult(LockCommandOutcome Outcome, string? Details = null)
{
    public static LockCommandResult Ok { get; } = new(LockCommandOutcome.Succeeded);
}

internal interface INetworkLockExecutor
{
    Task<LockCommandResult> SetWifiBlockAsync(string ssid, bool blocked, CancellationToken token);
    Task<LockCommandResult> SetWiredEnabledAsync(LockedWiredAdapterInfo adapter, bool enabled, CancellationToken token);
    Task<LockCommandResult> SetFirewallBlockAsync(string ruleName, string executablePath, bool blocked, CancellationToken token);
    (bool HasV4, bool V4Auto, uint V4Metric, bool HasV6, bool V6Auto, uint V6Metric) ReadInterfaceMetric(ulong luid, uint interfaceIndex)
        => (false, false, 0, false, false, 0);
    Task<LockCommandResult> SetInterfaceMetricAsync(uint interfaceIndex, ulong luid, bool hasV4, bool v4Auto, uint v4Metric,
        bool hasV6, bool v6Auto, uint v6Metric, CancellationToken token) => Task.FromResult(LockCommandResult.Ok);
    bool FlushDnsCache() => true;
    void RestoreSystemProxyIfNeeded() { }
}

internal sealed class NetshNetworkLockExecutor : INetworkLockExecutor
{
    private static readonly string NetshPath = Path.Combine(Environment.SystemDirectory, "netsh.exe");
    private const string FirewallRulePrefix = "VpnCampusGuard_BlockVpn_";

    internal static string FirewallRuleName(string normalizedPath) => FirewallRulePrefix +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedPath.ToLowerInvariant())))[..16].ToLowerInvariant();

    internal static bool IsFirewallRuleName(string? name) => name is not null
        && name.StartsWith(FirewallRulePrefix, StringComparison.Ordinal)
        && name.Length == FirewallRulePrefix.Length + 16
        && name.Skip(FirewallRulePrefix.Length).All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public (bool HasV4, bool V4Auto, uint V4Metric, bool HasV6, bool V6Auto, uint V6Metric) ReadInterfaceMetric(ulong luid, uint interfaceIndex)
    {
        var v4 = IpHelperNative.TryGetInterfaceMetric(luid, 2, out var v4Auto, out var v4Metric);
        var v6 = IpHelperNative.TryGetInterfaceMetric(luid, 23, out var v6Auto, out var v6Metric);
        return (v4, v4Auto, v4Metric, v6, v6Auto, v6Metric);
    }

    public async Task<LockCommandResult> SetInterfaceMetricAsync(uint interfaceIndex, ulong luid, bool hasV4, bool v4Auto, uint v4Metric,
        bool hasV6, bool v6Auto, uint v6Metric, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (hasV4)
        {
            var (ok, detail) = await ApplyMetricAsync("ipv4", 2, interfaceIndex, luid, v4Auto, v4Metric, token).ConfigureAwait(false);
            if (!ok)
                return new(LockCommandOutcome.Failed, string.IsNullOrWhiteSpace(detail) ? "无法设置或校验 IPv4 接口跃点。" : $"无法设置或校验 IPv4 接口跃点：{detail}");
        }
        if (hasV6)
        {
            var (ok, detail) = await ApplyMetricAsync("ipv6", 23, interfaceIndex, luid, v6Auto, v6Metric, token).ConfigureAwait(false);
            if (!ok)
                return new(LockCommandOutcome.Failed, string.IsNullOrWhiteSpace(detail) ? "无法设置或校验 IPv6 接口跃点。" : $"无法设置或校验 IPv6 接口跃点：{detail}");
        }
        return LockCommandResult.Ok;
    }

    private static async Task<(bool Success, string? Detail)> ApplyMetricAsync(string familyName, ushort family, uint interfaceIndex, ulong luid,
        bool automatic, uint metric, CancellationToken token)
    {
        if (IpHelperNative.TrySetInterfaceMetric(luid, family, automatic, metric, out var nativeError))
            return (true, null);
        if (interfaceIndex == 0)
            return (false, nativeError);
        var metricArg = automatic || metric == 0 ? "metric=automatic" : $"metric={metric}";
        var run = await HiddenProcess.RunAsync(NetshPath,
            ["interface", familyName, "set", "interface", $"interface={interfaceIndex}", metricArg], 2500, token)
            .ConfigureAwait(false);
        if (!run.Success)
            return (false, $"{nativeError}; netsh: {run.Details}");
        if (!IpHelperNative.TryGetInterfaceMetric(luid, family, out var readAuto, out var readMetric))
            return (false, $"{nativeError}; netsh 后无法读回跃点");
        if (readAuto == automatic && (automatic || readMetric == metric))
            return (true, null);
        return (false, $"{nativeError}; netsh 后读回不匹配 (auto={readAuto}, metric={readMetric})");
    }

    public bool FlushDnsCache() => DnsNative.FlushResolverCache();

    public void RestoreSystemProxyIfNeeded()
    {
        try { WinInetNative.RefreshSystemProxy(); } catch { }
    }

    public async Task<LockCommandResult> SetFirewallBlockAsync(string ruleName, string executablePath, bool blocked, CancellationToken token)
    {
        if (!IsFirewallRuleName(ruleName))
            return new(LockCommandOutcome.Failed, "防火墙规则名称无效。");
        if (blocked)
        {
            var path = VpnExecutablePathPolicy.TryNormalize(executablePath);
            if (path is null || ruleName != FirewallRuleName(path))
                return new(LockCommandOutcome.Failed, "VPN 程序路径无效或属于受保护程序。");
            var show = await HiddenProcess.RunAsync(NetshPath,
                ["advfirewall", "firewall", "show", "rule", $"name={ruleName}"], 2500, token).ConfigureAwait(false);
            if (show.Success && !FirewallRuleMissing(show.Details))
                return LockCommandResult.Ok;
            if (show.ExitCode is null)
                return new(LockCommandOutcome.Unknown, show.Details);

            var add = await HiddenProcess.RunAsync(NetshPath,
                ["advfirewall", "firewall", "add", "rule", $"name={ruleName}", "dir=out", "action=block",
                    $"program={path}", "profile=any", "enable=yes"], 2500, token).ConfigureAwait(false);
            return add.Success ? LockCommandResult.Ok
                : new(add.ExitCode is null ? LockCommandOutcome.Unknown : LockCommandOutcome.Failed, add.Details);
        }

        var delete = await HiddenProcess.RunAsync(NetshPath,
            ["advfirewall", "firewall", "delete", "rule", $"name={ruleName}"], 2500, token).ConfigureAwait(false);
        return delete.Success || delete.ExitCode.HasValue && FirewallRuleMissing(delete.Details) ? LockCommandResult.Ok
            : new(delete.ExitCode is null ? LockCommandOutcome.Unknown : LockCommandOutcome.Failed, delete.Details);
    }

    private static bool FirewallRuleMissing(string text) =>
        ContainsAny(text, "No rules match", "没有与指定标准相匹配的规则", "没有与指定条件匹配的规则", "找不到");

    public async Task<LockCommandResult> SetWifiBlockAsync(string ssid, bool blocked, CancellationToken token)
    {
        var result = await HiddenProcess.RunAsync(NetshPath,
            ["wlan", blocked ? "add" : "delete", "filter", "permission=block", $"ssid={ssid}", "networktype=infrastructure"],
            2000, token).ConfigureAwait(false);
        return InterpretWifiResult(result, blocked);
    }

    internal static LockCommandResult InterpretWifiResult(HiddenProcess.Result result, bool blocked)
    {
        if (result.Success)
            return LockCommandResult.Ok;
        if (result.ExitCode is null)
            return new(LockCommandOutcome.Unknown, result.Details);
        var text = result.Details;
        if (blocked ? ContainsAny(text, "already exists", "already in the list", "已存在", "已在列表中")
            : ContainsAny(text, "filter does not exist", "filter doesn't exist", "filter was not found", "no such filter",
                "not present in the list", "not in the list", "筛选器不存在", "过滤器不存在", "找不到筛选器", "未找到筛选器", "找不到过滤器", "未找到过滤器")
                || (ContainsAny(text, "filter", "筛选器", "过滤器") && ContainsAny(text, "not found", "不存在", "不在列表")))
            return LockCommandResult.Ok;
        return new(LockCommandOutcome.Failed, text);
    }

    public async Task<LockCommandResult> SetWiredEnabledAsync(LockedWiredAdapterInfo adapter, bool enabled, CancellationToken token)
    {
        var id = Guid.Parse(adapter.Id);
        var hardware = IpHelperNative.GetHardwareEthernet();
        var current = hardware.FirstOrDefault(row => row.Id == id);
        if (current is not null && current.AdminEnabled == enabled)
            return LockCommandResult.Ok;

        var name = current?.Name ?? (enabled ? ReadRegisteredAlias(id) : null);
        if (!NetworkLockTarget.IsValid(name) || hardware.Any(row => row.Id != id
            && string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase)))
            return new(LockCommandOutcome.Failed, "无法按网卡 GUID 验证当前接口别名，已保留可恢复记录。");

        var result = await HiddenProcess.RunAsync(NetshPath,
            ["interface", "set", "interface", $"name={name}", enabled ? "admin=enabled" : "admin=disabled"], 2000, token)
            .ConfigureAwait(false);
        if (result.Success || (enabled && IpHelperNative.GetHardwareEthernet().Any(row => row.Id == id && row.AdminEnabled)))
            return LockCommandResult.Ok;
        return new(result.ExitCode is null ? LockCommandOutcome.Unknown : LockCommandOutcome.Failed, result.Details);
    }

    internal static string ConnectionRegistryPath(Guid id) =>
        @"SYSTEM\CurrentControlSet\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}\" + id.ToString("B") + @"\Connection";

    private static string? ReadRegisteredAlias(Guid id)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(ConnectionRegistryPath(id));
            return key?.GetValue("Name") as string;
        }
        catch (Exception ex) when (NetworkLockLedgerStore.IsStorageError(ex)) { return null; }
    }

    private static bool ContainsAny(string text, params string[] fragments) =>
        fragments.Any(fragment => text.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
