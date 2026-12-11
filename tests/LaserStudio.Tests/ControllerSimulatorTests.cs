using LaserStudio.Core.Gcode;
using LaserStudio.Core.Grbl;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Project;
using LaserStudio.Core.Transport;

namespace LaserStudio.Tests;

/// <summary>End-to-end: GrblController ⇄ SimulatedGrblTransport. No hardware, no laser.</summary>
public class ControllerSimulatorTests
{
    private static async Task<(GrblController C, SimulatedGrblTransport S)> Connect(double timeScale = 200)
    {
        var sim = new SimulatedGrblTransport { TimeScale = timeScale, BootDelayMs = 300 };
        var c = new GrblController();
        await c.ConnectAsync(sim);
        await WaitUntil(() => c.LastStatus?.State == MachineState.Idle, 3000);
        return (c, sim);
    }

    private static async Task WaitUntil(Func<bool> cond, int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond() && sw.ElapsedMilliseconds < ms) await Task.Delay(10);
        Assert.True(cond(), "condition not reached in time");
    }

    private static GcodeJob MakeJob(IReadOnlyList<string> lines, bool dry = false)
    {
        var m = new MachineConfig();
        var built = JobBuilder.Build(lines, m, new Pt(0, 0), 1000, true, dry);
        return new GcodeJob { Name = "test", Lines = built.Lines, Analysis = built.Analysis, DryRun = dry };
    }

    private static List<string> Square(int repeats = 20)
    {
        var l = new List<string> { "G21 G90 G94", "M4 S0" };
        for (int i = 0; i < repeats; i++)
        {
            l.Add("G0 X5 Y5");
            l.Add("G1 X15 S300 F1000");
            l.Add("G1 Y15");
            l.Add("G1 X5");
            l.Add("G1 Y5");
        }
        l.Add("M5 S0");
        l.Add("G0 X0 Y0");
        l.Add("M2");
        return l;
    }

    [Fact]
    public async Task ConnectHandshakeSurvivesUnsolicitedBootOk()
    {
        var (c, sim) = await Connect();
        Assert.Equal(LinkState.Connected, c.Link);
        Assert.Equal(55, c.Config.TravelX);
        Assert.Equal(1000, c.Config.MaxS);
        Assert.Equal(512, c.Config.RxBufferSize);
        Assert.False(c.LaserArmed);
        // A follow-up command must get ITS OWN ok, not the boot one.
        var r = await c.SendCommandAsync("$G");
        Assert.True(r.Ok);
        Assert.Contains(r.Lines, l => l.StartsWith("[GC:"));
        c.Disconnect();
    }

    [Fact]
    public async Task ShortJobReportsProgressWhileRunning()
    {
        // 10 lines fit entirely in the 63-block planner, so "acked − planner" alone would show 0 % until the end.
        var (c, sim) = await Connect(timeScale: 8);
        var done = new TaskCompletionSource<JobResult>();
        c.JobFinished += r => done.TrySetResult(r);
        var fracs = new List<double>();
        var execs = new List<int>();
        c.JobProgressChanged += p => { lock (fracs) { fracs.Add(p.Fraction); execs.Add(p.LinesExecuted); } };
        var job = MakeJob(Square(1), dry: true);
        Assert.True(job.Lines.Count < 63);
        c.StartJob(job);
        var res = await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        lock (fracs)
        {
            Assert.Contains(fracs, f => f > 0.2 && f < 0.95);              // intermediate progress was visible
            Assert.Contains(execs, e => e > 0 && e < job.Lines.Count);
            for (int i = 1; i < fracs.Count; i++) Assert.True(fracs[i] >= fracs[i - 1] - 1e-9, "progress went backwards");
            Assert.Equal(1.0, fracs[^1], 3);
        }
        c.Disconnect();
    }

    [Fact]
    public async Task StreamsJobToCompletionWithinRxWindow()
    {
        var (c, sim) = await Connect();
        var done = new TaskCompletionSource<JobResult>();
        c.JobFinished += r => done.TrySetResult(r);
        double lastFrac = 0;
        c.JobProgressChanged += p => lastFrac = p.Fraction;
        c.ArmLaser();
        var job = MakeJob(Square(30));
        c.StartJob(job);
        var res = await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.Equal(job.Lines.Count, res.LinesAcked);
        Assert.False(sim.RxOverflowDetected);
        Assert.True(sim.MaxRxBytesSeen <= c.StreamWindowBytes, $"max rx {sim.MaxRxBytesSeen}");
        Assert.True(sim.LaserOnSeconds > 0);
        Assert.Equal(1.0, lastFrac, 3);
        Assert.False(c.LaserArmed); // disarmed after job
        c.Disconnect();
    }

    [Fact]
    public async Task RefusesLaserJobWhenNotArmed()
    {
        var (c, _) = await Connect();
        Assert.Throws<InvalidOperationException>(() => c.StartJob(MakeJob(Square(1))));
        Assert.Throws<InvalidOperationException>(() => { c.SendCommandAsync("M3 S10").GetAwaiter().GetResult(); });
        c.Disconnect();
    }

    [Fact]
    public async Task DryRunNeedsNoArmingAndBurnsNothing()
    {
        var (c, sim) = await Connect();
        var done = new TaskCompletionSource<JobResult>();
        c.JobFinished += r => done.TrySetResult(r);
        int burns = 0;
        sim.Burned += (_, _, _) => burns++;
        c.StartJob(MakeJob(Square(3), dry: true));
        var res = await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.Equal(0, burns);
        Assert.Equal(0, sim.LaserOnSeconds);
        c.Disconnect();
    }

    [Fact]
    public async Task PowerCapIsEnforcedByController()
    {
        var (c, _) = await Connect();
        c.MaxSAllowed = 200;
        c.ArmLaser();
        Assert.Throws<InvalidOperationException>(() => c.StartJob(MakeJob(Square(1))));
        c.Disconnect();
    }

    [Fact]
    public async Task ErrorDuringJobAbortsIt()
    {
        var (c, _) = await Connect();
        var done = new TaskCompletionSource<JobResult>();
        c.JobFinished += r => done.TrySetResult(r);
        // Bypass the builder so the bad line reaches the controller (simulates a firmware rejecting a line).
        var lines = new List<string> { "G21 G90", "M5 S0", "G0 X5 Y5", "G1 X10 F500", "G1 Q5", "G1 X20", "M5 S0" };
        var job = new GcodeJob { Name = "bad", Lines = lines, Analysis = TimeEstimator.Analyze(lines, new MachineConfig()), DryRun = true };
        c.StartJob(job);
        var res = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(JobOutcome.Error, res.Outcome);
        Assert.Contains("Q5", res.Message);
        c.Disconnect();
    }

    [Fact]
    public async Task HardLimitAlarmAbortsJobAndUntrustsPosition()
    {
        var (c, _) = await Connect();
        var done = new TaskCompletionSource<JobResult>();
        c.JobFinished += r => done.TrySetResult(r);
        await c.HomeAsync();
        Assert.True(c.PositionTrusted);
        var lines = new List<string> { "G21 G90", "M5 S0", "G0 X5 Y5", "G0 X80 Y5", "M5 S0" };
        var job = new GcodeJob { Name = "oob", Lines = lines, Analysis = TimeEstimator.Analyze(lines, new MachineConfig()), DryRun = true };
        c.StartJob(job);
        var res = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(JobOutcome.Alarm, res.Outcome);
        Assert.False(c.PositionTrusted);
        await WaitUntil(() => c.LastStatus?.State == MachineState.Alarm, 2000);
        c.Disconnect();
    }

    [Fact]
    public async Task DisconnectMidJobIsReported()
    {
        var (c, sim) = await Connect(timeScale: 1);
        var done = new TaskCompletionSource<JobResult>();
        c.JobFinished += r => done.TrySetResult(r);
        c.ArmLaser();
        c.StartJob(MakeJob(Square(20)));
        await Task.Delay(400);
        sim.SimulateDisconnect();
        var res = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(JobOutcome.ConnectionLost, res.Outcome);
        await WaitUntil(() => c.Link == LinkState.Disconnected, 2000);
        Assert.False(c.LaserArmed);
    }

    [Fact]
    public async Task EmergencyStopHaltsImmediately()
    {
        var (c, sim) = await Connect(timeScale: 1);
        var done = new TaskCompletionSource<JobResult>();
        c.JobFinished += r => done.TrySetResult(r);
        c.ArmLaser();
        c.StartJob(MakeJob(Square(20)));
        await WaitUntil(() => c.LastStatus?.State == MachineState.Run, 3000);
        c.EmergencyStop();
        var res = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(JobOutcome.EmergencyStopped, res.Outcome);
        var before = sim.LaserOnSeconds;
        await Task.Delay(500);
        Assert.Equal(before, sim.LaserOnSeconds); // nothing burns after the stop
        Assert.False(c.PositionTrusted);
        c.Disconnect();
    }

    [Fact]
    public async Task PauseResumeAndControlledStop()
    {
        var (c, sim) = await Connect(timeScale: 1);
        var done = new TaskCompletionSource<JobResult>();
        c.JobFinished += r => done.TrySetResult(r);
        c.ArmLaser();
        c.StartJob(MakeJob(Square(20)));
        await WaitUntil(() => c.LastStatus?.State == MachineState.Run, 3000);
        c.PauseJob();
        // Hold:1 = still decelerating (the simulator models it now); the position is fixed once the hold completed (Hold:0).
        await WaitUntil(() => c.LastStatus is { State: MachineState.Hold, SubState: 0 }, 2000);
        var held = c.LastStatus!.MPos;
        await Task.Delay(400);
        Assert.Equal(held, c.LastStatus!.MPos); // no motion while held
        c.ResumeJob();
        await WaitUntil(() => c.LastStatus?.State == MachineState.Run, 2000);
        await c.StopJobAsync();
        var res = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(JobOutcome.Stopped, res.Outcome);
        c.Disconnect();
    }

    [Fact]
    public async Task JogIsClampedToTravel()
    {
        var (c, _) = await Connect();
        await c.HomeAsync();
        var r = await c.JogAsync(-10, -10, 1000); // already at 0,0 → clamped to nothing
        Assert.True(r.Ok);
        await c.JogAsync(100, 3, 1000);
        await WaitUntil(() => c.LastStatus?.State == MachineState.Idle && c.LastStatus.MPos?.X > 54, 3000);
        Assert.Equal(55, c.LastStatus!.MPos!.Value.X, 2);
        Assert.Equal(3, c.LastStatus!.MPos!.Value.Y, 2);
        c.Disconnect();
    }

    [Fact]
    public async Task ManualCommandsBlockedDuringJob()
    {
        var (c, _) = await Connect(timeScale: 1);
        c.StartJob(MakeJob(Square(10), dry: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.SendCommandAsync("G0 X1"));
        c.EmergencyStop();
        await Task.Delay(300);
        c.Disconnect();
    }
}
