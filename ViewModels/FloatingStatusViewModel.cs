using System.Media;
using System.Windows.Threading;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Services;

namespace VpnCampusGuard.ViewModels;

/// <summary>
/// 右下角常驻迷你状态悬浮窗视图模型。
/// 负责双行实时状态、多态视觉编码、自动关闭 7 秒后收起、冲突持续置顶告警及暂停倒计时。
/// </summary>
public sealed class FloatingStatusViewModel : ObservableObject, IDisposable
{
    private const string WiredLinkDownLine = "有线网已断开并锁定网口，请确认操作";

    private readonly MascotStickerPool _stickerPool = new();
    private readonly DispatcherTimer _uiTickTimer;
    private GuardStateSnapshot? _lastSnapshot;
    private long _lastAlertEventSequence;
    private readonly DispatcherTimer _collapseTimer = new() { Interval = TimeSpan.FromSeconds(7) };
    private bool _disposed;

    private string _headerStatusText = "守护正常";
    private string _specialNetworkText = "正在检测...";
    private string _vpnText = "正在检测...";
    private bool _isAlertBannerVisible;
    private bool _isAlertFlashing;
    private bool _showAlertActionButtons;
    private bool _showConflictActionButtons;
    private bool _showPreemptiveLockBar;
    private string _alertTitle = string.Empty;
    private string _alertDetail = string.Empty;
    private bool _isLockedClickThrough;
    private double _windowOpacity = 0.92;
    private string _pauseBadgeText = string.Empty;
    private bool _isPaused;
    private bool _isConflictForceTopmost;
    private bool _isMiniMascotMode;
    private bool _mascotBubbleEnabled = true;
    private string _mascotHoverText = "本鱼安静值班中 · 当前无冲突";
    private string? _lastMascotLine;
    private Uri _currentStickerUri = MascotStickerPool.Stickers[0];
    private bool _isStickerLoopForever;
    private int _stickerBurstLoopCount = 2;
    private MascotVisualState _mascotVisualState = MascotVisualState.Idle;
    private MascotBubbleTone _mascotBubbleTone = MascotBubbleTone.Safe;
    private MascotVisualState? _lastAutoBubbleState;
    private long _lastAutoBubbleIncident;

    public FloatingStatusViewModel()
    {
        CurrentStickerUri = _stickerPool.Current;
        _uiTickTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _uiTickTimer.Tick += OnUiTick;
        _collapseTimer.Tick += OnCollapse;
    }

    public string HeaderStatusText
    {
        get => _headerStatusText;
        private set => SetProperty(ref _headerStatusText, value);
    }

    public string SpecialNetworkText
    {
        get => _specialNetworkText;
        private set => SetProperty(ref _specialNetworkText, value);
    }

    public string VpnText
    {
        get => _vpnText;
        private set => SetProperty(ref _vpnText, value);
    }

    public bool IsAlertBannerVisible
    {
        get => _isAlertBannerVisible;
        private set => SetProperty(ref _isAlertBannerVisible, value);
    }

    public bool IsAlertFlashing
    {
        get => _isAlertFlashing;
        private set => SetProperty(ref _isAlertFlashing, value);
    }

    public bool ShowAlertActionButtons
    {
        get => _showAlertActionButtons;
        private set => SetProperty(ref _showAlertActionButtons, value);
    }

    public bool ShowConflictActionButtons
    {
        get => _showConflictActionButtons;
        private set => SetProperty(ref _showConflictActionButtons, value);
    }

    public bool ShowPreemptiveLockBar
    {
        get => _showPreemptiveLockBar;
        private set => SetProperty(ref _showPreemptiveLockBar, value);
    }

    public string AlertTitle
    {
        get => _alertTitle;
        private set => SetProperty(ref _alertTitle, value);
    }

    public string AlertDetail
    {
        get => _alertDetail;
        private set => SetProperty(ref _alertDetail, value);
    }

