using System.Globalization;
using System.Text;
using LaserStudio.Core.Gcode;
using LaserStudio.Core.Grbl;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Project;
using LaserStudio.Core.Transport;

namespace LaserStudio.Tests;

/// <summary>
/// Residual controller issues: self-initiated resets, stop ordering, lost-ack resync vs. slow dwells, homing trust,
/// coordinate-system guard, simulator Z support. SimulatedGrblTransport only – no hardware.
/// </summary>
public class ControllerResidualTests
{
    private static async Task<(GrblController C, SimulatedGrblTransport S)> Connect(double timeScale = 200,
        Action<SimulatedGrblTransport>? setup = null, Action<GrblController>? setupController = null)
    {
        var sim = new SimulatedGrblTransport { TimeScale = timeScale, BootDelayMs = 300 };
        setup?.Invoke(sim);
        return (await ConnectTo(sim, sim, setupController), sim);
    }

    private static async Task<GrblController> ConnectTo(ITransport t, SimulatedGrblTransport sim, Action<GrblController>? setupController = null)
    {
        var c = new GrblController();
        setupController?.Invoke(c);
        await c.ConnectAsync(t);
        await WaitUntil(() => c.LastStatus?.State == MachineState.Idle, 3000);
        return c;
    }

    private static async Task WaitUntil(Func<bool> cond, int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond() && sw.ElapsedMilliseconds < ms) await Task.Delay(10);
        Assert.True(cond(), "condition not reached in time");
    }

    private static GcodeJob MakeJob(IReadOnlyList<string> lines, bool dry = true)
    {
        var built = JobBuilder.Build(lines, new MachineConfig(), new Pt(0, 0), 1000, true, dry);
        return new GcodeJob { Name = "test", Lines = built.Lines, Analysis = built.Analysis, DryRun = dry };
    }

    private static List<string> Square(int repeats)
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

    private static List<LogEntry> CaptureLog(GrblController c)
    {
        var log = new List<LogEntry>();
        c.Log += e => { lock (log) log.Add(e); };
        return log;
    }

    private static bool LogContains(List<LogEntry> log, string text)
    {
        lock (log) return log.Any(e => e.Text.Contains(text, StringComparison.Ordinal));
    }

    // ───────────── 1. self-initiated resets settle quickly ─────────────

    [Fact]
    public async Task EstopDuringMotionResyncsQuicklyInAlarmWithoutWaitingForUnlock()
    {
        // Default BootSyncTimeoutMs (8 s): the old code blocked $X/$H for the full 8 s after ALARM:3.
        var (c, sim) = await Connect(timeScale: 1, setup: s => s.SoftResetBannerDelayMs = 150);
        Assert.Equal(8000, c.BootSyncTimeoutMs);
        var done = new TaskCompletionSource<JobResult>();
        c.JobFinished += r => done.TrySetResult(r);
        var alarms = new List<int>();
        c.AlarmRaised += a => { lock (alarms) alarms.Add(a); };
        c.StartJob(MakeJob(Square(20)));
        await WaitUntil(() => c.LastStatus?.State == MachineState.Run, 3000);
        var t0 = DateTime.UtcNow;
        c.EmergencyStop();
        var res = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(JobOutcome.EmergencyStopped, res.Outcome);
        await WaitUntil(() => !c.IsRestarting, 4000);
        Assert.True(DateTime.UtcNow - t0 < TimeSpan.FromSeconds(3), $"resync took {(DateTime.UtcNow - t0).TotalSeconds:0.0} s");
        Assert.True(c.LastResetWasHostInitiated);
        lock (alarms) Assert.Contains(3, alarms);
        Assert.Equal(MachineState.Alarm, c.LastStatus?.State);
        Assert.False(c.PositionTrusted);
        // $X is accepted right away and the ok-counting lines up.
        var u = await c.UnlockAsync();
        Assert.True(u.Ok);
        await WaitUntil(() => c.LastStatus?.State == MachineState.Idle, 2000);
        var g = await c.SendCommandAsync("$G");
        Assert.Contains(g.Lines, l => l.StartsWith("[GC:", StringComparison.Ordinal));
        Assert.Equal(0, c.PendingCommandCount);
        c.Disconnect();
    }

    [Fact]
    public async Task ManualResetDuringJogSettlesQuicklyEvenIfUnlockMessageIsPrinted()
    {
        var (c, sim) = await Connect(timeScale: 1, setup: s => { s.SoftResetBannerDelayMs = 100; s.SoftResetAlarmUnlockMessage = true; });
        _ = c.JogToMachineAsync(50, 50, 200);
        await WaitUntil(() => c.LastStatus?.State == MachineState.Jog, 3000);
        var t0 = DateTime.UtcNow;
        c.SendRealtime(Realtime.SoftReset);
        await WaitUntil(() => c.IsRestarting, 1000);
        await WaitUntil(() => !c.IsRestarting, 4000);
        Assert.True(DateTime.UtcNow - t0 < TimeSpan.FromSeconds(3), $"resync took {(DateTime.UtcNow - t0).TotalSeconds:0.0} s");
        Assert.True(c.LastResetWasHostInitiated);
        Assert.Equal(MachineState.Alarm, c.LastStatus?.State);
        Assert.True((await c.UnlockAsync()).Ok);
        c.Disconnect();
    }

    [Fact]
    public async Task UnsolicitedRebootAfterOwnResetStillWaitsForAutoUnlock()
    {
        var (c, sim) = await Connect(timeScale: 1);
        c.EmergencyStop(); // idle: own reset, no alarm
        await WaitUntil(() => !c.IsRestarting, 3000);
        Assert.True(c.LastResetWasHostInitiated);

        sim.BootDelayMs = 1500; // full boot: ALARM, unlock message, unsolicited ok, "Caution: Unlocked"
        var t0 = DateTime.UtcNow;
        sim.SimulateSpontaneousReboot();
        Assert.True(c.IsRestarting);
        Assert.False(c.LastResetWasHostInitiated);
        await WaitUntil(() => !c.IsRestarting, 6000);
        // Must not have settled on the first ALARM status report: the auto-unlock (and its stray ok) comes first.
        Assert.True(DateTime.UtcNow - t0 >= TimeSpan.FromMilliseconds(1400), "settled before the auto-unlock");
        var g = await c.SendCommandAsync("$G");
        Assert.Contains(g.Lines, l => l.StartsWith("[GC:", StringComparison.Ordinal));
        var h = await c.SendCommandAsync("$#");
        Assert.Contains(h.Lines, l => l.StartsWith("[G54:", StringComparison.Ordinal));
        Assert.Equal(0, c.PendingCommandCount);
        c.Disconnect();
    }

    // ───────────── 2. stop: ALARM:3 before the banner ─────────────

    [Fact]
    public async Task StopWithAlarmBeforeDelayedBannerLogsNoSpuriousResetWarning()
    {
        // Very slow simulation: the feed hold cannot complete within StopJobAsync's 3 s wait, so the reset interrupts
        // the deceleration → ALARM:3 finishes the job first, the banner follows 400 ms later (real GRBL order).
        var (c, sim) = await Connect(timeScale: 0.02, setup: s => s.SoftResetBannerDelayMs = 400);
        var log = CaptureLog(c);
        var done = new TaskCompletionSource<JobResult>();
        c.JobFinished += r => done.TrySetResult(r);
        var alarms = new List<int>();
        c.AlarmRaised += a => { lock (alarms) alarms.Add(a); };
        c.StartJob(MakeJob(Square(2)));
        await WaitUntil(() => c.LastStatus?.State == MachineState.Run, 3000);
        await c.StopJobAsync();
        var res = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(JobOutcome.Stopped, res.Outcome);
        lock (alarms) Assert.Contains(3, alarms);
        await WaitUntil(() => !c.IsRestarting, 4000);
        await Task.Delay(300);
        Assert.False(LogContains(log, "No reset confirmation"), "spurious 'No reset confirmation' warning");
        Assert.True(c.LastResetWasHostInitiated);
        c.Disconnect();
    }

    // ───────────── 3. lost-ack resync vs. slow commands, homing trust ─────────────

    [Theory]
    [InlineData("G4 P30", true)]
    [InlineData("g4p1", true)]
    [InlineData("G1 X1 F100 G4 P1", true)]
    [InlineData("G4 P0.5 (wait)", true)]
    [InlineData("G0 X1", false)]
    [InlineData("$G", false)]
    [InlineData("$H", false)]
    [InlineData("M5 S0", false)]
    [InlineData("G1 X1 F10 #", true)] // unparsable: assume the worst
    public void MayStillBeExecutingDetectsDwells(string line, bool expected) =>
        Assert.Equal(expected, GrblController.MayStillBeExecuting(line));

    [Fact]
    public async Task SlowDwellIsNeverDroppedAndItsLateOkIsCreditedToIt()
    {
        var (c, sim) = await Connect(timeScale: 1);
        var log = CaptureLog(c);
        // GRBL reports Idle (RX + planner empty) while it dwells and only answers after the dwell.
        await Assert.ThrowsAsync<TimeoutException>(() => c.SendCommandAsync("G4 P2.5", TimeSpan.FromMilliseconds(300)));
        await Task.Delay(1500);
        Assert.Equal(MachineState.Idle, c.LastStatus?.State);
        Assert.Equal(1, c.PendingCommandCount); // the old resync dropped it after ~1.3 s
        await WaitUntil(() => c.PendingCommandCount == 0, 3000); // the late ok completes the dwell entry
        Assert.False(LogContains(log, "Re-synchronised the command queue"));
        var r = await c.SendCommandAsync("$#");
        Assert.Contains(r.Lines, l => l.StartsWith("[G54:", StringComparison.Ordinal));
        c.Disconnect();
    }

    [Fact]
    public async Task HomingQueuedBehindExpiredDwellIsNotCompletedByTheDwellOk()
    {
        var (c, sim) = await Connect(timeScale: 1);
        var log = CaptureLog(c);
        Assert.True((await c.JogToMachineAsync(20, 20, 1000)).Ok);
        await WaitUntil(() => c.LastStatus is { State: MachineState.Idle, MPos: { } m } && Math.Abs(m.X - 20) < 0.01, 5000);
        await Assert.ThrowsAsync<TimeoutException>(() => c.SendCommandAsync("G4 P2", TimeSpan.FromMilliseconds(300)));
        await Task.Delay(1500); // past the old drop point
        var home = c.HomeAsync();
        var r = await home.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(r.Ok);
        Assert.True(c.PositionTrusted);
        var m2 = c.LastStatus!.MPos!.Value;
        Assert.True(Math.Abs(m2.X) < 0.01 && Math.Abs(m2.Y) < 0.01);
        Assert.Equal(0, c.PendingCommandCount);
        Assert.False(LogContains(log, "Re-synchronised the command queue"));
        c.Disconnect();
    }

    [Fact]
    public async Task LostOkOfAMotionCommandIsResynchronisedOnlyAfterIdle()
    {
        var (c, sim) = await Connect(timeScale: 1);
        sim.DropNextOks = 1;
        await Assert.ThrowsAsync<TimeoutException>(() => c.SendCommandAsync("$J=G53 G90 X10 Y10 F1000", TimeSpan.FromMilliseconds(300)));
        Assert.Equal(1, c.PendingCommandCount);
        await Task.Delay(800);
        Assert.Equal(1, c.PendingCommandCount); // the jog ran ~0.85 s; not Idle long enough yet
        await WaitUntil(() => c.PendingCommandCount == 0, 6000);
        var r = await c.SendCommandAsync("$G");
        Assert.Contains(r.Lines, l => l.StartsWith("[GC:", StringComparison.Ordinal));
        c.Disconnect();
    }

    /// <summary>Answers "$H" itself with an immediate "ok" (a mis-credited / shifted ok) and never forwards it.</summary>
    private sealed class FakeHomeOkTransport : ITransport
    {
        private readonly SimulatedGrblTransport _inner;
        public FakeHomeOkTransport(SimulatedGrblTransport inner)
        {
            _inner = inner;
            _inner.LineReceived += l => LineReceived?.Invoke(l);
            _inner.Faulted += e => Faulted?.Invoke(e);
        }
        public string Name => "fake-home";
        public bool IsOpen => _inner.IsOpen;
        public void Open() => _inner.Open();
        public void Close() => _inner.Close();
        public void Dispose() => _inner.Dispose();
        public void Write(ReadOnlySpan<byte> data)
        {
            var text = Encoding.ASCII.GetString(data);
            if (text == "$H\n")
            {
                ThreadPool.QueueUserWorkItem(_ => LineReceived?.Invoke("ok"));
                return;
            }
            _inner.Write(data);
        }
        public event Action<string>? LineReceived;
        public event Action<Exception>? Faulted;
    }

    [Fact]
    public async Task HomingOkWithoutConfirmingStatusDoesNotTrustPosition()
    {
        var sim = new SimulatedGrblTransport { TimeScale = 200, BootDelayMs = 300 };
        var t = new FakeHomeOkTransport(sim);
        var c = await ConnectTo(t, sim, g => g.HomeConfirmTimeoutMs = 800);
        var log = CaptureLog(c);
        Assert.True((await c.JogToMachineAsync(20, 20, 1000)).Ok);
        await WaitUntil(() => c.LastStatus is { State: MachineState.Idle, MPos: { } m } && Math.Abs(m.X - 20) < 0.01, 5000);
        var r = await c.HomeAsync();
        Assert.True(r.Ok);
        Assert.False(c.PositionTrusted);
        Assert.True(LogContains(log, "position is NOT trusted"));
        c.Disconnect();
    }

    [Fact]
    public async Task HomingTrustsPositionAfterConfirmingStatus()
    {
        var (c, sim) = await Connect();
        Assert.True((await c.JogToMachineAsync(30, 30, 1000)).Ok);
        await WaitUntil(() => c.LastStatus is { State: MachineState.Idle, MPos: { } m } && Math.Abs(m.X - 30) < 0.01, 5000);
        var r = await c.HomeAsync();
        Assert.True(r.Ok);
        Assert.True(c.PositionTrusted);
        c.Disconnect();
    }

    // ───────────── 4. coordinate-system guard ─────────────

    [Theory]
    [InlineData("G55")]
    [InlineData("g56")]
    [InlineData("G59")]
    [InlineData("G59.3")]
    [InlineData("G54.1 P1")]
    [InlineData("G0 G55 X1 Y1")]
    [InlineData("G10 L2 P2 X0 Y0")]
    [InlineData("G10 L20 P0 X0 Y0")]
    [InlineData("G10 L20 X0 Y0")]
    [InlineData("G10 L1 P1")]
    [InlineData("G10 P1 X0")]
    [InlineData("G10 L20 P1 P2 X0")]
    [InlineData("G92 X0 Y0")]
    [InlineData("g92x0y0")]
    [InlineData("G92")]
    [InlineData("G92.2")]
    public void CoordinateSystemChangesAreBlocked(string cmd)
    {
        Assert.False(GrblController.IsAllowedCoordinateCommand(cmd, out var why));
        Assert.False(string.IsNullOrEmpty(why));
    }

    [Theory]
    [InlineData("G10 L20 P1 X0 Y0")]
    [InlineData("G10 L2 P1 X0 Y0")]
    [InlineData("g10l20p1x0y0")]
    [InlineData("G54")]
    [InlineData("G92.1")]
    [InlineData("G0 X1 Y1")]
    [InlineData("G21 G90 G54 M5 S0")]
    [InlineData("G1 X1 F100 (G55 in a comment)")]
    [InlineData("$H")]
    [InlineData("$J=G91 G21 X1 F100")]
    public void OrdinaryCommandsPassTheCoordinateGuard(string cmd) =>
        Assert.True(GrblController.IsAllowedCoordinateCommand(cmd, out _));

    [Fact]
    public async Task ConsoleCannotSwitchCoordinateSystemsButOriginHelpersWork()
    {
        var (c, sim) = await Connect();
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.SendCommandAsync("G55"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.SendCommandAsync("G92 X0 Y0"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.SendCommandAsync("G10 L20 P2 X0 Y0"));
        Assert.Equal(0, c.PendingCommandCount);
        Assert.True((await c.JogToMachineAsync(10, 10, 1000)).Ok);
        await WaitUntil(() => c.LastStatus is { State: MachineState.Idle, MPos: { } m } && Math.Abs(m.X - 10) < 0.01, 5000);
        Assert.True((await c.SetWorkOriginHereAsync()).Ok);
        await WaitUntil(() => c.LastStatus?.Wco is { } w && Math.Abs(w.X - 10) < 0.01, 2000);
        Assert.True((await c.ClearWorkOriginAsync()).Ok);
        await WaitUntil(() => c.LastStatus?.Wco is { } w && Math.Abs(w.X) < 0.01, 2000);
        c.Disconnect();
    }

    [Fact]
    public async Task ConnectInitLineSelectsG54()
    {
        Assert.Contains("G54", GrblController.ConnectInitLine);
        Assert.Contains("M5", GrblController.ConnectInitLine);
        Assert.True(GrblController.ConnectInitLine.Length <= GrblController.MaxLineLength);
        var sim = new SimulatedGrblTransport { TimeScale = 200, BootDelayMs = 300 };
        var c = new GrblController();
        var sent = new List<string>();
        c.Log += e => { if (e.Direction == LogDirection.Sent) lock (sent) sent.Add(e.Text); };
        await c.ConnectAsync(sim);
        lock (sent) Assert.Contains(GrblController.ConnectInitLine, sent);
        c.Disconnect();
    }

    // ───────────── 5. simulator Z / invariant problems ─────────────

    [Fact]
    public async Task SimulatorAcceptsZWordsLikeTheRealMachine()
    {
        var (c, sim) = await Connect();
        Assert.True((await c.SendCommandAsync("G0 Z5")).Ok);
        Assert.True((await c.SendCommandAsync("G1 Z-1 F300")).Ok);
        Assert.True((await c.SendCommandAsync("G1 X2 Y3 Z-2 F600")).Ok);
        Assert.True((await c.SendCommandAsync("$J=G91 G21 Z1 F300")).Ok);
        await WaitUntil(() => c.LastStatus is { State: MachineState.Idle, WPos: { } w } && Math.Abs(w.Z - -1) < 0.01, 3000);
        Assert.Equal(2, c.LastStatus!.MPos!.Value.X, 3);
        // Jobs still must never contain Z: the interpreter (used by the job validator) keeps rejecting it.
        Assert.NotEmpty(GcodeInterpreter.Run(new[] { "G0 Z5" }).Problems);
        c.Disconnect();
    }

    [Fact]
    public async Task SimulatorProblemTextsUseInvariantCulture()
    {
        var prev = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            var sim = new SimulatedGrblTransport { TimeScale = 200, RebootOnOpen = false };
            var lines = new List<string>();
            sim.LineReceived += l => { lock (lines) lines.Add(l); };
            sim.Open();
            sim.Write(Encoding.ASCII.GetBytes("G54.1 P1\n"));
            await WaitUntil(() => { lock (lines) return lines.Contains("error:20"); }, 2000);
            Assert.Contains("G54.1", sim.LastProblem);
            sim.Write(Encoding.ASCII.GetBytes("G1 X1.5 Z0.25 F100\n"));
            await WaitUntil(() => { lock (lines) return lines.Count(l => l == "ok") >= 1; }, 2000);
            await Task.Delay(100);
            lines.Clear();
            sim.Write(new[] { Realtime.StatusQuery });
            lock (lines) Assert.Contains(lines, l => l.Contains("WPos:1.500,0.000,0.250", StringComparison.Ordinal));
            sim.Dispose();
        }
        finally { CultureInfo.CurrentCulture = prev; }
    }

    [Fact]
    public async Task SimulatorDwellAcknowledgesOnlyAfterTheDwellAndReportsIdle()
    {
        var sim = new SimulatedGrblTransport { TimeScale = 1, RebootOnOpen = false };
        var lines = new List<string>();
        sim.LineReceived += l => { lock (lines) lines.Add(l); };
        sim.Open();
        var t0 = DateTime.UtcNow;
        sim.Write(Encoding.ASCII.GetBytes("G4 P0.6\n$G\n"));
        await Task.Delay(300);
        sim.Write(new[] { Realtime.StatusQuery });
        lock (lines)
        {
            Assert.DoesNotContain("ok", lines);
            Assert.Contains(lines, l => l.StartsWith("<Idle", StringComparison.Ordinal));
        }
        await WaitUntil(() => { lock (lines) return lines.Count(l => l == "ok") >= 2; }, 3000);
        Assert.True(DateTime.UtcNow - t0 >= TimeSpan.FromMilliseconds(550));
        lock (lines)
        {
            int firstOk = lines.IndexOf("ok");
            int gc = lines.FindIndex(l => l.StartsWith("[GC:", StringComparison.Ordinal));
            Assert.True(gc > firstOk, "the $G behind the dwell is only parsed after the dwell's ok");
        }
        sim.Dispose();
    }
}
