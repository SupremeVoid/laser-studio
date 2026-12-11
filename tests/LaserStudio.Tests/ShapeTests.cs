using LaserStudio.Core.Gcode;
using LaserStudio.Core.Vector;

namespace LaserStudio.Tests;

public class ShapeTests
{
    private const double Tol = 1e-6;

    // ------------------------------------------------------------------ helpers

    private static double Perimeter(Polyline p)
    {
        double s = 0;
        for (int i = 0; i + 1 < p.Points.Count; i++) s += Pt.Dist(p.Points[i], p.Points[i + 1]);
        if (p.Closed && p.Points.Count > 1) s += Pt.Dist(p.Points[^1], p.Points[0]);
        return s;
    }

    private static double Area(Polyline p) => ShapeFactory.SignedArea(p.Points);

    private static void AssertWellFormed(IEnumerable<Polyline> polys)
    {
        foreach (var p in polys)
        {
            Assert.All(p.Points, q => { Assert.True(double.IsFinite(q.X)); Assert.True(double.IsFinite(q.Y)); });
            for (int i = 0; i + 1 < p.Points.Count; i++)
                Assert.True(Pt.Dist(p.Points[i], p.Points[i + 1]) > ShapeFactory.PointEpsilon, $"duplicate consecutive point at {i}");
            if (p.Closed)
            {
                Assert.True(p.Points.Count >= 3);
                Assert.True(Pt.Dist(p.Points[0], p.Points[^1]) > ShapeFactory.PointEpsilon, "closing point repeated");
                Assert.True(Area(p) > 0, "closed outline must be counter-clockwise");
            }
            else Assert.True(p.Points.Count >= 2);
        }
    }

    private static void AssertFillsBox(List<Polyline> polys, double w, double h, double tol = 1e-6)
    {
        var b = GeometryOps.Bounds(polys);
        Assert.Equal(0, b.MinX, tol);
        Assert.Equal(0, b.MinY, tol);
        Assert.Equal(w, b.MaxX, tol);
        Assert.Equal(h, b.MaxY, tol);
    }

    private static Polyline Single(ShapeSpec s)
    {
        var polys = ShapeFactory.Build(s);
        AssertWellFormed(polys);
        return Assert.Single(polys);
    }

    private static bool Has(Polyline p, double x, double y) => p.Points.Any(q => Math.Abs(q.X - x) < 1e-6 && Math.Abs(q.Y - y) < 1e-6);

    // ------------------------------------------------------------------ rectangle

    [Fact]
    public void SharpRectangle_IsExactBoxCcw()
    {
        var p = Single(new ShapeSpec { Kind = ShapeKind.Rectangle, Width = 30, Height = 20 });
        Assert.True(p.Closed);
        Assert.Equal(4, p.Points.Count);
        Assert.Equal(new Pt(0, 0), p.Points[0]);
        Assert.Equal(new Pt(30, 0), p.Points[1]);
        Assert.Equal(new Pt(30, 20), p.Points[2]);
        Assert.Equal(new Pt(0, 20), p.Points[3]);
        Assert.Equal(600, Area(p), 9);
    }

    [Fact]
    public void SharpRectangle_IgnoresRadius()
    {
        var s = new ShapeSpec { Width = 30, Height = 20, Corners = CornerStyle.Sharp, CornerRadius = 5 };
        Assert.Equal(4, Single(s).Points.Count);
        Assert.Equal(new double[4], ShapeFactory.EffectiveRectangleRadii(s));
    }

    [Theory]
    [InlineData(30, 20, 3)]
    [InlineData(50, 50, 10)]
    [InlineData(10, 40, 1.5)]
    public void RoundedRectangle_PerimeterAndAreaMatchFormula(double w, double h, double r)
    {
        var p = Single(new ShapeSpec { Width = w, Height = h, Corners = CornerStyle.Round, CornerRadius = r });
        AssertFillsBox(new() { p }, w, h);
        Assert.Equal(2 * (w + h) - 8 * r + 2 * Math.PI * r, Perimeter(p), 0.02);
        // Inscribed chords lose at most (arc length × chord error) of area.
        Assert.InRange(w * h - (4 - Math.PI) * r * r - Area(p), -1e-9, 2 * Math.PI * r * ShapeFactory.MaxChordError);
        Assert.False(Has(p, 0, 0));
        Assert.True(Has(p, r, 0) && Has(p, w - r, 0) && Has(p, w, h - r) && Has(p, 0, r));
        Assert.Empty(ShapeFactory.Validate(new ShapeSpec { Width = w, Height = h, Corners = CornerStyle.Round, CornerRadius = r }));
    }

