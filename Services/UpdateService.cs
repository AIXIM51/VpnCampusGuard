using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using VpnCampusGuard.Contracts;

namespace VpnCampusGuard.Services;

internal enum UpdateCheckStatus { Available, UpToDate, Skipped, Failed }

internal sealed record UpdateReleaseInfo(
    string TagName, string Title, string Notes, DateTimeOffset? PublishedAt, bool IsPrerelease,
    string HtmlUrl, string? PackageUrl, string ChecksumUrl, bool MetadataFromOfficialApi, string? OfficialSha256,
    AppDistributionKind DistributionKind, string? AssetFileName, bool AssetAvailable)
{
    public string VersionDisplay => AppVersionInfo.FormatDisplayVersion(TagName);
    public string ExecutableUrl => PackageUrl ?? string.Empty;
    public string DistributionLabel => DistributionKind == AppDistributionKind.Installed ? "标准安装版" : "绿色便携版";
    public string MissingPackageMessage =>
        $"新版本 {VersionDisplay} 暂未提供{DistributionLabel}的自动更新包，请点击「在浏览器打开」前往发布页手动下载。";
}

internal sealed record UpdateCheckResult(UpdateCheckStatus Status, string Message, UpdateReleaseInfo? Release = null);
internal sealed record UpdateDownloadProgress(string RouteName, string Message, long BytesReceived = 0, long? TotalBytes = null)
{
    public double? Percentage => TotalBytes is > 0 ? Math.Min(100, BytesReceived * 100d / TotalBytes.Value) : null;
}

internal sealed record UpdateDownloadResult(string Message, string? ReadyPackagePath = null, string? Sha256 = null,
    AppDistributionKind? DistributionKind = null);

