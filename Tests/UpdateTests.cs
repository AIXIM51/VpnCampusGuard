using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Services;

namespace VpnCampusGuard.Tests;

internal static partial class Program
{
    private const string UpdateTag = "v1.9.0";
    private static string UpdateExe => AppVersionInfo.SetupAssetFileName;
    private const string PortableExe = AppVersionInfo.AppExecutableFileName;
    private const string PortableZip = AppVersionInfo.PortableAssetFileName;
    private const AppDistributionKind Installed = AppDistributionKind.Installed;
    private const AppDistributionKind Portable = AppDistributionKind.Portable;
    private static readonly Func<AppDistributionKind> UseInstalled = () => Installed;
    private static string UpdateSums => AppVersionInfo.ChecksumAssetFileName;
    private static readonly byte[] ValidUpdate = [(byte)'M', (byte)'Z', 1, 2, 3, 4];
    private static string ValidUpdateHash => Convert.ToHexString(SHA256.HashData(ValidUpdate));

    private static Task TestUpdateVersions()
    {
        string[] order = ["1.0.0-alpha", "v1.0.0-alpha.1", "V1.0.0-alpha.beta", "1.0.0-beta",
            "1.0.0-beta.2", "1.0.0-beta.11", "1.0.0-rc.1", "1.0.0+build.01", "1.0.1", "1.1.0", "2.0.0"];
        for (var i = 1; i < order.Length; i++)
            Assert(SemanticVersion.IsNewer(order[i], order[i - 1]) && !SemanticVersion.IsNewer(order[i - 1], order[i]));
        Assert(SemanticVersion.IsNewer("1.2.0-beta.10", "1.2.0-beta.2"));
        Assert(SemanticVersion.IsNewer("1.2.0-beta.a", "1.2.0-beta.999999999999999999999999"));
        Assert(SemanticVersion.IsNewer("1000000000000000000000000.0.0", "999999999999999999999999.0.0"));
        Assert(SemanticVersion.IsNewer("1.0.0-1.1000000000000000000000000", "1.0.0-1.999999999999999999999999"));
        Assert(SemanticVersion.TryParse("v1.0.0+abc", out var a) && SemanticVersion.TryParse("1.0.0+def", out var b) && a.CompareTo(b) == 0);
        foreach (var invalid in new string?[] { null, "", "v", "1.2", "1.2.3.4", "01.2.3", "-1.2.3", "1.2.3-", "1.2.3-a..1",
                     "1.2.3-alpha.01", "1.2.3+", "1.2.3+foo..bar", "1.2.3+foo+bar", "1.2.3-测试", "1.2.3-a_b" })
            Assert(!SemanticVersion.TryParse(invalid, out _));
        return Task.CompletedTask;
    }

    private static Task TestUpdateRoutes()
    {
        var mirrors = GitHubMirrorCatalog.BuiltInMirrors;
        Assert(mirrors.Count == 4 && mirrors.Select(m => m.Prefix).Distinct().Count() == 4);
        Assert(mirrors.All(m => !m.IsOfficial && !m.IsCustom
            && GitHubMirrorCatalog.TryNormalizeCustomMirrorPrefix(m.Prefix, out var norm, out _) && norm == m.Prefix));
        Assert(GitHubMirrorCatalog.TryNormalizeCustomMirrorPrefix("HTTPS://Mirror.Example:443/cache///", out var custom, out _)
            && custom == "https://mirror.example/cache/");
        Assert(GitHubMirrorCatalog.TryNormalizeCustomMirrorPrefix(" \t", out var empty, out _) && empty == "");
        foreach (var invalid in new[] { "http://mirror.example/", "file:///mirror/", "https://a@mirror.example/",
                     "https://@mirror.example/", "https://mirror.example/?", "https://mirror.example/#",
                     "https://mirror.example/a/../b", "https://mirror.example/a/%252E%252E/b", "https://mirror.example/a%2f..%2fb",
                     "https://localhost./", "https://test.localhost/", "https://127.24.0.1/", "https://[::1]/",
                     "https://[::ffff:127.0.0.1]/", "https://mirror.example/white space", "https://mirror.example/a%0Ab" })
            Assert(!GitHubMirrorCatalog.TryNormalizeCustomMirrorPrefix(invalid, out _, out var error) && error is not null);
        Assert(GitHubMirrorCatalog.BuildProxiedUrl("https://mirror.example///", AppVersionInfo.ReleasesPageUrl)
            == "https://mirror.example/" + AppVersionInfo.ReleasesPageUrl);
        Assert(GitHubMirrorCatalog.BuildProxiedUrl(null, AppVersionInfo.ReleasesPageUrl) == AppVersionInfo.ReleasesPageUrl);
        var settings = new UpdateSettings { CustomMirrorPrefix = custom };
        var domestic = new[] { custom }.Concat(mirrors.Select(m => m.Prefix)).Append("").ToArray();
        Assert(GitHubMirrorCatalog.BuildMetadataRoutes(settings).Select(m => m.Prefix).SequenceEqual(domestic.TakeLast(1).Concat(domestic.SkipLast(1))));
        Assert(GitHubMirrorCatalog.BuildDownloadRoutes(settings).Select(m => m.Prefix).SequenceEqual(domestic));
        settings.DownloadRouteMode = UpdateDownloadRouteMode.DomesticMirrorFirst;
        Assert(GitHubMirrorCatalog.BuildMetadataRoutes(settings).Select(m => m.Prefix).SequenceEqual(domestic));
        Assert(GitHubMirrorCatalog.BuildDownloadRoutes(settings).Select(m => m.Prefix).SequenceEqual(domestic));
        settings.CustomMirrorPrefix = mirrors[0].Prefix + "/";
        Assert(GitHubMirrorCatalog.BuildDownloadRoutes(settings) is { Count: 5 } routes && routes[0].IsCustom);
        settings.DownloadRouteMode = UpdateDownloadRouteMode.OfficialOnly;
        Assert(GitHubMirrorCatalog.BuildDownloadRoutes(settings).Single().IsOfficial && GitHubMirrorCatalog.BuildMetadataRoutes(settings).Single().IsOfficial);
        return Task.CompletedTask;
    }

