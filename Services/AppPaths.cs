using System.Globalization;
using System.IO;
using VpnCampusGuard.Native;

namespace VpnCampusGuard.Services;

/// <summary>
/// 集中式运行时路径管理器。
/// 统一将配置、日志与崩溃记录收敛至当前 Windows 用户主目录下的专属文件夹（%USERPROFILE%\VpnCampusGuard\），
/// 原地更新时仅在程序目录使用写权限探针和程序备份。
/// </summary>
internal sealed class AppPaths
{
    internal const string AppFolderName = "VpnCampusGuard";
    internal const string ConfigFileName = "config.json";
    internal const string LogsFolderName = "logs";

    public static AppPaths Current { get; } = CreateDefault();

    public string UserProfileDirectory { get; }
    public string DataDirectory { get; }
    public string ConfigFilePath { get; }
    public string LogsDirectory { get; }
    public string UpdatesDirectory { get; }
    public string NetworkLockLedgerPath { get; }
    public string EmergencyNetworkUnlockScriptPath { get; }

    /// <summary>
    /// 可执行文件所在目录，用于定位程序、原地更新和读取旧版 config.json。
    /// </summary>
    public string ExecutableDirectory { get; }
    public string LegacyConfigFilePath { get; }

    internal AppPaths(string userProfileDirectory, string executableDirectory)
    {
        UserProfileDirectory = Path.GetFullPath(userProfileDirectory);
        DataDirectory = Path.Combine(UserProfileDirectory, AppFolderName);
        ConfigFilePath = Path.Combine(DataDirectory, ConfigFileName);
        LogsDirectory = Path.Combine(DataDirectory, LogsFolderName);
        UpdatesDirectory = Path.Combine(DataDirectory, "updates");
        NetworkLockLedgerPath = Path.Combine(DataDirectory, "network_lock_state.json");
        EmergencyNetworkUnlockScriptPath = Path.Combine(DataDirectory, "应急解除网络锁定.bat");
        ExecutableDirectory = string.IsNullOrWhiteSpace(executableDirectory)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(executableDirectory);
        LegacyConfigFilePath = Path.Combine(ExecutableDirectory, ConfigFileName);
    }

    public static AppPaths CreateDefault()
    {
        var userProfile = ResolveCurrentUserProfileDirectory();
        var exeDir = ResolveExecutableDirectory();
        return new AppPaths(userProfile, exeDir);
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }

    public string GetDailyLogFilePath(DateTimeOffset timestamp) =>
        Path.Combine(LogsDirectory, $"guard-{timestamp.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log");

    public string GetCrashLogFilePath(DateTimeOffset timestamp) =>
        Path.Combine(LogsDirectory, $"crash-{timestamp.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log");

    /// <summary>
    /// 判断配置路径是否需要从旧版程序目录执行一次性迁移（仅在目标配置尚不存在且源路径不同时生效）。
    /// </summary>
    public bool HasDistinctLegacyConfig()
    {
        try
        {
            if (string.Equals(Path.GetFullPath(LegacyConfigFilePath), Path.GetFullPath(ConfigFilePath), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return File.Exists(LegacyConfigFilePath);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    internal static string ResolveCurrentUserProfileDirectory()
    {
        string?[] candidates =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetEnvironmentVariable("USERPROFILE"),
            CombineHomeDriveAndPath(),
            TryGetProfileFromLocalAppData()
        ];

        string? fallbackNonEmpty = null;
        foreach (var raw in candidates)
        {
            var normalized = NormalizeDirectory(raw);
            if (normalized is null)
            {
                continue;
            }

            fallbackNonEmpty ??= normalized;
            if (!IsSystemProfileDirectory(normalized))
            {
                return normalized;
            }
        }

        // 若进程意外落入 systemprofile / ServiceProfiles 上下文，尝试定位当前交互登录用户的真实主目录。
        var activeConsoleProfile = NormalizeDirectory(UserProfileNative.TryGetActiveConsoleUserProfileDirectory());
        if (activeConsoleProfile is not null && !IsSystemProfileDirectory(activeConsoleProfile))
        {
            return activeConsoleProfile;
        }

        var localAppData = NormalizeDirectory(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        if (localAppData is not null && !IsSystemProfileDirectory(localAppData))
        {
            return localAppData;
        }

        return fallbackNonEmpty ?? Path.GetTempPath();
    }

    internal static bool IsSystemProfileDirectory(string path)
    {
        var normalized = path.Replace('/', '\\').TrimEnd('\\');
        return normalized.Contains(@"\Windows\System32\config\systemprofile", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains(@"\Windows\SysWOW64\config\systemprofile", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains(@"\Windows\ServiceProfiles\", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(@"\Users\Default", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveExecutableDirectory()
    {
        var processDir = Path.GetDirectoryName(Environment.ProcessPath);
        return NormalizeDirectory(processDir)
            ?? NormalizeDirectory(AppContext.BaseDirectory)
            ?? Environment.CurrentDirectory;
    }

    private static string? CombineHomeDriveAndPath()
    {
        var drive = Environment.GetEnvironmentVariable("HOMEDRIVE");
        var homePath = Environment.GetEnvironmentVariable("HOMEPATH");
        if (string.IsNullOrWhiteSpace(drive) || string.IsNullOrWhiteSpace(homePath))
        {
            return null;
        }
        return drive.Trim() + homePath.Trim();
    }

    private static string? TryGetProfileFromLocalAppData()
    {
        var local = NormalizeDirectory(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        if (local is null)
        {
            return null;
        }
        // 标准结构为 <UserProfile>\AppData\Local
        var appData = Directory.GetParent(local);
        if (appData is null || !appData.Name.Equals("AppData", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return appData.Parent?.FullName;
    }

    private static string? NormalizeDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }
        try
        {
            var full = Path.GetFullPath(path.Trim().Trim('"'));
            return Path.IsPathFullyQualified(full) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }
}