    [Fact]
    public void RoundedRectangle_ChordErrorWithinTolerance()
    {
        const double r = 20;
        var p = Single(new ShapeSpec { Width = 50, Height = 50, Corners = CornerStyle.Round, CornerRadius = r });
        // Bottom-left corner arc centred at (r, r): every chord midpoint must stay within 0.01 mm of the circle.
        var c = new Pt(r, r);
        int checkedSegs = 0;
        for (int i = 0; i < p.Points.Count; i++)
        {
            var a = p.Points[i]; var b = p.Points[(i + 1) % p.Points.Count];
            if (a.X > r + 1e-9 || a.Y > r + 1e-9 || b.X > r + 1e-9 || b.Y > r + 1e-9) continue;
            var mid = (a + b) * 0.5;
            double err = r - Pt.Dist(mid, c);
            Assert.InRange(err, -1e-9, ShapeFactory.MaxChordError + 1e-9);
            checkedSegs++;
        }
        Assert.True(checkedSegs >= 4);
    }

    [Fact]
    public void RoundedRectangle_HugeRadius_ClampsToStadium()
    {
        var s = new ShapeSpec { Width = 30, Height = 20, Corners = CornerStyle.Round, CornerRadius = 15 };
        var res = ShapeFactory.BuildDetailed(s);
        AssertWellFormed(res.Polylines);
        Assert.Equal(new[] { 10.0, 10, 10, 10 }, res.EffectiveCornerRadii!);
        Assert.NotEmpty(res.Messages);
        Assert.Equal(new[] { 10.0, 10, 10, 10 }, ShapeFactory.EffectiveRectangleRadii(s));
        var p = Assert.Single(res.Polylines);
        AssertFillsBox(res.Polylines, 30, 20);
        Assert.Equal(2 * 10 + 2 * Math.PI * 10, Perimeter(p), 0.02);
    }

    [Fact]
    public void RoundedRectangle_AbsurdRadius_BecomesCircle()
    {
        var res = ShapeFactory.BuildDetailed(new ShapeSpec { Width = 20, Height = 20, Corners = CornerStyle.Round, CornerRadius = 1e9 });
        AssertWellFormed(res.Polylines);
        var p = Assert.Single(res.Polylines);
        Assert.All(res.EffectiveCornerRadii!, v => Assert.Equal(10, v, 9));
        Assert.Equal(2 * Math.PI * 10, Perimeter(p), 0.02);
        Assert.InRange(Math.PI * 100 - Area(p), -1e-9, 2 * Math.PI * 10 * ShapeFactory.MaxChordError);
    }

    [Fact]
    public void PerCornerRadii_OnlyAffectTheirCorners()
    {
        var p = Single(new ShapeSpec { Width = 30, Height = 20, Corners = CornerStyle.Round, CornerRadii = new[] { 0, 5.0, 0, 2 } });
        AssertFillsBox(new() { p }, 30, 20);
        Assert.True(Has(p, 0, 0));       // BL sharp
        Assert.False(Has(p, 30, 0));     // BR rounded
        Assert.True(Has(p, 30, 20));     // TR sharp
        Assert.False(Has(p, 0, 20));     // TL rounded
        Assert.True(Has(p, 25, 0) && Has(p, 30, 5) && Has(p, 2, 20) && Has(p, 0, 18));
        double expect = 2 * (30 + 20) - 2 * (5 + 2) + Math.PI / 2 * (5 + 2);
        Assert.Equal(expect, Perimeter(p), 0.02);
    }

    [Fact]
    public void PerCornerRadii_ScaleDownProportionally()
    {
        var res = ShapeFactory.BuildDetailed(new ShapeSpec { Width = 30, Height = 20, Corners = CornerStyle.Round, CornerRadii = new[] { 20.0, 20, 0, 0 } });
        // Bottom edge needs 40 mm but only has 30 → factor 0.75 for all corners.
        Assert.Equal(new[] { 15.0, 15, 0, 0 }, res.EffectiveCornerRadii!);
        Assert.Contains(res.Messages, m => m.Contains("scaled down"));
        AssertWellFormed(res.Polylines);
        AssertFillsBox(res.Polylines, 30, 20);
        // Adjacent radii never overlap on any edge.
        var r = res.EffectiveCornerRadii!;
        Assert.True(r[0] + r[1] <= 30 + Tol && r[1] + r[2] <= 20 + Tol && r[2] + r[3] <= 30 + Tol && r[3] + r[0] <= 20 + Tol);
    }