    private static Task TestUpdateChecksums()
    {
        var hex = ValidUpdateHash;
        foreach (var line in new[] { $"\uFEFF\n{hex}  {UpdateExe}", $"{hex} *{UpdateExe.ToLowerInvariant()}",
                     $"sha256 ({UpdateExe}) = {hex}" })
            Assert(UpdateService.TryParseSha256Sums(line, UpdateExe, out var actual) && actual == hex);
        foreach (var line in new[] { $"<!doctype html>\n{hex}  {UpdateExe}", $"{hex[..63]}  {UpdateExe}", $"{hex}A  {UpdateExe}",
                     $"{new string('G', 64)}  {UpdateExe}", $"{hex}  x{UpdateExe}", $"{hex}  {UpdateExe}.txt", $"{hex}  dist/{UpdateExe}",
                     $"{hex}  {UpdateExe}\n{new string('0', 64)}  {UpdateExe}" })
            Assert(!UpdateService.TryParseSha256Sums(line, UpdateExe, out _));
        return Task.CompletedTask;
    }

    private static async Task TestUpdateAssetSelection()
    {
        var root = Temp();
        try
        {
            var paths = new AppPaths(root, root);
            var settings = new UpdateSettings { DownloadRouteMode = UpdateDownloadRouteMode.OfficialOnly };
            foreach (var (kind, exact, compatible, other) in new[]
                     {
                         (Installed, UpdateExe, "VpnCampusGuard-Setup-v1.9.0-win-x64.exe", PortableZip),
                         (Portable, PortableZip, "VpnCampusGuard-Portable-v1.9.0-win-x64.zip", UpdateExe)
                     })
            {
                var rawDigest = "sha256:" + ValidUpdateHash;
                var exactAsset = (exact.ToUpperInvariant(), rawDigest);
                var compatibleAsset = ((string?)compatible, (string?)null);
                Assert(UpdateService.SelectReleaseAsset([compatibleAsset, exactAsset], kind, true) == (exactAsset.Item1, ValidUpdateHash));
                Assert(UpdateService.SelectReleaseAsset([exactAsset], kind, false) == (exactAsset.Item1, null));
                var invalid = new[] { "foo/bar", @"foo\bar", "foo bar", "foo..bar", "" }
                    .Select(middle => ((string?)exact.Replace("-win-x64", $"-{middle}-win-x64", StringComparison.Ordinal), (string?)rawDigest))
                    .Append((other, rawDigest)).ToArray();
                Assert(UpdateService.SelectReleaseAsset(invalid, kind, true) == (null, null));
                Assert(UpdateService.SelectReleaseAsset(invalid.Append(compatibleAsset), kind, true) == (compatible, null));

                using (var missing = new UpdateService(paths, new UpdateTestHandler(req =>
                       {
                           Assert(req.RequestUri!.Host == "api.github.com");
                           return UpdateJson(ReleaseData(assetName: other, includeAssets: false));
                       }), distributionProvider: () => kind))
                {
                    var release = (await missing.CheckForUpdateAsync(settings, true, default)).Release!;
                    Assert(!release.AssetAvailable && release.AssetFileName is null && release.PackageUrl is null);
                    var download = await missing.DownloadAndVerifyAsync(release, settings, null, default);
                    Assert(download.ReadyPackagePath is null && download.Message.Contains(release.DistributionLabel)
                        && download.Message.Contains("在浏览器打开"));
                    var dialog = new VpnCampusGuard.ViewModels.UpdateDialogViewModel(release, missing, settings,
                        (_, _, _) => throw new InvalidOperationException(), () => throw new InvalidOperationException(),
                        Task.CompletedTask, default);
                    Assert(!dialog.PrimaryCommand.CanExecute(null) && dialog.Status == download.Message);
                }

                var package = kind == Installed ? ValidUpdate : MakePortableZip((PortableExe, ValidUpdate));
                var hash = HashOf(package);
                using var service = new UpdateService(paths, new UpdateTestHandler(req =>
                {
                    var uri = req.RequestUri!;
                    if (uri.Host == "api.github.com")
                        return UpdateJson(ReleaseData(assetName: compatible, url: "https://untrusted.example/package"));
                    Assert(uri.Host == "github.com");
                    if (uri.AbsolutePath.EndsWith("/" + UpdateSums, StringComparison.Ordinal))
                        return UpdateText($"{new string('0', 64)}  {exact}\n{hash}  {compatible}\n{new string('1', 64)}  {other}");
                    Assert(uri.AbsolutePath == new Uri($"{AppVersionInfo.ReleasesPageUrl}/download/{UpdateTag}/{compatible}").AbsolutePath);
                    return UpdateBytes(package);
                }), distributionProvider: () => kind);
                var check = await service.CheckForUpdateAsync(settings, true, default);
                Assert(check.Release is { AssetAvailable: true } && check.Release.AssetFileName == compatible
                    && check.Release.DistributionKind == kind);
                var verified = await service.DownloadAndVerifyAsync(check.Release!, settings, null, default);
                Assert(verified.ReadyPackagePath is not null && verified.Sha256 == hash && verified.DistributionKind == kind);
            }
        }
        finally { DeleteTempWithRetry(root); }
    }

