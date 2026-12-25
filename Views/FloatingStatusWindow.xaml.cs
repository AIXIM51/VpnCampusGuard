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
    private const double WindowPadding = 6;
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
    private GuardOverallStatus? _activeAlertKey;
    private MascotCompanionWindow? _bubbleWindow;
    private MascotCompanionWindow? _detailsWindow;
    private bool _timedNotice;
    private WpfPoint? _dragStart;

    public FloatingStatusWindow(FloatingStatusViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _noticeTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(4.2) };
        _noticeTimer.Tick += OnNoticeExpired;

        InitializeComponent();
        DataContext = _viewModel;
        RootCard.UnlockNetworkRequested += (_, _) => UnlockNetworkRequested?.Invoke();
        _viewModel.PropertyChanged += OnStatusChanged;
        InitializeMascotExperience();
        ResizeMascot();
        SourceInitialized += (_, _) => SetExtendedStyles(new WindowInteropHelper(this).Handle, _effectiveClickThrough);
        Loaded += (_, _) => EnsureValidPosition();
        SizeChanged += OnSizeChanged;
        LocationChanged += (_, _) => { if (!_isApplyingPosition) RepositionCompanions(); };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(EnsureValidPosition);
        IsVisibleChanged += OnWindowVisibilityChanged;
        MouseLeave += (_, _) => { if (!_isMascotLayout) _dragStart = null; };
        PreviewMouseMove += OnWindowMouseMove;
        PreviewMouseLeftButtonUp += OnWindowMouseLeftButtonUp;
        LostMouseCapture += (_, _) => { if (_mascotPress is not null) FinishMascotDrag(commit: true, click: false); };
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
    }

    public event Action? OpenMainWindowRequested;
    public event Action? CloseVpnNowRequested;
    public event Action? UnlockNetworkRequested;
    public event Action<TimeSpan>? PauseMonitoringRequested;
    public event Action<double?, double?>? CustomPositionChanged;
    public event Action<bool>? LockStateToggleRequested;
    public event Action<bool>? MiniMascotModeToggleRequested;
    public event Action<bool>? MascotBubbleToggleRequested;
    public event Action? HideRequested;
    public event Func<Action<FloatingWindowSettings>, Task>? MascotPreferenceRequested;
    public event Action<bool>? ManualWiredIsolationRequested;
    public event Action? ScanRequested;

    public void InitializePlacement(FloatingWindowSettings settings)
    {
        _savedLeft = settings.CustomLeft;
        _savedTop = settings.CustomTop;
        ApplyMascotPreferences(settings, false);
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
            && snapshot.OverallStatus is GuardOverallStatus.ConflictAlert or GuardOverallStatus.EscalatedAlert
            ? (GuardOverallStatus?)snapshot.OverallStatus : null;
        if (_activeAlertKey != alertKey)
        {
            _activeAlertKey = alertKey;
            _dismissedAutoDetails = false;
            if (alertKey is not null)
                ClearNotice();
        }
        if ((_viewModel.IsPaused && !wasPaused) || (!_viewModel.MascotBubbleEnabled && !_viewModel.MascotBubbleForced))
            ClearNotice();

        ApplyMascotPreferences(config.FloatingWindow, snapshot.IsAutoHiddenByApp);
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
        StopWalk();
        ClearDock();
        _walkCenter = null;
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
        _noticeTimer.Tick -= OnNoticeExpired;
        _viewModel.PropertyChanged -= OnStatusChanged;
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
                or nameof(FloatingStatusViewModel.ShowAlertActionButtons) or nameof(FloatingStatusViewModel.StillClip))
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

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => EnsureValidPosition();

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(EnsureValidPosition);

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.WorkArea))
            Dispatcher.BeginInvoke(EnsureValidPosition);
    }

    private bool CanShowCompanions => IsVisible && _isMascotLayout && !_dragging && !_isClosing;
    private bool IsHoveringMascot => !_doNotDisturb && CanShowCompanions && !_effectiveClickThrough && !_isContextMenuOpen && MiniMascotHost.IsMouseOver;
    private bool DetailsRequested => _manualDetails || (_viewModel.ShowAlertActionButtons && !_dismissedAutoDetails);

    private void RefreshPresentation()
    {
        if (_isClosing)
            return;
        bool shouldShow = _viewModel.ShouldShowWindow;
        if (!shouldShow && IsVisible)
            Hide();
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

        RefreshMascotExperience();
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
            ClearDock();
            CloseCompanions();
        }
        else
        {
            _walkCenter = null;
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
        bool custom = TryGetSavedPosition(dpi, out var area, out var savedLeft, out var savedTop);
        if (!custom)
            area = WinForms.Screen.PrimaryScreen is { } screen ? ToDip(screen.WorkingArea, dpi) : SystemParameters.WorkArea;
        if (_isMascotLayout)
        {
            PositionMascot(area, custom, savedLeft, savedTop);
            return;
        }
        double width = CardWindowWidth;
        double height = ActualHeight > 0 ? ActualHeight : 112;
        double left = custom ? savedLeft : area.Right - width - DefaultEdgeMargin;
        double top = custom ? savedTop : area.Bottom - height - DefaultEdgeMargin;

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
        double centerX = pxLeft + LegacyMascotCenterX * dpi.DpiScaleX;
        double centerY = pxTop + LegacyMascotCenterX * dpi.DpiScaleY;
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
        if (!CanShowCompanions || (_doNotDisturb && !_viewModel.HasUrgentAlert) || !DetailsRequested)
        {
            _detailsWindow?.HideNow();
            return;
        }

        if (_detailsWindow is null)
        {
            var card = new FloatingStatusCard { IsCompanion = true };
            card.CloseVpnNowRequested += OnCloseVpnNowClick;
            card.UnlockNetworkRequested += (_, _) => UnlockNetworkRequested?.Invoke();
            card.PauseRequested += OnPause10MinutesClick;
            card.DismissRequested += OnToggleDetailsClick;
            _detailsWindow = new MascotCompanionWindow(this, MascotArtwork, _viewModel, card);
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
        RefreshDockReveal();
        RefreshWalkSchedule();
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
        if (!CanShowCompanions || _doNotDisturb || (!_viewModel.MascotBubbleEnabled && !_viewModel.MascotBubbleForced))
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

    private void RefreshTone()
    {
        _bubbleWindow?.RefreshTone();
    }

    private MascotCompanionWindow GetBubbleWindow()
    {
        if (_bubbleWindow is null)
        {
            _bubbleWindow = new MascotCompanionWindow(this, MascotArtwork, _viewModel);
            _bubbleWindow.PreviewOpacity(MiniMascotHost.Opacity);
        }
        return _bubbleWindow;
    }

    private void ShowTimedNotice(string text, double seconds = 4.2)
    {
        if (!CanShowCompanions || _doNotDisturb || (!_viewModel.MascotBubbleEnabled && !_viewModel.MascotBubbleForced))
            return;

        _timedNotice = true;
        GetBubbleWindow().ShowBubble(text, animateReplacement: true);
        _noticeTimer.Stop();
        _noticeTimer.Interval = TimeSpan.FromSeconds(seconds);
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
            _forcingTopmost = false;
        }
    }

    private void SuspendMascot()
    {
        CancelClickAndGrip();
        ClearNotice();
        _bubbleWindow?.HideNow();
        _detailsWindow?.HideNow();
        SuspendMascotExperience();
        MascotDetailsButton.Visibility = Visibility.Collapsed;
        MascotDetailsButton.BeginAnimation(OpacityProperty, null);
    }

    private void CloseCompanions()
    {
        _bubbleWindow?.Close();
        _detailsWindow?.Close();
        _bubbleWindow = _detailsWindow = null;
    }

    private void CancelClickAndGrip()
    {
        _dragStart = null;
        if (_mascotPress is not null)
            FinishMascotDrag(commit: false, click: false);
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
        if (_mascotPress is null)
        {
            _dragStart = null;
            return;
        }
        FinishMascotDrag(commit: true, click: true);
        e.Handled = true;
    }

    private void OnWindowMouseMove(object sender, WpfMouseEventArgs e)
    {
        if (_isMascotLayout)
        {
            MoveMascot(e);
            return;
        }
        if (_dragging || _dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed)
            return;
        var current = e.GetPosition(this);
        if (Math.Abs(current.X - start.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(current.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        _dragging = true;
        _dragStart = null;
        try
        {
            DragMove();
            var dpi = VisualTreeHelper.GetDpi(this);
            var area = CurrentWorkArea(dpi);
            PersistPosition(ClampEdge(Left, area.Left, area.Right, ActualWidth),
                            ClampEdge(Top, area.Top, area.Bottom, ActualHeight), dpi);
        }
        catch (InvalidOperationException)
        {
            // 系统开始拖动前鼠标可能已松开。
        }
        finally
        {
            _dragging = false;
            RefreshPresentation();
        }
    }

    private void OnContextMenuOpened(object sender, RoutedEventArgs e)
    {
        _isContextMenuOpen = true;
        CancelClickAndGrip();
        MiStandardLock.Visibility = _isMascotLayout ? Visibility.Collapsed : Visibility.Visible;
        MiMascotLock.IsChecked = _isLockedClickThrough;
        RefreshMascotMenu();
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