    [Fact]
    public void PerCornerRadii_MixedClampKeepsRatios()
    {
        var r = ShapeFactory.EffectiveRectangleRadii(new ShapeSpec { Width = 10, Height = 40, Corners = CornerStyle.Round, CornerRadii = new[] { 2.0, 8, 4, 1 } });
        // bottom: 2+8=10 ok, top: 4+1=5 ok → unchanged
        Assert.Equal(new[] { 2.0, 8, 4, 1 }, r);
        r = ShapeFactory.EffectiveRectangleRadii(new ShapeSpec { Width = 10, Height = 40, Corners = CornerStyle.Round, CornerRadii = new[] { 4.0, 16, 4, 1 } });
        // bottom 20 > 10 → factor 0.5
        Assert.Equal(new[] { 2.0, 8, 2, 0.5 }, r);
    }

    [Fact]
    public void PerCornerRadii_BadInputsAreSanitised()
    {
        var res = ShapeFactory.BuildDetailed(new ShapeSpec { Width = 30, Height = 20, Corners = CornerStyle.Round, CornerRadii = new[] { -3.0, double.NaN, 2, double.PositiveInfinity } });
        Assert.Equal(new[] { 0.0, 0, 2, 0 }, res.EffectiveCornerRadii!);
        Assert.NotEmpty(res.Messages);
        AssertWellFormed(res.Polylines);

        var wrongLen = ShapeFactory.BuildDetailed(new ShapeSpec { Width = 30, Height = 20, Corners = CornerStyle.Round, CornerRadius = 3, CornerRadii = new[] { 1.0, 2 } });
        Assert.Equal(new[] { 3.0, 3, 3, 3 }, wrongLen.EffectiveCornerRadii!);
        Assert.Contains(wrongLen.Messages, m => m.Contains("4 values"));
        AssertWellFormed(wrongLen.Polylines);
    }

    [Fact]
    public void ChamferedRectangle_Geometry()
    {
        const double w = 30, h = 20, c = 3;
        var p = Single(new ShapeSpec { Width = w, Height = h, Corners = CornerStyle.Chamfer, CornerRadius = c });
        Assert.Equal(8, p.Points.Count);
        AssertFillsBox(new() { p }, w, h);
        Assert.True(Has(p, 0, c) && Has(p, c, 0) && Has(p, w - c, 0) && Has(p, w, c) && Has(p, w, h - c) && Has(p, w - c, h) && Has(p, c, h) && Has(p, 0, h - c));
        Assert.Equal(2 * (w + h) - 8 * c + 4 * c * Math.Sqrt(2), Perimeter(p), 1e-9);
        Assert.Equal(w * h - 4 * (c * c / 2), Area(p), 1e-9);
    }

    [Fact]
    public void ChamferedRectangle_PerCornerAndClamp()
    {
        var p = Single(new ShapeSpec { Width = 10, Height = 10, Corners = CornerStyle.Chamfer, CornerRadii = new[] { 0, 0, 2.0, 0 } });
        Assert.Equal(5, p.Points.Count);
        Assert.True(Has(p, 10, 8) && Has(p, 8, 10) && !Has(p, 10, 10));

        var res = ShapeFactory.BuildDetailed(new ShapeSpec { Width = 10, Height = 10, Corners = CornerStyle.Chamfer, CornerRadius = 50 });
        Assert.All(res.EffectiveCornerRadii!, v => Assert.Equal(5, v, 9));
        var diamond = Assert.Single(res.Polylines);
        Assert.Equal(4, diamond.Points.Count);        // edge midpoints merge → diamond
        Assert.Equal(50, Area(diamond), 1e-9);
        AssertWellFormed(res.Polylines);
    }

    // ------------------------------------------------------------------ ellipse

