using LaserStudio.Core.Gcode;

namespace LaserStudio.Core.Vector;

/// <summary>Result of <see cref="ShapeFactory.BuildDetailed"/>: the geometry plus what was clamped/adjusted.</summary>
public sealed class ShapeBuildResult
{
    /// <summary>Generated outlines in the local box 0..Width × 0..Height (Y up). Empty for degenerate input.</summary>
    public List<Polyline> Polylines { get; } = new();

    /// <summary>Human-readable notes about clamped or ignored parameters (empty when the spec was used as given).</summary>
    public List<string> Messages { get; } = new();

    /// <summary>
    /// Rectangle only: the corner radii / chamfer legs actually used, order bottom-left, bottom-right, top-right,
    /// top-left (after clamping so adjacent corners never overlap). Null for other kinds.
    /// </summary>
    public double[]? EffectiveCornerRadii { get; set; }

    /// <summary>Polygon / Star: the effective sides/points count actually used. 0 for other kinds.</summary>
    public int EffectiveSides { get; set; }
}

/// <summary>
/// Turns a parametric <see cref="ShapeSpec"/> into polylines (mm). Conventions:
/// <list type="bullet">
/// <item>Output lives in the local box 0..Width × 0..Height, Y up, before the design item's placement/rotation.</item>
/// <item>Closed outlines are counter-clockwise, without a repeated closing point, without duplicate consecutive
/// points or zero-length segments.</item>
/// <item>Curves are tessellated so the chord error is at most <see cref="MaxChordError"/> mm, capped at
/// <see cref="MaxSegmentsPerCurve"/> segments per curved piece.</item>
/// <item>Degenerate input (zero/negative/NaN size, sweep 0, …) never throws: it yields an empty list plus a message.</item>
/// </list>
/// Fitting rules per kind:
/// <list type="bullet">
/// <item>Rectangle: exactly the box. Corner radii (Round) or chamfer legs (Chamfer) are clamped to ≥ 0 and, if two
/// adjacent corners would overlap on an edge, all four are scaled down by the same factor.</item>
/// <item>Ellipse: inscribed in the box.</item>
/// <item>Polygon: regular polygon with a horizontal bottom edge; Star: first point straight up. The unit shape's
/// bounding box is stretched to the box (so W ≠ H gives a non-regular polygon). Corner rounding/chamfering is applied
/// afterwards in mm at every vertex using the actual interior angle; the tangent length is clamped to half the shorter
/// adjacent edge (the radius shrinks accordingly).</item>
/// <item>Arc: a unit-circle arc from StartAngleDeg sweeping SweepAngleDeg (CCW positive). The bounding box of the arc's
/// own points (plus the centre for a pie slice) is stretched to the box — i.e. the box is the arc's tight bounding box,
/// not the full circle's. |sweep| ≥ 360 gives a full closed ellipse.</item>
/// <item>Line: length Width at LineAngleDeg, translated so its bounding box starts at (0,0); Height is ignored.</item>
/// </list>
/// </summary>
public static class ShapeFactory
{
    /// <summary>Maximum distance between a tessellated chord and the true curve, mm.</summary>
    public const double MaxChordError = 0.01;
    /// <summary>Upper bound on segments for a single curved piece (corner arc, ellipse, arc).</summary>
    public const int MaxSegmentsPerCurve = 4096;
    /// <summary>Upper bound on polygon/star sides (points).</summary>
    public const int MaxSides = 1000;
    /// <summary>Points closer than this (mm) are merged.</summary>
    public const double PointEpsilon = 1e-6;

    /// <summary>Builds the shape outline(s). Never throws for bad numbers; returns an empty list if nothing can be drawn.</summary>
    public static List<Polyline> Build(ShapeSpec spec) => BuildDetailed(spec).Polylines;

    /// <summary>Builds the shape and reports any clamping/adjustment messages.</summary>
    public static List<Polyline> Build(ShapeSpec spec, out IReadOnlyList<string> messages)
    {
        var r = BuildDetailed(spec);
        messages = r.Messages;
        return r.Polylines;
    }

