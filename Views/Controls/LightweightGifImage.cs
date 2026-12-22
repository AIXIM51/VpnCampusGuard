using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WpfApplication = System.Windows.Application;
using WpfImage = System.Windows.Controls.Image;

namespace VpnCampusGuard.Views.Controls;

public sealed class LightweightGifImage : WpfImage
{
    internal readonly record struct FrameMetrics(double OpaqueRatio, double NonDarkRatio);

    internal static int SelectRepresentativeFrame(IReadOnlyList<FrameMetrics> frames)
    {
        if (frames.Count == 0) return 0;
        var valid = Enumerable.Range(0, frames.Count).Where(i => frames[i].NonDarkRatio >= 0.08).ToArray();
        if (valid.Length == 0) return 0;
        bool hasTransparent = valid.Any(i => frames[i].OpaqueRatio < 0.95);
        var candidates = hasTransparent ? valid.Where(i => frames[i].OpaqueRatio < 0.95).ToArray() : valid;
        int fullBody = Array.FindIndex(candidates, i => frames[i].NonDarkRatio >= 0.50);
        if (fullBody >= 0) return candidates[fullBody];
        return candidates.FirstOrDefault(i => frames[i].NonDarkRatio >= 0.35, candidates[0]);
    }

    public static readonly DependencyProperty GifUriProperty = DependencyProperty.Register(
        nameof(GifUri), typeof(Uri), typeof(LightweightGifImage), new PropertyMetadata(null, OnGifChanged));

    public static readonly DependencyProperty IsAnimationEnabledProperty = DependencyProperty.Register(
        nameof(IsAnimationEnabled), typeof(bool), typeof(LightweightGifImage), new PropertyMetadata(true, OnPlaybackChanged));

    public static readonly DependencyProperty LoopForeverProperty = DependencyProperty.Register(
        nameof(LoopForever), typeof(bool), typeof(LightweightGifImage), new PropertyMetadata(false, OnPlaybackChanged));

    public static readonly DependencyProperty BurstLoopCountProperty = DependencyProperty.Register(
        nameof(BurstLoopCount), typeof(int), typeof(LightweightGifImage), new PropertyMetadata(2, OnPlaybackChanged));

    public static readonly DependencyProperty IsHoverWakeProperty = DependencyProperty.Register(
        nameof(IsHoverWake), typeof(bool), typeof(LightweightGifImage), new PropertyMetadata(false, OnPlaybackChanged));

