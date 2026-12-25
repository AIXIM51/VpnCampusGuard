using System.IO;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Services;

namespace VpnCampusGuard.ViewModels;

internal static class VpnRuleMergePolicy
{
    public sealed record MergeSummary(int AddedPaths, int AddedProcessRules, int UnavailablePaths, int RejectedPaths)
    {
        public bool HasChanges => AddedPaths > 0 || AddedProcessRules > 0;
    }

    public static string NormalizeProcessName(string? name) =>
        VpnDetector.NormalizeName(name ?? string.Empty);

    public static bool IsAllowedProcessName(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        return normalized.Length > 0
            && !normalized.Equals("VpnCampusGuard", StringComparison.OrdinalIgnoreCase)
            && !VpnDetector.IsSystemProcess(normalized);
    }

    public static bool IsCoveredByEnabledProcessRules(string? processName, IEnumerable<VpnProcessRule> rules)
    {
        var normalizedName = NormalizeProcessName(processName);
        if (normalizedName.Length == 0)
            return false;

        foreach (var rule in rules)
        {
            if (!rule.Enabled)
                continue;
            var normalizedPattern = NormalizeProcessName(rule.Pattern);
            if (normalizedPattern.Length > 0 && TextPattern.IsMatch(normalizedName, normalizedPattern))
                return true;
        }
        return false;
    }

    public static bool IsCoveredByEnabledProcessRules(string? processName, IEnumerable<VpnProcessRuleEditor> editors)
    {
        var normalizedName = NormalizeProcessName(processName);
        if (normalizedName.Length == 0)
            return false;

        foreach (var editor in editors)
        {
            if (!editor.Enabled)
                continue;
            var normalizedPattern = NormalizeProcessName(editor.Pattern);
            if (normalizedPattern.Length > 0 && TextPattern.IsMatch(normalizedName, normalizedPattern))
                return true;
        }
        return false;
    }

    public static MergeSummary MergeIntoEditors(
        IList<string> knownPaths,
        ISet<string> removedPaths,
        IList<VpnProcessRuleEditor> processRules,
        IEnumerable<RunningProcessCandidate> candidates)
    {
        int addedPaths = 0, addedRules = 0, unavailablePaths = 0, rejectedPaths = 0;

        foreach (var candidate in candidates)
        {
            if (candidate is null)
                continue;

            string? normalizedPath = null;
            if (string.IsNullOrWhiteSpace(candidate.ExecutablePath))
            {
                unavailablePaths++;
            }
            else
            {
                normalizedPath = VpnExecutablePathPolicy.TryNormalize(candidate.ExecutablePath);
                if (normalizedPath is null)
                {
                    rejectedPaths++;
                    continue;
                }

                if (!knownPaths.Contains(normalizedPath, StringComparer.OrdinalIgnoreCase))
                {
                    removedPaths.Remove(normalizedPath);
                    knownPaths.Add(normalizedPath);
                    addedPaths++;
                }
            }

            var rawProcName = !string.IsNullOrWhiteSpace(candidate.ProcessName)
                ? candidate.ProcessName
                : normalizedPath is not null ? Path.GetFileNameWithoutExtension(normalizedPath) : string.Empty;
            var procName = NormalizeProcessName(rawProcName);
            if (!IsAllowedProcessName(procName))
            {
                if (normalizedPath is null)
                    rejectedPaths++;
                continue;
            }

            if (!IsCoveredByEnabledProcessRules(procName, processRules))
            {
                var title = candidate.SampleWindowTitle?.Trim();
                processRules.Add(new VpnProcessRuleEditor
                {
                    Pattern = procName,
                    DisplayName = string.IsNullOrEmpty(title) ? procName : $"{procName} ({title})",
                    Enabled = true,
                    ForceTriggerByProcess = false,
                    IsBuiltIn = false
                });
                addedRules++;
            }
        }

        return new MergeSummary(addedPaths, addedRules, unavailablePaths, rejectedPaths);
    }

