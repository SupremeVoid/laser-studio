using System.Globalization;
using System.Text;
using LaserStudio.Core.Gcode;
using LaserStudio.Core.Grbl;
using LaserStudio.Core.Machine;

namespace LaserStudio.Core.Transport;

/// <summary>
/// In-process GRBL 1.1 emulator modelled on the Hanboost T1 Pro. It enforces the real RX buffer and
/// planner limits, moves in (scaled) real time, answers status queries and realtime commands, and
/// reports where the laser WOULD have burned – nothing physical is driven.
/// </summary>
public sealed class SimulatedGrblTransport : ITransport
{
    private readonly object _lock = new();
    private readonly MachineConfig _cfg;
    private readonly StringBuilder _rx = new();
    private int _rxBytes;
    private readonly Queue<Block> _planner = new();
    private Block? _current;
    private double _currentProgress; // mm travelled in current block
    private Pt _pos;
    private double _z;        // executed Z (machine = work: Z offsets are not modelled)
    private double _zPlanned; // Z at the end of everything parsed so far
    private bool _parserBlocked; // a G4 dwell is pending: GRBL's parser blocks (no RX processing, ok after the dwell)
    private MachineState _state = MachineState.Idle;
    private bool _hold;
    private double _holdDecelLeft; // simulated seconds of deceleration left after a feed hold (Hold:1)
    private double _holdSpeed;     // mm/s at the moment the hold was requested
    private bool _checkMode;
    private GcodeInterpreter _interp = new();
    private Thread? _worker;
    private volatile bool _running;
    private readonly Dictionary<string, string> _settings;
    private const int LineBufferSize = 256;

    /// <summary>Reproduce the T1 Pro boot: ALARM, WiFi messages, then an unsolicited "ok" + auto-unlock.</summary>
    public bool EmulateBootSequence { get; set; } = true;
    public int BootDelayMs { get; set; } = 1200;
    /// <summary>
    /// True (default): opening the port reboots the ESP32 (banner + full boot). False: the board keeps running when
    /// the port is opened, prints nothing and only answers after the host sends Ctrl-X.
    /// </summary>
    public bool RebootOnOpen { get; set; } = true;
    /// <summary>
    /// Real T1 Pro behaviour on a soft reset (Ctrl-X): banner, "ok", then (after the WiFi services restart)
    /// "[MSG:HTTP Started]", "[MSG:TELNET Started 8080]" and a second unsolicited "ok". No re-lock, no unlock messages.
    /// </summary>
    public bool SoftResetServiceMessages { get; set; } = true;
    public int SoftResetServicesDelayMs { get; set; } = 150;
    /// <summary>
    /// Print "[MSG:'$H'|'$X' to unlock]" when a soft reset leaves the machine in ALARM (ALARM:3). The T1 Pro does not
    /// (it comes back in ALARM silently), so the default is false.
    /// </summary>
    public bool SoftResetAlarmUnlockMessage { get; set; }
    /// <summary>
    /// Delay between the ALARM:3 (or nothing) a soft reset prints immediately and the banner of the re-initialised
    /// firmware (real hardware: the reset takes a moment; 0 = banner at once, inside the write).
    /// </summary>
    public int SoftResetBannerDelayMs { get; set; }
    /// <summary>Test hook: swallow the next N "ok" responses (emulates a lost/garbled acknowledgement).</summary>
    public int DropNextOks { get; set; }
    private int _bootPhase; // 0 = done, 1 = waiting for unlock (full boot), 2 = soft reset re-initialising; ≠ 0: no status reports, RX not processed
    private double _bootTimer;
    private double _servicesTimer = -1; // >= 0: soft-reset service messages pending

    /// <summary>Simulation speed multiplier (1 = real time).</summary>
    public double TimeScale { get; set; } = 1.0;
    /// <summary>Set when the host overflowed the 512 byte RX buffer (a host bug the tests check for).</summary>
    public bool RxOverflowDetected { get; private set; }
    public int MaxRxBytesSeen { get; private set; }
    public double LaserOnSeconds { get; private set; }
    public long LinesProcessed { get; private set; }
    /// <summary>Interpreter problem text behind the last error:20/22 answer (diagnostics; invariant culture).</summary>
    public string? LastProblem { get; private set; }

    /// <summary>Fires for every simulated burn: from, to, S value (machine coordinates).</summary>
    public event Action<Pt, Pt, double>? Burned;
    public event Action<string>? LineReceived;
    public event Action<Exception>? Faulted;