    public bool IsLockedClickThrough
    {
        get => _isLockedClickThrough;
        private set => SetProperty(ref _isLockedClickThrough, value);
    }

    public double WindowOpacity
    {
        get => _windowOpacity;
        private set => SetProperty(ref _windowOpacity, value);
    }

    public string PauseBadgeText
    {
        get => _pauseBadgeText;
        private set
        {
            if (SetProperty(ref _pauseBadgeText, value))
            {
                OnPropertyChanged(nameof(MiniBadgeText));
                RefreshMascotHoverText();
            }
        }
    }

    public bool IsPaused
    {
        get => _isPaused;
        private set
        {
            if (SetProperty(ref _isPaused, value))
                OnPropertyChanged(nameof(MiniBadgeText));
        }
    }

    /// <summary>当前是否处于必须无视全屏避让、强制置顶显示的冲突告警状态。</summary>
    public bool IsConflictForceTopmost
    {
        get => _isConflictForceTopmost;
        private set => SetProperty(ref _isConflictForceTopmost, value);
    }

    public bool HasPreemptiveLocks => _lastSnapshot?.PreemptiveLock.HasActiveLocks == true;
    private static bool HasForwardLocks(GuardStateSnapshot snapshot) =>
        snapshot.PreemptiveLock.LockedSsids.Count > 0 || snapshot.PreemptiveLock.LockedWiredAdapters.Count > 0;
    public bool WiredLinkDownPending => _lastSnapshot?.PreemptiveLock.WiredLinkDownPending == true;
    public string PreemptiveLockSummary => _lastSnapshot?.PreemptiveLock.SummaryText ?? string.Empty;

    public bool NetworkConnected { get; private set; }
    public VpnDetectionState VpnState { get; private set; }

    public bool IsMiniMascotMode
    {
        get => _isMiniMascotMode;
        private set => SetProperty(ref _isMiniMascotMode, value);
    }

    public bool MascotBubbleEnabled
    {
        get => _mascotBubbleEnabled;
        private set => SetProperty(ref _mascotBubbleEnabled, value);
    }

    public string MascotHoverText
    {
        get => _mascotHoverText;
        private set => SetProperty(ref _mascotHoverText, value);
    }

    public Uri CurrentStickerUri
    {
        get => _currentStickerUri;
        private set => SetProperty(ref _currentStickerUri, value);
    }

    public bool IsStickerLoopForever
    {
        get => _isStickerLoopForever;
        private set => SetProperty(ref _isStickerLoopForever, value);
    }

    public int StickerBurstLoopCount { get => _stickerBurstLoopCount; private set => SetProperty(ref _stickerBurstLoopCount, value); }
    public MascotVisualState CurrentMascotVisualState { get => _mascotVisualState; private set => SetProperty(ref _mascotVisualState, value); }
    public MascotBubbleTone CurrentMascotBubbleTone { get => _mascotBubbleTone; private set => SetProperty(ref _mascotBubbleTone, value); }
    public bool MascotBubbleForced => CurrentMascotVisualState is MascotVisualState.ConflictAlert or MascotVisualState.EscalatedAlert
        or MascotVisualState.WiredLinkDownPending or MascotVisualState.AutoHandling;

    public string MiniBadgeText => !IsPaused ? string.Empty : PauseBadgeText.Length == 0 ? "暂停" : PauseBadgeText;

    public bool HasUrgentAlert { get; private set; }
    public bool ShouldShowWindow { get; private set; }