    public static MergeSummary MergeExecutablesIntoEditors(
        IList<string> knownPaths,
        ISet<string> removedPaths,
        IList<VpnProcessRuleEditor> processRules,
        IEnumerable<string?> paths)
    {
        int addedPaths = 0, addedRules = 0, unavailablePaths = 0, rejectedPaths = 0;

        foreach (var rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                unavailablePaths++;
                continue;
            }

            var normalizedPath = VpnExecutablePathPolicy.TryNormalize(rawPath);
            if (normalizedPath is null)
            {
                rejectedPaths++;
                continue;
            }

            if (!knownPaths.Contains(normalizedPath, StringComparer.OrdinalIgnoreCase))
            {
                removedPaths.Remove(normalizedPath);
                knownPaths.Add(normalizedPath);
                addedPaths++;
            }

            var procName = NormalizeProcessName(Path.GetFileNameWithoutExtension(normalizedPath));
            if (IsAllowedProcessName(procName) && !IsCoveredByEnabledProcessRules(procName, processRules))
            {
                processRules.Add(new VpnProcessRuleEditor
                {
                    Pattern = procName,
                    DisplayName = procName,
                    Enabled = true,
                    ForceTriggerByProcess = false,
                    IsBuiltIn = false
                });
                addedRules++;
            }
        }

        return new MergeSummary(addedPaths, addedRules, unavailablePaths, rejectedPaths);
    }

    public static MergeSummary MergeIntoConfig(AppConfig config, IEnumerable<RunningProcessCandidate> candidates)
    {
        int addedPaths = 0, addedRules = 0, unavailablePaths = 0, rejectedPaths = 0;
        var knownPaths = config.PreemptiveLock.KnownVpnExecutablePaths;
        var excludedPaths = config.PreemptiveLock.ExcludedVpnExecutablePaths;
        var processRules = config.VpnDetection.ProcessRules;

        foreach (var candidate in candidates)
        {
            if (candidate is null)
                continue;

            string? normalizedPath = null;
            if (string.IsNullOrWhiteSpace(candidate.ExecutablePath))
            {
                unavailablePaths++;
            }
            else
            {
                normalizedPath = VpnExecutablePathPolicy.TryNormalize(candidate.ExecutablePath);
                if (normalizedPath is null)
                {
                    rejectedPaths++;
                    continue;
                }

                excludedPaths.RemoveAll(p => string.Equals(p, normalizedPath, StringComparison.OrdinalIgnoreCase));
                if (!knownPaths.Contains(normalizedPath, StringComparer.OrdinalIgnoreCase))
                {
                    knownPaths.Add(normalizedPath);
                    addedPaths++;
                }
            }

            var rawProcName = !string.IsNullOrWhiteSpace(candidate.ProcessName)
                ? candidate.ProcessName
                : normalizedPath is not null ? Path.GetFileNameWithoutExtension(normalizedPath) : string.Empty;
            var procName = NormalizeProcessName(rawProcName);
            if (!IsAllowedProcessName(procName))
            {
                if (normalizedPath is null)
                    rejectedPaths++;
                continue;
            }

            if (!IsCoveredByEnabledProcessRules(procName, processRules))
            {
                var title = candidate.SampleWindowTitle?.Trim();
                processRules.Add(new VpnProcessRule
                {
                    Pattern = procName,
                    DisplayName = string.IsNullOrEmpty(title) ? procName : $"{procName} ({title})",
                    Enabled = true,
                    ForceTriggerByProcess = false,
                    IsBuiltIn = false
                });
                addedRules++;
            }
        }

        return new MergeSummary(addedPaths, addedRules, unavailablePaths, rejectedPaths);
    }

    public static string FormatStatusMessage(MergeSummary summary)
    {
        var messages = new List<string>();
        if (summary.AddedPaths > 0 && summary.AddedProcessRules > 0)
            messages.Add($"已记住 {summary.AddedPaths} 个 VPN 程序并同步补入 {summary.AddedProcessRules} 条进程监控规则。");
        else if (summary.AddedPaths > 0)
            messages.Add($"已记住 {summary.AddedPaths} 个 VPN 程序（进程监控规则已覆盖）。");
        else if (summary.AddedProcessRules > 0)
            messages.Add($"已补入 {summary.AddedProcessRules} 条进程监控规则。");

        if (summary.UnavailablePaths > 0)
            messages.Add($"有 {summary.UnavailablePaths} 个程序暂无法读取文件位置，已优先纳入进程检测；如需校园网禁联网，可手动选择其 .exe 文件。");
        if (summary.RejectedPaths > 0)
            messages.Add($"已跳过 {summary.RejectedPaths} 个系统程序、受保护程序或无效路径。");

        return messages.Count > 0 ? string.Join(" ", messages) : "所选 VPN 软件已在名单中。";
    }
}
