using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using BackupHub.Tray.State;

namespace BackupHub.Tray.Presentation;

/// <summary>
/// Draws the icon of a state: a coloured disc and a white glyph (check, arcs, cross, exclamation mark, dash). The glyph
/// does not rely on the colour alone. The "running" icon has <see cref="RunningFrames"/> frames that turn.
/// </summary>
internal static class TrayIconRenderer
{
    public const int RunningFrames = 4;
    public const int DefaultSize = 32;

    public static Color ColorOf(TrayState state) => state switch
    {
        TrayState.Ok => TrayTokens.Success,
        TrayState.Running => TrayTokens.Info,
        TrayState.Failed => TrayTokens.Danger,
        TrayState.Warning => TrayTokens.Warning,
        _ => TrayTokens.Muted,
    };

    private static Color GlyphOf(TrayState state) => state == TrayState.Warning ? TrayTokens.Ink : TrayTokens.OnColor;

    public static RenderTargetBitmap Render(TrayState state, int frame = 0, int size = DefaultSize)
    {
        var bitmap = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using var context = bitmap.CreateDrawingContext(clear: true);
        using (context)
        {
            Draw(context, state, frame, size);
        }

        return bitmap;
    }

    internal static void Draw(DrawingContext context, TrayState state, int frame, double size)
    {
        var center = new Point(size / 2, size / 2);
        var radius = (size / 2) - (size / 32);
        context.DrawEllipse(new SolidColorBrush(ColorOf(state)), null, center, radius, radius);

        var pen = new Pen(new SolidColorBrush(GlyphOf(state)), size * 0.11, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        double u = size / 32;
        switch (state)
        {
            case TrayState.Ok:
                context.DrawGeometry(null, pen, Polyline([new Point(9 * u, 16.5 * u), new Point(14 * u, 21.5 * u), new Point(23 * u, 11 * u)]));
                break;
            case TrayState.Running:
                var start = (frame % RunningFrames) * 90.0;
                context.DrawGeometry(null, pen, Arc(center, size * 0.25, start, 120));
                context.DrawGeometry(null, pen, Arc(center, size * 0.25, start + 180, 120));
                break;
            case TrayState.Failed:
                context.DrawLine(pen, new Point(11 * u, 11 * u), new Point(21 * u, 21 * u));
                context.DrawLine(pen, new Point(21 * u, 11 * u), new Point(11 * u, 21 * u));
                break;
            case TrayState.Warning:
                context.DrawLine(pen, new Point(16 * u, 8.5 * u), new Point(16 * u, 18 * u));
                context.DrawEllipse(new SolidColorBrush(GlyphOf(state)), null, new Point(16 * u, 23 * u), 1.6 * u, 1.6 * u);
                break;
            default:
                context.DrawLine(pen, new Point(10 * u, 16 * u), new Point(22 * u, 16 * u));
                break;
        }
    }

    private static StreamGeometry Polyline(Point[] points)
    {
        var geometry = new StreamGeometry();
        using var context = geometry.Open();
        context.BeginFigure(points[0], false);
        foreach (var point in points.Skip(1))
        {
            context.LineTo(point);
        }

        context.EndFigure(false);
        return geometry;
    }

    private static StreamGeometry Arc(Point center, double radius, double startDegrees, double sweepDegrees)
    {
        Point At(double degrees)
        {
            var rad = degrees * Math.PI / 180;
            return new Point(center.X + (radius * Math.Cos(rad)), center.Y + (radius * Math.Sin(rad)));
        }

        var geometry = new StreamGeometry();
        using var context = geometry.Open();
        context.BeginFigure(At(startDegrees), false);
        context.ArcTo(At(startDegrees + sweepDegrees), new Size(radius, radius), 0, false, SweepDirection.Clockwise);
        context.EndFigure(false);
        return geometry;
    }
}
