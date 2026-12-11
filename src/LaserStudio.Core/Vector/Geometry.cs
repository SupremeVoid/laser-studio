using LaserStudio.Core.Gcode;

namespace LaserStudio.Core.Vector;

public sealed class Polyline
{
    public List<Pt> Points { get; } = new();
    public bool Closed { get; set; }

    public Polyline() { }
    public Polyline(IEnumerable<Pt> pts, bool closed) { Points.AddRange(pts); Closed = closed; }

    public Polyline Transform(Func<Pt, Pt> f) => new(Points.Select(f), Closed);
    public Polyline Reversed() { var p = new Polyline(Points.AsEnumerable().Reverse(), Closed); return p; }
}

public readonly record struct Rect(double MinX, double MinY, double MaxX, double MaxY)
{
    public double Width => MaxX - MinX;
    public double Height => MaxY - MinY;
    public static readonly Rect Empty = new(0, 0, 0, 0);
}

/// <summary>2D affine matrix [a c e; b d f; 0 0 1] (SVG convention).</summary>
public readonly record struct Affine(double A, double B, double C, double D, double E, double F)
{
    public static readonly Affine Identity = new(1, 0, 0, 1, 0, 0);
    public Pt Apply(Pt p) => new(A * p.X + C * p.Y + E, B * p.X + D * p.Y + F);
    /// <summary>this · other (other applied first).</summary>
    public Affine Multiply(Affine o) => new(
        A * o.A + C * o.B, B * o.A + D * o.B,
        A * o.C + C * o.D, B * o.C + D * o.D,
        A * o.E + C * o.F + E, B * o.E + D * o.F + F);
    public static Affine Translate(double x, double y) => new(1, 0, 0, 1, x, y);
    public static Affine Scale(double sx, double sy) => new(sx, 0, 0, sy, 0, 0);
    public static Affine Rotate(double deg)
    {
        double r = deg * Math.PI / 180, c = Math.Cos(r), s = Math.Sin(r);
        return new(c, s, -s, c, 0, 0);
    }
    /// <summary>Largest scale factor (for tolerance scaling).</summary>
    public double MaxScale => Math.Max(Math.Sqrt(A * A + B * B), Math.Sqrt(C * C + D * D));
}

