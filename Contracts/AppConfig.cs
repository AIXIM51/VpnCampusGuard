using System.Text.Json;
using System.Text.Json.Serialization;
using VpnCampusGuard.Services;

namespace VpnCampusGuard.Contracts;

/// <summary>
/// 应用程序完整持久化配置模型（对应 config.json）。
/// </summary>
public sealed class AppConfig
{
    public int SchemaVersion { get; set; } = 1;

    public AppThemeMode ThemeMode { get; set; } = AppThemeMode.Dark;

    public ConflictActionMode ConflictMode { get; set; } = ConflictActionMode.AutoCloseVpnAndClearProxy;

    public VpnDetectionMode VpnDetectionMode { get; set; } = VpnDetectionMode.TrafficTakeoverOnly;

    /// <summary>低频巡检间隔（毫秒），有效范围 1000 ~ 10000，默认 2000。</summary>
    public int PollingIntervalMs { get; set; } = 2000;

    /// <summary>冲突确认防抖延迟（毫秒），有效范围 300 ~ 500，默认 400。</summary>
    public int DebounceConfirmMs { get; set; } = 400;

    /// <summary>触发冲突告警时是否播放提示音。</summary>
    public bool PlayAlertSound { get; set; } = true;

    /// <summary>检测到前台全屏应用/游戏时自动隐藏悬浮窗（发生冲突时强制置顶显示）。</summary>
    public bool AutoHideOnFullscreen
    {
        get => _autoHideOnFullscreen;
        set
        {
            _autoHideOnFullscreen = value;
            if (!_hasExplicitAutoHide)
                _autoHide.HideOnFullscreenOrGame = value;
        }
    }

    private bool _autoHideOnFullscreen = true;
    private bool _hasExplicitAutoHide;
    private AutoHideSettings _autoHide = new();

    public AutoHideSettings AutoHide
    {
        get => _autoHide;
        set
        {
            _hasExplicitAutoHide = value is not null;
            _autoHide = value ?? new AutoHideSettings { HideOnFullscreenOrGame = _autoHideOnFullscreen };
        }
    }

    /// <summary>是否开启计划任务免 UAC 开机静默自启。</summary>
    public bool AutoStartEnabled { get; set; } = false;

    public bool HasCompletedOnboarding { get; set; } = false;

    public bool KeepAliveWatchdogEnabled { get; set; } = true;

    public FloatingWindowSettings FloatingWindow { get; set; } = new();

    public SpecialNetworkConfig SpecialNetwork { get; set; } = new();

    public VpnDetectionConfig VpnDetection { get; set; } = new();

    public PreemptiveLockSettings PreemptiveLock { get; set; } = new();

    public UpdateSettings Update { get; set; } = new();

    public static AppConfig CreateDefault()
    {
        return new AppConfig
        {
            SchemaVersion = 1,
            ConflictMode = ConflictActionMode.AutoCloseVpnAndClearProxy,
            VpnDetectionMode = VpnDetectionMode.TrafficTakeoverOnly,
            PollingIntervalMs = 2000,
            DebounceConfirmMs = 400,
            PlayAlertSound = true,
            AutoHideOnFullscreen = true,
            AutoStartEnabled = false,
            HasCompletedOnboarding = false,
            PreemptiveLock = new PreemptiveLockSettings(),
            FloatingWindow = new FloatingWindowSettings
            {
                IsVisible = true,
                IsLockedClickThrough = false,
                MiniMascotMode = false,
                MascotBubbleEnabled = true,
                Opacity = 0.92,
                CustomLeft = null,
                CustomTop = null
            },
            SpecialNetwork = new SpecialNetworkConfig
            {
                Enabled = true,
                Rules = new List<SpecialNetworkRule>
                {
                    new()
                    {
                        Id = "campus-default",
                        Name = "默认校园网规则（请点击“一键提取当前网络”或手动编辑）",
                        Enabled = true,
                        Ssids = new List<string>(),
                        CidrSubnets = new List<string>(),
                        DefaultGateways = new List<string>(),
                        DnsSuffixes = new List<string>(),
                        IntranetProbeTarget = null,
                        ProbeTimeoutMs = 1200
                    }
                }
            },
            VpnDetection = new VpnDetectionConfig
            {
                DetectSystemProxy = true,
                DetectVirtualAdapters = true,
                DetectProcesses = true,
                ProcessRules = CreateDefaultProcessRules(),
                AdapterOverrides = new List<AdapterOverrideRule>(),
                ExtraVpnAdapterKeywords = new List<string>(),
                ExtraIgnoredAdapterKeywords = new List<string>()
            }
        };
    }

