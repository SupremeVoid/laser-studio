using LaserStudio.Core.Gcode;
using LaserStudio.Core.Vector;

namespace LaserStudio.Core.Project;

/// <summary>Result of checking a job's burns against the placed material.</summary>
public sealed class MaterialReport
{
    /// <summary>Copy of the material that was checked.</summary>
    public required MaterialPiece Material { get; init; }
    /// <summary>
    /// Burn segments, or the portions of them, outside the usable area (material shape shrunk by
    /// <see cref="MaterialPiece.EdgeMarginMm"/>). Same coordinate frame as the material (see
    /// <see cref="MaterialCheck.Analyze"/>). Line/feed/power are copied from the original segment.
    /// </summary>
    public required IReadOnlyList<MotionSegment> OutsideSegments { get; init; }
    /// <summary>Largest distance (mm) a burn reaches beyond the usable area (edge minus margin). 0 = all inside.</summary>
    public double MaxOvershootMm { get; init; }
    /// <summary>Largest distance (mm) a burn reaches beyond the physical material edge (margin ignored).</summary>
    public double MaxBeyondEdgeMm { get; init; }
    /// <summary>Total burn length (mm) outside the usable area.</summary>
    public double OutsideBurnLengthMm { get; init; }
    /// <summary>Total burn length (mm) beyond the physical material edge.</summary>
    public double BeyondEdgeBurnLengthMm { get; init; }
    /// <summary>Total burn length (mm) on the physical material (margin ignored).</summary>
    public double OnMaterialBurnLengthMm { get; init; }
    public double TotalBurnLengthMm { get; init; }
    /// <summary>Bounding box of all outside burns, null when there are none.</summary>
    public Rect? OutsideBounds { get; init; }
    /// <summary>The usable area has zero size (material smaller than twice its edge margin).</summary>
    public bool UsableAreaEmpty { get; init; }

    public bool HasBurn => TotalBurnLengthMm > MaterialCheck.LengthEps;
    public bool HasOutside => OutsideBurnLengthMm > MaterialCheck.LengthEps;
    public bool LeavesMaterial => BeyondEdgeBurnLengthMm > MaterialCheck.LengthEps;
    /// <summary>False when the job burns but not a single millimetre of it lands on the material.</summary>
    public bool TouchesMaterial => OnMaterialBurnLengthMm > MaterialCheck.LengthEps;
}

/// <summary>
/// Checks where a job burns relative to the material the user placed on the bed. The machine cannot detect the
/// material, so this is the only thing standing between a misplaced job and burning the bed or the honeycomb.
/// </summary>
public static class MaterialCheck
{
    internal const double LengthEps = 1e-6;
    private const double BoundaryEps = 1e-9;

    /// <param name="analysis">Analysis of the REAL program (not the dry run). Segments are in work coordinates.</param>
    /// <param name="material">The placed material, in MACHINE (bed) coordinates (the <see cref="MaterialPiece"/> contract).</param>
    /// <param name="workOffset">
    /// The work offset (WCO) the program runs with: segment points are converted with machine = work +
    /// <paramref name="workOffset"/>, and the report is in machine coordinates. Null = zero offset (work = machine).
    /// </param>
    public static MaterialReport Analyze(JobAnalysis analysis, MaterialPiece material, Pt? workOffset = null)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(material);
        var off = workOffset ?? default;
        double margin = Math.Max(0, double.IsFinite(material.EdgeMarginMm) ? material.EdgeMarginMm : 0);
        var physical = Region.From(material, 0);
        var usable = Usable.From(material, margin, physical);

        var outside = new List<MotionSegment>();
        double total = 0, onMat = 0, beyondLen = 0, outLen = 0, maxBeyond = 0, maxOver = 0;
        double bminX = double.MaxValue, bminY = double.MaxValue, bmaxX = double.MinValue, bmaxY = double.MinValue;

