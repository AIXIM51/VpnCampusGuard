using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.ViewModels;
using VpnCampusGuard.Views.Controls;
using WinForms = System.Windows.Forms;
using WpfButton = System.Windows.Controls.Button;
using WpfMenuItem = System.Windows.Controls.MenuItem;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfPoint = System.Windows.Point;

namespace VpnCampusGuard.Views;

public partial class FloatingStatusWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020;
    private const long WsExToolWindow = 0x00000080;
    private const long WsExNoActivate = 0x08000000;
    private const double DefaultEdgeMargin = 12.0;
    private const double MiniWindowSize = 124 + 2 * 6;
    private const double CardWindowWidth = 326 + 2 * 6;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private readonly FloatingStatusViewModel _viewModel;
    private readonly DispatcherTimer _singleClickTimer;
    private readonly DispatcherTimer _noticeTimer;
    private readonly double _positionDpiScale = GetDpiForSystem() / 96.0;
    private double? _savedLeft;
    private double? _savedTop;
    private bool _isLockedClickThrough;
    private bool _effectiveClickThrough;
    private bool _forcingTopmost;
    private bool _isApplyingPosition;
    private bool _dragging;
    private bool _allowClose;
    private bool _isClosing;
    private bool _applyingSnapshot;
    private bool _isMascotLayout;
    private bool _isContextMenuOpen;
    private bool _manualDetails;
    private bool _dismissedAutoDetails;
    private (GuardOverallStatus? Status, string? WiredAdapterId) _activeAlertKey;
    private MascotCompanionWindow? _bubbleWindow;
    private MascotCompanionWindow? _detailsWindow;
    private bool _timedNotice;
    private double _miniMeasuredWidth = MiniWindowSize;
    private double _miniMeasuredHeight = MiniWindowSize;
    private WpfPoint? _dragStart;
    private long _lastPokeAt;
    private int _pokeCount;

    public FloatingStatusWindow(FloatingStatusViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _singleClickTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(230) };
        _singleClickTimer.Tick += OnSingleClick;
        _noticeTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(4.2) };
        _noticeTimer.Tick += OnNoticeExpired;

        InitializeComponent();
        DataContext = _viewModel;
        RootCard.ResolveCloseRequested += (_, _) => ResolveWiredCloseRequested?.Invoke();
        RootCard.ResolveKeepRequested += (_, _) => ResolveWiredKeepRequested?.Invoke();
        RootCard.UnlockNetworkRequested += (_, _) => UnlockNetworkRequested?.Invoke();
        _viewModel.PropertyChanged += OnStatusChanged;
        MiniSticker.IdleWakeRequested += OnStickerIdleWakeRequested;
        SourceInitialized += (_, _) => SetExtendedStyles(new WindowInteropHelper(this).Handle, _effectiveClickThrough);
        Loaded += (_, _) => EnsureValidPosition();
        SizeChanged += OnSizeChanged;
        LocationChanged += (_, _) => { if (!_isApplyingPosition) RepositionCompanions(); };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(EnsureValidPosition);
        IsVisibleChanged += OnWindowVisibilityChanged;
        MouseLeave += (_, _) => { if (!_isMascotLayout) _dragStart = null; };
        PreviewMouseMove += OnWindowMouseMove;
        PreviewMouseLeftButtonUp += OnWindowMouseLeftButtonUp;
        LostMouseCapture += (_, _) => { if (!IsMouseCaptured && _isMascotLayout) _dragStart = null; };
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
    }

    public event Action? OpenMainWindowRequested;
    public event Action? CloseVpnNowRequested;
    public event Action? ResolveWiredCloseRequested;
    public event Action? ResolveWiredKeepRequested;
    public event Action? UnlockNetworkRequested;
    public event Action<TimeSpan>? PauseMonitoringRequested;
    public event Action<double?, double?>? CustomPositionChanged;
    public event Action<bool>? LockStateToggleRequested;
    public event Action<bool>? MiniMascotModeToggleRequested;
    public event Action<bool>? MascotBubbleToggleRequested;
    public event Action? HideRequested;

    public void InitializePlacement(FloatingWindowSettings settings)
    {
        _savedLeft = settings.CustomLeft;
        _savedTop = settings.CustomTop;
        ApplyLayout(settings.MiniMascotMode);
        EnsureValidPosition();
    }

    public void ApplyConfigAndSnapshot(GuardStateSnapshot snapshot, AppConfig config)
    {
        if (_isClosing)
            return;

        _isLockedClickThrough = config.FloatingWindow.IsLockedClickThrough;
        if (!_dragging)
        {
            _savedLeft = config.FloatingWindow.CustomLeft;
            _savedTop = config.FloatingWindow.CustomTop;
        }

        bool wasPaused = _viewModel.IsPaused;
        string? notice;
        _applyingSnapshot = true;
        try
        {
            notice = _viewModel.ApplyState(snapshot, config);
        }
        finally
        {
            _applyingSnapshot = false;
        }

        var alertKey = _viewModel.ShowAlertActionButtons
            ? (snapshot.OverallStatus is GuardOverallStatus.ConflictAlert or GuardOverallStatus.EscalatedAlert ? (GuardOverallStatus?)snapshot.OverallStatus : null,
                snapshot.PreemptiveLock.WiredLinkDownAdapterId)
            : (null, null);
        if (_activeAlertKey != alertKey)
        {
            _activeAlertKey = alertKey;
            _dismissedAutoDetails = false;
            if (alertKey.Item1 is not null || alertKey.Item2 is not null)
                ClearNotice();
        }
        if ((_viewModel.IsPaused && !wasPaused) || (!_viewModel.MascotBubbleEnabled && !_viewModel.MascotBubbleForced))
            ClearNotice();

        RefreshPresentation();
        _bubbleWindow?.RefreshTone();
        if (notice is not null)
            ShowTimedNotice(notice);
    }

    public void PreviewOpacity(double opacity)
    {
        double clamped = Math.Clamp(opacity, 0.35, 1.0);
        RootCard.SetCurrentValue(OpacityProperty, clamped);
        MiniMascotHost.SetCurrentValue(OpacityProperty, clamped);
        _bubbleWindow?.PreviewOpacity(clamped);
        _detailsWindow?.PreviewOpacity(clamped);
    }

    public void ResetToDefaultCorner(bool notifyPersist = true)
    {
        _savedLeft = null;
        _savedTop = null;
        EnsureValidPosition();
        if (notifyPersist)
            CustomPositionChanged?.Invoke(null, null);
    }

    public void ForceCloseWindow()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _isClosing = true;
        SuspendMascot();
        CloseCompanions();
        _singleClickTimer.Tick -= OnSingleClick;
        _noticeTimer.Tick -= OnNoticeExpired;
        _viewModel.PropertyChanged -= OnStatusChanged;
        MiniSticker.IdleWakeRequested -= OnStickerIdleWakeRequested;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        base.OnClosing(e);
    }

    private void OnStatusChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_applyingSnapshot)
            return;

        if (e.PropertyName is nameof(FloatingStatusViewModel.IsAlertBannerVisible)
                or nameof(FloatingStatusViewModel.IsConflictForceTopmost)
                or nameof(FloatingStatusViewModel.ShowAlertActionButtons))
            RefreshPresentation();
        else if (e.PropertyName is nameof(FloatingStatusViewModel.MascotHoverText) or nameof(FloatingStatusViewModel.CurrentMascotBubbleTone)
                 or nameof(FloatingStatusViewModel.MascotBubbleEnabled) or nameof(FloatingStatusViewModel.MascotBubbleForced))
        {
            RefreshTone();
            RefreshHoverBubble();
            if (_viewModel.MascotBubbleForced && !_timedNotice)
            {
                ShowTimedNotice(MascotPresentationPolicy.Get(_viewModel.CurrentMascotVisualState, _viewModel.PauseBadgeText).Automatic ?? _viewModel.MascotHoverText);
                RefreshDetails();
            }
        }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isMascotLayout)
        {
            _miniMeasuredWidth = e.NewSize.Width;
            _miniMeasuredHeight = e.NewSize.Height;
        }
        EnsureValidPosition();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(EnsureValidPosition);

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.WorkArea))
            Dispatcher.BeginInvoke(EnsureValidPosition);
    }

    private bool CanShowCompanions => IsVisible && _isMascotLayout && !_dragging && !_isClosing;
    private bool IsHoveringMascot => CanShowCompanions && !_effectiveClickThrough && !_isContextMenuOpen && MiniMascotHost.IsMouseOver;
    private bool DetailsRequested => _manualDetails || (_viewModel.ShowAlertActionButtons && !_dismissedAutoDetails);

    private void RefreshPresentation()
    {
        if (_isClosing)
            return;
        bool shouldShow = _viewModel.ShouldShowWindow;
        if (!shouldShow && IsVisible)
            Hide();
        if (_dragging)
            return;
        ApplyLayout(_viewModel.IsMiniMascotMode);

        // 强提醒时临时解除穿透，不修改原来的锁定偏好。
        _effectiveClickThrough = _isLockedClickThrough && !_viewModel.ShowAlertActionButtons;
        SetExtendedStyles(new WindowInteropHelper(this).Handle, _effectiveClickThrough);
        if (_effectiveClickThrough)
            CancelClickAndGrip();

        EnsureValidPosition();
        if (shouldShow && !IsVisible)
            Show();
        bool forceTopmost = shouldShow && (_viewModel.HasUrgentAlert || (!_isMascotLayout && _viewModel.IsConflictForceTopmost));
        if (forceTopmost && !_forcingTopmost)
        {
            Topmost = false;
            Topmost = true;
        }
        _forcingTopmost = forceTopmost;

        MiniSticker.IsAnimationEnabled = CanShowCompanions;
        _viewModel.SetWindowVisible(IsVisible);
        RefreshDetails();
        RefreshMascotHover();
    }

    private void ApplyLayout(bool mascot)
    {
        if (_isMascotLayout == mascot)
            return;
        SuspendMascot();
        CardContextMenu.IsOpen = false;
        if (!mascot)
        {
            _manualDetails = false;
            CloseCompanions();
        }
        else
        {
            _miniMeasuredWidth = _miniMeasuredHeight = MiniWindowSize;
            _dismissedAutoDetails = false;
        }
        _isMascotLayout = mascot;
        RootCard.Visibility = mascot ? Visibility.Collapsed : Visibility.Visible;
        MiniMascotHost.Visibility = mascot ? Visibility.Visible : Visibility.Collapsed;
    }

    private void EnsureValidPosition()
    {
        if (_dragging || _isApplyingPosition || _isClosing || new WindowInteropHelper(this).Handle == IntPtr.Zero)
            return;

        var dpi = VisualTreeHelper.GetDpi(this);
        double width = _isMascotLayout ? _miniMeasuredWidth : CardWindowWidth;
        double height = _isMascotLayout ? _miniMeasuredHeight : (ActualHeight > 0 ? ActualHeight : 112);
        bool custom = TryGetSavedPosition(dpi, out var area, out var savedLeft, out var savedTop);
        if (!custom)
            area = WinForms.Screen.PrimaryScreen is { } screen ? ToDip(screen.WorkingArea, dpi) : SystemParameters.WorkArea;

        double left = custom ? savedLeft : area.Right - width - DefaultEdgeMargin;
        double top = custom ? savedTop : area.Bottom - height - DefaultEdgeMargin;
        if (_isMascotLayout)
        {
            double miniLeft = ClampEdge(custom ? savedLeft : area.Right - MiniWindowSize - DefaultEdgeMargin,
                area.Left, area.Right, MiniWindowSize);
            double miniTop = ClampEdge(custom ? savedTop : area.Bottom - MiniWindowSize - DefaultEdgeMargin,
                area.Top, area.Bottom, MiniWindowSize);
            bool anchorRight = miniLeft + MiniWindowSize / 2 >= area.Left + area.Width / 2;
            bool anchorBottom = miniTop + MiniWindowSize / 2 >= area.Top + area.Height / 2;
            // 将系统可能增加的透明留白朝向工作区内侧。
            MiniMascotHost.HorizontalAlignment = anchorRight ? System.Windows.HorizontalAlignment.Right : System.Windows.HorizontalAlignment.Left;
            MiniMascotHost.VerticalAlignment = anchorBottom ? VerticalAlignment.Bottom : VerticalAlignment.Top;
            left = miniLeft + (anchorRight ? MiniWindowSize - width : 0);
            top = miniTop + (anchorBottom ? MiniWindowSize - height : 0);
        }

        _isApplyingPosition = true;
        try
        {
            Left = ClampEdge(left, area.Left, area.Right, width);
            Top = ClampEdge(top, area.Top, area.Bottom, height);
        }
        finally
        {
            _isApplyingPosition = false;
        }
        RepositionCompanions();
    }

    private bool TryGetSavedPosition(DpiScale dpi, out Rect area, out double left, out double top)
    {
        area = Rect.Empty;
        left = top = 0;
        if (_savedLeft is not { } savedLeft || _savedTop is not { } savedTop
            || !double.IsFinite(savedLeft) || !double.IsFinite(savedTop))
            return false;

        // 保留旧配置使用的系统 DPI 桌面坐标。
        double pxLeft = savedLeft * _positionDpiScale;
        double pxTop = savedTop * _positionDpiScale;
        left = pxLeft / dpi.DpiScaleX;
        top = pxTop / dpi.DpiScaleY;
        double centerX = pxLeft + MiniWindowSize / 2 * dpi.DpiScaleX;
        double centerY = pxTop + MiniWindowSize / 2 * dpi.DpiScaleY;
        var screens = WinForms.Screen.AllScreens;
        var screen = _isMascotLayout ? screens.FirstOrDefault(s => Contains(s.WorkingArea, centerX, centerY)) : null;
        screen ??= screens.FirstOrDefault(s => Contains(s.WorkingArea, pxLeft, pxTop));
        if (screen is null)
            return false;

        area = ToDip(screen.WorkingArea, dpi);
        return true;
    }

    private static bool Contains(System.Drawing.Rectangle area, double x, double y) =>
        x >= area.Left && x < area.Right && y >= area.Top && y < area.Bottom;

    private static Rect ToDip(System.Drawing.Rectangle area, DpiScale dpi) =>
        new(area.X / dpi.DpiScaleX, area.Y / dpi.DpiScaleY, area.Width / dpi.DpiScaleX, area.Height / dpi.DpiScaleY);

    private static double ClampEdge(double value, double start, double end, double size) =>
        Math.Clamp(value, start, Math.Max(start, end - size));

    private void RepositionCompanions()
    {
        if (!CanShowCompanions)
            return;

        if (_detailsWindow is { IsVisible: true } details)
            details.Reposition();
        if (_bubbleWindow is { IsVisible: true } bubble)
            bubble.Reposition();
    }

    private void RefreshDetails()
    {
        string label = DetailsRequested ? "收起详情卡片" : "展开详情卡片";
        MiDetails.Header = label;
        MascotDetailsButton.Content = DetailsRequested ? "×" : "…";
        MascotDetailsButton.ToolTip = label;
        AutomationProperties.SetName(MascotDetailsButton, label);
        if (!CanShowCompanions || !DetailsRequested)
        {
            _detailsWindow?.HideNow();
            return;
        }

        if (_detailsWindow is null)
        {
            var card = new FloatingStatusCard { IsCompanion = true };
            card.CloseVpnNowRequested += OnCloseVpnNowClick;
            card.ResolveCloseRequested += (_, _) => ResolveWiredCloseRequested?.Invoke();
            card.ResolveKeepRequested += (_, _) => ResolveWiredKeepRequested?.Invoke();
            card.UnlockNetworkRequested += (_, _) => UnlockNetworkRequested?.Invoke();
            card.PauseRequested += OnPause10MinutesClick;
            card.DismissRequested += OnToggleDetailsClick;
            _detailsWindow = new MascotCompanionWindow(this, MiniMascotHost, _viewModel, card);
            _detailsWindow.PreviewOpacity(MiniMascotHost.Opacity);
        }
        _detailsWindow.ShowAligned(_effectiveClickThrough, forceTopmost: _viewModel.ShowAlertActionButtons);
    }

    private void OnToggleDetailsClick(object sender, RoutedEventArgs e)
    {
        if (!CanShowCompanions || _effectiveClickThrough)
            return;

        if (DetailsRequested)
        {
            _manualDetails = false;
            _dismissedAutoDetails = _viewModel.ShowAlertActionButtons;
        }
        else
        {
            _manualDetails = true;
            _dismissedAutoDetails = false;
        }
        RefreshDetails();
    }

    private void OnMiniMouseEnter(object sender, WpfMouseEventArgs e) => RefreshMascotHover();
    private void OnMiniMouseLeave(object sender, WpfMouseEventArgs e) => RefreshMascotHover();

    private void RefreshMascotHover()
    {
        bool hovering = IsHoveringMascot;
        MiniSticker.IsHoverWake = hovering;
        if (hovering && MascotDetailsButton.Visibility != Visibility.Visible)
        {
            MascotDetailsButton.Visibility = Visibility.Visible;
            MascotDetailsButton.BeginAnimation(OpacityProperty, new DoubleAnimation(0, .88, TimeSpan.FromMilliseconds(150)));
        }
        else if (!hovering)
        {
            MascotDetailsButton.Visibility = Visibility.Collapsed;
            MascotDetailsButton.BeginAnimation(OpacityProperty, null);
        }

        RefreshHoverBubble();
    }

    private void RefreshHoverBubble()
    {
        if (!CanShowCompanions || (!_viewModel.MascotBubbleEnabled && !_viewModel.MascotBubbleForced))
        {
            _bubbleWindow?.HideNow();
            return;
        }
        if (_timedNotice)
            return;

        if (IsHoveringMascot)
            GetBubbleWindow().ShowBubble(_viewModel.MascotHoverText, animateReplacement: false);
        else
            _bubbleWindow?.FadeOut();
    }

    private void OnStickerIdleWakeRequested(object? sender, EventArgs e)
    {
        if (!CanShowCompanions) return;
        _viewModel.WakeMascotSticker();
    }

    private void RefreshTone()
    {
        _bubbleWindow?.RefreshTone();
    }

    private MascotCompanionWindow GetBubbleWindow()
    {
        if (_bubbleWindow is null)
        {
            _bubbleWindow = new MascotCompanionWindow(this, MiniMascotHost, _viewModel);
            _bubbleWindow.PreviewOpacity(MiniMascotHost.Opacity);
        }
        return _bubbleWindow;
    }

    private void ShowTimedNotice(string text)
    {
        if (!CanShowCompanions || (!_viewModel.MascotBubbleEnabled && !_viewModel.MascotBubbleForced))
            return;

        _timedNotice = true;
        GetBubbleWindow().ShowBubble(text, animateReplacement: true);
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    private void OnNoticeExpired(object? sender, EventArgs e)
    {
        ClearNotice();
        if (IsHoveringMascot && (_viewModel.MascotBubbleEnabled || _viewModel.MascotBubbleForced))
            GetBubbleWindow().ShowBubble(_viewModel.MascotHoverText, animateReplacement: true);
        else
            RefreshHoverBubble();
    }

    private void ClearNotice()
    {
        _noticeTimer.Stop();
        _timedNotice = false;
    }

    private void OnWindowVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
        {
            CardContextMenu.IsOpen = false;
            SuspendMascot();
            _viewModel.SetWindowVisible(false);
            _forcingTopmost = false;
        }
    }

    private void SuspendMascot()
    {
        CancelClickAndGrip();
        ClearNotice();
        _pokeCount = 0;
        _bubbleWindow?.HideNow();
        _detailsWindow?.HideNow();
        MiniSticker.IsAnimationEnabled = false;
        MiniSticker.IsHoverWake = false;
        MascotDetailsButton.Visibility = Visibility.Collapsed;
        MascotDetailsButton.BeginAnimation(OpacityProperty, null);
        PokeScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PokeScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        PokeLift.BeginAnimation(TranslateTransform.YProperty, null);
    }

    private void CloseCompanions()
    {
        _bubbleWindow?.Close();
        _detailsWindow?.Close();
        _bubbleWindow = _detailsWindow = null;
    }

    private void CancelClickAndGrip()
    {
        _singleClickTimer.Stop();
        _dragStart = null;
        if (IsMouseCaptured)
            ReleaseMouseCapture();
    }

    private void OnSingleClick(object? sender, EventArgs e)
    {
        _singleClickTimer.Stop();
        if (!CanShowCompanions || _effectiveClickThrough || _isContextMenuOpen || _dragStart is not null)
            return;

        AnimatePoke();
        long now = Environment.TickCount64;
        if (_pokeCount == 0 || now - _lastPokeAt > 2500)
            _pokeCount = 0;
        _lastPokeAt = now;
        bool frequent = ++_pokeCount == 4;
        if (frequent)
            _pokeCount = 0;
        ShowTimedNotice(_viewModel.GetMascotPokeText(frequent));
    }

    private void AnimatePoke()
    {
        static DoubleAnimationUsingKeyFrames Motion(double press, double bounce, double rest) => new()
        {
            FillBehavior = FillBehavior.Stop,
            KeyFrames =
            {
                new EasingDoubleKeyFrame(press, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(55)),
                    new QuadraticEase { EasingMode = EasingMode.EaseOut }),
                new EasingDoubleKeyFrame(bounce, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(125)),
                    new QuadraticEase { EasingMode = EasingMode.EaseOut }),
                new EasingDoubleKeyFrame(rest, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220)),
                    new QuadraticEase { EasingMode = EasingMode.EaseInOut })
            }
        };
        PokeScale.BeginAnimation(ScaleTransform.ScaleXProperty, Motion(1.035, .99, 1));
        PokeScale.BeginAnimation(ScaleTransform.ScaleYProperty, Motion(.95, 1.025, 1));
        PokeLift.BeginAnimation(TranslateTransform.YProperty, Motion(1, -3.5, 0));
    }

    private void OnMascotMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_effectiveClickThrough || _dragging || IsFromButton(e))
            return;

        // 桌宠只在单击确认窗口内合并两次点击，较慢的连续点击仍可触发互动。
        if (_singleClickTimer.IsEnabled && e.ClickCount >= 2)
        {
            CancelClickAndGrip();
            _pokeCount = 0;
            OpenMainWindowRequested?.Invoke();
        }
        else
        {
            _dragStart = e.GetPosition(this);
            if (!CaptureMouse())
                _dragStart = null;
        }
        e.Handled = true;
    }

    private void OnCardMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_effectiveClickThrough || IsFromButton(e))
            return;
        if (e.ClickCount == 2)
        {
            OpenMainWindowRequested?.Invoke();
            e.Handled = true;
            return;
        }
        _dragStart = e.GetPosition(this);
    }

    private void OnWindowMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        bool wasMascotClick = _isMascotLayout && !_dragging && _dragStart is not null;
        _dragStart = null;
        if (!wasMascotClick)
            return;

        ReleaseMouseCapture();
        _singleClickTimer.Stop();
        _singleClickTimer.Start();
        e.Handled = true;
    }

    private void OnWindowMouseMove(object sender, WpfMouseEventArgs e)
    {
        if (_dragging || _dragStart is not { } start)
            return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _dragStart = null;
            if (IsMouseCaptured)
                ReleaseMouseCapture();
            return;
        }

        var current = e.GetPosition(this);
        if (Math.Abs(current.X - start.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(current.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _dragging = true;
        _dragStart = null;
        if (_isMascotLayout)
            SuspendMascot();

        var beforeDpi = VisualTreeHelper.GetDpi(this);
        double beforeX = Left * beforeDpi.DpiScaleX;
        double beforeY = Top * beforeDpi.DpiScaleY;
        try
        {
            DragMove();
            var dpi = VisualTreeHelper.GetDpi(this);
            if (!_isClosing && (Math.Abs(Left * dpi.DpiScaleX - beforeX) >= 1 || Math.Abs(Top * dpi.DpiScaleY - beforeY) >= 1))
                SaveDraggedPosition(dpi);
        }
        catch (InvalidOperationException)
        {
            // 按键可能已在系统开始拖拽之前释放。
        }
        finally
        {
            _dragging = false;
            RefreshPresentation();
        }
    }

    private void SaveDraggedPosition(DpiScale dpi)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var area = ToDip(WinForms.Screen.FromHandle(hwnd).WorkingArea, dpi);
        double left = Left;
        double top = Top;
        if (_isMascotLayout)
        {
            if (MiniMascotHost.HorizontalAlignment == System.Windows.HorizontalAlignment.Right)
                left += ActualWidth - MiniWindowSize;
            if (MiniMascotHost.VerticalAlignment == VerticalAlignment.Bottom)
                top += ActualHeight - MiniWindowSize;
        }
        double width = _isMascotLayout ? MiniWindowSize : ActualWidth;
        double height = _isMascotLayout ? MiniWindowSize : ActualHeight;
        _savedLeft = ClampEdge(left, area.Left, area.Right, width) * dpi.DpiScaleX / _positionDpiScale;
        _savedTop = ClampEdge(top, area.Top, area.Bottom, height) * dpi.DpiScaleY / _positionDpiScale;
        CustomPositionChanged?.Invoke(_savedLeft, _savedTop);
    }

    private void OnContextMenuOpened(object sender, RoutedEventArgs e)
    {
        _isContextMenuOpen = true;
        CancelClickAndGrip();
        MiStandardLock.Visibility = _isMascotLayout ? Visibility.Collapsed : Visibility.Visible;
        MiMascotLock.IsChecked = _isLockedClickThrough;
        RefreshMascotHover();
    }

    private void OnContextMenuClosed(object sender, RoutedEventArgs e)
    {
        _isContextMenuOpen = false;
        RefreshMascotHover();
    }

    private void OnCloseVpnNowClick(object sender, RoutedEventArgs e) => CloseVpnNowRequested?.Invoke();
    private void OnPause10MinutesClick(object sender, RoutedEventArgs e) => PauseMonitoringRequested?.Invoke(TimeSpan.FromMinutes(10));
    private void OnMenuOpenMainClick(object sender, RoutedEventArgs e) => OpenMainWindowRequested?.Invoke();
    private void OnMenuResetPositionClick(object sender, RoutedEventArgs e) => ResetToDefaultCorner(notifyPersist: true);
    private void OnMenuLockClick(object sender, RoutedEventArgs e) => LockStateToggleRequested?.Invoke(!_isLockedClickThrough);
    private void OnMenuPause10Click(object sender, RoutedEventArgs e) => OnPause10MinutesClick(sender, e);
    private void OnMenuUnlockNetworkClick(object sender, RoutedEventArgs e) => UnlockNetworkRequested?.Invoke();
    private void OnMenuHideClick(object sender, RoutedEventArgs e) => HideRequested?.Invoke();

    private void OnMenuToggleMiniMascotClick(object sender, RoutedEventArgs e)
    {
        bool requested = MiMiniMascotMode.IsChecked;
        MiMiniMascotMode.GetBindingExpression(WpfMenuItem.IsCheckedProperty)?.UpdateTarget();
        MiniMascotModeToggleRequested?.Invoke(requested);
    }

    private void OnMenuToggleMascotBubbleClick(object sender, RoutedEventArgs e)
    {
        bool requested = MiMascotBubble.IsChecked;
        MiMascotBubble.GetBindingExpression(WpfMenuItem.IsCheckedProperty)?.UpdateTarget();
        MascotBubbleToggleRequested?.Invoke(requested);
    }

    private static bool IsFromButton(MouseButtonEventArgs e)
    {
        for (var node = e.OriginalSource as DependencyObject; node is not null;
             node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
        {
            if (node is WpfButton)
                return true;
        }
        return false;
    }

    internal static void SetExtendedStyles(IntPtr hwnd, bool clickThrough, bool noActivate = false)
    {
        if (hwnd == IntPtr.Zero)
            return;

        long original = IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, GwlExStyle).ToInt64() : GetWindowLong32(hwnd, GwlExStyle);
        long updated = original | WsExToolWindow;
        if (noActivate)
            updated |= WsExNoActivate;
        updated = clickThrough ? updated | WsExTransparent : updated & ~WsExTransparent;
        if (updated == original)
            return;

        if (IntPtr.Size == 8)
            SetWindowLongPtr64(hwnd, GwlExStyle, new IntPtr(updated));
        else
            SetWindowLong32(hwnd, GwlExStyle, unchecked((int)updated));
    }
}