    public string? ApplyState(GuardStateSnapshot snapshot, AppConfig config)
    {
        var previousMascotState = CurrentMascotVisualState;
        var previousStatus = _lastSnapshot?.OverallStatus;
        var previousOutcome = _lastSnapshot?.ActiveOrRecentConflict?.Outcome;
        _lastSnapshot = snapshot;
        OnPropertyChanged(nameof(HasPreemptiveLocks));
        OnPropertyChanged(nameof(WiredLinkDownPending));
        OnPropertyChanged(nameof(PreemptiveLockSummary));
        WindowOpacity = Math.Clamp(config.FloatingWindow.Opacity, 0.35, 1.0);
        IsPaused = snapshot.IsPaused || snapshot.OverallStatus == GuardOverallStatus.Paused;
        HasUrgentAlert = snapshot.OverallStatus is GuardOverallStatus.ConflictAlert or GuardOverallStatus.EscalatedAlert
            || snapshot.PreemptiveLock.WiredLinkDownPending;
        ShouldShowWindow = AutoHideEvaluator.ShouldShowFloatingWindow(config.FloatingWindow.IsVisible,
            snapshot.IsAutoHiddenByApp, HasUrgentAlert, config.AutoHide.SilenceUrgentAlertsDuringAutoHide);
        bool silenceAlerts = snapshot.IsAutoHiddenByApp && config.AutoHide.SilenceUrgentAlertsDuringAutoHide;

        // 专门网络状态行
        SpecialNetworkText = string.IsNullOrWhiteSpace(snapshot.SpecialNetwork.SummaryText)
            ? (snapshot.SpecialNetwork.IsConnected ? "已连接" : "未连接")
            : snapshot.SpecialNetwork.SummaryText;
        NetworkConnected = snapshot.SpecialNetwork.IsConnected;
        VpnState = snapshot.Vpn.State;
        OnPropertyChanged(nameof(NetworkConnected));
        OnPropertyChanged(nameof(VpnState));

        // VPN / 代理状态行
        VpnText = string.IsNullOrWhiteSpace(snapshot.Vpn.SummaryText)
            ? snapshot.Vpn.State switch
            {
                VpnDetectionState.Active => "已开启",
                VpnDetectionState.Standby => "待机（仅进程后台）",
                _ => "未开启"
            }
            : snapshot.Vpn.SummaryText;

        // 处理新冲突事件（提示音 + 自动收起倒计时）
        var incident = snapshot.ActiveOrRecentConflict;
        bool isNewIncident = incident is not null && incident.EventSequence > _lastAlertEventSequence;
        if (isNewIncident && incident is not null)
        {
            _lastAlertEventSequence = incident.EventSequence;
            if (config.PlayAlertSound && !silenceAlerts)
            {
                TryPlayAlertSound(incident.RequiresUserAttention);
            }
        }

        // 同一事件从处置中变为已完成时重新计时；周期快照不延长展示时间。
        if (!ShouldShowWindow || IsPaused || incident is null || incident.RequiresUserAttention)
            _collapseTimer.Stop();
        else if (isNewIncident || incident.Outcome != previousOutcome)
        {
            _collapseTimer.Stop();
            _collapseTimer.Start();
        }

        UpdateOverallVisuals(snapshot);
        IsLockedClickThrough = config.FloatingWindow.IsLockedClickThrough && !ShowAlertActionButtons;
        IsMiniMascotMode = config.FloatingWindow.MiniMascotMode;
        MascotBubbleEnabled = config.FloatingWindow.MascotBubbleEnabled;
        CurrentMascotVisualState = MascotPresentationPolicy.Resolve(IsPaused && !HasUrgentAlert,
            snapshot.OverallStatus == GuardOverallStatus.EscalatedAlert,
            snapshot.OverallStatus == GuardOverallStatus.ConflictAlert,
            snapshot.PreemptiveLock.WiredLinkDownPending,
            snapshot.OverallStatus == GuardOverallStatus.ConflictAutoHandling && incident?.Outcome != ConflictResolutionOutcome.AutoClosedSuccess,
            IsShowingAutoResult && incident?.Outcome == ConflictResolutionOutcome.AutoClosedSuccess,
            HasForwardLocks(snapshot),
            snapshot.SpecialNetwork.IsConnected,
            snapshot.Vpn.State != VpnDetectionState.Off,
            snapshot.PreemptiveLock.LockedFirewallRules.Any(rule => rule.Applied));
        var presentation = MascotPresentationPolicy.Get(CurrentMascotVisualState, PauseBadgeText);
        CurrentMascotBubbleTone = presentation.Tone;
        RefreshMascotHoverText();
        if (CurrentMascotVisualState != previousMascotState)
        {
            StickerBurstLoopCount = 2;
            CurrentStickerUri = _stickerPool.Next();
        }

        if (!IsMiniMascotMode)
        {
            _lastAutoBubbleState = null;
            _lastAutoBubbleIncident = 0;
            return null;
        }

        long incidentId = incident?.EventSequence ?? 0;
        if (!ShouldShowWindow)
        {
            if (!HasUrgentAlert)
            {
                _lastAutoBubbleState = CurrentMascotVisualState;
                _lastAutoBubbleIncident = incidentId;
            }
            return null;
        }

        bool newBubbleEvent = MascotPresentationPolicy.ShouldBubbleOnTransition(_lastAutoBubbleState, CurrentMascotVisualState,
            _lastAutoBubbleIncident, incidentId, MascotBubbleEnabled);
        _lastAutoBubbleState = CurrentMascotVisualState;
        _lastAutoBubbleIncident = incidentId;
        return newBubbleEvent ? presentation.Automatic : null;
    }

