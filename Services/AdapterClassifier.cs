using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Native;

namespace VpnCampusGuard.Services;

internal sealed class AdapterClassifier
{
    private static readonly string[] IgnoredKeywords = [
        "VMware", "VMnet", "VirtualBox", "VBox", "vEthernet", "Hyper-V", "WSL", "Docker", "Bluetooth", "Loopback",
        "Npcap", "Teredo", "isatap", "6to4", "Microsoft Wi-Fi Direct Virtual", "KM-TEST", "Kernel Debug"
    ];

    private static readonly string[] VpnKeywords = [
        "wintun", "sing-box", "singbox", "mihomo", "clash", "meta", "tap-windows", "tap-win", "wireguard", "openvpn",
        "ppp", "utun", "tailscale", "zerotier", "nekoray", "nekobox", "hiddify", "v2ray", "xray", "shadowsocks",
        "nordlynx", "mullvad", "protonvpn", "anyconnect", "fortinet", "sangfor", "easyconnect", "globalprotect", "vpn"
    ];

    private static readonly string[] NonPhysicalMarkers = ["Virtual", "Miniport", "TAP", "Wintun"];

    internal sealed record Adapter(NetworkInterface Interface, IPInterfaceProperties? Properties,
        IReadOnlyList<UnicastIPAddressInformation> IPv4, bool BuiltInVpn, bool BuiltInIgnored,
        AdapterOverrideAction Override, bool IsPhysical, bool IsIgnored, string? VpnReason)
    {
        public bool IsUp => Interface.OperationalStatus == OperationalStatus.Up;
        public IReadOnlyList<string> Addresses => Array.AsReadOnly(IPv4.Select(x => x.Address.ToString()).Distinct().ToArray());
    }

    internal sealed record WiredAdapter(Guid Id, string Name, string Description, OperationalStatus Status,
        bool AdminEnabled, bool MediaDisconnected, bool HasUsableNetwork, bool IpStateKnown = true,
        ulong Luid = 0, uint Index = 0)
    {
        public bool IsUp => Status == OperationalStatus.Up && !MediaDisconnected;
        public bool IsActive => IsUp && HasUsableNetwork;
    }

    public IReadOnlyList<WiredAdapter> CaptureWired(VpnDetectionConfig config, IReadOnlyList<Adapter> adapters)
    {
        var ipAdapters = new Dictionary<Guid, Adapter>();
        foreach (var adapter in adapters)
            if (Guid.TryParse(adapter.Interface.Id, out var id))
                ipAdapters[id] = adapter;
        return IpHelperNative.GetHardwareEthernet()
            .Where(row => IsEligibleWired(row.Id.ToString("D"), row.Name, row.Description, config))
            .Select(row =>
            {
                ipAdapters.TryGetValue(row.Id, out var adapter);
                return new WiredAdapter(row.Id, row.Name, row.Description, row.Status, row.AdminEnabled,
                    row.MediaDisconnected, adapter?.IPv4.Count > 0 || HasGateway(adapter?.Properties),
                    adapter?.Properties is not null, row.Luid, row.Index);
            }).ToArray();
    }

    internal static bool IsEligibleWired(string id, string name, string description, VpnDetectionConfig config) =>
        NetworkLockTarget.IsValid(name)
        && FindOverride(id, name, description, config.AdapterOverrides) == AdapterOverrideAction.Auto
        && FindKeyword(IgnoredKeywords, name, description) is null
        && FindKeyword(VpnKeywords, name, description) is null
        && FindKeyword(config.ExtraIgnoredAdapterKeywords, name, description) is null
        && FindKeyword(config.ExtraVpnAdapterKeywords, name, description) is null
        && FindKeyword(NonPhysicalMarkers, name, description) is null
        && !HasWord(name, "tun") && !HasWord(description, "tun");

    private static bool HasGateway(IPInterfaceProperties? properties)
    {
        try
        {
            return properties?.GatewayAddresses.Any(g => IsUsableIPv4(g.Address)
                || (g.Address.AddressFamily == AddressFamily.InterNetworkV6 && !g.Address.Equals(IPAddress.IPv6Any)
                    && !IPAddress.IsLoopback(g.Address) && !g.Address.IsIPv6Multicast)) == true;
        }
        catch (NetworkInformationException) { return false; }
    }

    public IReadOnlyList<Adapter> Capture(VpnDetectionConfig config)
    {
        NetworkInterface[] interfaces;
        try { interfaces = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException) { return Array.Empty<Adapter>(); }
        return interfaces.Select(adapter => Classify(adapter, config)).ToArray();
    }

