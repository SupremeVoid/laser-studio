using LaserStudio.Core.Gcode;
using LaserStudio.Core.Grbl;
using LaserStudio.Core.Imaging;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Profiles;
using LaserStudio.Core.Project;
using LaserStudio.Core.Vector;

namespace LaserStudio.Tests;

public class StatusTests
{
    [Fact]
    public void ParsesDeviceStatus()
    {
        Assert.True(GrblStatus.TryParse("<Idle|WPos:1.500,-2.000,0.000|FS:0,0|Pn:Y|WCO:3.000,4.000,0.000>", out var s));
        Assert.Equal(MachineState.Idle, s.State);
        Assert.Equal(1.5, s.WPos!.Value.X, 3);
        Assert.Equal(-2, s.WPos!.Value.Y, 3);
        Assert.Equal(3, s.Wco!.Value.X, 3);
        Assert.Equal("Y", s.Pins);
    }

    [Fact]
    public void ParsesHoldSubStateAndBuffers()
    {
        Assert.True(GrblStatus.TryParse("<Hold:1|MPos:0,0,0|Bf:15,128|FS:500,800|Ov:100,100,100>", out var s));
        Assert.Equal(MachineState.Hold, s.State);
        Assert.Equal(1, s.SubState);
        Assert.Equal(15, s.PlannerBlocksFree);
        Assert.Equal(800, s.Spindle);
        Assert.Equal(100, s.SpindleOverride);
    }

    [Fact]
    public void RejectsGarbage() => Assert.False(GrblStatus.TryParse("ok", out _));
}

public class InterpreterTests
{
    [Fact]
    public void LinearMovesAndModalState()
    {
        var (segs, problems) = GcodeInterpreter.Run(new[] { "G21 G90", "M4 S500", "G0 X10 Y5", "G1 X20 F600", "G91 G1 Y5", "M5" });
        Assert.Empty(problems);
        Assert.Equal(3, segs.Count);
        Assert.True(segs[0].Rapid);
        Assert.False(segs[0].Burns);
        Assert.True(segs[1].Burns);
        Assert.Equal(new Pt(20, 10), segs[2].To);
    }

    [Fact]
    public void ArcIjEndsAtTarget()
    {
        var (segs, problems) = GcodeInterpreter.Run(new[] { "G0 X10 Y0", "G2 X0 Y-10 I-10 J0 F500" });
        Assert.Empty(problems);
        var last = segs[^1].To;
        Assert.Equal(0, last.X, 6);
        Assert.Equal(-10, last.Y, 6);
        // all points on radius 10
        foreach (var s in segs.Skip(1)) Assert.Equal(10, s.To.Length, 2);
    }

    [Fact]
    public void ArcRadiusFormatMatchesCenterFormat()
    {
        var (a, _) = GcodeInterpreter.Run(new[] { "G0 X0 Y0", "G2 X10 Y10 R10 F500" });
        var (b, _) = GcodeInterpreter.Run(new[] { "G0 X0 Y0", "G2 X10 Y10 I10 J0 F500" });
        var mida = a[a.Count / 2].To; var midb = b[b.Count / 2].To;
        Assert.Equal(midb.X, mida.X, 1);
        Assert.Equal(midb.Y, mida.Y, 1);
    }

    [Fact]
    public void FlagsUnsupportedCommands()
    {
        var (_, problems) = GcodeInterpreter.Run(new[] { "G28", "M7", "T1" });
        Assert.Contains(problems, p => p.Contains("G28"));
        Assert.Contains(problems, p => p.Contains("T1"));
    }

    [Fact]
    public void G10L20SetsOffset()
    {
        var it = new GcodeInterpreter(new Pt(12, 7));
        _ = it.Execute("G10 L20 P1 X0 Y0", 0).ToList();
        var seg = it.Execute("G0 X1 Y1", 1).Single();
        Assert.Equal(new Pt(13, 8), seg.To);
    }
}

