using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Native;

namespace VpnCampusGuard.Services;

internal sealed class SpecialNetworkDetector : IDisposable
{
    internal static bool HasNonCampusWifi(SpecialNetworkStatus status) => status.ActivePhysicalAdapters.Any(a =>
        a.InterfaceType == "Wireless80211" && (a.IPv4Addresses.Count > 0 || a.DefaultGateways.Count > 0)
        && !status.MatchedAdapterIds.Contains(a.Id, StringComparer.OrdinalIgnoreCase));
    private sealed record PhysicalAdapter(PhysicalNetworkAdapterInfo Profile, string? Ssid, string? ProfileName,
        uint? IPv4Index, uint? IPv6Index, IReadOnlyList<string> IPv6Addresses, IReadOnlyList<string> DnsServers);

    private sealed record Capture(IReadOnlyList<PhysicalAdapter> Adapters, bool Restricted)
    {
        public string? Hint => Restricted ? WlanNative.LocationHint : null;
        public IReadOnlyList<PhysicalNetworkAdapterInfo> Profiles => Array.AsReadOnly(Adapters.Select(x => x.Profile).ToArray());
    }

    private readonly record struct ProbeKey(string Target, int TimeoutMs);
    private readonly record struct ProbeSource(uint Index, IPAddress Address);
    private string? _topology;
    private Dictionary<ProbeKey, uint?> _probeResults = new();
    private bool _disposed;

    public static CurrentNetworkProfileSnapshot CaptureCurrentPhysicalNetworks(AdapterClassifier classifier, VpnDetectionConfig config)
    {
        var capture = CapturePhysicalAsync(classifier.Capture(config), CancellationToken.None).GetAwaiter().GetResult();
        return new CurrentNetworkProfileSnapshot
        {
            PhysicalAdapters = capture.Profiles, LocationPermissionRestricted = capture.Restricted, LocationPermissionHint = capture.Hint
        };
    }

    public async Task<SpecialNetworkStatus> DetectAsync(SpecialNetworkConfig config, IReadOnlyList<AdapterClassifier.Adapter> adapters,
        bool forceProbe, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var capture = await CapturePhysicalAsync(adapters, token).ConfigureAwait(false);
        if (!config.Enabled)
        {
            _topology = null;
            _probeResults.Clear();
            return new SpecialNetworkStatus { SummaryText = "检测已关闭", ActivePhysicalAdapters = capture.Profiles,
                LocationPermissionRestricted = capture.Restricted, LocationPermissionHint = capture.Hint };
        }

        var rules = config.Rules.Where(r => r.Enabled).ToArray();
        var topology = JsonSerializer.Serialize(capture.Adapters.Select(a => new
        {
            a.Profile.Id, a.IPv4Index, a.IPv6Index, a.Ssid, a.ProfileName, a.Profile.IPv4Addresses, a.Profile.IPv4Cidrs, a.IPv6Addresses,
            a.Profile.DefaultGateways, a.Profile.DnsSuffix, a.DnsServers
        }));
        if (forceProbe || !string.Equals(_topology, topology, StringComparison.Ordinal))
        {
            var nextResults = new Dictionary<ProbeKey, uint?>();
            var sources = capture.Adapters.SelectMany(a => Sources(a.IPv4Index, a.Profile.IPv4Addresses)
                    .Concat(Sources(a.IPv6Index, a.IPv6Addresses)))
                .GroupBy(s => s.Index).ToDictionary(g => g.Key, g => g.Select(s => s.Address).Distinct().ToArray());
            if (sources.Count != 0)
            {
                var keys = rules.Where(r => !string.IsNullOrWhiteSpace(r.IntranetProbeTarget)).Select(ToProbeKey).Distinct().ToArray();
                var results = await Task.WhenAll(keys.Select(async key =>
                    (Key: key, MatchedIndex: await ProbeAsync(key, sources, token).ConfigureAwait(false)))).ConfigureAwait(false);
                foreach (var result in results)
                    nextResults[result.Key] = result.MatchedIndex;
            }
            token.ThrowIfCancellationRequested();
            _probeResults = nextResults;
            _topology = topology;
        }

        var names = new List<string>();
        var reasons = new List<string>();
        var matchedAdapterIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules)
        {
            var ruleReasons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var adapter in capture.Adapters)
            {
                foreach (var name in new[] { adapter.Ssid, adapter.ProfileName })
                    if (rule.Ssids.Any(pattern => TextPattern.IsMatch(name, string.IsNullOrWhiteSpace(pattern) ? null : pattern)))
                    {
                        ruleReasons.Add($"SSID / 配置文件：{name}");
                        matchedAdapterIds.Add(adapter.Profile.Id);
                    }

                foreach (var address in adapter.Profile.IPv4Addresses)
                    if (rule.CidrSubnets.Any(cidr => IsInSubnet(address, cidr)))
                    {
                        ruleReasons.Add($"IPv4 网段：{address}");
                        matchedAdapterIds.Add(adapter.Profile.Id);
                    }

                foreach (var gateway in adapter.Profile.DefaultGateways)
                    if (rule.DefaultGateways.Any(expected => IPAddress.TryParse(expected?.Trim(), out var parsed)
                        && string.Equals(parsed.ToString(), gateway, StringComparison.Ordinal)))
                    {
                        ruleReasons.Add($"默认网关：{gateway}");
                        matchedAdapterIds.Add(adapter.Profile.Id);
                    }

                if (rule.DnsSuffixes.Any(suffix => MatchesDnsSuffix(adapter.Profile.DnsSuffix, suffix)))
                {
                    ruleReasons.Add($"DNS 后缀：{adapter.Profile.DnsSuffix}");
                    matchedAdapterIds.Add(adapter.Profile.Id);
                }
            }