    /// <summary>The emulated firmware settings ($$). Tests may edit them before <see cref="Open"/>.</summary>
    public IDictionary<string, string> FirmwareSettings => _settings;

    public string Name => "Simulator";
    public bool IsOpen => _running;

    /// <param name="Dwell">Seconds spent without XY motion: a G4 dwell (<paramref name="G4"/>) or a Z-only move.</param>
    /// <param name="G4">G4 dwell: GRBL reports Idle while dwelling and acknowledges the line only when the dwell ends.</param>
    /// <param name="ZTo">Z position reached at the end of the block (Z moves are executed but not drawn).</param>
    private sealed record Block(Pt From, Pt To, double FeedMmMin, double S, LaserMode Mode, bool Rapid, bool Jog, double Dwell,
        bool G4 = false, double? ZTo = null);

    public SimulatedGrblTransport(MachineConfig? cfg = null)
    {
        _cfg = cfg?.Clone() ?? new MachineConfig();
        _settings = new Dictionary<string, string>
        {
            ["0"] = "10", ["1"] = "25", ["2"] = "0", ["3"] = "2", ["4"] = "0", ["5"] = "1", ["6"] = "0",
            ["10"] = "0", ["11"] = "0.010", ["12"] = "0.002", ["13"] = "0", ["20"] = "0", ["21"] = "1", ["22"] = "1",
            ["23"] = "3", ["24"] = "300.000", ["25"] = "500.000", ["26"] = "250.000", ["27"] = "1.000",
            ["30"] = F(_cfg.MaxS), ["31"] = F(_cfg.MinS), ["32"] = _cfg.LaserModeEnabled ? "1" : "0",
            ["100"] = "106.660", ["101"] = "106.660", ["102"] = "80.000",
            ["110"] = F(_cfg.MaxRateX), ["111"] = F(_cfg.MaxRateY), ["112"] = "6000.000",
            ["120"] = F(_cfg.AccelX), ["121"] = F(_cfg.AccelY), ["122"] = "500.000",
            ["130"] = F(_cfg.TravelX), ["131"] = F(_cfg.TravelY), ["132"] = "50.000",
        };
    }

    private static string F(double v) => v.ToString("0.000", CultureInfo.InvariantCulture);

    public void Open()
    {
        if (_running) return;
        _running = true;
        _worker = new Thread(Worker) { IsBackground = true, Name = "GRBL simulator" };
        _worker.Start();
        if (RebootOnOpen) FullBoot();
    }

    /// <summary>Emulates a spontaneous ESP32 reboot (brown-out, watchdog) while connected: full boot sequence.</summary>
    public void SimulateSpontaneousReboot() => FullBoot();

    private void FullBoot()
    {
        lock (_lock)
        {
            _planner.Clear();
            _current = null;
            _rx.Clear();
            _rxBytes = 0;
            _hold = false;
            _holdDecelLeft = 0;
            _servicesTimer = -1;
            _parserBlocked = false;
            _zPlanned = _z;
            _interp = new GcodeInterpreter(_pos);
            if (EmulateBootSequence) { _state = MachineState.Alarm; _bootPhase = 1; _bootTimer = 0; }
            else { _state = MachineState.Idle; _bootPhase = 0; }
        }
        Emit("");
        Emit("[MSG:Using machine:SIMULATED THMG L1 MINI]");
        Emit("Grbl 1.1h ['$' for help]");
        Emit("ok");
    }

    public void Close()
    {
        _running = false;
        if (_worker is { } t && t != Thread.CurrentThread) t.Join(500);
        _worker = null;
    }

    public void Dispose() => Close();

    /// <summary>Simulates the USB cable being pulled.</summary>
    public void SimulateDisconnect()
    {
        _running = false;
        Faulted?.Invoke(new IOException("Simulated USB disconnect"));
    }

