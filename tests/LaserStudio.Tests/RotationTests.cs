using LaserStudio.Core.Gcode;
using LaserStudio.Core.Imaging;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Profiles;
using LaserStudio.Core.Project;
using LaserStudio.Core.Vector;

namespace LaserStudio.Tests;

/// <summary>Free rotation of design items (DesignItem.RotationDeg) in JobBuilder.Generate.</summary>
public class RotationTests
{
    private static readonly MachineConfig M = new();

    private static MaterialProfile LineProfile() => new() { Name = "line", Operation = Operation.Line, SpeedMmMin = 600, PowerMaxPercent = 50 };
    private static MaterialProfile FillProfile() => new() { Name = "fill", Operation = Operation.Fill, SpeedMmMin = 600, PowerMaxPercent = 50, LineIntervalMm = 0.2 };
    private static MaterialProfile ImageProfile() => new()
    {
        Name = "img", Operation = Operation.Image, ImageMode = ImageMode.Threshold, SpeedMmMin = 800,
        PowerMaxPercent = 50, LineIntervalMm = 0.1, OverscanMm = 0,
    };

    private static VectorItem Rect(double x, double y, double w, double h, double rot, MaterialProfile? p = null) => new()
    {
        Name = "rect",
        Paths = new() { new Polyline(new[] { new Pt(0, 0), new Pt(1, 0), new Pt(1, 1), new Pt(0, 1) }, true) },
        X = x, Y = y, Width = w, Height = h, LockAspect = false, RotationDeg = rot, Profile = p ?? LineProfile(),
    };

    private static ImageItem Img(GrayImage src, double x, double y, double w, double h, double rot, bool invert = false) => new()
    {
        Name = "img", Source = src, X = x, Y = y, Width = w, Height = h, LockAspect = false, RotationDeg = rot,
        Profile = ImageProfile(), Adjust = new ImageAdjustments { Invert = invert },
    };

    private static JobAnalysis Analyze(params DesignItem[] items)
    {
        var lines = JobBuilder.Generate(items, M, "rot", false, new Pt(0, 0));
        return TimeEstimator.Analyze(JobValidator.WithSafePreamble(lines), M);
    }

    // ---------------- geometry helpers ----------------

    [Fact]
    public void GeometryRotateIsCounterClockwiseAboutCentre()
    {
        var p = GeometryOps.Rotate(new Pt(2, 1), 90, new Pt(1, 1));
        Assert.Equal(1, p.X, 9);
        Assert.Equal(2, p.Y, 9);
        var polys = GeometryOps.Rotate(new[] { new Polyline(new[] { new Pt(2, 1) }, false) }, 180, new Pt(1, 1));
        Assert.Equal(0, polys[0].Points[0].X, 9);
        Assert.Equal(1, polys[0].Points[0].Y, 9);
    }

    [Fact]
    public void ZeroRotationKeepsCoordinatesBitIdentical()
    {
        var src = new[] { new Polyline(new[] { new Pt(0.1, 0.2), new Pt(3.3, 4.7) }, true) };
        foreach (var a in new[] { 0.0, 360, -720 })
        {
            var r = GeometryOps.Rotate(src, a, new Pt(5, 5));
            Assert.Equal(src[0].Points, r[0].Points);
            Assert.True(r[0].Closed);
        }
    }

    [Theory]
    [InlineData(0, 10, 10, 20, 30)]
    [InlineData(90, 5, 15, 25, 25)]
    [InlineData(180, 10, 10, 20, 30)]
    [InlineData(-90, 5, 15, 25, 25)]
    public void RotatedBoundsOfItem(double rot, double minX, double minY, double maxX, double maxY)
    {
        var it = Rect(10, 10, 10, 20, rot);
        var b = it.RotatedBounds;
        Assert.Equal(minX, b.MinX, 9);
        Assert.Equal(minY, b.MinY, 9);
        Assert.Equal(maxX, b.MaxX, 9);
        Assert.Equal(maxY, b.MaxY, 9);
    }

