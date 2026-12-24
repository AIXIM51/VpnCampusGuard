using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VpnCampusGuard.Contracts;

namespace VpnCampusGuard.Services;

internal sealed record WifiLockEntry(string Ssid, bool Applied = false);
internal sealed record WiredLockEntry(LockedWiredAdapterInfo Adapter, bool Applied = false);
internal sealed record FirewallLockEntry(string RuleName, string ExecutablePath, bool Applied = false)
{
    public DateTimeOffset LockedAt { get; init; }
}

internal sealed record WiredIsolationLockEntry(
    string AdapterId, string AdapterName, string AdapterDescription, uint InterfaceIndex, ulong InterfaceLuid,
    bool V4Present, bool V4AutomaticMetric, uint V4Metric, bool V6Present, bool V6AutomaticMetric, uint V6Metric,
    bool IsManual, DateTimeOffset LockedAt, bool Applied = false);

internal sealed record NetworkLockLedger(WifiLockEntry[] Wifi, WiredLockEntry[] Wired, FirewallLockEntry[]? Firewall = null,
    WiredIsolationLockEntry[]? WiredIsolations = null)
{
    public static NetworkLockLedger Empty { get; } = new([], []);
    [JsonIgnore]
    public FirewallLockEntry[] FirewallEntries => Firewall ?? [];
    [JsonIgnore]
    public WiredIsolationLockEntry[] WiredIsolationEntries => WiredIsolations ?? [];
    public bool HasEntries => Wifi.Length != 0 || Wired.Length != 0 || FirewallEntries.Length != 0 || WiredIsolationEntries.Length != 0;
}

internal sealed class NetworkLockLedgerStore(AppPaths paths)
{
    public string EmergencyScriptPath => paths.EmergencyNetworkUnlockScriptPath;

    public NetworkLockLedger Load()
    {
        try
        {
            using var stream = File.OpenRead(paths.NetworkLockLedgerPath);
            var ledger = JsonSerializer.Deserialize<NetworkLockLedger>(stream, AppConfig.JsonOptions);
            if (ledger?.Wifi is null || ledger.Wired is null
                || ledger.Wifi.Any(e => e is null || !NetworkLockTarget.IsValid(e.Ssid) || e.Ssid.IndexOfAny(['*', '?']) >= 0)
                || ledger.Wired.Any(e => e?.Adapter is not { } a || !Guid.TryParse(a.Id, out var id) || id == Guid.Empty
                    || !NetworkLockTarget.IsValid(a.Name) || !Enum.IsDefined(a.Reason))
                || ledger.Wifi.DistinctBy(e => e.Ssid, StringComparer.Ordinal).Count() != ledger.Wifi.Length
                || ledger.Wired.DistinctBy(e => Guid.Parse(e.Adapter.Id)).Count() != ledger.Wired.Length
                || ledger.FirewallEntries.Any(e => e is null || !NetshNetworkLockExecutor.IsFirewallRuleName(e.RuleName)
                    || VpnExecutablePathPolicy.TryNormalize(e.ExecutablePath) is not { } path
                    || e.RuleName != NetshNetworkLockExecutor.FirewallRuleName(path))
                || ledger.FirewallEntries.DistinctBy(e => e.RuleName, StringComparer.OrdinalIgnoreCase).Count() != ledger.FirewallEntries.Length
                || ledger.WiredIsolationEntries.Any(e => e is null || !Guid.TryParse(e.AdapterId, out var id) || id == Guid.Empty
                    || !NetworkLockTarget.IsValid(e.AdapterName) || e.InterfaceIndex == 0 || e.InterfaceLuid == 0
                    || (!e.V4Present && !e.V6Present))
                || ledger.WiredIsolationEntries.DistinctBy(e => e.AdapterId, StringComparer.OrdinalIgnoreCase).Count() != ledger.WiredIsolationEntries.Length)
                throw new JsonException("网络锁定账本格式无效，已保留原文件和急救脚本。");
            return ledger;
        }
        catch (FileNotFoundException) { return NetworkLockLedger.Empty; }
        catch (DirectoryNotFoundException) { return NetworkLockLedger.Empty; }
    }

    public void SaveLedger(NetworkLockLedger ledger) => WriteAtomic(paths.NetworkLockLedgerPath,
        JsonSerializer.SerializeToUtf8Bytes(ledger, AppConfig.JsonOptions));

    public void SaveScript(NetworkLockLedger ledger) =>
        WriteAtomic(EmergencyScriptPath, new UTF8Encoding(false, true).GetBytes(BuildScript(ledger)));

    internal static bool IsStorageError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or System.Security.SecurityException or JsonException or EncoderFallbackException;

    private void WriteAtomic(string destination, byte[] bytes)
    {
        Directory.CreateDirectory(paths.DataDirectory);
        var temp = Path.Combine(paths.DataDirectory, $".network-lock-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, destination, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (IsStorageError(ex)) { }
        }
    }