    public IReadOnlyList<NetworkAdapterInventoryItem> GetAllNetworkAdapters(VpnDetectionConfig config) => Capture(config)
        .Select(a => new NetworkAdapterInventoryItem
        {
            Id = a.Interface.Id, Name = a.Interface.Name, Description = a.Interface.Description,
            InterfaceType = a.Interface.NetworkInterfaceType.ToString(), OperationalStatus = a.Interface.OperationalStatus.ToString(),
            IPv4Addresses = a.Addresses, IsPhysical = a.IsPhysical, IsBuiltInVpnCandidate = a.BuiltInVpn,
            IsBuiltInIgnored = a.BuiltInIgnored, CurrentOverride = a.Override,
            EffectiveClassification = a.IsIgnored ? "忽略" : a.VpnReason is not null
                ? (a.IsUp && a.IPv4.Count != 0 ? "VPN（活动）" : "VPN（未活动）")
                : a.IsPhysical ? "物理网卡" : "其他网卡"
        }).OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    public IReadOnlyList<VirtualAdapterStatus> GetActiveVpnAdapters(IReadOnlyList<Adapter> adapters) => Array.AsReadOnly(adapters
        .Where(a => a.VpnReason is not null && a.IsUp && a.IPv4.Count != 0)
        .Select(a => new VirtualAdapterStatus
        {
            Id = a.Interface.Id, Name = a.Interface.Name, Description = a.Interface.Description,
            InterfaceType = a.Interface.NetworkInterfaceType.ToString(), IPv4Addresses = a.Addresses, MatchReason = a.VpnReason!
        }).ToArray());

    internal static bool IsUsableIPv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] is > 0 and < 224 and not 127 && !(bytes[0] == 169 && bytes[1] == 254);
    }

    private static Adapter Classify(NetworkInterface adapter, VpnDetectionConfig config)
    {
        var name = adapter.Name;
        var description = adapter.Description;
        var type = adapter.NetworkInterfaceType;
        var action = FindOverride(adapter.Id, name, description, config.AdapterOverrides);
        var builtInIgnored = FindKeyword(IgnoredKeywords, name, description) is not null;
        var builtInVpnKeyword = FindKeyword(VpnKeywords, name, description);
        var extraIgnored = FindKeyword(config.ExtraIgnoredAdapterKeywords, name, description);
        var extraVpn = FindKeyword(config.ExtraVpnAdapterKeywords, name, description);
        var bareTun = HasWord(name, "tun") || HasWord(description, "tun");
        var builtInPpp = type == NetworkInterfaceType.Ppp;
        var builtInVpn = builtInVpnKeyword is not null || builtInPpp || (bareTun && !Matches("WAN Miniport", name, description));

        var ignored = action == AdapterOverrideAction.Ignore
            || (action != AdapterOverrideAction.TreatAsVpn && (builtInIgnored || extraIgnored is not null));
        string? vpnReason = null;
        if (action == AdapterOverrideAction.TreatAsVpn)
            vpnReason = "用户标记为 VPN";
        else if (!ignored)
            vpnReason = builtInVpnKeyword ?? extraVpn ?? (builtInPpp ? "PPP 接口" : builtInVpn ? "TUN 接口" : null);

        var physical = adapter.OperationalStatus == OperationalStatus.Up && action == AdapterOverrideAction.Auto
            && !ignored && !builtInVpn && !bareTun && extraVpn is null
            && FindKeyword(NonPhysicalMarkers, name, description) is null
            && (type is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT
                or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.Ethernet3Megabit or NetworkInterfaceType.Wireless80211)
            && IpHelperNative.IsHardwareInterface(adapter.Id);

        IPInterfaceProperties? properties = null;
        IReadOnlyList<UnicastIPAddressInformation> ipv4 = Array.Empty<UnicastIPAddressInformation>();
        try
        {
            properties = adapter.GetIPProperties();
            ipv4 = properties.UnicastAddresses.Where(a => IsUsableIPv4(a.Address)).ToArray();
        }
        catch (NetworkInformationException) { }
        return new(adapter, properties, ipv4, builtInVpn, builtInIgnored, action, physical, ignored, vpnReason);
    }

    private static AdapterOverrideAction FindOverride(string id, string name, string description, List<AdapterOverrideRule> rules)
    {
        foreach (var rule in rules)
            if (!string.IsNullOrWhiteSpace(rule.MatchKey) && (string.Equals(rule.MatchKey.Trim(), id, StringComparison.OrdinalIgnoreCase)
                || (Guid.TryParse(rule.MatchKey, out var ruleId) && Guid.TryParse(id, out var adapterId) && ruleId == adapterId)))
                return EffectiveAction(rule.Action);
        foreach (var rule in rules)
            if (!string.IsNullOrWhiteSpace(rule.MatchKey) && Matches(rule.MatchKey.Trim(), name, description))
                return EffectiveAction(rule.Action);
        return AdapterOverrideAction.Auto;
    }

    private static AdapterOverrideAction EffectiveAction(AdapterOverrideAction action) =>
        action is AdapterOverrideAction.TreatAsVpn or AdapterOverrideAction.Ignore ? action : AdapterOverrideAction.Auto;

    private static string? FindKeyword(IEnumerable<string> keywords, string name, string description) => keywords
        .Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).FirstOrDefault(k => Matches(k, name, description));

    private static bool Matches(string word, string name, string description) =>
        name.Contains(word, StringComparison.OrdinalIgnoreCase) || description.Contains(word, StringComparison.OrdinalIgnoreCase);

    private static bool HasWord(string text, string word)
    {
        for (var start = 0; start <= text.Length - word.Length;)
        {
            var index = text.IndexOf(word, start, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
                return false;
            var end = index + word.Length;
            if ((index == 0 || !char.IsLetterOrDigit(text[index - 1])) && (end == text.Length || !char.IsLetterOrDigit(text[end])))
                return true;
            start = end;
        }
        return false;
    }
}
