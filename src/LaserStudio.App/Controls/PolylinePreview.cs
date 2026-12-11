using System.Globalization;
using System.Windows;
using System.Windows.Media;
using LaserStudio.Core.Vector;
using CPt = LaserStudio.Core.Gcode.Pt;
using Rect = System.Windows.Rect;

namespace LaserStudio.App.Controls;

/// <summary>
/// Small vector preview (mm, Y up): draws polylines inside their item box, optionally rotated CCW about the box centre.
/// Used by the shape dialog. The drawing is scaled to fit and shows the unrotated box dashed for reference.
/// </summary>
public sealed class PolylinePreview : FrameworkElement
{
    private IReadOnlyList<Polyline> _polys = Array.Empty<Polyline>();
    private double _boxW = 1, _boxH = 1, _rotation;
    private bool _filled;
    private string _caption = "";

    private static readonly Brush Bg = Freeze(new SolidColorBrush(Color.FromRgb(0xF4, 0xEE, 0xE2)));
    private static readonly Pen BoxPen = FreezePen(new Pen(new SolidColorBrush(Color.FromArgb(0x90, 0x3B, 0x82, 0xF6)), 1) { DashStyle = DashStyles.Dash });
    private static readonly Pen LinePen = FreezePen(new Pen(new SolidColorBrush(Color.FromRgb(0x1F, 0x29, 0x37)), 1.4));
    private static readonly Brush FillBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x80, 0x1F, 0x29, 0x37)));
    private static readonly Typeface Face = new("Segoe UI");

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
    private static Pen FreezePen(Pen p) { p.Freeze(); return p; }

    public void Set(IReadOnlyList<Polyline> polys, double boxW, double boxH, double rotationDeg, bool filled, string caption = "")
    {
        _polys = polys;
        _boxW = boxW > 1e-9 ? boxW : 1e-9;
        _boxH = boxH > 1e-9 ? boxH : 1e-9;
        _rotation = double.IsFinite(rotationDeg) ? rotationDeg : 0;
        _filled = filled;
        _caption = caption;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double W = ActualWidth, H = ActualHeight;
        dc.DrawRectangle(Bg, null, new Rect(0, 0, W, H));
        if (W < 10 || H < 10) return;
        var center = new CPt(_boxW / 2, _boxH / 2);
        var box = new[] { new CPt(0, 0), new CPt(_boxW, 0), new CPt(_boxW, _boxH), new CPt(0, _boxH) };
        var rotBox = box.Select(p => GeometryOps.Rotate(p, _rotation, center)).ToArray();
        var polys = GeometryOps.Rotate(_polys, _rotation, center);

        // Fit everything (rotated box + geometry) into the control with a margin.
        double minX = rotBox.Min(p => p.X), maxX = rotBox.Max(p => p.X), minY = rotBox.Min(p => p.Y), maxY = rotBox.Max(p => p.Y);
        var gb = GeometryOps.Bounds(polys);
        if (polys.Count > 0) { minX = Math.Min(minX, gb.MinX); minY = Math.Min(minY, gb.MinY); maxX = Math.Max(maxX, gb.MaxX); maxY = Math.Max(maxY, gb.MaxY); }
        double spanX = Math.Max(maxX - minX, 1e-6), spanY = Math.Max(maxY - minY, 1e-6);
        const double margin = 14;
        double s = Math.Min((W - 2 * margin) / spanX, (H - 2 * margin - 14) / spanY);
        if (!double.IsFinite(s) || s <= 0) return;
        double ox = (W - spanX * s) / 2, oy = (H - 14 + spanY * s) / 2;
        Point Map(CPt p) => new(ox + (p.X - minX) * s, oy - (p.Y - minY) * s);

        var boxGeom = new StreamGeometry();
        using (var ctx = boxGeom.Open())
        {
            ctx.BeginFigure(Map(rotBox[0]), false, true);
            for (int i = 1; i < 4; i++) ctx.LineTo(Map(rotBox[i]), true, false);
        }
        boxGeom.Freeze();
        dc.DrawGeometry(null, BoxPen, boxGeom);

        var g = new StreamGeometry { FillRule = FillRule.EvenOdd };
        using (var ctx = g.Open())
            foreach (var p in polys)
            {
                if (p.Points.Count < 2) continue;
                ctx.BeginFigure(Map(p.Points[0]), _filled && p.Closed, p.Closed);
                for (int k = 1; k < p.Points.Count; k++) ctx.LineTo(Map(p.Points[k]), true, false);
            }
        g.Freeze();
        dc.DrawGeometry(_filled ? FillBrush : null, LinePen, g);

        if (_caption.Length > 0)
        {
            var ft = new FormattedText(_caption, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 11, Brushes.DimGray,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(ft, new Point(6, H - 16));
        }
    }
}