    private void Emit(string line)
    {
        try { LineReceived?.Invoke(line); } catch { }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        if (!_running) throw new InvalidOperationException("Simulator not open.");
        var outLines = new List<string>();
        lock (_lock)
        {
            foreach (var b in data)
            {
                switch (b)
                {
                    case Realtime.StatusQuery:
                        if (_bootPhase == 0) outLines.Add(StatusReport()); // no status reports while the ESP32 boots
                        continue;
                    case Realtime.FeedHold:
                        if (_state is MachineState.Run or MachineState.Jog)
                        {
                            _hold = true;
                            _state = MachineState.Hold;
                            // Hold:1 – decelerate at the configured acceleration before the hold completes (Hold:0).
                            _holdSpeed = _current is { } cb && cb.Dwell <= 0 ? CurrentSpeed(cb) : 0;
                            double accel = Math.Max(1, Math.Min(_cfg.AccelX, _cfg.AccelY));
                            _holdDecelLeft = _holdSpeed > 0 ? Math.Max(0.02, _holdSpeed / accel) : 0;
                        }
                        continue;
                    case Realtime.CycleStart:
                        if (_state == MachineState.Hold)
                        {
                            _hold = false;
                            _holdDecelLeft = 0;
                            _state = _current is null && _planner.Count == 0 ? MachineState.Idle : MachineState.Run;
                        }
                        continue;
                    case Realtime.SoftReset: outLines.AddRange(SoftResetLocked()); continue;
                    case Realtime.JogCancel:
                        if (_state == MachineState.Jog) { _planner.Clear(); _current = null; _state = MachineState.Idle; }
                        continue;
                }
                if (b >= 0x80) continue; // other extended realtime bytes: accepted, ignored
                _rx.Append((char)b);
                _rxBytes++;
                if (_rxBytes > MaxRxBytesSeen) MaxRxBytesSeen = _rxBytes;
                if (_rxBytes > _cfg.RxBufferSize) RxOverflowDetected = true;
            }
        }
        foreach (var l in outLines) Emit(l);
    }

    private List<string> SoftResetLocked()
    {
        var o = new List<string>();
        // GRBL only raises ALARM:3 when the reset interrupts motion: during Run/Jog/Home, or during a feed hold
        // that is still decelerating (Hold:1). A reset after the hold completed (Hold:0) keeps the position.
        // A G4 dwell is not motion (GRBL reports Idle while dwelling): a reset during it raises no alarm.
        bool moving = _hold ? _holdDecelLeft > 0 : (_current is { G4: false } || _planner.Count > 0);
        if (_bootPhase != 0) moving = false;
        _planner.Clear();
        _current = null;
        _rx.Clear();
        _rxBytes = 0;
        _hold = false;
        _holdDecelLeft = 0;
        _parserBlocked = false;
        _zPlanned = _z;
        // Reset restores default modal state; G54 offset (stored in EEPROM) persists, G92 is cleared.
        _interp = new GcodeInterpreter(_pos);
        // Real GRBL reports the alarm first (protocol_exec_rt_system), then re-initialises and prints the banner.
        if (moving) { _state = MachineState.Alarm; o.Add("ALARM:3"); }
        else if (_state != MachineState.Alarm) _state = MachineState.Idle;
        if (_bootPhase != 0) return o; // still booting: the reset is swallowed by the ongoing boot
        if (SoftResetBannerDelayMs > 0)
        {
            _bootPhase = 2;
            _bootTimer = 0;
            return o;
        }
        o.AddRange(SoftResetBannerLocked());
        return o;
    }

    private List<string> SoftResetBannerLocked()
    {
        var o = new List<string>();
        o.Add("");
        o.Add("Grbl 1.1h ['$' for help]");
        if (_state == MachineState.Alarm && SoftResetAlarmUnlockMessage) o.Add("[MSG:'$H'|'$X' to unlock]");
        o.Add("ok");
        _servicesTimer = SoftResetServiceMessages ? 0 : -1;
        return o;
    }

    private double CurrentSpeed(Block b) => Math.Max(1, Math.Min(b.Rapid ? _cfg.MaxFeed : b.FeedMmMin, _cfg.MaxFeed)) / 60.0;

    private string StatusReport()
    {
        var wco = _interp.Offset;
        var w = _pos - wco;
        string st = _state == MachineState.Hold ? (_holdDecelLeft > 0 ? "Hold:1" : "Hold:0") : _state.ToString();
        bool moving = !_hold || _holdDecelLeft > 0;
        double feed = _current is { G4: false } c && moving ? Math.Min(c.FeedMmMin, _cfg.MaxFeed) : 0;
        double s = _current is { G4: false } c2 && moving && !c2.Rapid && c2.Mode != LaserMode.Off ? c2.S : 0;
        // A running dwell is not a planner block (the planner is empty while GRBL dwells).
        int bf = _cfg.PlannerBlocks - _planner.Count - (_current is null or { G4: true } ? 0 : 1);
        return string.Create(CultureInfo.InvariantCulture,
            $"<{st}|WPos:{w.X:0.000},{w.Y:0.000},{_z:0.000}|Bf:{bf},{_cfg.RxBufferSize - _rxBytes}|FS:{feed:0},{s:0}|WCO:{wco.X:0.000},{wco.Y:0.000},0.000>");
    }