    public static List<VpnProcessRule> CreateDefaultProcessRules()
    {
        return new List<VpnProcessRule>
        {
            new() { Pattern = "clash*", DisplayName = "Clash 系列客户端 / 核心", Enabled = true, ForceTriggerByProcess = false, IsBuiltIn = true },
            new() { Pattern = "verge*", DisplayName = "Clash Verge", Enabled = true, ForceTriggerByProcess = false, IsBuiltIn = true },
            new() { Pattern = "mihomo*", DisplayName = "Mihomo 核心", Enabled = true, ForceTriggerByProcess = false, IsBuiltIn = true },
            new() { Pattern = "v2ray*", DisplayName = "V2Ray / v2rayN", Enabled = true, ForceTriggerByProcess = false, IsBuiltIn = true },
            new() { Pattern = "xray*", DisplayName = "Xray 核心", Enabled = true, ForceTriggerByProcess = false, IsBuiltIn = true },
            new() { Pattern = "sing-box*", DisplayName = "sing-box 核心", Enabled = true, ForceTriggerByProcess = false, IsBuiltIn = true },
            new() { Pattern = "NekoRay*", DisplayName = "NekoRay", Enabled = true, ForceTriggerByProcess = false, IsBuiltIn = true },
            new() { Pattern = "nekobox*", DisplayName = "NekoBox", Enabled = true, ForceTriggerByProcess = false, IsBuiltIn = true },
            new() { Pattern = "Hiddify*", DisplayName = "Hiddify", Enabled = true, ForceTriggerByProcess = false, IsBuiltIn = true },
            new() { Pattern = "Shadowsocks*", DisplayName = "Shadowsocks", Enabled = true, ForceTriggerByProcess = false, IsBuiltIn = true },
            new() { Pattern = "wireguard*", DisplayName = "WireGuard", Enabled = true, ForceTriggerByProcess = false, IsBuiltIn = true },
            new() { Pattern = "openvpn*", DisplayName = "OpenVPN", Enabled = true, ForceTriggerByProcess = false, IsBuiltIn = true },
            new() { Pattern = "FastClient*", DisplayName = "FastClient", Enabled = true, ForceTriggerByProcess = false, IsBuiltIn = true },
            new() { Pattern = "flclash*", DisplayName = "FlClash", Enabled = true, ForceTriggerByProcess = false, IsBuiltIn = true },
            new() { Pattern = "qv2ray*", DisplayName = "Qv2ray", Enabled = true, ForceTriggerByProcess = false, IsBuiltIn = true }
        };
    }

