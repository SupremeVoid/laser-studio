using LaserStudio.Core.Gcode;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Profiles;
using LaserStudio.Core.Project;
using LaserStudio.Core.Vector;

namespace LaserStudio.Tests;

/// <summary>
/// Contract the UI's start gate relies on (review #11/#25): a prepared job is re-validated with
/// JobValidator.Validate(built.Lines, built.Analysis, …, CURRENT work offset) right before arming. These tests make
/// sure that re-validation catches a work offset that changed after the job was built (e.g. a console 'G92 X0 Y0'),
/// for real and dry runs, and that it agrees with the build-time report when nothing changed.
/// </summary>
public class UiJobGateTests
{
    private static BuiltJob BuildSquareJob(MachineConfig m, Pt offset, bool dryRun = false)
    {
        var sq = new Polyline(new[] { new Pt(0, 0), new Pt(50, 0), new Pt(50, 50), new Pt(0, 50) }, true);
        var item = new VectorItem
        {
            Name = "square", Paths = new List<Polyline> { sq }, X = 2, Y = 2, Width = 50, Height = 50,
            Profile = new MaterialProfile { Name = "t", Operation = Operation.Line, SpeedMmMin = 600, PowerMaxPercent = 40, Passes = 1 },
        };
        var lines = JobBuilder.Generate(new DesignItem[] { item }, m, "gate", returnToOrigin: false, offset);
        return JobBuilder.Build(lines, m, offset, maxSAllowed: 1000, positionTrusted: true, dryRun);
    }

    private static bool HasBoundsError(ValidationReport r) =>
        r.Issues.Any(i => i.Severity == IssueSeverity.Error && i.Message.Contains("work area", StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void RevalidationAtBuildOffsetAgreesWithBuildReport()
    {
        var m = new MachineConfig();
        var built = BuildSquareJob(m, new Pt(0, 0));
        Assert.False(HasBoundsError(built.Report));
        var again = JobValidator.Validate(built.Lines, built.Analysis, m, new Pt(0, 0), 1000, true);
        Assert.False(HasBoundsError(again));
        Assert.Equal(built.Report.HasErrors, again.HasErrors);
    }

    [Fact]
    public void RevalidationCatchesWorkOffsetChangedAfterBuild()
    {
        var m = new MachineConfig();
        var built = BuildSquareJob(m, new Pt(0, 0));
        Assert.False(built.Report.HasErrors);
        // The user jogged to X30 Y30 and typed 'G92 X0 Y0' after Preview: WCO is now (30, 30).
        var atNewOffset = JobValidator.Validate(built.Lines, built.Analysis, m, new Pt(30, 30), 1000, true);
        Assert.True(atNewOffset.HasErrors);
        Assert.True(HasBoundsError(atNewOffset));
    }

    [Fact]
    public void RevalidationCatchesLowerModuleCapAfterBuild()
    {
        var m = new MachineConfig();
        var built = BuildSquareJob(m, new Pt(0, 0));
        Assert.False(built.Report.HasErrors);
        Assert.True(built.Analysis.MaxSUsed > 100);
        var lowCap = JobValidator.Validate(built.Lines, built.Analysis, m, new Pt(0, 0), 100, true);
        Assert.True(lowCap.HasErrors);
    }

    [Fact]
    public void DryRunBuildAtChangedOffsetIsBlocked()
    {
        var m = new MachineConfig();
        var built = BuildSquareJob(m, new Pt(0, 0));
        // Start_Click builds the dry run from built.Lines with the CURRENT offset and refuses on errors.
        var dry = JobBuilder.Build(built.Lines, m, new Pt(30, 30), 1000, true, dryRun: true);
        Assert.True(dry.DryRun);
        Assert.True(dry.Report.HasErrors);
        Assert.True(HasBoundsError(dry.Report));
    }
}
