using VpnCampusGuard.Contracts;

namespace VpnCampusGuard.Services;

internal enum FullscreenNotificationState
{
    None = 0,
    Busy = 2,
    RunningD3DFullscreen = 3,
    PresentationMode = 4
}

internal readonly record struct AutoHideEnvironment(
    bool IsForegroundEligible = false,
    bool IsForegroundFullscreen = false,
    FullscreenNotificationState NotificationState = FullscreenNotificationState.None,
    string? ForegroundProcessName = null,
    string? ForegroundTitle = null,
    IntPtr ForegroundMonitor = default,
    IntPtr FloatingWindowMonitor = default,
    IReadOnlyCollection<string>? RunningProcessNames = null);

internal readonly record struct AutoHideDecision(
    bool IsHidden, bool IsFullscreenOrGame, string? MatchedApp, string? ReasonText);

internal static class AutoHideEvaluator
{
    public static AutoHideDecision Evaluate(AutoHideSettings settings, AutoHideEnvironment environment)
    {
        string foreground = environment.IsForegroundEligible
            ? AppConfig.NormalizeAutoHideProcessName(environment.ForegroundProcessName)
            : string.Empty;
        if (settings.EnableCustomBlockList)
        {
            foreach (var rule in settings.CustomBlockRules)
            {
                if (!rule.Enabled)
                    continue;

                var pattern = AppConfig.NormalizeAutoHideProcessName(rule.Pattern);
                string? match = rule.MatchMode switch
                {
                    AutoHideAppMatchMode.WhenForeground when TextPattern.IsMatch(foreground, pattern) => foreground,
                    AutoHideAppMatchMode.WhenRunning => FindRunningMatch(environment.RunningProcessNames, pattern),
                    _ => null
                };
                if (match is not null)
                {
                    var label = string.IsNullOrWhiteSpace(rule.DisplayName) ? match : rule.DisplayName.Trim();
                    return new(true, false, label, $"命中免打扰软件：{label}");
                }
            }
        }

        if (!settings.HideOnFullscreenOrGame || settings.ExcludedFullscreenProcesses.Any(
            pattern => TextPattern.IsMatch(foreground, AppConfig.NormalizeAutoHideProcessName(pattern))))
            return default;

        bool exclusiveOrPresentation = environment.NotificationState is
            FullscreenNotificationState.RunningD3DFullscreen or FullscreenNotificationState.PresentationMode;
        if (!(environment.IsForegroundEligible && environment.IsForegroundFullscreen)
            && !exclusiveOrPresentation && environment.NotificationState != FullscreenNotificationState.Busy)
            return default;

        if (settings.FullscreenScope == FullscreenHideScope.SameScreenAsFloatingWindow)
        {
            bool sameScreen = environment.FloatingWindowMonitor != IntPtr.Zero
                && environment.ForegroundMonitor == environment.FloatingWindowMonitor;
            if (!sameScreen && !(exclusiveOrPresentation && environment.ForegroundMonitor == IntPtr.Zero))
                return default;
        }

        var title = environment.IsForegroundEligible ? environment.ForegroundTitle?.Trim() : null;
        var appLabel = !string.IsNullOrEmpty(title) ? title : foreground;
        return string.IsNullOrEmpty(appLabel)
            ? new(true, true, null, "检测到全屏应用或游戏")
            : new(true, true, appLabel, $"检测到全屏软件：{appLabel}");
    }

    private static string? FindRunningMatch(IReadOnlyCollection<string>? names, string pattern)
    {
        if (names is not null && pattern.Length > 0)
            foreach (var name in names)
            {
                var normalized = AppConfig.NormalizeAutoHideProcessName(name);
                if (TextPattern.IsMatch(normalized, pattern))
                    return normalized;
            }
        return null;
    }

    public static bool ShouldShowFloatingWindow(bool userVisiblePreference, bool isAutoHidden,
        bool hasUrgentAlert, bool silenceUrgentAlertsDuringAutoHide) =>
        (hasUrgentAlert && (!isAutoHidden || !silenceUrgentAlertsDuringAutoHide))
        || (userVisiblePreference && !isAutoHidden);
}