    public void SetWindowVisible(bool visible)
    {
        if (_disposed)
            return;

        if (visible && IsPaused)
            _uiTickTimer.Start();
        else
            _uiTickTimer.Stop();
        if (!visible)
            _collapseTimer.Stop();
    }

    private void UpdateOverallVisuals(GuardStateSnapshot snapshot)
    {
        var incident = snapshot.ActiveOrRecentConflict;
        bool showRecentAutoHandling = incident is { RequiresUserAttention: false } && _collapseTimer.IsEnabled;
        UpdateSticker(snapshot, showRecentAutoHandling);

        if (IsPaused && !HasUrgentAlert)
        {
            UpdatePauseCountdownText(snapshot);
            HeaderStatusText = "监控已暂停";
            IsAlertFlashing = false;
            IsAlertBannerVisible = false;
            ShowAlertActionButtons = false;
            ShowConflictActionButtons = false;
            ShowPreemptiveLockBar = snapshot.PreemptiveLock.HasActiveLocks;
            IsConflictForceTopmost = false;
            return;
        }

        PauseBadgeText = string.Empty;

        // 真实冲突告警优先级最高，绝不能被事前锁定状态遮蔽。
        if (snapshot.OverallStatus is GuardOverallStatus.ConflictAlert or GuardOverallStatus.EscalatedAlert)
        {
            bool isEscalated = snapshot.OverallStatus == GuardOverallStatus.EscalatedAlert;
            HeaderStatusText = isEscalated ? "熔断强告警 · 需人工介入" : "互斥冲突 · 强提醒";
            IsAlertFlashing = ShouldShowWindow;
            IsAlertBannerVisible = true;
            ShowConflictActionButtons = true;
            ShowAlertActionButtons = true;
            ShowPreemptiveLockBar = false;
            IsConflictForceTopmost = true;
            AlertTitle = !string.IsNullOrWhiteSpace(incident?.Title)
                ? incident!.Title
                : (isEscalated ? "自动关闭连续受阻，已停止强杀" : "检测到专门网络与 VPN 同时开启");
            AlertDetail = !string.IsNullOrWhiteSpace(incident?.Detail)
                ? incident!.Detail
                : "请立即关闭 VPN 或暂停监控，避免网络策略冲突。";
            return;
        }

        if (snapshot.PreemptiveLock.WiredLinkDownPending)
        {
            HeaderStatusText = "有线网已断开并锁定网口";
            IsAlertFlashing = ShouldShowWindow;
            IsAlertBannerVisible = true;
            ShowConflictActionButtons = false;
            ShowAlertActionButtons = true;
            ShowPreemptiveLockBar = false;
            IsConflictForceTopmost = true;
            AlertTitle = snapshot.PreemptiveLock.WiredLinkDownMessage ?? WiredLinkDownLine;
            AlertDetail = "请选择关闭 VPN 并解锁网口，或保持 VPN 并解锁网口。";
            return;
        }

        // 自动关闭模式：在展示窗口期内显示处置摘要与红框提示，超时自动收起
        if (showRecentAutoHandling && incident is not null)
        {
            HeaderStatusText = incident.Outcome == ConflictResolutionOutcome.AutoClosedSuccess
                ? "已自动阻断冲突" : "正在处置冲突";
            IsAlertFlashing = ShouldShowWindow;
            IsAlertBannerVisible = true;
            ShowConflictActionButtons = false;
            ShowAlertActionButtons = false;
            ShowPreemptiveLockBar = false;
            IsConflictForceTopmost = true;
            AlertTitle = string.IsNullOrWhiteSpace(incident.Title) ? "已自动关闭 VPN 并刷新代理" : incident.Title;
            AlertDetail = string.IsNullOrWhiteSpace(incident.Detail) ? "冲突已处置，此提示将在数秒后自动收起。" : incident.Detail;
            return;
        }

        if (snapshot.PreemptiveLock.HasActiveLocks)
        {
            HeaderStatusText = HasForwardLocks(snapshot) ? "校园网已前置锁定 · 安全保护中"
                : snapshot.SpecialNetwork.IsConnected && snapshot.PreemptiveLock.LockedFirewallRules.Any(rule => rule.Applied)
                    ? "校园网在线 · 已禁 VPN 联网" : "VPN 联网限制待确认或恢复";
            IsAlertFlashing = false;
            IsAlertBannerVisible = false;
            ShowConflictActionButtons = false;
            ShowAlertActionButtons = false;
            ShowPreemptiveLockBar = true;
            IsConflictForceTopmost = false;
            return;
        }

        // 正常安全态
        HeaderStatusText = snapshot.SpecialNetwork.IsConnected ? "专门网受保护" : "守护运行中";
        IsAlertFlashing = false;
        IsAlertBannerVisible = false;
        ShowConflictActionButtons = false;
        ShowAlertActionButtons = false;
        ShowPreemptiveLockBar = false;
        IsConflictForceTopmost = false;
    }

