using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using VpnCampusGuard.Contracts;

namespace VpnCampusGuard.Services;

internal sealed class CrashLogger(Func<(AppPaths Paths, GuardLogger Logger)> getLogs)
{
    private static readonly object Sync = new();

    public void Write(string source, object? error, bool terminating)
    {
        var time = DateTimeOffset.Now;
        var assembly = typeof(CrashLogger).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString();
        var details = error?.ToString() ?? "(null)";
        try
        {
            var (paths, logger) = getLogs();
            try
            {
                lock (Sync)
                {
                    paths.EnsureDirectories();
                    using var stream = new FileStream(paths.GetCrashLogFilePath(time), FileMode.Append,
                        FileAccess.Write, FileShare.Read);
                    var record = $"[{time:O}] Version={version} OS={RuntimeInformation.OSDescription} " +
                        $"PID={Environment.ProcessId} Source={source} Terminating={terminating}{Environment.NewLine}" +
                        $"{details}{Environment.NewLine}{Environment.NewLine}";
                    stream.Write(Encoding.UTF8.GetBytes(record));
                    stream.Flush(flushToDisk: true);
                }
            }
            finally
            {
                logger.Write(LogSeverity.Error, "崩溃", $"捕获未处理异常：{source}。", details);
            }
        }
        catch (Exception)
        {
            // 崩溃记录失败时避免从全局异常回调再次抛出。
        }
    }
}
