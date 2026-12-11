using LaserStudio.Core.Imaging;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Vector;

namespace LaserStudio.Core.Gcode;

public sealed class RasterOptions
{
    /// <summary>Lower-left corner of the image in work coordinates (mm).</summary>
    public double X { get; set; }
    public double Y { get; set; }
    public double WidthMm { get; set; } = 30;
    public double HeightMm { get; set; } = 30;
    public double LineIntervalMm { get; set; } = 0.1;
    public double SpeedMmMin { get; set; } = 500;
    public double PowerMinPercent { get; set; }
    public double PowerMaxPercent { get; set; } = 80;
    public int Passes { get; set; } = 1;
    public bool Bidirectional { get; set; } = true;
    /// <summary>Negative = automatic.</summary>
    public double OverscanMm { get; set; } = -1;
    public double ScanOffsetMm { get; set; }
    public ImageMode Mode { get; set; } = ImageMode.JarvisJudiceNinke;
    public ImageAdjustments Adjust { get; set; } = new();
    /// <summary>Gaps of S0 longer than this are crossed with G0 instead of G1 S0.</summary>
    public double RapidGapMm { get; set; } = 5;
    /// <summary>Grayscale power is quantised to steps of this many S units (reduces G-code size).</summary>
    public int PowerQuantum { get; set; } = 5;
    /// <summary>Overscan is clamped so the head never leaves [MinTravelX, MaxTravelX] (job coordinates).</summary>
    public double ClampMinX { get; set; } = 0;
    public double ClampMaxX { get; set; } = 55;
}

/// <summary>Turns a grayscale image into line-by-line raster G-code (M4 dynamic power, overscan, bidirectional).</summary>
public static class RasterGenerator
{
    /// <summary>Overscan needed to reach full speed: v²/2a with 20 % margin + 0.5 mm.</summary>
    public static double AutoOverscan(double speedMmMin, MachineConfig m)
    {
        double v = Math.Min(speedMmMin, m.MaxRateX) / 60.0;
        return v * v / (2 * Math.Max(1, m.AccelX)) * 1.2 + 0.5;
    }

    /// <summary>Prepares the per-pixel output levels (0..1) at the burn resolution. Exposed for previews.</summary>
    public static (float[] Levels, int Cols, int Rows) Prepare(GrayImage src, RasterOptions o)
    {
        // Defence in depth (profiles are validated before generation): never divide by an absurd interval.
        double interval = GeometryOps.SafeLineInterval(o.LineIntervalMm);
        double colsD = Math.Round(o.WidthMm / interval), rowsD = Math.Round(o.HeightMm / interval);
        if (!(colsD * rowsD <= 40_000_000)) throw new InvalidOperationException("Image too large for the selected line interval.");
        int cols = Math.Max(1, (int)colsD);
        int rows = Math.Max(1, (int)rowsD);
        if ((long)cols * rows > 40_000_000) throw new InvalidOperationException("Image too large for the selected line interval.");
        var img = src.Resample(cols, rows);
        var dark = ImageProcessing.ToDarkness(img, o.Adjust);
        var levels = ImageProcessing.Render(dark, cols, rows, o.Mode, o.Adjust);
        return (levels, cols, rows);
    }

    public static void Generate(GcodeWriter w, GrayImage src, RasterOptions o, MachineConfig m)
    {
        var (levels, cols, rows) = Prepare(src, o);
        double px = o.WidthMm / cols;   // pixel width in mm
        double py = o.HeightMm / rows;  // row pitch in mm
        double feed = Math.Min(o.SpeedMmMin, m.MaxFeed);
        double over = o.OverscanMm >= 0 ? o.OverscanMm : AutoOverscan(feed, m);
        double sMin = m.MaxS * o.PowerMinPercent / 100.0;
        double sMax = m.MaxS * o.PowerMaxPercent / 100.0;
        bool gray = o.Mode == ImageMode.Grayscale;
        int q = Math.Max(1, o.PowerQuantum);

        int Power(float level)
        {
            if (level <= 0.001f) return 0;
            if (!gray) return (int)Math.Round(sMax);
            double s = sMin + level * (sMax - sMin);
            return (int)Math.Clamp(Math.Round(s / q) * q, 0, sMax);
        }

        var powers = new int[cols];
        for (int pass = 0; pass < GeometryOps.SafePasses(o.Passes); pass++)
        {
            w.Comment($"Raster pass {pass + 1}/{o.Passes} {cols}x{rows}px @ {o.LineIntervalMm:0.###} mm");
            bool forward = true;
            for (int r = 0; r < rows; r++)
            {
                int first = -1, last = -1;
                for (int c = 0; c < cols; c++)
                {
                    powers[c] = Power(levels[r * cols + c]);
                    if (powers[c] > 0) { if (first < 0) first = c; last = c; }
                }
                if (first < 0) continue; // blank row: skip, keep direction

                double y = o.Y + (rows - 1 - r + 0.5) * py;
                double shift = (!forward && o.Bidirectional) ? o.ScanOffsetMm : 0;

                // Build runs of equal power between first..last.
                var runs = new List<(double X0, double X1, int S)>();
                int cs = first;
                for (int c = first + 1; c <= last + 1; c++)
                {
                    if (c == last + 1 || powers[c] != powers[cs])
                    {
                        runs.Add((o.X + cs * px + shift, o.X + c * px + shift, powers[cs]));
                        cs = c;
                    }
                }

                if (forward)
                {
                    double startX = Math.Max(o.ClampMinX, runs[0].X0 - over);
                    double endX = Math.Min(o.ClampMaxX, runs[^1].X1 + over);
                    w.Rapid(startX, y);
                    w.Feed(runs[0].X0, y, 0, feed);
                    foreach (var run in runs) EmitRun(w, run.X0, run.X1, run.S, y, feed, o.RapidGapMm, over, true);
                    w.Feed(endX, y, 0, feed);
                }
                else
                {
                    double startX = Math.Min(o.ClampMaxX, runs[^1].X1 + over);
                    double endX = Math.Max(o.ClampMinX, runs[0].X0 - over);
                    w.Rapid(startX, y);
                    w.Feed(runs[^1].X1, y, 0, feed);
                    for (int k = runs.Count - 1; k >= 0; k--) EmitRun(w, runs[k].X1, runs[k].X0, runs[k].S, y, feed, o.RapidGapMm, over, false);
                    w.Feed(endX, y, 0, feed);
                }
                if (o.Bidirectional) forward = !forward;
            }
        }
    }

    private static void EmitRun(GcodeWriter w, double from, double to, int s, double y, double feed, double rapidGap, double over, bool fwd)
    {
        // Long blank gaps are crossed with G0 (laser guaranteed off), stopping one overscan short so the
        // head is back at full speed when the next burn starts.
        if (s == 0 && Math.Abs(to - from) > rapidGap + 2 * over)
        {
            double pre = fwd ? to - over : to + over;
            w.Rapid(pre, y);
            w.Feed(to, y, 0, feed);
            return;
        }
        w.Feed(to, y, s, feed);
    }
}