internal sealed class UpdateService : IDisposable
{
    private const string ApiReleasesUrl = $"https://api.github.com/repos/{AppVersionInfo.GitHubRepoFullName}/releases";
    private const string JsonMediaType = "application/vnd.github+json";
    private const string ManualDownloadHint = "可点击「在浏览器打开」，到发布页手动下载并核对文件。";
    private const int MetadataLimit = 4 * 1024 * 1024;
    private const int ChecksumsLimit = 128 * 1024;
    private const long PackageLimit = 1024L * 1024 * 1024;
    internal const int PortableEntryLimit = 5000;
    internal const long PortableExpandedSizeLimit = 1536L * 1024 * 1024;
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(8);
    private static readonly Regex GnuChecksum = new(@"^([a-fA-F0-9]{64})[ \t]+\*?(.+)$", RegexOptions.CultureInvariant);
    private static readonly Regex BsdChecksum = new(@"^SHA256[ \t]*\((.+)\)[ \t]*=[ \t]*([a-fA-F0-9]{64})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly HttpClient _client;
    private readonly AppPaths _paths;
    private readonly Func<string> _currentVersion;
    private readonly Func<AppDistributionKind> _distributionProvider;
    private readonly GuardLogger _logger;
    private readonly SemaphoreSlim _downloadGate = new(1, 1);

    public UpdateService(AppPaths paths, HttpMessageHandler? handler = null, Func<string>? currentVersion = null,
        GuardLogger? logger = null, Func<AppDistributionKind>? distributionProvider = null)
    {
        _paths = paths;
        _currentVersion = currentVersion ?? (() => AppVersionInfo.CurrentVersion);
        _distributionProvider = distributionProvider ?? (() => UpdateInstaller.DetectDistributionKind(Environment.ProcessPath));
        _logger = logger ?? new GuardLogger(paths);
        _client = new HttpClient(handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(UpdateSettings settings, bool isManual, CancellationToken ct)
    {
        var routes = GitHubMirrorCatalog.BuildMetadataRoutes(settings);
        var kind = _distributionProvider();
        UpdateReleaseInfo? release = null;
        var foundReleaseList = false;
        var url = ApiReleasesUrl + (settings.IncludePrerelease ? "?per_page=10" : "/latest");
        foreach (var route in routes)
        {
            try
            {
                (foundReleaseList, release) = await ReadApiAsync(route, url, settings.IncludePrerelease, kind, ct).ConfigureAwait(false);
                if (foundReleaseList)
                    break;
            }
            catch (Exception ex) when (IsRemoteFailure(ex, ct)) { }
        }

        if (!foundReleaseList && !settings.IncludePrerelease)
        {
            foreach (var route in routes)
            {
                try
                {
                    release = await ReadLatestPageAsync(route, kind, ct).ConfigureAwait(false);
                    if (release is not null)
                        break;
                }
                catch (Exception ex) when (IsRemoteFailure(ex, ct)) { }
            }
        }

        ct.ThrowIfCancellationRequested();
        if (release is null && !foundReleaseList)
            return new(UpdateCheckStatus.Failed, "现在连不上更新服务，请检查网络后再试。");
        if (release is null || !SemanticVersion.IsNewer(release.TagName, _currentVersion()))
            return new(UpdateCheckStatus.UpToDate, "当前已是最新版本。");
        if (!isManual && !string.IsNullOrWhiteSpace(settings.SkippedVersion)
            && string.Equals(AppVersionInfo.NormalizeVersion(release.TagName),
                AppVersionInfo.NormalizeVersion(settings.SkippedVersion), StringComparison.OrdinalIgnoreCase))
            return new(UpdateCheckStatus.Skipped, "已跳过此版本。");
        return new(UpdateCheckStatus.Available, $"发现新版本 {release.VersionDisplay}", release);
    }

    private async Task<(bool Valid, UpdateReleaseInfo? Release)> ReadApiAsync(
        MirrorNode route, string url, bool includePrerelease, AppDistributionKind kind, CancellationToken ct)
    {
        using var response = await SendAsync(route, url, JsonMediaType, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (IsHtml(response))
            return (false, null);
        using var document = JsonDocument.Parse(await ReadTextAsync(response, MetadataLimit, ct).ConfigureAwait(false));
        var root = document.RootElement;
        if (!includePrerelease)
        {
            var release = ParseApiRelease(root, false, route.IsOfficial, kind);
            return (release is not null, release);
        }
        if (root.ValueKind != JsonValueKind.Array)
            return (false, null);
        var best = HighestVersion(root.EnumerateArray().Select(item => ParseApiRelease(item, true, route.IsOfficial, kind)));
        // 畸形响应不能抢占下一条线路；空列表或仅有草稿是合法结果。
        return (best is not null || root.EnumerateArray().All(item => GetFlag(item, "draft")), best);
    }

    private static UpdateReleaseInfo? ParseApiRelease(JsonElement root, bool includePrerelease, bool official, AppDistributionKind kind)
    {
        if (GetFlag(root, "draft")
            || !TryParseTag(GetString(root, "tag_name"), out var tag, out var version))
            return null;
        var prerelease = GetFlag(root, "prerelease") || version.IsPrerelease;
        if (!includePrerelease && prerelease)
            return null;
        var candidates = TryGet(root, "assets", out var assets) && assets.ValueKind == JsonValueKind.Array
            ? assets.EnumerateArray().Select(asset => (GetString(asset, "name"), GetString(asset, "digest")))
            : Enumerable.Empty<(string? Name, string? Digest)>();
        var (name, digest) = SelectReleaseAsset(candidates, kind, official);
        return MakeRelease(tag, prerelease, kind, name, ParseDate(GetString(root, "published_at")),
            GetString(root, "name"), GetString(root, "body"), official, digest);
    }

    internal static (string? Name, string? Sha256) SelectReleaseAsset(
        IEnumerable<(string? Name, string? Digest)> assets, AppDistributionKind kind, bool official)
    {
        (string? Name, string? Sha256) best = default;
        var exact = DefaultAssetName(kind);
        foreach (var (name, digest) in assets)
        {
            if (!IsMatchingAssetName(name, kind))
                continue;
            var sha256 = official && digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == true
                && IsSha256(digest[7..]) ? digest[7..] : null;
            if (string.Equals(name, exact, StringComparison.OrdinalIgnoreCase))
                return (name, sha256);
            if (best.Name is null)
                best = (name, sha256);
        }
        return best;
    }

    private static string DefaultAssetName(AppDistributionKind kind) =>
        kind == AppDistributionKind.Installed ? AppVersionInfo.SetupAssetFileName : AppVersionInfo.PortableAssetFileName;

    internal static string PackageStem(AppDistributionKind kind)
    {
        const string architectureSuffix = "-win-x64";
        return Path.GetFileNameWithoutExtension(DefaultAssetName(kind))[..^architectureSuffix.Length];
    }

    private static bool IsMatchingAssetName(string? name, AppDistributionKind kind)
    {
        if (string.IsNullOrEmpty(name) || name.Contains('/') || name.Contains('\\') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || name.Any(char.IsWhiteSpace) || name.Contains("..", StringComparison.Ordinal))
            return false;
        var exact = DefaultAssetName(kind);
        if (name.Equals(exact, StringComparison.OrdinalIgnoreCase))
            return true;
        var stem = PackageStem(kind);
        var suffix = exact[stem.Length..];
        return name.Length > stem.Length + 1 + suffix.Length
            && name.StartsWith(stem + "-", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<UpdateReleaseInfo?> ReadLatestPageAsync(MirrorNode route, AppDistributionKind kind, CancellationToken ct)
    {
        try
        {
            using var response = await SendAsync(route, AppVersionInfo.ReleasesPageUrl + "/latest",
                "application/json", ct, followRedirects: false).ConfigureAwait(false);
            if (IsRedirect(response.StatusCode))
            {
                var requestUri = new Uri(GitHubMirrorCatalog.BuildProxiedUrl(route.Prefix, AppVersionInfo.ReleasesPageUrl + "/latest"));
                if (TryReadStableTag(ResolveLocation(response, requestUri)?.AbsoluteUri, route, out var tag))
                    return MakeRelease(tag, false, kind, DefaultAssetName(kind));
            }
            else if (response.IsSuccessStatusCode && !IsHtml(response))
            {
                using var document = JsonDocument.Parse(await ReadTextAsync(response, MetadataLimit, ct).ConfigureAwait(false));
                var release = ParseApiRelease(document.RootElement, false, false, kind);
                if (release is not null)
                    return release;
            }
        }
        catch (Exception ex) when (IsRemoteFailure(ex, ct)) { }

        using var atom = await SendAsync(route, AppVersionInfo.ReleasesPageUrl + ".atom",
            "application/atom+xml", ct).ConfigureAwait(false);
        atom.EnsureSuccessStatusCode();
        if (IsHtml(atom))
            return null;
        var xml = await ReadTextAsync(atom, MetadataLimit, ct).ConfigureAwait(false);
        using var xmlReader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        var feed = XDocument.Load(xmlReader);
        XNamespace ns = "http://www.w3.org/2005/Atom";
        return HighestVersion((feed.Root?.Elements(ns + "entry") ?? []).Select(entry =>
        {
            var link = entry.Elements(ns + "link")
                .FirstOrDefault(e => (string?)e.Attribute("rel") is null or "alternate");
            return TryReadStableTag((string?)link?.Attribute("href"), route, out var tag)
                ? MakeRelease(tag, false, kind, DefaultAssetName(kind), ParseDate((string?)entry.Element(ns + "published")),
                    (string?)entry.Element(ns + "title"), CleanAtomNotes((string?)entry.Element(ns + "content")))
                : null;
        }));
    }

    private static string CleanAtomNotes(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        var text = Regex.Replace(raw, @"<\s*(br\s*/?|/p|/li|/div|/h[1-6])\s*>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<[^>]+>", string.Empty);
        text = WebUtility.HtmlDecode(text).Replace("\r\n", "\n");
        text = Regex.Replace(text, @"\n{3,}", "\n\n");
        return text.Trim();
    }

    private static bool TryReadStableTag(string? link, MirrorNode route, out string tag)
    {
        const string tagBase = AppVersionInfo.ReleasesPageUrl + "/tag/";
        tag = string.Empty;
        if (!route.IsOfficial && link?.StartsWith(route.Prefix, StringComparison.OrdinalIgnoreCase) == true)
            link = link[route.Prefix.Length..];
        return link?.StartsWith(tagBase, StringComparison.Ordinal) == true
            && TryParseTag(Uri.UnescapeDataString(link[tagBase.Length..]), out tag, out var version)
            && !version.IsPrerelease;
    }

    private static UpdateReleaseInfo MakeRelease(string tag, bool prerelease, AppDistributionKind kind,
        string? assetFileName, DateTimeOffset? published = null,
        string? title = null, string? notes = null, bool official = false, string? digest = null)
    {
        // 只使用仓库和已校验标签构造 URL，镜像返回的下载地址不参与请求。
        var encoded = Uri.EscapeDataString(tag);
        var download = $"{AppVersionInfo.ReleasesPageUrl}/download/{encoded}";
        return new(tag, string.IsNullOrWhiteSpace(title) ? AppVersionInfo.FormatDisplayVersion(tag) : title.Trim(),
            notes ?? string.Empty, published, prerelease, $"{AppVersionInfo.ReleasesPageUrl}/tag/{encoded}",
            assetFileName is null ? null : $"{download}/{Uri.EscapeDataString(assetFileName)}",
            $"{download}/{AppVersionInfo.ChecksumAssetFileName}", official, digest, kind, assetFileName, assetFileName is not null);
    }

    private static UpdateReleaseInfo? HighestVersion(IEnumerable<UpdateReleaseInfo?> releases)
    {
        UpdateReleaseInfo? best = null;
        foreach (var release in releases)
            if (release is not null && (best is null || SemanticVersion.IsNewer(release.TagName, best.TagName)))
                best = release;
        return best;
    }

    public async Task<UpdateDownloadResult> DownloadAndVerifyAsync(UpdateReleaseInfo release, UpdateSettings settings,
        IProgress<UpdateDownloadProgress>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!release.AssetAvailable || string.IsNullOrWhiteSpace(release.AssetFileName))
            return new(release.MissingPackageMessage);
        var kind = release.DistributionKind;
        var assetFileName = release.AssetFileName;
        if (!IsMatchingAssetName(assetFileName, kind))
            return new($"找不到可用的更新包。{ManualDownloadHint}");

        await _downloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!TryParseTag(release.TagName, out var tag, out _) || !SemanticVersion.IsNewer(tag, _currentVersion()))
                return new($"这个版本不能用于更新。{ManualDownloadHint}");
            var urls = MakeRelease(tag, release.IsPrerelease, kind, assetFileName);
            var routes = GitHubMirrorCatalog.BuildDownloadRoutes(settings);
            var expected = release.MetadataFromOfficialApi && IsSha256(release.OfficialSha256)
                ? release.OfficialSha256 : null;
            var verifiedViaMirrorChecksum = false;
            if (expected is null)
            {
                var official = routes.Single(node => node.IsOfficial);
                progress?.Report(new(official.DisplayName, "正在向 GitHub 官方核对文件校验值…"));
                var (sha256, unavailable) = await ReadChecksumAsync(official, urls.ChecksumUrl, assetFileName, ct).ConfigureAwait(false);
                expected = sha256;
                if (expected is null && unavailable && settings.DownloadRouteMode != UpdateDownloadRouteMode.OfficialOnly)
                {
                    string? firstHash = null;
                    string? firstHost = null;
                    string? firstRouteName = null;
                    var crossVerified = false;
                    foreach (var route in routes.Where(node => !node.IsOfficial))
                    {
                        var routeHost = new Uri(route.Prefix).Host;
                        if (firstHash is not null && string.Equals(routeHost, firstHost, StringComparison.OrdinalIgnoreCase))
                            continue;
                        progress?.Report(new(route.DisplayName, firstHash is null
                            ? $"官方直连暂不可达，正在通过{route.DisplayName}核对校验值…"
                            : $"正在通过{route.DisplayName}交叉核对校验值…"));
                        var (mirrorHash, _) = await ReadChecksumAsync(route, urls.ChecksumUrl, assetFileName, ct).ConfigureAwait(false);
                        if (mirrorHash is null)
                            continue;
                        if (firstHash is null)
                        {
                            firstHash = mirrorHash;
                            firstHost = routeHost;
                            firstRouteName = route.DisplayName;
                        }
                        else if (!string.Equals(firstHash, mirrorHash, StringComparison.OrdinalIgnoreCase))
                        {
                            _logger.Write(LogSeverity.Warning, "软件更新",
                                $"{firstRouteName}与{route.DisplayName}返回的校验值不一致，已拒绝自动更新。");
                            return new($"不同加速节点返回的文件校验值不一致，为保证安全已停止自动更新。{ManualDownloadHint}");
                        }
                        else
                        {
                            crossVerified = true;
                            break;
                        }
                    }

                    if (crossVerified)
                    {
                        expected = firstHash;
                        verifiedViaMirrorChecksum = true;
                        _logger.Write(LogSeverity.Info, "软件更新",
                            "GitHub 官方直连暂不可达，已通过多个独立国内加速节点交叉核对文件校验值一致。");
                    }
                }
                if (expected is null)
                    return new($"没有找到有效的文件校验值，无法安全更新。{ManualDownloadHint}");
            }

            var stem = PackageStem(kind);
            var extension = Path.GetExtension(assetFileName).ToLowerInvariant();
            var part = Path.Combine(_paths.UpdatesDirectory, $"{stem}-{tag}{extension}.part");
            var ready = Path.Combine(_paths.UpdatesDirectory, $"{stem}-{tag}.ready{extension}");
            Directory.CreateDirectory(_paths.UpdatesDirectory);
            string? previous = null;
            foreach (var route in routes)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new(route.DisplayName, previous is null
                    ? $"正在通过{route.DisplayName}下载…"
                    : $"{previous}未能下载可用文件，正在切换至{route.DisplayName}…"));
                try
                {
                    File.Delete(part);
                    var actual = await DownloadFileAsync(route, urls.PackageUrl!, part, kind, progress, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(part);
                        _logger.Write(LogSeverity.Warning, "软件更新", $"{route.DisplayName}的文件校验不一致，已拒绝使用。");
                        previous = route.DisplayName;
                        continue;
                    }

                    if (kind == AppDistributionKind.Portable && !ValidatePortableArchive(part, out var error))
                        throw new InvalidDataException(error);
                    ct.ThrowIfCancellationRequested();
                    File.Move(part, ready, overwrite: true);
                    var doneMsg = verifiedViaMirrorChecksum
                        ? "下载完成，已通过国内加速节点核对文件校验值。现在可以重启并更新。"
                        : "下载完成，文件已核对。现在可以重启并更新。";
                    return new(doneMsg, ready, expected, kind);
                }
                catch (Exception ex) when (IsRemoteFailure(ex, ct))
                {
                    _logger.Write(LogSeverity.Warning, "软件更新", $"{route.DisplayName}未返回可用的更新包。", ex.Message);
                    previous = route.DisplayName;
                }
                finally
                {
                    TryDelete(part);
                }
            }
            return new($"试过所有下载线路，仍未拿到可用的更新包。{ManualDownloadHint}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new($"无法保存更新文件，请检查磁盘空间和文件夹权限。{ManualDownloadHint}");
        }
        finally
        {
            _downloadGate.Release();
        }
    }

    private async Task<(string? Sha256, bool Unavailable)> ReadChecksumAsync(
        MirrorNode route, string url, string assetFileName, CancellationToken ct)
    {
        try
        {
            using var response = await SendAsync(route, url, "text/plain", ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                return (null, status == (int)HttpStatusCode.Forbidden || status == (int)HttpStatusCode.RequestTimeout
                    || status == 429 || status >= 500);
            }
            if (IsHtml(response))
                return (null, false);
            var text = await ReadTextAsync(response, ChecksumsLimit, ct).ConfigureAwait(false);
            return (TryParseSha256Sums(text, assetFileName, out var hash) ? hash : null, false);
        }
        catch (Exception ex) when (IsRemoteFailure(ex, ct))
        {
            return (null, ex is OperationCanceledException
                or HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.NameResolutionError
                    or HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded or HttpRequestError.Unknown }
                or HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded }
                || ex is IOException);
        }
    }

