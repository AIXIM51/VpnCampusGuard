using System.Net;
using VpnCampusGuard.Contracts;

namespace VpnCampusGuard.Services;

internal sealed record MirrorNode(string DisplayName, string Prefix, bool IsOfficial = false, bool IsCustom = false);

internal static class GitHubMirrorCatalog
{
    private static readonly MirrorNode Official = new("GitHub 官方", string.Empty, IsOfficial: true);

    public static IReadOnlyList<MirrorNode> BuiltInMirrors { get; } = Array.AsReadOnly<MirrorNode>(
    [
        new("国内加速节点 1", "https://edgeone.gh-proxy.com/"),
        new("国内加速节点 2", "https://cdn.gh-proxy.com/"),
        new("国内加速节点 3", "https://wget.la/"),
        new("国内加速节点 4", "https://gh-proxy.org/")
    ]);

    public static bool TryNormalizeCustomMirrorPrefix(string? raw, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
            return true;
        // 在 Uri 折叠路径前检查原始文本，包括转义后的路径分隔符和点。
        if (raw.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '\\' or '?' or '#')
            || !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            || uri.UserInfo.Length != 0 || raw[8..].Split('/')[0].Contains('@')
            || IsLocalEndpoint(uri) || HasUnsafePath(raw))
        {
            error = "请填写 https:// 开头的加速地址。地址不能带账号、空格、查询参数，也不能指向这台电脑。";
            return false;
        }

        normalized = uri.AbsoluteUri.TrimEnd('/') + "/";
        return true;
    }

    internal static bool IsLocalEndpoint(Uri uri)
    {
        var host = uri.IdnHost.TrimEnd('.');
        return uri.IsLoopback || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(host, out var ip) &&
                IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
    }

    private static bool HasUnsafePath(string raw)
    {
        var start = raw.IndexOf('/', 8);
        if (start < 0)
            return false;
        var path = raw[start..];
        while (true)
        {
            if (path.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '\\' or '?' or '#')
                || path.Split('/').Contains(".."))
                return true;
            var decoded = Uri.UnescapeDataString(path);
            if (decoded == path)
                return false;
            path = decoded;
        }
    }

    public static string BuildProxiedUrl(string? mirrorPrefix, string officialUrl) =>
        string.IsNullOrWhiteSpace(mirrorPrefix) ? officialUrl : mirrorPrefix.TrimEnd('/') + "/" + officialUrl;

    public static IReadOnlyList<MirrorNode> BuildMetadataRoutes(UpdateSettings settings) =>
        settings.DownloadRouteMode switch
        {
            UpdateDownloadRouteMode.OfficialOnly => [Official],
            UpdateDownloadRouteMode.DomesticMirrorFirst => [.. GetMirrors(settings), Official],
            _ => [Official, .. GetMirrors(settings)]
        };

    public static IReadOnlyList<MirrorNode> BuildDownloadRoutes(UpdateSettings settings) =>
        settings.DownloadRouteMode == UpdateDownloadRouteMode.OfficialOnly
            ? [Official] : [.. GetMirrors(settings), Official];

    private static IEnumerable<MirrorNode> GetMirrors(UpdateSettings settings)
    {
        IEnumerable<MirrorNode> mirrors = BuiltInMirrors;
        if (TryNormalizeCustomMirrorPrefix(settings.CustomMirrorPrefix, out var prefix, out _) && prefix.Length > 0)
            mirrors = new[] { new MirrorNode("自定义加速节点", prefix, IsCustom: true) }.Concat(mirrors);
        // Uri 已统一主机名及默认端口，路径大小写仍可能有意义。
        return mirrors.DistinctBy(node => node.Prefix, StringComparer.Ordinal);
    }
}