    [Theory]
    [InlineData(20, 20)]
    [InlineData(40, 10)]
    [InlineData(0.5, 0.5)]
    [InlineData(55, 55)]
    public void Ellipse_FillsBoxClosedCcw(double w, double h)
    {
        var p = Single(new ShapeSpec { Kind = ShapeKind.Ellipse, Width = w, Height = h });
        Assert.True(p.Closed);
        AssertFillsBox(new() { p }, w, h, 1e-9);
        // Inscribed chords lose at most perimeter × chord error of area.
        double maxLoss = Math.PI * (w + h) / 2 * ShapeFactory.MaxChordError + 1e-9;
        Assert.InRange(Math.PI * w * h / 4 - Area(p), -1e-9, maxLoss);
        Assert.True(p.Points.Count >= 8);
    }

    [Fact]
    public void Circle_ChordErrorWithinTolerance()
    {
        const double r = 25;
        var p = Single(new ShapeSpec { Kind = ShapeKind.Ellipse, Width = 2 * r, Height = 2 * r });
        var c = new Pt(r, r);
        for (int i = 0; i < p.Points.Count; i++)
        {
            Assert.Equal(r, Pt.Dist(p.Points[i], c), 1e-9);
            var mid = (p.Points[i] + p.Points[(i + 1) % p.Points.Count]) * 0.5;
            Assert.InRange(r - Pt.Dist(mid, c), 0, ShapeFactory.MaxChordError + 1e-9);
        }
        // Adaptive: a small circle needs far fewer segments than a big one.
        var small = Single(new ShapeSpec { Kind = ShapeKind.Ellipse, Width = 1, Height = 1 });
        Assert.True(small.Points.Count < p.Points.Count / 3);
        Assert.True(small.Points.Count >= 8);
    }

    [Fact]
    public void EccentricEllipse_ChordErrorWithinTolerance()
    {
        const double a = 25, b = 2;
        var p = Single(new ShapeSpec { Kind = ShapeKind.Ellipse, Width = 2 * a, Height = 2 * b });
        // For each chord, sample the true curve between its end parameters and measure the distance to the chord.
        int m = p.Points.Count;
        for (int i = 0; i < m; i++)
        {
            Pt pa = p.Points[i], pb = p.Points[(i + 1) % m];
            double t1 = Math.Atan2((pa.Y - b) / b, (pa.X - a) / a), t2 = Math.Atan2((pb.Y - b) / b, (pb.X - a) / a);
            while (t2 < t1) t2 += 2 * Math.PI;
            Assert.True(t2 - t1 < Math.PI / 2, "chord spans too much of the ellipse");
            for (int k = 1; k < 20; k++)
            {
                double t = t1 + (t2 - t1) * k / 20;
                var q = new Pt(a + a * Math.Cos(t), b + b * Math.Sin(t));
                Assert.InRange(SegmentDistance(q, pa, pb), 0, ShapeFactory.MaxChordError + 1e-9);
            }
        }
    }

    private static double SegmentDistance(Pt p, Pt a, Pt b)
    {
        var ab = b - a;
        double l2 = ab.X * ab.X + ab.Y * ab.Y;
        double t = l2 < 1e-18 ? 0 : Math.Clamp(((p.X - a.X) * ab.X + (p.Y - a.Y) * ab.Y) / l2, 0, 1);
        return Pt.Dist(p, a + ab * t);
    }

    [Fact]
    public void HugeEllipse_SegmentCountIsCapped()
    {
        var p = Single(new ShapeSpec { Kind = ShapeKind.Ellipse, Width = 1e7, Height = 1e7 });
        Assert.InRange(p.Points.Count, 8, ShapeFactory.MaxSegmentsPerCurve + 1);
    }