        foreach (var s0 in analysis.Segments)
        {
            if (!s0.Burns) continue;
            var a = s0.From + off;
            var b = s0.To + off;
            var s = s0 with { From = a, To = b };
            double len = s.Length;
            total += len;

            // Physical edge.
            var (p0, p1, pIn) = physical.Clip(a, b);
            double inLen = pIn ? (p1 - p0) * len : 0;
            onMat += inLen;
            if (len - inLen > LengthEps)
            {
                beyondLen += len - inLen;
                maxBeyond = Math.Max(maxBeyond, Math.Max(physical.Distance(a), physical.Distance(b)));
            }

            // Usable area (edge minus margin).
            var (u0, u1, uIn) = usable.Clip(a, b);
            double uLen = uIn ? (u1 - u0) * len : 0;
            if (len - uLen <= LengthEps) continue;
            outLen += len - uLen;
            maxOver = Math.Max(maxOver, Math.Max(usable.Distance(a), usable.Distance(b)));
            void AddPiece(double t0, double t1)
            {
                if ((t1 - t0) * len <= LengthEps) return;
                var pa = Lerp(a, b, t0);
                var pb = Lerp(a, b, t1);
                outside.Add(s with { From = pa, To = pb });
                foreach (var p in new[] { pa, pb })
                {
                    bminX = Math.Min(bminX, p.X); bminY = Math.Min(bminY, p.Y);
                    bmaxX = Math.Max(bmaxX, p.X); bmaxY = Math.Max(bmaxY, p.Y);
                }
            }
            if (!uIn) AddPiece(0, 1);
            else { AddPiece(0, u0); AddPiece(u1, 1); }
        }

