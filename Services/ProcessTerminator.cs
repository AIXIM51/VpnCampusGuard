using System.Diagnostics;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Native;

namespace VpnCampusGuard.Services;

internal sealed class ProcessTerminator(GuardLogger logger)
{
    private readonly string _selfName = GetSelfName();

    internal sealed record Result(IReadOnlyList<string> Terminated, IReadOnlyList<string> Failed);

    public Result Terminate(IReadOnlyList<VpnDetector.ProcessMatch> matches, CancellationToken token, Func<bool>? canContinue = null)
    {
        var terminated = new List<string>();
        var failed = new List<string>();
        if (matches.Count == 0)
            return new(terminated.AsReadOnly(), failed.AsReadOnly());
        token.ThrowIfCancellationRequested();
        if (!ProcessTreeNative.TryGetProtectedTrees(_selfName, out var protectedTrees, out var treeError))
        {
            failed.Add($"无法安全确认进程树：{treeError}");
            logger.Write(LogSeverity.Warning, "进程", "无法安全确认进程树，未结束 VPN 进程。", treeError);
            return new(terminated.AsReadOnly(), failed.AsReadOnly());
        }
        foreach (var match in matches.DistinctBy(p => p.Info.Pid))
        {
            token.ThrowIfCancellationRequested();
            if (canContinue is not null && !canContinue())
                break;
            var info = match.Info;
            var label = $"{info.ProcessName} (PID {info.Pid})";
            try
            {
                if (info.Pid == Environment.ProcessId || SameName(info.ProcessName, _selfName)
                    || protectedTrees.Contains((uint)info.Pid) || VpnDetector.IsSystemProcess(info.ProcessName))
                {
                    failed.Add($"{label}：受保护进程。");
                    continue;
                }

                using var process = Process.GetProcessById(info.Pid);
                // 保持目标的进程句柄打开，避免身份核验后 PID 被重新分配。
                _ = process.SafeHandle;
                var name = VpnDetector.NormalizeName(process.ProcessName);
                if (process.Id == Environment.ProcessId || SameName(name, _selfName) || VpnDetector.IsSystemProcess(name)
                    || !SameName(name, info.ProcessName))
                {
                    failed.Add($"{label}：无法确认进程仍是扫描时命中的实例。");
                    continue;
                }

                if (match.StartedAtUtc is { } started)
                {
                    try
                    {
                        if (process.StartTime.ToUniversalTime() != started)
                        {
                            failed.Add($"{label}：无法确认进程仍是扫描时命中的实例。");
                            continue;
                        }
                    }
                    catch (Exception ex) when (VpnDetector.IsProcessError(ex))
                    {
                        // 启动时间不可读时，保留已通过的身份核验，交由 Kill 处理权限或退出错误。
                    }
                }

                if (canContinue is not null && !canContinue())
                    break;
                process.Kill(entireProcessTree: true);
                if (process.WaitForExit(1000))
                    terminated.Add(label);
                else
                    failed.Add($"{label}：等待退出超时。");
            }
            catch (Exception ex) when (VpnDetector.IsProcessError(ex) || ex is AggregateException)
            {
                failed.Add($"{label}：{ex.Message}");
            }
        }

        if (terminated.Count != 0)
            logger.Write(LogSeverity.Action, "进程", "已结束命中的 VPN 进程。", string.Join("；", terminated));
        if (failed.Count != 0)
            logger.Write(LogSeverity.Warning, "进程", "部分 VPN 进程未结束。", string.Join("；", failed));
        return new(terminated.AsReadOnly(), failed.AsReadOnly());
    }

    private static bool SameName(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string GetSelfName()
    {
        using var current = Process.GetCurrentProcess();
        return VpnDetector.NormalizeName(current.ProcessName);
    }
}
