using LaserStudio.Core.Gcode;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Profiles;
using LaserStudio.Core.Project;
using LaserStudio.Core.Vector;

namespace LaserStudio.Tests;

/// <summary>Regression tests for the G-code / validation review findings.</summary>
public class GcodeReviewFixTests
{
    private static readonly MachineConfig M = new();

    private static ValidationReport Check(params string[] program) => Check(M, program);

    private static ValidationReport Check(MachineConfig m, params string[] program)
    {
        var lines = JobValidator.Clean(program);
        var a = TimeEstimator.Analyze(lines, m);
        return JobValidator.Validate(lines, a, m, new Pt(0, 0), 1000, true);
    }

    private static string Dump(ValidationReport r) => string.Join("; ", r.Issues.Select(i => $"{i.Severity}: {i.Message}"));

    // ---- #9: non-XY axes / stationary burns / slow+powerful ----

    [Theory]
    [InlineData("G1 Z-50 F10")]
    [InlineData("G1 X1 Z-50 F10")]
    [InlineData("G1 A20 F100")]
    [InlineData("G0 Z5")]
    public void NonXyAxisWordsAreErrors(string move)
    {
        var r = Check("G21 G90", "M4 S1000", "G1 X5 Y5 F500", move, "M5 S0");
        Assert.True(r.HasErrors, Dump(r));
        Assert.Contains(r.Issues, i => i.Severity == IssueSeverity.Error && i.Message.Contains("XY-only"));
    }

    [Fact]
    public void LaserOnZOnlyMoveIsReportedAsStationaryBurn()
    {
        var (_, problems) = GcodeInterpreter.Run(new[] { "M3 S800", "G1 X5 Y5 F500", "G1 Z-50 F10", "M5" });
        Assert.Contains(problems, p => p.Contains("stationary burn"));
    }

    [Fact]
    public void ExtremelySlowPowerfulBurnIsAnError()
    {
        var r = Check("M4 S0", "G1 X5 Y5 S800 F5", "M5 S0");
        Assert.Contains(r.Issues, i => i.Severity == IssueSeverity.Error && i.Message.Contains("extremely slow"));
    }

    [Fact]
    public void SlowFullPowerBurnIsStillAWarningAboveTheExtremeLimit()
    {
        var r = Check("G0 X0 Y0", "M4 S0", "G1 X5 Y5 S950 F60", "M5 S0");
        Assert.False(r.HasErrors, Dump(r));
        Assert.Contains(r.Issues, i => i.Severity == IssueSeverity.Warning && i.Message.Contains("Very slow"));
    }

    [Fact]
    public void EffectiveXySpeedIsCappedByAxisRates()
    {
        var s = new MotionSegment(0, false, new Pt(0, 0), new Pt(10, 0), 5000, 500, LaserMode.Dynamic);
        Assert.Equal(M.MaxRateX, JobValidator.EffectiveXySpeed(s, M), 6);
    }

    [Fact]
    public void ProfileRulesRejectExtremelySlowPowerfulProfiles()
    {
        var p = new MaterialProfile { Name = "x", ModuleId = "m", SpeedMmMin = 12, PowerMaxPercent = 80 };
        Assert.Contains(ProfileRules.Validate(p, M, null), e => e.Contains("refused"));
    }

    // ---- #10 / #17 / #18: imported programs ----

    [Theory]
    [InlineData("G10 L2 P1 X0 Y0")]
    [InlineData("G10 L20 P1 X0")]
    [InlineData("G53 G0 X-10")]
    [InlineData("G92 X0 Y0")]
    [InlineData("G92.1")]
    [InlineData("G28")]
    [InlineData("G30.1")]
    public void OffsetAndMachineCoordinateCommandsAreRejected(string cmd)
    {
        var r = Check("M4 S0", cmd, "G1 X5 Y5 S100 F500", "M5 S0");
        Assert.True(r.HasErrors, Dump(r));
    }

    [Fact]
    public void RelativeMotionIsRejected()
    {
        var r = Check("G91", "M4 S0", "G1 X30 S100 F500", "G1 Y30", "M5 S0");
        Assert.Contains(r.Issues, i => i.Severity == IssueSeverity.Error && i.Message.Contains("G91"));
    }

    [Fact]
    public void G91WithoutMotionIsAccepted()
    {
        var r = Check("G91", "G90", "G0 X0 Y0", "M4 S0", "G1 X5 Y5 S100 F500", "M5 S0");
        Assert.False(r.HasErrors, Dump(r));
    }

