using System.Text;
using LaserStudio.Core.Gcode;
using LaserStudio.Core.Grbl;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Project;
using LaserStudio.Core.Transport;

namespace LaserStudio.Tests;

/// <summary>
/// Handshake / reset / streaming robustness of GrblController against SimulatedGrblTransport. No hardware.
/// </summary>
public class ControllerRobustnessTests
{
    private static async Task<(GrblController C, SimulatedGrblTransport S)> Connect(double timeScale = 200,
        Action<SimulatedGrblTransport>? setup = null, Action<GrblController>? setupController = null)
    {
        var sim = new SimulatedGrblTransport { TimeScale = timeScale, BootDelayMs = 300 };
        setup?.Invoke(sim);
        var c = new GrblController();
        setupController?.Invoke(c);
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

    private static GcodeJob RawJob(List<string> lines, bool dry = true) =>
        new() { Name = "raw", Lines = lines, Analysis = TimeEstimator.Analyze(lines, new MachineConfig()), DryRun = dry };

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

    // ───────────── boot handshake (#8 / #15) ─────────────

    [Fact]
    public async Task ConnectWorksWhenPortOpenDoesNotRebootBoard()
    {
        // Real device: no reboot on open → host sends Ctrl-X → banner, ok, HTTP/TELNET messages, second ok, no unlock.
        var (c, sim) = await Connect(setup: s => s.RebootOnOpen = false);
        Assert.Equal(LinkState.Connected, c.Link);
        Assert.False(c.IsRestarting);
        Assert.True(c.ConfigTrusted);
        Assert.Equal("1.1h.SIM:", c.FirmwareVersion);
        Assert.True(c.Settings.ContainsKey("130"));
        var r = await c.SendCommandAsync("$G");
        Assert.Contains(r.Lines, l => l.StartsWith("[GC:"));
        var r2 = await c.SendCommandAsync("$#");
        Assert.Contains(r2.Lines, l => l.StartsWith("[G54:"));
        c.Disconnect();
    }

    [Fact]
    public async Task ConnectSurvivesWifiGapLongerThanOldQuietCutoff()
    {
        // 3 s of silence before the auto-unlock (the old handshake gave up after 2.5 s and mis-credited the boot ok).
        var (c, sim) = await Connect(setup: s => s.BootDelayMs = 3000);
        Assert.True(c.ConfigTrusted);
        Assert.Equal("1.1h.SIM:", c.FirmwareVersion);
        Assert.Equal(55, c.Config.TravelX);
        Assert.True(c.Settings.ContainsKey("32"));
        var r = await c.SendCommandAsync("$G");
        Assert.Contains(r.Lines, l => l.StartsWith("[GC:"));
        c.Disconnect();
    }

    [Fact]
    public async Task ConnectFailsWhenRequiredSettingsAreMissing()
    {
        var sim = new SimulatedGrblTransport { TimeScale = 200, BootDelayMs = 300 };
        sim.FirmwareSettings.Remove("32");
        var c = new GrblController();
        await Assert.ThrowsAsync<IOException>(() => c.ConnectAsync(sim));
        Assert.Equal(LinkState.Disconnected, c.Link);
    }

    // ───────────── mid-session reboot (#3) ─────────────

    [Fact]
    public async Task SpontaneousRebootBlocksCommandsUntilResynchronised()
    {
        var (c, sim) = await Connect();
        await c.HomeAsync();
        Assert.True(c.PositionTrusted);
        sim.SimulateSpontaneousReboot();
        Assert.True(c.IsRestarting);
        await WaitUntil(() => !c.PositionTrusted, 1000);
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.SendCommandAsync("$H"));
        Assert.Throws<InvalidOperationException>(() => c.StartJob(MakeJob(Square(1), dry: true)));
        await WaitUntil(() => !c.IsRestarting, 6000);
        // The unsolicited auto-unlock ok must not have been credited to anything: our own replies line up.
        var r = await c.SendCommandAsync("$G");
        Assert.Contains(r.Lines, l => l.StartsWith("[GC:"));
        var i = await c.SendCommandAsync("$#");
        Assert.Contains(i.Lines, l => l.StartsWith("[G54:"));
        Assert.Equal(0, c.PendingCommandCount);
        c.Disconnect();
    }

    // ───────────── stop / e-stop semantics (#5 / #6 / #2) ─────────────