    [Fact]
    public void RotatedBoundsAt45Degrees()
    {
        var b = Rect(20, 20, 10, 10, 45).RotatedBounds;
        double h = 5 * Math.Sqrt(2);
        Assert.Equal(25 - h, b.MinX, 9);
        Assert.Equal(25 + h, b.MaxX, 9);
        Assert.Equal(25 - h, b.MinY, 9);
        Assert.Equal(25 + h, b.MaxY, 9);
    }

    // ---------------- vectors ----------------

    [Fact]
    public void VectorZeroRotationProducesByteIdenticalGcode()
    {
        // Reference: exactly what JobBuilder.Generate emitted before rotation support existed.
        var item = Rect(10, 12, 15, 8, 0);
        var w = new GcodeWriter();
        w.Header("ref");
        w.Comment($"{item.Name} – {item.Profile.Name}");
        VectorGenerator.GenerateLines(w, item.Placed(), new VectorOptions
        {
            SpeedMmMin = item.Profile.SpeedMmMin, PowerPercent = item.Profile.PowerMaxPercent, Passes = item.Profile.Passes,
            LineIntervalMm = item.Profile.LineIntervalMm, HatchAngleDeg = item.Profile.HatchAngleDeg, CrossHatch = item.Profile.CrossHatch,
        }, M);
        w.Footer(false);
        var expected = JobValidator.Clean(w.Lines);

        Assert.Equal(expected, JobBuilder.Generate(new DesignItem[] { item }, M, "ref", false, new Pt(0, 0)));
        item.RotationDeg = 360;
        Assert.Equal(expected, JobBuilder.Generate(new DesignItem[] { item }, M, "ref", false, new Pt(0, 0)));
    }

    [Fact]
    public void Vector90DegreesBurnsRotatedBox()
    {
        var a = Analyze(Rect(10, 10, 10, 20, 90));
        Assert.True(a.HasBurn);
        Assert.Equal(5, a.BurnMinX, 3);
        Assert.Equal(25, a.BurnMaxX, 3);
        Assert.Equal(15, a.BurnMinY, 3);
        Assert.Equal(25, a.BurnMaxY, 3);
    }

    [Fact]
    public void Vector45DegreesBurnsDiamond()
    {
        var item = Rect(20, 20, 10, 10, 45);
        var a = Analyze(item);
        double h = 5 * Math.Sqrt(2);
        Assert.Equal(25 - h, a.BurnMinX, 2);
        Assert.Equal(25 + h, a.BurnMaxX, 2);
        Assert.Equal(25 - h, a.BurnMinY, 2);
        Assert.Equal(25 + h, a.BurnMaxY, 2);
        // The rotated corners are at the diamond tips, e.g. (25, 25 - h).
        Assert.Contains(a.Segments, s => s.Burns && (Pt.Dist(s.To, new Pt(25, 25 - h)) < 1e-3 || Pt.Dist(s.From, new Pt(25, 25 - h)) < 1e-3));
        // PlacedRotated matches what is burned; Placed stays unrotated.
        Assert.Equal(20, GeometryOps.Bounds(item.Placed()).MinX, 9);
        Assert.Equal(25 - h, GeometryOps.Bounds(item.PlacedRotated()).MinX, 9);
    }

    [Fact]
    public void VectorFillRotatedStaysInsideRotatedShape()
    {
        var a = Analyze(Rect(20, 20, 10, 10, 45, FillProfile()));
        double h = 5 * Math.Sqrt(2);
        Assert.True(a.HasBurn);
        foreach (var s in a.Segments.Where(s => s.Burns))
            foreach (var p in new[] { s.From, s.To })
                Assert.True(Math.Abs(p.X - 25) + Math.Abs(p.Y - 25) <= h + 1e-3, $"fill point {p} outside the rotated square");
    }

