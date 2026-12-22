using System.Globalization;
using System.IO;
using System.Text;
using VpnCampusGuard.Contracts;

namespace VpnCampusGuard.Services;

internal sealed class GuardLogger(AppPaths paths)
{
    private const int Capacity = 500;
    private readonly object _sync = new();
    private readonly Queue<GuardLogEntry> _entries = new(Capacity);
    private long _sequence;

    public GuardLogger(string logsDirectory)
        : this(new AppPaths(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(logsDirectory))!) ?? AppPaths.Current.UserProfileDirectory, AppPaths.Current.ExecutableDirectory))
    {
    }

    public event EventHandler<GuardLogEntry>? LogAdded;

    public void Write(LogSeverity severity, string category, string message, string? details = null)
    {
        GuardLogEntry entry;
        lock (_sync)
            entry = Append(severity, category, message, details);
        Publish(entry);
    }

    public IReadOnlyList<GuardLogEntry> GetRecentLogs(int maxCount)
    {
        lock (_sync)
            return Array.AsReadOnly(_entries.Skip(_entries.Count - Math.Clamp(maxCount, 0, _entries.Count)).ToArray());
    }

    public void ClearLogs()
    {
        GuardLogEntry entry;
        lock (_sync)
        {
            _entries.Clear();
            entry = Append(LogSeverity.Info, "日志", "日志已清空", null);
        }
        Publish(entry);
    }

    private GuardLogEntry Append(LogSeverity severity, string category, string message, string? details)
    {
        var entry = new GuardLogEntry
        {
            Sequence = Interlocked.Increment(ref _sequence), Timestamp = DateTimeOffset.Now,
            Severity = severity, Category = category, Message = message, Details = details
        };
        if (_entries.Count == Capacity)
            _entries.Dequeue();
        _entries.Enqueue(entry);

        try
        {
            paths.EnsureDirectories();
            var suffix = string.IsNullOrWhiteSpace(details) ? string.Empty : $" | {OneLine(details)}";
            File.AppendAllText(paths.GetDailyLogFilePath(entry.Timestamp),
                $"{entry.Timestamp:O} [{entry.Sequence}] [{severity}] [{OneLine(category)}] {OneLine(message)}{suffix}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return entry;
    }

    private void Publish(GuardLogEntry entry)
    {
        if (LogAdded is not { } handlers)
            return;
        foreach (EventHandler<GuardLogEntry> handler in handlers.GetInvocationList())
        {
            try { handler(this, entry); }
            catch (Exception) { }
        }
    }

    private static string OneLine(string value) => value.Replace("\r", "\\r").Replace("\n", "\\n");
}
