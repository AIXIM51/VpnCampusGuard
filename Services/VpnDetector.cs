using System.ComponentModel;
using System.Diagnostics;
using VpnCampusGuard.Contracts;

namespace VpnCampusGuard.Services;

internal sealed class VpnDetector(SystemProxyService proxy, AdapterClassifier classifier)
{
    private static readonly HashSet<string> SystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle", "System", "Registry", "Secure System", "Memory Compression", "smss", "csrss", "wininit", "winlogon",
        "services", "lsass", "lsaiso", "svchost", "conhost", "dwm", "fontdrvhost", "audiodg", "spoolsv", "Wudfhost",
        "sihost", "taskhostw", "RuntimeBroker", "explorer", "cmd", "powershell", "pwsh", "netsh", "msiexec",
        "taskmgr", "regedit", "rundll32", "dllhost", "SearchHost", "StartMenuExperienceHost", "ShellExperienceHost"
    };

    internal sealed record ProcessMatch(DetectedProcessInfo Info, DateTime? StartedAtUtc);
    internal sealed record Detection(VpnStatus Status, IReadOnlyList<ProcessMatch> Processes);

    public Detection Detect(AppConfig config, IReadOnlyList<AdapterClassifier.Adapter> adapters, CancellationToken token)
    {
        var detection = config.VpnDetection;
        var proxyStatus = new SystemProxyStatus();
        if (detection.DetectSystemProxy)
            proxy.TryReadStatus(out proxyStatus);
        var virtualAdapters = detection.DetectVirtualAdapters
            ? classifier.GetActiveVpnAdapters(adapters) : Array.Empty<VirtualAdapterStatus>();
        var processes = detection.DetectProcesses ? FindMatches(detection, token) : Array.Empty<ProcessMatch>();
        var triggers = new List<string>();
        if (proxyStatus.IsEnabled)
            triggers.Add("系统代理");
        triggers.AddRange(virtualAdapters.Select(a => $"VPN 网卡：{a.Name}"));
        var triggeredProcesses = config.VpnDetectionMode == VpnDetectionMode.ProcessPresenceTriggers
            ? processes : processes.Where(p => p.Info.ForceTriggerByProcess);
        triggers.AddRange(triggeredProcesses.Select(p => $"进程：{p.Info.ProcessName}").Distinct(StringComparer.OrdinalIgnoreCase));

        var state = triggers.Count != 0 ? VpnDetectionState.Active
            : processes.Count != 0 && config.VpnDetectionMode == VpnDetectionMode.TrafficTakeoverOnly
                ? VpnDetectionState.Standby : VpnDetectionState.Off;
        return new(new VpnStatus
        {
            State = state,
            SummaryText = state switch
            {
                VpnDetectionState.Active => $"已开启（{string.Join("、", triggers)}）",
                VpnDetectionState.Standby => "待机（监控进程正在运行）",
                _ => "未开启"
            },
            ActiveTriggers = triggers.AsReadOnly(), SystemProxy = proxyStatus, ActiveVpnAdapters = virtualAdapters,
            MatchedProcesses = Array.AsReadOnly(processes.Select(p => p.Info).ToArray())
        }, processes);
    }

    private static IReadOnlyList<ProcessMatch> FindMatches(VpnDetectionConfig config, CancellationToken token)
    {
        var rules = Rules(config);
        if (rules.Length == 0)
            return Array.Empty<ProcessMatch>();

        var matches = new List<ProcessMatch>();
        Enumerate((process, name) =>
        {
            VpnProcessRule? first = null;
            VpnProcessRule? forced = null;
            foreach (var (rule, pattern) in rules)
            {
                if (!TextPattern.IsMatch(name, pattern))
                    continue;
                first ??= rule;
                if (rule.ForceTriggerByProcess)
                {
                    forced = rule;
                    break;
                }
            }
            if ((forced ?? first) is not { } match)
                return;

            DateTime? startTime = null;
            try { startTime = process.StartTime.ToUniversalTime(); }
            catch (Exception ex) when (IsProcessError(ex)) { }
            matches.Add(new(new DetectedProcessInfo
            {
                Pid = process.Id, ProcessName = name, ExecutablePath = TryReadText(() => process.MainModule?.FileName),
                MatchedPattern = match.Pattern, ForceTriggerByProcess = forced is not null
            }, startTime));
        }, token);
        return matches;
    }

    public IReadOnlyList<RunningProcessCandidate> GetRunningProcessCandidates(VpnDetectionConfig config, bool distinguishExecutablePaths = false)
    {
        var names = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
        var rules = Rules(config);
        Enumerate((process, name) =>
        {
            if (IsSystemProcess(name))
                return;
            var path = distinguishExecutablePaths ? TryReadText(() => process.MainModule?.FileName) : null;
            var key = distinguishExecutablePaths ? name + "\0" + path : name;
            if (!names.TryGetValue(key, out var candidate))
                names.Add(key, candidate = new Candidate(name));
            candidate.Count++;
            candidate.Title ??= TryReadText(() => process.MainWindowTitle);
            candidate.Path ??= distinguishExecutablePaths ? path : TryReadText(() => process.MainModule?.FileName);
        }, CancellationToken.None);
        return names.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(c => new RunningProcessCandidate
        {
            ProcessName = c.Name, InstanceCount = c.Count, SampleWindowTitle = c.Title, ExecutablePath = c.Path,
            AlreadyMonitored = rules.Any(r => TextPattern.IsMatch(c.Name, r.Pattern))
        }).ToArray();
    }

    private static (VpnProcessRule Rule, string Pattern)[] Rules(VpnDetectionConfig config) => config.ProcessRules
        .Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.Pattern)).Select(r => (r, NormalizeName(r.Pattern)))
        .Where(r => r.Item2.Length != 0).ToArray();

    private static void Enumerate(Action<Process, string> visitor, CancellationToken token)
    {
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch (Exception ex) when (IsProcessError(ex)) { return; }
        try
        {
            foreach (var process in processes)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (process.Id != Environment.ProcessId)
                        visitor(process, NormalizeName(process.ProcessName));
                }
                catch (Exception ex) when (IsProcessError(ex)) { }
            }
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }

    private static string? TryReadText(Func<string?> getter)
    {
        try { return getter() is { } value && !string.IsNullOrWhiteSpace(value) ? value : null; }
        catch (Exception ex) when (IsProcessError(ex)) { return null; }
    }

    internal static string NormalizeName(string name)
    {
        name = name.Trim();
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    internal static bool IsSystemProcess(string name) => SystemProcesses.Contains(name);

    internal static bool IsProcessError(Exception ex) => ex is Win32Exception or InvalidOperationException
        or NotSupportedException or ArgumentException or UnauthorizedAccessException or System.Security.SecurityException;

    private sealed class Candidate(string name)
    {
        public string Name { get; } = name;
        public int Count;
        public string? Title, Path;
    }
}