    /// <summary>
    /// 规范化配置边界值，防止配置文件被外部修改为非法参数。
    /// </summary>
    public void Normalize()
    {
        Update ??= new UpdateSettings();
        if (!Enum.IsDefined(Update.DownloadRouteMode))
            Update.DownloadRouteMode = UpdateDownloadRouteMode.AutoMirrorFallback;
        Update.CustomMirrorPrefix = Update.CustomMirrorPrefix?.Trim() ?? string.Empty;
        Update.SkippedVersion = string.IsNullOrWhiteSpace(Update.SkippedVersion) ? null : Update.SkippedVersion.Trim();

        PollingIntervalMs = Math.Clamp(PollingIntervalMs, 1000, 10000);
        DebounceConfirmMs = Math.Clamp(DebounceConfirmMs, 300, 500);
        FloatingWindow ??= new FloatingWindowSettings();
        FloatingWindow.Opacity = Math.Clamp(FloatingWindow.Opacity, 0.35, 1.0);
        FloatingWindow.MascotScale = double.IsNaN(FloatingWindow.MascotScale) || double.IsInfinity(FloatingWindow.MascotScale)
            ? 1.0 : Math.Clamp(FloatingWindow.MascotScale, 0.75, 1.60);
        _autoHideOnFullscreen = AutoHide.HideOnFullscreenOrGame;
        AutoHide.FullscreenScope = Enum.IsDefined(AutoHide.FullscreenScope)
            ? AutoHide.FullscreenScope : FullscreenHideScope.AnyScreen;
        AutoHide.CustomBlockRules = (AutoHide.CustomBlockRules ?? [])
            .Where(rule => rule is not null && NormalizeAutoHideProcessName(rule.Pattern).Length > 0)
            .Select(rule => new AutoHideAppRule
            {
                Pattern = rule.Pattern.Trim(),
                DisplayName = rule.DisplayName?.Trim() ?? string.Empty,
                Enabled = rule.Enabled,
                MatchMode = Enum.IsDefined(rule.MatchMode) ? rule.MatchMode : AutoHideAppMatchMode.WhenRunning
            }).ToList();
        AutoHide.ExcludedFullscreenProcesses = (AutoHide.ExcludedFullscreenProcesses ?? [])
            .Select(NormalizeAutoHideProcessName)
            .Where(pattern => pattern.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        PreemptiveLock ??= new PreemptiveLockSettings();
        PreemptiveLock.KnownVpnExecutablePaths = VpnExecutablePathPolicy.Normalize(PreemptiveLock.KnownVpnExecutablePaths);
        PreemptiveLock.ExcludedVpnExecutablePaths = VpnExecutablePathPolicy.Normalize(PreemptiveLock.ExcludedVpnExecutablePaths)
            .Except(PreemptiveLock.KnownVpnExecutablePaths, StringComparer.OrdinalIgnoreCase).ToList();
        PreemptiveLock.ManagedWiredAdapters = (PreemptiveLock.ManagedWiredAdapters ?? [])
            .Where(a => a is not null && Guid.TryParse(a.Id, out var id) && id != Guid.Empty
                && NetworkLockTarget.IsValid(a.Name))
            .Select(a => new ManagedWiredAdapterConfig
            {
                Id = Guid.Parse(a.Id).ToString("D"), Name = a.Name.Trim(), Description = a.Description?.Trim() ?? ""
            })
            .DistinctBy(a => a.Id, StringComparer.OrdinalIgnoreCase).ToList();

        SpecialNetwork ??= new SpecialNetworkConfig();
        SpecialNetwork.Rules ??= new List<SpecialNetworkRule>();
        foreach (var rule in SpecialNetwork.Rules)
        {
            rule.Id = string.IsNullOrWhiteSpace(rule.Id) ? Guid.NewGuid().ToString("N") : rule.Id.Trim();
            rule.Name = string.IsNullOrWhiteSpace(rule.Name) ? "未命名专门网络规则" : rule.Name.Trim();
            rule.Ssids ??= new List<string>();
            rule.CidrSubnets ??= new List<string>();
            rule.DefaultGateways ??= new List<string>();
            rule.DnsSuffixes ??= new List<string>();
            rule.ProbeTimeoutMs = Math.Clamp(rule.ProbeTimeoutMs <= 0 ? 1200 : rule.ProbeTimeoutMs, 300, 1500);
        }

        VpnDetection ??= new VpnDetectionConfig();
        VpnDetection.ProcessRules ??= CreateDefaultProcessRules();
        VpnDetection.AdapterOverrides ??= new List<AdapterOverrideRule>();
        VpnDetection.ExtraVpnAdapterKeywords ??= new List<string>();
        VpnDetection.ExtraIgnoredAdapterKeywords ??= new List<string>();
    }

    internal static string NormalizeAutoHideProcessName(string? name)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4].TrimEnd()
            : trimmed;
    }

    public AppConfig Clone()
    {
        var json = JsonSerializer.Serialize(this, JsonOptions);
        var copy = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? CreateDefault();
        copy.Normalize();
        return copy;
    }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };
}

public sealed class UpdateSettings
{
    public bool AutoCheckOnStartup { get; set; } = true;
    public bool IncludePrerelease { get; set; }
    public UpdateDownloadRouteMode DownloadRouteMode { get; set; } = UpdateDownloadRouteMode.AutoMirrorFallback;
    public string CustomMirrorPrefix { get; set; } = string.Empty;
    public string? SkippedVersion { get; set; }
}

public sealed class AutoHideSettings
{
    public bool HideOnFullscreenOrGame { get; set; } = true;
    public bool EnableCustomBlockList { get; set; } = true;
    public FullscreenHideScope FullscreenScope { get; set; } = FullscreenHideScope.AnyScreen;
    public bool SilenceUrgentAlertsDuringAutoHide { get; set; }
    public List<AutoHideAppRule> CustomBlockRules { get; set; } = new();
    public List<string> ExcludedFullscreenProcesses { get; set; } = new();
}

public sealed class AutoHideAppRule
{
    public string Pattern { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public AutoHideAppMatchMode MatchMode { get; set; } = AutoHideAppMatchMode.WhenRunning;
}

public sealed class PreemptiveLockSettings
{
    public bool LockVpnOutboundOnCampus { get; set; } = true;
    public List<string> KnownVpnExecutablePaths { get; set; } = new();
    public List<string> ExcludedVpnExecutablePaths { get; set; } = new();
    public bool Enabled { get; set; } = true;
    public bool LockWifiEnabled { get; set; } = true;
    public bool LockWiredEnabled { get; set; } = true;
    public bool LockOnVpnStandby { get; set; }
    public string? SelectedWiredAdapterId { get; set; }
    public List<ManagedWiredAdapterConfig> ManagedWiredAdapters { get; set; } = new();
}

public sealed class ManagedWiredAdapterConfig
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
}

