using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace VpnCampusGuard.Views.Controls;

public enum MascotClip
{
    Idle, Drag, Walk, Turn, HeadWave, HeadHappy, BellyLaugh, BellyAngry, RandomBubble, RandomSleep, AlertShock
}

internal sealed class MascotSprite
{
    private readonly object[] _viewboxes;
    private readonly object _imageLock = new();
    private BitmapSource? _image;

    internal MascotSprite(string name, int columns, int rows, int frameCount, int fps, int restFrameIndex)
    {
        ResourceUri = new Uri($"pack://application:,,,/VpnCampusGuard;component/Assets/Mascot/{name}.png");
        Columns = columns;
        Rows = rows;
        FrameCount = frameCount;
        Fps = fps;
        RestFrameIndex = restFrameIndex;
        _viewboxes = new object[frameCount];
        for (int index = 0; index < frameCount; index++)
            _viewboxes[index] = new Rect((double)(index % columns) / columns, (double)(index / columns) / rows,
                1.0 / columns, 1.0 / rows);
    }

    internal Uri ResourceUri { get; }
    internal int Columns { get; }
    internal int Rows { get; }
    internal int FrameCount { get; }
    internal int Fps { get; }
    internal int RestFrameIndex { get; }
    internal object ViewboxAt(int index) => _viewboxes[index];

    internal BitmapSource GetImage()
    {
        lock (_imageLock)
        {
            if (_image is not null) return _image;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = ResourceUri;
            bitmap.EndInit();
            bitmap.Freeze();
            return _image = bitmap;
        }
    }
}

internal static class MascotSpriteCatalog
{
    internal const int FrameSize = 180;
    internal const int FootBaseline = 172;

    private static readonly MascotSprite[] Entries =
    [
        new("idle", 6, 5, 30, 12, 0),
        new("drag", 6, 4, 24, 13, 12),
        new("walk", 6, 4, 24, 13, 0),
        new("turn", 6, 4, 24, 12, 0),
        new("head_wave", 6, 4, 24, 13, 0),
        new("head_happy", 6, 4, 24, 13, 0),
        new("belly_laugh", 6, 4, 24, 13, 0),
        new("belly_angry", 6, 4, 24, 13, 0),
        new("random_bubble", 7, 4, 28, 12, 0),
        new("random_sleep", 7, 4, 28, 12, 14),
        new("alert_shock", 6, 4, 24, 14, 5)
    ];

    internal static MascotSprite Get(MascotClip clip) => Entries[(int)clip];
}

public sealed class MascotSpritePlayer : Decorator
{
    public static readonly DependencyProperty StillClipProperty = DependencyProperty.Register(
        nameof(StillClip), typeof(MascotClip), typeof(MascotSpritePlayer),
        new PropertyMetadata(MascotClip.Idle, (sender, _) => ((MascotSpritePlayer)sender).RefreshStill()));

    private readonly DispatcherTimer _frames = new(DispatcherPriority.Render);
    private readonly ImageBrush _brush = new() { ViewboxUnits = BrushMappingMode.RelativeToBoundingBox };
    private MascotSprite? _sprite;
    private int _frame;
    private int _loops;
    private static readonly MascotClip[] IdleClips = [MascotClip.Idle, MascotClip.RandomBubble, MascotClip.RandomSleep, MascotClip.Turn];

    public MascotSpritePlayer()
    {
        Child = new System.Windows.Shapes.Rectangle { Fill = _brush };
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        _frames.Tick += (_, _) => AdvanceFrame();
        IsVisibleChanged += (_, _) => { if (IsVisible) RefreshStill(); else Stop(); };
        Unloaded += (_, _) => Stop();
        Loaded += (_, _) => RefreshStill();
    }

    public MascotClip StillClip
    {
        get => (MascotClip)GetValue(StillClipProperty);
        set => SetValue(StillClipProperty, value);
    }

    internal bool IsPlaying => _frames.IsEnabled;
    internal int CurrentFrame => _frame;
    internal static MascotClip RandomIdleClip() => IdleClips[Random.Shared.Next(IdleClips.Length)];
    internal event Action? Finished;

    internal void Play(MascotClip clip, int loops)
    {
        if (!IsVisible) return;
        var sprite = MascotSpriteCatalog.Get(clip);
        Select(sprite);
        _loops = loops;
        ShowFrame(0);
        _frames.Interval = TimeSpan.FromSeconds(1.0 / sprite.Fps);
        _frames.Start();
    }

    internal void ShowStill(MascotClip clip)
    {
        Stop();
        var sprite = MascotSpriteCatalog.Get(clip);
        Select(sprite);
        ShowFrame(sprite.RestFrameIndex);
    }

    internal void Stop() => _frames.Stop();

    private void RefreshStill()
    {
        if (IsVisible && !IsPlaying) ShowStill(StillClip);
    }

    private void Select(MascotSprite sprite)
    {
        if (_sprite == sprite) return;
        _brush.ImageSource = sprite.GetImage();
        _sprite = sprite;
    }

    internal void AdvanceFrame()
    {
        if (!IsPlaying || _sprite is null) return;
        if (_frame + 1 < _sprite.FrameCount)
            ShowFrame(_frame + 1);
        else if (_loops < 0 || --_loops > 0)
            ShowFrame(0);
        else
        {
            Stop();
            ShowFrame(_sprite.RestFrameIndex);
            Finished?.Invoke();
        }
    }

    private void ShowFrame(int index)
    {
        _frame = index;
        // 预先装箱，切帧只更新同一画刷的取样矩形。
        _brush.SetValue(TileBrush.ViewboxProperty, _sprite!.ViewboxAt(index));
    }
}
