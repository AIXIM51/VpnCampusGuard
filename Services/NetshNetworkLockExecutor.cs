using System.IO;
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
}

internal sealed class NetshNetworkLockExecutor : INetworkLockExecutor
{
    private static readonly string NetshPath = Path.Combine(Environment.SystemDirectory, "netsh.exe");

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
