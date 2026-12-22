using System.ComponentModel;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using VpnCampusGuard.Contracts;

namespace VpnCampusGuard.Services;

internal sealed class AutoStartTaskService
{
    private const string TaskName = "VpnCampusGuard_AutoStart";
    private const int TimeoutMs = 5000;
    private const string StartupArguments = "--autostart --minimized";
    private static readonly XNamespace TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    internal sealed record QueryResult(bool? Exists, string Details = "", bool Enabled = false,
        bool PathMatches = false, bool ArgumentsMatch = false, bool RecoveryMatches = false, XDocument? Definition = null)
    {
        public bool NeedsRepair => Exists == true && !(PathMatches && ArgumentsMatch && RecoveryMatches);

        public string StatusText => Exists switch
        {
            null => "无法查询计划任务，请查看日志。",
            false => "未开启 · 计划任务不存在",
            _ => $"{(Enabled ? "已开启" : "未开启 · 任务已禁用")} · " +
                $"{(PathMatches ? "路径已同步" : "路径未同步")}" +
                (ArgumentsMatch && RecoveryMatches ? "" : " · 启动参数或故障恢复设置待更新")
        };
    }

    public async Task<QueryResult> QueryAsync(CancellationToken token)
    {
        var result = await RunAsync(["/Query", "/TN", TaskName, "/XML"], token).ConfigureAwait(false);
        if (!result.Success)
            return new(IsMissing(result) ? false : null, result.Details);

        try
        {
            var ns = TaskNamespace;
            var definition = XDocument.Parse(result.Output.Trim().TrimStart('\uFEFF').TrimStart());
            var task = definition.Root;
            if (task?.Name != ns + "Task")
                return new(null, "计划任务 XML 缺少 Task 根元素。");
            var settings = task.Element(ns + "Settings");
            var logon = task.Element(ns + "Triggers")?.Elements(ns + "LogonTrigger");
            bool enabled = IsEnabled(settings?.Element(ns + "Enabled")) &&
                logon?.Any(trigger => IsEnabled(trigger.Element(ns + "Enabled"))) == true;
            var actions = task.Element(ns + "Actions")?.Elements().ToArray();
            var exec = actions?.Length == 1 && actions[0].Name == ns + "Exec" ? actions[0] : null;
            var command = NormalizePath((string?)exec?.Element(ns + "Command"));
            var current = NormalizePath(Environment.ProcessPath);
            var args = ((string?)exec?.Element(ns + "Arguments") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(value => value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value).ToArray();
            var restart = settings?.Element(ns + "RestartOnFailure");
            return new(true, Enabled: enabled,
                PathMatches: current is not null && string.Equals(command, current, StringComparison.OrdinalIgnoreCase),
                ArgumentsMatch: args.Length == 2 && args.Contains("--autostart", StringComparer.OrdinalIgnoreCase) &&
                    args.Contains("--minimized", StringComparer.OrdinalIgnoreCase),
                RecoveryMatches: (string?)restart?.Element(ns + "Interval") == "PT1M"
                    && (string?)restart?.Element(ns + "Count") == "3",
                Definition: definition);
        }
        catch (XmlException ex) { return new(null, ex.Message); }
    }

    private static bool IsEnabled(XElement? node) => node?.Value.Trim() is not ("false" or "0");

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            var unquoted = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"').Trim());
            return Path.IsPathFullyQualified(unquoted) ? Path.GetFullPath(unquoted) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    public async Task<OperationResult> SetEnabledAsync(bool enabled, CancellationToken token)
    {
        if (!enabled)
        {
            var deleted = await RunAsync(["/Delete", "/TN", TaskName, "/F"], token).ConfigureAwait(false);
            if (deleted.Success || IsMissing(deleted))
                return OperationResult.Ok("已关闭计划任务自启。");
            var queried = await QueryAsync(token).ConfigureAwait(false);
            return queried.Exists == false ? OperationResult.Ok("计划任务已不存在。")
                : OperationResult.Fail("无法关闭计划任务自启。", deleted.Details);
        }

        return await RegisterAsync(taskEnabled: true, token).ConfigureAwait(false);
    }

    public async Task<OperationResult> RegisterAsync(bool taskEnabled, CancellationToken token)
    {
        var executable = Environment.ProcessPath;
        var directory = Path.GetDirectoryName(executable);
        if (string.IsNullOrWhiteSpace(executable) || string.IsNullOrWhiteSpace(directory))
            return OperationResult.Fail("无法确定当前程序的路径。");

        try
        {
            token.ThrowIfCancellationRequested();
            using var identity = WindowsIdentity.GetCurrent();
            var user = string.IsNullOrWhiteSpace(identity.Name) ? Environment.UserName : identity.Name;
            return await RegisterDefinitionAsync(CreateTaskDefinition(user, executable, directory, taskEnabled), token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return OperationResult.Fail("无法获取当前任务用户。", ex.Message);
        }
    }

    public async Task<OperationResult> RegisterDefinitionAsync(XDocument definition, CancellationToken token)
    {
        var file = Path.Combine(Path.GetTempPath(), $"VpnCampusGuard-task-{Guid.NewGuid():N}.xml");
        try
        {
            token.ThrowIfCancellationRequested();
            using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Indent = true, Encoding = Encoding.Unicode }))
                definition.Save(writer);
            var created = await RunAsync(["/Create", "/TN", TaskName, "/XML", file, "/F"], token).ConfigureAwait(false);
            return created.Success ? OperationResult.Ok("已开启计划任务自启。")
                : OperationResult.Fail("无法注册计划任务自启。", created.Details);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or XmlException)
        {
            return OperationResult.Fail("无法创建计划任务配置。", ex.Message);
        }
        finally
        {
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
    }

