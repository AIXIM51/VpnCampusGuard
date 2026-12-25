using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using VpnCampusGuard.ViewModels;
using VpnCampusGuard.Views.Controls;
using WinForms = System.Windows.Forms;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfPath = System.Windows.Shapes.Path;
using WpfPoint = System.Windows.Point;

namespace VpnCampusGuard.Views;

internal sealed class MascotCompanionWindow : Window
{
    private const double ShadowMargin = 6;
    private const double TailWidth = 12;
    private const double TailHeight = 6;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    private static readonly Geometry TailDownFill = CreateFrozenGeometry("M 0,0 L 12,0 L 6,7 Z");
    private static readonly Geometry TailDownStroke = CreateFrozenGeometry("M 0.5,0.5 L 6,6.5 L 11.5,0.5");
    private static readonly Geometry TailUpFill = CreateFrozenGeometry("M 0,7 L 6,0 L 12,7 Z");
    private static readonly Geometry TailUpStroke = CreateFrozenGeometry("M 0.5,6.5 L 6,0.5 L 11.5,6.5");

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    private readonly FrameworkElement _anchor;
    private readonly FrameworkElement _layout;
    private readonly Grid? _bubbleHost;
    private readonly Border? _bubble;
    private readonly TextBlock? _text;
    private readonly System.Windows.Shapes.Ellipse? _toneDot;
    private readonly Grid? _tailHost;
    private readonly WpfPath? _tailFill;
    private readonly WpfPath? _tailStroke;
    private readonly Grid? _bubbleContent;
    private readonly FloatingStatusViewModel? _model;
    private readonly DropShadowEffect? _bubbleShadow;
    private bool _moving;
    private bool _fadingOut;
    private bool _closed;

    private static Geometry CreateFrozenGeometry(string pathData)
    {
        var g = Geometry.Parse(pathData);
        g.Freeze();
        return g;
    }

    public MascotCompanionWindow(Window owner, FrameworkElement anchor, FloatingStatusViewModel model,
                                 FloatingStatusCard? card = null)
    {
        _anchor = anchor;
        _model = card is null ? model : null;
        Owner = owner;
        DataContext = model;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Background = WpfBrushes.Transparent;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        SetResourceReference(FontFamilyProperty, "UiFontFamily");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        if (card is not null)
        {
            card.Margin = new Thickness(ShadowMargin);
            _layout = new Viewbox { Child = card, StretchDirection = StretchDirection.DownOnly };
        }
        else
        {
            _toneDot = new System.Windows.Shapes.Ellipse
            {
                Width = 6,
                Height = 6,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 5.5, 7, 0)
            };
            _toneDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "StatusSafe");
            _text = new TextBlock
            {
                FontSize = 12,
                LineHeight = 17,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 248
            };
            _text.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            _bubbleContent = new Grid();
            _bubbleContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _bubbleContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(_text, 1);
            _bubbleContent.Children.Add(_toneDot);
            _bubbleContent.Children.Add(_text);