public class EstimatorTests
{
    [Fact]
    public void TrapezoidMatchesHandCalculation()
    {
        // 10 mm at 10 mm/s with a=100: accel 0.1 s/0.5 mm each side, cruise 9 mm = 0.9 s → 1.1 s
        Assert.Equal(1.1, TimeEstimator.TrapezoidTime(10, 0, 10, 0, 100), 3);
    }

    [Fact]
    public void StraightLineSplitIntoSegmentsKeepsSpeed()
    {
        var m = new MachineConfig();
        var one = TimeEstimator.Analyze(new[] { "G1 X50 F600" }, m).TotalSeconds;
        var many = TimeEstimator.Analyze(Enumerable.Range(1, 50).Select(i => $"G1 X{i} F600").ToList(), m).TotalSeconds;
        Assert.Equal(one, many, 1);
        Assert.InRange(one, 5.0, 5.3); // 50 mm at 10 mm/s plus accel
    }

    [Fact]
    public void ReversalsCostTime()
    {
        var m = new MachineConfig();
        var zigzag = Enumerable.Range(0, 20).Select(i => $"G1 X{(i % 2 == 0 ? 10 : 0)} F1000").ToList();
        var t = TimeEstimator.Analyze(zigzag, m).TotalSeconds;
        Assert.True(t > 20 * 10 / (1000 / 60.0)); // slower than pure cruise
    }
}

public class WriterAndRasterTests
{
    private static readonly MachineConfig M = new();

    [Fact]
    public void WriterIsModalAndShort()
    {
        var w = new GcodeWriter();
        w.Header("t");
        w.Rapid(1, 1);
        w.Feed(2, 1, 500, 600);
        w.Feed(3, 1, 500, 600);
        w.Feed(3, 1, 500, 600); // zero length → skipped
        w.Footer(true);
        var l = w.Lines.ToList();
        Assert.Contains("G0X1Y1", l);
        Assert.Contains("G1X2S500F600", l);
        Assert.Contains("X3", l);
        Assert.All(l, x => Assert.True(x.Length <= 80));
        Assert.Equal("M2", l[^1]);
    }

    [Fact]
    public void BlankImageProducesNoBurn()
    {
        var img = new GrayImage(10, 10, Enumerable.Repeat((byte)255, 100).ToArray());
        var w = new GcodeWriter();
        w.Header("blank");
        RasterGenerator.Generate(w, img, new RasterOptions { X = 5, Y = 5, WidthMm = 10, HeightMm = 10 }, M);
        w.Footer(false);
        var a = TimeEstimator.Analyze(JobValidator.Clean(w.Lines), M);
        Assert.False(a.HasBurn);
    }

    [Fact]
    public void BlackSquareBurnsInsideBoundsWithCappedPower()
    {
        var img = new GrayImage(20, 20, Enumerable.Repeat((byte)0, 400).ToArray());
        var w = new GcodeWriter();
        w.Header("black");
        RasterGenerator.Generate(w, img, new RasterOptions { X = 10, Y = 10, WidthMm = 10, HeightMm = 10, PowerMaxPercent = 50, Mode = ImageMode.Threshold, LineIntervalMm = 0.5 }, M);
        w.Footer(false);
        var lines = JobValidator.Clean(w.Lines);
        var a = TimeEstimator.Analyze(lines, M);
        Assert.True(a.HasBurn);
        Assert.Equal(500, a.MaxSUsed, 0);
        Assert.InRange(a.BurnMinX, 9.99, 10.01);
        Assert.InRange(a.BurnMaxX, 19.99, 20.01);
        Assert.InRange(a.BurnMinY, 10, 10.5);
        Assert.InRange(a.BurnMaxY, 19.5, 20);
        Assert.True(a.MinX < 10, "overscan before the image");
        Assert.All(lines, l => Assert.True(l.Length <= 80));
        var rep = JobValidator.Validate(lines, a, M, new Pt(0, 0), 1000, true);
        Assert.False(rep.HasErrors, string.Join("; ", rep.Issues.Select(i => i.Message)));
    }

