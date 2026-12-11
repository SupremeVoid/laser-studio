using LaserStudio.Core.Gcode;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Profiles;
using LaserStudio.Core.Project;
using LaserStudio.Core.Vector;

namespace LaserStudio.Tests;

/// <summary>Material containment (MaterialCheck / JobBuilder.Build material), start position and G54 enforcement.</summary>
public class MaterialTests
{
    private static readonly MachineConfig M = new();

    /// <summary>Program burning straight lines; each tuple is a burn from (x0,y0) to (x1,y1).</summary>
    private static List<string> Burns(params (double X0, double Y0, double X1, double Y1)[] lines)
    {
        var o = new List<string> { "M4 S500" };
        foreach (var (x0, y0, x1, y1) in lines)
        {
            o.Add(FormattableString.Invariant($"G0 X{x0} Y{y0}"));
            o.Add(FormattableString.Invariant($"G1 X{x1} Y{y1} F600"));
        }
        o.Add("M5 S0");
        return o;
    }

    private static JobAnalysis Analyze(List<string> lines) => TimeEstimator.Analyze(lines, M);

    private static MaterialPiece RectMat(double x = 0, double y = 0, double w = 20, double h = 20, double margin = 0) =>
        new() { X = x, Y = y, Width = w, Height = h, EdgeMarginMm = margin, Shape = MaterialShape.Rectangle };

    private static string Messages(ValidationReport r) => string.Join(" | ", r.Issues.Select(i => $"{i.Severity}: {i.Message}"));

    // ---------------- MaterialCheck.Analyze ----------------

    [Fact]
    public void AllInsideHasNoOutside()
    {
        var mr = MaterialCheck.Analyze(Analyze(Burns((2, 2, 18, 2), (2, 2, 2, 18))), RectMat(margin: 1));
        Assert.False(mr.HasOutside);
        Assert.False(mr.LeavesMaterial);
        Assert.True(mr.TouchesMaterial);
        Assert.Equal(0, mr.MaxOvershootMm, 9);
        Assert.Empty(mr.OutsideSegments);
        Assert.Null(mr.OutsideBounds);
        Assert.Equal(32, mr.TotalBurnLengthMm, 6);
    }

    [Fact]
    public void PartialOverlapReportsPortionOutside()
    {
        var mr = MaterialCheck.Analyze(Analyze(Burns((10, 10, 25, 10))), RectMat());
        Assert.True(mr.HasOutside);
        Assert.True(mr.TouchesMaterial);
        Assert.Equal(5, mr.OutsideBurnLengthMm, 6);
        Assert.Equal(5, mr.BeyondEdgeBurnLengthMm, 6);
        Assert.Equal(5, mr.MaxOvershootMm, 6);
        Assert.Equal(5, mr.MaxBeyondEdgeMm, 6);
        Assert.Equal(10, mr.OnMaterialBurnLengthMm, 6);
        var seg = Assert.Single(mr.OutsideSegments);
        Assert.Equal(20, seg.From.X, 6);
        Assert.Equal(25, seg.To.X, 6);
        Assert.True(seg.Burns);
        Assert.Equal(new Rect(20, 10, 25, 10), Round(mr.OutsideBounds!.Value));
    }

    [Fact]
    public void SegmentCrossingTheWholeMaterialGivesTwoOutsidePieces()
    {
        var mr = MaterialCheck.Analyze(Analyze(Burns((-3, 10, 24, 10))), RectMat(x: 0, w: 20));
        Assert.Equal(2, mr.OutsideSegments.Count);
        Assert.Equal(7, mr.OutsideBurnLengthMm, 6);
        Assert.Equal(4, mr.MaxOvershootMm, 6);
        Assert.Equal(new Rect(-3, 10, 24, 10), Round(mr.OutsideBounds!.Value));
    }

    [Fact]
    public void EdgeMarginShrinksTheUsableArea()
    {
        // Burn reaches x = 19.5 on a 20 mm wide piece with a 1 mm margin: on the material, but 0.5 mm into the margin.
        var mr = MaterialCheck.Analyze(Analyze(Burns((10, 10, 19.5, 10))), RectMat(margin: 1));
        Assert.True(mr.HasOutside);
        Assert.False(mr.LeavesMaterial);
        Assert.Equal(0.5, mr.MaxOvershootMm, 6);
        Assert.Equal(0.5, mr.OutsideBurnLengthMm, 6);
        Assert.Equal(0, mr.MaxBeyondEdgeMm, 9);
        var r = new ValidationReport();
        MaterialCheck.AddIssues(r, mr);
        var w = Assert.Single(r.Issues);
        Assert.Equal(IssueSeverity.Warning, w.Severity);
        Assert.Contains("edge margin", w.Message);
    }