            _tailFill = new WpfPath
            {
                Data = TailDownFill,
                IsHitTestVisible = false
            };
            _tailFill.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "FloatingBg");

            _tailStroke = new WpfPath
            {
                Data = TailDownStroke,
                StrokeThickness = 1,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                IsHitTestVisible = false
            };
            _tailStroke.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "BorderDefault");

            _tailHost = new Grid
            {
                Width = TailWidth,
                Height = TailHeight + 1,
                HorizontalAlignment = WpfHorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(ShadowMargin + 16, 0, 0, ShadowMargin),
                IsHitTestVisible = false
            };
            _tailHost.Children.Add(_tailFill);
            _tailHost.Children.Add(_tailStroke);

            _bubbleShadow = new DropShadowEffect { BlurRadius = 8, ShadowDepth = 1, Opacity = .24 };
            _bubble = new Border
            {
                Margin = new Thickness(ShadowMargin, ShadowMargin, ShadowMargin, ShadowMargin + TailHeight),
                Padding = new Thickness(10, 6, 11, 6),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Child = _bubbleContent
            };
            _bubble.SetResourceReference(Border.BackgroundProperty, "FloatingBg");
            _bubble.SetResourceReference(Border.BorderBrushProperty, "BorderDefault");

            _bubbleHost = new Grid
            {
                MaxWidth = 300,
                Opacity = 0,
                IsHitTestVisible = false,
                Effect = _bubbleShadow
            };
            _bubbleHost.Children.Add(_bubble);
            _bubbleHost.Children.Add(_tailHost);

            var root = new Grid { IsHitTestVisible = false };
            root.Children.Add(_bubbleHost);
            _layout = root;
            IsHitTestVisible = false;
            RefreshTone();
        }

        _layout.SetBinding(OpacityProperty, new System.Windows.Data.Binding(nameof(FloatingStatusViewModel.WindowOpacity)));
        Content = _layout;
        SizeChanged += (_, _) => { if (IsVisible) Reposition(); };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => { if (IsVisible) Reposition(); });
        if (_bubbleShadow is not null)
            VpnCampusGuard.Themes.ThemeManager.Changed += RefreshBubbleShadow;
    }

    public void PreviewOpacity(double opacity) => _layout.SetCurrentValue(OpacityProperty, opacity);

    public void SetClickThrough(bool clickThrough) =>
        FloatingStatusWindow.SetExtendedStyles(new WindowInteropHelper(this).Handle, clickThrough || _bubble is not null, noActivate: true);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        SetClickThrough(false);
    }

    public void ShowAligned(bool clickThrough = false, bool forceTopmost = false)
    {
        if (_closed || !_anchor.IsVisible || PresentationSource.FromVisual(_anchor) is null)
            return;

        new WindowInteropHelper(this).EnsureHandle();
        SetClickThrough(clickThrough);
        Reposition();
        if (!IsVisible)
        {
            Show();
            Reposition();
        }
        if (forceTopmost)
        {
            Topmost = false;
            Topmost = true;
        }
        RefreshBubbleShadow();
    }

    public void ShowBubble(string message, bool animateReplacement)
    {
        if (_bubbleHost is null || _bubble is null || _text is null)
            return;

        RefreshTone();
        bool appearing = !IsVisible || _fadingOut;
        bool changed = _text.Text != message;
        if (changed)
            _text.Text = message;

        if (appearing)
        {
            _fadingOut = false;
            _text.BeginAnimation(OpacityProperty, null);
            ShowAligned();
            _bubbleHost.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(140)));
        }
        else if (changed)
        {
            Reposition();
            if (animateReplacement)
                _text.BeginAnimation(OpacityProperty, new DoubleAnimation(.64, 1, TimeSpan.FromMilliseconds(140))
                    { FillBehavior = FillBehavior.Stop });
        }
    }

    public void RefreshTone()
    {
        if (_bubble is null || _model is null) return;
        string dot = _model.CurrentMascotBubbleTone switch
        {
            MascotBubbleTone.Locked => "StatusInfo",
            MascotBubbleTone.Paused => "StatusWarning",
            MascotBubbleTone.Alert => "StatusDanger",
            _ => "StatusSafe"
        };
        string border = _model.CurrentMascotBubbleTone switch
        {
            MascotBubbleTone.Locked => "BubbleBorderInfo",
            MascotBubbleTone.Alert => "BubbleBorderDanger",
            _ => "BorderDefault"
        };
        _toneDot?.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dot);
        _bubble.SetResourceReference(Border.BorderBrushProperty, border);
        _tailStroke?.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, border);
    }

    public void FadeOut()
    {
        if (_bubbleHost is null || !IsVisible || _fadingOut)
            return;

        _fadingOut = true;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(160));
        fade.Completed += (_, _) => { if (_fadingOut) HideNow(); };
        _bubbleHost.BeginAnimation(OpacityProperty, fade);
    }

    public void HideNow()
    {
        _fadingOut = false;
        _bubbleHost?.BeginAnimation(OpacityProperty, null);
        _text?.BeginAnimation(OpacityProperty, null);
        if (!_closed)
            Hide();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _fadingOut = false;
        _bubbleHost?.BeginAnimation(OpacityProperty, null);
        _text?.BeginAnimation(OpacityProperty, null);
        if (_bubbleShadow is not null)
            VpnCampusGuard.Themes.ThemeManager.Changed -= RefreshBubbleShadow;
        base.OnClosed(e);
    }

    private void RefreshBubbleShadow()
    {
        if (_bubbleShadow is not null && TryFindResource("ShadowColor") is System.Windows.Media.Color color)
            _bubbleShadow.Color = color;
        RefreshTone();
    }

    public void Reposition()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || _closed || _moving || !_anchor.IsVisible
            || PresentationSource.FromVisual(_anchor) is null)
            return;

        _moving = true;
        try
        {
            // 使用桌面物理像素定位，同一套坐标可覆盖负坐标副屏与不同 DPI。
            var center = _anchor.PointToScreen(new WpfPoint(_anchor.ActualWidth / 2, _anchor.ActualHeight / 2));
            var work = WinForms.Screen.FromPoint(new System.Drawing.Point((int)center.X, (int)center.Y)).WorkingArea;
            var dpi = VisualTreeHelper.GetDpi(_anchor);
            var topLeft = _anchor.PointToScreen(new WpfPoint(0, 0));
            var topRight = _anchor.PointToScreen(new WpfPoint(_anchor.ActualWidth, 0));
            var bottomLeft = _anchor.PointToScreen(new WpfPoint(0, _anchor.ActualHeight));
            var bottomRight = _anchor.PointToScreen(new WpfPoint(_anchor.ActualWidth, _anchor.ActualHeight));
            var artLeft = Math.Min(Math.Min(topLeft.X, topRight.X), Math.Min(bottomLeft.X, bottomRight.X));
            var artRight = Math.Max(Math.Max(topLeft.X, topRight.X), Math.Max(bottomLeft.X, bottomRight.X));
            var artTop = Math.Min(Math.Min(topLeft.Y, topRight.Y), Math.Min(bottomLeft.Y, bottomRight.Y));
            var artBottom = Math.Max(Math.Max(topLeft.Y, topRight.Y), Math.Max(bottomLeft.Y, bottomRight.Y));
            MaxWidth = Math.Floor(work.Width / dpi.DpiScaleX);
            MaxHeight = Math.Floor(work.Height / dpi.DpiScaleY);
            _layout.Measure(new System.Windows.Size(MaxWidth, MaxHeight));
            int width = (int)Math.Ceiling(_layout.DesiredSize.Width * dpi.DpiScaleX);
            int height = (int)Math.Ceiling(_layout.DesiredSize.Height * dpi.DpiScaleY);
            double x;
            double y;
            int left;
            int top;
            if (_bubble is not null)
            {
                double gap = (6 - ShadowMargin) * dpi.DpiScaleY;
                x = center.X - width / 2.0;
                bool below = artTop - gap - height < work.Top;
                y = below ? artBottom + gap : artTop - gap - height;
                left = Math.Clamp((int)Math.Round(x), work.Left, Math.Max(work.Left, work.Right - width));
                top = Math.Clamp((int)Math.Round(y), work.Top, Math.Max(work.Top, work.Bottom - height));

                double bubbleWidthDip = _layout.DesiredSize.Width;
                double anchorDipX = (center.X - left) / dpi.DpiScaleX;
                double minTailLeft = ShadowMargin + 10;
                double maxTailLeft = Math.Max(minTailLeft, bubbleWidthDip - ShadowMargin - 10 - TailWidth);
                double tailLeftDip = Math.Clamp(anchorDipX - TailWidth / 2.0, minTailLeft, maxTailLeft);

                _bubble.Margin = below
                    ? new Thickness(ShadowMargin, ShadowMargin + TailHeight, ShadowMargin, ShadowMargin)
                    : new Thickness(ShadowMargin, ShadowMargin, ShadowMargin, ShadowMargin + TailHeight);

                if (_tailHost is not null && _tailFill is not null && _tailStroke is not null)
                {
                    _tailFill.Data = below ? TailUpFill : TailDownFill;
                    _tailStroke.Data = below ? TailUpStroke : TailDownStroke;
                    _tailHost.VerticalAlignment = below ? VerticalAlignment.Top : VerticalAlignment.Bottom;
                    _tailHost.HorizontalAlignment = WpfHorizontalAlignment.Left;
                    _tailHost.Margin = below
                        ? new Thickness(tailLeftDip, ShadowMargin, 0, 0)
                        : new Thickness(tailLeftDip, 0, 0, ShadowMargin);
                }
            }
            else
            {
                double gap = (9 - ShadowMargin) * dpi.DpiScaleX;
                double shadowY = ShadowMargin * dpi.DpiScaleY;
                x = center.X >= work.Left + work.Width / 2.0 ? artLeft - gap - width : artRight + gap;
                y = center.Y >= work.Top + work.Height / 2.0 ? artBottom + shadowY - height : artTop - shadowY;
                left = Math.Clamp((int)Math.Round(x), work.Left, Math.Max(work.Left, work.Right - width));
                top = Math.Clamp((int)Math.Round(y), work.Top, Math.Max(work.Top, work.Bottom - height));
            }

            SetWindowPos(hwnd, IntPtr.Zero, left, top, 0, 0, SwpNoSize | SwpNoActivate | SwpNoZOrder);
        }
        finally
        {
            _moving = false;
        }
    }
}