    public static bool TryParseSha256Sums(string content, string targetFileName, out string sha256Hex)
    {
        sha256Hex = string.Empty;
        if (string.IsNullOrWhiteSpace(content) || content.Contains('<') || content.Any(c => c == '\0'))
            return false;
        string? found = null;
        using var reader = new StringReader(content.TrimStart('\uFEFF'));
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.Trim();
            var match = GnuChecksum.Match(line);
            var bsd = !match.Success;
            if (bsd)
                match = BsdChecksum.Match(line);
            if (!match.Success)
                continue;
            var name = match.Groups[bsd ? 1 : 2].Value;
            if (!string.Equals(name, targetFileName, StringComparison.OrdinalIgnoreCase))
                continue;
            var hash = match.Groups[bsd ? 2 : 1].Value;
            if (found is not null && !string.Equals(found, hash, StringComparison.OrdinalIgnoreCase))
                return false;
            found = hash;
        }
        sha256Hex = found ?? string.Empty;
        return found is not null;
    }

    private async Task<string> DownloadFileAsync(MirrorNode route, string url, string part, AppDistributionKind kind,
        IProgress<UpdateDownloadProgress>? progress, CancellationToken ct)
    {
        using var response = await SendAsync(route, url, "application/octet-stream", ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;
        var portable = kind == AppDistributionKind.Portable;
        byte[] expectedMagic = portable ? [0x50, 0x4B, 0x03, 0x04] : [0x4D, 0x5A];
        if (IsHtml(response) || total < expectedMagic.Length || total > PackageLimit || response.StatusCode == HttpStatusCode.PartialContent)
            throw new InvalidDataException("Invalid update package response.");

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(NetworkTimeout);
        await using var source = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        var magic = new byte[expectedMagic.Length];
        idle.CancelAfter(NetworkTimeout);
        await source.ReadExactlyAsync(magic, idle.Token).ConfigureAwait(false);
        idle.CancelAfter(Timeout.InfiniteTimeSpan);
        if (!magic.AsSpan().SequenceEqual(expectedMagic))
            throw new InvalidDataException(portable ? "Missing ZIP local file header." : "Missing MZ header.");

        await using var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await output.WriteAsync(magic, ct).ConfigureAwait(false);
        hash.AppendData(magic);
        long received = magic.Length;
        long lastReport = Environment.TickCount64 - 100;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (true)
            {
                idle.CancelAfter(NetworkTimeout);
                var count = await source.ReadAsync(buffer.AsMemory(), idle.Token).ConfigureAwait(false);
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                if (count == 0)
                    break;
                received += count;
                if (received > PackageLimit || received > total)
                    throw new InvalidDataException("Update package exceeded expected length.");
                await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                hash.AppendData(buffer, 0, count);
                if (Environment.TickCount64 - lastReport >= 100)
                {
                    progress?.Report(new(route.DisplayName, $"正在通过{route.DisplayName}下载…", received, total));
                    lastReport = Environment.TickCount64;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        if (total.HasValue && received != total)
            throw new InvalidDataException("Incomplete update package.");
        progress?.Report(new(route.DisplayName, "正在核对下载的文件…", received, total));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static bool ValidatePortableArchive(string zipPath, out string? error)
    {
        try
        {
            // 使用虚拟根做路径校验，不在磁盘上解压。
            var root = Path.Combine(Path.GetPathRoot(Path.GetFullPath(zipPath))!, "vcg-virtual-root") + Path.DirectorySeparatorChar;
            using var archive = ZipFile.OpenRead(zipPath);
            if (archive.Entries.Count > PortableEntryLimit)
                throw new InvalidDataException("The ZIP contains too many entries.");
            long expanded = 0;
            ZipArchiveEntry? executable = null;
            var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                var path = entry.FullName.Replace('\\', '/');
                var directory = path.EndsWith('/');
                var relative = directory ? path[..^1] : path;
                if (relative.Length is 0 or > 1024 || path.StartsWith('/') || path.Contains(':')
                    || path.Any(char.IsControl) || (entry.ExternalAttributes & 0x400) != 0
                    || (entry.ExternalAttributes >> 16 & 0xF000) == 0xA000)
                    throw new InvalidDataException("Unsafe path or link in the ZIP.");
                var segments = relative.Split('/');
                if (segments.Any(IsUnsafeZipSegment) || IsReservedPortableRoot(segments[0]))
                    throw new InvalidDataException("Unsafe path in the ZIP.");

                var full = Path.GetFullPath(Path.Combine(root, Path.Combine(segments)));
                if (full.Length <= root.Length || !full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !entries.Add(full))
                    throw new InvalidDataException("Unsafe or duplicate path in the ZIP.");
                if (directory)
                    directories.Add(full);
                else
                    files.Add(full);
                for (var parent = Path.GetDirectoryName(full); parent is not null && parent.Length >= root.Length;
                     parent = Path.GetDirectoryName(parent))
                    directories.Add(parent);

                if (entry.Length < 0 || entry.Length > PortableExpandedSizeLimit - expanded || (directory && entry.Length != 0))
                    throw new InvalidDataException("The ZIP exceeds the extraction limit or contains an invalid folder.");
                expanded += entry.Length;
                if (!directory && relative.Equals(AppVersionInfo.AppExecutableFileName, StringComparison.OrdinalIgnoreCase))
                    executable = entry;
            }
            if (files.Overlaps(directories))
                throw new InvalidDataException("A ZIP file conflicts with a folder.");
            if (executable is null)
                throw new InvalidDataException("The ZIP does not contain the application at its root.");
            using var stream = executable.Open();
            if (stream.ReadByte() != 'M' || stream.ReadByte() != 'Z')
                throw new InvalidDataException("The application in the ZIP is missing its MZ header.");
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool IsUnsafeZipSegment(string segment) =>
        segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ')
        || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
        || Regex.IsMatch(segment, @"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³]) *(?:\.|\z)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsReservedPortableRoot(string name) =>
        name.Equals(UpdateInstaller.BackupDirectoryName, StringComparison.OrdinalIgnoreCase)
        || name.Equals(AppVersionInfo.InstallMarkerFileName, StringComparison.OrdinalIgnoreCase)
        || name.Equals(AppVersionInfo.UninstallerFileName, StringComparison.OrdinalIgnoreCase);

    private async Task<HttpResponseMessage> SendAsync(MirrorNode route, string officialUrl, string accept,
        CancellationToken ct, bool followRedirects = true)
    {
        var uri = new Uri(GitHubMirrorCatalog.BuildProxiedUrl(route.Prefix, officialUrl));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(NetworkTimeout);
        for (var redirect = 0; ; redirect++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue(AppVersionInfo.GitHubRepo, AppVersionInfo.CurrentVersion));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (!followRedirects || !IsRedirect(response.StatusCode))
                return response;
            using (response)
            {
                var next = ResolveLocation(response, uri);
                if (redirect == 5 || next is null || !IsAllowedRedirect(next, route, accept))
                    throw new HttpRequestException(HttpRequestError.InvalidResponse, "Unexpected update redirect.");
                uri = next;
            }
        }
    }

    private static bool IsAllowedRedirect(Uri uri, MirrorNode route, string accept)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || GitHubMirrorCatalog.IsLocalEndpoint(uri))
            return false;
        if (!route.IsOfficial)
            return true;
        if (!uri.IsDefaultPort)
            return false;
        if (accept == JsonMediaType)
            return uri.IdnHost == "api.github.com";
        return uri.IdnHost is "github.com" or "release-assets.githubusercontent.com"
            or "objects.githubusercontent.com" or "github-releases.githubusercontent.com";
    }

    private static async Task<string> ReadTextAsync(HttpResponseMessage response, int limit, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > limit)
            throw new InvalidDataException("Update response exceeded size limit.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(NetworkTimeout);
        await using var input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        using var output = new MemoryStream();
        byte[] buffer = new byte[8192];
        int count;
        while ((count = await input.ReadAsync(buffer.AsMemory(), deadline.Token).ConfigureAwait(false)) != 0)
        {
            if (output.Length + count > limit)
                throw new InvalidDataException("Update response exceeded size limit.");
            output.Write(buffer, 0, count);
        }
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length).TrimStart('\uFEFF');
    }

    private static bool TryParseTag(string? raw, out string tag, out SemanticVersion version)
    {
        tag = raw ?? string.Empty;
        version = null!;
        return tag.Length <= 128 && !tag.Any(char.IsWhiteSpace) && SemanticVersion.TryParse(tag, out version);
    }

    private static Uri? ResolveLocation(HttpResponseMessage response, Uri requestUri) =>
        response.Headers.Location is { } location && Uri.TryCreate(requestUri, location, out var resolved) ? resolved : null;
    private static bool IsRedirect(HttpStatusCode code) => (int)code is 301 or 302 or 303 or 307 or 308;
    private static bool IsHtml(HttpResponseMessage response) =>
        response.Content.Headers.ContentType?.MediaType is { } type &&
        (type.Equals("text/html", StringComparison.OrdinalIgnoreCase) || type.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase));
    private static bool IsRemoteFailure(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is (HttpRequestException or IOException or InvalidDataException
            or OperationCanceledException or JsonException or XmlException or FormatException);
    private static bool TryGet(JsonElement root, string name, out JsonElement value)
    {
        value = default;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out value);
    }
    private static string? GetString(JsonElement root, string name) =>
        TryGet(root, name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool GetFlag(JsonElement root, string name) =>
        TryGet(root, name, out var value) && value.ValueKind == JsonValueKind.True;
    private static DateTimeOffset? ParseDate(string? text) =>
        DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var date) ? date : null;
    internal static bool IsSha256(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigit);
    internal static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public async Task WaitForDownloadsAsync(TimeSpan timeout)
    {
        if (await _downloadGate.WaitAsync(timeout).ConfigureAwait(false))
            _downloadGate.Release();
    }

    public void Dispose() => _client.Dispose();
}