    [Fact]
    public void BuildPrependsSafePreambleToImportedProgramAndStreamsIt()
    {
        var imported = new[] { "(made elsewhere)", "G0 X0 Y0", "M4 S0", "G1 X10 Y10 S300 F500", "M5" };
        var job = JobBuilder.Build(imported, M, new Pt(0, 0), 1000, true, dryRun: false);
        Assert.Equal(JobValidator.SafePreamble, job.Lines[0]);
        Assert.Equal(job.Lines.Count, job.Analysis.LineEndTime.Length);
        Assert.False(job.Report.HasErrors, Dump(job.Report));
        Assert.All(job.Lines, l => Assert.True(l.Length <= 80));

        // Rebuilding the streamed lines (as the dry-run path does) must not stack preambles.
        var dry = JobBuilder.Build(job.Lines, M, new Pt(0, 0), 1000, true, dryRun: true);
        Assert.Equal(JobValidator.SafePreamble, dry.Lines[0]);
        Assert.Equal(1, dry.Lines.Count(l => l == JobValidator.SafePreamble));
        Assert.False(dry.Analysis.HasBurn);
    }

    [Fact]
    public void GeneratedJobStartsWithSafePreambleExactlyOnce()
    {
        var vec = new VectorItem { Name = "sq", Paths = new() { new Polyline(new[] { new Pt(0, 0), new Pt(1, 0), new Pt(1, 1), new Pt(0, 1) }, true) }, X = 5, Y = 5, Width = 10, Height = 10, Profile = new MaterialProfile { Operation = Operation.Line, PowerMaxPercent = 50 } };
        var lines = JobBuilder.Generate(new DesignItem[] { vec }, M, "pre", false, new Pt(0, 0));
        Assert.Equal(JobValidator.SafePreamble, lines[0]);
        var job = JobBuilder.Build(lines, M, new Pt(0, 0), 1000, true, dryRun: false);
        Assert.Equal(1, job.Lines.Count(l => l == JobValidator.SafePreamble));
        Assert.False(job.Report.HasErrors, Dump(job.Report));
    }

    [Fact]
    public void SafePreambleNeverEmitsLight()
    {
        Assert.False(LaserStudio.Core.Grbl.GrblController.CanEmitLight(JobValidator.SafePreamble));
        var (_, problems) = GcodeInterpreter.Run(new[] { JobValidator.SafePreamble });
        Assert.Empty(problems);
    }

    // ---- #19: end-of-job laser off ----

    [Theory]
    [InlineData("M5", false)]
    [InlineData("M05", false)]
    [InlineData("M2", false)]
    [InlineData("M30", false)]
    [InlineData("M5 S0|M30", false)]
    [InlineData("M5|M03 S800", true)]
    [InlineData("M5|M04", true)]
    [InlineData("G0 X0 Y0", true)]
    public void LaserOffAtEndIsDetectedNumerically(string tail, bool expectError)
    {
        var program = new List<string> { "M4 S0", "G1 X5 Y5 S300 F500" };
        program.AddRange(tail.Split('|'));
        var r = Check(program.ToArray());
        Assert.Equal(expectError, r.Issues.Any(i => i.Severity == IssueSeverity.Error && i.Message.Contains("M5")));
    }

    // ---- #14 (validator part): $31 ----

    [Fact]
    public void MinSAtOrAboveMaxSIsAnError()
    {
        var m = new MachineConfig { MinS = 1000, MaxS = 1000 };
        var r = Check(m, "M4 S0", "G1 X5 Y5 S100 F500", "M5 S0");
        Assert.Contains(r.Issues, i => i.Severity == IssueSeverity.Error && i.Message.Contains("$31"));
    }

    [Fact]
    public void PositiveMinSIsAWarning()
    {
        var m = new MachineConfig { MinS = 100 };
        var r = Check(m, "G0 X0 Y0", "M4 S0", "G1 X5 Y5 S300 F500", "M5 S0");
        Assert.False(r.HasErrors, Dump(r));
        Assert.Contains(r.Issues, i => i.Severity == IssueSeverity.Warning && i.Message.Contains("$31"));
    }

    // ---- #20 / #21: arcs ----

    [Fact]
    public void ArcWithoutFeedIsAProblem()
    {
        var (_, problems) = GcodeInterpreter.Run(new[] { "G0 X10 Y0", "G2 X0 Y-10 I-10 J0" });
        Assert.Contains(problems, p => p.Contains("without F"));
    }

