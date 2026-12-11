using LaserStudio.Core.Machine;
using LaserStudio.Core.Vector;

namespace LaserStudio.Core.Gcode;

public enum TestPattern { PowerSpeedGrid, LineInterval, ScanOffset }

public sealed class TestGridOptions
{
    public double X { get; set; } = 2;
    public double Y { get; set; } = 2;
    public int Columns { get; set; } = 5; // power steps
    public int Rows { get; set; } = 5;    // speed steps
    public double CellMm { get; set; } = 5;
    public double GapMm { get; set; } = 2;
    public double PowerMinPercent { get; set; } = 20;
    public double PowerMaxPercent { get; set; } = 100;
    public double SpeedMin { get; set; } = 200;
    public double SpeedMax { get; set; } = 1000;
    public double LineIntervalMm { get; set; } = 0.1;
    /// <summary>Optional label strokes (e.g. from the UI text renderer): text → polylines in a 0..1 box height.</summary>
    public Func<string, IReadOnlyList<Polyline>>? LabelRenderer { get; set; }
    public double LabelHeightMm { get; set; } = 1.6;
    public double LabelPowerPercent { get; set; } = 60;
    public double LabelSpeed { get; set; } = 600;
}

/// <summary>Calibration patterns used by the profile creator.</summary>
public static class TestPatternGenerator
{
    public static double Lerp(double a, double b, int i, int n) => n <= 1 ? a : a + (b - a) * i / (n - 1);

    /// <summary>Total footprint of the power × speed grid (including labels).</summary>
    public static (double W, double H) GridSize(TestGridOptions o)
    {
        double label = o.LabelRenderer is null ? 0 : o.LabelHeightMm + 1;
        return (label + o.Columns * o.CellMm + (o.Columns - 1) * o.GapMm,
                label + o.Rows * o.CellMm + (o.Rows - 1) * o.GapMm);
    }

    /// <summary>
    /// Power (columns, left→right increasing) × speed (rows, bottom→top increasing) grid of small hatch-filled squares.
    /// </summary>
    public static void PowerSpeedGrid(GcodeWriter w, TestGridOptions o, MachineConfig m)
    {
        double labelOff = o.LabelRenderer is null ? 0 : o.LabelHeightMm + 1;
        for (int r = 0; r < o.Rows; r++)
        {
            double speed = Math.Min(m.MaxFeed, Lerp(o.SpeedMin, o.SpeedMax, r, o.Rows));
            for (int c = 0; c < o.Columns; c++)
            {
                double power = Lerp(o.PowerMinPercent, o.PowerMaxPercent, c, o.Columns);
                double x0 = o.X + labelOff + c * (o.CellMm + o.GapMm);
                double y0 = o.Y + labelOff + r * (o.CellMm + o.GapMm);
                w.Comment($"cell P{power:0}% F{speed:0}");
                var sq = new Polyline(new[] { new Pt(x0, y0), new Pt(x0 + o.CellMm, y0), new Pt(x0 + o.CellMm, y0 + o.CellMm), new Pt(x0, y0 + o.CellMm) }, true);
                VectorGenerator.GenerateFill(w, new[] { sq }, new VectorOptions { SpeedMmMin = speed, PowerPercent = power, LineIntervalMm = o.LineIntervalMm }, m);
            }
        }
        if (o.LabelRenderer is { } lr)
        {
            var lo = new VectorOptions { SpeedMmMin = o.LabelSpeed, PowerPercent = o.LabelPowerPercent };
            for (int c = 0; c < o.Columns; c++)
            {
                double power = Lerp(o.PowerMinPercent, o.PowerMaxPercent, c, o.Columns);
                double x0 = o.X + labelOff + c * (o.CellMm + o.GapMm);
                PlaceLabel(w, lr($"{power:0}"), x0, o.Y, o.CellMm, o.LabelHeightMm, lo, m);
            }
            for (int r = 0; r < o.Rows; r++)
            {
                double speed = Math.Min(m.MaxFeed, Lerp(o.SpeedMin, o.SpeedMax, r, o.Rows));
                double y0 = o.Y + labelOff + r * (o.CellMm + o.GapMm);
                PlaceLabelVertical(w, lr($"{speed:0}"), o.X, y0, o.CellMm, o.LabelHeightMm, lo, m);
            }
        }
    }

