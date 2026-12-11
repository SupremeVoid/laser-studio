using LaserStudio.Core.Machine;
using LaserStudio.Core.Vector;

namespace LaserStudio.Core.Gcode;

public sealed class VectorOptions
{
    public double SpeedMmMin { get; set; } = 400;
    public double PowerPercent { get; set; } = 80;
    public int Passes { get; set; } = 1;
    public double LineIntervalMm { get; set; } = 0.1;
    public double HatchAngleDeg { get; set; }
    public bool CrossHatch { get; set; }
    /// <summary>Gaps between hatch segments shorter than this are bridged with G1 S0 instead of G0 (only when the head position is known).</summary>
    public double BridgeGapMm { get; set; } = 1.0;
}

/// <summary>Outline (Line) and hatch (Fill) G-code from polylines in work coordinates (mm).</summary>
public static class VectorGenerator
{
    public static void GenerateLines(GcodeWriter w, IReadOnlyList<Polyline> polys, VectorOptions o, MachineConfig m)
    {
        double feed = Math.Min(o.SpeedMmMin, m.MaxFeed);
        double s = m.MaxS * o.PowerPercent / 100.0;
        var ordered = GeometryOps.OrderNearest(polys, w.Position);
        for (int pass = 0; pass < GeometryOps.SafePasses(o.Passes); pass++)
        {
            w.Comment($"Line pass {pass + 1}/{o.Passes}, {ordered.Count} paths");
            foreach (var p in ordered)
            {
                if (p.Points.Count < 2) continue;
                w.Rapid(p.Points[0].X, p.Points[0].Y);
                for (int i = 1; i < p.Points.Count; i++) w.Feed(p.Points[i].X, p.Points[i].Y, s, feed);
                if (p.Closed) w.Feed(p.Points[0].X, p.Points[0].Y, s, feed);
            }
        }
    }

    public static void GenerateFill(GcodeWriter w, IReadOnlyList<Polyline> polys, VectorOptions o, MachineConfig m)
    {
        double feed = Math.Min(o.SpeedMmMin, m.MaxFeed);
        double s = m.MaxS * o.PowerPercent / 100.0;
        var closed = polys.Where(p => p.Closed && p.Points.Count >= 3).ToList();
        var open = polys.Where(p => !p.Closed || p.Points.Count < 3).ToList();
        var angles = o.CrossHatch ? new[] { o.HatchAngleDeg, o.HatchAngleDeg + 90 } : new[] { o.HatchAngleDeg };
        for (int pass = 0; pass < GeometryOps.SafePasses(o.Passes); pass++)
        {
            foreach (var ang in angles)
            {
                var segs = GeometryOps.Hatch(closed, o.LineIntervalMm, ang);
                w.Comment($"Fill pass {pass + 1}/{o.Passes} angle {ang:0}° {segs.Count} segments");
                foreach (var (a, b) in segs)
                {
                    // Only bridge with a slow G1 S0 when the head position is actually known; otherwise the
                    // move would start from wherever the head really is, so always use a rapid.
                    double gap = w.KnownPosition is { } cur ? Pt.Dist(cur, a) : double.PositiveInfinity;
                    if (gap <= o.BridgeGapMm && gap > 0) w.Feed(a.X, a.Y, 0, feed);
                    else w.Rapid(a.X, a.Y);
                    w.Feed(b.X, b.Y, s, feed);
                }
            }
        }
        // Open paths cannot be filled; trace them so nothing silently disappears.
        if (open.Count > 0) GenerateLines(w, open, o, m);
    }
}