    [Fact]
    public void OverscanIsClampedToTravel()
    {
        var img = new GrayImage(10, 10, Enumerable.Repeat((byte)0, 100).ToArray());
        var w = new GcodeWriter();
        w.Header("edge");
        RasterGenerator.Generate(w, img, new RasterOptions { X = 0, Y = 0, WidthMm = 55, HeightMm = 5, LineIntervalMm = 0.5, Mode = ImageMode.Threshold }, M);
        w.Footer(false);
        var a = TimeEstimator.Analyze(JobValidator.Clean(w.Lines), M);
        Assert.True(a.MinX >= 0 && a.MaxX <= 55);
    }

    [Theory]
    [InlineData(ImageMode.FloydSteinberg)]
    [InlineData(ImageMode.JarvisJudiceNinke)]
    [InlineData(ImageMode.Stucki)]
    [InlineData(ImageMode.Atkinson)]
    [InlineData(ImageMode.Burkes)]
    [InlineData(ImageMode.Sierra3)]
    [InlineData(ImageMode.Sierra2)]
    [InlineData(ImageMode.SierraLite)]
    [InlineData(ImageMode.Bayer4)]
    [InlineData(ImageMode.Bayer8)]
    public void DitherPreservesMeanTone(ImageMode mode)
    {
        int n = 64;
        var dark = Enumerable.Repeat(0.5f, n * n).ToArray();
        var o = ImageProcessing.Render(dark, n, n, mode, new ImageAdjustments());
        Assert.All(o, v => Assert.True(v == 0 || v == 1));
        double mean = o.Average(v => v);
        double expected = mode == ImageMode.Atkinson ? 0.5 : 0.5; // Atkinson loses some error but stays close at 50 %
        Assert.InRange(mean, expected - 0.08, expected + 0.08);
    }

    [Fact]
    public void ToneCurveRespectsInvertAndWhiteClip()
    {
        var img = new GrayImage(2, 1, new byte[] { 0, 255 });
        var d = ImageProcessing.ToDarkness(img, new ImageAdjustments());
        Assert.Equal(1, d[0], 3);
        Assert.Equal(0, d[1], 3);
        var inv = ImageProcessing.ToDarkness(img, new ImageAdjustments { Invert = true, WhiteClip = 256 });
        Assert.Equal(0, inv[0], 3);
        Assert.Equal(1, inv[1], 3);
    }
}

public class VectorTests
{
    [Fact]
    public void SvgRectInMillimetres()
    {
        var r = SvgImporter.Parse("<svg xmlns='http://www.w3.org/2000/svg' width='20mm' height='10mm' viewBox='0 0 200 100'><rect x='0' y='0' width='100' height='50'/></svg>");
        Assert.Single(r.Polylines);
        var b = GeometryOps.Bounds(r.Polylines);
        Assert.Equal(0, b.MinX, 3);
        Assert.Equal(10, b.MaxX, 3);
        Assert.Equal(5, b.MinY, 3); // flipped: top half of the page → y 5..10
        Assert.Equal(10, b.MaxY, 3);
    }

    [Fact]
    public void SvgPathWithCurvesArcsAndTransforms()
    {
        var svg = "<svg xmlns='http://www.w3.org/2000/svg' width='100' height='100'><g transform='translate(10,10) scale(2)'>" +
                  "<path d='M0,0 L10,0 A5,5 0 0 1 10,10 C5,15 0,15 0,10 z'/></g><circle cx='50' cy='50' r='10'/></svg>";
        var r = SvgImporter.Parse(svg);
        Assert.Equal(2, r.Polylines.Count);
        Assert.All(r.Polylines, p => Assert.True(p.Closed));
        var circle = r.Polylines[1];
        double px = 25.4 / 96;
        foreach (var q in circle.Points) Assert.Equal(10 * px, Pt.Dist(q, new Pt(50 * px, 50 * px)), 2);
    }