    private void Worker()
    {
        // Problem texts of the interpreter (and every number this thread formats) must not depend on the OS culture.
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        double last = 0;
        while (_running)
        {
            Thread.Sleep(4);
            double now = sw.Elapsed.TotalSeconds;
            double realDt = now - last;
            double dt = realDt * TimeScale;
            last = now;
            var outLines = new List<string>();
            var burns = new List<(Pt, Pt, double)>();
            lock (_lock)
            {
                if (_bootPhase == 2)
                {
                    _bootTimer += realDt * 1000;
                    if (_bootTimer >= SoftResetBannerDelayMs)
                    {
                        _bootPhase = 0;
                        outLines.AddRange(SoftResetBannerLocked());
                    }
                }
                if (_bootPhase == 1)
                {
                    _bootTimer += realDt * 1000; // real milliseconds, not scaled
                    if (_bootTimer >= BootDelayMs)
                    {
                        _bootPhase = 0;
                        outLines.Add("[MSG:Local access point SIM started, 192.168.4.1]");
                        outLines.Add("[MSG:'$H'|'$X' to unlock]");
                        outLines.Add("ok");
                        outLines.Add("[MSG:Caution: Unlocked]");
                        _state = MachineState.Idle;
                    }
                }
                if (_servicesTimer >= 0)
                {
                    _servicesTimer += realDt * 1000;
                    if (_servicesTimer >= SoftResetServicesDelayMs)
                    {
                        _servicesTimer = -1;
                        outLines.Add("[MSG:HTTP Started]");
                        outLines.Add("[MSG:TELNET Started 8080]");
                        outLines.Add("ok");
                    }
                }
                Advance(dt, burns, outLines);
                if (_bootPhase == 0) ProcessRx(outLines);
            }
            foreach (var l in outLines) Emit(l);
            foreach (var (a, b, s) in burns) { try { Burned?.Invoke(a, b, s); } catch { } }
        }
    }

    private void Advance(double dt, List<(Pt, Pt, double)> burns, List<string> outLines)
    {
        double speedFactor = 1;
        if (_hold)
        {
            if (_holdDecelLeft <= 0) return; // Hold:0 – motion stopped
            double take = Math.Min(dt, _holdDecelLeft);
            _holdDecelLeft -= take;
            dt = take;
            speedFactor = 0.5; // average speed of a linear ramp down to zero
        }
        while (dt > 0)
        {
            if (_current is null)
            {
                if (_planner.Count == 0)
                {
                    if (_state is MachineState.Run or MachineState.Jog) _state = MachineState.Idle;
                    if (_hold) _holdDecelLeft = 0; // nothing left to decelerate: hold complete
                    return;
                }
                _current = _planner.Dequeue();
                _currentProgress = 0;
                if (_state != MachineState.Alarm && !_hold)
                    _state = _current.G4 ? MachineState.Idle : _current.Jog ? MachineState.Jog : MachineState.Run;
            }
            var b = _current;
            if (b.Dwell > 0 || b.G4)
            {
                double take = Math.Min(dt, b.Dwell - _currentProgress);
                _currentProgress += take;
                dt -= take;
                if (!b.G4 && !b.Rapid && b.Mode != LaserMode.Off && b.S > 0 && _cfg.LaserModeEnabled)
                    LaserOnSeconds += take; // Z-only feed move with the laser on: burns in place
                if (_currentProgress >= b.Dwell - 1e-9)
                {
                    _current = null;
                    if (b.ZTo is { } zt) _z = zt;
                    if (b.G4)
                    {
                        // GRBL acknowledges a dwell only when it has ended; the parser resumes reading.
                        _parserBlocked = false;
                        AddOk(outLines);
                    }
                }
                continue;
            }
            double len = Pt.Dist(b.From, b.To);
            double speed = CurrentSpeed(b) * speedFactor;
            double remaining = len - _currentProgress;
            double step = Math.Min(remaining, speed * dt);
            var startPt = _pos;
            _currentProgress += step;
            dt -= step / speed;
            _pos = len <= 1e-12 ? b.To : b.From + (b.To - b.From) * (_currentProgress / len);
            bool burns_ = !b.Rapid && b.Mode != LaserMode.Off && b.S > 0 && _cfg.LaserModeEnabled;
            if (burns_ && step > 0)
            {
                burns.Add((startPt, _pos, b.S));
                LaserOnSeconds += step / speed;
            }
            if (_currentProgress >= len - 1e-9) { _pos = b.To; _current = null; if (b.ZTo is { } zt) _z = zt; }
        }
    }