internal static class NetworkLockTarget
{
    public static bool IsValid(string? value) => !string.IsNullOrWhiteSpace(value)
        && value.IndexOfAny(['\r', '\n', '\0']) < 0;
}

public sealed class FloatingWindowSettings
{
    internal FloatingWindowSettings Copy() => (FloatingWindowSettings)MemberwiseClone();

    public bool IsVisible { get; set; } = true;

    public bool IsLockedClickThrough { get; set; } = false;

    public bool MiniMascotMode { get; set; } = false;

    public bool MascotBubbleEnabled { get; set; } = true;

    public bool MascotEdgeDockEnabled { get; set; } = true;
    public bool IsPositionLocked { get; set; } = false;
    public double MascotScale { get; set; } = 1.0;
    public bool MascotWheelZoomEnabled { get; set; } = true;
    public bool MascotPhysicsFeedbackEnabled { get; set; } = true;
    public bool MascotTaskbarWalkEnabled { get; set; } = true;
    public bool MascotBodyZoneInteractionEnabled { get; set; } = true;
    public bool MascotGoldenSpinEnabled { get; set; } = true;
    public bool MascotClickSoundEnabled { get; set; } = true;
    public bool MascotHourlyCareEnabled { get; set; } = true;
    public bool MascotStatusGlowEnabled { get; set; } = true;
    public bool MascotQuickNetworkMenuEnabled { get; set; } = true;

    public double Opacity { get; set; } = 0.92;

    public double? CustomLeft { get; set; }

    public double? CustomTop { get; set; }
}

public sealed class SpecialNetworkConfig
{
    public bool Enabled { get; set; } = true;

    public List<SpecialNetworkRule> Rules { get; set; } = new();
}

/// <summary>
/// 单条专门网络（如校园网 / 内网）识别规则。
/// 规则内已填写的条件中任一维度命中即视为命中该规则（支持多维度并存兼容 Wi-Fi 与有线切换）。
/// </summary>
public sealed class SpecialNetworkRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = "校园网";

    public bool Enabled { get; set; } = true;

    /// <summary>Wi-Fi SSID 或 Windows 网络配置文件名列表（不区分大小写，支持 * 通配符）。</summary>
    public List<string> Ssids { get; set; } = new();

    /// <summary>IPv4 CIDR 网段列表，如 10.10.0.0/16、172.16.0.0/12。</summary>
    public List<string> CidrSubnets { get; set; } = new();

    /// <summary>默认网关 IPv4 地址列表，如 10.10.0.1。</summary>
    public List<string> DefaultGateways { get; set; } = new();

    /// <summary>连接特定 DNS 后缀列表，如 edu.cn、campus.local。</summary>
    public List<string> DnsSuffixes { get; set; } = new();

    /// <summary>可选内网探测地址（http(s)://... 或 IP/主机名，仅网络变更时直连探测）。</summary>
    public string? IntranetProbeTarget { get; set; }

    /// <summary>内网探测超时时间（毫秒，最大 1500ms）。</summary>
    public int ProbeTimeoutMs { get; set; } = 1200;
}

public sealed class VpnDetectionConfig
{
    public bool DetectSystemProxy { get; set; } = true;

    public bool DetectVirtualAdapters { get; set; } = true;

    public bool DetectProcesses { get; set; } = true;

    public List<VpnProcessRule> ProcessRules { get; set; } = new();

    public List<AdapterOverrideRule> AdapterOverrides { get; set; } = new();

    public List<string> ExtraVpnAdapterKeywords { get; set; } = new();

    public List<string> ExtraIgnoredAdapterKeywords { get; set; } = new();
}

public sealed class VpnProcessRule
{
    /// <summary>进程名匹配模式（大小写不敏感，兼容有无 .exe 及 * / ? 通配符）。</summary>
    public string Pattern { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 若勾选，则即使处于“实际接管流量才算开启”模式，只要该进程运行即直接判定 VPN 为 Active。
    /// </summary>
    public bool ForceTriggerByProcess { get; set; } = false;

    public bool IsBuiltIn { get; set; } = false;
}

public sealed class AdapterOverrideRule
{
    /// <summary>网卡唯一 ID 或名称/描述匹配关键字。</summary>
    public string MatchKey { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public AdapterOverrideAction Action { get; set; } = AdapterOverrideAction.Auto;
}