    [Fact]
    public void PathTokenizerHandlesCompactNumbers()
    {
        var polys = SvgImporter.PathData("M0 0l10-5.5.5 10h-1.5e1z", 0.01);
        Assert.Single(polys);
        Assert.Equal(4, polys[0].Points.Count);
        Assert.Equal(new Pt(10.5, 4.5), polys[0].Points[2]);
    }

    [Fact]
    public void HatchFillsSquare()
    {
        var sq = new Polyline(new[] { new Pt(0, 0), new Pt(10, 0), new Pt(10, 10), new Pt(0, 10) }, true);
        var segs = GeometryOps.Hatch(new[] { sq }, 1, 0);
        Assert.Equal(10, segs.Count);
        Assert.All(segs, s => Assert.Equal(10, Pt.Dist(s.A, s.B), 6));
    }

    [Fact]
    public void HatchRespectsHoles()
    {
        var outer = new Polyline(new[] { new Pt(0, 0), new Pt(10, 0), new Pt(10, 10), new Pt(0, 10) }, true);
        var hole = new Polyline(new[] { new Pt(3, 3), new Pt(7, 3), new Pt(7, 7), new Pt(3, 7) }, true);
        var segs = GeometryOps.Hatch(new[] { outer, hole }, 1, 0);
        double total = segs.Sum(s => Pt.Dist(s.A, s.B));
        Assert.Equal(100 - 16, total, 6);
    }
}

public class SafetyTests
{
    private static readonly MachineConfig M = new();

    [Fact]
    public void OutOfBoundsIsAnError()
    {
        var lines = JobValidator.Clean(new[] { "G21 G90", "M4 S0", "G1 X60 Y10 S100 F500", "M5 S0" });
        var a = TimeEstimator.Analyze(lines, M);
        var r = JobValidator.Validate(lines, a, M, new Pt(0, 0), 1000, true);
        Assert.True(r.HasErrors);
    }

    [Fact]
    public void WorkOffsetIsIncludedInBounds()
    {
        var lines = JobValidator.Clean(new[] { "G0 X0 Y0", "M4 S0", "G1 X10 Y10 S100 F500", "M5 S0" });
        var a = TimeEstimator.Analyze(lines, M);
        Assert.False(JobValidator.Validate(lines, a, M, new Pt(40, 40), 1000, true).HasErrors);
        Assert.True(JobValidator.Validate(lines, a, M, new Pt(50, 40), 1000, true).HasErrors);
    }

    [Fact]
    public void PowerCapAndMissingM5AreErrors()
    {
        var lines = JobValidator.Clean(new[] { "M4", "G1 X10 S900 F500" });
        var a = TimeEstimator.Analyze(lines, M);
        var r = JobValidator.Validate(lines, a, M, new Pt(0, 0), 500, true);
        Assert.Contains(r.Issues, i => i.Message.Contains("exceeds the module cap"));
        Assert.Contains(r.Issues, i => i.Message.Contains("M5"));
    }

    [Fact]
    public void DwellWithM3IsRejected()
    {
        var lines = JobValidator.Clean(new[] { "M3 S500", "G4 P2", "M5" });
        var a = TimeEstimator.Analyze(lines, M);
        Assert.Contains(JobValidator.Validate(lines, a, M, new Pt(0, 0), 1000, true).Issues, i => i.Message.Contains("dwell"));
    }

    [Fact]
    public void SystemCommandsInJobsAreRejected()
    {
        var lines = JobValidator.Clean(new[] { "$H", "M5" });
        var a = TimeEstimator.Analyze(lines, M);
        Assert.True(JobValidator.Validate(lines, a, M, new Pt(0, 0), 1000, true).HasErrors);
    }