    private void OnUiTick(object? sender, EventArgs e)
    {
        if (_lastSnapshot is null)
        {
            return;
        }

        if (IsPaused && !HasUrgentAlert)
        {
            UpdatePauseCountdownText(_lastSnapshot);
            HeaderStatusText = "监控已暂停";
        }
    }

    private void OnCollapse(object? sender, EventArgs e)
    {
        _collapseTimer.Stop();
        if (_lastSnapshot is not null)
        {
            var previousMascotState = CurrentMascotVisualState;
            UpdateOverallVisuals(_lastSnapshot);
            CurrentMascotVisualState = MascotPresentationPolicy.Resolve(IsPaused && !HasUrgentAlert,
                _lastSnapshot.OverallStatus == GuardOverallStatus.EscalatedAlert,
                _lastSnapshot.OverallStatus == GuardOverallStatus.ConflictAlert,
                _lastSnapshot.PreemptiveLock.WiredLinkDownPending,
                _lastSnapshot.OverallStatus == GuardOverallStatus.ConflictAutoHandling && _lastSnapshot.ActiveOrRecentConflict?.Outcome != ConflictResolutionOutcome.AutoClosedSuccess,
                false,
                HasForwardLocks(_lastSnapshot),
                _lastSnapshot.SpecialNetwork.IsConnected,
                _lastSnapshot.Vpn.State != VpnDetectionState.Off,
                _lastSnapshot.PreemptiveLock.LockedFirewallRules.Any(rule => rule.Applied));
            CurrentMascotBubbleTone = MascotPresentationPolicy.Get(CurrentMascotVisualState, PauseBadgeText).Tone;
            IsStickerLoopForever = false;
            if (previousMascotState != CurrentMascotVisualState)
            {
                StickerBurstLoopCount = 2;
                CurrentStickerUri = _stickerPool.Next();
            }
        }
        RefreshMascotHoverText();
    }