    private static async Task TestPortableUpdateValidation()
    {
        var root = Temp();
        try
        {
            var paths = new AppPaths(root, root);
            var good = MakePortableZip((PortableExe, ValidUpdate), ("runtimes/native.dll", [8, 0]));
            byte[][] corrupt =
            [
                ValidUpdate,
                MakePortableZip((PortableExe, ValidUpdate), ("../evil.exe", ValidUpdate)),
                MakePortableZip((PortableExe, ValidUpdate), (@"C:\evil.exe", ValidUpdate)),
                MakePortableZip((PortableExe, ValidUpdate), (@"\evil.exe", ValidUpdate)),
                MakePortableZip((PortableExe, ValidUpdate), (@"lib\..\evil.exe", ValidUpdate)),
                MakePortableZip((PortableExe, ValidUpdate), ("lib/COM1.dll", [1])),
                MakePortableZip((PortableExe, ValidUpdate), ("lib/. /evil.exe", [1])),
                MakePortableZip((PortableExe, ValidUpdate), (PortableExe.ToUpperInvariant(), ValidUpdate)),
                MakePortableZip((PortableExe, ValidUpdate), ("lib", [1]), ("lib/child", [1])),
                MakePortableZip(("nested/" + PortableExe, ValidUpdate)),
                MakePortableZip((PortableExe, [1, 2])),
                MakePortableZip(Enumerable.Range(0, UpdateService.PortableEntryLimit + 1)
                    .Select(i => ($"entry-{i}", Array.Empty<byte>())).ToArray())
            ];
            var official = new UpdateSettings { DownloadRouteMode = UpdateDownloadRouteMode.OfficialOnly };
            foreach (var bad in corrupt)
            {
                // 故意给坏包提供匹配的校验值，确保文件类型或 ZIP 校验能单独拦住它。
                using var service = new UpdateService(paths, new UpdateTestHandler(req => req.RequestUri!.Host == "api.github.com"
                    ? UpdateJson(ReleaseData(assetName: PortableZip, digest: "sha256:" + HashOf(bad)))
                    : UpdateBytes(bad)), distributionProvider: () => Portable);
                var release = (await service.CheckForUpdateAsync(official, true, default)).Release!;
                var result = await service.DownloadAndVerifyAsync(release, official, null, default);
                Assert(result.ReadyPackagePath is null && !Directory.EnumerateFiles(paths.UpdatesDirectory).Any());
            }

            var hosts = GitHubMirrorCatalog.BuiltInMirrors.Select(m => new Uri(m.Prefix).Host).ToArray();
            var tried = new List<string>();
            using var fallback = new UpdateService(paths, new UpdateTestHandler(req =>
            {
                var uri = req.RequestUri!;
                if (uri.Host == "api.github.com")
                    return UpdateJson(ReleaseData(assetName: PortableZip, digest: "sha256:" + HashOf(good)));
                Assert(uri.AbsolutePath.EndsWith("/" + PortableZip, StringComparison.Ordinal));
                Assert(!Directory.EnumerateFiles(paths.UpdatesDirectory, "*.part").Any());
                tried.Add(uri.Host);
                if (uri.Host == hosts[0]) return UpdateBytes(ValidUpdate);
                if (uri.Host == hosts[1]) return UpdateBytes(MakePortableZip((PortableExe, ValidUpdate)));
                Assert(uri.Host == hosts[2]);
                return UpdateBytes(good);
            }), distributionProvider: () => Portable);
            var settings = new UpdateSettings();
            var latest = (await fallback.CheckForUpdateAsync(settings, true, default)).Release!;
            var download = await fallback.DownloadAndVerifyAsync(latest, settings, null, default);
            Assert(tried.SequenceEqual(hosts.Take(3)) && download.DistributionKind == Portable && download.Sha256 == HashOf(good));
            Assert(download.ReadyPackagePath is { } ready && Path.GetFileName(ready) == $"VpnCampusGuard-Portable-{UpdateTag}.ready.zip"
                && File.ReadAllBytes(ready).SequenceEqual(good));
            Assert(!Directory.EnumerateFiles(paths.UpdatesDirectory, "*.part").Any());
        }
        finally { DeleteTempWithRetry(root); }
    }

    private static async Task TestUpdateFailover()
    {
        var root = Temp();
        try
        {
            var paths = new AppPaths(root, root);
            var hosts = GitHubMirrorCatalog.BuiltInMirrors.Select(m => new Uri(m.Prefix).Host).ToArray();
            var tried = new List<string>();
            using var service = new UpdateService(paths, new UpdateTestHandler(request =>
            {
                var uri = request.RequestUri!;
                tried.Add(uri.Host);
                if (uri.AbsolutePath.EndsWith("/latest", StringComparison.Ordinal))
                {
                    Assert(request.Headers.UserAgent.ToString() == $"{AppVersionInfo.GitHubRepo}/{AppVersionInfo.CurrentVersion}");
                    Assert(request.Headers.Accept.Single().MediaType == "application/vnd.github+json");
                    if (uri.Host == "api.github.com") return Status(HttpStatusCode.Forbidden);
                    if (uri.Host == hosts[0]) return Status(HttpStatusCode.InternalServerError);
                    return UpdateJson(ReleaseData(digest: "sha256:" + new string('0', 64), url: "https://untrusted.example/update.exe"));
                }
                if (uri.AbsolutePath.EndsWith("/" + UpdateSums, StringComparison.Ordinal))
                {
                    Assert(uri.Host == "github.com");
                    return UpdateText($"{ValidUpdateHash}  {UpdateExe}\n{new string('0', 64)}  {PortableZip}");
                }
                Assert(uri.AbsolutePath.EndsWith("/" + UpdateExe, StringComparison.Ordinal));
                Assert(!Directory.EnumerateFiles(paths.UpdatesDirectory, "*.part").Any());
                if (uri.Host == hosts[0])
                {
                    var html = UpdateBytes(ValidUpdate);
                    html.Content.Headers.ContentType = new("text/html");
                    return html;
                }
                if (uri.Host == hosts[1]) return UpdateBytes([1, 2, 3, 4]);
                if (uri.Host == hosts[2]) return UpdateBytes([(byte)'M', (byte)'Z', 99]);
                Assert(uri.Host == hosts[3]);
                return UpdateBytes(ValidUpdate);
            }), () => "1.1.0", distributionProvider: UseInstalled);
            var settings = new UpdateSettings();
            var result = await service.CheckForUpdateAsync(settings, true, default);
            Assert(result.Status == UpdateCheckStatus.Available && result.Release is { MetadataFromOfficialApi: false, OfficialSha256: null }
                && new Uri(result.Release.PackageUrl!).Host == "github.com" && new Uri(result.Release.HtmlUrl).Host == "github.com");
            Assert(tried.SequenceEqual(new[] { "api.github.com", hosts[0], hosts[1] }));
            tried.Clear();
            var reports = new List<UpdateDownloadProgress>();
            var download = await service.DownloadAndVerifyAsync(result.Release!, settings, new InlineUpdateProgress(reports.Add), default);
            Assert(tried.SequenceEqual(new[] { "github.com", hosts[0], hosts[1], hosts[2], hosts[3] }));
            Assert(download.ReadyPackagePath is { } path && Path.GetFileName(path) == $"VpnCampusGuard-Setup-{UpdateTag}.ready.exe" && download.DistributionKind == Installed
                && Path.GetDirectoryName(path) == paths.UpdatesDirectory && File.ReadAllBytes(path).SequenceEqual(ValidUpdate));
            Assert(!Directory.EnumerateFiles(paths.UpdatesDirectory, "*.part").Any());
            Assert(reports.Count(p => p.Message.Contains("正在切换至")) == 3 && reports.Last().Percentage == 100);
            Assert(File.ReadAllText(Directory.EnumerateFiles(paths.LogsDirectory).Single()).Contains("文件校验不一致"));
        }
        finally { DeleteTempWithRetry(root); }
    }