            if (!string.IsNullOrWhiteSpace(rule.IntranetProbeTarget) && _probeResults.GetValueOrDefault(ToProbeKey(rule)) is { } matchedIndex)
            {
                ruleReasons.Add($"内网探测：{rule.IntranetProbeTarget.Trim()}");
                foreach (var adapter in capture.Adapters)
                    if (adapter.IPv4Index == matchedIndex || adapter.IPv6Index == matchedIndex)
                        matchedAdapterIds.Add(adapter.Profile.Id);
            }
            if (ruleReasons.Count != 0)
            {
                names.Add(rule.Name);
                reasons.AddRange(ruleReasons);
            }
        }

        return new SpecialNetworkStatus
        {
            IsConnected = names.Count != 0,
            SummaryText = names.Count != 0 ? $"已连接（{names[0]} · {reasons[0]}）" : "未连接",
            MatchedRuleNames = Array.AsReadOnly(names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()),
            MatchedReasons = Array.AsReadOnly(reasons.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()),
            MatchedAdapterIds = Array.AsReadOnly(matchedAdapterIds.ToArray()),
            ActivePhysicalAdapters = capture.Profiles, LocationPermissionRestricted = capture.Restricted, LocationPermissionHint = capture.Hint
        };
    }

    private static async Task<Capture> CapturePhysicalAsync(IReadOnlyList<AdapterClassifier.Adapter> all, CancellationToken token)
    {
        var physical = all.Where(a => a.IsPhysical).OrderBy(a => a.Interface.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        var wireless = physical.Where(a => a.Interface.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            .Select(a => Guid.TryParse(a.Interface.Id, out var id) ? id : (Guid?)null)
            .OfType<Guid>().ToHashSet();
        var wlan = WlanNative.GetConnections(wireless);
        var missing = wireless.Where(id => !wlan.Connections.TryGetValue(id, out var connection) || connection.Ssid is null).ToHashSet();
        var fallback = missing.Count == 0 ? new Dictionary<Guid, string>()
            : await ReadNetshSsidsAsync(missing, token).ConfigureAwait(false);
        var result = new List<PhysicalAdapter>(physical.Length);
        foreach (var adapter in physical)
        {
            token.ThrowIfCancellationRequested();
            WlanNative.Connection? connection = null;
            string? ssid = null;
            if (Guid.TryParse(adapter.Interface.Id, out var id) && wireless.Contains(id))
            {
                wlan.Connections.TryGetValue(id, out connection);
                ssid = connection?.Ssid ?? fallback.GetValueOrDefault(id);
            }

            string? dns = null;
            uint? index = null;
            uint? indexV6 = null;
            IReadOnlyList<string> addressesV6 = Array.Empty<string>();
            IReadOnlyList<string> dnsServers = Array.Empty<string>();
            IReadOnlyList<string> gateways = Array.Empty<string>();
            if (adapter.Properties is { } properties)
            {
                try
                {
                    dns = string.IsNullOrWhiteSpace(properties.DnsSuffix) ? null : properties.DnsSuffix.Trim();
                    gateways = Sorted(properties.GatewayAddresses.Select(g => g.Address).Where(AdapterClassifier.IsUsableIPv4)
                        .Select(address => address.ToString()));
                    dnsServers = Sorted(properties.DnsAddresses.Select(address => address.ToString()));
                    if (properties.GetIPv4Properties() is { Index: > 0 } ipv4)
                        index = (uint)ipv4.Index;
                }
                catch (NetworkInformationException) { }
                try
                {
                    if (properties.GetIPv6Properties() is { Index: > 0 } ipv6)
                        indexV6 = (uint)ipv6.Index;
                    addressesV6 = Sorted(properties.UnicastAddresses.Select(a => a.Address)
                        .Where(a => a.AddressFamily == AddressFamily.InterNetworkV6 && IsProbeAddress(a)).Select(a => a.ToString()));
                }
                catch (NetworkInformationException) { }
            }

            var profile = new PhysicalNetworkAdapterInfo
            {
                Id = adapter.Interface.Id, Name = adapter.Interface.Name, Description = adapter.Interface.Description,
                InterfaceType = adapter.Interface.NetworkInterfaceType.ToString(), SsidOrProfileName = ssid ?? connection?.ProfileName,
                IPv4Addresses = Sorted(adapter.Addresses), IPv4Cidrs = Sorted(adapter.IPv4.Select(ToCidr).OfType<string>()),
                DefaultGateways = gateways, DnsSuffix = dns
            };
            result.Add(new(profile, ssid, connection?.ProfileName, index, indexV6, addressesV6, dnsServers));
        }
        return new(result, wlan.LocationPermissionRestricted);
    }

    private static async Task<Dictionary<Guid, string>> ReadNetshSsidsAsync(IReadOnlySet<Guid> missing, CancellationToken token)
    {
        var values = new Dictionary<Guid, string>();
        var result = await HiddenProcess.RunAsync(System.IO.Path.Combine(Environment.SystemDirectory, "netsh.exe"),
            ["wlan", "show", "interfaces"], 1500, token).ConfigureAwait(false);
        if (!result.Success)
            return values;

        Guid current = default;
        foreach (var line in result.Output.Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon < 0)
                continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (key.Equals("GUID", StringComparison.OrdinalIgnoreCase))
                Guid.TryParse(value, out current);
            else if (key.Equals("SSID", StringComparison.OrdinalIgnoreCase) && missing.Contains(current) && value.Length != 0)
                values[current] = value;
        }
        return values;
    }

    private static IReadOnlyList<string> Sorted(IEnumerable<string> list) => Array.AsReadOnly(list
        .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray());

    private static bool MatchesDnsSuffix(string? observed, string? expected)
    {
        var suffix = expected?.Trim().Trim('.');
        var name = observed?.Trim().TrimEnd('.');
        return !string.IsNullOrEmpty(suffix) && !string.IsNullOrEmpty(name)
            && (name.Equals(suffix, StringComparison.OrdinalIgnoreCase) || name.EndsWith($".{suffix}", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsInSubnet(string address, string? cidr)
    {
        if (string.IsNullOrWhiteSpace(cidr))
            return false;
        var slash = cidr.IndexOf('/');
        if (slash <= 0 || !int.TryParse(cidr.AsSpan(slash + 1), out var prefix) || prefix is < 0 or > 32
            || !TryReadIPv4(cidr[..slash].Trim(), out var network) || !TryReadIPv4(address, out var host))
            return false;
        var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        return (host & mask) == (network & mask);
    }

    private static bool TryReadIPv4(string text, out uint number)
    {
        number = 0;
        var octets = text.Split('.');
        if (octets.Length != 4)
            return false;
        foreach (var octet in octets)
        {
            if (octet.Length is < 1 or > 3 || octet.Any(c => c is < '0' or > '9') || !byte.TryParse(octet, out var value))
                return false;
            number = (number << 8) | value;
        }
        return true;
    }

    private static string? ToCidr(UnicastIPAddressInformation ip)
    {
        try
        {
            var mask = BinaryPrimitives.ReadUInt32BigEndian(ip.IPv4Mask.GetAddressBytes());
            var host = BinaryPrimitives.ReadUInt32BigEndian(ip.Address.GetAddressBytes());
            var prefix = System.Numerics.BitOperations.LeadingZeroCount(~mask);
            if (mask != (prefix == 0 ? 0u : uint.MaxValue << (32 - prefix)))
                return null;
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, host & mask);
            return $"{new IPAddress(bytes)}/{prefix}";
        }
        catch (NetworkInformationException) { return null; }
    }

    private static ProbeKey ToProbeKey(SpecialNetworkRule rule) => new(rule.IntranetProbeTarget!.Trim(),
        Math.Clamp(rule.ProbeTimeoutMs, 300, 1500));

    private static IEnumerable<ProbeSource> Sources(uint? index, IReadOnlyList<string> addresses) => index.HasValue
        ? addresses.Select(a => new ProbeSource(index.Value, IPAddress.Parse(a))) : Enumerable.Empty<ProbeSource>();

    private static async Task<uint?> ProbeAsync(ProbeKey key, IReadOnlyDictionary<uint, IPAddress[]> sources, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(key.TimeoutMs);
        try
        {
            if (Uri.TryCreate(key.Target, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length != 0)
            {
                uint? routedIndex = null;
                using var handler = new SocketsHttpHandler
                {
                    UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
                    ConnectCallback = async (context, ct) =>
                    {
                        var (stream, index) = await ConnectPhysicalAsync(context.DnsEndPoint, sources, ct).ConfigureAwait(false);
                        routedIndex = index;
                        return stream;
                    }
                };
                using var client = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromMilliseconds(key.TimeoutMs) };
                using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                return (int)response.StatusCode is >= 200 and < 400 ? routedIndex : null;
            }

            if (Uri.CheckHostName(key.Target) == UriHostNameType.Unknown)
                return null;
            var addresses = await ResolveAsync(key.Target, deadline.Token).ConfigureAwait(false);
            uint pingIndex = 0;
            var address = addresses.FirstOrDefault(a => TryGetPhysicalRoute(a, sources, out pingIndex, out _));
            if (address is null)
                return null;
            var remaining = key.TimeoutMs - (int)Math.Ceiling(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (remaining <= 0)
                return null;
            deadline.Token.ThrowIfCancellationRequested();
            using var ping = new Ping();
            // 将 DNS 解析消耗计入超时，并等待原生 Ping 完成后再释放对象。
            var reply = await ping.SendPingAsync(address, remaining).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return reply.Status == IPStatus.Success ? pingIndex : null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or PingException or ArgumentException) { return null; }
    }

    private static async ValueTask<(System.IO.Stream Stream, uint Index)> ConnectPhysicalAsync(DnsEndPoint endpoint,
        IReadOnlyDictionary<uint, IPAddress[]> sources, CancellationToken token)
    {
        var addresses = await ResolveAsync(endpoint.Host, token).ConfigureAwait(false);
        foreach (var address in addresses)
        {
            if (!TryGetPhysicalRoute(address, sources, out var index, out var localAddresses))
                continue;
            foreach (var localAddress in localAddresses)
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                var transferred = false;
                try
                {
                    // Windows 的 IPv4 接口选项使用网络字节序，IPv6 选项使用主机字节序。
                    var isV4 = address.AddressFamily == AddressFamily.InterNetwork;
                    socket.SetSocketOption(isV4 ? SocketOptionLevel.IP : SocketOptionLevel.IPv6, (SocketOptionName)31,
                        isV4 ? IPAddress.HostToNetworkOrder((int)index) : (int)index);
                    socket.Bind(new IPEndPoint(localAddress, 0));
                    await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), token).ConfigureAwait(false);
                    var stream = new NetworkStream(socket, ownsSocket: true);
                    transferred = true;
                    return (stream, index);
                }
                catch (SocketException) { }
                finally { if (!transferred) socket.Dispose(); }
            }
        }
        throw new HttpRequestException("内网探测目标没有可用的物理网卡路由。");
    }

    private static Task<IPAddress[]> ResolveAsync(string host, CancellationToken token) => IPAddress.TryParse(host, out var address)
        ? Task.FromResult(new[] { address }) : Dns.GetHostAddressesAsync(host, token);

    private static bool TryGetPhysicalRoute(IPAddress address, IReadOnlyDictionary<uint, IPAddress[]> sources,
        out uint index, out IPAddress[] localAddresses)
    {
        index = 0;
        if (IsProbeAddress(address) && IpHelperNative.TryGetBestInterface(address, out index)
            && sources.TryGetValue(index, out var addresses))
        {
            localAddresses = addresses.Where(a => a.AddressFamily == address.AddressFamily
                && (address.AddressFamily != AddressFamily.InterNetworkV6 || a.IsIPv6LinkLocal == address.IsIPv6LinkLocal)).ToArray();
            return localAddresses.Length != 0;
        }
        localAddresses = Array.Empty<IPAddress>();
        return false;
    }

    private static bool IsProbeAddress(IPAddress address) => address.AddressFamily == AddressFamily.InterNetworkV6
        ? !IPAddress.IsLoopback(address) && !address.Equals(IPAddress.IPv6Any) && !address.IsIPv6Multicast && !address.IsIPv4MappedToIPv6
        : AdapterClassifier.IsUsableIPv4(address);

    public void Dispose()
    {
        _disposed = true;
        _probeResults.Clear();
        _topology = null;
    }
}
