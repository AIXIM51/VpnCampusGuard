using System.Reflection;

namespace VpnCampusGuard.Contracts;

/// <summary>
/// 应用版本号统一读取入口（单一版本源：VpnCampusGuard.csproj 的 VersionPrefix / VersionSuffix）。
/// </summary>
public static class AppVersionInfo
{
    public static string CurrentVersion { get; } = ResolveCurrentVersion(typeof(AppVersionInfo).Assembly);

    public static string DisplayVersion => FormatDisplayVersion(CurrentVersion);

    public static string NormalizeVersion(string? rawVersion)
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            return "0.0.0";
        }

        var trimmed = rawVersion.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..].Trim();
        }

        var plusIndex = trimmed.IndexOf('+');
        if (plusIndex >= 0)
        {
            trimmed = trimmed[..plusIndex].Trim();
        }

        return string.IsNullOrWhiteSpace(trimmed) ? "0.0.0" : trimmed;
    }

    public static string FormatDisplayVersion(string? rawVersion) => $"v{NormalizeVersion(rawVersion)}";

    private static string ResolveCurrentVersion(Assembly assembly)
    {
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            return NormalizeVersion(informational);
        }

        var version = assembly.GetName().Version;
        if (version is not null)
        {
            var build = version.Build >= 0 ? version.Build : 0;
            return $"{version.Major}.{version.Minor}.{build}";
        }

        return "0.0.0";
    }
}