    [Fact]
    public async Task ControlledStopEndsStoppedWithoutAlarm()
    {
        var (c, sim) = await Connect(timeScale: 1);
        var done = new TaskCompletionSource<JobResult>();
        c.JobFinished += r => done.TrySetResult(r);
        var alarms = new List<int>();
        c.AlarmRaised += a => { lock (alarms) alarms.Add(a); };
        c.ArmLaser();
        c.StartJob(MakeJob(Square(20)));
        await WaitUntil(() => c.LastStatus?.State == MachineState.Run, 3000);
        c.PauseJob();
        await c.StopJobAsync();
        var res = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(JobOutcome.Stopped, res.Outcome);
        await WaitUntil(() => !c.IsRestarting, 5000);
        lock (alarms) Assert.Empty(alarms);
        await WaitUntil(() => c.LastStatus?.State == MachineState.Idle, 2000);
        c.Disconnect();
    }

    [Fact]
    public async Task EmergencyStopDuringMotionReportsAlarmBeforeBannerAndKeepsOutcome()
    {
        var (c, sim) = await Connect(timeScale: 1, setupController: g => g.BootSyncTimeoutMs = 1000);
        var done = new TaskCompletionSource<JobResult>();
        c.JobFinished += r => done.TrySetResult(r);
        var received = new List<string>();
        c.Log += e => { if (e.Direction == LogDirection.Received) lock (received) received.Add(e.Text); };
        c.ArmLaser();
        c.StartJob(MakeJob(Square(20)));
        await WaitUntil(() => c.LastStatus?.State == MachineState.Run, 3000);
        c.EmergencyStop();
        var res = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(JobOutcome.EmergencyStopped, res.Outcome);
        lock (received)
        {
            int alarm = received.FindIndex(l => l == "ALARM:3");
            int banner = received.FindIndex(Math.Max(0, alarm), l => l.StartsWith("Grbl "));
            Assert.True(alarm >= 0, "ALARM:3 expected");
            Assert.True(banner > alarm, "real GRBL order: ALARM:3, then the banner");
        }
        await WaitUntil(() => !c.IsRestarting, 5000);
        Assert.Equal(MachineState.Alarm, c.LastStatus?.State);
        c.Disconnect();
    }

    [Fact]
    public async Task JobStartedRightAfterEstopIsNotKilledByDelayedCleanup()
    {
        var (c, sim) = await Connect(timeScale: 1);
        var t0 = DateTime.UtcNow;
        c.EmergencyStop(); // idle: reset without ALARM
        await WaitUntil(() => !c.IsRestarting, 3000);
        await WaitUntil(() => c.LastStatus?.State == MachineState.Idle, 2000);
        Assert.True(DateTime.UtcNow - t0 < TimeSpan.FromSeconds(2), "resync should finish inside the old 2 s window");
        var done = new TaskCompletionSource<JobResult>();
        c.JobFinished += r => done.TrySetResult(r);
        c.StartJob(MakeJob(Square(2), dry: true)); // runs for several seconds at time scale 1
        var res = await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        c.Disconnect();
    }

    // ───────────── streaming window (#7) ─────────────

    [Fact]
    public async Task TinyStreamWindowStillSendsMaximumLengthLines()
    {
        var (c, sim) = await Connect();
        c.StreamWindowBytes = 64;
        var longLine = "G1 X10.00000000000000000000 Y10.00000000000000000000 F1000.0000000000000000";
        Assert.True(longLine.Length > 64 && longLine.Length <= GrblController.MaxLineLength);
        var done = new TaskCompletionSource<JobResult>();
        c.JobFinished += r => done.TrySetResult(r);
        c.StartJob(RawJob(new List<string> { "G21 G90", "M5 S0", longLine, "G0 X0 Y0", "M5 S0" }));
        var res = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.False(sim.RxOverflowDetected);
        Assert.True(sim.MaxRxBytesSeen <= GrblController.MaxLineLength + 1);
        c.Disconnect();
    }

    // ───────────── jogs (#12) ─────────────

    [Fact]
    public async Task QueuedJogsDoNotStackPastTravel()
    {
        var (c, sim) = await Connect(timeScale: 1);
        await c.HomeAsync();
        await WaitUntil(() => c.LastStatus?.MPos?.X < 0.01, 2000);
        // Three quick clicks: each ok arrives long before the previous jog finished moving.
        var r1 = await c.JogAsync(40, 0, 1000);
        var r2 = await c.JogAsync(10, 0, 1000);
        var r3 = await c.JogAsync(10, 0, 1000);
        Assert.True(r1.Ok && r2.Ok && r3.Ok, "jogs must be clamped by the host, not rejected or overshooting");
        await WaitUntil(() => c.LastStatus?.State == MachineState.Idle && c.LastStatus.MPos?.X > 54, 10000);
        Assert.Equal(55, c.LastStatus!.MPos!.Value.X, 2);
        c.Disconnect();
    }