    [Fact]
    public void DiagonalOvershootIsEuclidean()
    {
        // Ends 3 mm right and 4 mm above the corner (20,20): 5 mm away from the material.
        var mr = MaterialCheck.Analyze(Analyze(Burns((10, 10, 23, 24))), RectMat());
        Assert.Equal(5, mr.MaxOvershootMm, 6);
    }

    [Fact]
    public void EllipseMaterial()
    {
        // Ellipse centred (10,5), half axes 10 × 5.
        var mat = new MaterialPiece { X = 0, Y = 0, Width = 20, Height = 10, EdgeMarginMm = 0, Shape = MaterialShape.Ellipse };
        // Centre → (22,5): leaves at x = 20, ends 2 mm beyond the edge.
        var mr = MaterialCheck.Analyze(Analyze(Burns((10, 5, 22, 5))), mat);
        Assert.Equal(2, mr.OutsideBurnLengthMm, 6);
        Assert.Equal(2, mr.MaxOvershootMm, 4);
        Assert.Equal(20, mr.OutsideSegments[0].From.X, 6);

        // Near the bounding-box corner: inside the rectangle, outside the ellipse.
        var corner = MaterialCheck.Analyze(Analyze(Burns((10, 5, 12, 5), (18, 9, 19, 9))), mat);
        Assert.Equal(1, corner.OutsideBurnLengthMm, 6);
        Assert.True(corner.MaxOvershootMm > 0.5 && corner.MaxOvershootMm < 3, $"overshoot {corner.MaxOvershootMm}");
        var rect = MaterialCheck.Analyze(Analyze(Burns((10, 5, 12, 5), (18, 9, 19, 9))), RectMat(0, 0, 20, 10));
        Assert.False(rect.HasOutside);
    }

    [Fact]
    public void EllipseWithMargin()
    {
        var mat = new MaterialPiece { X = 0, Y = 0, Width = 20, Height = 10, EdgeMarginMm = 1, Shape = MaterialShape.Ellipse };
        // Top of the ellipse is y = 10; with a 1 mm margin the usable top is y = 9.
        var mr = MaterialCheck.Analyze(Analyze(Burns((10, 5, 10, 9.5))), mat);
        Assert.Equal(0.5, mr.OutsideBurnLengthMm, 6);
        Assert.Equal(0.5, mr.MaxOvershootMm, 4);
        Assert.False(mr.LeavesMaterial);
    }

    [Fact]
    public void ZeroOverlapIsDetected()
    {
        var mr = MaterialCheck.Analyze(Analyze(Burns((30, 30, 40, 30))), RectMat());
        Assert.False(mr.TouchesMaterial);
        Assert.Equal(10, mr.OutsideBurnLengthMm, 6);
        var r = new ValidationReport();
        MaterialCheck.AddIssues(r, mr);
        Assert.True(r.HasErrors);
        Assert.Contains(r.Issues, i => i.Severity == IssueSeverity.Error && i.Message.Contains("does not touch the material at all"));
    }

    [Fact]
    public void TravelMovesOutsideAreIgnored()
    {
        // G0 to (50,50) and back: only burns count.
        var lines = new List<string> { "G0 X50 Y50", "M4 S500", "G0 X5 Y5", "G1 X10 F600", "M5" };
        var mr = MaterialCheck.Analyze(Analyze(lines), RectMat());
        Assert.False(mr.HasOutside);
    }

    [Fact]
    public void WorkOffsetConvertsToMachineCoordinates()
    {
        // Work origin at machine (10,10); material given in MACHINE coordinates at 10..30.
        var a = Analyze(Burns((0, 0, 15, 0)));
        var mr = MaterialCheck.Analyze(a, RectMat(10, 10, 20, 20), new Pt(10, 10));
        Assert.False(mr.HasOutside);
        // Same material taken as work coordinates: the burn starts 10 mm left of it.
        var mrWork = MaterialCheck.Analyze(a, RectMat(10, 10, 20, 20));
        Assert.True(mrWork.HasOutside);
    }

    [Fact]
    public void MaterialSmallerThanTwiceItsMarginHasNoUsableArea()
    {
        var mr = MaterialCheck.Analyze(Analyze(Burns((1, 1, 2, 1))), RectMat(0, 0, 3, 3, margin: 2));
        Assert.True(mr.UsableAreaEmpty);
        Assert.True(mr.HasOutside);
        var r = new ValidationReport();
        MaterialCheck.AddIssues(r, mr);
        Assert.Contains(r.Issues, i => i.Message.Contains("no usable area"));
    }

    // ---------------- JobBuilder.Build integration ----------------

