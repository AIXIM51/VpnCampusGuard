using System.Buffers.Binary;
using System.Text.Json;
using System.Windows;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.ViewModels;
using VpnCampusGuard.Views;
using VpnCampusGuard.Views.Controls;

namespace VpnCampusGuard.Tests;

internal static partial class Program
{
    private static Task TestMascotSprites()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                try
                {
                    CheckMascotSprites();
                    CheckMascotWindowLifecycle(app);
                }
                finally { app.Shutdown(); }
                completion.SetResult();
            }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static void CheckMascotSprites()
    {
        var expected = new (string File, int Columns, int Rows, int Frames, int Fps, int RestIndex)[]
        {
            ("idle", 6, 5, 30, 12, 0), ("drag", 6, 4, 24, 13, 12), ("walk", 6, 4, 24, 13, 0),
            ("turn", 6, 4, 24, 12, 0), ("head_wave", 6, 4, 24, 13, 0), ("head_happy", 6, 4, 24, 13, 0),
            ("belly_laugh", 6, 4, 24, 13, 0), ("belly_angry", 6, 4, 24, 13, 0),
            ("random_bubble", 7, 4, 28, 12, 0), ("random_sleep", 7, 4, 28, 12, 14), ("alert_shock", 6, 4, 24, 14, 5)
        };
        var clips = Enum.GetValues<MascotClip>();
        Assert(clips.Length == expected.Length && MascotSpriteCatalog.FootBaseline == 172);
        foreach (var clip in clips)
        {
            var (file, columns, rows, frames, fps, rest) = expected[(int)clip];
            var sprite = MascotSpriteCatalog.Get(clip);
            Assert(sprite.ResourceUri.ToString().EndsWith($"/Assets/Mascot/{file}.png", StringComparison.Ordinal));
            Assert((sprite.Columns, sprite.Rows, sprite.FrameCount, sprite.Fps, sprite.RestFrameIndex) == (columns, rows, frames, fps, rest));
            var source = sprite.GetImage();
            Assert(source.IsFrozen && ReferenceEquals(source, sprite.GetImage()));
            Assert(source.PixelWidth == columns * 180 && source.PixelHeight == rows * 180);
            var box = (Rect)sprite.ViewboxAt(frames - 1);
            Assert(Math.Abs(box.Right - 1) < 1e-12 && Math.Abs(box.Bottom - 1) < 1e-12);
            Assert(ReferenceEquals(sprite.ViewboxAt(rest), sprite.ViewboxAt(rest)));
        }

        var player = new MascotSpritePlayer { StillClip = MascotClip.RandomSleep };
        var window = new Window
        {
            Content = player, Width = 120, Height = 120, Opacity = 0,
            ShowActivated = false, ShowInTaskbar = false, Left = -32000, Top = -32000
        };
        window.Show();
        Assert(!player.IsPlaying);
        player.ShowStill(MascotClip.RandomSleep);
        Assert(!player.IsPlaying && player.CurrentFrame == 14);
        int completed = 0;
        player.Finished += () => completed++;
        player.Play(MascotClip.Idle, 2);
        for (int i = 0; i < 59; i++) player.AdvanceFrame();
        Assert(player.IsPlaying && player.CurrentFrame == 29 && completed == 0);
        player.AdvanceFrame();
        Assert(!player.IsPlaying && player.CurrentFrame == 0 && completed == 1);

        player.Play(MascotClip.AlertShock, -1);
        for (int i = 0; i < 53; i++) player.AdvanceFrame();
        Assert(player.IsPlaying && player.CurrentFrame == 5 && completed == 1);
        player.Visibility = Visibility.Collapsed;
        Assert(!player.IsPlaying);
        window.Close();
    }

    private static void CheckMascotWindowLifecycle(System.Windows.Application app)
    {
        foreach (var resource in new[] { "Tokens.Dark.xaml", "Controls.xaml" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/VpnCampusGuard;component/Themes/{resource}")
            });

        var config = AppConfig.CreateDefault();
        config.PlayAlertSound = false;
        config.FloatingWindow.MiniMascotMode = true;
        config.FloatingWindow.MascotBubbleEnabled = false;
        var snapshot = GuardStateSnapshot.CreateInitial(string.Empty, string.Empty);
        var window = new FloatingStatusWindow(new FloatingStatusViewModel()) { Opacity = 0 };
        try
        {
            window.InitializePlacement(config.FloatingWindow);
            window.ApplyConfigAndSnapshot(snapshot, config);
            Assert(window.IsVisible && window.HasActiveMascotTimers && window.MascotSprite.IsPlaying);
            Assert(window.MascotArtwork.Width == 120);
            config.FloatingWindow.MascotScale = 1.5;
            window.ApplyConfigAndSnapshot(snapshot, config);
            Assert(window.MascotArtwork.Width == 180 && window.FootGlow.Width == 135);

            window.ApplyConfigAndSnapshot(snapshot with { IsAutoHiddenByApp = true }, config);
            Assert(!window.IsVisible && !window.HasActiveMascotTimers);
            window.ApplyConfigAndSnapshot(snapshot with
            {
                IsAutoHiddenByApp = true, OverallStatus = GuardOverallStatus.ConflictAlert
            }, config);
            Assert(window.IsVisible && !window.HasActiveMascotTimers && window.MascotSprite.CurrentFrame == 5);

            config.FloatingWindow.MiniMascotMode = false;
            window.ApplyConfigAndSnapshot(snapshot, config);
            Assert(window.IsVisible && !window.HasActiveMascotTimers);
        }
        finally { window.ForceCloseWindow(); }
    }

    private static void AssertMascotDefaults(FloatingWindowSettings f) => Assert(f is
    {
        MascotEdgeDockEnabled: true, IsPositionLocked: false, MascotScale: 1.0, MascotWheelZoomEnabled: true,
        MascotPhysicsFeedbackEnabled: true, MascotTaskbarWalkEnabled: true, MascotBodyZoneInteractionEnabled: true,
        MascotGoldenSpinEnabled: true, MascotClickSoundEnabled: true, MascotHourlyCareEnabled: true,
        MascotStatusGlowEnabled: true, MascotQuickNetworkMenuEnabled: true
    });

    private static Task TestMascotConfig()
    {
        AssertMascotDefaults(new());
        AssertMascotDefaults(AppConfig.CreateDefault().FloatingWindow);
        foreach (string json in new[] { "{}", """{"FloatingWindow":{"MiniMascotMode":true}}""", """{"FloatingWindow":null}""" })
        {
            var old = JsonSerializer.Deserialize<AppConfig>(json, AppConfig.JsonOptions)!;
            old.Normalize();
            AssertMascotDefaults(old.FloatingWindow);
        }

        var config = AppConfig.CreateDefault();
        foreach (var (before, after) in new[] { (.25, .75), (.75, .75), (1.2, 1.2), (1.6, 1.6), (2.0, 1.6),
            (double.NaN, 1), (double.PositiveInfinity, 1), (double.NegativeInfinity, 1) })
        {
            config.FloatingWindow.MascotScale = before;
            config.Normalize();
            Assert(config.FloatingWindow.MascotScale == after);
        }
        return Task.CompletedTask;
    }

    private static Task TestMascotMovement()
    {
        Assert(MascotInteractionPolicy.DockSide(true, 16, 50) == MascotDockSide.Left);
        Assert(MascotInteractionPolicy.DockSide(true, 50, -16) == MascotDockSide.Right);
        Assert(MascotInteractionPolicy.DockSide(true, 16.01, 50) == MascotDockSide.None);
        Assert(MascotInteractionPolicy.DockSide(false, 0, 50) == MascotDockSide.None);
        Assert(MascotInteractionPolicy.DockTilt(MascotDockSide.Left) == 38);
        Assert(MascotInteractionPolicy.DockTilt(MascotDockSide.Right) == -38);
        Assert(MascotInteractionPolicy.DockTilt(MascotDockSide.None) == 0);
        Assert(MascotInteractionPolicy.CanDrag(false, false));
        Assert(!MascotInteractionPolicy.CanDrag(true, false) && MascotInteractionPolicy.CanDrag(true, true));
        Assert(MascotInteractionPolicy.Zoom(1, 120, true, true) == 1.05);
        Assert(MascotInteractionPolicy.Zoom(1, 120, false, true) == 1);
        Assert(MascotInteractionPolicy.Zoom(1, 120, true, false) == 1);
        Assert(MascotInteractionPolicy.Zoom(1.59, 240, true, true) == 1.6);
        Assert(MascotInteractionPolicy.Zoom(.76, -240, true, true) == .75);
        Assert(MascotInteractionPolicy.DragTilt(false, 1200, 8) == 0);
        Assert(MascotInteractionPolicy.DragTilt(true, 1200, 0) is > 0 and < 14);
        Assert(MascotInteractionPolicy.DragTilt(true, 2000, 14) == 14);
        Assert(MascotInteractionPolicy.DragTilt(true, -2000, -14) == -14);
        Assert(MascotInteractionPolicy.IsShakeStroke(800, 7) && MascotInteractionPolicy.IsShakeStroke(-800, -7));
        Assert(!MascotInteractionPolicy.IsShakeStroke(780, 5) && !MascotInteractionPolicy.IsShakeStroke(500, 9));
        Assert(MascotInteractionPolicy.IsDizzy(true, 3) && !MascotInteractionPolicy.IsDizzy(true, 2)
            && !MascotInteractionPolicy.IsDizzy(false, 5));
        Assert(MascotInteractionPolicy.ShouldLand(true, 26) && MascotInteractionPolicy.ShouldLand(true, -26));
        Assert(!MascotInteractionPolicy.ShouldLand(true, 26.01) && !MascotInteractionPolicy.ShouldLand(false, 0));
        return Task.CompletedTask;
    }

    private static Task TestMascotWalk()
    {
        static bool Can(bool enabled = true, bool active = true, bool locked = false, bool docked = false, bool alert = false,
            bool paused = false, bool hovering = false, bool dragging = false, bool menu = false, bool atTaskbar = true) =>
            MascotInteractionPolicy.CanWalk(enabled, active, locked, docked, alert, paused, hovering, dragging, menu, atTaskbar);
        Assert(Can());
        Assert(!Can(enabled: false) && !Can(active: false) && !Can(locked: true) && !Can(docked: true));
        Assert(!Can(alert: true) && !Can(paused: true) && !Can(hovering: true) && !Can(dragging: true));
        Assert(!Can(menu: true) && !Can(atTaskbar: false));
        return Task.CompletedTask;
    }

    private static Task TestMascotPokesAndSound()
    {
        Assert(MascotInteractionPolicy.BodyZone(true, .479) == MascotBodyZone.Head);
        Assert(MascotInteractionPolicy.BodyZone(true, .48) == MascotBodyZone.Belly);
        Assert(MascotInteractionPolicy.BodyZone(false, .2) == MascotBodyZone.General);
        Assert(MascotInteractionPolicy.BodyZone(false, .9) == MascotBodyZone.General);
        Assert(!MascotInteractionPolicy.ShouldSpin(true, 3) && MascotInteractionPolicy.ShouldSpin(true, 4));
        Assert(MascotInteractionPolicy.ShouldSpin(true, 5) && MascotInteractionPolicy.ShouldSpin(true, 0, true));
        Assert(!MascotInteractionPolicy.ShouldSpin(false, 5) && !MascotInteractionPolicy.ShouldSpin(false, 0, true));
        var times = Enumerable.Range(0, MascotInteractionPolicy.SpinTurns).Select(MascotInteractionPolicy.SpinTurnMs).ToArray();
        Assert(times[0] == 680 && times[^1] == 200 && times.Zip(times.Skip(1)).All(x => x.First > x.Second));

        Assert(MascotInteractionPolicy.CanPlayClick(true, true, false, false));
        Assert(!MascotInteractionPolicy.CanPlayClick(false, true, false, false));
        Assert(!MascotInteractionPolicy.CanPlayClick(true, false, false, false));
        Assert(!MascotInteractionPolicy.CanPlayClick(true, true, true, false));
        Assert(!MascotInteractionPolicy.CanPlayClick(true, true, false, true));
        byte[] wave = MascotClickSound.CreateBubbleWave();
        Assert(wave.AsSpan(0, 4).SequenceEqual("RIFF"u8) && wave.AsSpan(8, 4).SequenceEqual("WAVE"u8));
        Assert(BinaryPrimitives.ReadInt16LittleEndian(wave.AsSpan(20)) == 1 && BinaryPrimitives.ReadInt16LittleEndian(wave.AsSpan(34)) == 16);
        int bytesPerSecond = BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(28));
        int sampleBytes = BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(40));
        Assert(sampleBytes == wave.Length - 44 && Math.Abs((double)sampleBytes / bytesPerSecond - .055) < .001);
        Assert(MascotClickSound.IsWave(wave) && !MascotClickSound.IsWave(wave.AsSpan(0, 44)));
        wave[8] = 0;
        Assert(!MascotClickSound.IsWave(wave));
        return Task.CompletedTask;
    }

    private static Task TestMascotCareAndStatus()
    {
        const long hour = 3_600_000;
        static MascotCareAction Care(bool enabled = true, long elapsed = hour, bool active = true, bool bubbles = true,
            bool dnd = false, bool alert = false) => MascotInteractionPolicy.Care(enabled, elapsed, active, bubbles, dnd, alert);
        Assert(Care() == MascotCareAction.Remind);
        Assert(Care(enabled: false) == MascotCareAction.Wait && Care(elapsed: hour - 1) == MascotCareAction.Wait);
        Assert(Care(active: false) == MascotCareAction.Reset && Care(dnd: true) == MascotCareAction.Reset);
        Assert(Care(alert: true) == MascotCareAction.Reset && Care(bubbles: false) == MascotCareAction.Reset);
        foreach (var (tone, expected) in new[] { (MascotBubbleTone.Safe, MascotGlowTone.Safe), (MascotBubbleTone.Locked, MascotGlowTone.Locked),
            (MascotBubbleTone.Paused, MascotGlowTone.Paused), (MascotBubbleTone.Alert, MascotGlowTone.Alert) })
        {
            Assert(MascotInteractionPolicy.Glow(true, tone) == expected);
            Assert(MascotInteractionPolicy.Glow(false, tone) == MascotGlowTone.Neutral);
        }
        Assert(MascotInteractionPolicy.ShowNetworkShortcuts(true, true));
        Assert(!MascotInteractionPolicy.ShowNetworkShortcuts(false, true) && !MascotInteractionPolicy.ShowNetworkShortcuts(true, false));
        return Task.CompletedTask;
    }

    private static async Task TestMascotInstantPreferences()
    {
        var coordinator = new FakeViewModelCoordinator();
        var model = CreateViewModel(coordinator);
        var changed = new HashSet<string?>();
        model.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        model.MascotScale = 1.3;
        model.MascotEdgeDockEnabled = false;
        model.IsPositionLocked = true;
        model.MascotWheelZoomEnabled = false;
        model.MascotPhysicsFeedbackEnabled = false;
        model.MascotTaskbarWalkEnabled = false;
        model.MascotBodyZoneInteractionEnabled = false;
        model.MascotGoldenSpinEnabled = false;
        model.MascotClickSoundEnabled = false;
        model.MascotHourlyCareEnabled = false;
        model.MascotStatusGlowEnabled = false;
        model.MascotQuickNetworkMenuEnabled = false;
        Assert(!model.HasPendingChanges);
        model.DetectSystemProxy = false;
        Assert(model.HasPendingChanges);

        // 模拟桌宠菜单和滚轮从窗口侧写入，再确认设置页收到更新。
        var result = await model.UpdatePreferenceAsync(config =>
        {
            config.FloatingWindow.CustomLeft = 41;
            config.FloatingWindow.MascotScale = 1.42;
            config.FloatingWindow.MascotWheelZoomEnabled = true;
        });
        Assert(result.Success && model.MascotScale == 1.42 && model.MascotWheelZoomEnabled && model.HasPendingChanges);
        Assert(changed.Contains(nameof(model.MascotScalePercentText)));
        Assert(changed.IsSupersetOf(new[] { nameof(model.MascotEdgeDockEnabled),
            nameof(model.IsPositionLocked),
            nameof(model.MascotWheelZoomEnabled),
            nameof(model.MascotPhysicsFeedbackEnabled),
            nameof(model.MascotTaskbarWalkEnabled),
            nameof(model.MascotBodyZoneInteractionEnabled),
            nameof(model.MascotGoldenSpinEnabled),
            nameof(model.MascotClickSoundEnabled),
            nameof(model.MascotHourlyCareEnabled),
            nameof(model.MascotStatusGlowEnabled),
            nameof(model.MascotQuickNetworkMenuEnabled) }));
        model.DiscardPendingChanges();
        Assert(!model.HasPendingChanges && model.DetectSystemProxy);
        Assert(model.MascotScale == 1.42 && model.MascotWheelZoomEnabled);
        Assert(coordinator.Config.Clone().FloatingWindow is
        {
            CustomLeft: 41, MascotScale: 1.42, MascotEdgeDockEnabled: false, IsPositionLocked: true,
            MascotPhysicsFeedbackEnabled: false, MascotTaskbarWalkEnabled: false, MascotBodyZoneInteractionEnabled: false,
            MascotGoldenSpinEnabled: false, MascotClickSoundEnabled: false, MascotHourlyCareEnabled: false,
            MascotStatusGlowEnabled: false, MascotQuickNetworkMenuEnabled: false
        });
        model.DetectSystemProxy = false;
        await model.SaveCurrentConfigAsync();
        Assert(!model.HasPendingChanges && !coordinator.Config.VpnDetection.DetectSystemProxy);
        Assert(coordinator.Config.FloatingWindow.MascotScale == 1.42 && !coordinator.Config.FloatingWindow.MascotStatusGlowEnabled);
    }
}
