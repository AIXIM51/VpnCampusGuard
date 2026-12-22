using System.Globalization;
using System.IO;
using System.Text.Json;
using VpnCampusGuard.Contracts;

namespace VpnCampusGuard.Services;

internal sealed class ConfigStore
{
    private readonly object _sync = new();
    private readonly AppPaths _paths;

    public ConfigStore() : this(AppPaths.Current)
    {
    }

    internal ConfigStore(AppPaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        try
        {
            _paths.EnsureDirectories();
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            // 启动阶段若目录暂时不可创建，延迟到读写时再记录错误并优雅降级。
        }
    }

    public AppPaths Paths => _paths;
    public string DataDirectory => _paths.DataDirectory;
    public string ConfigFilePath => _paths.ConfigFilePath;
    public string LogsDirectory => _paths.LogsDirectory;

    public AppConfig Load(GuardLogger logger)
    {
        lock (_sync)
        {
            TryMigrateLegacyConfig(logger);

            try
            {
                using var stream = File.OpenRead(_paths.ConfigFilePath);
                var config = JsonSerializer.Deserialize<AppConfig>(stream, AppConfig.JsonOptions)
                    ?? throw new JsonException("配置文件的根节点不能为 null。");
                Normalize(config);
                return config;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is JsonException || IsFileError(ex))
            {
                // 备份失败时保留原文件，避免回退默认配置时覆盖它。
                var fallback = AppConfig.CreateDefault();
                var timestamp = DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
                var backup = $"{_paths.ConfigFilePath}.bak.{timestamp}";
                for (var suffix = 1; File.Exists(backup); suffix++)
                    backup = $"{_paths.ConfigFilePath}.bak.{timestamp}.{suffix}";
                try
                {
                    File.Copy(_paths.ConfigFilePath, backup);
                    logger.Write(LogSeverity.Warning, "配置", "读取配置失败，已备份并回退默认配置。", $"{ex.Message} | {backup}");
                }
                catch (Exception backupError) when (IsFileError(backupError))
                {
                    logger.Write(LogSeverity.Warning, "配置", "读取配置失败，已使用内存中的默认配置。",
                        $"{ex.Message} | 备份失败：{backupError.Message}");
                    return fallback;
                }
                return SaveDefault(fallback, logger);
            }
            return SaveDefault(AppConfig.CreateDefault(), logger);
        }
    }

    public void Save(AppConfig config)
    {
        lock (_sync)
        {
            Normalize(config);
            _paths.EnsureDirectories();
            var temp = Path.Combine(_paths.DataDirectory, $".config-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, config, AppConfig.JsonOptions);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, _paths.ConfigFilePath, overwrite: true);
            }
            finally { TryDelete(temp); }
        }
    }

    public static AppConfig Copy(AppConfig config)
    {
        var result = JsonSerializer.Deserialize<AppConfig>(JsonSerializer.SerializeToUtf8Bytes(config, AppConfig.JsonOptions),
            AppConfig.JsonOptions) ?? AppConfig.CreateDefault();
        Normalize(result);
        return result;
    }

    /// <summary>
    /// 一次性平滑迁移：当用户目录尚无 config.json、而程序同级目录存在旧版 config.json 时，
    /// 验证可读后复制到用户目录，避免升级后用户已有规则与外观偏好丢失。
    /// </summary>
    private void TryMigrateLegacyConfig(GuardLogger logger)
    {
        try
        {
            if (File.Exists(_paths.ConfigFilePath) || !_paths.HasDistinctLegacyConfig())
            {
                return;
            }

            AppConfig migrated;
            using (var stream = File.OpenRead(_paths.LegacyConfigFilePath))
            {
                migrated = JsonSerializer.Deserialize<AppConfig>(stream, AppConfig.JsonOptions)
                    ?? throw new JsonException("旧版配置文件根节点为 null。");
            }

            Normalize(migrated);
            Save(migrated);
            logger.Write(LogSeverity.Info, "配置", "已将旧版配置从程序目录平滑迁移至当前用户目录。",
                $"{_paths.LegacyConfigFilePath} -> {_paths.ConfigFilePath}");
        }
        catch (Exception ex) when (ex is JsonException || IsFileError(ex))
        {
            logger.Write(LogSeverity.Warning, "配置", "旧版配置迁移失败，将回退默认配置。",
                $"{_paths.LegacyConfigFilePath} | {ex.Message}");
        }
    }

    private AppConfig SaveDefault(AppConfig config, GuardLogger logger)
    {
        try { Save(config); }
        catch (Exception ex) when (IsFileError(ex))
        {
            logger.Write(LogSeverity.Warning, "配置", "无法写入默认配置。", ex.Message);
        }
        return config;
    }

    private static void Normalize(AppConfig config)
    {
        config.SpecialNetwork?.Rules?.RemoveAll(static rule => rule is null);
        config.VpnDetection?.ProcessRules?.RemoveAll(static rule => rule is null);
        config.VpnDetection?.AdapterOverrides?.RemoveAll(static rule => rule is null);
        config.Normalize();
        if (!Enum.IsDefined(config.ConflictMode))
            config.ConflictMode = ConflictActionMode.AlertOnly;
        if (!Enum.IsDefined(config.VpnDetectionMode))
            config.VpnDetectionMode = VpnDetectionMode.TrafficTakeoverOnly;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (IsFileError(ex)) { }
    }

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;
}