    private static async Task TestUpdateHashTrust()
    {
        var root = Temp();
        try
        {
            var paths = new AppPaths(root, root);
            var official = new UpdateSettings { DownloadRouteMode = UpdateDownloadRouteMode.OfficialOnly };
            using (var svc = new UpdateService(paths, new UpdateTestHandler(req =>
            {
                var uri = req.RequestUri!;
                if (uri.Host == "api.github.com") return UpdateJson(ReleaseData(digest: "sha256:" + ValidUpdateHash.ToLowerInvariant()));
                if (uri.Host == "github.com" && uri.AbsolutePath.EndsWith("/" + UpdateExe, StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://release-assets.githubusercontent.com/example") } };
                Assert(uri.Host == "release-assets.githubusercontent.com");
                return UpdateBytes(ValidUpdate);
            }), distributionProvider: UseInstalled))
            {
                var check = await svc.CheckForUpdateAsync(official, true, default);
                Assert(check.Release is { MetadataFromOfficialApi: true, OfficialSha256: not null });
                Assert((await svc.DownloadAndVerifyAsync(check.Release!, official, null, default)).ReadyPackagePath is not null);
            }

            // 官方返回 200 但校验内容无效时，绝不回退镜像，直接拒绝自动更新。
            {
                var mirrorsTried = 0;
                using var svc = new UpdateService(paths, new UpdateTestHandler(req =>
                {
                    var uri = req.RequestUri!;
                    if (uri.Host == "api.github.com") return UpdateJson(ReleaseData(digest: "sha256:short"));
                    Assert(uri.AbsolutePath.EndsWith("/" + UpdateSums, StringComparison.Ordinal));
                    if (uri.Host == "github.com")
                        return UpdateText("bad hash");
                    mirrorsTried++;
                    return UpdateText($"{ValidUpdateHash}  {UpdateExe}");
                }), distributionProvider: UseInstalled);
                var settings = new UpdateSettings();
                var check = await svc.CheckForUpdateAsync(settings, true, default);
                var result = await svc.DownloadAndVerifyAsync(check.Release!, settings, null, default);
                Assert(result.ReadyPackagePath is null && result.Message.Contains("在浏览器打开"));
                Assert(mirrorsTried == 0);
            }

            // 官方不可达时允许经镜像获取 SHA256SUMS.txt，多独立镜像交叉一致才放行并完成下载校验。
            {
                var hosts = GitHubMirrorCatalog.BuiltInMirrors.Select(m => new Uri(m.Prefix).Host).ToArray();
                var checksumMirrors = new List<string>();
                using var svc = new UpdateService(paths, new UpdateTestHandler(req =>
                {
                    var uri = req.RequestUri!;
                    if (uri.Host == "api.github.com") return Status(HttpStatusCode.Forbidden);
                    if (uri.AbsolutePath.EndsWith("/latest", StringComparison.Ordinal))
                        return UpdateJson(ReleaseData());
                    if (uri.AbsolutePath.EndsWith("/" + UpdateSums, StringComparison.Ordinal))
                    {
                        if (uri.Host == "github.com") throw new HttpRequestException(HttpRequestError.ConnectionError, "offline");
                        checksumMirrors.Add(uri.Host);
                        return UpdateText($"{ValidUpdateHash}  {UpdateExe}");
                    }
                    Assert(uri.AbsolutePath.EndsWith("/" + UpdateExe, StringComparison.Ordinal));
                    return UpdateBytes(ValidUpdate);
                }), distributionProvider: UseInstalled);
                var settings = new UpdateSettings();
                var check = await svc.CheckForUpdateAsync(settings, true, default);
                var result = await svc.DownloadAndVerifyAsync(check.Release!, settings, null, default);
                Assert(result.ReadyPackagePath is { } ready && File.Exists(ready) && result.Message.Contains("国内加速节点"));
                Assert(checksumMirrors.Count == 2 && checksumMirrors[0] == hosts[0] && checksumMirrors[1] == hosts[1]);
                UpdateService.TryDelete(result.ReadyPackagePath!);
            }

            // 只有一个镜像返回校验值，或官方明确没有校验表时，不能放行。
            foreach (var officialResult in new[] { "network", "missing", "server-error" })
            {
                var mirrorRequests = 0;
                using var svc = new UpdateService(paths, new UpdateTestHandler(req =>
                {
                    var uri = req.RequestUri!;
                    if (uri.Host == "api.github.com") return UpdateJson(ReleaseData());
                    Assert(uri.AbsolutePath.EndsWith("/" + UpdateSums, StringComparison.Ordinal));
                    if (uri.Host == "github.com")
                    {
                        if (officialResult == "missing") return Status(HttpStatusCode.NotFound);
                        if (officialResult == "server-error") return Status(HttpStatusCode.ServiceUnavailable);
                        throw new HttpRequestException(HttpRequestError.ConnectionError, "offline");
                    }
                    return ++mirrorRequests == 1 ? UpdateText($"{ValidUpdateHash}  {UpdateExe}") : Status(HttpStatusCode.NotFound);
                }), distributionProvider: UseInstalled);
                var settings = new UpdateSettings();
                var check = await svc.CheckForUpdateAsync(settings, true, default);
                var result = await svc.DownloadAndVerifyAsync(check.Release!, settings, null, default);
                Assert(result.ReadyPackagePath is null && result.Message.Contains("在浏览器打开"));
                Assert(mirrorRequests == (officialResult == "missing" ? 0 : GitHubMirrorCatalog.BuiltInMirrors.Count));
            }

            // 官方不可达且不同镜像返回的校验值不一致时，判定劫持风险并拒绝自动更新。
            {
                var hosts = GitHubMirrorCatalog.BuiltInMirrors.Select(m => new Uri(m.Prefix).Host).ToArray();
                using var svc = new UpdateService(paths, new UpdateTestHandler(req =>
                {
                    var uri = req.RequestUri!;
                    if (uri.Host == "api.github.com") return Status(HttpStatusCode.Forbidden);
                    if (uri.AbsolutePath.EndsWith("/latest", StringComparison.Ordinal))
                        return UpdateJson(ReleaseData());
                    Assert(uri.AbsolutePath.EndsWith("/" + UpdateSums, StringComparison.Ordinal));
                    if (uri.Host == "github.com") throw new HttpRequestException(HttpRequestError.ConnectionError, "offline");
                    var hash = uri.Host == hosts[0] ? ValidUpdateHash : new string('A', 64);
                    return UpdateText($"{hash}  {UpdateExe}");
                }), distributionProvider: UseInstalled);
                var settings = new UpdateSettings();
                var check = await svc.CheckForUpdateAsync(settings, true, default);
                var result = await svc.DownloadAndVerifyAsync(check.Release!, settings, null, default);
                Assert(result.ReadyPackagePath is null && result.Message.Contains("不一致") && result.Message.Contains("在浏览器打开"));
            }
        }
        finally { DeleteTempWithRetry(root); }
    }

    private static async Task TestUpdateReleaseFiltering()
    {
        var legacy = JsonSerializer.Deserialize<AppConfig>("""{"SchemaVersion":1}""", AppConfig.JsonOptions)!;
        legacy.Normalize();
        Assert(legacy.SchemaVersion == 1 && legacy.Update is { AutoCheckOnStartup: true, IncludePrerelease: false,
            DownloadRouteMode: UpdateDownloadRouteMode.AutoMirrorFallback, CustomMirrorPrefix: "", SkippedVersion: null });
        var nullUpdate = JsonSerializer.Deserialize<AppConfig>("""{"Update":null}""", AppConfig.JsonOptions)!;
        nullUpdate.Normalize();
        Assert(nullUpdate.Update.AutoCheckOnStartup);
        legacy.Update = new() { DownloadRouteMode = (UpdateDownloadRouteMode)100, CustomMirrorPrefix = " https://mirror.example/ ",
            SkippedVersion = "  " };
        legacy.Normalize();
        Assert(legacy.Update is { DownloadRouteMode: UpdateDownloadRouteMode.AutoMirrorFallback,
            CustomMirrorPrefix: "https://mirror.example/", SkippedVersion: null });

        var root = Temp();
        try
        {
            foreach (var forbiddenStable in new[] { ReleaseData("v3.0.0", draft: true), ReleaseData("v3.0.0", pre: true),
                         ReleaseData("v3.0.0-beta.1"), ReleaseData("v03.0.0") })
            {
                using var invalid = new UpdateService(new AppPaths(root, root), new UpdateTestHandler(req =>
                    req.RequestUri!.Host == "api.github.com" ? UpdateJson(forbiddenStable) : Status(HttpStatusCode.NotFound)));
                var filtered = await invalid.CheckForUpdateAsync(new() { DownloadRouteMode = UpdateDownloadRouteMode.OfficialOnly }, true, default);
                Assert(filtered.Release is null);
            }

            using var svc = new UpdateService(new AppPaths(root, root), new UpdateTestHandler(req =>
            {
                Assert(req.RequestUri!.Host == "api.github.com");
                return req.RequestUri.Query == "?per_page=10"
                    ? UpdateJson(new[] { ReleaseData("v9.0.0", draft: true), ReleaseData("bogus"), ReleaseData("v2.0.0-beta.2", pre: true),
                        ReleaseData("v2.0.0-beta.10"), ReleaseData(), ReleaseData("v1.1.0") })
                    : UpdateJson(ReleaseData());
            }));
            var settings = new UpdateSettings { SkippedVersion = " 1.9.0 " };
            Assert((await svc.CheckForUpdateAsync(settings, false, default)).Status == UpdateCheckStatus.Skipped);
            Assert((await svc.CheckForUpdateAsync(settings, true, default)).Release is { TagName: UpdateTag, IsPrerelease: false });
            settings.IncludePrerelease = true;
            settings.SkippedVersion = "V2.0.0-BETA.10";
            Assert((await svc.CheckForUpdateAsync(settings, false, default)).Status == UpdateCheckStatus.Skipped);
            Assert((await svc.CheckForUpdateAsync(settings, true, default)).Release is { TagName: "v2.0.0-beta.10", IsPrerelease: true });
        }
        finally { DeleteTempWithRetry(root); }
    }

    private static async Task TestUpdateReleaseFallback()
    {
        var root = Temp();
        try
        {
            var settings = new UpdateSettings { DownloadRouteMode = UpdateDownloadRouteMode.OfficialOnly };
            foreach (var atom in new[] { false, true })
            foreach (var kind in new[] { Installed, Portable })
            {
                using var svc = new UpdateService(new AppPaths(root, root), new UpdateTestHandler(req =>
                {
                    var uri = req.RequestUri!;
                    if (uri.Host == "api.github.com") return Status(HttpStatusCode.Forbidden);
                    if (uri.AbsolutePath.EndsWith("/latest", StringComparison.Ordinal))
                    {
                        var location = new Uri(AppVersionInfo.ReleasesPageUrl + "/tag/" + (atom ? "v2.0.0-beta.1" : UpdateTag));
                        return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = location } };
                    }
                    Assert(atom && uri.AbsolutePath.EndsWith(".atom", StringComparison.Ordinal));
                    return UpdateText($"""
                        <feed xmlns="http://www.w3.org/2005/Atom">
                          <entry><link href="{AppVersionInfo.ReleasesPageUrl}/tag/v9.0.0-alpha"/></entry>
                          <entry><link href="{AppVersionInfo.ReleasesPageUrl}/tag/{UpdateTag}"/><title>Release title</title><content type="html">&lt;p&gt;修复问题&amp;amp;优化体验&lt;/p&gt;</content></entry>
                          <entry><link href="{AppVersionInfo.ReleasesPageUrl}/tag/v1.1.0"/></entry>
                        </feed>
                        """, "application/atom+xml");
                }), distributionProvider: () => kind);
                var result = await svc.CheckForUpdateAsync(settings, true, default);
                Assert(result.Release is { TagName: UpdateTag, MetadataFromOfficialApi: false, OfficialSha256: null, AssetAvailable: true }
                    && result.Release.DistributionKind == kind && result.Release.AssetFileName == (kind == Installed ? UpdateExe : PortableZip));
                Assert(!atom || (result.Release!.Title == "Release title" && result.Release.Notes == "修复问题&优化体验"));
            }
        }
        finally { DeleteTempWithRetry(root); }
    }

