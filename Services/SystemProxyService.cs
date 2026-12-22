using System.IO;
using Microsoft.Win32;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Native;

namespace VpnCampusGuard.Services;

internal sealed class SystemProxyService(GuardLogger logger)
{
    internal const string InternetSettingsPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private string? _lastReadError;

    public bool TryReadStatus(out SystemProxyStatus status)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsPath);
            var enabled = ReadValue(key, "ProxyEnable") is int and 1;
            var server = ReadValue(key, "ProxyServer") as string;
            var pac = ReadValue(key, "AutoConfigURL") as string;
            status = new SystemProxyStatus
            {
                ProxyEnableFlag = enabled, ProxyServer = server, AutoConfigUrl = pac,
                ProxyOverride = ReadValue(key, "ProxyOverride") as string,
                IsEnabled = (enabled && !string.IsNullOrWhiteSpace(server)) || !string.IsNullOrWhiteSpace(pac)
            };
            Interlocked.Exchange(ref _lastReadError, null);
            return true;
        }
        catch (Exception ex) when (IsRegistryError(ex))
        {
            var old = Interlocked.Exchange(ref _lastReadError, ex.Message);
            if (old != ex.Message)
                logger.Write(LogSeverity.Warning, "系统代理", "无法读取系统代理。", ex.Message);
            status = new SystemProxyStatus();
            return false;
        }
    }

    public OperationResult ClearSystemProxy()
    {
        var details = new List<string>();
        var success = true;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(InternetSettingsPath, writable: true);
            if (key is null)
                throw new IOException("无法打开 Internet Settings 注册表项。");

            var enabled = ReadValue(key, "ProxyEnable");
            var server = ReadValue(key, "ProxyServer");
            var pac = ReadValue(key, "AutoConfigURL");
            details.Add($"原值：ProxyEnable={enabled ?? "(不存在)"}；ProxyServer={server ?? "(不存在)"}；AutoConfigURL={pac ?? "(不存在)"}");
            try
            {
                if (enabled is not (int and 0))
                    key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
            }
            catch (Exception ex) when (IsRegistryError(ex))
            {
                success = false;
                details.Add($"ProxyEnable：{ex.Message}");
            }
            try
            {
                if (pac is string { Length: > 0 })
                    key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);
            }
            catch (Exception ex) when (IsRegistryError(ex))
            {
                success = false;
                details.Add($"AutoConfigURL：{ex.Message}");
            }
        }
        catch (Exception ex) when (IsRegistryError(ex))
        {
            success = false;
            details.Add(ex.Message);
        }

        if (!WinInetNative.RefreshSystemProxy())
        {
            success = false;
            details.Add("WinINet 刷新调用失败。");
        }

        var text = string.Join(" | ", details);
        var message = success ? "已清理系统代理并通知 WinINet。" : "系统代理未能完整清理或刷新。";
        logger.Write(success ? LogSeverity.Action : LogSeverity.Warning, "系统代理", message, text);
        return success ? OperationResult.Ok(message, text) : OperationResult.Fail(message, text);
    }

    private static object? ReadValue(RegistryKey? key, string name) =>
        key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);

    private static bool IsRegistryError(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;
}
