using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.ViewModels;
using VpnCampusGuard.Views.Controls;
using WinForms = System.Windows.Forms;
using WpfMenuItem = System.Windows.Controls.MenuItem;
using WpfPoint = System.Windows.Point;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace VpnCampusGuard.Views;

public partial class FloatingStatusWindow
{
    private enum SpriteActivity { Still, Base, IdleWake, Poke, Drag, Walk, WalkTurn }

    // 保留旧配置的落点坐标；实际窗口按当前角色尺寸重新计算。
    private const double LegacyMascotCenterX = 68;
    private const double LegacyMascotFootY = 112;
    private const uint MoveOnlyNoActivate = 0x0015;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    private static readonly double FootFraction = (double)MascotSpriteCatalog.FootBaseline / MascotSpriteCatalog.FrameSize - .5;
    private static readonly RadialGradientBrush[] GlowBrushes =
    [
        MakeGlow(0x38, 0x00, 0x00, 0x00), MakeGlow(0x62, 0x36, 0xb4, 0x7c),
        MakeGlow(0x92, 0x75, 0xcf, 0xff), MakeGlow(0x8c, 0xf0, 0xad, 0x48), MakeGlow(0xc0, 0xf7, 0x4e, 0x57)
    ];

    private readonly DispatcherTimer _idleWake = new(DispatcherPriority.Background);
    private readonly DispatcherTimer _dockReturn = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _walkWake = new(DispatcherPriority.Background);
    private readonly DispatcherTimer _walkMotion = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(32) };
    private readonly DispatcherTimer _care = new(DispatcherPriority.Background);
    private readonly MascotClickSound _clickSound = new();
    private readonly RectangleGeometry _dockClip = new();

    private FloatingWindowSettings _mascotSettings = new();
    private bool _doNotDisturb;
    private bool _experienceRunning;
    private bool _dockRevealed;
    private bool _spinning;
    private bool _walking;
    private MascotDockSide _dockSide;
    private MascotClip? _baseClip;
    private MascotGlowTone? _glowTone;
    private SpriteActivity _activity;
    private long _careAt = Environment.TickCount64 + MascotInteractionPolicy.CareIntervalMs;
    private long _firstPokeAt;
    private int _pokeCount;
    private long _walkTickAt;
    private long _turnAt;
    private double _walkRemaining;
    private int _walkDirection;
    private double? _walkCenter;
    private double? _previewScale;
    private int _scaleRevision;
    private bool _placed;
    private Rect _mascotArea;
    private WpfPoint? _mascotPress;
    private WpfPoint _previousCursor;
    private System.Drawing.Point _physicalDragOffset;
    private double _clickHeight;
    private long _lastDragAt;
    private int _shakeDirection;
    private int _shakeReversals;
    private bool _pressWasTucked;
    private bool _pressCanDrag;

    private double EffectiveScale => _previewScale ?? _mascotSettings.MascotScale;
    private double ArtSize => 120 * EffectiveScale;
    private double ArtInset => ArtSize / 2;
    private double MascotHostSize => 2.56 * ArtSize;
    private double MascotHostHeight => 1.60 * ArtSize;
    private double AnchorX => WindowPadding + MascotHostSize / 2;
    private double AnchorY => WindowPadding + MascotHostHeight / 2 + ArtSize * FootFraction;
    private double FootY => Top + AnchorY;
    private bool IsMascotActive => IsVisible && _isMascotLayout && !_isClosing && !_doNotDisturb;
    private bool IsAlert => _viewModel.MascotBubbleForced;
    private bool IsTucked => _dockSide != MascotDockSide.None && !_dockRevealed;
    internal bool HasActiveMascotTimers => MascotSprite.IsPlaying || _idleWake.IsEnabled || _dockReturn.IsEnabled
        || _walkWake.IsEnabled || _walkMotion.IsEnabled || _care.IsEnabled || _noticeTimer.IsEnabled;

    private void InitializeMascotExperience()
    {
        _idleWake.Tick += (_, _) =>
        {
            _idleWake.Stop();
            if (CanIdleWake) PlaySprite(MascotSpritePlayer.RandomIdleClip(), 1, SpriteActivity.IdleWake);
        };
        _dockReturn.Tick += (_, _) =>
        {
            _dockReturn.Stop();
            if (IsMascotActive && !ShouldRevealDock) SetDockPose(revealed: false, animate: true);
        };
        _walkWake.Tick += (_, _) => StartWalk();
        _walkMotion.Tick += (_, _) => StepWalk();
        _care.Tick += (_, _) => OnCareDue();
        MascotSprite.Finished += OnSpriteFinished;
    }

    private void ApplyMascotPreferences(FloatingWindowSettings settings, bool doNotDisturb)
    {
        var previous = _mascotSettings;
        bool wasDoNotDisturb = _doNotDisturb;
        _mascotSettings = settings;
        _doNotDisturb = doNotDisturb;
        if (MascotArtwork.Width != ArtSize) ResizeMascot();
        if (!settings.MascotEdgeDockEnabled && _dockSide != MascotDockSide.None)
            ClearDock();
        if (!settings.MascotGoldenSpinEnabled)
        {
            _pokeCount = 0;
            if (_spinning) StopSpin();
        }
        if (!settings.MascotPhysicsFeedbackEnabled && previous.MascotPhysicsFeedbackEnabled)
        {
            ResetBodyFeedback();
            _shakeDirection = _shakeReversals = 0;
            if (_activity == SpriteActivity.Drag) RestoreBaseStill();
        }
        if (settings.IsPositionLocked && !previous.IsPositionLocked && _mascotPress is not null
            && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            CancelClickAndGrip();
        if ((previous.MascotClickSoundEnabled && !settings.MascotClickSoundEnabled) || (!wasDoNotDisturb && doNotDisturb))
            _clickSound.Stop();
        if (!settings.MascotHourlyCareEnabled)
        {
            _care.Stop();
            _careAt = 0;
        }
        else if (_careAt == 0)
            _careAt = Environment.TickCount64 + MascotInteractionPolicy.CareIntervalMs;
        if (CardContextMenu.IsOpen) RefreshMascotMenu();
    }

    private void ResizeMascot()
    {
        MiniMascotHost.Width = MascotHostSize;
        MiniMascotHost.Height = MascotHostHeight;
        MascotArtwork.Width = MascotArtwork.Height = ArtSize;
        FootGlow.Width = ArtSize * .75;
        FootGlow.Height = ArtSize * .125;
        GlowOffset.Y = ArtSize * FootFraction;
        double sidePad = (MascotHostSize - ArtSize) / 2;
        double topPad = (MascotHostHeight - ArtSize) / 2;
        MascotDetailsButton.Margin = new Thickness(0, topPad, sidePad - 7, 0);
        MascotClickThroughBadge.Margin = new Thickness(sidePad + 4, topPad + 4, 0, 0);
        MascotPauseBadge.Margin = new Thickness(0, 0, 0, Math.Max(4, topPad - 2));
        if (_dockSide != MascotDockSide.None)
            SetDockPose(_dockRevealed, animate: false);
    }

    private void RefreshMascotExperience()
    {
        if (!IsMascotActive)
        {
            if (_experienceRunning) SuspendMascot();
            if (_isMascotLayout && _doNotDisturb && IsVisible)
            {
                MascotSprite.ShowStill(_viewModel.StillClip);
                UpdateGlow(animate: false);
                if (IsAlert && _dockSide != MascotDockSide.None) SetDockPose(revealed: true, animate: false);
            }
            return;
        }

        bool wasRunning = _experienceRunning;
        _experienceRunning = true;
        var clip = _viewModel.StillClip;
        if (!wasRunning || _baseClip != clip)
        {
            _idleWake.Stop();
            StopWalk();
            _baseClip = clip;
            if (_dragging && IsAlert) CancelClickAndGrip();
            if (IsAlert)
            {
                StopSpin();
                _pokeCount = 0;
                if (_activity == SpriteActivity.Drag) ResetBodyFeedback();
            }
            if (!_dragging) PlaySprite(clip, IsAlert ? -1 : clip == MascotClip.Idle ? 2 : 1, SpriteActivity.Base);
        }
        UpdateGlow(animate: true);
        RefreshDockReveal();
        RefreshWalkSchedule();
        RefreshIdleWake();
        ScheduleCare();
    }

    private void SuspendMascotExperience()
    {
        _experienceRunning = false;
        _idleWake.Stop();
        _dockReturn.Stop();
        _care.Stop();
        _walkWake.Stop();
        StopWalk();
        MascotSprite.Stop();
        _activity = SpriteActivity.Still;
        _baseClip = null;
        StopSpin();
        ResetBodyFeedback();
        _pokeCount = 0;
        _clickSound.Stop();
        FootGlow.BeginAnimation(OpacityProperty, null);
        _glowTone = null;
        if (_dockSide != MascotDockSide.None) SetDockPose(IsVisible && IsAlert, animate: false);
    }

    private void PlaySprite(MascotClip clip, int loops, SpriteActivity activity)
    {
        _activity = activity;
        MascotSprite.Play(clip, loops);
    }

    private void RestoreBaseStill()
    {
        _activity = SpriteActivity.Still;
        if (!IsMascotActive) return;
        if (IsAlert)
            PlaySprite(MascotClip.AlertShock, -1, SpriteActivity.Base);
        else
            MascotSprite.ShowStill(_viewModel.StillClip);
        RefreshIdleWake();
    }

    private bool CanIdleWake => IsMascotActive && _activity == SpriteActivity.Still && !_spinning && !_walking
        && !_dragging && _mascotPress is null && !_viewModel.IsPaused && !IsAlert;

    private void RefreshIdleWake()
    {
        if (!CanIdleWake) _idleWake.Stop();
        else if (!_idleWake.IsEnabled)
        {
            _idleWake.Interval = TimeSpan.FromSeconds(Random.Shared.Next(30, 56));
            _idleWake.Start();
        }
    }

    private void OnSpriteFinished()
    {
        if (_activity == SpriteActivity.WalkTurn && _walking)
        {
            _walkTickAt = Environment.TickCount64;
            PlaySprite(MascotClip.Walk, -1, SpriteActivity.Walk);
            return;
        }
        RestoreBaseStill();
    }

    private void PositionMascot(Rect area, bool custom, double savedLeft, double savedTop)
    {
        if (_mascotArea != area && _placed)
        {
            StopWalk();
            _walkCenter = null;
        }
        _mascotArea = area;
        _placed = true;
        double center = _walkCenter ?? (custom ? savedLeft + LegacyMascotCenterX : area.Right - ArtInset - DefaultEdgeMargin);
        double foot = custom ? savedTop + LegacyMascotFootY : area.Bottom - DefaultEdgeMargin;
        if (_dockSide == MascotDockSide.Left) center = area.Left + ArtInset;
        if (_dockSide == MascotDockSide.Right) center = area.Right - ArtInset;
        SetMascotPosition(ClampCenter(center, area), ClampFoot(foot, area));
        UpdateDockClip();
    }

    private double ClampCenter(double center, Rect area) =>
        Math.Clamp(center, area.Left + ArtInset, Math.Max(area.Left + ArtInset, area.Right - ArtInset));

    private double ClampFoot(double foot, Rect area) =>
        Math.Clamp(foot, area.Top + ArtSize * (.5 + FootFraction), Math.Max(area.Top + ArtSize * (.5 + FootFraction), area.Bottom));

    private void SetMascotPosition(double center, double foot)
    {
        _isApplyingPosition = true;
        try
        {
            Left = center - AnchorX;
            Top = foot - AnchorY;
        }
        finally { _isApplyingPosition = false; }
        RepositionCompanions();
    }

    private Rect CurrentWorkArea(DpiScale dpi) =>
        ToDip(WinForms.Screen.FromHandle(new WindowInteropHelper(this).Handle).WorkingArea, dpi);

    private void PersistPosition(double left, double top, DpiScale dpi)
    {
        _savedLeft = left * dpi.DpiScaleX / _positionDpiScale;
        _savedTop = top * dpi.DpiScaleY / _positionDpiScale;
        CustomPositionChanged?.Invoke(_savedLeft, _savedTop);
    }

    private bool ShouldRevealDock => IsAlert || IsHoveringMascot || _isContextMenuOpen || DetailsRequested || _spinning || _mascotPress is not null;

    private void RefreshDockReveal()
    {
        if (!IsMascotActive || _dockSide == MascotDockSide.None || _dragging) return;
        if (ShouldRevealDock)
        {
            _dockReturn.Stop();
            if (!_dockRevealed) SetDockPose(revealed: true, animate: true);
        }
        else if (_dockRevealed && !_dockReturn.IsEnabled)
            _dockReturn.Start();
    }

    private void SetDockPose(bool revealed, bool animate)
    {
        _dockRevealed = revealed;
        var side = revealed ? MascotDockSide.None : _dockSide;
        double x = side switch
        {
            MascotDockSide.Left => -ArtInset,
            MascotDockSide.Right => ArtInset,
            _ => 0
        };
        SetPoseValue(DockSlide, TranslateTransform.XProperty, x, animate, RepositionCompanions);
        SetPoseValue(BodyTilt, RotateTransform.AngleProperty, MascotInteractionPolicy.DockTilt(side), animate);
        UpdateDockClip();
        if (IsTucked) _clickSound.Stop();
        RepositionCompanions();
    }

    private static void SetPoseValue(Animatable target, DependencyProperty property, double value, bool animate, Action? completed = null)
    {
        double from = (double)target.GetValue(property);
        target.BeginAnimation(property, null);
        target.SetValue(property, value);
        if (animate && from != value)
        {
            var motion = new DoubleAnimation(from, value, TimeSpan.FromMilliseconds(200))
            {
                FillBehavior = FillBehavior.Stop,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            if (completed is not null) motion.Completed += (_, _) => completed();
            target.BeginAnimation(property, motion);
        }
    }

    private void UpdateDockClip()
    {
        if (_dockSide == MascotDockSide.None || !_placed || !double.IsFinite(Left))
        {
            MiniMascotHost.Clip = null;
            return;
        }
        double minX = Math.Max(0, _mascotArea.Left - Left - WindowPadding);
        double maxX = Math.Min(MascotHostSize, _mascotArea.Right - Left - WindowPadding);
        _dockClip.Rect = new Rect(minX, 0, Math.Max(0, maxX - minX), MascotHostHeight);
        MiniMascotHost.Clip = _dockClip;
    }

    private void ClearDock()
    {
        _dockReturn.Stop();
        if (_dockSide == MascotDockSide.None) return;
        _dockSide = MascotDockSide.None;
        SetDockPose(revealed: true, animate: false);
    }

    private void OnMascotMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsMascotActive || _effectiveClickThrough || _mascotPress is not null || IsFromButton(e)) return;
        _pressWasTucked = IsTucked || DockSlide.X != 0;
        _pressCanDrag = MascotInteractionPolicy.CanDrag(_mascotSettings.IsPositionLocked, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        _clickHeight = e.GetPosition(MascotArtwork).Y / Math.Max(1, MascotArtwork.ActualHeight);
        _previousCursor = ScreenCursor();
        _mascotPress = _previousCursor;
        _lastDragAt = Environment.TickCount64;
        _shakeDirection = _shakeReversals = 0;
        if (!CaptureMouse()) _mascotPress = null;
        RefreshWalkSchedule();
        RefreshIdleWake();
        e.Handled = true;
    }

    private static WpfPoint ScreenCursor()
    {
        var cursor = WinForms.Cursor.Position;
        return new WpfPoint(cursor.X, cursor.Y);
    }

    private void MoveMascot(WpfMouseEventArgs e)
    {
        if (_mascotPress is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        if (!_dragging && !_pressCanDrag
            && !MascotInteractionPolicy.CanDrag(_mascotSettings.IsPositionLocked, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)))
            return;
        var cursor = ScreenCursor();
        var dpi = VisualTreeHelper.GetDpi(this);
        if (!_dragging)
        {
            if (Math.Abs(cursor.X - start.X) < SystemParameters.MinimumHorizontalDragDistance * dpi.DpiScaleX
                && Math.Abs(cursor.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance * dpi.DpiScaleY) return;

            var origin = PointToScreen(new WpfPoint());
            _physicalDragOffset = new((int)Math.Round(origin.X - start.X), (int)Math.Round(origin.Y - start.Y));
            _dragging = true;
            _pokeCount = 0;
            _walkCenter = null;
            StopWalk();
            ClearDock();
            StopSpin();
            ClearNotice();
            _bubbleWindow?.HideNow();
            _detailsWindow?.HideNow();
            _idleWake.Stop();
            if (_mascotSettings.MascotPhysicsFeedbackEnabled)
            {
                PlaySprite(MascotClip.Drag, -1, SpriteActivity.Drag);
                SetPoseValue(BodyScale, ScaleTransform.ScaleXProperty, 1.05, animate: true);
                SetPoseValue(BodyScale, ScaleTransform.ScaleYProperty, 1.05, animate: true);
                SetPoseValue(BodyLift, TranslateTransform.YProperty, -4 * EffectiveScale, animate: true);
            }
        }

        SetWindowPos(new WindowInteropHelper(this).Handle, IntPtr.Zero,
            (int)cursor.X + _physicalDragOffset.X, (int)cursor.Y + _physicalDragOffset.Y, 0, 0, MoveOnlyNoActivate);

        long now = Environment.TickCount64;
        double dx = (cursor.X - _previousCursor.X) / dpi.DpiScaleX;
        if (_mascotSettings.MascotPhysicsFeedbackEnabled)
        {
            double speed = dx * 1000 / Math.Max(8, now - _lastDragAt);
            BodyTilt.Angle = MascotInteractionPolicy.DragTilt(true, speed, BodyTilt.Angle);
            if (MascotInteractionPolicy.IsShakeStroke(speed, dx))
            {
                int direction = Math.Sign(speed);
                if (_shakeDirection != 0 && direction != _shakeDirection) _shakeReversals++;
                _shakeDirection = direction;
            }
        }
        _previousCursor = cursor;
        _lastDragAt = now;
    }

    private void FinishMascotDrag(bool commit, bool click)
    {
        bool wasDragging = _dragging;
        _mascotPress = null;
        _dragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture();

        if (!wasDragging)
        {
            if (commit && click && IsMascotActive && !_effectiveClickThrough && !_isContextMenuOpen)
                PokeMascot();
        }
        else
        {
            bool landed = false;
            if (commit && IsMascotActive)
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                var feet = PointToScreen(new WpfPoint(AnchorX, AnchorY));
                var monitor = WinForms.Screen.FromPoint(new System.Drawing.Point((int)feet.X, (int)feet.Y - 1));
                var area = ToDip(monitor.WorkingArea, dpi);
                double center = feet.X / dpi.DpiScaleX;
                double foot = feet.Y / dpi.DpiScaleY;
                _mascotArea = area;
                _dockSide = MascotInteractionPolicy.DockSide(_mascotSettings.MascotEdgeDockEnabled,
                    center - ArtInset - area.Left, area.Right - center - ArtInset);
                landed = MascotInteractionPolicy.ShouldLand(_mascotSettings.MascotPhysicsFeedbackEnabled, area.Bottom - foot);
                FootGlow.BeginAnimation(OpacityProperty, null);
                _glowTone = null;
                center = _dockSide switch
                {
                    MascotDockSide.Left => area.Left + ArtInset,
                    MascotDockSide.Right => area.Right - ArtInset,
                    _ => ClampCenter(center, area)
                };
                foot = landed ? area.Bottom : ClampFoot(foot, area);
                SetMascotPosition(center, foot);
                bool reveal = IsAlert;
                SetDockPose(reveal || _dockSide == MascotDockSide.None, animate: false);
                PersistPosition(center - LegacyMascotCenterX, foot - LegacyMascotFootY, dpi);
                if (MascotInteractionPolicy.IsDizzy(_mascotSettings.MascotPhysicsFeedbackEnabled, _shakeReversals))
                    ShowTimedNotice("慢点慢点，本鱼的泡泡都转晕啦！");
            }
            else
                EnsureValidPosition();

            if (landed) PlayLanding();
            else ResetBodyFeedback(smooth: commit && IsMascotActive && _mascotSettings.MascotPhysicsFeedbackEnabled);
            RestoreBaseStill();
            UpdateGlow(animate: IsMascotActive);
            RefreshDetails();
        }
        if (commit)
        {
            RefreshWalkSchedule();
            RefreshIdleWake();
            RefreshDockReveal();
        }
    }

    private void ResetBodyFeedback(bool smooth = false)
    {
        SetPoseValue(BodyTilt, RotateTransform.AngleProperty, IsTucked ? MascotInteractionPolicy.DockTilt(_dockSide) : 0, smooth);
        SetPoseValue(BodyScale, ScaleTransform.ScaleXProperty, 1, smooth);
        SetPoseValue(BodyScale, ScaleTransform.ScaleYProperty, 1, smooth);
        SetPoseValue(BodyLift, TranslateTransform.YProperty, 0, smooth);
    }

    private void PlayLanding()
    {
        ResetBodyFeedback();
        var x = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        var y = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        var lift = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        foreach (var (time, squashX, squashY) in new[] { (55, 1.17, .82), (145, .96, 1.075), (230, 1.025, .97), (365, 1.0, 1.0) })
        {
            var key = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(time));
            x.KeyFrames.Add(new LinearDoubleKeyFrame(squashX, key));
            y.KeyFrames.Add(new LinearDoubleKeyFrame(squashY, key));
            lift.KeyFrames.Add(new LinearDoubleKeyFrame(ArtSize * FootFraction * (1 - squashY), key));
        }
        BodyScale.BeginAnimation(ScaleTransform.ScaleXProperty, x);
        BodyScale.BeginAnimation(ScaleTransform.ScaleYProperty, y);
        BodyLift.BeginAnimation(TranslateTransform.YProperty, lift);
    }

    private bool CanWalk => _placed && MascotInteractionPolicy.CanWalk(_mascotSettings.MascotTaskbarWalkEnabled,
        IsMascotActive && !_spinning && _activity != SpriteActivity.Poke, _mascotSettings.IsPositionLocked,
        _dockSide != MascotDockSide.None, IsAlert, _viewModel.IsPaused, IsHoveringMascot,
        _dragging || _mascotPress is not null, _isContextMenuOpen, Math.Abs(_mascotArea.Bottom - FootY) <= MascotInteractionPolicy.TaskbarDistance);

    private void RefreshWalkSchedule()
    {
        if (!CanWalk)
        {
            _walkWake.Stop();
            StopWalk();
        }
        else if (!_walking && !_walkWake.IsEnabled)
        {
            _walkWake.Interval = TimeSpan.FromSeconds(Random.Shared.Next(45, 91));
            _walkWake.Start();
        }
    }

    private void StartWalk()
    {
        _walkWake.Stop();
        if (!CanWalk) return;
        _walking = true;
        _walkDirection = Random.Shared.Next(2) == 0 ? -1 : 1;
        _walkRemaining = Random.Shared.Next(70, 151) * EffectiveScale;
        _walkTickAt = Environment.TickCount64;
        _turnAt = Random.Shared.Next(3) == 0 ? _walkTickAt + Random.Shared.Next(1000, 2201) : long.MaxValue;
        Facing.ScaleX = _walkDirection;
        _idleWake.Stop();
        PlaySprite(MascotClip.Walk, -1, SpriteActivity.Walk);
        _walkMotion.Start();
    }

    private void StepWalk()
    {
        if (!CanWalk)
        {
            StopWalk();
            return;
        }
        if (_activity == SpriteActivity.WalkTurn) return;

        long now = Environment.TickCount64;
        double step = Math.Min(_walkRemaining, Math.Clamp(now - _walkTickAt, 0, 80) * .031);
        _walkTickAt = now;
        double previous = _walkCenter ?? Left + AnchorX;
        double proposed = previous + step * _walkDirection;
        double center = ClampCenter(proposed, _mascotArea);
        _walkCenter = center;
        SetMascotPosition(center, FootY);
        _walkRemaining -= Math.Abs(center - previous);
        if (_walkRemaining <= 0.01 || _mascotArea.Width <= ArtSize + 1)
        {
            StopWalk();
            RefreshWalkSchedule();
        }
        else if (center != proposed || now >= _turnAt)
        {
            _turnAt = long.MaxValue;
            if (center != proposed) _walkDirection = -_walkDirection;
            Facing.ScaleX = _walkDirection;
            PlaySprite(MascotClip.Turn, 1, SpriteActivity.WalkTurn);
        }
    }

    private void StopWalk()
    {
        if (!_walking) return;
        _walking = false;
        _walkMotion.Stop();
        if (_activity is SpriteActivity.Walk or SpriteActivity.WalkTurn)
        {
            if (IsMascotActive) RestoreBaseStill();
            else MascotSprite.Stop();
        }
    }

    private void OnMascotMouseWheel(object sender, MouseWheelEventArgs e)
    {
        bool control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (!IsMascotActive || _dragging || !_mascotSettings.MascotWheelZoomEnabled || !control) return;
        SetMascotScale(MascotInteractionPolicy.Zoom(EffectiveScale, e.Delta, true, control));
        e.Handled = true;
    }

    private async void SetMascotScale(double value)
    {
        value = MascotInteractionPolicy.ClampScale(value);
        if (EffectiveScale == value) return;
        // 滚轮先更新当前窗口，持久化完成后再以配置值同步设置页。
        int revision = ++_scaleRevision;
        _previewScale = value;
        ResizeMascot();
        EnsureValidPosition();
        if (MascotPreferenceRequested is { } save)
            await save(settings => settings.MascotScale = value);
        if (revision != _scaleRevision) return;
        _previewScale = null;
        if (!_isClosing && MascotArtwork.Width != ArtSize)
        {
            ResizeMascot();
            EnsureValidPosition();
        }
    }

    private void PokeMascot()
    {
        if (MascotInteractionPolicy.CanPlayClick(_mascotSettings.MascotClickSoundEnabled, IsMascotActive, _doNotDisturb,
            IsTucked || _pressWasTucked))
            _clickSound.Play();
        if (IsAlert)
        {
            ShowTimedNotice(_viewModel.GetMascotPokeText(false));
            return;
        }

        long now = Environment.TickCount64;
        if (_pokeCount == 0 || now - _firstPokeAt > MascotInteractionPolicy.PokeWindowMs)
        {
            _firstPokeAt = now;
            _pokeCount = 0;
        }
        if (MascotInteractionPolicy.ShouldSpin(_mascotSettings.MascotGoldenSpinEnabled, ++_pokeCount))
        {
            _pokeCount = 0;
            StartSpin();
            return;
        }
        if (_spinning) return;

        var zone = MascotInteractionPolicy.BodyZone(_mascotSettings.MascotBodyZoneInteractionEnabled, _clickHeight);
        bool variant = Random.Shared.Next(2) == 0;
        var clip = zone switch
        {
            MascotBodyZone.Head => variant ? MascotClip.HeadWave : MascotClip.HeadHappy,
            MascotBodyZone.Belly => variant ? MascotClip.BellyLaugh : MascotClip.BellyAngry,
            _ => variant ? MascotClip.HeadWave : MascotClip.BellyLaugh
        };
        var line = zone switch
        {
            MascotBodyZone.Head => variant ? "摸摸鱼头，今天也精神满满！" : "咕噜，鱼头舒服得要冒泡啦~",
            MascotBodyZone.Belly => variant ? "哈哈哈，鱼肚皮怕痒呀！" : "不许再戳啦！本鱼可还在值班呢。",
            _ => _viewModel.GetMascotPokeText(false)
        };
        PlaySprite(clip, 1, SpriteActivity.Poke);
        ShowTimedNotice(line);
    }

    private void StartSpin()
    {
        if (!IsMascotActive || IsAlert || _spinning || _effectiveClickThrough) return;
        _spinning = true;
        StopWalk();
        RestoreBaseStill();
        RefreshWalkSchedule();
        RefreshDockReveal();
        var spin = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        int elapsed = 0;
        for (int i = 0; i < MascotInteractionPolicy.SpinTurns; i++)
        {
            elapsed += MascotInteractionPolicy.SpinTurnMs(i);
            spin.KeyFrames.Add(new LinearDoubleKeyFrame(360 * (i + 1), KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(elapsed))));
        }
        spin.KeyFrames.Add(new EasingDoubleKeyFrame(360 * MascotInteractionPolicy.SpinTurns + 13,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(elapsed + 95)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
        spin.KeyFrames.Add(new EasingDoubleKeyFrame(360 * MascotInteractionPolicy.SpinTurns,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(elapsed + 280)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
        spin.Completed += (_, _) =>
        {
            StopSpin();
            RefreshIdleWake();
            RefreshWalkSchedule();
            RefreshDockReveal();
        };
        SpinRotation.BeginAnimation(RotateTransform.AngleProperty, spin);
        ShowTimedNotice("咕噜咕噜！看本鱼的黄金回旋！");
    }

    private void StopSpin()
    {
        if (!_spinning) return;
        _spinning = false;
        SpinRotation.BeginAnimation(RotateTransform.AngleProperty, null);
    }

    private void ScheduleCare()
    {
        if (!IsMascotActive || !_mascotSettings.MascotHourlyCareEnabled)
        {
            _care.Stop();
            return;
        }
        if (_care.IsEnabled) return;
        long now = Environment.TickCount64;
        // 隐藏期间不排队；重新显示时跳过已经过去的整点。
        if (now >= _careAt)
            _careAt += (1 + (now - _careAt) / MascotInteractionPolicy.CareIntervalMs) * MascotInteractionPolicy.CareIntervalMs;
        _care.Interval = TimeSpan.FromMilliseconds(Math.Max(1, _careAt - now));
        _care.Start();
    }

    private void OnCareDue()
    {
        _care.Stop();
        long now = Environment.TickCount64;
        var action = MascotInteractionPolicy.Care(_mascotSettings.MascotHourlyCareEnabled,
            now - _careAt + MascotInteractionPolicy.CareIntervalMs, IsMascotActive && !_dragging,
            _viewModel.MascotBubbleEnabled, _doNotDisturb, IsAlert);
        if (action != MascotCareAction.Wait)
        {
            _careAt = now + MascotInteractionPolicy.CareIntervalMs;
            if (action == MascotCareAction.Remind)
                ShowTimedNotice(Random.Shared.Next(2) == 0 ? "值班满一小时啦，起来喝口水吧~" : "跟本鱼一起看看远处，让眼睛歇一会儿~", 4);
        }
        ScheduleCare();
    }

    private static RadialGradientBrush MakeGlow(byte a, byte r, byte g, byte b)
    {
        var brush = new RadialGradientBrush(System.Windows.Media.Color.FromArgb(a, r, g, b),
            System.Windows.Media.Color.FromArgb(0, r, g, b));
        brush.Freeze();
        return brush;
    }

    private void UpdateGlow(bool animate)
    {
        var tone = MascotInteractionPolicy.Glow(_mascotSettings.MascotStatusGlowEnabled, _viewModel.CurrentMascotBubbleTone);
        if (tone == _glowTone) return;
        _glowTone = tone;
        FootGlow.Fill = GlowBrushes[(int)tone];
        FootGlow.BeginAnimation(OpacityProperty, null);
        if (animate && tone == MascotGlowTone.Alert)
            FootGlow.BeginAnimation(OpacityProperty, new DoubleAnimation(.35, 1, TimeSpan.FromMilliseconds(720))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
    }

    private static readonly Dictionary<string, (Func<FloatingWindowSettings, bool> Get, Action<FloatingWindowSettings, bool> Set)> MenuPreferences = new()
    {
        [nameof(FloatingWindowSettings.MascotEdgeDockEnabled)] = (s => s.MascotEdgeDockEnabled, (s, v) => s.MascotEdgeDockEnabled = v),
        [nameof(FloatingWindowSettings.IsPositionLocked)] = (s => s.IsPositionLocked, (s, v) => s.IsPositionLocked = v),
        [nameof(FloatingWindowSettings.MascotWheelZoomEnabled)] = (s => s.MascotWheelZoomEnabled, (s, v) => s.MascotWheelZoomEnabled = v),
        [nameof(FloatingWindowSettings.MascotPhysicsFeedbackEnabled)] = (s => s.MascotPhysicsFeedbackEnabled, (s, v) => s.MascotPhysicsFeedbackEnabled = v),
        [nameof(FloatingWindowSettings.MascotTaskbarWalkEnabled)] = (s => s.MascotTaskbarWalkEnabled, (s, v) => s.MascotTaskbarWalkEnabled = v),
        [nameof(FloatingWindowSettings.MascotBodyZoneInteractionEnabled)] = (s => s.MascotBodyZoneInteractionEnabled, (s, v) => s.MascotBodyZoneInteractionEnabled = v),
        [nameof(FloatingWindowSettings.MascotGoldenSpinEnabled)] = (s => s.MascotGoldenSpinEnabled, (s, v) => s.MascotGoldenSpinEnabled = v),
        [nameof(FloatingWindowSettings.MascotClickSoundEnabled)] = (s => s.MascotClickSoundEnabled, (s, v) => s.MascotClickSoundEnabled = v),
        [nameof(FloatingWindowSettings.MascotHourlyCareEnabled)] = (s => s.MascotHourlyCareEnabled, (s, v) => s.MascotHourlyCareEnabled = v),
        [nameof(FloatingWindowSettings.MascotStatusGlowEnabled)] = (s => s.MascotStatusGlowEnabled, (s, v) => s.MascotStatusGlowEnabled = v),
        [nameof(FloatingWindowSettings.MascotQuickNetworkMenuEnabled)] = (s => s.MascotQuickNetworkMenuEnabled, (s, v) => s.MascotQuickNetworkMenuEnabled = v),
    };

    private void RefreshMascotMenu()
    {
        static Visibility Visible(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
        bool shortcuts = MascotInteractionPolicy.ShowNetworkShortcuts(_mascotSettings.MascotQuickNetworkMenuEnabled, _isMascotLayout);
        MiWiredIsolation.Header = _viewModel.WiredSoftIsolated ? "恢复有线网通行" : "一键隔离有线网";
        MiWiredIsolation.Visibility = MiScan.Visibility = MiNetworkSeparator.Visibility = Visible(shortcuts);
        MiUnlockNetwork.Visibility = Visible((shortcuts || !_isMascotLayout) && _viewModel.HasPreemptiveLocks);
        MiStandardPause.Visibility = Visible(!_isMascotLayout);
        MiGoldenSpin.Visibility = Visible(_isMascotLayout && _mascotSettings.MascotGoldenSpinEnabled);
        MiGoldenSpin.IsEnabled = !IsAlert && IsMascotActive;
        MiMascotPreferences.Visibility = Visible(_isMascotLayout);
        foreach (var item in MiMascotPreferences.Items)
            if (item is WpfMenuItem { Tag: string name } menu && MenuPreferences.TryGetValue(name, out var setting))
                menu.IsChecked = setting.Get(_mascotSettings);
    }

    private async void OnMenuMascotPreferenceClick(object sender, RoutedEventArgs e)
    {
        if (sender is WpfMenuItem { Tag: string name } item && MenuPreferences.TryGetValue(name, out var setting))
        {
            bool value = item.IsChecked;
            if (MascotPreferenceRequested is { } save)
                await save(settings => setting.Set(settings, value));
        }
    }

    private void OnMenuGoldenSpinClick(object sender, RoutedEventArgs e)
    {
        if (MascotInteractionPolicy.ShouldSpin(_mascotSettings.MascotGoldenSpinEnabled, 0, fromMenu: true))
            StartSpin();
    }

    private void OnMenuWiredIsolationClick(object sender, RoutedEventArgs e) => ManualWiredIsolationRequested?.Invoke(!_viewModel.WiredSoftIsolated);
    private void OnMenuScanClick(object sender, RoutedEventArgs e) => ScanRequested?.Invoke();
    private void OnMenuMascotSmallerClick(object sender, RoutedEventArgs e) => SetMascotScale(Math.Round(EffectiveScale - .05, 4));
    private void OnMenuMascotLargerClick(object sender, RoutedEventArgs e) => SetMascotScale(Math.Round(EffectiveScale + .05, 4));
    private void OnMenuMascotResetScaleClick(object sender, RoutedEventArgs e) => SetMascotScale(1);
}