    private static async Task TestUpdateCancellation()
    {
        var root = Temp();
        try
        {
            var paths = new AppPaths(root, root);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var svc = new UpdateService(paths, new UpdateTestHandler(req => req.RequestUri!.Host == "api.github.com"
                ? UpdateJson(ReleaseData(digest: "sha256:" + ValidUpdateHash))
                : UpdateBytes(ValidUpdate)), distributionProvider: UseInstalled);
            var settings = new UpdateSettings();
            var release = (await svc.CheckForUpdateAsync(settings, true, stop.Token)).Release!;
            var observedPart = false;
            try
            {
                await svc.DownloadAndVerifyAsync(release, settings, new InlineUpdateProgress(p =>
                {
                    if (p.BytesReceived == 0) return;
                    observedPart = Directory.EnumerateFiles(paths.UpdatesDirectory, "*.part").Any();
                    stop.Cancel();
                }), stop.Token);
                Assert(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Assert(observedPart && !Directory.EnumerateFiles(paths.UpdatesDirectory).Any());
        }
        finally { DeleteTempWithRetry(root); }
    }

    private static async Task TestUpdateInstaller()
    {
        var root = Temp();
        try
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, "测试 ' [版本]")).FullName;
            var paths = new AppPaths(root, dir);
            Directory.CreateDirectory(paths.UpdatesDirectory);
            var target = Path.Combine(dir, PortableExe);
            var ready = Path.Combine(paths.UpdatesDirectory, $"VpnCampusGuard-Setup-{UpdateTag}.ready.exe");
            Assert(!UpdateInstaller.CheckInstallPreconditions(null, Portable).Success
                && !UpdateInstaller.CheckInstallPreconditions(target, Installed).Success);
            File.WriteAllBytes(target, ValidUpdate);
            Assert(UpdateInstaller.DetectDistributionKind(null) == Portable);
            Assert(UpdateInstaller.DetectDistributionKind(target) == Portable);
            var marker = Path.Combine(dir, AppVersionInfo.InstallMarkerFileName);
            Directory.CreateDirectory(marker);
            Assert(UpdateInstaller.DetectDistributionKind(target) == Portable);
            Directory.Delete(marker);
            foreach (var file in new[] { marker, Path.Combine(dir, AppVersionInfo.UninstallerFileName) })
            {
                File.WriteAllText(file, "");
                Assert(UpdateInstaller.DetectDistributionKind(target) == Installed);
                File.Delete(file);
            }
            Assert(UpdateInstaller.CheckInstallPreconditions(target, Installed).Success
                && UpdateInstaller.CheckInstallPreconditions(target, Portable).Success
                && Directory.EnumerateFiles(dir).Count() == 1);
            File.WriteAllBytes(ready, ValidUpdate);
            File.WriteAllBytes(target + ".bak", ValidUpdate);
            File.WriteAllText(Path.Combine(paths.UpdatesDirectory, "old.part"), "");
            File.WriteAllText(Path.Combine(paths.UpdatesDirectory, "old.ready.zip"), "");
            Directory.CreateDirectory(Path.Combine(paths.UpdatesDirectory, "staging-old"));
            var start = UpdateInstaller.Prepare(paths, target, ready, ValidUpdateHash, Installed);
            try
            {
                UpdateInstaller.Prepare(paths, target, ready, ValidUpdateHash, Portable);
                Assert(false);
            }
            catch (InvalidDataException) { }
            var protectedTarget = Path.Combine(paths.DataDirectory, PortableExe);
            var zip = Path.Combine(paths.UpdatesDirectory, $"VpnCampusGuard-Portable-{UpdateTag}.ready.zip");
            File.WriteAllBytes(protectedTarget, ValidUpdate);
            File.WriteAllBytes(zip, MakePortableZip((PortableExe, ValidUpdate)));
            try
            {
                UpdateInstaller.Prepare(paths, protectedTarget, zip, HashOf(File.ReadAllBytes(zip)), Portable);
                Assert(false);
            }
            catch (InvalidDataException) { }
            var script = start.Environment["VCG_UPDATE_SCRIPT"]!;
            var bytes = File.ReadAllBytes(script);
            Assert(bytes.All(b => b < 128) && Encoding.UTF8.GetString(bytes) == UpdateInstaller.BuildApplyScriptContent());
            Assert(start.RedirectStandardInput && start.RedirectStandardOutput && start.Environment["VCG_UPDATE_TARGET"] == target
                && start.Environment["VCG_UPDATE_KIND"] == "Installed");
            var body = Encoding.ASCII.GetString(bytes);
            foreach (var text in new[] { "GetProcessById($TargetPid)", "WaitForExit(250)", "Elapsed.TotalSeconds -ge 30",
                         "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS", "/DIR=",
                         "ZipFile]::OpenRead", "ZIP path escapes staging", ".update_backup", "Rollback failed:" })
                Assert(body.Contains(text, StringComparison.Ordinal));
            await TestSetupArgumentQuoting(start, dir);
            var log = start.Environment["VCG_UPDATE_LOG"]!;
            File.WriteAllText(log, "saved");
            var backup = Directory.CreateDirectory(Path.Combine(dir, UpdateInstaller.BackupDirectoryName)).FullName;
            var pending = Path.Combine(backup, ".pending");
            File.WriteAllText(pending, "");
            UpdateInstaller.CleanupStaleArtifacts(paths, target);
            Assert(File.Exists(target) && File.Exists(protectedTarget) && File.Exists(pending) && !File.Exists(target + ".bak")
                && Directory.EnumerateFileSystemEntries(paths.UpdatesDirectory).SequenceEqual(new[] { log }));
        }
        finally { DeleteTempWithRetry(root); }
    }

    private static async Task TestSetupArgumentQuoting(ProcessStartInfo prepared, string directory)
    {
        // 只执行已生成脚本中的参数函数，不启动安装器或修改系统。
        const string command = """
            $ErrorActionPreference = 'Stop'
            $tokens = $null
            $errors = $null
            $ast = [Management.Automation.Language.Parser]::ParseFile($env:VCG_UPDATE_SCRIPT, [ref]$tokens, [ref]$errors)
            if ($errors.Count -ne 0) { throw ($errors | Out-String) }
            $fn = $ast.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-SetupArguments' }, $false)
            . ([scriptblock]::Create($fn.Extent.Text))
            foreach ($path in @($env:VCG_TEST_DIR, ($env:VCG_TEST_DIR + '\'), 'quote"check')) {
                [Console]::WriteLine([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes((Get-SetupArguments $path))))
            }
            """;
        var start = new ProcessStartInfo(prepared.FileName) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) })
            start.ArgumentList.Add(arg);
        start.Environment["VCG_UPDATE_SCRIPT"] = prepared.Environment["VCG_UPDATE_SCRIPT"];
        start.Environment["VCG_TEST_DIR"] = directory;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        const string prefix = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS \"/DIR=";
        Assert(process.ExitCode == 0 && output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => Encoding.UTF8.GetString(Convert.FromBase64String(line)))
            .SequenceEqual(new[] { prefix + directory + "\"", prefix + directory + "\\\\\"", prefix + "quote\\\"check\"" }));
    }

    private static Task TestUpdateRollback() => RunPortableApplyTest(rollback: true);

    private static Task TestUpdateInstallSuccess() => RunPortableApplyTest(rollback: false);

    private static async Task RunPortableApplyTest(bool rollback)
    {
        var root = Temp();
        try
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, "便携 ' [测试]")).FullName;
            var paths = new AppPaths(root, dir);
            Directory.CreateDirectory(paths.UpdatesDirectory);
            File.WriteAllText(paths.ConfigFilePath, "keep config");
            var exe = Path.Combine(dir, PortableExe);
            var whoami = File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "whoami.exe"));
            var oldExe = rollback ? whoami : ValidUpdate;
            File.WriteAllBytes(exe, oldExe);
            File.WriteAllText(Path.Combine(dir, "old.dll"), "old");
            var oldFolder = Directory.CreateDirectory(Path.Combine(dir, "旧目录")).FullName;
            File.WriteAllText(Path.Combine(oldFolder, "keep.txt"), "old subfolder");

            var zip = MakePortableZip((PortableExe, rollback ? ValidUpdate : whoami), ("new.dll", [8, 0]),
                ("lib/native.dll", [1, 2]));
            var ready = Path.Combine(paths.UpdatesDirectory, $"VpnCampusGuard-Portable-{UpdateTag}.ready.zip");
            File.WriteAllBytes(ready, zip);
            var start = UpdateInstaller.Prepare(paths, exe, ready, HashOf(zip), Portable);
            var (code, log) = await RunCommittedHelper(start);
            var backup = Path.Combine(dir, UpdateInstaller.BackupDirectoryName);
            if (rollback)
            {
                if (code != 1 || !log.Contains("Restored the old application files from backup.")
                    || !log.Contains("Restarted the old application."))
                    throw new InvalidOperationException(log);
                Assert(File.ReadAllBytes(exe).SequenceEqual(oldExe) && File.ReadAllText(Path.Combine(dir, "old.dll")) == "old"
                    && File.ReadAllText(Path.Combine(oldFolder, "keep.txt")) == "old subfolder"
                    && !File.Exists(Path.Combine(dir, "new.dll")) && !Directory.Exists(Path.Combine(dir, "lib"))
                    && !Directory.Exists(backup));
            }
            else
            {
                if (code != 0 || !log.Contains("Started the updated application."))
                    throw new InvalidOperationException(log);
                Assert(File.ReadAllBytes(exe).SequenceEqual(whoami) && File.Exists(Path.Combine(dir, "new.dll"))
                    && File.Exists(Path.Combine(dir, "lib", "native.dll")) && !File.Exists(Path.Combine(dir, "old.dll"))
                    && !Directory.Exists(oldFolder) && File.ReadAllBytes(Path.Combine(backup, PortableExe)).SequenceEqual(oldExe)
                    && File.ReadAllText(Path.Combine(backup, "old.dll")) == "old"
                    && File.ReadAllText(Path.Combine(backup, "旧目录", "keep.txt")) == "old subfolder");
            }
            Assert(!Directory.Exists(start.Environment["VCG_UPDATE_STAGING"]) && File.ReadAllText(paths.ConfigFilePath) == "keep config");
            Directory.CreateDirectory(Path.Combine(paths.UpdatesDirectory, "staging-stale"));
            UpdateInstaller.CleanupStaleArtifacts(paths, exe);
            Assert(!Directory.Exists(backup) && !File.Exists(ready)
                && Directory.EnumerateFileSystemEntries(paths.UpdatesDirectory).SequenceEqual(new[] { start.Environment["VCG_UPDATE_LOG"]! }));
        }
        finally { DeleteTempWithRetry(root); }
    }

    private static async Task TestInstalledUpdateTamper()
    {
        var root = Temp();
        try
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, "安装 ' [验证]")).FullName;
            var paths = new AppPaths(root, dir);
            Directory.CreateDirectory(paths.UpdatesDirectory);
            var target = Path.Combine(dir, PortableExe);
            File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), target);
            var oldHash = HashOf(File.ReadAllBytes(target));
            var ready = Path.Combine(paths.UpdatesDirectory, $"VpnCampusGuard-Setup-{UpdateTag}.ready.exe");
            File.WriteAllBytes(ready, ValidUpdate);
            var start = UpdateInstaller.Prepare(paths, target, ready, ValidUpdateHash, Installed);
            File.AppendAllText(start.Environment["VCG_UPDATE_SCRIPT"]!, "\n# changed");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using (var badHelper = Process.Start(start)!)
            {
                Assert(await badHelper.StandardOutput.ReadLineAsync(timeout.Token) is null);
                await badHelper.WaitForExitAsync(timeout.Token);
                Assert(badHelper.ExitCode == 1 && !File.Exists(start.Environment["VCG_UPDATE_LOG"]));
            }

            start = UpdateInstaller.Prepare(paths, target, ready, ValidUpdateHash, Installed);
            File.AppendAllText(ready, "changed package");
            var (code, log) = await RunCommittedHelper(start);
            Assert(code == 1 && log.Contains("The verified update file changed.") && log.Contains("Restarted the old application.")
                && HashOf(File.ReadAllBytes(target)) == oldHash);
        }
        finally { DeleteTempWithRetry(root); }
    }

    private static async Task<(int Code, string Log)> RunCommittedHelper(ProcessStartInfo start)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var oldProcess = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/D /Q")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true };
        using var previous = Process.Start(oldProcess)!;
        start.Environment["VCG_UPDATE_PID"] = previous.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var installer = Process.Start(start)!;
        var signal = await installer.StandardOutput.ReadLineAsync(timeout.Token);
        if (signal != "READY")
            throw new InvalidOperationException($"Update helper did not send READY: {signal ?? "<EOF>"}");
        try
        {
            await installer.StandardInput.WriteLineAsync("APPLY");
            installer.StandardInput.Close();
            Assert(!previous.HasExited && !installer.HasExited);
        }
        finally { previous.StandardInput.Close(); }
        await previous.WaitForExitAsync(timeout.Token);
        await installer.WaitForExitAsync(timeout.Token);
        return (installer.ExitCode, File.ReadAllText(start.Environment["VCG_UPDATE_LOG"]!));
    }

    private static string HashOf(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static byte[] MakePortableZip(params (string Name, byte[] Data)[] entries)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in entries)
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write(data);
            }
        }
        return output.ToArray();
    }

    private static void DeleteTempWithRetry(string root)
    {
        for (var i = 0; i < 20; i++)
        {
            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
                return;
            }
            catch (Exception ex) when (i < 19 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static object ReleaseData(string tag = UpdateTag, bool draft = false, bool pre = false, string? digest = null,
        string? url = null, string? assetName = null, bool includeAssets = true) => new
    {
        tag_name = tag, draft, prerelease = pre, name = "Release title", body = "Release notes", published_at = "2026-01-01T00:00:00Z",
        html_url = url, assets = includeAssets
            ? (object)new[] { new { name = assetName ?? UpdateExe, digest, browser_download_url = url },
                new { name = UpdateSums, digest = (string?)null, browser_download_url = url } }
            : Array.Empty<object>()
    };
    private static HttpResponseMessage Status(HttpStatusCode code) => new(code);
    private static HttpResponseMessage UpdateJson(object value) => UpdateText(JsonSerializer.Serialize(value), "application/json");
    private static HttpResponseMessage UpdateText(string text, string mediaType = "text/plain") =>
        new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, mediaType) };
    private static HttpResponseMessage UpdateBytes(byte[] bytes) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } }
    };

    private sealed class UpdateTestHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(reply(request));
        }
    }

    private sealed class InlineUpdateProgress(Action<UpdateDownloadProgress> report) : IProgress<UpdateDownloadProgress>
    {
        public void Report(UpdateDownloadProgress value) => report(value);
    }
}
