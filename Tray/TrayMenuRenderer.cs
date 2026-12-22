using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using static VpnCampusGuard.Themes.ThemeManager;

namespace VpnCampusGuard.Tray;

internal sealed class TrayMenuRenderer : ToolStripRenderer
{
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) =>
        e.Graphics.Clear(DrawingColor("OverlayBg"));

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        using var edge = new Pen(DrawingColor("BorderDefault"));
        e.Graphics.DrawRectangle(edge, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled) return;
        using var highlight = new SolidBrush(DrawingColor("SelectedBg"));
        e.Graphics.FillRectangle(highlight, 3, 0, e.Item.Width - 6, e.Item.Height);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = DrawingColor(e.Item.Enabled ? "TextPrimary" : "TextMuted");
        base.OnRenderItemText(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var box = e.ImageRectangle;
        using var pen = new Pen(DrawingColor("Accent"), Math.Max(2, box.Width / 8f)) { LineJoin = LineJoin.Round };
        var saved = e.Graphics.Save();
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.TranslateTransform(box.X, box.Y);
        e.Graphics.DrawLines(pen, new[] { new PointF(box.Width * .15f, box.Height * .5f),
            new PointF(box.Width * .4f, box.Height * .75f), new PointF(box.Width * .85f, box.Height * .25f) });
        e.Graphics.Restore(saved);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = DrawingColor("TextSecondary");
        base.OnRenderArrow(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        using var pen = new Pen(DrawingColor("BorderDefault"));
        e.Graphics.DrawLine(pen, 8, e.Item.Height / 2, e.Item.Width - 8, e.Item.Height / 2);
    }
}