        return new MaterialReport
        {
            Material = material.Clone(),
            OutsideSegments = outside,
            MaxOvershootMm = maxOver,
            MaxBeyondEdgeMm = maxBeyond,
            OutsideBurnLengthMm = outLen,
            BeyondEdgeBurnLengthMm = beyondLen,
            OnMaterialBurnLengthMm = onMat,
            TotalBurnLengthMm = total,
            OutsideBounds = outside.Count > 0 ? new Rect(bminX, bminY, bmaxX, bmaxY) : null,
            UsableAreaEmpty = usable.Empty,
        };
    }

    /// <summary>
    /// Adds the material findings to a validation report: Error when burns miss the material entirely, a prominent
    /// Warning when burns leave the material or enter the edge margin.
    /// </summary>
    public static void AddIssues(ValidationReport report, MaterialReport mr)
    {
        // Material findings go to the top of the list so they are the first thing the user reads.
        var r = new ValidationReport();
        Collect(r, mr);
        report.Issues.InsertRange(0, r.Issues);
    }

    private static void Collect(ValidationReport report, MaterialReport mr)
    {
        if (mr.UsableAreaEmpty)
            report.Warn($"The material ({mr.Material.Width:0.#}×{mr.Material.Height:0.#} mm) is smaller than twice its {mr.Material.EdgeMarginMm:0.#} mm edge margin – no usable area left.");
        if (!mr.HasBurn) return;
        if (!mr.TouchesMaterial)
        {
            report.Error($"The job does not touch the material at all – every burn is off the placed material (up to {mr.MaxBeyondEdgeMm:0.0} mm away). Check the material placement and the work origin.");
            return;
        }
        if (mr.LeavesMaterial)
            report.Warn($"Engraving leaves the material by up to {mr.MaxBeyondEdgeMm:0.0} mm ({mr.BeyondEdgeBurnLengthMm:0.0} mm of burn outside) – check placement.");
        else if (mr.HasOutside)
            report.Warn($"Engraving enters the {mr.Material.EdgeMarginMm:0.0#} mm edge margin by up to {mr.MaxOvershootMm:0.0#} mm ({mr.OutsideBurnLengthMm:0.0} mm of burn) – check placement.");
    }

    private static Pt Lerp(Pt a, Pt b, double t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    /// <summary>
    /// Outline of the usable area (material edge moved inwards by the edge margin) as a closed polygon, in the
    /// material's coordinates, for drawing. Rectangle: the shrunk rectangle. Ellipse: the true inner offset curve (an
    /// elongated ellipse's inner offset is NOT an ellipse with half-axes reduced by the margin). Empty when no usable
    /// area is left.
    /// </summary>
    public static List<Pt> UsableOutline(MaterialPiece material, int samples = 360)
    {
        ArgumentNullException.ThrowIfNull(material);
        double margin = Math.Max(0, double.IsFinite(material.EdgeMarginMm) ? material.EdgeMarginMm : 0);
        var physical = Region.From(material, 0);
        var inner = Region.From(material, margin);
        var o = new List<Pt>();
        if (inner.Empty) return o;
        if (!physical.Ellipse)
        {
            o.Add(new Pt(inner.Cx - inner.Ax, inner.Cy - inner.Ay));
            o.Add(new Pt(inner.Cx + inner.Ax, inner.Cy - inner.Ay));
            o.Add(new Pt(inner.Cx + inner.Ax, inner.Cy + inner.Ay));
            o.Add(new Pt(inner.Cx - inner.Ax, inner.Cy + inner.Ay));
            return o;
        }
        samples = Math.Clamp(samples, 16, 20000);
        double a = physical.Ax, b = physical.Ay;
        for (int i = 0; i < samples; i++)
        {
            double t = 2 * Math.PI * i / samples, c = Math.Cos(t), s = Math.Sin(t);
            // Inward normal of the ellipse at (a cos t, b sin t) is −(b cos t, a sin t)/N.
            double n = Math.Sqrt(b * b * c * c + a * a * s * s);
            if (n < 1e-12) continue;
            var p = new Pt(physical.Cx + c * (a - margin * b / n), physical.Cy + s * (b - margin * a / n));
            // Parts of the offset curve that fold over (swallowtails of an elongated ellipse) are closer than the
            // margin to the edge and are not part of the usable boundary.
            if (physical.InsideDistance(p) >= margin - 1e-6) o.Add(p);
        }
        return o.Count >= 3 ? o : new List<Pt>();
    }

    /// <summary>
    /// The usable area: the material shape moved inwards by the margin. Exact for rectangles and circles via a shrunk
    /// <see cref="Region"/>. For an elongated ellipse the inner offset is not an ellipse, so a point is usable when it is
    /// inside the material and at least the margin away from its edge (exact point–ellipse distance). The usable area of
    /// a convex shape is convex and the distance to the edge is concave inside it, so a segment's usable part is one
    /// interval, found by a maximum search plus bisection.
    /// </summary>
    private sealed class Usable
    {
        private readonly Region _shrunk;      // rectangle / circle / no margin: exact
        private readonly Region _physical;
        private readonly Region _quickInside; // ellipse fully inside the usable area (fast accept)
        private readonly double _margin;
        private readonly bool _exactEllipse;

        private Usable(Region shrunk, Region physical, Region quickInside, double margin, bool exactEllipse)
        {
            _shrunk = shrunk; _physical = physical; _quickInside = quickInside; _margin = margin; _exactEllipse = exactEllipse;
        }

        public bool Empty => _shrunk.Empty;

        public static Usable From(MaterialPiece m, double margin, Region physical)
        {
            var shrunk = Region.From(m, margin);
            bool exact = physical.Ellipse && margin > 0 && !shrunk.Empty && Math.Abs(physical.Ax - physical.Ay) > 1e-9;
            // Homothetic copy s·E with s = 1 − margin / minor half-axis stays exactly ≥ margin inside E everywhere
            // (support functions: h_E − h_sE = (1 − s)·h_E ≥ (1 − s)·minor).
            double minor = Math.Min(physical.Ax, physical.Ay);
            double s = minor > 0 ? Math.Max(0, 1 - margin / minor) : 0;
            var quick = new Region(true, physical.Cx, physical.Cy, physical.Ax * s * (1 - 1e-9), physical.Ay * s * (1 - 1e-9));
            return new Usable(shrunk, physical, quick, margin, exact);
        }

        private bool IsUsable(Pt p) => _physical.InsideDistance(p) >= _margin;

        public (double T0, double T1, bool Inside) Clip(Pt a, Pt b)
        {
            if (!_exactEllipse) return _shrunk.Clip(a, b);
            var (p0, p1, pIn) = _physical.Clip(a, b);
            if (!pIn) return (0, 0, false);
            var c0 = Lerp(a, b, p0);
            var c1 = Lerp(a, b, p1);
            if (_quickInside.Contains(c0) && _quickInside.Contains(c1)) return (p0, p1, true);
            double len = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
            double tol = len > 1e-12 ? Math.Min(1e-3, 1e-9 / len) : 1e-3; // ~1 nm along the segment
            double G(double t) => _physical.InsideDistance(Lerp(a, b, t)) - _margin;
            // Golden-section search for the maximum of the concave G on [p0, p1].
            double lo = p0, hi = p1;
            const double phi = 0.6180339887498949;
            double x1 = hi - phi * (hi - lo), x2 = lo + phi * (hi - lo), g1 = G(x1), g2 = G(x2);
            for (int i = 0; i < 200 && hi - lo > tol; i++)
            {
                if (g1 < g2) { lo = x1; x1 = x2; g1 = g2; x2 = lo + phi * (hi - lo); g2 = G(x2); }
                else { hi = x2; x2 = x1; g2 = g1; x1 = hi - phi * (hi - lo); g1 = G(x1); }
            }
            double tm = (lo + hi) / 2;
            if (G(tm) < 0)
            {
                // Check the clipped end points too (the maximum may sit there).
                if (G(p0) >= 0) tm = p0;
                else if (G(p1) >= 0) tm = p1;
                else return (0, 0, false);
            }
            double t0 = G(p0) >= 0 ? p0 : Root(G, p0, tm, tol);
            double t1 = G(p1) >= 0 ? p1 : Root(G, p1, tm, tol);
            return t1 > t0 ? (t0, t1, true) : (0, 0, false);
        }

        /// <summary>Bisection between an unusable <paramref name="bad"/> and a usable <paramref name="good"/> parameter; returns the usable side.</summary>
        private static double Root(Func<double, double> g, double bad, double good, double tol)
        {
            for (int i = 0; i < 200 && Math.Abs(good - bad) > tol; i++)
            {
                double mid = (bad + good) / 2;
                if (g(mid) >= 0) good = mid; else bad = mid;
            }
            return good;
        }

        /// <summary>Distance (mm) a point lies beyond the usable area (0 when usable).</summary>
        public double Distance(Pt p)
        {
            if (!_exactEllipse) return _shrunk.Distance(p);
            double outside = _physical.Distance(p);
            if (outside > 0) return outside + _margin;
            return Math.Max(0, _margin - _physical.InsideDistance(p));
        }
    }

    /// <summary>Axis-aligned rectangle or ellipse (centre + half axes).</summary>
    private readonly record struct Region(bool Ellipse, double Cx, double Cy, double Ax, double Ay)
    {
        public bool Empty => Ax <= 0 || Ay <= 0;

        public static Region From(MaterialPiece m, double margin)
        {
            double w = Math.Abs(m.Width), h = Math.Abs(m.Height);
            double x = Math.Min(m.X, m.X + m.Width), y = Math.Min(m.Y, m.Y + m.Height);
            return new Region(m.Shape == MaterialShape.Ellipse, x + w / 2, y + h / 2,
                Math.Max(0, w / 2 - margin), Math.Max(0, h / 2 - margin));
        }

        /// <summary>Parameter interval [t0, t1] of segment a→b inside the region; inside=false when empty.</summary>
        public (double T0, double T1, bool Inside) Clip(Pt a, Pt b)
        {
            if (Empty) return (0, 0, false);
            if (!Ellipse)
            {
                double t0 = 0, t1 = 1;
                double dx = b.X - a.X, dy = b.Y - a.Y;
                if (!ClipAxis(-dx, a.X - (Cx - Ax - BoundaryEps), ref t0, ref t1)) return (0, 0, false);
                if (!ClipAxis(dx, (Cx + Ax + BoundaryEps) - a.X, ref t0, ref t1)) return (0, 0, false);
                if (!ClipAxis(-dy, a.Y - (Cy - Ay - BoundaryEps), ref t0, ref t1)) return (0, 0, false);
                if (!ClipAxis(dy, (Cy + Ay + BoundaryEps) - a.Y, ref t0, ref t1)) return (0, 0, false);
                return t1 > t0 ? (t0, t1, true) : (0, 0, false);
            }
            else
            {
                double ax = Ax + BoundaryEps, ay = Ay + BoundaryEps;
                double px = (a.X - Cx) / ax, py = (a.Y - Cy) / ay;
                double dx = (b.X - a.X) / ax, dy = (b.Y - a.Y) / ay;
                double A = dx * dx + dy * dy, B = 2 * (px * dx + py * dy), C = px * px + py * py - 1;
                if (A < 1e-18) return C <= 0 ? (0, 1, true) : (0, 0, false);
                double disc = B * B - 4 * A * C;
                if (disc <= 0) return (0, 0, false);
                double sq = Math.Sqrt(disc);
                double r0 = (-B - sq) / (2 * A), r1 = (-B + sq) / (2 * A);
                double t0 = Math.Max(0, r0), t1 = Math.Min(1, r1);
                return t1 > t0 ? (t0, t1, true) : (0, 0, false);
            }
        }

        private static bool ClipAxis(double p, double q, ref double t0, ref double t1)
        {
            if (Math.Abs(p) < 1e-15) return q >= 0;
            double r = q / p;
            if (p < 0) { if (r > t1) return false; if (r > t0) t0 = r; }
            else { if (r < t0) return false; if (r < t1) t1 = r; }
            return true;
        }

        public bool Contains(Pt p)
        {
            if (Empty) return false;
            double x = p.X - Cx, y = p.Y - Cy;
            if (!Ellipse) return Math.Abs(x) <= Ax && Math.Abs(y) <= Ay;
            return (x / Ax) * (x / Ax) + (y / Ay) * (y / Ay) <= 1;
        }

        /// <summary>Distance (mm) from a point INSIDE the region to its edge; 0 on or outside the edge.</summary>
        public double InsideDistance(Pt p)
        {
            if (Empty || !Contains(p)) return 0;
            double x = Math.Abs(p.X - Cx), y = Math.Abs(p.Y - Cy);
            if (!Ellipse) return Math.Min(Ax - x, Ay - y);
            // Eberly's routine is valid for points inside the ellipse as well.
            return Ax >= Ay ? DistanceEllipse(Ax, Ay, x, y) : DistanceEllipse(Ay, Ax, y, x);
        }

        /// <summary>Distance (mm) from p to the region (0 inside).</summary>
        public double Distance(Pt p)
        {
            double x = Math.Abs(p.X - Cx), y = Math.Abs(p.Y - Cy);
            if (!Ellipse || Empty)
            {
                double ex = Math.Max(0, x - Ax), ey = Math.Max(0, y - Ay);
                return Math.Sqrt(ex * ex + ey * ey);
            }
            if ((x / Ax) * (x / Ax) + (y / Ay) * (y / Ay) <= 1) return 0;
            return Ax >= Ay ? DistanceEllipse(Ax, Ay, x, y) : DistanceEllipse(Ay, Ax, y, x);
        }

        /// <summary>Eberly's robust point–ellipse distance; e0 ≥ e1 &gt; 0, y0, y1 ≥ 0.</summary>
        private static double DistanceEllipse(double e0, double e1, double y0, double y1)
        {
            if (y1 > 0)
            {
                if (y0 > 0)
                {
                    double z0 = y0 / e0, z1 = y1 / e1, g = z0 * z0 + z1 * z1 - 1;
                    if (g == 0) return 0;
                    double r0 = (e0 / e1) * (e0 / e1);
                    double sbar = GetRoot(r0, z0, z1, g);
                    double x0 = r0 * y0 / (sbar + r0), x1 = y1 / (sbar + 1);
                    return Math.Sqrt((x0 - y0) * (x0 - y0) + (x1 - y1) * (x1 - y1));
                }
                return Math.Abs(y1 - e1);
            }
            double numer0 = e0 * y0, denom0 = e0 * e0 - e1 * e1;
            if (numer0 < denom0)
            {
                double xde0 = numer0 / denom0;
                double x0 = e0 * xde0, x1 = e1 * Math.Sqrt(Math.Max(0, 1 - xde0 * xde0));
                return Math.Sqrt((x0 - y0) * (x0 - y0) + x1 * x1);
            }
            return Math.Abs(y0 - e0);
        }

        private static double GetRoot(double r0, double z0, double z1, double g)
        {
            double n0 = r0 * z0;
            double s0 = z1 - 1, s1 = g < 0 ? 0 : Math.Sqrt(n0 * n0 + z1 * z1) - 1, s = 0;
            for (int i = 0; i < 200; i++)
            {
                s = (s0 + s1) / 2;
                if (s == s0 || s == s1) break;
                double ratio0 = n0 / (s + r0), ratio1 = z1 / (s + 1);
                g = ratio0 * ratio0 + ratio1 * ratio1 - 1;
                if (g > 0) s0 = s; else if (g < 0) s1 = s; else break;
            }
            return s;
        }
    }
}