    /// <summary>Messages describing how the spec would be clamped/adjusted (empty list = used as given).</summary>
    public static IReadOnlyList<string> Validate(ShapeSpec spec) => BuildDetailed(spec).Messages;

    /// <summary>
    /// Rectangle corner radii (order BL, BR, TR, TL) after sanitising and proportional clamping, without building
    /// geometry. Uses CornerRadii when it has 4 entries, otherwise CornerRadius for all corners. All zero for Sharp.
    /// </summary>
    public static double[] EffectiveRectangleRadii(ShapeSpec spec) =>
        ClampRectRadii(spec ?? new ShapeSpec(), Math.Max(0, Finite(spec?.Width)), Math.Max(0, Finite(spec?.Height)), null);

    /// <summary>
    /// Places local shape geometry like a DesignItem: rotate by <paramref name="rotationDeg"/> (CCW) about the centre of
    /// the unrotated box (width × height), then translate so the box's lower-left corner is at (x, y).
    /// </summary>
    public static List<Polyline> Place(IEnumerable<Polyline> local, double x, double y, double width, double height, double rotationDeg)
    {
        double cx = width / 2, cy = height / 2;
        double r = rotationDeg * Math.PI / 180, c = Math.Cos(r), s = Math.Sin(r);
        return local.Select(p => p.Transform(q =>
        {
            double dx = q.X - cx, dy = q.Y - cy;
            return new Pt(x + cx + dx * c - dy * s, y + cy + dx * s + dy * c);
        })).ToList();
    }

    /// <summary>Builds the shape with full diagnostics.</summary>
    public static ShapeBuildResult BuildDetailed(ShapeSpec spec)
    {
        var res = new ShapeBuildResult();
        if (spec is null) { res.Messages.Add("No shape specification."); return res; }
        try
        {
            switch (spec.Kind)
            {
                case ShapeKind.Rectangle: BuildRectangle(spec, res); break;
                case ShapeKind.Ellipse: BuildEllipse(spec, res); break;
                case ShapeKind.Polygon: BuildPolygon(spec, res, star: false); break;
                case ShapeKind.Star: BuildPolygon(spec, res, star: true); break;
                case ShapeKind.Arc: BuildArc(spec, res); break;
                case ShapeKind.Line: BuildLine(spec, res); break;
                default: res.Messages.Add($"Unknown shape kind {spec.Kind}."); break;
            }
        }
        catch (Exception ex) when (ex is ArithmeticException or ArgumentException or InvalidOperationException)
        {
            // Fail safe: no geometry rather than garbage geometry.
            res.Polylines.Clear();
            res.Messages.Add("Shape could not be generated: " + ex.Message);
        }
        // Final sanitation: drop anything non-finite or too small to be a path.
        var clean = new List<Polyline>();
        foreach (var p in res.Polylines)
        {
            if (p.Points.Any(q => !double.IsFinite(q.X) || !double.IsFinite(q.Y)))
            {
                res.Messages.Add("Shape produced invalid coordinates and was discarded.");
                continue;
            }
            var c = Cleanup(p);
            if (c is not null) clean.Add(c);
        }
        res.Polylines.Clear();
        res.Polylines.AddRange(clean);
        return res;
    }

    // ---------------------------------------------------------------- rectangle