    public string GetMascotPokeText(bool frequentPokes)
    {
        var presentation = MascotPresentationPolicy.Get(CurrentMascotVisualState, PauseBadgeText);
        var lines = frequentPokes && CurrentMascotVisualState is not (MascotVisualState.Paused or MascotVisualState.ConflictAlert
            or MascotVisualState.EscalatedAlert or MascotVisualState.WiredLinkDownPending or MascotVisualState.AutoHandling)
            ? MascotPresentationPolicy.FrequentPokes : presentation.Poke;
        string line = PickMascotLine(lines.ToArray());
        StickerBurstLoopCount = IsStickerLoopForever ? 2 : 1;
        CurrentStickerUri = _stickerPool.Next();
        return line;
    }

    private bool IsShowingAutoResult => _collapseTimer.IsEnabled
        && _lastSnapshot?.ActiveOrRecentConflict?.Outcome == ConflictResolutionOutcome.AutoClosedSuccess;

    private bool IsHandlingAutomatically => _lastSnapshot?.OverallStatus == GuardOverallStatus.ConflictAutoHandling
        && _lastSnapshot.ActiveOrRecentConflict?.Outcome != ConflictResolutionOutcome.AutoClosedSuccess;

    private void RefreshMascotHoverText()
    {
        MascotHoverText = MascotPresentationPolicy.Get(CurrentMascotVisualState, PauseBadgeText).Hover;
    }

    private string PickMascotLine(string[] lines)
    {
        int index = Random.Shared.Next(lines.Length);
        if (lines[index] == _lastMascotLine && lines.Length > 1)
            index = (index + Random.Shared.Next(1, lines.Length)) % lines.Length;
        return RememberMascotLine(lines[index]);
    }

    private string RememberMascotLine(string line) => _lastMascotLine = line;

    public void WakeMascotSticker()
    {
        if (!IsMiniMascotMode || IsStickerLoopForever) return;
        StickerBurstLoopCount = Random.Shared.Next(1, 3);
        CurrentStickerUri = _stickerPool.Next();
    }

    private void UpdateSticker(GuardStateSnapshot snapshot, bool showRecentAutoHandling)
    {
        bool isActiveAutoHandling = snapshot.OverallStatus == GuardOverallStatus.ConflictAutoHandling
            && snapshot.ActiveOrRecentConflict?.Outcome != ConflictResolutionOutcome.AutoClosedSuccess;
        bool alert = !IsPaused && (snapshot.OverallStatus is GuardOverallStatus.ConflictAlert or GuardOverallStatus.EscalatedAlert
            || snapshot.PreemptiveLock.WiredLinkDownPending
            || isActiveAutoHandling
            || showRecentAutoHandling);
        IsStickerLoopForever = alert;
        if (IsStickerLoopForever) StickerBurstLoopCount = 2;
    }

    private void UpdatePauseCountdownText(GuardStateSnapshot snapshot)
    {
        if (snapshot.PauseRemaining is { } rem && rem > TimeSpan.Zero)
        {
            PauseBadgeText = rem.TotalHours >= 1
                ? $"{(int)rem.TotalHours:D2}:{rem.Minutes:D2}:{rem.Seconds:D2}"
                : $"{rem.Minutes:D2}:{rem.Seconds:D2}";
        }
        else
        {
            PauseBadgeText = string.Empty;
        }
    }

    private static void TryPlayAlertSound(bool urgent)
    {
        try
        {
            if (urgent)
            {
                SystemSounds.Hand.Play();
            }
            else
            {
                SystemSounds.Exclamation.Play();
            }
        }
        catch
        {
            // 无音频设备时静默忽略
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _collapseTimer.Stop();
        _collapseTimer.Tick -= OnCollapse;
        _uiTickTimer.Stop();
        _uiTickTimer.Tick -= OnUiTick;
    }
}