    private static void PlaceLabel(GcodeWriter w, IReadOnlyList<Polyline> glyphs, double x, double y, double maxW, double h, VectorOptions o, MachineConfig m)
    {
        var b = GeometryOps.Bounds(glyphs);
        if (b.Height <= 0) return;
        double scale = h / b.Height;
        double width = Math.Min(maxW, b.Width * scale);
        scale = Math.Min(scale, b.Width > 0 ? width / b.Width : scale);
        var placed = glyphs.Select(p => p.Transform(q => new Pt(x + (q.X - b.MinX) * scale, y + (q.Y - b.MinY) * scale))).ToList();
        VectorGenerator.GenerateLines(w, placed, o, m);
    }

    private static void PlaceLabelVertical(GcodeWriter w, IReadOnlyList<Polyline> glyphs, double x, double y, double maxH, double h, VectorOptions o, MachineConfig m)
    {
        var b = GeometryOps.Bounds(glyphs);
        if (b.Height <= 0) return;
        double scale = h / b.Height;
        if (b.Width * scale > maxH) scale = maxH / b.Width;
        // Rotate 90° CCW: text reads bottom-to-top along the left edge.
        var placed = glyphs.Select(p => p.Transform(q => new Pt(x + h - (q.Y - b.MinY) * scale, y + (q.X - b.MinX) * scale))).ToList();
        VectorGenerator.GenerateLines(w, placed, o, m);
    }

    /// <summary>Strips with different line intervals at fixed power/speed – reveals the effective spot size.</summary>
    public static void LineIntervalStrips(GcodeWriter w, double x, double y, double power, double speed, MachineConfig m, double[]? intervals = null)
    {
        intervals ??= new[] { 0.05, 0.06, 0.08, 0.10, 0.12, 0.15 };
        for (int i = 0; i < intervals.Length; i++)
        {
            double y0 = y + i * 6;
            var sq = new Polyline(new[] { new Pt(x, y0), new Pt(x + 20, y0), new Pt(x + 20, y0 + 4), new Pt(x, y0 + 4) }, true);
            w.Comment($"interval {intervals[i]:0.###} mm");
            VectorGenerator.GenerateFill(w, new[] { sq }, new VectorOptions { SpeedMmMin = speed, PowerPercent = power, LineIntervalMm = intervals[i] }, m);
        }
    }

    /// <summary>Vertical bars engraved bidirectionally with different scan offsets – pick the sharpest edge.</summary>
    public static void ScanOffsetBars(GcodeWriter w, double x, double y, double power, double speed, MachineConfig m, double[]? offsets = null)
    {
        offsets ??= new[] { 0.0, 0.05, 0.10, 0.15, 0.20 };
        for (int i = 0; i < offsets.Length; i++)
        {
            double y0 = y + i * 7;
            w.Comment($"scan offset {offsets[i]:0.##} mm");
            const int rows = 50; // 5 mm tall at 0.1 mm; integer counter avoids floating-point drift in the row count
            for (int n = 0; n < rows; n++)
            {
                bool fwd = n % 2 == 0;
                double yy = y0 + n * 0.1;
                double sh = fwd ? 0 : offsets[i];
                double a = fwd ? x : x + 30, b = fwd ? x + 30 : x;
                w.Rapid(a + (fwd ? -1.5 : 1.5) + sh, yy);
                // Three bars per row at x+[0,4], x+[10,14], x+[20,24]. Backward rows burn the SAME bars in reverse
                // (24→20, 14→10, 4→0) so their edges line up with the forward rows when the scan offset is right.
                for (int k = 0; k < 3; k++)
                {
                    double bx0 = fwd ? x + k * 10 : x + (2 - k) * 10 + 4;
                    double bx1 = fwd ? bx0 + 4 : bx0 - 4;
                    w.Feed(bx0 + sh, yy, 0, speed);
                    w.Feed(bx1 + sh, yy, m.MaxS * power / 100, speed);
                }
                w.Feed(b + (fwd ? 1.5 : -1.5) + sh, yy, 0, speed);
            }
        }
    }
}