    // ------------------------------------------------------------------ polygon / star

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(12)]
    [InlineData(100)]
    public void Polygon_VertexCountFlatBottomFillsBox(int n)
    {
        var res = ShapeFactory.BuildDetailed(new ShapeSpec { Kind = ShapeKind.Polygon, Sides = n, Width = 30, Height = 20 });
        Assert.Empty(res.Messages);
        AssertWellFormed(res.Polylines);
        var p = Assert.Single(res.Polylines);
        Assert.Equal(n, p.Points.Count);
        Assert.Equal(n, res.EffectiveSides);
        AssertFillsBox(res.Polylines, 30, 20, 1e-9);
        Assert.Equal(2, p.Points.Count(q => Math.Abs(q.Y) < 1e-9)); // horizontal bottom edge
    }

    [Fact]
    public void RegularHexagon_RoundedPerimeterMatchesFormula()
    {
        // Flat-bottom hexagon with side 10: width 20, height 10·√3.
        double w = 20, h = 10 * Math.Sqrt(3), r = 2;
        var sharp = Single(new ShapeSpec { Kind = ShapeKind.Polygon, Sides = 6, Width = w, Height = h });
        Assert.Equal(60, Perimeter(sharp), 1e-9);
        var round = Single(new ShapeSpec { Kind = ShapeKind.Polygon, Sides = 6, Width = w, Height = h, Corners = CornerStyle.Round, CornerRadius = r });
        double expect = 60 - 12 * r / Math.Sqrt(3) + 2 * Math.PI * r; // tangent length r/tan(60°), 60° of arc per vertex
        Assert.Equal(expect, Perimeter(round), 0.02);
        var b = GeometryOps.Bounds(new[] { round });
        Assert.True(b.MinX > 0 && b.MaxX < w && b.MinY >= -1e-9 && b.MaxY <= h + 1e-9);
        Assert.True(Area(round) < Area(sharp));
    }

    [Fact]
    public void Polygon_Chamfer_DoublesVertices()
    {
        var p = Single(new ShapeSpec { Kind = ShapeKind.Polygon, Sides = 5, Width = 30, Height = 30, Corners = CornerStyle.Chamfer, CornerRadius = 2 });
        Assert.Equal(10, p.Points.Count);
    }

    [Fact]
    public void Polygon_HugeRadius_ClampedToHalfEdge()
    {
        var res = ShapeFactory.BuildDetailed(new ShapeSpec { Kind = ShapeKind.Polygon, Sides = 4, Width = 10, Height = 10, Corners = CornerStyle.Round, CornerRadius = 1000 });
        AssertWellFormed(res.Polylines);
        Assert.NotEmpty(res.Messages);
        var p = Assert.Single(res.Polylines);
        // Square (rotated 45° unit square stretched → axis aligned 10×10 diamond? no: 4 sides with flat bottom = axis-aligned square)
        // fully rounded → circle of radius 5.
        Assert.Equal(2 * Math.PI * 5, Perimeter(p), 0.02);
        AssertFillsBox(res.Polylines, 10, 10, 1e-6);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(-7)]
    [InlineData(int.MinValue)]
    public void Polygon_TooFewSides_UsesTriangle(int sides)
    {
        var res = ShapeFactory.BuildDetailed(new ShapeSpec { Kind = ShapeKind.Polygon, Sides = sides, Width = 10, Height = 10 });
        Assert.Equal(3, Assert.Single(res.Polylines).Points.Count);
        Assert.Equal(3, res.EffectiveSides);
        Assert.NotEmpty(res.Messages);
    }

    [Fact]
    public void Polygon_TooManySides_Capped()
    {
        var res = ShapeFactory.BuildDetailed(new ShapeSpec { Kind = ShapeKind.Polygon, Sides = int.MaxValue, Width = 50, Height = 50 });
        Assert.Equal(ShapeFactory.MaxSides, res.EffectiveSides);
        Assert.Equal(ShapeFactory.MaxSides, Assert.Single(res.Polylines).Points.Count);
        Assert.NotEmpty(res.Messages);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(8)]
    public void Star_HasTwiceThePointsAndFillsBox(int n)
    {
        var p = Single(new ShapeSpec { Kind = ShapeKind.Star, Sides = n, StarInnerRatio = 0.4, Width = 30, Height = 30 });
        Assert.Equal(2 * n, p.Points.Count);
        AssertFillsBox(new() { p }, 30, 30, 1e-9);
        // First point straight up at the top centre.
        Assert.Contains(p.Points, q => Math.Abs(q.Y - 30) < 1e-9 && Math.Abs(q.X - 15) < 1e-6);
        // Area smaller than the polygon through the outer points.
        var poly = new ShapeSpec { Kind = ShapeKind.Polygon, Sides = n, Width = 30, Height = 30 };
        Assert.True(Area(p) < Area(Single(poly)));
    }

    [Theory]
    [InlineData(0.0, 0.1)]
    [InlineData(-1.0, 0.1)]
    [InlineData(5.0, 0.95)]
    [InlineData(double.NaN, 0.5)]
    public void Star_InnerRatioClamped(double ratio, double expect)
    {
        var res = ShapeFactory.BuildDetailed(new ShapeSpec { Kind = ShapeKind.Star, Sides = 5, StarInnerRatio = ratio, Width = 20, Height = 20 });
        Assert.NotEmpty(res.Messages);
        AssertWellFormed(res.Polylines);
        var p = Assert.Single(res.Polylines);
        // Unit star: inner vertex radius = ratio of outer; check via the normalised star built with the expected ratio.
        var reference = Single(new ShapeSpec { Kind = ShapeKind.Star, Sides = 5, StarInnerRatio = expect, Width = 20, Height = 20 });
        Assert.Equal(Area(reference), Area(p), 1e-9);
    }

    [Theory]
    [InlineData(CornerStyle.Round, 1.0)]
    [InlineData(CornerStyle.Round, 100.0)]
    [InlineData(CornerStyle.Chamfer, 1.0)]
    [InlineData(CornerStyle.Chamfer, 100.0)]
    public void Star_RoundedOrChamfered_IsWellFormed(CornerStyle style, double r)
    {
        var p = Single(new ShapeSpec { Kind = ShapeKind.Star, Sides = 5, Width = 30, Height = 30, Corners = style, CornerRadius = r });
        var sharp = Single(new ShapeSpec { Kind = ShapeKind.Star, Sides = 5, Width = 30, Height = 30 });
        Assert.True(p.Points.Count >= sharp.Points.Count);
        Assert.NotEqual(Area(sharp), Area(p), 6);
        var b = GeometryOps.Bounds(new[] { p });
        Assert.True(b.MinX >= -1e-9 && b.MinY >= -1e-9 && b.MaxX <= 30 + 1e-9 && b.MaxY <= 30 + 1e-9);
    }

    // ------------------------------------------------------------------ arc

    [Fact]
    public void OpenArc_QuarterMapsEndpointsToBoxCorners()
    {
        var p = Single(new ShapeSpec { Kind = ShapeKind.Arc, StartAngleDeg = 0, SweepAngleDeg = 90, Width = 30, Height = 20 });
        Assert.False(p.Closed);
        AssertFillsBox(new() { p }, 30, 20, 1e-9);
        Assert.Equal(30, p.Points[0].X, 9); Assert.Equal(0, p.Points[0].Y, 9);
        Assert.Equal(0, p.Points[^1].X, 9); Assert.Equal(20, p.Points[^1].Y, 9);
    }

    [Fact]
    public void OpenArc_NegativeSweepRunsClockwise()
    {
        var p = Single(new ShapeSpec { Kind = ShapeKind.Arc, StartAngleDeg = 0, SweepAngleDeg = -90, Width = 10, Height = 10 });
        Assert.Equal(10, p.Points[0].X, 9); Assert.Equal(10, p.Points[0].Y, 9);   // (1,0) → top-right of its bbox
        Assert.Equal(0, p.Points[^1].X, 9); Assert.Equal(0, p.Points[^1].Y, 9);   // (0,-1) → bottom-left
    }

    [Fact]
    public void OpenArc_SemicircleChordError()
    {
        var p = Single(new ShapeSpec { Kind = ShapeKind.Arc, StartAngleDeg = 0, SweepAngleDeg = 180, Width = 40, Height = 20 });
        AssertFillsBox(new() { p }, 40, 20, 1e-9);
        var c = new Pt(20, 0);
        Assert.Equal(40, p.Points[0].X, 9);
        Assert.Equal(0, p.Points[^1].X, 9);
        for (int i = 0; i + 1 < p.Points.Count; i++)
        {
            var mid = (p.Points[i] + p.Points[i + 1]) * 0.5;
            Assert.InRange(20 - Pt.Dist(mid, c), 0, ShapeFactory.MaxChordError + 1e-9);
        }
    }

    [Theory]
    [InlineData(45, 270)]
    [InlineData(-30, 100)]
    [InlineData(200, -300)]
    [InlineData(10, 1)]
    public void Arc_BoundingBoxMapsToBox(double start, double sweep)
    {
        foreach (var pie in new[] { false, true })
        {
            var polys = ShapeFactory.Build(new ShapeSpec { Kind = ShapeKind.Arc, StartAngleDeg = start, SweepAngleDeg = sweep, ArcPie = pie, Width = 25, Height = 15 });
            AssertWellFormed(polys);
            var p = Assert.Single(polys);
            Assert.Equal(pie, p.Closed);
            AssertFillsBox(polys, 25, 15, 1e-6);
        }
    }

    [Fact]
    public void PieSlice_ContainsCentre()
    {
        // Half disc 0..180: unit bbox x[-1,1], y[0,1] → centre maps to (W/2, 0).
        var p = Single(new ShapeSpec { Kind = ShapeKind.Arc, StartAngleDeg = 0, SweepAngleDeg = 180, ArcPie = true, Width = 40, Height = 20 });
        Assert.True(p.Closed);
        Assert.True(Has(p, 20, 0) || p.Points.Count(q => Math.Abs(q.Y) < 1e-9) >= 2); // centre lies on the straight edge
        Assert.InRange(Math.PI * 20 * 20 / 2 - Area(p), -1e-9, Math.PI * 20 * ShapeFactory.MaxChordError);

        // Quarter pie: centre at bbox corner (0,0).
        var q = Single(new ShapeSpec { Kind = ShapeKind.Arc, StartAngleDeg = 0, SweepAngleDeg = 90, ArcPie = true, Width = 10, Height = 10 });
        Assert.True(Has(q, 0, 0));
        Assert.InRange(Math.PI * 100 / 4 - Area(q), -1e-9, Math.PI * 10 / 2 * ShapeFactory.MaxChordError);
    }

    [Theory]
    [InlineData(360)]
    [InlineData(-360)]
    [InlineData(720)]
    public void Arc_FullTurnIsClosedEllipse(double sweep)
    {
        foreach (var pie in new[] { false, true })
        {
            var p = Single(new ShapeSpec { Kind = ShapeKind.Arc, SweepAngleDeg = sweep, ArcPie = pie, Width = 20, Height = 10 });
            Assert.True(p.Closed);
            AssertFillsBox(new() { p }, 20, 10, 1e-9);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Arc_DegenerateSweep_EmptyWithMessage(double sweep)
    {
        var res = ShapeFactory.BuildDetailed(new ShapeSpec { Kind = ShapeKind.Arc, SweepAngleDeg = sweep, Width = 20, Height = 10 });
        Assert.Empty(res.Polylines);
        Assert.NotEmpty(res.Messages);
    }

    // ------------------------------------------------------------------ line

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(90)]
    [InlineData(135)]
    [InlineData(-45)]
    [InlineData(200)]
    public void Line_HasLengthWidthAtAngle(double angle)
    {
        var p = Single(new ShapeSpec { Kind = ShapeKind.Line, Width = 25, Height = 999, LineAngleDeg = angle });
        Assert.False(p.Closed);
        Assert.Equal(2, p.Points.Count);
        Assert.Equal(25, Perimeter(p), 1e-9);
        var d = p.Points[1] - p.Points[0];
        double a = angle * Math.PI / 180;
        Assert.Equal(25 * Math.Cos(a), d.X, 9);
        Assert.Equal(25 * Math.Sin(a), d.Y, 9);
        var b = GeometryOps.Bounds(new[] { p });
        Assert.Equal(0, b.MinX, 9);
        Assert.Equal(0, b.MinY, 9);
    }

    [Fact]
    public void Line_ZeroLength_Empty()
    {
        var res = ShapeFactory.BuildDetailed(new ShapeSpec { Kind = ShapeKind.Line, Width = 0, LineAngleDeg = 10 });
        Assert.Empty(res.Polylines);
        Assert.NotEmpty(res.Messages);
        // Height is irrelevant for lines.
        Assert.Single(ShapeFactory.Build(new ShapeSpec { Kind = ShapeKind.Line, Width = 5, Height = 0 }));
    }

    // ------------------------------------------------------------------ degenerate / general

    public static IEnumerable<object[]> AllKinds() => Enum.GetValues<ShapeKind>().Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(AllKinds))]
    public void DegenerateSizes_NeverThrow_ReturnEmpty(ShapeKind kind)
    {
        var sizes = new (double W, double H)[]
        {
            (0, 0), (0, 10), (10, 0), (-5, 10), (10, -5), (double.NaN, 10), (10, double.NaN),
            (double.PositiveInfinity, 10), (10, double.NegativeInfinity),
        };
        foreach (var (w, h) in sizes)
        {
            foreach (var corners in Enum.GetValues<CornerStyle>())
            {
                var s = new ShapeSpec { Kind = kind, Width = w, Height = h, Corners = corners, CornerRadius = 3 };
                var res = ShapeFactory.BuildDetailed(s);
                AssertWellFormed(res.Polylines);
                bool lineOk = kind == ShapeKind.Line && double.IsFinite(w) && w > 0;
                if (lineOk) Assert.Single(res.Polylines);
                else
                {
                    Assert.Empty(res.Polylines);
                    Assert.NotEmpty(res.Messages);
                }
                Assert.NotNull(ShapeFactory.Validate(s));
            }
        }
    }

    [Fact]
    public void NullSpec_IsHandled()
    {
        Assert.Empty(ShapeFactory.Build(null!));
        Assert.NotEmpty(ShapeFactory.Validate(null!));
        Assert.Equal(new double[4], ShapeFactory.EffectiveRectangleRadii(null!));
    }

    [Fact]
    public void TinyShapes_AreStillValid()
    {
        foreach (var kind in Enum.GetValues<ShapeKind>())
            foreach (var corners in Enum.GetValues<CornerStyle>())
            {
                var polys = ShapeFactory.Build(new ShapeSpec { Kind = kind, Width = 0.001, Height = 0.001, Corners = corners, CornerRadius = 0.0004 });
                AssertWellFormed(polys);
            }
    }

    public static IEnumerable<object[]> VariedSpecs()
    {
        foreach (var kind in Enum.GetValues<ShapeKind>())
            foreach (var corners in Enum.GetValues<CornerStyle>())
                foreach (var r in new[] { 0.0, 0.5, 4, 1e6 })
                    yield return new object[] { kind, corners, r };
    }

    [Theory]
    [MemberData(nameof(VariedSpecs))]
    public void AllShapes_WellFormed_InsideBox(ShapeKind kind, CornerStyle corners, double r)
    {
        var s = new ShapeSpec { Kind = kind, Width = 40, Height = 25, Corners = corners, CornerRadius = r, Sides = 7, SweepAngleDeg = 135, StartAngleDeg = 20, LineAngleDeg = 0 };
        var polys = ShapeFactory.Build(s, out var messages);
        Assert.NotNull(messages);
        AssertWellFormed(polys);
        Assert.NotEmpty(polys);
        var b = GeometryOps.Bounds(polys);
        Assert.True(b.MinX >= -1e-6 && b.MinY >= -1e-6 && b.MaxX <= 40 + 1e-6 && b.MaxY <= 25 + 1e-6, $"{kind} {corners} {r}: {b}");
    }

    [Fact]
    public void Build_DoesNotMutateSpec()
    {
        var s = new ShapeSpec { Width = 30, Height = 20, Corners = CornerStyle.Round, CornerRadii = new[] { 50.0, 1, 2, 3 }, Sides = -1 };
        var before = s.Clone();
        ShapeFactory.Build(s);
        Assert.Equal(before.CornerRadii, s.CornerRadii);
        Assert.Equal(before.Sides, s.Sides);
        Assert.Equal(before.Width, s.Width);
    }

    [Fact]
    public void Validate_DefaultSpecHasNoMessages()
    {
        foreach (var kind in Enum.GetValues<ShapeKind>())
            Assert.Empty(ShapeFactory.Validate(new ShapeSpec { Kind = kind }));
    }

    // ------------------------------------------------------------------ placement

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(37.5)]
    [InlineData(-120)]
    public void Place_RotatesAboutBoxCentre(double deg)
    {
        var local = ShapeFactory.Build(new ShapeSpec { Width = 30, Height = 20 });
        var placed = ShapeFactory.Place(local, 5, 7, 30, 20, deg);
        var pts = placed[0].Points;
        // Centroid of the rectangle corners stays at the box centre.
        Assert.Equal(5 + 15, pts.Average(q => q.X), 9);
        Assert.Equal(7 + 10, pts.Average(q => q.Y), 9);
        Assert.Equal(Area(local[0]), Area(placed[0]), 9);   // rigid motion keeps area and CCW orientation
        if (deg == 90)
        {
            var b = GeometryOps.Bounds(placed);
            Assert.Equal(20, b.Width, 9);
            Assert.Equal(30, b.Height, 9);
        }
    }
}