    public static readonly DependencyProperty EnableIdleWakeProperty = DependencyProperty.Register(
        nameof(EnableIdleWake), typeof(bool), typeof(LightweightGifImage), new PropertyMetadata(false, OnPlaybackChanged));

    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background);
    private readonly DispatcherTimer _idleWakeTimer = new(DispatcherPriority.Background);
    private GifFrames? _frames;
    private bool _decodeAttempted;
    private bool _resting;
    private bool _singleRound;
    private int _frameIndex;
    private int _completedLoops;

    public event EventHandler? IdleWakeRequested;

    public LightweightGifImage()
    {
        _timer.Tick += OnTick;
        _idleWakeTimer.Tick += OnIdleWake;
        Loaded += (_, _) => RefreshPlayback();
        Unloaded += (_, _) => SuspendPlayback();
        IsVisibleChanged += (_, _) => RefreshPlayback();
    }

    public Uri? GifUri
    {
        get => (Uri?)GetValue(GifUriProperty);
        set => SetValue(GifUriProperty, value);
    }

    public bool IsAnimationEnabled
    {
        get => (bool)GetValue(IsAnimationEnabledProperty);
        set => SetValue(IsAnimationEnabledProperty, value);
    }

    public bool LoopForever
    {
        get => (bool)GetValue(LoopForeverProperty);
        set => SetValue(LoopForeverProperty, value);
    }

    public int BurstLoopCount
    {
        get => (int)GetValue(BurstLoopCountProperty);
        set => SetValue(BurstLoopCountProperty, value);
    }

    public bool IsHoverWake
    {
        get => (bool)GetValue(IsHoverWakeProperty);
        set => SetValue(IsHoverWakeProperty, value);
    }

    public bool EnableIdleWake
    {
        get => (bool)GetValue(EnableIdleWakeProperty);
        set => SetValue(EnableIdleWakeProperty, value);
    }

    private bool CanPlay => IsLoaded && IsVisible && IsAnimationEnabled;
    private bool IsContinuous => LoopForever || IsHoverWake;

    public void TriggerSingleRoundWake()
    {
        if (!CanPlay || IsContinuous || _frames is not { Items.Length: > 1 })
            return;

        StopTimers();
        _singleRound = true;
        _resting = false;
        ShowFrame(0);
        _timer.Start();
    }

    private static void OnGifChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var image = (LightweightGifImage)d;
        image.StopTimers();
        image._frames = null;
        image._decodeAttempted = false;
        image._resting = false;
        image._singleRound = false;
        image._frameIndex = 0;
        image._completedLoops = 0;
        image.Source = null;
        image.RefreshPlayback();
    }

    private static void OnPlaybackChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var image = (LightweightGifImage)d;
        if (e.Property == IsHoverWakeProperty || e.Property == LoopForeverProperty)
        {
            bool wasContinuous = (bool)e.OldValue
                || (e.Property == IsHoverWakeProperty ? image.LoopForever : image.IsHoverWake);
            if (wasContinuous != image.IsContinuous)
            {
                image.StopTimers();
                image._singleRound = false;
                if (!image.IsContinuous && image._frames is not null)
                {
                    image.Rest();
                    return;
                }
            }
        }
        else if (e.Property == EnableIdleWakeProperty && !image.EnableIdleWake)
        {
            image.StopTimers();
            if (image._singleRound)
                image.Rest();
        }

        image.RefreshPlayback();
    }

    private void RefreshPlayback()
    {
        if (!CanPlay)
        {
            SuspendPlayback();
            return;
        }

        if (!_decodeAttempted && GifUri is { } uri)
        {
            _decodeAttempted = true;
            _frames = Decode(uri);
            if (_frames is not null)
                ShowFrame(0);
        }

        if (_frames is not { Items.Length: > 1 })
            return;

        if (!IsContinuous && !_singleRound && (_resting || _completedLoops >= Math.Max(0, BurstLoopCount)))
        {
            Rest();
            return;
        }

        _resting = false;
        _idleWakeTimer.Stop();
        _timer.Start();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!CanPlay || _frames is null)
        {
            SuspendPlayback();
            return;
        }

        int next = _frameIndex + 1;
        if (next == _frames.Items.Length)
        {
            if (!IsContinuous && (_singleRound || ++_completedLoops >= Math.Max(0, BurstLoopCount)))
            {
                Rest();
                return;
            }
            next = 0;
        }
        ShowFrame(next);
    }

    private void Rest()
    {
        _timer.Stop();
        _singleRound = false;
        _resting = true;
        ShowFrame(_frames!.RestIndex);
        if (CanPlay && EnableIdleWake && !IsContinuous && _frames.Items.Length > 1 && !_idleWakeTimer.IsEnabled)
        {
            _idleWakeTimer.Interval = TimeSpan.FromMilliseconds(Random.Shared.Next(30_000, 55_001));
            _idleWakeTimer.Start();
        }
    }

    private void OnIdleWake(object? sender, EventArgs e)
    {
        _idleWakeTimer.Stop();
        if (EnableIdleWake && _resting)
        {
            if (IdleWakeRequested is null) TriggerSingleRoundWake();
            else IdleWakeRequested.Invoke(this, EventArgs.Empty);
        }
    }

    private void StopTimers()
    {
        _timer.Stop();
        _idleWakeTimer.Stop();
    }

    private void SuspendPlayback()
    {
        StopTimers();
        if (_singleRound)
        {
            _singleRound = false;
            _resting = true;
            if (_frames is not null)
                ShowFrame(_frames.RestIndex);
        }
    }

    private void ShowFrame(int index)
    {
        _frameIndex = index;
        var frame = _frames!.Items[index];
        Source = frame.Bitmap;
        _timer.Interval = frame.Delay;
    }

    private static GifFrames? Decode(Uri uri)
    {
        try
        {
            using var stream = WpfApplication.GetResourceStream(uri)?.Stream;
            if (stream is null)
                return null;

            var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
                return null;

            var descriptors = decoder.Frames.Select(ReadDescriptor).ToArray();
            var metadata = decoder.Metadata;
            int width = ReadNumber(metadata, "/logscrdesc/Width", descriptors.Max(f => f.Left + f.Width));
            int height = ReadNumber(metadata, "/logscrdesc/Height", descriptors.Max(f => f.Top + f.Height));
            int stride = checked(width * 4);
            var canvas = new byte[checked(stride * height)];
            var frames = new GifFrame[descriptors.Length];
            var metrics = new FrameMetrics[descriptors.Length];
            for (int i = 0; i < descriptors.Length; i++)
            {
                var frame = descriptors[i];
                var area = new Int32Rect(frame.Left, frame.Top,
                    Math.Max(0, Math.Min(frame.Width, width - frame.Left)),
                    Math.Max(0, Math.Min(frame.Height, height - frame.Top)));
                byte[]? previous = frame.Disposal == 3 ? (byte[])canvas.Clone() : null;

                Composite(decoder.Frames[i], area, canvas, stride);
                var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, canvas, stride);
                bitmap.Freeze();
                frames[i] = new GifFrame(bitmap, TimeSpan.FromMilliseconds(frame.DelayMs));
                metrics[i] = Measure(canvas);

                if (frame.Disposal == 2)
                {
                    for (int y = 0; y < area.Height; y++)
                        Array.Clear(canvas, (area.Y + y) * stride + area.X * 4, area.Width * 4);
                }
                else if (previous is not null)
                {
                    canvas = previous;
                }
            }
            return new GifFrames(frames, SelectRepresentativeFrame(metrics));
        }
        catch (Exception ex) when (ex is IOException or FormatException or ArgumentException or NotSupportedException)
        {
            // 资源损坏时保留状态界面，跳过贴图。
            return null;
        }
    }

    private static FrameDescriptor ReadDescriptor(BitmapFrame frame)
    {
        var metadata = frame.Metadata as BitmapMetadata;
        return new FrameDescriptor(
            ReadNumber(metadata, "/imgdesc/Left", 0),
            ReadNumber(metadata, "/imgdesc/Top", 0),
            ReadNumber(metadata, "/imgdesc/Width", frame.PixelWidth),
            ReadNumber(metadata, "/imgdesc/Height", frame.PixelHeight),
            ReadNumber(metadata, "/grctlext/Disposal", 0),
            Math.Max(40, ReadNumber(metadata, "/grctlext/Delay", 0) * 10));
    }

    private static int ReadNumber(BitmapMetadata? metadata, string query, int fallback) => metadata?.GetQuery(query) switch
    {
        byte value => value,
        ushort value => value,
        int value => value,
        _ => fallback
    };

    private static void Composite(BitmapSource frame, Int32Rect area, byte[] canvas, int canvasStride)
    {
        int width = Math.Min(area.Width, frame.PixelWidth);
        int height = Math.Min(area.Height, frame.PixelHeight);
        if (width == 0 || height == 0)
            return;

        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        int stride = width * 4;
        var pixels = new byte[stride * height];
        converted.CopyPixels(new Int32Rect(0, 0, width, height), pixels, stride, 0);
        for (int y = 0; y < height; y++)
        {
            int dest = (area.Y + y) * canvasStride + area.X * 4;
            for (int src = y * stride; src < (y + 1) * stride; src += 4, dest += 4)
            {
                // GIF 使用二值透明：透明索引保留画布原像素。
                if (pixels[src + 3] == 0)
                    continue;
                canvas[dest] = pixels[src];
                canvas[dest + 1] = pixels[src + 1];
                canvas[dest + 2] = pixels[src + 2];
                canvas[dest + 3] = pixels[src + 3];
            }
        }
    }

    private static FrameMetrics Measure(byte[] pixels)
    {
        int opaque = 0, nonDark = 0, total = pixels.Length / 4;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i + 3] > 0) opaque++;
            if (pixels[i + 3] > 0 && (pixels[i] > 18 || pixels[i + 1] > 18 || pixels[i + 2] > 18)) nonDark++;
        }
        return total == 0 ? default : new FrameMetrics(opaque / (double)total, nonDark / (double)total);
    }

    private sealed record GifFrames(GifFrame[] Items, int RestIndex);
    private readonly record struct GifFrame(BitmapSource Bitmap, TimeSpan Delay);
    private readonly record struct FrameDescriptor(int Left, int Top, int Width, int Height, int Disposal, int DelayMs);
}