    private static void BuildRectangle(ShapeSpec s, ShapeBuildResult res)
    {
        if (!CheckBox(s, res, out double w, out double h)) { res.EffectiveCornerRadii = new double[4]; return; }
        var r = ClampRectRadii(s, w, h, res.Messages);
        res.EffectiveCornerRadii = r;
        var style = s.Corners;
        if (style == CornerStyle.Sharp || r.All(v => v <= 0)) { r = new double[4]; style = CornerStyle.Sharp; }

        // Corner centres / corner points, CCW starting bottom-left.
        var corners = new (Pt Corner, Pt Centre, double StartDeg)[]
        {
            (new Pt(0, 0), new Pt(r[0], r[0]), 180),
            (new Pt(w, 0), new Pt(w - r[1], r[1]), 270),
            (new Pt(w, h), new Pt(w - r[2], h - r[2]), 0),
            (new Pt(0, h), new Pt(r[3], h - r[3]), 90),
        };
        var pts = new List<Pt>();
        for (int i = 0; i < 4; i++)
        {
            var (corner, centre, a0) = corners[i];
            double ri = r[i];
            if (ri <= 0) { pts.Add(corner); continue; }
            if (style == CornerStyle.Chamfer)
            {
                double t0 = a0 * Math.PI / 180, t1 = (a0 + 90) * Math.PI / 180;
                pts.Add(new Pt(centre.X + ri * Math.Cos(t0), centre.Y + ri * Math.Sin(t0)));
                pts.Add(new Pt(centre.X + ri * Math.Cos(t1), centre.Y + ri * Math.Sin(t1)));
            }
            else
            {
                AppendArc(pts, centre, ri, ri, a0 * Math.PI / 180, Math.PI / 2, MaxChordError);
            }
        }
        res.Polylines.Add(new Polyline(pts, true));
    }