    [Fact]
    public void DryRunNeverEmitsLight()
    {
        var dry = JobValidator.MakeDryRun(new[] { "M4 S0", "G1 X10 S800 F500", "M3 S1000", "G1 X0", "M5" });
        Assert.DoesNotContain(dry, GrblController.CanEmitLight);
        var a = TimeEstimator.Analyze(dry, M);
        Assert.False(a.HasBurn);
        Assert.Equal(20, a.BurnLengthMm + a.TravelLengthMm, 6);
    }

    [Theory]
    [InlineData("G1 X1 S100", true)]
    [InlineData("M3", true)]
    [InlineData("M4 S0", true)]
    [InlineData("G1 X5 S0", false)]
    [InlineData("M5 S0", false)]
    [InlineData("$J=G91 X1 F100", false)]
    public void CanEmitLightDetection(string line, bool expected) => Assert.Equal(expected, GrblController.CanEmitLight(line));

    [Theory]
    [InlineData("PVC sheet", true)]
    [InlineData("Faux leather", true)]
    [InlineData("Basswood", false)]
    public void MaterialBlockList(string material, bool blocked) => Assert.Equal(blocked, MaterialSafety.Check(material).Blocked);

    [Fact]
    public void ProfileRulesRejectTooFast()
    {
        var p = new MaterialProfile { Name = "x", ModuleId = "m", SpeedMmMin = 5000, PowerMaxPercent = 50 };
        Assert.Contains(ProfileRules.Validate(p, M, LaserModule.Strong()), e => e.Contains("Speed"));
    }

    [Fact]
    public void DefaultProfilesAreValid()
    {
        var lib = ProfileLibrary.CreateDefault();
        foreach (var p in lib.Profiles)
            Assert.Empty(ProfileRules.Validate(p, M, lib.Module(p.ModuleId)));
    }

    [Fact]
    public void TestGridFitsWorkArea()
    {
        var w = new GcodeWriter();
        w.Header("grid");
        var o = new TestGridOptions();
        TestPatternGenerator.PowerSpeedGrid(w, o, M);
        w.Footer(true);
        var lines = JobValidator.Clean(w.Lines);
        var a = TimeEstimator.Analyze(lines, M);
        var r = JobValidator.Validate(lines, a, M, new Pt(0, 0), 1000, true);
        Assert.False(r.HasErrors, string.Join("; ", r.Issues.Select(i => i.Message)));
        Assert.Equal(1000, a.MaxSUsed, 0);
    }

    [Fact]
    public void JobBuilderBuildsMixedDesign()
    {
        var img = new ImageItem { Name = "img", Source = new GrayImage(4, 4, Enumerable.Repeat((byte)0, 16).ToArray()), X = 5, Y = 5, Width = 10, Height = 10, Profile = new MaterialProfile { Operation = Operation.Image, ImageMode = ImageMode.Threshold, PowerMaxPercent = 60 } };
        var vec = new VectorItem { Name = "sq", Paths = new() { new Polyline(new[] { new Pt(0, 0), new Pt(1, 0), new Pt(1, 1), new Pt(0, 1) }, true) }, X = 20, Y = 20, Width = 10, Height = 10, Profile = new MaterialProfile { Operation = Operation.Line, PowerMaxPercent = 70 } };
        var lines = JobBuilder.Generate(new DesignItem[] { img, vec }, M, "mix", true, new Pt(0, 0));
        var job = JobBuilder.Build(lines, M, new Pt(0, 0), 1000, true, dryRun: false);
        Assert.False(job.Report.HasErrors, string.Join("; ", job.Report.Issues.Select(i => i.Message)));
        Assert.Equal(700, job.Analysis.MaxSUsed, 0);
        var dry = JobBuilder.Build(lines, M, new Pt(0, 0), 1000, true, dryRun: true);
        Assert.False(dry.Analysis.HasBurn);
    }
}