    [Fact]
    public void MirrorIsAppliedBeforeRotation()
    {
        // An L-shaped open path: mirrored in X then rotated 90° CCW.
        var item = new VectorItem
        {
            Name = "L", Paths = new() { new Polyline(new[] { new Pt(0, 1), new Pt(0, 0), new Pt(1, 0) }, false) },
            X = 0, Y = 0, Width = 10, Height = 10, MirrorX = true, RotationDeg = 90, Profile = LineProfile(),
        };
        var pts = item.PlacedRotated()[0].Points;
        // Mirrored: (10,10),(10,0),(0,0). Rotated 90° about (5,5): (x,y) -> (10-y, x).
        Assert.Equal(new Pt(0, 10), Round(pts[0]));
        Assert.Equal(new Pt(10, 10), Round(pts[1]));
        Assert.Equal(new Pt(10, 0), Round(pts[2]));
    }

    private static Pt Round(Pt p) => new(Math.Round(p.X, 6), Math.Round(p.Y, 6));

    // ---------------- GrayImage.Rotate ----------------

    [Fact]
    public void GrayImageRotateMultiplesOf90AreExact()
    {
        var img = new GrayImage(3, 2, new byte[] { 1, 2, 3, 4, 5, 6 });
        var r90 = img.Rotate(90);
        Assert.Equal(2, r90.Width);
        Assert.Equal(3, r90.Height);
        // CCW as displayed: the top-right pixel (3) moves to the top-left.
        Assert.Equal(new byte[] { 3, 6, 2, 5, 1, 4 }, r90.Pixels);
        Assert.Equal(img.Rotate90Clockwise().Pixels, img.Rotate(-90).Pixels);
        Assert.Equal(new byte[] { 6, 5, 4, 3, 2, 1 }, img.Rotate(180).Pixels);
        Assert.Equal(img.Pixels, img.Rotate(0).Pixels);
        Assert.Equal(img.Pixels, img.Rotate(360).Pixels);
        Assert.Null(img.Rotate(0).Mask);
    }

    [Fact]
    public void GrayImageRotate45MasksTheCorners()
    {
        var img = new GrayImage(20, 20, Enumerable.Repeat((byte)0, 400).ToArray());
        var r = img.Rotate(45);
        Assert.Equal(29, r.Width); // ceil(20·√2) = 29
        Assert.Equal(29, r.Height);
        Assert.NotNull(r.Mask);
        Assert.Equal(0, r.Mask![0]);                // corner of the bounding box: outside the artwork
        Assert.Equal(255, r[0, 0]);                 // …and white
        Assert.Equal(255, r.Mask[14 * 29 + 14]);    // centre: fully inside
        Assert.Equal(0, r[14, 14]);                 // …and still black
    }

    [Fact]
    public void GrayImageRotateDirectionIsCounterClockwise()
    {
        // Black left half, rotated by just over 90° through the general (bilinear) path.
        var px = new byte[20 * 20];
        for (int y = 0; y < 20; y++) for (int x = 0; x < 20; x++) px[y * 20 + x] = (byte)(x < 10 ? 0 : 255);
        var r = new GrayImage(20, 20, px).Rotate(90.0001);
        // Left half rotated CCW by 90° = bottom half.
        int w = r.Width, h = r.Height;
        Assert.True(r[w / 2, h - 3] < 64, "bottom should be black");
        Assert.True(r[w / 2, 2] > 192, "top should be white");
    }

    [Fact]
    public void MaskSurvivesResampleAndFlip()
    {
        var r = new GrayImage(10, 10, Enumerable.Repeat((byte)0, 100).ToArray()).Rotate(30);
        Assert.NotNull(r.Resample(5, 5).Mask);
        Assert.NotNull(r.Resample(50, 50).Mask);
        Assert.NotNull(r.FlipHorizontal().Mask);
        Assert.NotNull(r.FlipVertical().Mask);
        Assert.NotNull(r.Clone().Mask);
        var d = ImageProcessing.ToDarkness(r, new ImageAdjustments { Invert = true });
        Assert.Equal(0f, d[0]); // masked corner never burns, even inverted
    }

