using System.IO;

namespace VpnCampusGuard.Services;

internal static class VpnExecutablePathPolicy
{
    public static List<string> Normalize(IEnumerable<string?>? values) =>
        (values ?? []).Select(TryNormalize).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static string? TryNormalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(['\r', '\n', '\0', '"', '*', '?']) >= 0
            || !Path.IsPathRooted(value) || !Path.IsPathFullyQualified(value))
            return null;

        try
        {
            var path = Path.GetFullPath(value);
            // 防火墙程序规则使用普通本地路径；拒绝设备路径和备用数据流。
            if (path.Length < 3 || path[1] != ':' || path.AsSpan(2).Contains(':')
                || !IsAllowed(path))
                return null;
            return path;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    private static bool IsAllowed(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path).TrimEnd(' ', '.');
        return Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("VpnCampusGuard", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)
            && !VpnDetector.IsSystemProcess(name)
            && !IsUnder(path, Environment.GetFolderPath(Environment.SpecialFolder.Windows))
            && !IsUnder(path, Environment.GetEnvironmentVariable("SystemRoot"));
    }

    private static bool IsUnder(string path, string? root) => !string.IsNullOrEmpty(root)
        && path.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
}