    private void ProcessRx(List<string> o)
    {
        while (true)
        {
            if (_parserBlocked) return;                            // dwelling: the parser is blocked until the dwell ends
            if (_planner.Count + 1 >= _cfg.PlannerBlocks) return; // planner full: GRBL stops reading
            int nl = -1;
            for (int i = 0; i < _rx.Length; i++) if (_rx[i] == '\n') { nl = i; break; }
            if (nl < 0) return;
            var line = _rx.ToString(0, nl).TrimEnd('\r');
            _rx.Remove(0, nl + 1);
            _rxBytes -= nl + 1;
            LinesProcessed++;
            foreach (var r in HandleLine(line.Trim()))
            {
                if (r == "ok") AddOk(o);
                else o.Add(r);
            }
        }
    }

    private void AddOk(List<string> o)
    {
        if (DropNextOks > 0) { DropNextOks--; return; }
        o.Add("ok");
    }

    private IEnumerable<string> HandleLine(string line)
    {
        if (line.Length == 0) return new[] { "ok" };
        if (line.Length > LineBufferSize) return new[] { "error:11" };
        if (line[0] == '$') return HandleSystem(line);
        if (_state == MachineState.Alarm) return new[] { "error:9" };
        return HandleGcode(line, jog: false);
    }

    private IEnumerable<string> HandleSystem(string line)
    {
        var u = line.ToUpperInvariant();
        bool idleish = _state is MachineState.Idle or MachineState.Alarm;
        switch (u)
        {
            case "$I":
                return new[] { "[PRODUCER:SIMULATOR]", "[VER:1.1h.SIM:]", $"[OPT:VPH,{_cfg.PlannerBlocks},{_cfg.RxBufferSize}]", "ok" };
            case "$$":
                {
                    var l = _settings.OrderBy(k => int.Parse(k.Key, CultureInfo.InvariantCulture)).Select(k => $"${k.Key}={k.Value}").ToList();
                    l.Add("ok");
                    return l;
                }
            case "$G":
                {
                    var mode = _interp.Laser switch { LaserMode.Constant => "M3", LaserMode.Dynamic => "M4", _ => "M5" };
                    return new[] { string.Create(CultureInfo.InvariantCulture,
                        $"[GC:G{_interp.MotionMode} G54 G17 {(_interp.Inches ? "G20" : "G21")} {(_interp.Absolute ? "G90" : "G91")} G94 {mode} M9 T0 F{_interp.Feed:0} S{_interp.S:0}]"), "ok" };
                }
            case "$#":
                return new[] { "[G54:0.000,0.000,0.000]", string.Create(CultureInfo.InvariantCulture, $"[G92:{_interp.Offset.X:0.000},{_interp.Offset.Y:0.000},0.000]"), "ok" };
            case "$X":
                if (_state == MachineState.Alarm) _state = MachineState.Idle;
                return new[] { "[MSG:Caution: Unlocked]", "ok" };
            case "$H":
                if (!idleish) return new[] { "error:8" };
                _pos = new Pt(0, 0);
                _state = MachineState.Idle;
                _interp = new GcodeInterpreter(_pos);
                return new[] { "ok" };
            case "$C":
                _checkMode = !_checkMode;
                _state = _checkMode ? MachineState.Check : MachineState.Idle;
                return new[] { _checkMode ? "[MSG:Enabled]" : "[MSG:Disabled]", "ok" };
        }
        if (u.StartsWith("$J=", StringComparison.Ordinal))
        {
            if (_state is not (MachineState.Idle or MachineState.Jog)) return new[] { "error:8" };
            return HandleGcode(line[3..], jog: true);
        }
        int eq = u.IndexOf('=');
        if (eq > 1 && int.TryParse(u[1..eq], out var num))
        {
            if (!idleish) return new[] { "error:8" };
            _settings[num.ToString(CultureInfo.InvariantCulture)] = u[(eq + 1)..];
            return new[] { "ok" };
        }
        return new[] { "error:3" };
    }