    // ---------------- images in JobBuilder ----------------

    private static GrayImage LeftBlackHalf(int w = 20, int h = 20)
    {
        var px = new byte[w * h];
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) px[y * w + x] = (byte)(x < w / 2 ? 0 : 255);
        return new GrayImage(w, h, px);
    }

    [Fact]
    public void ImageZeroRotationProducesByteIdenticalGcode()
    {
        var item = Img(LeftBlackHalf(), 10, 10, 10, 10, 0);
        var p = item.Profile;
        var w = new GcodeWriter();
        w.Header("ref");
        w.Comment($"{item.Name} – {p.Name}");
        RasterGenerator.Generate(w, item.Source, new RasterOptions
        {
            X = item.X, Y = item.Y, WidthMm = item.Width, HeightMm = item.Height,
            LineIntervalMm = p.LineIntervalMm, SpeedMmMin = p.SpeedMmMin,
            PowerMinPercent = p.PowerMinPercent, PowerMaxPercent = p.PowerMaxPercent,
            Passes = p.Passes, Bidirectional = p.Bidirectional, OverscanMm = p.OverscanMm,
            ScanOffsetMm = p.ScanOffsetMm, Mode = p.ImageMode, Adjust = item.Adjust,
            ClampMinX = 0, ClampMaxX = M.TravelX,
        }, M);
        w.Footer(false);
        Assert.Equal(JobValidator.Clean(w.Lines), JobBuilder.Generate(new DesignItem[] { item }, M, "ref", false, new Pt(0, 0)));
    }

    [Fact]
    public void Image90DegreesMovesLeftHalfToBottom()
    {
        var a = Analyze(Img(LeftBlackHalf(), 10, 10, 10, 10, 90));
        Assert.True(a.HasBurn);
        Assert.InRange(a.BurnMinX, 9.8, 10.2);
        Assert.InRange(a.BurnMaxX, 19.8, 20.2);
        Assert.InRange(a.BurnMinY, 9.8, 10.2);
        Assert.InRange(a.BurnMaxY, 14.6, 15.2);
    }

    [Fact]
    public void Image45DegreesBurnsOnlyInsideTheRotatedImage()
    {
        // White image, inverted → everything inside burns; the AABB corners must still stay unburned.
        var white = new GrayImage(20, 20, Enumerable.Repeat((byte)255, 400).ToArray());
        var a = Analyze(Img(white, 20, 20, 10, 10, 45, invert: true));
        double h = 5 * Math.Sqrt(2);
        Assert.True(a.HasBurn);
        Assert.InRange(a.BurnMinX, 25 - h - 0.3, 25 - h + 0.5);
        Assert.InRange(a.BurnMaxX, 25 + h - 0.5, 25 + h + 0.3);
        Assert.InRange(a.BurnMinY, 25 - h - 0.3, 25 - h + 0.5);
        Assert.InRange(a.BurnMaxY, 25 + h - 0.5, 25 + h + 0.3);
        foreach (var s in a.Segments.Where(s => s.Burns))
            foreach (var p in new[] { s.From, s.To })
                Assert.True(Math.Abs(p.X - 25) + Math.Abs(p.Y - 25) <= h + 0.3, $"burn at {p} outside the rotated image");
    }

    [Fact]
    public void RotatedImageJobValidates()
    {
        var lines = JobBuilder.Generate(new DesignItem[] { Img(LeftBlackHalf(), 15, 15, 12, 8, 30) }, M, "rot", true, new Pt(0, 0));
        var job = JobBuilder.Build(lines, M, new Pt(0, 0), 1000, true, dryRun: false);
        Assert.False(job.Report.HasErrors, string.Join("; ", job.Report.Issues.Select(i => i.Message)));
        Assert.True(job.Analysis.HasBurn);
    }
}
