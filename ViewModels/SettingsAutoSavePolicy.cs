namespace VpnCampusGuard.ViewModels;

internal enum AutoSaveTriggerMode
{
    None,
    Immediate,
    Debounced
}

internal static class SettingsAutoSavePolicy
{
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(400);
    public static readonly TimeSpan DefaultSavedHintDuration = TimeSpan.FromMilliseconds(2200);

    public static AutoSaveTriggerMode GetSpecialRulePropertyMode(string? propertyName) => propertyName switch
    {
        nameof(SpecialNetworkRuleEditor.Enabled) => AutoSaveTriggerMode.Immediate,
        nameof(SpecialNetworkRuleEditor.Name)
            or nameof(SpecialNetworkRuleEditor.SsidsText)
            or nameof(SpecialNetworkRuleEditor.CidrSubnetsText)
            or nameof(SpecialNetworkRuleEditor.DefaultGatewaysText)
            or nameof(SpecialNetworkRuleEditor.DnsSuffixesText)
            or nameof(SpecialNetworkRuleEditor.IntranetProbeTarget)
            or nameof(SpecialNetworkRuleEditor.ProbeTimeoutMs) => AutoSaveTriggerMode.Debounced,
        _ => AutoSaveTriggerMode.None
    };

    public static AutoSaveTriggerMode GetProcessRulePropertyMode(string? propertyName) => propertyName switch
    {
        nameof(VpnProcessRuleEditor.Enabled)
            or nameof(VpnProcessRuleEditor.ForceTriggerByProcess) => AutoSaveTriggerMode.Immediate,
        nameof(VpnProcessRuleEditor.Pattern)
            or nameof(VpnProcessRuleEditor.DisplayName) => AutoSaveTriggerMode.Debounced,
        _ => AutoSaveTriggerMode.None
    };

    public static AutoSaveTriggerMode GetAutoHideRulePropertyMode(string? propertyName) => propertyName switch
    {
        nameof(AutoHideAppRuleEditor.Enabled)
            or nameof(AutoHideAppRuleEditor.MatchMode) => AutoSaveTriggerMode.Immediate,
        nameof(AutoHideAppRuleEditor.Pattern)
            or nameof(AutoHideAppRuleEditor.DisplayName) => AutoSaveTriggerMode.Debounced,
        _ => AutoSaveTriggerMode.None
    };

    public static string BuildPrimaryCampusSummary(
        bool specialNetworkEnabled,
        IEnumerable<SpecialNetworkRuleEditor> rules)
    {
        var ssids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cidrs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var gateways = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dnsSuffixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var probes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in rules)
        {
            if (!rule.Enabled)
                continue;

            foreach (var token in MainWindowViewModel.SplitTokens(rule.SsidsText))
                ssids.Add(token);
            foreach (var token in MainWindowViewModel.SplitTokens(rule.CidrSubnetsText))
                cidrs.Add(token);
            foreach (var token in MainWindowViewModel.SplitTokens(rule.DefaultGatewaysText))
                gateways.Add(token);
            foreach (var token in MainWindowViewModel.SplitTokens(rule.DnsSuffixesText))
                dnsSuffixes.Add(token);

            var probe = rule.IntranetProbeTarget?.Trim();
            if (!string.IsNullOrEmpty(probe))
                probes.Add(probe);
        }

        var parts = new List<string>(5);
        if (ssids.Count > 0) parts.Add($"Wi-Fi 名称 {ssids.Count} 项");
        if (cidrs.Count > 0) parts.Add($"IP 网段 {cidrs.Count} 项");
        if (gateways.Count > 0) parts.Add($"默认网关 {gateways.Count} 项");
        if (dnsSuffixes.Count > 0) parts.Add($"DNS 后缀 {dnsSuffixes.Count} 项");
        if (probes.Count > 0) parts.Add($"内网探测 {probes.Count} 项");

        if (parts.Count == 0)
            return "尚未设置校园网特征，可点击上方按钮自动识别或直接填写学校 Wi-Fi 名称";

        var joined = string.Join(" · ", parts);
        return specialNetworkEnabled
            ? $"当前已生效识别条件：{joined}"
            : $"校园网识别已关闭（已配置：{joined}）";
    }
}
