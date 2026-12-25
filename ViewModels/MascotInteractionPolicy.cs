namespace VpnCampusGuard.ViewModels;

internal enum MascotDockSide { None, Left, Right }
internal enum MascotBodyZone { General, Head, Belly }
internal enum MascotGlowTone { Neutral, Safe, Locked, Paused, Alert }
internal enum MascotCareAction { Wait, Reset, Remind }

internal static class MascotInteractionPolicy
{
    internal const double DockDistance = 16;
    internal const double TaskbarDistance = 26;
    internal const long CareIntervalMs = 60 * 60 * 1000;
    internal const long PokeWindowMs = 2500;
    internal const int SpinTurns = 5;

    internal static double ClampScale(double value) => double.IsFinite(value) ? Math.Clamp(value, .75, 1.60) : 1;

    internal static MascotDockSide DockSide(bool enabled, double leftGap, double rightGap) =>
        !enabled || Math.Min(Math.Abs(leftGap), Math.Abs(rightGap)) > DockDistance ? MascotDockSide.None
        : Math.Abs(leftGap) <= Math.Abs(rightGap) ? MascotDockSide.Left : MascotDockSide.Right;

    internal static double DockTilt(MascotDockSide side) => side switch { MascotDockSide.Left => 38, MascotDockSide.Right => -38, _ => 0 };

    internal static bool CanDrag(bool locked, bool shift) => !locked || shift;

    internal static double Zoom(double scale, int delta, bool enabled, bool control) =>
        enabled && control ? ClampScale(Math.Round(scale + delta / 120.0 * .05, 4)) : scale;

    internal static double DragTilt(bool physics, double dipPerSecond, double previous) =>
        physics ? previous + (Math.Clamp(dipPerSecond * .018, -14, 14) - previous) * .42 : 0;

    internal static bool IsShakeStroke(double speed, double distance) => Math.Abs(speed) >= 780 && Math.Abs(distance) >= 6;
    internal static bool IsDizzy(bool physics, int reversals) => physics && reversals >= 3;
    internal static bool ShouldLand(bool physics, double bottomGap) => physics && Math.Abs(bottomGap) <= TaskbarDistance;

    internal static bool CanWalk(bool enabled, bool active, bool locked, bool docked, bool alert, bool paused,
        bool hovering, bool dragging, bool menuOpen, bool nearTaskbar) =>
        enabled && active && !locked && !docked && !alert && !paused && !hovering && !dragging && !menuOpen && nearTaskbar;

    internal static MascotBodyZone BodyZone(bool enabled, double heightFraction) => !enabled
        ? MascotBodyZone.General : heightFraction < .48 ? MascotBodyZone.Head : MascotBodyZone.Belly;

    internal static bool ShouldSpin(bool enabled, int pokes, bool fromMenu = false) => enabled && (pokes >= 4 || fromMenu);
    internal static int SpinTurnMs(int turn) => 680 - Math.Clamp(turn, 0, SpinTurns - 1) * 120;

    internal static bool CanPlayClick(bool enabled, bool active, bool doNotDisturb, bool tucked) =>
        enabled && active && !doNotDisturb && !tucked;

    internal static MascotCareAction Care(bool enabled, long elapsedMs, bool active, bool bubbles, bool doNotDisturb, bool alert) =>
        !enabled || elapsedMs < CareIntervalMs ? MascotCareAction.Wait
        : active && bubbles && !doNotDisturb && !alert ? MascotCareAction.Remind : MascotCareAction.Reset;

    internal static MascotGlowTone Glow(bool enabled, MascotBubbleTone tone) => !enabled ? MascotGlowTone.Neutral : tone switch
    {
        MascotBubbleTone.Locked => MascotGlowTone.Locked,
        MascotBubbleTone.Paused => MascotGlowTone.Paused,
        MascotBubbleTone.Alert => MascotGlowTone.Alert,
        _ => MascotGlowTone.Safe
    };

    internal static bool ShowNetworkShortcuts(bool enabled, bool mascotMode) => enabled && mascotMode;
}