    private static List<string> SquareJob(double x, double y, double size)
    {
        var item = new VectorItem
        {
            Name = "sq", Paths = new() { new Polyline(new[] { new Pt(0, 0), new Pt(1, 0), new Pt(1, 1), new Pt(0, 1) }, true) },
            X = x, Y = y, Width = size, Height = size,
            Profile = new MaterialProfile { Name = "l", Operation = Operation.Line, SpeedMmMin = 600, PowerMaxPercent = 40 },
        };
        return JobBuilder.Generate(new DesignItem[] { item }, M, "sq", false, new Pt(0, 0));
    }

    [Fact]
    public void BuildWithoutMaterialAddsInfoAndNoReport()
    {
        var job = JobBuilder.Build(SquareJob(5, 5, 10), M, new Pt(0, 0), 1000, true, dryRun: false);
        Assert.Null(job.MaterialReport);
        Assert.Contains(job.Report.Issues, i => i.Severity == IssueSeverity.Info && i.Message.Contains("No material placed"));
        Assert.False(job.Report.HasErrors, Messages(job.Report));
    }

    [Fact]
    public void BuildWithMaterialInsideIsClean()
    {
        var job = JobBuilder.Build(SquareJob(5, 5, 10), M, new Pt(0, 0), 1000, true, false, RectMat(0, 0, 30, 30, 1));
        Assert.NotNull(job.MaterialReport);
        Assert.False(job.MaterialReport!.HasOutside);
        Assert.DoesNotContain(job.Report.Issues, i => i.Message.Contains("material", StringComparison.OrdinalIgnoreCase) && i.Severity != IssueSeverity.Info);
        Assert.DoesNotContain(job.Report.Issues, i => i.Message.Contains("No material placed"));
        Assert.False(job.Report.HasErrors, Messages(job.Report));
    }

    [Fact]
    public void BuildWarnsProminentlyWhenLeavingMaterial()
    {
        // Square 5..25 on a 0..20 piece: right and top edges are 5 mm outside.
        var job = JobBuilder.Build(SquareJob(5, 5, 20), M, new Pt(0, 0), 1000, true, false, RectMat());
        var mr = job.MaterialReport!;
        Assert.Equal(Math.Sqrt(50), mr.MaxBeyondEdgeMm, 3); // corner (25,25) vs material corner (20,20)
        Assert.Equal(5 + 20 + 20 + 5, mr.BeyondEdgeBurnLengthMm, 3); // bottom 5, right 20, top 20, left 5
        var first = job.Report.Issues[0];
        Assert.Equal(IssueSeverity.Warning, first.Severity);
        Assert.Contains("Engraving leaves the material by up to", first.Message);
        Assert.Contains("check placement", first.Message);
        Assert.False(job.Report.HasErrors, Messages(job.Report));
    }

    [Fact]
    public void BuildErrorsWhenJobMissesMaterial()
    {
        var job = JobBuilder.Build(SquareJob(30, 30, 10), M, new Pt(0, 0), 1000, true, false, RectMat());
        Assert.True(job.Report.HasErrors);
        Assert.Contains(job.Report.Issues, i => i.Severity == IssueSeverity.Error && i.Message.Contains("does not touch the material at all"));
        Assert.False(job.MaterialReport!.TouchesMaterial);
    }

    [Fact]
    public void DryRunStillChecksMaterialAgainstTheRealProgram()
    {
        var lines = SquareJob(30, 30, 10);
        var dry = JobBuilder.Build(lines, M, new Pt(0, 0), 1000, true, true, RectMat());
        Assert.True(dry.DryRun);
        Assert.False(dry.Analysis.HasBurn);          // the streamed program cannot burn…
        Assert.NotNull(dry.MaterialReport);           // …but the material check used the real one
        Assert.False(dry.MaterialReport!.TouchesMaterial);
        Assert.Equal(40, dry.MaterialReport.TotalBurnLengthMm, 3);
        Assert.True(dry.Report.HasErrors);

        var partial = JobBuilder.Build(SquareJob(5, 5, 20), M, new Pt(0, 0), 1000, true, true, RectMat());
        Assert.True(partial.MaterialReport!.LeavesMaterial);
        Assert.Contains(partial.Report.Issues, i => i.Severity == IssueSeverity.Warning && i.Message.Contains("leaves the material"));
    }