    private static double[] ClampRectRadii(ShapeSpec s, double w, double h, List<string>? msgs)
    {
        var r = new double[4];
        if (s.Corners == CornerStyle.Sharp) return r;   // sharp corners: radii are ignored
        if (s.CornerRadii is { } arr)
        {
            if (arr.Length != 4)
            {
                msgs?.Add($"CornerRadii needs 4 values (BL, BR, TR, TL) but has {arr.Length}; using uniform CornerRadius.");
                for (int i = 0; i < 4; i++) r[i] = s.CornerRadius;
            }
            else for (int i = 0; i < 4; i++) r[i] = arr[i];
        }
        else for (int i = 0; i < 4; i++) r[i] = s.CornerRadius;

        bool fixedNeg = false;
        for (int i = 0; i < 4; i++)
            if (!double.IsFinite(r[i]) || r[i] < 0) { r[i] = 0; fixedNeg = true; }
        if (fixedNeg) msgs?.Add("Negative or invalid corner radii were set to 0.");

        // Edges: bottom (BL+BR ≤ w), right (BR+TR ≤ h), top (TR+TL ≤ w), left (TL+BL ≤ h).
        double f = 1;
        f = Math.Min(f, Fit(w, r[0] + r[1]));
        f = Math.Min(f, Fit(h, r[1] + r[2]));
        f = Math.Min(f, Fit(w, r[2] + r[3]));
        f = Math.Min(f, Fit(h, r[3] + r[0]));
        if (f < 1)
        {
            for (int i = 0; i < 4; i++) r[i] *= f;
            msgs?.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "Corner {0} too large for {1:0.###} × {2:0.###} mm; scaled down to BL {3:0.###}, BR {4:0.###}, TR {5:0.###}, TL {6:0.###} mm.",
                s.Corners == CornerStyle.Chamfer ? "chamfers" : "radii", w, h, r[0], r[1], r[2], r[3]));
        }
        return r;

        static double Fit(double len, double sum) => sum > len && sum > 0 ? len / sum : 1;
    }

    // ---------------------------------------------------------------- ellipse

    private static void BuildEllipse(ShapeSpec s, ShapeBuildResult res)
    {
        if (!CheckBox(s, res, out double w, out double h)) return;
        var pts = new List<Pt>();
        AppendArc(pts, new Pt(w / 2, h / 2), w / 2, h / 2, 0, 2 * Math.PI, MaxChordError);
        res.Polylines.Add(new Polyline(pts, true));
    }

    // ---------------------------------------------------------------- polygon / star

    private static void BuildPolygon(ShapeSpec s, ShapeBuildResult res, bool star)
    {
        int n = s.Sides;
        if (n < 3) { res.Messages.Add($"{(star ? "Points" : "Sides")} must be at least 3 (was {n}); using 3."); n = 3; }
        if (n > MaxSides) { res.Messages.Add($"{(star ? "Points" : "Sides")} limited to {MaxSides} (was {n})."); n = MaxSides; }
        res.EffectiveSides = n;
        if (!CheckBox(s, res, out double w, out double h)) return;

        var unit = new List<Pt>();
        if (star)
        {
            double ratio = s.StarInnerRatio;
            if (!double.IsFinite(ratio)) ratio = 0.5;
            double cr = Math.Clamp(ratio, 0.1, 0.95);
            if (cr != s.StarInnerRatio)
                res.Messages.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "Star inner ratio clamped to {0:0.###} (allowed 0.1–0.95).", cr));
            for (int k = 0; k < 2 * n; k++)
            {
                double a = Math.PI / 2 + k * Math.PI / n;
                double rr = (k % 2 == 0) ? 1 : cr;
                unit.Add(new Pt(rr * Math.Cos(a), rr * Math.Sin(a)));
            }
        }
        else
        {
            for (int k = 0; k < n; k++)
            {
                double a = -Math.PI / 2 + Math.PI / n + k * 2 * Math.PI / n;
                unit.Add(new Pt(Math.Cos(a), Math.Sin(a)));
            }
        }
        var verts = FitToBox(unit, w, h);
        res.Polylines.Add(new Polyline(FinishCorners(verts, s, res), true));
    }

    private static List<Pt> FinishCorners(List<Pt> v, ShapeSpec s, ShapeBuildResult res)
    {
        double r = s.CornerRadius;
        if (s.Corners == CornerStyle.Sharp || !double.IsFinite(r) || r <= 0)
        {
            if (s.Corners != CornerStyle.Sharp && (!double.IsFinite(r) || r < 0))
                res.Messages.Add("Negative or invalid corner radius was set to 0.");
            return v;
        }
        var outPts = new List<Pt>();
        bool clamped = false;
        int m = v.Count;
        for (int i = 0; i < m; i++)
        {
            Pt p = v[(i - 1 + m) % m], c = v[i], nx = v[(i + 1) % m];
            double l1 = Pt.Dist(p, c), l2 = Pt.Dist(c, nx);
            if (l1 < PointEpsilon || l2 < PointEpsilon) { outPts.Add(c); continue; }
            Pt u1 = (p - c) * (1 / l1), u2 = (nx - c) * (1 / l2);
            double cosA = Math.Clamp(u1.X * u2.X + u1.Y * u2.Y, -1, 1);
            double alpha = Math.Acos(cosA);                    // angle between the two edges at this vertex (0..π)
            if (alpha > Math.PI - 1e-9 || alpha < 1e-9) { outPts.Add(c); continue; } // straight or folded: nothing to do
            double dMax = 0.5 * Math.Min(l1, l2);
            if (s.Corners == CornerStyle.Chamfer)
            {
                double d = r;
                if (d > dMax) { d = dMax; clamped = true; }
                outPts.Add(c + u1 * d);
                outPts.Add(c + u2 * d);
                continue;
            }
            double tanHalf = Math.Tan(alpha / 2);
            double dist = r / tanHalf, rad = r;
            if (dist > dMax) { dist = dMax; rad = dist * tanHalf; clamped = true; }
            Pt t1 = c + u1 * dist, t2 = c + u2 * dist;
            var bis = u1 + u2;
            double bl = bis.Length;
            if (bl < 1e-12) { outPts.Add(c); continue; }
            Pt centre = c + bis * (rad / Math.Sin(alpha / 2) / bl);
            double a1 = Math.Atan2(t1.Y - centre.Y, t1.X - centre.X);
            double a2 = Math.Atan2(t2.Y - centre.Y, t2.X - centre.X);
            double sweep = a2 - a1;
            while (sweep > Math.PI) sweep -= 2 * Math.PI;
            while (sweep <= -Math.PI) sweep += 2 * Math.PI;
            AppendArc(outPts, centre, rad, rad, a1, sweep, MaxChordError);
        }
        if (clamped)
            res.Messages.Add("Corner radius/chamfer reduced at some vertices to fit half the shorter adjacent edge.");
        return outPts;
    }

    // ---------------------------------------------------------------- arc

    private static void BuildArc(ShapeSpec s, ShapeBuildResult res)
    {
        if (!CheckBox(s, res, out double w, out double h)) return;
        double sweepDeg = s.SweepAngleDeg, startDeg = s.StartAngleDeg;
        if (!double.IsFinite(sweepDeg) || !double.IsFinite(startDeg)) { res.Messages.Add("Arc angles are invalid."); return; }
        if (Math.Abs(sweepDeg) < 1e-6) { res.Messages.Add("Arc sweep is 0°; nothing to draw."); return; }
        if (Math.Abs(sweepDeg) >= 360)
        {
            if (Math.Abs(sweepDeg) > 360) res.Messages.Add("Arc sweep limited to 360° (full ellipse).");
            BuildEllipse(s, res);
            return;
        }
        double a0 = startDeg * Math.PI / 180, sw = sweepDeg * Math.PI / 180;

        // Unit-space bounding box: endpoints, axis extremes inside the sweep, and the centre for a pie.
        var probe = new List<Pt> { UnitAt(a0), UnitAt(a0 + sw) };
        for (int q = -8; q <= 8; q++)
        {
            double ax = q * Math.PI / 2;
            if (InSweep(ax, a0, sw)) probe.Add(UnitAt(ax));
        }
        if (s.ArcPie) probe.Add(new Pt(0, 0));
        double minX = probe.Min(p => p.X), maxX = probe.Max(p => p.X), minY = probe.Min(p => p.Y), maxY = probe.Max(p => p.Y);
        double bw = maxX - minX, bh = maxY - minY;
        // An extent this small cannot be stretched sensibly: collapse that axis instead of blowing it up.
        double sx = bw > 1e-9 ? w / bw : 0, sy = bh > 1e-9 ? h / bh : 0;
        if (sx == 0 || sy == 0) res.Messages.Add("Arc is too thin to fill the box in one direction; that direction collapses.");
        double scale = Math.Max(sx, sy);
        double unitTol = scale > 0 ? MaxChordError / scale : MaxChordError;

        var unitPts = new List<Pt>();
        if (s.ArcPie) unitPts.Add(new Pt(0, 0));
        AppendArc(unitPts, new Pt(0, 0), 1, 1, a0, sw, unitTol);
        var pts = unitPts.Select(p => new Pt((p.X - minX) * sx, (p.Y - minY) * sy)).ToList();
        res.Polylines.Add(new Polyline(pts, s.ArcPie));

        static Pt UnitAt(double a) => new(Math.Cos(a), Math.Sin(a));
    }

    private static bool InSweep(double a, double a0, double sw)
    {
        double t = (a - a0) / sw;               // fraction along the sweep (handles negative sweep)
        // Bring into one revolution relative to the start.
        double rev = 2 * Math.PI / Math.Abs(sw);
        t %= rev;
        if (t < 0) t += rev;
        return t <= 1 + 1e-12;
    }

    // ---------------------------------------------------------------- line

    private static void BuildLine(ShapeSpec s, ShapeBuildResult res)
    {
        double len = s.Width, ang = s.LineAngleDeg;
        if (!double.IsFinite(len) || len <= 0) { res.Messages.Add("Line length (Width) must be greater than 0."); return; }
        if (!double.IsFinite(ang)) { res.Messages.Add("Line angle is invalid; using 0°."); ang = 0; }
        double a = ang * Math.PI / 180;
        double dx = len * Math.Cos(a), dy = len * Math.Sin(a);
        var p0 = new Pt(0, 0);
        var p1 = new Pt(dx, dy);
        double ox = Math.Min(0, dx), oy = Math.Min(0, dy);
        res.Polylines.Add(new Polyline(new[] { new Pt(p0.X - ox, p0.Y - oy), new Pt(p1.X - ox, p1.Y - oy) }, false));
    }

    // ---------------------------------------------------------------- helpers

    private static double Finite(double? v) => v is { } d && double.IsFinite(d) ? d : 0;

    private static bool CheckBox(ShapeSpec s, ShapeBuildResult res, out double w, out double h)
    {
        w = s.Width; h = s.Height;
        if (!double.IsFinite(w) || !double.IsFinite(h) || w <= 0 || h <= 0)
        {
            res.Messages.Add("Width and height must be greater than 0.");
            return false;
        }
        return true;
    }

    private static List<Pt> FitToBox(List<Pt> unit, double w, double h)
    {
        double minX = unit.Min(p => p.X), maxX = unit.Max(p => p.X), minY = unit.Min(p => p.Y), maxY = unit.Max(p => p.Y);
        double bw = maxX - minX, bh = maxY - minY;
        return unit.Select(p => new Pt((p.X - minX) / bw * w, (p.Y - minY) / bh * h)).ToList();
    }

    /// <summary>
    /// Appends points of an (elliptical) arc centre + (rx·cos t, ry·sin t), t from a0 over sweep, including both ends.
    /// The arc is split at the axis extremes (multiples of 90°) so bounding boxes are exact; within each piece the
    /// step bounds the chord error: error ≤ max(rx, ry)·Δt²/8 ≤ tol.
    /// </summary>
    private static void AppendArc(List<Pt> pts, Pt centre, double rx, double ry, double a0, double sweep, double tol)
    {
        const double quarter = Math.PI / 2;
        var breaks = new List<double> { a0 };
        double a1 = a0 + sweep;
        double lo = Math.Min(a0, a1), hi = Math.Max(a0, a1);
        if (hi - lo < 64 * Math.PI)
        {
            var inner = new List<double>();
            for (double k = Math.Ceiling(lo / quarter); k * quarter < hi; k++)
            {
                double t = k * quarter;
                if (t - lo > 1e-9 && hi - t > 1e-9) inner.Add(t);
            }
            if (sweep < 0) inner.Reverse();
            breaks.AddRange(inner);
        }
        breaks.Add(a1);

        double rmax = Math.Max(Math.Abs(rx), Math.Abs(ry));
        int budget = MaxSegmentsPerCurve;
        pts.Add(At(a0));
        for (int b = 0; b + 1 < breaks.Count; b++)
        {
            double t0 = breaks[b], piece = breaks[b + 1] - t0;
            // At least one segment per 45° so even tiny curves keep their shape (a full ellipse never collapses).
            double nn = Math.Max(1, Math.Ceiling(Math.Abs(piece) / (Math.PI / 4) - 1e-9));
            if (rmax > tol) nn = Math.Max(nn, Math.Ceiling(Math.Abs(piece) / Math.Sqrt(8 * tol / rmax)));
            int share = Math.Max(1, (int)Math.Ceiling(MaxSegmentsPerCurve * Math.Abs(piece) / Math.Max(Math.Abs(sweep), 1e-300)));
            int n = double.IsFinite(nn) ? (int)Math.Clamp(nn, 1, Math.Min(share, Math.Max(1, budget))) : 1;
            budget -= n;
            for (int i = 1; i <= n; i++) pts.Add(At(t0 + piece * i / n));
        }

        Pt At(double t) => new(centre.X + rx * Math.Cos(t), centre.Y + ry * Math.Sin(t));
    }

    /// <summary>Removes duplicate consecutive points (and the closing duplicate), enforces CCW for closed outlines.</summary>
    private static Polyline? Cleanup(Polyline p)
    {
        var pts = new List<Pt>(p.Points.Count);
        foreach (var q in p.Points)
            if (pts.Count == 0 || Pt.Dist(pts[^1], q) > PointEpsilon) pts.Add(q);
        if (p.Closed)
        {
            while (pts.Count > 1 && Pt.Dist(pts[0], pts[^1]) <= PointEpsilon) pts.RemoveAt(pts.Count - 1);
            if (pts.Count < 3) return null;
            if (SignedArea(pts) < 0) pts.Reverse();
            if (Math.Abs(SignedArea(pts)) < 1e-12) return null;
        }
        else if (pts.Count < 2) return null;
        return new Polyline(pts, p.Closed);
    }

    /// <summary>Shoelace signed area (positive = counter-clockwise).</summary>
    public static double SignedArea(IReadOnlyList<Pt> pts)
    {
        double a = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i]; var q = pts[(i + 1) % pts.Count];
            a += p.X * q.Y - q.X * p.Y;
        }
        return a / 2;
    }
}
