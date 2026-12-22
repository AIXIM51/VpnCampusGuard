namespace VpnCampusGuard.Contracts;

public static class OnboardingPolicy
{
    public static bool HasValidSpecialNetworkRule(AppConfig config) => config.SpecialNetwork.Rules.Any(r =>
        r.Enabled && (HasText(r.Ssids) || HasText(r.CidrSubnets) || HasText(r.DefaultGateways)
            || HasText(r.DnsSuffixes) || !string.IsNullOrWhiteSpace(r.IntranetProbeTarget)));

    public static bool ShouldAutoShowOnboarding(AppConfig config, bool startMinimized) =>
        !config.HasCompletedOnboarding && !HasValidSpecialNetworkRule(config) && !startMinimized;

    private static bool HasText(IEnumerable<string>? values) => values?.Any(v => !string.IsNullOrWhiteSpace(v)) == true;
}