    [Fact]
    public void MaterialFollowsEllipseInBuild()
    {
        // 10 mm square centred in a 20 mm round piece: corners at distance 7.07 from the centre, radius 10 → inside.
        var round = new MaterialPiece { X = 0, Y = 0, Width = 20, Height = 20, EdgeMarginMm = 0.5, Shape = MaterialShape.Ellipse };
        var ok = JobBuilder.Build(SquareJob(5, 5, 10), M, new Pt(0, 0), 1000, true, false, round);
        Assert.False(ok.MaterialReport!.HasOutside);
        // 16 mm square: corners at 11.3 mm from the centre → outside the disc.
        var bad = JobBuilder.Build(SquareJob(2, 2, 16), M, new Pt(0, 0), 1000, true, false, round);
        Assert.True(bad.MaterialReport!.LeavesMaterial);
        Assert.Equal(Math.Sqrt(128) - 10, bad.MaterialReport.MaxBeyondEdgeMm, 3);
    }

    // ---------------- start position (#10/#18) ----------------

    [Fact]
    public void BuildAnalysesFirstMoveFromRealStartPosition()
    {
        var lines = SquareJob(5, 5, 10);
        var unknown = JobBuilder.Build(lines, M, new Pt(0, 0), 1000, true, false, null);
        var known = JobBuilder.Build(lines, M, new Pt(0, 0), 1000, true, false, null, new Pt(40, 40));
        var firstMove = known.Analysis.Segments.First(s => s.Length > 0);
        Assert.Equal(new Pt(40, 40), firstMove.From);
        Assert.Equal(new Pt(0, 0), unknown.Analysis.Segments.First(s => s.Length > 0).From);
        Assert.NotEqual(unknown.Analysis.TotalSeconds, known.Analysis.TotalSeconds);
        Assert.Equal(unknown.Lines, known.Lines);
    }

    [Fact]
    public void TimeEstimatorAcceptsStartPosition()
    {
        var a = TimeEstimator.Analyze(new[] { "G0 X10 Y0" }, M, new Pt(10, 0));
        Assert.Equal(0, a.TotalSeconds, 9);
        var b = TimeEstimator.Analyze(new[] { "G0 X10 Y0" }, M);
        Assert.True(b.TotalSeconds > 0);
    }

    [Fact]
    public void StartPositionIsClampedIntoTravel()
    {
        // Head reported slightly outside the travel (e.g. after a pull-off): never by itself a bounds error.
        var job = JobBuilder.Build(SquareJob(5, 5, 10), M, new Pt(0, 0), 1000, true, false, null, new Pt(-0.8, 60));
        Assert.False(job.Report.HasErrors, Messages(job.Report));
        var from = job.Analysis.Segments.First(s => s.Length > 0).From;
        Assert.Equal(new Pt(0, 55), from);
        // With a work offset the clamp is in work coordinates: machine 0..55 = work -10..45.
        Assert.Equal(new Pt(-10, 45), JobBuilder.ClampStart(new Pt(-20, 99), M, new Pt(10, 10)));
        Assert.Equal(new Pt(0, 0), JobBuilder.ClampStart(null, M, new Pt(10, 10)));
        Assert.Equal(new Pt(0, 0), JobBuilder.ClampStart(new Pt(double.NaN, 3), M, new Pt(0, 0)));
    }

    [Fact]
    public void DryRunUsesTheSameStartPosition()
    {
        var dry = JobBuilder.Build(SquareJob(5, 5, 10), M, new Pt(0, 0), 1000, true, true, null, new Pt(30, 30));
        Assert.Equal(new Pt(30, 30), dry.Analysis.Segments.First(s => s.Length > 0).From);
    }

    // ---------------- coordinate systems (G54 only) ----------------

    private static ValidationReport Check(params string[] program)
    {
        var lines = JobValidator.WithSafePreamble(JobValidator.Clean(program));
        var a = TimeEstimator.Analyze(lines, M);
        return JobValidator.Validate(lines, a, M, new Pt(0, 0), 1000, true);
    }

    [Theory]
    [InlineData("G55")]
    [InlineData("G56")]
    [InlineData("G57")]
    [InlineData("G58")]
    [InlineData("G59")]
    [InlineData("G59.1")]
    [InlineData("G54.1 P1")]
    public void OtherCoordinateSystemsAreRejected(string cmd)
    {
        var r = Check(cmd, "M4 S100", "G1 X5 Y5 F600", "M5");
        Assert.Contains(r.Issues, i => i.Severity == IssueSeverity.Error && i.Message.Contains("work coordinate system change"));
    }

    [Fact]
    public void G54IsAllowed()
    {
        var r = Check("G54", "G0 X0 Y0", "M4 S100", "G1 X5 Y5 F600", "M5");
        Assert.DoesNotContain(r.Issues, i => i.Message.Contains("coordinate system"));
        Assert.False(r.HasErrors, Messages(r));
    }

    private static Rect Round(Rect r) => new(Math.Round(r.MinX, 6), Math.Round(r.MinY, 6), Math.Round(r.MaxX, 6), Math.Round(r.MaxY, 6));
}