    [Fact]
    public void ArcWithoutEndPointIsAProblem()
    {
        var (segs, problems) = GcodeInterpreter.Run(new[] { "G0 X10 Y10", "G2 I5 J0 F500" });
        Assert.Contains(problems, p => p.Contains("error 26"));
        Assert.DoesNotContain(segs, s => !s.Rapid);
    }

    [Fact]
    public void RadiusArcEndingAtStartIsAProblemWithoutSegments()
    {
        var (segs, problems) = GcodeInterpreter.Run(new[] { "G0 X10 Y10", "G2 X10 Y10 R5 F500" });
        Assert.Contains(problems, p => p.Contains("error 33"));
        Assert.Single(segs);
    }

    [Fact]
    public void OffsetArcWithInconsistentEndPointIsAProblem()
    {
        var (_, problems) = GcodeInterpreter.Run(new[] { "G0 X10 Y0", "G2 X0 Y-20 I-10 J0 F500" });
        Assert.Contains(problems, p => p.Contains("error 33"));
    }

    // ---- #22: unknown position never bridged with G1 ----

    [Fact]
    public void WriterPositionIsUnknownAfterHeader()
    {
        var w = new GcodeWriter();
        w.Header("t");
        Assert.Null(w.KnownPosition);
        w.Rapid(1, 2);
        Assert.Equal(new Pt(1, 2), w.KnownPosition);
        w.Raw("G90");
        Assert.Null(w.KnownPosition);
    }

    [Fact]
    public void FillStartsWithRapidWhenPositionUnknown()
    {
        var w = new GcodeWriter();
        w.Header("fill");
        var sq = new Polyline(new[] { new Pt(0.2, 0.2), new Pt(5, 0.2), new Pt(5, 5), new Pt(0.2, 5) }, true);
        VectorGenerator.GenerateFill(w, new[] { sq }, new VectorOptions { LineIntervalMm = 0.5 }, M);
        var firstMove = JobValidator.Clean(w.Lines).Skip(2).First();
        Assert.StartsWith("G0", firstMove);
    }

    // ---- #16: scan-offset bars ----

    [Fact]
    public void ScanOffsetBarsBurnTheSameXIntervalsInBothDirections()
    {
        var w = new GcodeWriter();
        w.Header("scan");
        TestPatternGenerator.ScanOffsetBars(w, 5, 5, 50, 500, M, new[] { 0.0 });
        w.Footer(false);
        var lines = JobValidator.Clean(w.Lines);
        var (segs, problems) = GcodeInterpreter.Run(lines);
        Assert.Empty(problems);
        var rows = segs.Where(s => s.Burns).GroupBy(s => Math.Round(s.From.Y, 3)).OrderBy(g => g.Key).ToList();
        Assert.Equal(50, rows.Count);
        static string Key(IEnumerable<MotionSegment> row) =>
            string.Join(",", row.Select(s => (Math.Round(Math.Min(s.From.X, s.To.X), 3), Math.Round(Math.Max(s.From.X, s.To.X), 3))).OrderBy(t => t.Item1));
        var forward = Key(rows[0]);
        Assert.Equal("(5, 9),(15, 19),(25, 29)", forward);
        Assert.True(rows[1].First().To.X < rows[1].First().From.X, "second row runs backward");
        Assert.All(rows, r => Assert.Equal(forward, Key(r)));
        var a = TimeEstimator.Analyze(lines, M);
        Assert.False(JobValidator.Validate(lines, a, M, new Pt(0, 0), 1000, true).HasErrors);
    }

    [Fact]
    public void ScanOffsetShiftsOnlyBackwardRows()
    {
        var w = new GcodeWriter();
        w.Header("scan");
        TestPatternGenerator.ScanOffsetBars(w, 5, 5, 50, 500, M, new[] { 0.2 });
        var (segs, _) = GcodeInterpreter.Run(JobValidator.Clean(w.Lines));
        var rows = segs.Where(s => s.Burns).GroupBy(s => Math.Round(s.From.Y, 3)).OrderBy(g => g.Key).ToList();
        Assert.Equal(5, rows[0].Min(s => Math.Min(s.From.X, s.To.X)), 3);
        Assert.Equal(5.2, rows[1].Min(s => Math.Min(s.From.X, s.To.X)), 3);
    }
}