public static class GeometryOps
{
    public static Rect Bounds(IEnumerable<Polyline> polys)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var p in polys)
            foreach (var q in p.Points)
            {
                if (q.X < minX) minX = q.X;
                if (q.Y < minY) minY = q.Y;
                if (q.X > maxX) maxX = q.X;
                if (q.Y > maxY) maxY = q.Y;
            }
        return minX == double.MaxValue ? Rect.Empty : new Rect(minX, minY, maxX, maxY);
    }

    /// <summary>Scales/translates polylines from their bounds into the target rectangle (mm).</summary>
    public static List<Polyline> Fit(IReadOnlyList<Polyline> polys, Rect target, bool mirrorX = false, bool mirrorY = false)
        => Fit(polys, Bounds(polys), target, mirrorX, mirrorY);

    /// <summary>
    /// Scales/translates polylines from an explicit <paramref name="source"/> rectangle (e.g. a parametric shape's
    /// own box, which its outline need not touch) into the target rectangle (mm).
    /// </summary>
    public static List<Polyline> Fit(IReadOnlyList<Polyline> polys, Rect source, Rect target, bool mirrorX = false, bool mirrorY = false)
    {
        var b = source;
        double sx = b.Width > 1e-9 ? target.Width / b.Width : 1;
        double sy = b.Height > 1e-9 ? target.Height / b.Height : 1;
        return polys.Select(p => p.Transform(q =>
        {
            double u = (q.X - b.MinX) * sx, v = (q.Y - b.MinY) * sy;
            if (mirrorX) u = target.Width - u;
            if (mirrorY) v = target.Height - v;
            return new Pt(target.MinX + u, target.MinY + v);
        })).ToList();
    }

    /// <summary>Rotates a point counter-clockwise (Y up) by <paramref name="angleDeg"/> about <paramref name="center"/>.</summary>
    public static Pt Rotate(Pt p, double angleDeg, Pt center)
    {
        double r = angleDeg * Math.PI / 180, c = Math.Cos(r), s = Math.Sin(r);
        double dx = p.X - center.X, dy = p.Y - center.Y;
        return new Pt(center.X + c * dx - s * dy, center.Y + s * dx + c * dy);
    }

    /// <summary>
    /// Rotates polylines counter-clockwise (Y up) by <paramref name="angleDeg"/> about <paramref name="center"/>.
    /// A zero rotation (mod 360) returns unchanged copies, so the coordinates stay bit-identical.
    /// </summary>
    public static List<Polyline> Rotate(IEnumerable<Polyline> polys, double angleDeg, Pt center)
    {
        if (NormalizeDeg(angleDeg) == 0) return polys.Select(p => new Polyline(p.Points, p.Closed)).ToList();
        double r = angleDeg * Math.PI / 180, c = Math.Cos(r), s = Math.Sin(r);
        return polys.Select(p => p.Transform(q =>
        {
            double dx = q.X - center.X, dy = q.Y - center.Y;
            return new Pt(center.X + c * dx - s * dy, center.Y + s * dx + c * dy);
        })).ToList();
    }

    /// <summary>Axis-aligned bounding box of rectangle <paramref name="r"/> rotated CCW by <paramref name="angleDeg"/> about its centre.</summary>
    public static Rect RotatedBounds(Rect r, double angleDeg)
    {
        if (NormalizeDeg(angleDeg) == 0) return r;
        double rad = angleDeg * Math.PI / 180, c = Math.Abs(Math.Cos(rad)), s = Math.Abs(Math.Sin(rad));
        double hw = (r.Width * c + r.Height * s) / 2, hh = (r.Width * s + r.Height * c) / 2;
        double cx = (r.MinX + r.MaxX) / 2, cy = (r.MinY + r.MaxY) / 2;
        return new Rect(cx - hw, cy - hh, cx + hw, cy + hh);
    }

    /// <summary>Angle in [0, 360); values within 1e-9 of a full turn (and NaN/∞) become 0.</summary>
    public static double NormalizeDeg(double deg) => Imaging.GrayImage.NormalizeDeg(deg);

    /// <summary>Removes near-duplicate points and simplifies with Ramer–Douglas–Peucker.</summary>
    public static Polyline Simplify(Polyline p, double tol)
    {
        var pts = new List<Pt>();
        foreach (var q in p.Points)
            if (pts.Count == 0 || Pt.Dist(pts[^1], q) > 1e-4) pts.Add(q);
        if (pts.Count < 3 || tol <= 0) return new Polyline(pts, p.Closed);
        var keep = new bool[pts.Count];
        keep[0] = keep[^1] = true;
        var stack = new Stack<(int, int)>();
        stack.Push((0, pts.Count - 1));
        while (stack.Count > 0)
        {
            var (a, b) = stack.Pop();
            double maxD = 0; int idx = -1;
            for (int i = a + 1; i < b; i++)
            {
                double d = SegDist(pts[i], pts[a], pts[b]);
                if (d > maxD) { maxD = d; idx = i; }
            }
            if (idx >= 0 && maxD > tol) { keep[idx] = true; stack.Push((a, idx)); stack.Push((idx, b)); }
        }
        return new Polyline(pts.Where((_, i) => keep[i]), p.Closed);
    }

    private static double SegDist(Pt p, Pt a, Pt b)
    {
        var ab = b - a;
        double l2 = ab.X * ab.X + ab.Y * ab.Y;
        if (l2 < 1e-18) return Pt.Dist(p, a);
        double t = Math.Clamp(((p.X - a.X) * ab.X + (p.Y - a.Y) * ab.Y) / l2, 0, 1);
        return Pt.Dist(p, a + ab * t);
    }

    /// <summary>Nearest-neighbour ordering; open paths may be reversed, closed paths rotated to the nearest vertex.</summary>
    public static List<Polyline> OrderNearest(IReadOnlyList<Polyline> polys, Pt start)
    {
        var remaining = polys.Where(p => p.Points.Count > 0).ToList();
        var result = new List<Polyline>(remaining.Count);
        var cur = start;
        while (remaining.Count > 0)
        {
            int best = -1; double bestD = double.MaxValue; bool rev = false; int rot = 0;
            for (int i = 0; i < remaining.Count; i++)
            {
                var p = remaining[i];
                if (p.Closed)
                {
                    for (int k = 0; k < p.Points.Count; k++)
                    {
                        double d = Pt.Dist(cur, p.Points[k]);
                        if (d < bestD) { bestD = d; best = i; rev = false; rot = k; }
                    }
                }
                else
                {
                    double d0 = Pt.Dist(cur, p.Points[0]), d1 = Pt.Dist(cur, p.Points[^1]);
                    if (d0 < bestD) { bestD = d0; best = i; rev = false; rot = 0; }
                    if (d1 < bestD) { bestD = d1; best = i; rev = true; rot = 0; }
                }
            }
            var chosen = remaining[best];
            remaining.RemoveAt(best);
            Polyline o;
            if (chosen.Closed && rot > 0)
                o = new Polyline(chosen.Points.Skip(rot).Concat(chosen.Points.Take(rot)), true);
            else o = rev ? chosen.Reversed() : chosen;
            result.Add(o);
            cur = o.Closed ? o.Points[0] : o.Points[^1];
        }
        return result;
    }

    /// <summary>
    /// Even-odd hatch fill of closed polylines. Returns scan segments in serpentine order.
    /// </summary>
    /// <summary>Smallest line interval / hatch spacing (mm) the generators accept (profiles allow 0.03 mm and up).</summary>
    public const double MinLineIntervalMm = 0.01;
    /// <summary>Most passes the generators run (profiles allow 1–50).</summary>
    public const int MaxPasses = 50;

    /// <summary>Line interval clamped to ≥ <see cref="MinLineIntervalMm"/> (non-finite → the minimum).</summary>
    public static double SafeLineInterval(double v) => double.IsFinite(v) ? Math.Max(MinLineIntervalMm, v) : MinLineIntervalMm;

    /// <summary>Pass count clamped to 1–<see cref="MaxPasses"/>.</summary>
    public static int SafePasses(int passes) => Math.Clamp(passes, 1, MaxPasses);

    public static List<(Pt A, Pt B)> Hatch(IReadOnlyList<Polyline> polys, double spacing, double angleDeg)
    {
        var closed = polys.Where(p => p.Points.Count >= 3).ToList();
        var segs = new List<(Pt, Pt)>();
        if (closed.Count == 0 || !(spacing > 0)) return segs;
        // Defence in depth: profiles are validated before generation, but never run billions of scan lines.
        spacing = SafeLineInterval(spacing);
        var rot = Affine.Rotate(-angleDeg);
        var back = Affine.Rotate(angleDeg);
        var edges = new List<(Pt A, Pt B)>();
        foreach (var p in closed)
        {
            var pts = p.Points.Select(rot.Apply).ToList();
            for (int i = 0; i < pts.Count; i++)
            {
                var a = pts[i];
                var b = pts[(i + 1) % pts.Count];
                if (Math.Abs(a.Y - b.Y) > 1e-12) edges.Add((a, b));
            }
        }
        if (edges.Count == 0) return segs;
        double minY = edges.Min(e => Math.Min(e.A.Y, e.B.Y));
        double maxY = edges.Max(e => Math.Max(e.A.Y, e.B.Y));
        int lines = (int)Math.Floor((maxY - minY) / spacing);
        if (lines > 200_000) throw new InvalidOperationException("Hatch too dense.");
        bool ltr = true;
        var xs = new List<double>();
        for (int k = 0; k <= lines; k++)
        {
            double y = minY + spacing / 2 + k * spacing;
            if (y > maxY) break;
            xs.Clear();
            foreach (var (a, b) in edges)
            {
                // Half-open rule [ymin, ymax) avoids double-counting shared vertices.
                double y0 = Math.Min(a.Y, b.Y), y1 = Math.Max(a.Y, b.Y);
                if (y < y0 || y >= y1) continue;
                double t = (y - a.Y) / (b.Y - a.Y);
                xs.Add(a.X + t * (b.X - a.X));
            }
            if (xs.Count < 2) continue;
            xs.Sort();
            var rowSegs = new List<(Pt, Pt)>();
            for (int i = 0; i + 1 < xs.Count; i += 2)
                if (xs[i + 1] - xs[i] > 1e-6) rowSegs.Add((new Pt(xs[i], y), new Pt(xs[i + 1], y)));
            if (rowSegs.Count == 0) continue;
            if (!ltr) { rowSegs.Reverse(); rowSegs = rowSegs.Select(s => (s.Item2, s.Item1)).ToList(); }
            foreach (var (a, b) in rowSegs) segs.Add((back.Apply(a), back.Apply(b)));
            ltr = !ltr;
        }
        return segs;
    }
}
