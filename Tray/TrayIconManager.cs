using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Themes;
using static VpnCampusGuard.Themes.ThemeManager;
using WinForms = System.Windows.Forms;

namespace VpnCampusGuard.Tray;

/// <summary>
/// 系统托盘图标与右键菜单管理器。
/// 使用 GDI+ 动态自绘高清晰多态状态图标（零外部 .ico 依赖）并确保销毁 HICON 句柄不泄漏。
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ContextMenuStrip _menu;

    private readonly WinForms.ToolStripMenuItem _miOpenMain;
    private readonly WinForms.ToolStripMenuItem _miOnboarding;
    private readonly WinForms.ToolStripMenuItem _miCheckForUpdates = new("检查更新");
    private Font? _availableUpdateFont;
    private readonly WinForms.ToolStripMenuItem _miToggleFloating;
    private readonly WinForms.ToolStripMenuItem _miLockFloating;
    private readonly WinForms.ToolStripMenuItem _miMiniMascotMode;
    private readonly WinForms.ToolStripMenuItem _miMascotBubbleEnabled;
    private readonly WinForms.ToolStripMenuItem _miModeAutoClose;
    private readonly WinForms.ToolStripMenuItem _miModeAlertOnly;
    private readonly WinForms.ToolStripMenuItem _miPause10;
    private readonly WinForms.ToolStripMenuItem _miPause30;
    private readonly WinForms.ToolStripMenuItem _miPause60;
    private readonly WinForms.ToolStripMenuItem _miResume;
    private readonly WinForms.ToolStripMenuItem _miEmergencyClearProxy;
    private readonly WinForms.ToolStripMenuItem _miEmergencyUnlockNetwork;
    private readonly WinForms.ToolStripMenuItem _miToggleWiredIsolation;
    private readonly WinForms.ToolStripMenuItem _miAutoStart;
    private readonly WinForms.ToolStripMenuItem _miExit;
    private readonly WinForms.ToolStripMenuItem _dark = new("深色");
    private readonly WinForms.ToolStripMenuItem _light = new("浅色");

    private readonly Dictionary<(AppThemeMode, TrayVisualState), Icon> _iconCache = new();
    private TrayVisualState? _currentIconState;
    private bool _disposed;

    public event Action? OpenMainWindowRequested;
    public event Action? OpenSettingsRequested;
    public event Action? OpenOnboardingRequested;
    public event Action? CheckForUpdatesRequested;
    public event Action? ToggleFloatingWindowRequested;
    public event Action<bool>? ToggleLockFloatingRequested;
    public event Action<bool>? ToggleMiniMascotModeRequested;
    public event Action<bool>? ToggleMascotBubbleRequested;
    public event Action<ConflictActionMode>? ConflictModeChangeRequested;
    public event Action<TimeSpan>? PauseMonitoringRequested;
    public event Action? ResumeMonitoringRequested;
    public event Action? EmergencyClearProxyRequested;
    public event Action? EmergencyUnlockNetworkRequested;
    public event Action<bool>? ToggleManualWiredIsolationRequested;
    public event Action<bool>? AutoStartToggleRequested;
    public event Action? ExitRequested;
    public event Action<AppThemeMode>? ThemeChangeRequested;

    public TrayIconManager()
    {
        _menu = new WinForms.ContextMenuStrip
        {
            ShowImageMargin = true
        };

        _miOpenMain = new WinForms.ToolStripMenuItem("打开主面板");
        _miOpenMain.Font = new Font(_miOpenMain.Font, FontStyle.Bold);
        _miOpenMain.Click += (_, _) => OpenMainWindowRequested?.Invoke();
        _miOnboarding = new WinForms.ToolStripMenuItem("再看一遍新手引导");
        _miOnboarding.Click += (_, _) => OpenOnboardingRequested?.Invoke();

        _miToggleFloating = new WinForms.ToolStripMenuItem("显示 / 隐藏桌面悬浮窗")
        {
            CheckOnClick = false
        };
        _miToggleFloating.Click += (_, _) => ToggleFloatingWindowRequested?.Invoke();

        _miLockFloating = new WinForms.ToolStripMenuItem("锁定悬浮窗（鼠标穿透）")
        {
            CheckOnClick = false
        };
        _miLockFloating.Click += (_, _) => ToggleLockFloatingRequested?.Invoke(!_miLockFloating.Checked);

        _miMiniMascotMode = new WinForms.ToolStripMenuItem("迷你桌宠模式（大肥鱼）");
        _miMiniMascotMode.Click += (_, _) => ToggleMiniMascotModeRequested?.Invoke(!_miMiniMascotMode.Checked);
        _miMascotBubbleEnabled = new WinForms.ToolStripMenuItem("桌宠气泡提示");
        _miMascotBubbleEnabled.Click += (_, _) => ToggleMascotBubbleRequested?.Invoke(!_miMascotBubbleEnabled.Checked);

        var miModeRoot = new WinForms.ToolStripMenuItem("事后兜底策略");
        _miModeAutoClose = new WinForms.ToolStripMenuItem("自动关闭 VPN 并清理代理");
        _miModeAutoClose.Click += (_, _) => ConflictModeChangeRequested?.Invoke(ConflictActionMode.AutoCloseVpnAndClearProxy);
        _miModeAlertOnly = new WinForms.ToolStripMenuItem("仅置顶强提醒");
        _miModeAlertOnly.Click += (_, _) => ConflictModeChangeRequested?.Invoke(ConflictActionMode.AlertOnly);
        miModeRoot.DropDownItems.Add(_miModeAutoClose);
        miModeRoot.DropDownItems.Add(_miModeAlertOnly);

        var miPauseRoot = new WinForms.ToolStripMenuItem("临时暂停监控");
        _miPause10 = new WinForms.ToolStripMenuItem("暂停 10 分钟");
        _miPause10.Click += (_, _) => PauseMonitoringRequested?.Invoke(TimeSpan.FromMinutes(10));
        _miPause30 = new WinForms.ToolStripMenuItem("暂停 30 分钟");
        _miPause30.Click += (_, _) => PauseMonitoringRequested?.Invoke(TimeSpan.FromMinutes(30));
        _miPause60 = new WinForms.ToolStripMenuItem("暂停 1 小时");
        _miPause60.Click += (_, _) => PauseMonitoringRequested?.Invoke(TimeSpan.FromHours(1));
        _miResume = new WinForms.ToolStripMenuItem("立即恢复监控");
        _miResume.Click += (_, _) => ResumeMonitoringRequested?.Invoke();
        miPauseRoot.DropDownItems.Add(_miPause10);
        miPauseRoot.DropDownItems.Add(_miPause30);
        miPauseRoot.DropDownItems.Add(_miPause60);
        miPauseRoot.DropDownItems.Add(new WinForms.ToolStripSeparator());
        miPauseRoot.DropDownItems.Add(_miResume);

        _miEmergencyClearProxy = new WinForms.ToolStripMenuItem("急救：一键清理系统代理");
        _miEmergencyClearProxy.Click += (_, _) => EmergencyClearProxyRequested?.Invoke();
        _miEmergencyUnlockNetwork = new WinForms.ToolStripMenuItem("急救：一键解除全部网络锁定");
        _miEmergencyUnlockNetwork.Click += (_, _) => EmergencyUnlockNetworkRequested?.Invoke();
        _miToggleWiredIsolation = new WinForms.ToolStripMenuItem("一键隔离有线网");
        _miToggleWiredIsolation.Click += (_, _) => ToggleManualWiredIsolationRequested?.Invoke(!_miToggleWiredIsolation.Checked);

        _miAutoStart = new WinForms.ToolStripMenuItem("开机免弹窗自动启动")
        {
            CheckOnClick = false
        };
        _miAutoStart.Click += (_, _) => AutoStartToggleRequested?.Invoke(!_miAutoStart.Checked);

        _miExit = new WinForms.ToolStripMenuItem("退出程序");
        _miExit.Click += (_, _) => ExitRequested?.Invoke();

        _menu.Items.Add(_miOpenMain);
        _menu.Items.Add("打开设置…", null, (_, _) => OpenSettingsRequested?.Invoke());
        _menu.Items.Add(_miOnboarding);
        _miCheckForUpdates.Click += (_, _) => CheckForUpdatesRequested?.Invoke();
        _menu.Items.Add(_miCheckForUpdates);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(_miToggleFloating);
        _menu.Items.Add(_miLockFloating);
        _menu.Items.Add(_miMiniMascotMode);
        _menu.Items.Add(_miMascotBubbleEnabled);
        var appearance = new WinForms.ToolStripMenuItem("主题外观");
        appearance.DropDownItems.Add(_dark);
        appearance.DropDownItems.Add(_light);
        _dark.Click += (_, _) => ThemeChangeRequested?.Invoke(AppThemeMode.Dark);
        _light.Click += (_, _) => ThemeChangeRequested?.Invoke(AppThemeMode.Light);
        _menu.Items.Add(appearance);
        _menu.Items.Add(miModeRoot);
        _menu.Items.Add(miPauseRoot);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(_miEmergencyClearProxy);
        _menu.Items.Add(_miEmergencyUnlockNetwork);
        _menu.Items.Add(_miToggleWiredIsolation);
        _menu.Items.Add(_miAutoStart);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(_miExit);

        _notifyIcon = new WinForms.NotifyIcon
        {
            ContextMenuStrip = _menu,
            Visible = true,
            Text = $"VPN 与专门网络互斥卫士 {AppVersionInfo.DisplayVersion}"
        };
        _notifyIcon.DoubleClick += (_, _) => OpenMainWindowRequested?.Invoke();

        ThemeManager.Changed += RefreshTheme;
        RefreshTheme();
    }

    /// <summary>
    /// 同步最新状态快照与配置到托盘图标、ToolTip 与右键勾选状态（应在 UI 线程调用）。
    /// </summary>
    public void UpdateState(GuardStateSnapshot snapshot, AppConfig config, bool isFloatingVisible)
    {
        if (_disposed)
        {
            return;
        }

        var visualState = ResolveVisualState(snapshot);
        SetVisualState(visualState);

        _miToggleFloating.Checked = isFloatingVisible;
        _miToggleFloating.Text = isFloatingVisible ? "隐藏桌面悬浮窗" : "显示桌面悬浮窗";
        _miLockFloating.Checked = config.FloatingWindow.IsLockedClickThrough;
        _miMiniMascotMode.Checked = config.FloatingWindow.MiniMascotMode;
        _miMascotBubbleEnabled.Checked = config.FloatingWindow.MascotBubbleEnabled;

        _miModeAutoClose.Checked = config.ConflictMode == ConflictActionMode.AutoCloseVpnAndClearProxy;
        _miModeAlertOnly.Checked = config.ConflictMode == ConflictActionMode.AlertOnly;

        _miResume.Enabled = snapshot.IsPaused;
        _miAutoStart.Checked = snapshot.AutoStartScheduledTaskEnabled;
        _miEmergencyUnlockNetwork.Text = snapshot.PreemptiveLock.HasActiveLocks
            ? $"急救：解除全部网络锁定（{snapshot.PreemptiveLock.LockedSsids.Count + snapshot.PreemptiveLock.LockedWiredAdapters.Count + snapshot.PreemptiveLock.IsolatedWiredAdapters.Count + snapshot.PreemptiveLock.LockedFirewallRules.Count}）"
            : "急救：一键解除全部网络锁定";
        _miEmergencyUnlockNetwork.Enabled = true;
        _miToggleWiredIsolation.Checked = snapshot.PreemptiveLock.IsWiredIsolated;
        _miToggleWiredIsolation.Text = _miToggleWiredIsolation.Checked ? "恢复有线网通行" : "一键隔离有线网";

        _notifyIcon.Text = BuildTooltip(snapshot);
    }

    public void SetAvailableUpdate(string? latestVersionDisplay)
    {
        if (_disposed) return;
        _miCheckForUpdates.Text = latestVersionDisplay is null ? "检查更新" : $"发现新版本 {latestVersionDisplay}";
        if (latestVersionDisplay is null)
            _miCheckForUpdates.Font = _menu.Font;
        else
            _miCheckForUpdates.Font = _availableUpdateFont ??= new Font(_menu.Font, FontStyle.Bold);
    }

    public void ShowBalloon(string title, string message, WinForms.ToolTipIcon icon = WinForms.ToolTipIcon.Info, int timeoutMs = 3000)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _notifyIcon.ShowBalloonTip(timeoutMs, title, message, icon);
        }
        catch
        {
            // 托盘气泡偶发失败不影响主流程
        }
    }

    private static TrayVisualState ResolveVisualState(GuardStateSnapshot snapshot)
    {
        if (snapshot.IsPaused || snapshot.OverallStatus == GuardOverallStatus.Paused)
        {
            return TrayVisualState.Paused;
        }

        return snapshot.OverallStatus switch
        {
            GuardOverallStatus.ConflictAlert or GuardOverallStatus.EscalatedAlert => TrayVisualState.Danger,
            GuardOverallStatus.ConflictAutoHandling => TrayVisualState.Warning,
            _ => snapshot.Vpn.State == VpnDetectionState.Standby ? TrayVisualState.SafeStandby : TrayVisualState.Safe
        };
    }

    private static string BuildTooltip(GuardStateSnapshot snapshot)
    {
        // NotifyIcon.Text 在 WinForms 中严格限制 <= 63 个字符
        string statusLine = snapshot.OverallStatus switch
        {
            GuardOverallStatus.Paused => snapshot.PauseRemaining is { } rem
                ? $"暂停中({(int)Math.Ceiling(rem.TotalMinutes)}分)"
                : "暂停监控",
            GuardOverallStatus.EscalatedAlert => "冲突熔断告警!",
            GuardOverallStatus.ConflictAlert => "检测到互斥冲突!",
            GuardOverallStatus.ConflictAutoHandling => snapshot.ActiveOrRecentConflict?.Outcome == ConflictResolutionOutcome.AutoClosedSuccess
                ? "已自动处置冲突" : "正在处置冲突",
            _ => "互斥守护正常"
        };

        string netShort = snapshot.SpecialNetwork.IsConnected ? "专门网:连" : "专门网:无";
        string vpnShort = snapshot.Vpn.State switch
        {
            VpnDetectionState.Active => "VPN:开",
            VpnDetectionState.Standby => "VPN:待机",
            _ => "VPN:关"
        };

        bool isConflictAlert = snapshot.OverallStatus is GuardOverallStatus.ConflictAlert or GuardOverallStatus.EscalatedAlert;
        if (!isConflictAlert)
        {
            if (snapshot.PreemptiveLock.IsWiredIsolated)
                statusLine = "有线网已软隔离 · 热点分流";
            else if (snapshot.IsAutoHiddenByApp)
                statusLine = string.IsNullOrWhiteSpace(snapshot.AutoHideMatchedApp)
                    ? "免打扰隐藏中"
                    : $"免打扰隐藏中 · {snapshot.AutoHideMatchedApp}";
            else if (snapshot.PreemptiveLock.HasActiveLocks && !snapshot.IsPaused && snapshot.OverallStatus == GuardOverallStatus.Safe)
                statusLine = snapshot.PreemptiveLock.IsWiredIsolated || snapshot.PreemptiveLock.LockedSsids.Count > 0 || snapshot.PreemptiveLock.LockedWiredAdapters.Count > 0
                    ? "校园网已前置锁定"
                    : snapshot.SpecialNetwork.IsConnected && snapshot.PreemptiveLock.LockedFirewallRules.Any(rule => rule.Applied)
                        ? "校园网在线 · 已禁 VPN 联网" : "VPN 联网限制待确认或恢复";
        }

        var text = $"互斥卫士 | {statusLine}\n{netShort} | {vpnShort}";
        return text.Length > 63 ? text[..63] : text;
    }

    private void RefreshTheme()
    {
        _dark.Checked = ThemeManager.Mode == AppThemeMode.Dark;
        _light.Checked = !_dark.Checked;
        var renderer = new TrayMenuRenderer();
        void StyleMenu(WinForms.ToolStrip strip)
        {
            strip.BackColor = DrawingColor("OverlayBg");
            strip.ForeColor = DrawingColor("TextPrimary");
            strip.Renderer = renderer;
            foreach (WinForms.ToolStripItem item in strip.Items)
            {
                if (item is WinForms.ToolStripMenuItem { HasDropDownItems: true } sub)
                    StyleMenu(sub.DropDown);
            }
        }
        StyleMenu(_menu);
        var state = _currentIconState ?? TrayVisualState.Safe;
        _currentIconState = null;
        SetVisualState(state);
    }

    private void SetVisualState(TrayVisualState state)
    {
        if (_currentIconState == state)
        {
            return;
        }

        var key = (ThemeManager.Mode, state);
        if (!_iconCache.TryGetValue(key, out var icon))
        {
            icon = CreateShieldIcon(state);
            _iconCache[key] = icon;
        }

        _notifyIcon.Icon = icon;
        _currentIconState = state;
    }

    /// <summary>
    /// 使用 2x 超采样 GDI+ 绘制与品牌 .ico 同源的 32x32 抗锯齿 Linear 盾牌状态图标，
    /// 保持与主图标统一的圆角深炭徽章视觉语言，同时通过盾牌与状态色清晰分辨五种运行态。
    /// </summary>
    private static Icon CreateShieldIcon(TrayVisualState state)
    {
        var accent = DrawingColor(state switch
        {
            TrayVisualState.Danger => "StatusDanger",
            TrayVisualState.Warning => "StatusWarning",
            TrayVisualState.Paused => "StatusPaused",
            TrayVisualState.SafeStandby => "StatusInfo",
            _ => "StatusSafe"
        });
        var isSafeBrand = state == TrayVisualState.Safe;
        var shieldTop = isSafeBrand ? Color.FromArgb(255, 116, 128, 250) : accent;
        var shieldBottom = isSafeBrand
            ? Color.FromArgb(255, 62, 72, 180)
            : Color.FromArgb(255, (int)(accent.R * 0.72), (int)(accent.G * 0.72), (int)(accent.B * 0.72));
        var rimColor = isSafeBrand ? Color.FromArgb(220, 126, 138, 236) : Color.FromArgb(225, accent.R, accent.G, accent.B);
        var markColor = Color.FromArgb(255, 250, 252, 255);

        using var hi = new Bitmap(64, 64);
        using (var g = Graphics.FromImage(hi))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            // 1. 圆角深炭底座（与品牌 .ico 一致）
            using var bgPath = CreateRoundedRect(2f, 2f, 60f, 60f, 13.5f);
            using (var bgGrad = new LinearGradientBrush(new PointF(0, 2f), new PointF(0, 62f),
                Color.FromArgb(255, 24, 29, 44), Color.FromArgb(255, 11, 13, 19)))
            {
                g.FillPath(bgGrad, bgPath);
            }
            using (var rimPen = new Pen(rimColor, 2.2f))
            {
                g.DrawPath(rimPen, bgPath);
            }

            // 2. 居中几何盾牌
            using var shieldPath = new GraphicsPath();
            shieldPath.AddLine(32f, 10f, 50f, 16.5f);
            shieldPath.AddBezier(50f, 16.5f, 50.5f, 35f, 46.5f, 45.5f, 32f, 54.5f);
            shieldPath.AddBezier(32f, 54.5f, 17.5f, 45.5f, 13.5f, 35f, 14f, 16.5f);
            shieldPath.CloseFigure();

            using (var body = new LinearGradientBrush(new PointF(14f, 10f), new PointF(50f, 54.5f), shieldTop, shieldBottom))
            {
                g.FillPath(body, shieldPath);
            }

            using (var shieldPen = new Pen(Color.FromArgb(230, 146, 232, 248), isSafeBrand ? 1.8f : 1.4f) { LineJoin = LineJoin.Round })
            {
                g.DrawPath(shieldPen, shieldPath);
            }

            // 3. 居中高对比状态符号
            using var symbolPen = new Pen(markColor, 5.2f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };

            switch (state)
            {
                case TrayVisualState.Danger:
                    g.DrawLine(symbolPen, 32f, 20f, 32f, 34f);
                    using (var dotBrush = new SolidBrush(markColor))
                    {
                        g.FillEllipse(dotBrush, 28.8f, 39.5f, 6.4f, 6.4f);
                    }
                    break;

                case TrayVisualState.Paused:
                    g.DrawLine(symbolPen, 26.5f, 22f, 26.5f, 41f);
                    g.DrawLine(symbolPen, 37.5f, 22f, 37.5f, 41f);
                    break;

                case TrayVisualState.Warning:
                    g.DrawLines(symbolPen, new[]
                    {
                        new PointF(35f, 19f),
                        new PointF(25.5f, 32.5f),
                        new PointF(33.5f, 32.5f),
                        new PointF(29.5f, 44.5f)
                    });
                    break;

                case TrayVisualState.SafeStandby:
                    g.DrawLine(symbolPen, 22f, 32f, 42f, 32f);
                    break;

                default:
                    g.DrawLines(symbolPen, new[]
                    {
                        new PointF(22.5f, 32f),
                        new PointF(29.5f, 39.5f),
                        new PointF(42.5f, 25f)
                    });
                    break;
            }

            // 4. 右上角状态微光徽点（正常安全态为青绿，冲突/暂停/待机同态强化辨识）
            const float cx = 49.5f;
            const float cy = 15.5f;
            using (var halo = new SolidBrush(Color.FromArgb(255, 14, 18, 28)))
            {
                g.FillEllipse(halo, cx - 7.5f, cy - 7.5f, 15f, 15f);
            }
            using (var dot = new SolidBrush(accent))
            {
                g.FillEllipse(dot, cx - 5f, cy - 5f, 10f, 10f);
            }
        }

        using var bmp = new Bitmap(32, 32);
        using (var og = Graphics.FromImage(bmp))
        {
            og.SmoothingMode = SmoothingMode.HighQuality;
            og.InterpolationMode = InterpolationMode.HighQualityBicubic;
            og.PixelOffsetMode = PixelOffsetMode.HighQuality;
            og.Clear(Color.Transparent);
            og.DrawImage(hi, 0, 0, 32, 32);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
    {
        float d = r * 2f;
        var path = new GraphicsPath();
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ThemeManager.Changed -= RefreshTheme;
        _notifyIcon.Visible = false;
        _notifyIcon.Icon = null;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _availableUpdateFont?.Dispose();

        foreach (var icon in _iconCache.Values)
        {
            icon.Dispose();
        }
        _iconCache.Clear();
    }

    private enum TrayVisualState
    {
        Safe,
        SafeStandby,
        Paused,
        Warning,
        Danger
    }
}