    internal static string BuildScript(NetworkLockLedger ledger)
    {
        var lines = new List<string>
        {
            "@echo off", "chcp 65001 >nul", "setlocal EnableExtensions DisableDelayedExpansion",
            "\"%SystemRoot%\\System32\\net.exe\" session >nul 2>&1",
            "if errorlevel 1 (", "  echo 请右键单击此脚本，选择“以管理员身份运行”。",
            "  pause", "  exit /b 1", ")"
        };

        if (ledger.HasEntries)
        {
            lines.Add("set \"VCG_FAILED=0\"");
            foreach (var entry in ledger.Wired)
                AppendCommand("interface set interface name=", entry.Adapter.Name, " admin=enabled", entry.Adapter.Id);
            foreach (var entry in ledger.WiredIsolationEntries)
            {
                if (entry.V4Present)
                    AppendMetricCommand("ipv4", entry.InterfaceIndex,
                        entry.V4AutomaticMetric || entry.V4Metric == 0 || entry.V4Metric >= 9999 ? "automatic" : entry.V4Metric.ToString());
                if (entry.V6Present)
                    AppendMetricCommand("ipv6", entry.InterfaceIndex,
                        entry.V6AutomaticMetric || entry.V6Metric == 0 || entry.V6Metric >= 9999 ? "automatic" : entry.V6Metric.ToString());
            }
            if (ledger.WiredIsolationEntries.Length != 0)
                AppendCheckedCommand("", "\"%SystemRoot%\\System32\\ipconfig.exe\" /flushdns", false);
            foreach (var entry in ledger.Wifi)
                AppendCommand("wlan delete filter permission=block ssid=", entry.Ssid, " networktype=infrastructure");
            foreach (var entry in ledger.FirewallEntries)
                AppendCommand("advfirewall firewall delete rule name=", entry.RuleName, "");
            lines.Add("if \"%VCG_FAILED%\"==\"1\" (");
            lines.Add("  echo 有命令未成功，请查看上方结果。若目标已解除，可忽略对应提示。");
            lines.Add("  pause");
            lines.Add("  exit /b 1");
            lines.Add(")");
            lines.Add("echo 已执行网络锁定解除命令。");
        }
        else
            lines.Add("echo 当前无残留网络锁定。");
        lines.Add("pause");
        lines.Add("exit /b 0");
        return string.Join("\r\n", lines) + "\r\n";

        void AppendCommand(string prefix, string target, string suffix, string? adapterId = null)
        {
            const string netsh = "\"%SystemRoot%\\System32\\netsh.exe\" ";
            var argument = EncodeQuotedWindowsValue(target);
            // 内含引号时，在 cmd 解析元字符之后才插入参数，避免引号提前结束。
            if (adapterId is not null || target.Contains('"'))
            {
                bool delay = target.Contains('"');
                if (delay)
                    lines.Add("set VCG_TARGET=" + EscapeBatchAssignment(argument));
                var command = netsh + prefix + "\"" + (delay ? "!VCG_TARGET!" : argument.Replace("%", "%%")) + "\"" + suffix;
                if (adapterId is not null)
                {
                    // 防止旧接口别名被其他网卡复用。脚本保留账本原名，重命名后由应用按 GUID 恢复。
                    var key = NetshNetworkLockExecutor.ConnectionRegistryPath(Guid.Parse(adapterId));
                    lines.Add("set VCG_ALIAS=" + EscapeBatchAssignment(target));
                    lines.Add("\"%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoProfile -NonInteractive -Command "
                        + "\"if ((Get-ItemProperty -LiteralPath 'HKLM:\\" + key
                        + "' -Name Name -ErrorAction SilentlyContinue).Name -ieq $env:VCG_ALIAS) { exit 0 }; exit 1\"");
                    lines.Add("if errorlevel 1 (");
                    lines.Add("  echo 网口标识与账本不一致，请从应用按网卡标识恢复。");
                    lines.Add("  set \"VCG_FAILED=1\"");
                    lines.Add(") else (");
                    AppendCheckedCommand("  ", command, delay);
                    lines.Add(")");
                }
                else
                    AppendCheckedCommand("", command, delay);
            }
            else
                AppendCheckedCommand("", netsh + prefix + "\"" + argument.Replace("%", "%%") + "\"" + suffix, false);
        }

        void AppendCheckedCommand(string indent, string command, bool delay)
        {
            if (delay)
                lines.Add(indent + "setlocal EnableDelayedExpansion");
            lines.Add(indent + command);
            lines.Add(indent + (delay
                ? "if errorlevel 1 (endlocal & set \"VCG_FAILED=1\") else endlocal"
                : "if errorlevel 1 set \"VCG_FAILED=1\""));
        }

        void AppendMetricCommand(string family, uint index, string metric)
        {
            var command = $"\"%SystemRoot%\\System32\\netsh.exe\" interface {family} set interface interface={index} metric={metric}";
            AppendCheckedCommand("", command, false);
        }
    }

    private static string EscapeBatchAssignment(string value)
    {
        var escaped = new StringBuilder();
        foreach (var c in value)
        {
            if (c == '%')
                escaped.Append('%');
            else if (c is '^' or '&' or '|' or '<' or '>' or '(' or ')' or '"')
                escaped.Append('^');
            escaped.Append(c);
        }
        return escaped.ToString();
    }

    private static string EncodeQuotedWindowsValue(string value)
    {
        var escaped = new StringBuilder();
        var slashes = 0;
        foreach (var c in value)
        {
            if (c == '\\')
            {
                slashes++;
                continue;
            }
            escaped.Append('\\', c == '"' ? 2 * slashes + 1 : slashes).Append(c);
            slashes = 0;
        }
        return escaped.Append('\\', 2 * slashes).ToString();
    }
}