    // ───────────── S cap parsing (#13) ─────────────

    [Fact]
    public async Task PowerCapSeesSignedAndRepeatedSWords()
    {
        var (c, _) = await Connect();
        c.MaxSAllowed = 200;
        c.ArmLaser();
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.SendCommandAsync("G1 X1 S+900 F100"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.SendCommandAsync("G1 X1 S100 S900 F100"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.SendCommandAsync("G1 X1 S9# F100"));
        Assert.Throws<InvalidOperationException>(() => c.StartJob(RawJob(new List<string> { "G21 G90", "M4 S0", "G1 X5 S+900 F500", "M5 S0" }, dry: false)));
        Assert.Equal(900, GrblController.MaxSInLine("G1 S+900"));
        Assert.Equal(900, GrblController.MaxSInLine("G1 S100 S900"));
        Assert.True(double.IsPositiveInfinity(GrblController.MaxSInLine("G1 S1#")));
        Assert.Equal(0, GrblController.MaxSInLine("G0 X1"));
        c.Disconnect();
    }

    // ───────────── console allow-list (#14) ─────────────

    [Theory]
    [InlineData("$$")] [InlineData("$#")] [InlineData("$G")] [InlineData("$I")] [InlineData("$H")] [InlineData("$X")]
    [InlineData("$N")] [InlineData("$C")] [InlineData("$E")] [InlineData("$A")] [InlineData("$S")] [InlineData("$L")]
    [InlineData("$J=G91 X1 F500")] [InlineData("$100=80.5")] [InlineData("$ 32 = 1")] [InlineData("$RST=$")]
    [InlineData("$N0=")] [InlineData("G0 X1")]
    public void AllowedSystemCommands(string cmd) => Assert.True(GrblController.IsAllowedSystemCommand(cmd, out _));

    [Theory]
    [InlineData("$SD/Run=/job.nc")] [InlineData("$sd/run=/job.nc")] [InlineData("$LocalFS/Run=x.nc")] [InlineData("$Macro0")]
    [InlineData("$Macros/Run=0")] [InlineData("$N0=M3 S1000")] [InlineData("$N1=G0 X50")] [InlineData("$Foo")]
    [InlineData("$I=hello")] [InlineData("$J=G91 X1 S500 F500")] [InlineData("$J=M3 G91 X1 F500")] [InlineData("$100=abc")]
    [InlineData("$Report/Status=1")]
    public void BlockedSystemCommands(string cmd)
    {
        Assert.False(GrblController.IsAllowedSystemCommand(cmd, out var why));
        Assert.False(string.IsNullOrWhiteSpace(why));
    }

    [Fact]
    public async Task ControllerRefusesBlockedSystemCommands()
    {
        var (c, _) = await Connect();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => c.SendCommandAsync("$SD/Run=/x.nc"));
        Assert.Contains("not an allowed", ex.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.SendCommandAsync("$31=1000")); // ≥ $30: full power for any S
        await Assert.ThrowsAsync<ArgumentException>(() => c.SendCommandAsync("G0 X1 (really?)"));
        var ok = await c.SendCommandAsync("$100=106.660");
        Assert.True(ok.Ok);
        c.Disconnect();
    }

    // ───────────── lost acknowledgement (#4) ─────────────

    [Fact]
    public async Task LostOkIsResynchronised()
    {
        var (c, sim) = await Connect();
        sim.DropNextOks = 1;
        await Assert.ThrowsAsync<TimeoutException>(() => c.SendCommandAsync("$G", TimeSpan.FromMilliseconds(400)));
        Assert.Equal(1, c.PendingCommandCount);
        await WaitUntil(() => c.PendingCommandCount == 0, 4000);
        var r = await c.SendCommandAsync("$#");
        Assert.Contains(r.Lines, l => l.StartsWith("[G54:"));
        var done = new TaskCompletionSource<JobResult>();
        c.JobFinished += j => done.TrySetResult(j);
        c.StartJob(MakeJob(Square(1), dry: true));
        Assert.Equal(JobOutcome.Completed, (await done.Task.WaitAsync(TimeSpan.FromSeconds(20))).Outcome);
        c.Disconnect();
    }