    private IEnumerable<string> HandleGcode(string line, bool jog)
    {
        if (jog)
        {
            var up = line.ToUpperInvariant();
            if (up.Contains('M') || up.Contains('S')) return new[] { "error:16" };
            if (!up.Contains('F')) return new[] { "error:22" };
        }
        // Z is configured on the T1 Pro ($132=50): the firmware executes Z words. The XY interpreter rejects them (jobs must
        // never contain Z – that is the job validator's business), so they are taken out here and executed separately.
        List<GcodeWord>? zWords = null;
        bool zNoMotion = false; // Z inside G4 / G10 / G92 / G28 / G30: no Z motion modelled
        bool g53 = false;
        if (GcodeInterpreter.TryParseWords(GcodeInterpreter.StripComments(line), out var words, out _) && words.Any(w => w.Letter == 'Z'))
        {
            zWords = words.Where(w => w.Letter == 'Z').ToList();
            zNoMotion = words.Any(w => w.Letter == 'G' && w.Value is 4 or 10 or 92 or 92.1 or 28 or 28.1 or 30 or 30.1);
            g53 = words.Any(w => w.Letter == 'G' && w.Value == 53);
            line = string.Join(' ', words.Where(w => w.Letter != 'Z').Select(w => w.Text));
        }
        // Jogs run on a throw-away copy so they never alter the parser's modal state (GRBL behaviour).
        var interp = jog ? _interp.Clone() : _interp;
        var problemsBefore = interp.Problems.Count;
        List<MotionSegment> segs;
        try { segs = interp.Execute(line, 0).ToList(); }
        catch { return new[] { "error:20" }; }
        if (interp.Problems.Count > problemsBefore)
        {
            LastProblem = interp.Problems[^1];
            return new[] { LastProblem.Contains("without F", StringComparison.Ordinal) ? "error:22" : "error:20" };
        }

        double? zTarget = null;
        double zTime = 0;
        if (zWords is { Count: > 0 } && !zNoMotion)
        {
            double unit = interp.Inches ? 25.4 : 1.0;
            double zv = zWords[^1].Value * unit;
            double zt = g53 || interp.Absolute ? zv : _zPlanned + zv;
            if (Math.Abs(zt - _zPlanned) > 1e-9)
            {
                bool rapidZ = interp.MotionMode == 0;
                if (!rapidZ && interp.Feed <= 0) return new[] { "error:22" };
                double maxZ = _settings.TryGetValue("112", out var z112)
                    && double.TryParse(z112, NumberStyles.Float, CultureInfo.InvariantCulture, out var zr) && zr > 0 ? zr : 6000;
                double rate = rapidZ ? maxZ : Math.Min(interp.Feed * unit, maxZ);
                zTime = Math.Abs(zt - _zPlanned) / Math.Max(rate, 1) * 60.0;
                zTarget = zt;
            }
        }

        foreach (var s in segs)
        {
            if (s.DwellSeconds <= 0)
            {
                var t = s.To;
                bool outOfTravel = t.X < -0.001 || t.Y < -0.001 || t.X > _cfg.TravelX + 0.001 || t.Y > _cfg.TravelY + 0.001;
                if (outOfTravel)
                {
                    if (jog) return new[] { "error:15" };
                    if (_cfg.HardLimits)
                    {
                        _planner.Clear();
                        _current = null;
                        _state = MachineState.Alarm;
                        return new[] { "ALARM:1", "[MSG:Reset to continue]" };
                    }
                }
            }
        }
        if (jog) _interp.SetPosition(interp.Position);
        if (zTarget is { } zEnd) _zPlanned = zEnd;
        bool dwell = segs.Any(s => s.DwellSeconds > 0);
        if (!_checkMode)
        {
            for (int k = 0; k < segs.Count; k++)
            {
                var s = segs[k];
                bool isDwell = s.DwellSeconds > 0;
                double? zTo = k == segs.Count - 1 && !isDwell ? zTarget : null;
                _planner.Enqueue(new Block(s.From, s.To, s.Feed, s.S, s.Mode, s.Rapid, jog, s.DwellSeconds, G4: isDwell, ZTo: zTo));
            }
            if (zTarget is { } zOnly && (segs.Count == 0 || segs[^1].DwellSeconds > 0))
                _planner.Enqueue(new Block(_pos, _pos, interp.Feed, interp.S, interp.Laser, interp.MotionMode == 0, jog, zTime, ZTo: zOnly));
            if (dwell)
            {
                // Real GRBL: the parser waits for the planner to drain, dwells, and only then sends the ok.
                _parserBlocked = true;
                return Array.Empty<string>();
            }
        }
        else if (zTarget is { } zc) _z = zc;
        return new[] { "ok" };
    }
}