    private static XDocument CreateTaskDefinition(string user, string executable, string directory, bool enabled)
    {
        var ns = TaskNamespace;
        return new XDocument(new XElement(ns + "Task", new XAttribute("version", "1.2"),
            new XElement(ns + "Triggers", new XElement(ns + "LogonTrigger",
                new XElement(ns + "Enabled", true), new XElement(ns + "UserId", user))),
            new XElement(ns + "Principals", new XElement(ns + "Principal", new XAttribute("id", "Author"),
                new XElement(ns + "UserId", user), new XElement(ns + "LogonType", "InteractiveToken"),
                new XElement(ns + "RunLevel", "HighestAvailable"))),
            new XElement(ns + "Settings",
                new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(ns + "DisallowStartIfOnBatteries", false),
                new XElement(ns + "StopIfGoingOnBatteries", false),
                new XElement(ns + "Enabled", enabled),
                new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                new XElement(ns + "RestartOnFailure", new XElement(ns + "Interval", "PT1M"), new XElement(ns + "Count", 3))),
            new XElement(ns + "Actions", new XAttribute("Context", "Author"),
                new XElement(ns + "Exec", new XElement(ns + "Command", executable),
                    new XElement(ns + "Arguments", StartupArguments), new XElement(ns + "WorkingDirectory", directory)))));
    }

    private static Task<HiddenProcess.Result> RunAsync(string[] arguments, CancellationToken token) =>
        HiddenProcess.RunAsync(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), arguments, TimeoutMs, token);

    private static bool IsMissing(HiddenProcess.Result result)
    {
        if (result.ExitCode is null or 0)
            return false;
        var details = result.Details;
        var localized = new Win32Exception(2).Message.Trim().TrimEnd('.', '。');
        return (localized.Length != 0 && details.Contains(localized, StringComparison.OrdinalIgnoreCase))
            || details.Contains("The system cannot find the file specified", StringComparison.OrdinalIgnoreCase)
            || details.Contains("0x80070002", StringComparison.OrdinalIgnoreCase);
    }
}