    // ───────────── transport fault inside a write (#1) ─────────────

    /// <summary>Worst-case transport: raises Faulted synchronously from inside Write while holding its write lock.</summary>
    private sealed class HostileTransport : ITransport
    {
        private readonly SimulatedGrblTransport _inner;
        private readonly object _writeLock = new();
        public volatile bool FailWrites;
        public HostileTransport(SimulatedGrblTransport inner)
        {
            _inner = inner;
            _inner.LineReceived += l => LineReceived?.Invoke(l);
        }
        public string Name => "hostile";
        public bool IsOpen => _inner.IsOpen;
        public void Open() => _inner.Open();
        public void Close() => _inner.Close();
        public void Dispose() => _inner.Dispose();
        public void Write(ReadOnlySpan<byte> data)
        {
            lock (_writeLock)
            {
                if (FailWrites)
                {
                    // The old SerialTransport did exactly this: Faulted raised while the write lock is held.
                    var ex = new IOException("write timeout");
                    Faulted?.Invoke(ex);
                    throw ex;
                }
            }
            _inner.Write(data); // the simulator emits replies synchronously; never do that under the write lock
        }
        public event Action<string>? LineReceived;
        public event Action<Exception>? Faulted;
    }

    [Fact]
    public async Task FaultRaisedInsideWriteDoesNotDeadlock()
    {
        var sim = new SimulatedGrblTransport { TimeScale = 1, BootDelayMs = 300 };
        var t = new HostileTransport(sim);
        var c = new GrblController();
        await c.ConnectAsync(t);
        await WaitUntil(() => c.LastStatus?.State == MachineState.Idle, 3000);
        var done = new TaskCompletionSource<JobResult>();
        c.JobFinished += r => done.TrySetResult(r);
        c.StartJob(MakeJob(Square(20), dry: true));
        await WaitUntil(() => c.LastStatus?.State == MachineState.Run, 3000);
        t.FailWrites = true;
        var res = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(JobOutcome.ConnectionLost, res.Outcome);
        await WaitUntil(() => c.Link == LinkState.Disconnected, 5000);
        // The controller lock must still be free: these would hang on a deadlock.
        var probe = Task.Run(() => { _ = c.IsJobRunning; c.EmergencyStop(); });
        Assert.Same(probe, await Task.WhenAny(probe, Task.Delay(3000))); // otherwise the controller lock is stuck
        sim.Dispose();
    }

    // ───────────── simulator fidelity (#6) ─────────────

    [Fact]
    public async Task SimulatorModelsHoldDecelerationAndResetSemantics()
    {
        var sim = new SimulatedGrblTransport { TimeScale = 1, RebootOnOpen = false };
        var lines = new List<string>();
        sim.LineReceived += l => { lock (lines) lines.Add(l); };
        sim.Open();
        string Status() { sim.Write(new[] { Realtime.StatusQuery }); lock (lines) return lines.Last(l => l.StartsWith('<')); }
        sim.Write(Encoding.ASCII.GetBytes("G1 X50 F1000\n"));
        await WaitUntil(() => Status().StartsWith("<Run"), 2000);
        sim.Write(new[] { Realtime.FeedHold });
        Assert.StartsWith("<Hold:1", Status());
        await WaitUntil(() => Status().StartsWith("<Hold:0"), 2000);
        lock (lines) lines.Clear();
        sim.Write(new[] { Realtime.SoftReset });
        lock (lines)
        {
            Assert.DoesNotContain("ALARM:3", lines); // reset after the hold completed keeps the position
            Assert.Contains(lines, l => l.StartsWith("Grbl "));
        }
        await Task.Delay(300); // soft-reset service messages
        lock (lines) Assert.Contains("[MSG:TELNET Started 8080]", lines);
        Assert.StartsWith("<Idle", Status());

        sim.Write(Encoding.ASCII.GetBytes("G1 X0 F1000\n"));
        await WaitUntil(() => Status().StartsWith("<Run"), 2000);
        lock (lines) lines.Clear();
        sim.Write(new[] { Realtime.SoftReset });
        lock (lines)
        {
            int a = lines.IndexOf("ALARM:3");
            int b = lines.FindIndex(l => l.StartsWith("Grbl "));
            Assert.True(a >= 0 && b > a, "reset during motion: ALARM:3 first, then the banner");
        }
        sim.Dispose();
    }
}
