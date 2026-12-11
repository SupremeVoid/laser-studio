using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LaserStudio.Core.Gcode;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Transport;

namespace LaserStudio.Core.Grbl;

public enum LinkState { Disconnected, Connecting, Connected }

public enum LogDirection { Sent, Received, Info, Warning, Error }

public sealed record LogEntry(DateTime Time, LogDirection Direction, string Text);

public sealed record CommandResult(bool Ok, int ErrorCode, IReadOnlyList<string> Lines)
{
    public string Describe() => Ok ? "ok" : GrblCodes.DescribeError(ErrorCode);
}

public enum JobOutcome { Completed, Stopped, EmergencyStopped, Error, Alarm, ConnectionLost, DeviceReset }

public sealed record JobProgress(
    int LinesTotal, int LinesSent, int LinesAcked, TimeSpan Elapsed, TimeSpan EstimatedTotal,
    TimeSpan EstimatedRemaining, double Fraction, bool Paused, int LinesExecuted = 0);

public sealed record JobResult(JobOutcome Outcome, string Message, TimeSpan Elapsed, int LinesAcked, int LinesTotal);

/// <summary>A validated, ready-to-stream program.</summary>
public sealed class GcodeJob
{
    public required string Name { get; init; }
    public required IReadOnlyList<string> Lines { get; init; }
    public required JobAnalysis Analysis { get; init; }
    public bool DryRun { get; init; }
}

/// <summary>
/// Owns the GRBL link: handshake, status polling, character-counting streaming, job lifecycle,
/// realtime commands and safety interlocks. All events are raised on background threads.
/// </summary>
/// <remarks>
/// Locking rules: <c>_lock</c> guards the queues and job state. Line data is written to the transport while holding
/// <c>_lock</c> (keeps the byte order identical to the ok-counting order); realtime bytes (status query, feed hold,
/// soft reset, e-stop) are always written WITHOUT <c>_lock</c>, so they never wait for it. Transport faults are
/// handled on the thread pool, never on the call stack of a write.
/// </remarks>
public sealed class GrblController : IDisposable
{
    private readonly object _lock = new();
    private ITransport? _transport;
    private readonly LinkedList<Pending> _inFlight = new();
    private int _inFlightBytes;
    private readonly Queue<Pending> _outbox = new();
    private Timer? _pollTimer;
    private volatile LinkState _link = LinkState.Disconnected;
    private DateTime _lastRx = DateTime.MinValue;
    private DateTime _lastLineRx = DateTime.MinValue; // last non-status line (boot quiet detection; status replies are polled)
    private DateTime _lastStatusAt = DateTime.MinValue;
    private readonly List<string> _bannerLines = new();
    private volatile bool _bannerSeen;
    private volatile bool _unlockedSeen;
    private DateTime _laserOnIdleSince = DateTime.MinValue;
    private volatile bool _laserArmed;

    // Boot / reset synchronisation
    private enum SyncState { Ready, ResetPending, Rebooting }
    /// <summary>Ready: commands accepted. ResetPending: the host sent Ctrl-X and waits for the banner. Rebooting: banner seen, waiting for the boot to settle + ok-sync.</summary>
    private volatile SyncState _sync = SyncState.Ready;
    private long _bootEpoch;                 // incremented on every banner (under _lock)
    private DateTime _bannerAt = DateTime.MinValue;
    private volatile bool _unlockMsgSeen;    // "[MSG:'$H'|'$X' to unlock]" since the last banner
    private MachineState? _stateAfterBanner; // state of the latest status report received after the last banner
    private int _strayOks;                   // oks/errors that matched no command (diagnostics + sync)
    private int _staleIdleReports;           // lost-ok resync (finding: in-flight entries that never get an ok)
    private bool _absPosKnown;               // a status report carried MPos or WCO (MPos derivation is exact)
    private volatile bool _hostResetPending; // the host wrote Ctrl-X and has not seen the resulting banner yet
    private long _hostResetSentTicks;        // UTC ticks of the last host Ctrl-X (Interlocked)
    private volatile bool _bannerSelfInitiated; // the latest banner answered our own Ctrl-X (no auto-unlock expected)
    private long _statusSeq;                 // incremented for every status report (Interlocked)
    private DateTime _idleSince = DateTime.MinValue; // start of the current continuous "Idle, RX + planner empty" period (under _lock)

    // Jog tracking (host-side commanded target, so queued jogs never stack past the travel)
    private Pt? _jogTarget;
    private int _jogsInFlight;
    private DateTime _jogAckAt = DateTime.MinValue;

    // Job state
    private GcodeJob? _job;
    private int _jobNext;
    private int _jobAcked;
    // Position-based progress tracking: cumulative predicted time at the end of each motion segment.
    private double[] _segEnd = Array.Empty<double>();
    private int _trackSeg;
    private double _trackDone;
    private int _trackLines;
    private readonly Stopwatch _jobClock = new();
    private DateTime _allAckedAt;
    private bool _jobPaused;
    private volatile bool _stopping;
    private volatile JobOutcome _stopOutcome;

    public MachineConfig Config { get; private set; } = new();
    public GrblStatus? LastStatus { get; private set; }
    public LinkState Link => _link;
    public string? FirmwareVersion { get; private set; }
    public string? Producer { get; private set; }
    public string? MachineName { get; private set; }
    public IReadOnlyDictionary<string, string> Settings => _settings;
    private Dictionary<string, string> _settings = new();
    public bool IsJobRunning { get { lock (_lock) return _job is not null; } }
    public bool IsSimulator => _transport is SimulatedGrblTransport;
    public ITransport? Transport => _transport;

    /// <summary>True while the controller is resetting / rebooting; commands and jobs are refused until it is synchronised again.</summary>
    public bool IsRestarting => _sync != SyncState.Ready;
    /// <summary>
    /// True when the last $$ read contained the settings the safety checks depend on ($30, $32, $130, $131).
    /// Jobs are refused while false.
    /// </summary>
    public bool ConfigTrusted { get; private set; }
    /// <summary>Number of commands waiting for an ok (sent or queued). Diagnostics.</summary>
    public int PendingCommandCount { get { lock (_lock) return _inFlight.Count + _outbox.Count; } }
    /// <summary>Maximum time to wait for the firmware's boot / auto-unlock to settle after a banner.</summary>
    public int BootSyncTimeoutMs { get; set; } = 8000;
    /// <summary>
    /// After a reset the host initiated itself (Ctrl-X from stop / e-stop / manual reset) no auto-unlock follows: the
    /// boot counts as settled after the first status report plus this much silence (no other lines). Alarm included.
    /// </summary>
    public int SelfResetQuietMs { get; set; } = 500;
    /// <summary>A banner within this many seconds after our own Ctrl-X counts as the answer to it (self-initiated reset).</summary>
    public double SelfResetWindowSeconds { get; set; } = 5;
    /// <summary>True if the latest controller banner was the answer to a soft reset the host sent (not a spontaneous reboot / port-open boot).</summary>
    public bool LastResetWasHostInitiated => _bannerSelfInitiated;
    /// <summary>
    /// Lost-acknowledgement resync: the machine must have been continuously Idle (RX buffer and planner empty, nothing
    /// queued on the host) for at least this long before expired, never-acknowledged entries are dropped.
    /// Entries containing a dwell (G4) are never dropped (GRBL reports Idle while it dwells).
    /// </summary>
    public double LostAckIdleSeconds { get; set; } = 2.0;
    /// <summary>Machine position the homing cycle ends at (the T1 Pro homes to X0 Y0 with homing-force-origin). Null: any position.</summary>
    public Pt? HomedPositionMachine { get; set; } = new Pt(0, 0);
    /// <summary>Tolerance for <see cref="HomedPositionMachine"/> (covers the pull-off distance).</summary>
    public double HomedPositionToleranceMm { get; set; } = 2.0;
    /// <summary>How long <see cref="HomeAsync"/> waits after the ok for a status report confirming Idle at the homed position.</summary>
    public int HomeConfirmTimeoutMs { get; set; } = 3000;

    /// <summary>Hard cap on S that any streamed line may contain (defence in depth; set from the active laser module).</summary>
    public double MaxSAllowed { get; set; } = 1000;
    /// <summary>Seconds without any byte from the controller during a job before declaring the link dead.</summary>
    public double WatchdogSeconds { get; set; } = 3.0;
    /// <summary>
    /// Character-counting window in bytes. The firmware claims a 512 B RX buffer but upstream Grbl_Esp32 uses 256;
    /// 127 B is the conservative default (also limits unsupervised motion after a disconnect).
    /// Values below <see cref="MaxLineLength"/>+1 are raised so that every legal line fits.
    /// </summary>
    public int StreamWindowBytes { get; set; } = 127;
    /// <summary>GRBL line length limit enforced by the host.</summary>
    public const int MaxLineLength = 80;
    /// <summary>Settings $$ must contain for the connection to be trusted.</summary>
    public static readonly IReadOnlyList<string> RequiredSettings = new[] { "30", "32", "130", "131" };
    /// <summary>
    /// Laser interlock. While false, nothing that can emit light (M3/M4 with S&gt;0, or a non-dry-run job) is sent.
    /// Armed only by the start confirmation; disarmed automatically on connect, disconnect, alarm, reset, e-stop and job end.
    /// </summary>
    public bool LaserArmed => _laserArmed;
    /// <summary>False until a successful homing cycle; reset by alarms 1/3/6-9, e-stop and controller resets.</summary>
    public bool PositionTrusted { get; private set; }

    public void ArmLaser() { if (_link == LinkState.Connected && _sync == SyncState.Ready) _laserArmed = true; }
    public void DisarmLaser() => _laserArmed = false;
    public event Action<bool>? PositionTrustChanged;
    private void SetPositionTrusted(bool v)
    {
        if (PositionTrusted == v) return;
        PositionTrusted = v;
        try { PositionTrustChanged?.Invoke(v); } catch { }
    }

    public event Action<LinkState>? LinkChanged;
    public event Action<GrblStatus>? StatusReceived;
    public event Action<LogEntry>? Log;
    public event Action<int>? AlarmRaised;
    public event Action<JobProgress>? JobProgressChanged;
    public event Action<JobResult>? JobFinished;
    public event Action? SettingsUpdated;

    private sealed class Pending
    {
        public required string Line { get; init; }
        public int Bytes => Line.Length + 1;
        public int JobIndex { get; init; } = -1;
        public TaskCompletionSource<CommandResult>? Tcs { get; init; }
        public List<string> Collected { get; } = new();
        /// <summary>Internal handshake/sync command: may be sent while the controller is not Ready.</summary>
        public bool Internal { get; init; }
        /// <summary>
        /// If set, an ok/error only completes this command after a response line matching the marker was received.
        /// Earlier oks are unsolicited boot oks and are dropped (ok-count resynchronisation).
        /// </summary>
        public Func<string, bool>? Marker { get; init; }
        public bool MarkerSeen { get; set; }
        public DateTime SentAt { get; set; }
        public DateTime? ExpiredAt { get; set; }
    }

    // ───────────────────────────── Connection ─────────────────────────────

    public async Task ConnectAsync(ITransport transport, CancellationToken ct = default)
    {
        if (_link != LinkState.Disconnected) throw new InvalidOperationException("Already connected.");
        SetLink(LinkState.Connecting);
        lock (_lock)
        {
            _transport = transport;
            _bannerLines.Clear();
            _bannerSeen = false;
            _unlockedSeen = false;
            _unlockMsgSeen = false;
            _stateAfterBanner = null;
            _absPosKnown = false;
            _jogTarget = null;
            _jogsInFlight = 0;
            _laserArmed = false;
            _hostResetPending = false;
            _bannerSelfInitiated = false;
            _idleSince = DateTime.MinValue;
            _sync = SyncState.Rebooting;
            ConfigTrusted = false;
            LastStatus = null;
            ClearQueuesLocked("connect");
        }
        transport.LineReceived += OnLine;
        transport.Faulted += OnFault;
        try
        {
            transport.Open();
            Info($"Opened {transport.Name}");

            // Wait for a GRBL banner; if the board did not reboot on open, ask for one with a soft reset.
            if (!await WaitForAsync(() => _bannerSeen, 1500, ct))
            {
                Info("No banner yet – sending soft reset (Ctrl-X).");
                WriteRaw(new[] { Realtime.SoftReset });
                if (!await WaitForAsync(() => _bannerSeen, 4000, ct))
                {
                    // ESP32 firmware may be mid-boot; one more chance with a longer wait.
                    if (!await WaitForAsync(() => _bannerSeen, 4000, ct))
                        throw new IOException("Device did not answer like a GRBL controller (no 'Grbl' banner).");
                }
            }
            SetPositionTrusted(false);
            // Status queries are realtime bytes (never answered with "ok"), so polling may start right away;
            // the post-banner state helps to tell a full boot (ALARM → auto-unlock) from a soft reset (Idle).
            _pollTimer = new Timer(_ => PollTick(), null, 100, 200);

            long? synced = null;
            for (int attempt = 0; attempt < 3 && synced is null; attempt++)
            {
                long epoch;
                lock (_lock) epoch = _bootEpoch;
                try
                {
                    if (!await WaitForBootSettledAsync(epoch, ct)) continue; // another banner: start over
                    if (!await ProbeSyncAsync(epoch, ct)) continue;
                    await ReadIdentityAndSettingsAsync(ct);
                    lock (_lock) if (_bootEpoch == epoch) synced = epoch;
                }
                catch (Exception ex) when ((ex is IOException || ex is TimeoutException) && !ct.IsCancellationRequested)
                {
                    bool rebooted;
                    lock (_lock) rebooted = _transport is not null && _bootEpoch != epoch;
                    if (!rebooted) throw;
                    Info("Controller restarted during the handshake – synchronising again.");
                }
            }
            if (synced is null) throw new IOException("The controller kept restarting during the handshake.");

            await WaitForAsync(() => LastStatus is not null, 1500, ct);
            if (LastStatus?.State is MachineState.Idle)
                await EnqueueCommand(ConnectInitLine, TimeSpan.FromSeconds(3), ct, isInternal: true); // known-safe modal state, laser off
            if (!Config.LaserModeEnabled)
                Emit(LogDirection.Error, "Laser mode ($32) is OFF on the controller. Laser jobs are refused until it is enabled.");
            bool rebootedSince;
            lock (_lock)
            {
                if (_transport is null) throw new IOException("Connection lost during the handshake.");
                rebootedSince = _bootEpoch != synced;
                if (!rebootedSince && _sync == SyncState.Rebooting) _sync = SyncState.Ready;
            }
            ConfigTrusted = true;
            SetLink(LinkState.Connected);
            // A banner that arrived after the handshake but before Connected would not have started a resync.
            if (rebootedSince) StartResync(Interlocked.Read(ref _bootEpoch), waitForBoot: true);
        }
        catch
        {
            Disconnect();
            throw;
        }
    }

    /// <summary>Modal state forced after connect: mm, absolute, work coordinate system G54, laser off.</summary>
    public const string ConnectInitLine = "G21 G90 G54 M5 S0";

    private async Task ReadIdentityAndSettingsAsync(CancellationToken ct)
    {
        var info = await EnqueueCommand("$I", TimeSpan.FromSeconds(3), ct, isInternal: true,
            marker: l => l.StartsWith("[VER:", StringComparison.Ordinal));
        foreach (var l in info.Lines)
        {
            if (l.StartsWith("[VER:", StringComparison.Ordinal)) FirmwareVersion = l.Trim('[', ']')[4..];
            else if (l.StartsWith("[PRODUCER:", StringComparison.Ordinal)) Producer = l.Trim('[', ']')[9..];
            else if (l.StartsWith("[OPT:", StringComparison.Ordinal)) Config.ApplyOptions(l);
        }
        if (!await RefreshSettingsCoreAsync(isInternal: true, ct))
            throw new IOException("The controller did not report the settings $30/$32/$130/$131 in its $$ reply. " +
                                  "Travel and laser-mode checks would be based on guesses – refusing to connect.");
    }

    public async Task RefreshSettingsAsync(CancellationToken ct = default) => await RefreshSettingsCoreAsync(isInternal: false, ct);

    /// <summary>Reads $$. Returns false (and marks the configuration untrusted) if required settings are missing.</summary>
    private async Task<bool> RefreshSettingsCoreAsync(bool isInternal, CancellationToken ct)
    {
        var r = await EnqueueCommand("$$", TimeSpan.FromSeconds(4), ct, isInternal,
            marker: l => l.StartsWith('$') && l.Contains('='));
        var dict = new Dictionary<string, string>();
        foreach (var l in r.Lines)
        {
            if (!l.StartsWith('$')) continue;
            int eq = l.IndexOf('=');
            if (eq < 2) continue;
            dict[l[1..eq]] = l[(eq + 1)..].Trim();
        }
        var missing = RequiredSettings.Where(k => !dict.ContainsKey(k)).ToList();
        if (missing.Count > 0)
        {
            ConfigTrusted = false;
            Emit(LogDirection.Error, $"$$ reply is missing {string.Join(", ", missing.Select(k => "$" + k))} – machine configuration is not trusted; jobs are refused.");
            return false;
        }
        _settings = dict;
        var cfg = Config.Clone();
        cfg.ApplySettings(dict);
        Config = cfg;
        ConfigTrusted = true;
        try { SettingsUpdated?.Invoke(); } catch { }
        return true;
    }

    public void Disconnect()
    {
        ITransport? t;
        var finished = new List<Action>();
        lock (_lock)
        {
            t = _transport;
            _transport = null;
            if (_job is not null) finished.Add(FinishJobLocked(JobOutcome.ConnectionLost, "Disconnected by user during job."));
            ClearQueuesLocked("disconnected");
            _bootEpoch++; // invalidates every pending reset/resync continuation
            _sync = SyncState.Rebooting;
        }
        _pollTimer?.Dispose();
        _pollTimer = null;
        if (t is not null)
        {
            t.LineReceived -= OnLine;
            t.Faulted -= OnFault;
            try { t.Close(); } catch { }
            t.Dispose();
        }
        _laserArmed = false;
        SetPositionTrusted(false);
        foreach (var a in finished) a();
        SetLink(LinkState.Disconnected);
    }

    /// <summary>
    /// Transport fault. May be raised on any thread (also from within a write); the real work is queued so it
    /// never runs while the caller holds a transport or controller lock.
    /// </summary>
    private void OnFault(Exception ex)
    {
        var t = _transport;
        ThreadPool.QueueUserWorkItem(_ => HandleFault(t, ex));
    }

    private void HandleFault(ITransport? faulted, Exception ex)
    {
        Action? fin = null;
        lock (_lock)
        {
            if (_transport is null || !ReferenceEquals(_transport, faulted)) return; // already disconnected / new link
            if (_job is not null)
                fin = FinishJobLocked(JobOutcome.ConnectionLost,
                    "USB connection lost during the job. The laser may still be executing buffered moves – switch the engraver OFF now.");
        }
        Emit(LogDirection.Error, $"Connection lost: {ex.Message}");
        fin?.Invoke();
        Disconnect();
    }

    private static async Task<bool> WaitForAsync(Func<bool> cond, int ms, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            if (cond()) return true;
            await Task.Delay(25, ct);
        }
        return cond();
    }

    private void SetLink(LinkState s)
    {
        if (_link == s) return;
        _link = s;
        try { LinkChanged?.Invoke(s); } catch { }
    }

    // ───────────────────────────── Boot / reset synchronisation ─────────────────────────────

    /// <summary>
    /// Waits until the firmware finished (re)booting after the banner of <paramref name="epoch"/>:
    /// "Caution: Unlocked" seen (full T1 Pro boot), or – when no unlock is pending – a status report showing a
    /// non-alarm state followed by a quiet period (soft reset: no re-lock, no unlock messages).
    /// An ALARM state or a pending unlock waits up to <see cref="BootSyncTimeoutMs"/>.
    /// A reset the host initiated itself (<see cref="LastResetWasHostInitiated"/>) never auto-unlocks: it settles on the
    /// first status report (ALARM:3 included) plus <see cref="SelfResetQuietMs"/> of silence.
    /// Returns false if a newer banner arrived meanwhile.
    /// </summary>
    private async Task<bool> WaitForBootSettledAsync(long epoch, CancellationToken ct)
    {
        while (true)
        {
            DateTime bannerAt;
            MachineState? st;
            bool self;
            lock (_lock)
            {
                if (_transport is null) throw new IOException("Disconnected.");
                if (_bootEpoch != epoch) return false;
                bannerAt = _bannerAt;
                st = _stateAfterBanner;
                self = _bannerSelfInitiated;
            }
            var now = DateTime.UtcNow;
            double quiet = (now - _lastLineRx).TotalMilliseconds;
            if (self)
            {
                if (st is { } ss && ss is not MachineState.Unknown && quiet >= SelfResetQuietMs)
                {
                    if (ss == MachineState.Alarm)
                        Emit(LogDirection.Warning, "Controller is in ALARM after the reset (motion was interrupted, position may be lost). Home ($H) or unlock ($X).");
                    return true;
                }
            }
            else if (_unlockedSeen)
            {
                if (quiet >= 250) return true;
            }
            else if (!_unlockMsgSeen && st is { } s && s is not (MachineState.Alarm or MachineState.Unknown) && quiet >= 500)
            {
                return true;
            }
            if ((now - bannerAt).TotalMilliseconds >= BootSyncTimeoutMs)
            {
                Emit(LogDirection.Warning, st == MachineState.Alarm
                    ? "Controller is in ALARM after the restart (no auto-unlock). Home ($H) or unlock ($X)."
                    : string.Create(CultureInfo.InvariantCulture, $"Controller boot did not settle within {BootSyncTimeoutMs / 1000.0:0.#} s – synchronising anyway."));
                return true;
            }
            await Task.Delay(25, ct);
        }
    }

    /// <summary>
    /// Explicit ok-sync: sends $G and only accepts the ok that follows its [GC:…] reply; every earlier ok is a stray
    /// boot ok and is dropped. Then checks that no further stray ok trickles in. Returns false if a newer banner arrived.
    /// </summary>
    private async Task<bool> ProbeSyncAsync(long epoch, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            lock (_lock) if (_bootEpoch != epoch) return false;
            try
            {
                await EnqueueCommand("$G", TimeSpan.FromSeconds(3), ct, isInternal: true,
                    marker: l => l.StartsWith("[GC:", StringComparison.Ordinal));
            }
            catch (TimeoutException) when (attempt < 2)
            {
                lock (_lock) { if (_bootEpoch != epoch) return false; ClearQueuesLocked("sync retry"); }
                continue;
            }
            int stray = Volatile.Read(ref _strayOks);
            await Task.Delay(300, ct);
            lock (_lock) if (_bootEpoch != epoch) return false;
            if (Volatile.Read(ref _strayOks) == stray) return true;
            Info("Late unsolicited 'ok' from the controller – synchronising again.");
        }
        return true;
    }

    private void StartResync(long epoch, bool waitForBoot) => _ = ResyncAsync(epoch, waitForBoot);

    /// <summary>Background resynchronisation after a mid-session banner or an unconfirmed host reset.</summary>
    private async Task ResyncAsync(long epoch, bool waitForBoot)
    {
        try
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (waitForBoot && !await WaitForBootSettledAsync(epoch, CancellationToken.None)) return;
                if (!waitForBoot) await Task.Delay(300);
                try
                {
                    if (!await ProbeSyncAsync(epoch, CancellationToken.None)) return;
                    lock (_lock)
                    {
                        if (_transport is null || _bootEpoch != epoch || _sync != SyncState.Rebooting) return;
                        _sync = SyncState.Ready;
                    }
                    Info("Controller synchronised – ready.");
                    return;
                }
                catch (Exception ex) when (ex is TimeoutException or IOException)
                {
                    lock (_lock) if (_transport is null || _bootEpoch != epoch) return;
                }
            }
            lock (_lock) if (_transport is null || _bootEpoch != epoch) return;
            Emit(LogDirection.Error, "The controller does not respond after a reset – disconnecting. Check the machine and switch it OFF if in doubt.");
            Disconnect();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    /// <summary>
    /// Sends feed hold (optional) + soft reset as realtime bytes, without taking <c>_lock</c>. From now on no line is
    /// pumped and no command is accepted until the reset is confirmed by a banner (or the confirmation times out).
    /// Returns the boot epoch before the reset, or null if not connected.
    /// </summary>
    private long? SendHostReset(bool feedHoldFirst, out Exception? writeError)
    {
        writeError = null;
        var t = _transport;
        if (t is null) return null;
        _sync = SyncState.ResetPending;           // volatile: PumpLocked stops sending lines immediately
        long epoch = Interlocked.Read(ref _bootEpoch);
        // Before the write: the simulator (and a fast device) may answer synchronously inside it.
        Interlocked.Exchange(ref _hostResetSentTicks, DateTime.UtcNow.Ticks);
        _hostResetPending = true;
        try { t.Write(feedHoldFirst ? new[] { Realtime.FeedHold, Realtime.SoftReset } : new[] { Realtime.SoftReset }); }
        catch (Exception ex) { writeError = ex; }
        return epoch;
    }

    /// <summary>
    /// Fallback when the banner after a host reset never arrives. Only acts if no banner arrived since
    /// <paramref name="epoch"/> (the banner path already handled everything otherwise) and only finishes
    /// <paramref name="job"/> if it is still the running job.
    /// </summary>
    private async Task ConfirmResetAsync(long epoch, GcodeJob? job, JobOutcome outcome, string message, int ms)
    {
        await Task.Delay(ms);
        Action? fin = null;
        lock (_lock)
        {
            if (_transport is null || _bootEpoch != epoch) return;
            if (job is not null && ReferenceEquals(_job, job)) fin = FinishJobLocked(outcome, message);
            ClearQueuesLocked("reset not confirmed");
            _sync = SyncState.Rebooting;
        }
        fin?.Invoke();
        Emit(LogDirection.Warning, "No reset confirmation (banner) from the controller – re-synchronising.");
        await ResyncAsync(epoch, waitForBoot: false);
    }

    // ───────────────────────────── Receiving ─────────────────────────────

    private void OnLine(string raw)
    {
        _lastRx = DateTime.UtcNow;
        var line = raw.Trim();
        if (line.Length == 0) return;

        if (line[0] == '<')
        {
            if (GrblStatus.TryParse(line, out var st)) HandleStatus(st);
            return;
        }

        _lastLineRx = DateTime.UtcNow;
        Emit(LogDirection.Received, line);
        var after = new List<Action>();
        lock (_lock)
        {
            if (line == "ok") HandleAckLocked(true, 0, after);
            else if (line.StartsWith("error:", StringComparison.Ordinal))
            {
                int.TryParse(line.AsSpan(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code);
                HandleAckLocked(false, code, after);
            }
            else if (line.StartsWith("ALARM:", StringComparison.Ordinal))
            {
                int.TryParse(line.AsSpan(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code);
                _laserArmed = false;
                if (code is 1 or 3 or >= 6 and <= 9 or > 10) after.Add(() => SetPositionTrusted(false));
                after.Add(() => { Emit(LogDirection.Error, GrblCodes.DescribeAlarm(code)); AlarmRaised?.Invoke(code); });
                if (_job is not null)
                {
                    // Real GRBL reports ALARM:3 BEFORE the reset banner: a host stop/e-stop must keep its outcome.
                    if (_stopping)
                        after.Add(FinishJobLocked(_stopOutcome, StopMessage(_stopOutcome) + $" ({GrblCodes.DescribeAlarm(code)})"));
                    else
                        after.Add(FinishJobLocked(JobOutcome.Alarm, GrblCodes.DescribeAlarm(code)));
                }
                // GRBL flushes its buffers on alarm; pending commands will never be acknowledged.
                ClearQueuesLocked(GrblCodes.DescribeAlarm(code));
            }
            else if (line.StartsWith("Grbl ", StringComparison.Ordinal) || line.StartsWith("GrblHAL ", StringComparison.Ordinal))
            {
                HandleBannerLocked(after);
            }
            else
            {
                if (line.Contains("Caution: Unlocked", StringComparison.Ordinal)) _unlockedSeen = true;
                else if (line.Contains("to unlock", StringComparison.Ordinal)) _unlockMsgSeen = true;

                if (_inFlight.First is { } head)
                {
                    head.Value.Collected.Add(line);
                    if (head.Value.Marker is { } mk && !head.Value.MarkerSeen && mk(line)) head.Value.MarkerSeen = true;
                }
                else if (line.StartsWith("[MSG:", StringComparison.Ordinal) || line.StartsWith("[VER:", StringComparison.Ordinal))
                {
                    if (!_bannerSeen) _bannerLines.Add(line);
                }
            }
            if (line.Contains("Using machine:", StringComparison.Ordinal))
                MachineName = line[(line.IndexOf("Using machine:", StringComparison.Ordinal) + 14)..].TrimEnd(']');
        }
        foreach (var a in after) a();
    }

    private static string StopMessage(JobOutcome o) => o == JobOutcome.EmergencyStopped
        ? "Emergency stop executed. Position may be lost – re-home before the next job."
        : "Job stopped by user. Laser is off.";

    private void HandleBannerLocked(List<Action> after)
    {
        _bannerSeen = true;
        _bootEpoch++;
        _bannerAt = DateTime.UtcNow;
        long sentTicks = Interlocked.Read(ref _hostResetSentTicks);
        _bannerSelfInitiated = _hostResetPending && sentTicks != 0
            && (_bannerAt.Ticks - sentTicks) <= TimeSpan.FromSeconds(SelfResetWindowSeconds).Ticks;
        _hostResetPending = false;
        _idleSince = DateTime.MinValue;
        _unlockedSeen = false;
        _unlockMsgSeen = false;
        _stateAfterBanner = null;
        _laserArmed = false;
        _jogTarget = null;
        bool connected = _link == LinkState.Connected;
        if (connected)
            after.Add(() => { SetPositionTrusted(false); Emit(LogDirection.Warning, "Controller reset detected – position is no longer trusted. Re-synchronising…"); });
        if (_job is not null && !_stopping)
            after.Add(FinishJobLocked(JobOutcome.DeviceReset, "The controller reset itself during the job."));
        else if (_job is not null && _stopping)
            after.Add(FinishJobLocked(_stopOutcome, StopMessage(_stopOutcome)));
        ClearQueuesLocked("controller reset");
        // Reject commands until the boot settled and the ok-counting is re-synchronised: the firmware prints
        // unsolicited oks after a (re)boot that must not be credited to the next command.
        _sync = SyncState.Rebooting;
        if (connected)
        {
            long epoch = _bootEpoch;
            after.Add(() => StartResync(epoch, waitForBoot: true));
        }
    }

    private void HandleAckLocked(bool ok, int code, List<Action> after)
    {
        var node = _inFlight.First;
        if (node is null)
        {
            _strayOks++; // unsolicited ok (boot/auto-unlock) – ignore
            return;
        }
        var p = node.Value;
        if (p.Marker is not null && !p.MarkerSeen)
        {
            // The reply this command must produce has not been seen yet: this ok/error belongs to the boot.
            _strayOks++;
            after.Add(() => Emit(LogDirection.Info, $"Ignored unsolicited '{(ok ? "ok" : "error:" + code)}' while waiting for the reply to {p.Line}."));
            return;
        }
        _inFlight.RemoveFirst();
        _inFlightBytes -= p.Bytes;
        if (_inFlightBytes < 0) _inFlightBytes = 0;

        if (p.Tcs is not null)
        {
            var res = new CommandResult(ok, code, p.Collected.ToArray());
            after.Add(() => p.Tcs.TrySetResult(res));
            if (!ok) after.Add(() => Emit(LogDirection.Warning, $"{p.Line} → {GrblCodes.DescribeError(code)}"));
        }

        if (p.JobIndex >= 0 && _job is not null)
        {
            _jobAcked++;
            if (!ok)
            {
                var msg = $"Line {p.JobIndex + 1} \"{p.Line}\" rejected: {GrblCodes.DescribeError(code)}";
                after.Add(() => Emit(LogDirection.Error, msg));
                // Halt immediately: no further lines, feed hold now (realtime, outside the lock), reset shortly after.
                _sync = SyncState.ResetPending;
                after.Insert(0, () => WriteRealtimeSafe(Realtime.FeedHold));
                after.Add(FinishJobLocked(JobOutcome.Error, msg));
                after.Add(ScheduleReset);
                return;
            }
            if (_jobAcked >= _job.Lines.Count && _allAckedAt == default) _allAckedAt = DateTime.UtcNow;
        }
        PumpLocked();
    }

    private void HandleStatus(GrblStatus st)
    {
        // Device reports WPos ($10=0) – derive MPos when the WCO is known, and vice versa.
        var prev = LastStatus;
        bool exact = st.MPos is not null || st.Wco is not null;
        var wco = st.Wco ?? prev?.Wco ?? Vec3.Zero;
        if (st.MPos is null && st.WPos is { } w) st = Merge(st, mpos: w + wco, wpos: w, wco: wco);
        else if (st.WPos is null && st.MPos is { } m) st = Merge(st, mpos: m, wpos: m - wco, wco: wco);
        else st = Merge(st, st.MPos, st.WPos, wco);
        LastStatus = st;
        _lastStatusAt = DateTime.UtcNow;
        Interlocked.Increment(ref _statusSeq);
        LaserGuard(st);
        try { StatusReceived?.Invoke(st); } catch { }

        Action? fin = null;
        JobProgress? prog = null;
        lock (_lock)
        {
            if (exact) _absPosKnown = true;
            _stateAfterBanner = st.State;
            if (_job is not null)
            {
                prog = BuildProgressLocked();
                if (!_stopping && _jobAcked >= _job.Lines.Count && _allAckedAt != default
                    && DateTime.UtcNow - _allAckedAt > TimeSpan.FromMilliseconds(250)
                    && st.State == MachineState.Idle)
                {
                    fin = FinishJobLocked(JobOutcome.Completed, "Job completed.");
                }
            }
            CheckLostAcksLocked(st);
        }
        if (prog is not null) try { JobProgressChanged?.Invoke(prog); } catch { }
        fin?.Invoke();
    }

    /// <summary>
    /// Recovers from acknowledgements that never arrived. Only when ALL of these hold are the in-flight entries dropped
    /// (so later oks are credited correctly again):
    /// no job, controller Ready, nothing queued on the host, the machine continuously Idle with an empty RX buffer and
    /// an empty planner for <see cref="LostAckIdleSeconds"/>, every entry timed out ≥ 1 s ago (internal entries without
    /// a waiter: sent ≥ 10 s ago) – and no entry contains a dwell (G4) or cannot be parsed. GRBL reports Idle while it
    /// dwells and only answers after the dwell, so a slow G4 must never be dropped: its late ok would otherwise be
    /// credited to the next command.
    /// </summary>
    private void CheckLostAcksLocked(GrblStatus st)
    {
        var now = DateTime.UtcNow;
        bool idleEmpty = st.State == MachineState.Idle
            && (st.RxBytesFree is null || st.RxBytesFree >= Config.RxBufferSize - 1)
            && (st.PlannerBlocksFree is null || st.PlannerBlocksFree >= Config.PlannerBlocks - 1);
        if (!idleEmpty) _idleSince = DateTime.MinValue;
        else if (_idleSince == DateTime.MinValue) _idleSince = now;

        bool candidate = idleEmpty && _job is null && _sync == SyncState.Ready && _outbox.Count == 0 && _inFlight.Count > 0
            && (now - _idleSince).TotalSeconds >= LostAckIdleSeconds
            && _inFlight.All(p => !MayStillBeExecuting(p.Line)
                                  && (p.ExpiredAt is { } e ? (now - e).TotalSeconds >= 1
                                                           : p.Tcs is null && (now - p.SentAt).TotalSeconds >= 10));
        if (!candidate) { _staleIdleReports = 0; return; }
        if (++_staleIdleReports < 2) return;
        _staleIdleReports = 0;
        var lines = string.Join(", ", _inFlight.Select(p => p.Line));
        _inFlight.Clear();
        _inFlightBytes = 0;
        Emit(LogDirection.Warning, $"Re-synchronised the command queue: no acknowledgement ever arrived for {lines}.");
    }

    /// <summary>
    /// True if a command may legitimately take long before GRBL acknowledges it while the status shows Idle:
    /// a dwell (G4, the parser blocks until it ends) – or a line that cannot be parsed (unknown: assume the worst).
    /// Such entries are never dropped by the lost-acknowledgement resync.
    /// </summary>
    public static bool MayStillBeExecuting(string line)
    {
        var code = GcodeInterpreter.StripComments(line).ToUpperInvariant();
        if (code.StartsWith("$J=", StringComparison.Ordinal)) code = code[3..];
        else if (code.StartsWith('$')) return false;
        if (code.Length == 0) return false;
        if (!GcodeInterpreter.TryParseWords(code, out var words, out _)) return true;
        return words.Any(w => w.Letter == 'G' && w.Value == 4);
    }

    private static GrblStatus Merge(GrblStatus s, Vec3? mpos, Vec3? wpos, Vec3? wco) => new()
    {
        State = s.State, SubState = s.SubState, MPos = mpos, WPos = wpos, Wco = wco, Feed = s.Feed, Spindle = s.Spindle,
        PlannerBlocksFree = s.PlannerBlocksFree, RxBytesFree = s.RxBytesFree, FeedOverride = s.FeedOverride,
        RapidOverride = s.RapidOverride, SpindleOverride = s.SpindleOverride, Pins = s.Pins, LineNumber = s.LineNumber, Raw = s.Raw,
    };

    private void PollTick()
    {
        if (_link == LinkState.Disconnected || !_bannerSeen) return;
        try { WriteRaw(new[] { Realtime.StatusQuery }); } catch { return; }

        GcodeJob? dead = null;
        lock (_lock)
        {
            if (_job is not null && !_jobPaused && _lastRx != DateTime.MinValue
                && (DateTime.UtcNow - _lastRx).TotalSeconds > WatchdogSeconds)
                dead = _job;
        }
        if (dead is null) return;
        // Realtime bytes first, outside the lock.
        var epoch = SendHostReset(feedHoldFirst: true, out _);
        Action? fin = null;
        lock (_lock)
        {
            if (ReferenceEquals(_job, dead))
                fin = FinishJobLocked(JobOutcome.ConnectionLost,
                    string.Create(CultureInfo.InvariantCulture, $"No response from the engraver for {WatchdogSeconds:0} s. Sent feed-hold + reset. Check the machine and switch it OFF if the laser is still active."));
            ClearQueuesLocked("watchdog");
        }
        fin?.Invoke();
        if (epoch is { } ep) _ = ConfirmResetAsync(ep, null, JobOutcome.ConnectionLost, "", 2500);
    }

    // ───────────────────────────── Sending ─────────────────────────────

    /// <summary>Sends one command line and waits for its ok/error. Rejected while a job is streaming.</summary>
    public Task<CommandResult> SendCommandAsync(string line, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        line = line.Trim();
        if (line.Length == 0) return Task.FromResult(new CommandResult(true, 0, Array.Empty<string>()));
        if (line.Length > MaxLineLength) throw new ArgumentException($"Command longer than {MaxLineLength} characters.");
        if (line.Any(c => c < 0x20 || c > 0x7E)) throw new ArgumentException("Command contains non-printable characters.");
        if (line.IndexOfAny(new[] { '?', '!', '~' }) >= 0)
            throw new ArgumentException("Command contains a GRBL realtime character (? ! ~) – these act immediately and are not allowed inside a line.");
        if (!IsAllowedSystemCommand(line, out var why)) throw new InvalidOperationException(why);
        if (!IsAllowedCoordinateCommand(line, out var why2)) throw new InvalidOperationException(why2);
        CheckSettingChange(line);
        return EnqueueCommand(line, timeout, ct, isInternal: false);
    }

    private Task<CommandResult> EnqueueCommand(string line, TimeSpan? timeout, CancellationToken ct, bool isInternal,
        Func<string, bool>? marker = null)
    {
        var tcs = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new Pending { Line = line, Tcs = tcs, Internal = isInternal, Marker = marker };
        lock (_lock)
        {
            if (_link == LinkState.Disconnected || _transport is null) throw new InvalidOperationException("Not connected.");
            if (!isInternal)
            {
                if (_sync != SyncState.Ready)
                    throw new InvalidOperationException("The controller is restarting / resetting. Try again in a moment.");
                if (_job is not null) throw new InvalidOperationException("A job is running. Only pause / stop / emergency stop are allowed.");
                if (ContainsLaserPower(line, out var s) && s > MaxSAllowed)
                    throw new InvalidOperationException(double.IsPositiveInfinity(s)
                        ? "Command could not be parsed – refused because it may set laser power."
                        : string.Create(CultureInfo.InvariantCulture, $"S{s} exceeds the safety cap S{MaxSAllowed:0} of the selected laser module."));
                if (CanEmitLight(line) && !_laserArmed)
                    throw new InvalidOperationException("Laser is not armed. Commands that can fire the laser are blocked.");
            }
            _outbox.Enqueue(pending);
            PumpLocked();
        }
        var to = timeout ?? TimeSpan.FromSeconds(10);
        _ = Task.Delay(to, ct).ContinueWith(_ =>
        {
            if (tcs.Task.IsCompleted) return;
            lock (_lock)
            {
                // Never let a stale entry desynchronise the ok-counting: only drop it if it was never transmitted.
                var tmp = _outbox.ToList();
                bool removed = tmp.RemoveAll(p => p.Tcs == tcs) > 0;
                if (removed) { _outbox.Clear(); foreach (var p in tmp) _outbox.Enqueue(p); }
                else pending.ExpiredAt = DateTime.UtcNow; // transmitted: the lost-ack resync may drop it later
            }
            tcs.TrySetException(new TimeoutException(string.Create(CultureInfo.InvariantCulture, $"No response to '{line}' within {to.TotalSeconds:0.#} s.")));
        }, TaskScheduler.Default);
        return tcs.Task;
    }

    /// <summary>
    /// Largest S value in a line (all S words, signed values included). Unparsable lines report +∞ so that they
    /// always exceed any cap. System ('$') lines carry no S word.
    /// </summary>
    private static bool ContainsLaserPower(string line, out double s)
    {
        s = 0;
        var code = GcodeInterpreter.StripComments(line).ToUpperInvariant();
        if (code.Length == 0 || code.StartsWith('$')) return false;
        if (!GcodeInterpreter.TryParseWords(code, out var words, out _))
        {
            s = double.PositiveInfinity;
            return true;
        }
        bool any = false;
        s = double.NegativeInfinity;
        foreach (var w in words)
        {
            if (w.Letter != 'S') continue;
            any = true;
            if (double.IsNaN(w.Value) || double.IsInfinity(w.Value)) { s = double.PositiveInfinity; return true; }
            s = Math.Max(s, w.Value);
        }
        if (!any) s = 0;
        return any;
    }

    /// <summary>Largest S value a line requests (+∞ if the line cannot be parsed); 0 if it has no S word.</summary>
    public static double MaxSInLine(string line) => ContainsLaserPower(line, out var s) ? s : 0;

    private int RxLimit => Math.Clamp(StreamWindowBytes, MaxLineLength + 1, Math.Max(MaxLineLength + 1, Config.RxBufferSize - 1));

    /// <summary>True if a line fits the character-counting window – or is the only thing in flight and fits the RX buffer.</summary>
    private bool FitsLocked(int bytes) =>
        _inFlightBytes + bytes <= RxLimit || (_inFlight.Count == 0 && bytes <= Config.RxBufferSize);

    /// <summary>True if a line switches the laser on (M3/M4) or sets S&gt;0 – i.e. it could emit light.</summary>
    public static bool CanEmitLight(string line)
    {
        var code = GcodeInterpreter.StripComments(line).ToUpperInvariant();
        if (code.StartsWith('$')) return false;
        if (!GcodeInterpreter.TryParseWords(code, out var words, out _)) return true; // unparsable: treat as dangerous
        bool laserOnWord = words.Any(w => w.Letter == 'M' && (w.Value == 3 || w.Value == 4));
        bool sPositive = words.Any(w => w.Letter == 'S' && w.Value > 0);
        return laserOnWord || sPositive;
    }

    private static readonly Regex NumericSetting = new(@"^\$(\d{1,3})=([-+]?(\d+\.?\d*|\.\d+))$", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> PlainSystemCommands = new(StringComparer.Ordinal)
    {
        "$", "$$", "$#", "$G", "$I", "$H", "$X", "$N", "$C", "$E", "$A", "$S", "$L", "$RST=$", "$RST=#", "$RST=*",
    };

    /// <summary>
    /// Allow-list for '$' system commands. Plain G-code returns true. Allowed: $$ $# $G $I $H $X $J=… $N $C $E $A $S $L,
    /// numeric settings $n=value, $RST=$|#|*, and clearing a startup block ($N0= / $N1=). Everything else – in
    /// particular Grbl_Esp32 file and macro commands ($SD/…, $LocalFS/…, $Macro…), startup blocks with content and
    /// unknown commands – is refused, because it could move the machine or fire the laser without the start confirmation.
    /// </summary>
    public static bool IsAllowedSystemCommand(string line, out string? reason)
    {
        reason = null;
        var u = new string(line.Where(c => !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();
        if (!u.StartsWith('$')) return true;
        if (PlainSystemCommands.Contains(u)) return true;
        if (u.StartsWith("$J=", StringComparison.Ordinal))
        {
            var body = u[3..];
            if (GcodeInterpreter.TryParseWords(body, out var words, out _) && !words.Any(w => w.Letter is 'M' or 'S'))
                return true;
            reason = $"'{line}' is not a valid jog: jogs may only contain G/X/Y/Z/F words (no M or S).";
            return false;
        }
        if (u is "$N0=" or "$N1=") return true; // clearing a startup block
        if (NumericSetting.IsMatch(u)) return true;
        reason = u.StartsWith("$N", StringComparison.Ordinal)
            ? $"'{line}' is blocked: startup blocks run automatically after every reset, without the start confirmation."
            : $"'{line}' is not an allowed system command. Allowed: $$ $# $G $I $H $X $J=… $N $C $E $A $S $L, $<number>=<value> and $RST=$|#|*. " +
              "File, macro and other firmware commands ($SD/…, $LocalFS/…, $Macro…) are blocked because they can move the machine or fire the laser without the start confirmation.";
        return false;
    }

    /// <summary>
    /// Coordinate-system guard for host commands (console included). The app works in G54 only (forced on connect) and
    /// sets origins with G10 L2/L20 P1. Refused: G54.1 and G55–G59.x (switching the work coordinate system), G10 with
    /// any P other than 1 (P0 = "current system" is refused too) or an L other than 2/20, and G92 / G92.2 / G92.3
    /// (silently shift every coordinate). G92.1 (clear the G92 offset) is allowed. '$' lines and jogs are not
    /// affected (jogs only accept G20/G21/G53/G90/G91 on GRBL). Unparsable lines are left to the other checks.
    /// </summary>
    public static bool IsAllowedCoordinateCommand(string line, out string? reason)
    {
        reason = null;
        var code = GcodeInterpreter.StripComments(line).ToUpperInvariant();
        if (code.Length == 0 || code.StartsWith('$')) return true;
        if (!GcodeInterpreter.TryParseWords(code, out var words, out _)) return true;
        bool g10 = false;
        foreach (var w in words.Where(w => w.Letter == 'G'))
        {
            double g = w.Value;
            int tenths = (int)Math.Round(g * 10);
            if (Math.Abs(g * 10 - tenths) > 1e-6) continue; // not a GRBL code; the firmware rejects it
            if (tenths == 541 || (tenths >= 550 && tenths < 600))
            {
                reason = $"'{line}' is blocked: Laser Studio works in the G54 work coordinate system only. Switching to {w.Text} would silently move every job.";
                return false;
            }
            if (tenths is 920 or 922 or 923)
            {
                reason = $"'{line}' is blocked: G92 silently shifts all coordinates. Use 'Set origin here' (G10 L20 P1) in the Machine tab instead.";
                return false;
            }
            if (tenths == 100) g10 = true;
        }
        if (g10)
        {
            var p = words.Where(w => w.Letter == 'P').Select(w => (double?)w.Value).LastOrDefault();
            var l = words.Where(w => w.Letter == 'L').Select(w => (double?)w.Value).LastOrDefault();
            if (p != 1 || (l != 2 && l != 20) || words.Count(w => w.Letter == 'P') > 1 || words.Count(w => w.Letter == 'L') > 1)
            {
                reason = $"'{line}' is blocked: only G10 L2 P1 / G10 L20 P1 (the G54 origin) are allowed.";
                return false;
            }
        }
        return true;
    }

    /// <summary>Refuses setting changes that would break the power mapping ($31 ≥ $30 forces every S&gt;0 to full power).</summary>
    private void CheckSettingChange(string line)
    {
        var u = new string(line.Where(c => !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();
        var m = NumericSetting.Match(u);
        if (!m.Success) return;
        if (!double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return;
        switch (m.Groups[1].Value.TrimStart('0'))
        {
            case "31" when v >= Config.MaxS || v < 0:
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"$31={v} is refused: minimum power must be ≥ 0 and below $30={Config.MaxS:0} (otherwise every S>0 fires at full power)."));
            case "30" when v <= Config.MinS:
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"$30={v} is refused: maximum power must be above $31={Config.MinS:0}."));
        }
    }

    /// <summary>
    /// Runaway-laser guard: if the machine sits Idle with a non-zero spindle value and no job is running for more
    /// than 1.5 s, force the laser off. Covers stuck M3 states after manual commands.
    /// </summary>
    private void LaserGuard(GrblStatus st)
    {
        bool jobRunning;
        lock (_lock) jobRunning = _job is not null;
        if (!jobRunning && st.State == MachineState.Idle && st.Spindle > 0)
        {
            if (_laserOnIdleSince == DateTime.MinValue) _laserOnIdleSince = DateTime.UtcNow;
            else if ((DateTime.UtcNow - _laserOnIdleSince).TotalSeconds > 1.5)
            {
                _laserOnIdleSince = DateTime.MinValue;
                _laserArmed = false;
                Emit(LogDirection.Warning, "Laser guard: controller idle with laser power set – forcing M5 S0.");
                lock (_lock)
                {
                    if (_inFlight.Count == 0 && _outbox.Count == 0)
                    {
                        // Internal: also allowed while a reset/resync is pending (a reset switches the laser off anyway).
                        _outbox.Enqueue(new Pending { Line = "M5 S0", Internal = true });
                        PumpLocked();
                    }
                }
            }
        }
        else _laserOnIdleSince = DateTime.MinValue;
    }

    private void PumpLocked()
    {
        if (_transport is null) return;
        bool ready = _sync == SyncState.Ready;
        var sb = new StringBuilder();
        var now = DateTime.UtcNow;
        // Manual commands first (only possible when no job is running). While not Ready only internal sync commands go out.
        while (_outbox.Count > 0 && (ready || _outbox.Peek().Internal) && FitsLocked(_outbox.Peek().Bytes))
        {
            var p = _outbox.Dequeue();
            p.SentAt = now;
            _inFlight.AddLast(p);
            _inFlightBytes += p.Bytes;
            sb.Append(p.Line).Append('\n');
            Emit(LogDirection.Sent, p.Line);
        }
        if (_job is not null && !_stopping && ready)
        {
            while (_jobNext < _job.Lines.Count)
            {
                var line = _job.Lines[_jobNext];
                var p = new Pending { Line = line, JobIndex = _jobNext, SentAt = now };
                if (!FitsLocked(p.Bytes)) break;
                _inFlight.AddLast(p);
                _inFlightBytes += p.Bytes;
                sb.Append(line).Append('\n');
                _jobNext++;
            }
        }
        if (sb.Length > 0) WriteRawLocked(Encoding.ASCII.GetBytes(sb.ToString()));
    }

    private void WriteRaw(byte[] data)
    {
        var t = _transport ?? throw new InvalidOperationException("Not connected.");
        t.Write(data);
    }

    private void WriteRawLocked(byte[] data)
    {
        try { _transport?.Write(data); }
        catch (Exception ex) { Emit(LogDirection.Error, "Write failed: " + ex.Message); }
    }

    private void WriteRealtimeSafe(byte b)
    {
        try { _transport?.Write(new[] { b }); } catch { }
    }

    private void ClearQueuesLocked(string reason)
    {
        foreach (var p in _inFlight) p.Tcs?.TrySetException(new IOException($"Command '{p.Line}' aborted: {reason}"));
        foreach (var p in _outbox) p.Tcs?.TrySetException(new IOException($"Command '{p.Line}' aborted: {reason}"));
        _inFlight.Clear();
        _outbox.Clear();
        _inFlightBytes = 0;
        _jogsInFlight = 0;
    }

    // ───────────────────────────── Realtime / machine actions ─────────────────────────────

    public void SendRealtime(byte b)
    {
        if (_link != LinkState.Connected) return;
        Emit(LogDirection.Sent, RealtimeName(b));
        if (b == Realtime.SoftReset)
        {
            // A manual reset: block commands until the reset is confirmed and the ok-counting is re-synchronised.
            var job = Volatile.Read(ref _job);
            if (job is not null && !_stopping) { _stopOutcome = JobOutcome.Stopped; _stopping = true; }
            var epoch = SendHostReset(feedHoldFirst: false, out var err);
            if (epoch is { } ep) _ = ConfirmResetAsync(ep, job, JobOutcome.Stopped, "Soft reset sent (no reset confirmation from device).", 2500);
            if (err is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(err);
            return;
        }
        WriteRaw(new[] { b });
    }

    private static string RealtimeName(byte b) => b switch
    {
        Realtime.FeedHold => "! (feed hold)",
        Realtime.CycleStart => "~ (cycle start)",
        Realtime.SoftReset => "Ctrl-X (soft reset)",
        Realtime.JogCancel => "0x85 (jog cancel)",
        _ => $"0x{b:X2}",
    };

    /// <summary>
    /// Immediate stop: feed hold + soft reset in one write. GRBL kills the laser and motion instantly.
    /// The realtime bytes are written first, without waiting for any controller lock.
    /// </summary>
    public void EmergencyStop()
    {
        if (_transport is null) return;
        _laserArmed = false;
        // Lock-free intent: the ALARM/banner handlers (possibly running synchronously inside the write) must see it.
        var job = Volatile.Read(ref _job);
        if (job is not null) { _stopOutcome = JobOutcome.EmergencyStopped; _stopping = true; }
        var epoch = SendHostReset(feedHoldFirst: true, out var err);
        if (err is not null) Emit(LogDirection.Error, "E-STOP write failed: " + err.Message + " – SWITCH THE ENGRAVER OFF.");
        SetPositionTrusted(false);
        Emit(LogDirection.Warning, "EMERGENCY STOP sent (feed hold + soft reset).");
        // If the banner never comes back, finish the job anyway after a short grace period (only this job, only
        // if no banner arrived meanwhile).
        if (epoch is { } ep)
            _ = ConfirmResetAsync(ep, job, JobOutcome.EmergencyStopped, "Emergency stop sent (no reset confirmation from device).", 2000);
    }

    // ───────────────────────────── Machine helpers ─────────────────────────────

    private static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>
    /// Runs the homing cycle ($H). The position only becomes trusted when, after the ok, a status report received
    /// AFTER that ok shows the machine Idle at <see cref="HomedPositionMachine"/> (same boot, controller ready) –
    /// an ok alone is not enough (it could be a late acknowledgement of an earlier command).
    /// </summary>
    public async Task<CommandResult> HomeAsync(CancellationToken ct = default)
    {
        long epoch;
        lock (_lock) epoch = _bootEpoch;
        var r = await SendCommandAsync("$H", TimeSpan.FromSeconds(90), ct);
        if (!r.Ok) return r;
        long seqAtOk = Interlocked.Read(ref _statusSeq);
        var sw = Stopwatch.StartNew();
        string? why = null;
        while (true)
        {
            lock (_lock)
            {
                if (_transport is null || _bootEpoch != epoch || _sync != SyncState.Ready) { why = "the controller reset / disconnected"; break; }
            }
            var st = LastStatus;
            if (Interlocked.Read(ref _statusSeq) > seqAtOk && st is not null)
            {
                bool abs; lock (_lock) abs = _absPosKnown;
                if (st.State == MachineState.Idle && st.MPos is { } m && abs
                    && (HomedPositionMachine is not { } h
                        || (Math.Abs(m.X - h.X) <= HomedPositionToleranceMm && Math.Abs(m.Y - h.Y) <= HomedPositionToleranceMm)))
                {
                    SetPositionTrusted(true);
                    return r;
                }
            }
            // Still homing (the ok was not ours): keep waiting while the cycle is visibly running, up to 90 s.
            bool homing = st?.State == MachineState.Home && sw.ElapsedMilliseconds < 90_000;
            if (!homing && sw.ElapsedMilliseconds >= HomeConfirmTimeoutMs)
            {
                why = st is null ? "no status report"
                    : string.Create(CultureInfo.InvariantCulture, $"status {st.State} at X{st.MPos?.X:0.###} Y{st.MPos?.Y:0.###}");
                break;
            }
            await Task.Delay(25, ct);
        }
        SetPositionTrusted(false); // a homing cycle was requested: whatever was trusted before is void now
        Emit(LogDirection.Warning, $"Homing answered 'ok' but the controller did not confirm Idle at the home position ({why}) – position is NOT trusted. Home again.");
        return r;
    }

    /// <summary>Clears an alarm lock ($X). Position is NOT trusted afterwards.</summary>
    public Task<CommandResult> UnlockAsync(CancellationToken ct = default) => SendCommandAsync("$X", TimeSpan.FromSeconds(5), ct);

    /// <summary>
    /// Relative jog with the laser forced off. The target is computed from the host-tracked commanded position while
    /// earlier jogs are still queued/running (not from a stale status), clamped to the machine travel (soft limits are
    /// disabled on the T1 Pro firmware) and sent as an absolute machine-coordinate jog.
    /// </summary>
    public async Task<CommandResult> JogAsync(double dx, double dy, double feed, CancellationToken ct = default)
    {
        var st = LastStatus;
        Pt basePos;
        lock (_lock)
        {
            if (st?.MPos is not { } m || !_absPosKnown)
                throw new InvalidOperationException("No machine position from the controller yet – wait for a status report.");
            bool outstanding = _jogTarget is not null
                && (_jogsInFlight > 0 || st.State == MachineState.Jog || _lastStatusAt <= _jogAckAt.AddMilliseconds(300));
            basePos = outstanding ? _jogTarget!.Value : new Pt(m.X, m.Y);
        }
        double tx = Math.Clamp(basePos.X + dx, 0, Config.TravelX);
        double ty = Math.Clamp(basePos.Y + dy, 0, Config.TravelY);
        if (Math.Abs(tx - basePos.X) < 0.0005 && Math.Abs(ty - basePos.Y) < 0.0005)
            return new CommandResult(true, 0, new[] { "[MSG:Jog clamped to machine travel]" });
        return await JogAbsoluteAsync(tx, ty, feed, ct);
    }

    /// <summary>Absolute machine-coordinate jog ($J=G53 G90), laser off, clamped to travel.</summary>
    public Task<CommandResult> JogToMachineAsync(double x, double y, double feed, CancellationToken ct = default) =>
        JogAbsoluteAsync(Math.Clamp(x, 0, Config.TravelX), Math.Clamp(y, 0, Config.TravelY), feed, ct);

    private async Task<CommandResult> JogAbsoluteAsync(double tx, double ty, double feed, CancellationToken ct)
    {
        tx = Math.Clamp(tx, 0, Config.TravelX);
        ty = Math.Clamp(ty, 0, Config.TravelY);
        feed = Math.Clamp(feed, 10, Config.MaxFeed);
        if (LastStatus?.Spindle > 0) await SendCommandAsync("M5 S0", TimeSpan.FromSeconds(3), ct);
        Pt? prevTarget;
        lock (_lock) { prevTarget = _jogTarget; _jogTarget = new Pt(tx, ty); _jogsInFlight++; }
        CommandResult? r = null;
        try
        {
            r = await SendCommandAsync($"$J=G53 G90 G21 X{N(tx)} Y{N(ty)} F{N(feed)}", TimeSpan.FromSeconds(5), ct);
            return r;
        }
        finally
        {
            lock (_lock)
            {
                if (_jogsInFlight > 0) _jogsInFlight--;
                _jogAckAt = DateTime.UtcNow;
                if (r is not { Ok: true }) _jogTarget = r is null ? null : prevTarget;
            }
        }
    }

    public void JogCancel()
    {
        lock (_lock) _jogTarget = null;
        SendRealtime(Realtime.JogCancel);
    }

    /// <summary>Makes the current position the work origin (G10 L20 P1 X0 Y0).</summary>
    public Task<CommandResult> SetWorkOriginHereAsync(CancellationToken ct = default) =>
        SendCommandAsync("G10 L20 P1 X0 Y0", TimeSpan.FromSeconds(3), ct);

    /// <summary>Clears the work offset so work = machine coordinates (G10 L2 P1 X0 Y0).</summary>
    public Task<CommandResult> ClearWorkOriginAsync(CancellationToken ct = default) =>
        SendCommandAsync("G10 L2 P1 X0 Y0", TimeSpan.FromSeconds(3), ct);

    /// <summary>
    /// Traces a rectangle (work coordinates) with the laser OFF using jog moves, so it can be cancelled with jog-cancel.
    /// </summary>
    public async Task FrameAsync(double minX, double minY, double maxX, double maxY, double feed, CancellationToken ct = default)
    {
        var wco = LastStatus?.Wco ?? Vec3.Zero;
        var pts = new (double X, double Y)[] { (minX, minY), (maxX, minY), (maxX, maxY), (minX, maxY), (minX, minY) };
        if (LastStatus?.Spindle > 0) await SendCommandAsync("M5 S0", TimeSpan.FromSeconds(3), ct);
        foreach (var (x, y) in pts)
        {
            ct.ThrowIfCancellationRequested();
            double mx = Math.Clamp(x + wco.X, 0, Config.TravelX), my = Math.Clamp(y + wco.Y, 0, Config.TravelY);
            var r = await SendCommandAsync($"$J=G90 G21 G53 X{N(mx)} Y{N(my)} F{N(Math.Clamp(feed, 10, Config.MaxFeed))}", TimeSpan.FromSeconds(5), ct);
            if (!r.Ok) throw new InvalidOperationException("Frame aborted: " + r.Describe());
        }
    }

    // ───────────────────────────── Jobs ─────────────────────────────

    public void StartJob(GcodeJob job)
    {
        lock (_lock)
        {
            if (_link != LinkState.Connected || _transport is null) throw new InvalidOperationException("Not connected.");
            if (_sync != SyncState.Ready) throw new InvalidOperationException("The controller is restarting / resetting. Try again in a moment.");
            if (_job is not null) throw new InvalidOperationException("A job is already running.");
            if (_inFlight.Count > 0 || _outbox.Count > 0) throw new InvalidOperationException("Controller is busy, try again.");
            if (!ConfigTrusted) throw new InvalidOperationException("The machine settings ($$) could not be verified – jobs are refused. Reconnect.");
            var st = LastStatus?.State ?? MachineState.Unknown;
            if (st is MachineState.Alarm) throw new InvalidOperationException("Machine is in ALARM. Home ($H) or unlock ($X) first.");
            if (st is not MachineState.Idle) throw new InvalidOperationException($"Machine must be Idle to start (currently {st}).");
            if (job.Lines.Count == 0) throw new InvalidOperationException("Job is empty.");
            bool emits = false;
            foreach (var l in job.Lines)
            {
                if (l.Length > MaxLineLength) throw new InvalidOperationException($"Job contains a line longer than {MaxLineLength} characters.");
                if (l.TrimStart().StartsWith('$')) throw new InvalidOperationException("Job contains '$' system commands – refused.");
                if (CanEmitLight(l)) emits = true;
                if (ContainsLaserPower(l, out var s) && s > MaxSAllowed)
                    throw new InvalidOperationException(double.IsPositiveInfinity(s)
                        ? $"Job line \"{l}\" cannot be parsed – refused because it may set laser power."
                        : string.Create(CultureInfo.InvariantCulture, $"Job requests S{s:0} but the safety cap is S{MaxSAllowed:0}."));
            }
            if (emits && job.DryRun) throw new InvalidOperationException("Dry-run job still contains laser-on commands.");
            if (emits && !_laserArmed) throw new InvalidOperationException("Laser is not armed. Confirm the start dialog first.");
            if (emits && !Config.LaserModeEnabled) throw new InvalidOperationException("Laser mode ($32) is disabled on the controller – refusing to fire.");
            _job = job;
            _jobNext = 0;
            _jobAcked = 0;
            var segTimes = TimeEstimator.ComputeSegmentTimes(job.Analysis.Segments, Config);
            _segEnd = new double[segTimes.Length];
            double acc = 0;
            for (int i = 0; i < segTimes.Length; i++) { acc += segTimes[i]; _segEnd[i] = acc; }
            _trackSeg = 0;
            _trackDone = 0;
            _trackLines = 0;
            _allAckedAt = default;
            _jobPaused = false;
            _stopping = false;
            _jobClock.Restart();
            Emit(LogDirection.Info, $"Job '{job.Name}' started: {job.Lines.Count} lines, est. {TimeSpan.FromSeconds(job.Analysis.TotalSeconds):hh\\:mm\\:ss}{(job.DryRun ? " (DRY RUN – laser off)" : "")}");
            PumpLocked();
        }
    }

    public void PauseJob()
    {
        lock (_lock)
        {
            if (_job is null || _jobPaused) return;
            _jobPaused = true;
            _jobClock.Stop();
        }
        SendRealtime(Realtime.FeedHold);
    }

    public void ResumeJob()
    {
        lock (_lock)
        {
            if (_job is null || !_jobPaused || _stopping) return;
            _jobPaused = false;
            _jobClock.Start();
        }
        SendRealtime(Realtime.CycleStart);
    }

    /// <summary>
    /// Controlled stop: feed hold (decelerate, laser off in laser mode), wait for the hold to complete,
    /// then soft reset to flush the buffers. Position is retained because motion had already stopped.
    /// </summary>
    public async Task StopJobAsync()
    {
        GcodeJob? job;
        lock (_lock)
        {
            job = _job;
            if (job is null) return;
            _stopping = true;
            _stopOutcome = JobOutcome.Stopped;
        }
        SendRealtime(Realtime.FeedHold);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 3000)
        {
            var st = LastStatus;
            if (st is { State: MachineState.Hold, SubState: 0 } || st?.State == MachineState.Idle) break;
            if (!ReferenceEquals(Volatile.Read(ref _job), job)) return; // finished meanwhile (alarm, e-stop, disconnect)
            await Task.Delay(50);
        }
        if (!ReferenceEquals(Volatile.Read(ref _job), job)) return;
        Emit(LogDirection.Sent, RealtimeName(Realtime.SoftReset));
        var epoch = SendHostReset(feedHoldFirst: false, out var err);
        if (err is not null) Emit(LogDirection.Error, "Reset write failed: " + err.Message);
        if (epoch is not { } ep) return;
        // The banner normally confirms the reset (real GRBL may finish the job earlier with ALARM:3, BEFORE the banner):
        // wait for the boot epoch to change – not for the job to end – with a fallback for a silent device.
        var wait = Stopwatch.StartNew();
        while (wait.ElapsedMilliseconds < 2000 && Interlocked.Read(ref _bootEpoch) == ep && _transport is not null)
            await Task.Delay(25);
        await ConfirmResetAsync(ep, job, JobOutcome.Stopped, "Job stopped by user. Laser is off.", 0);
    }

    /// <summary>After a rejected job line: soft reset shortly after the feed hold (commands are already blocked).</summary>
    private void ScheduleReset()
    {
        long epoch = Interlocked.Read(ref _bootEpoch);
        _ = Task.Run(async () =>
        {
            await Task.Delay(300);
            lock (_lock) if (_transport is null || _bootEpoch != epoch) return; // already reset / disconnected
            var ep = SendHostReset(feedHoldFirst: false, out _);
            if (ep is { } e) await ConfirmResetAsync(e, null, JobOutcome.Error, "", 2500);
        });
    }

    private JobProgress BuildProgressLocked()
    {
        var job = _job!;
        var a = job.Analysis;
        int total = job.Lines.Count;
        double predictedTotal = Math.Max(a.TotalSeconds, 0.001);
        double predictedDone;
        int executedLines;
        if (_jobAcked >= total && LastStatus?.State == MachineState.Idle)
        {
            predictedDone = predictedTotal;
            executedLines = total;
        }
        else
        {
            // "ok" only means queued in the planner. Lines below (acked − planner depth) have certainly run;
            // lines at or above _jobAcked certainly have not. Inside that window locate the head by position.
            int low = Math.Max(0, _jobAcked - Config.PlannerBlocks);
            double lowTime = low == 0 ? 0 : a.LineEndTime[Math.Min(low, total) - 1];
            double highTime = _jobAcked == 0 ? 0 : a.LineEndTime[Math.Min(_jobAcked, total) - 1];
            double tracked = TrackPositionLocked(a, _jobAcked);
            predictedDone = Math.Clamp(Math.Max(tracked, lowTime), 0, highTime);
            int trackedLine = tracked > 0 && _trackSeg < a.Segments.Count ? a.Segments[_trackSeg].Line : 0;
            executedLines = Math.Clamp(Math.Max(low, trackedLine), 0, total);
        }
        _trackLines = Math.Max(_trackLines, executedLines);
        executedLines = _trackLines;
        _trackDone = Math.Max(_trackDone, predictedDone);   // never run backwards
        predictedDone = _trackDone;
        double frac = Math.Clamp(predictedDone / predictedTotal, 0, 1);
        var elapsed = _jobClock.Elapsed;
        double remaining = Math.Max(0, predictedTotal - predictedDone);
        // Adapt the estimate to how fast the machine really runs once we have enough data.
        if (frac > 0.05 && predictedDone > 2)
            remaining *= Math.Clamp(elapsed.TotalSeconds / predictedDone, 0.5, 2.0);
        return new JobProgress(total, _jobNext, _jobAcked, elapsed, TimeSpan.FromSeconds(predictedTotal),
            TimeSpan.FromSeconds(remaining), frac, _jobPaused, executedLines);
    }

    /// <summary>
    /// Finds the first motion segment at or after the last match (and belonging to an acknowledged line) that the
    /// reported head position lies on, and returns the predicted job time at that point. Returns 0 when no match.
    /// </summary>
    private double TrackPositionLocked(JobAnalysis a, int ackedLines)
    {
        if (LastStatus?.WPos is not { } w || _segEnd.Length != a.Segments.Count) return 0;
        var p = new Pt(w.X, w.Y);
        const double tol = 0.15; // mm – status positions are exact samples of the planned path
        int limit = Math.Min(a.Segments.Count, _trackSeg + 2000);
        for (int i = _trackSeg; i < limit; i++)
        {
            var seg = a.Segments[i];
            if (seg.Line >= ackedLines) break;
            var d = seg.To - seg.From;
            double len2 = d.X * d.X + d.Y * d.Y;
            double t = len2 < 1e-12 ? 1 : Math.Clamp(((p.X - seg.From.X) * d.X + (p.Y - seg.From.Y) * d.Y) / len2, 0, 1);
            var q = seg.From + d * t;
            if (Pt.Dist(p, q) > tol) continue;
            _trackSeg = i;
            double start = i == 0 ? 0 : _segEnd[i - 1];
            return start + (_segEnd[i] - start) * t;
        }
        return 0;
    }

    private Action FinishJobLocked(JobOutcome outcome, string message)
    {
        var job = _job;
        if (job is null) return () => { };
        _jobClock.Stop();
        var res = new JobResult(outcome, message, _jobClock.Elapsed, _jobAcked, job.Lines.Count);
        var prog = BuildProgressLocked() with { Fraction = outcome == JobOutcome.Completed ? 1 : BuildProgressLocked().Fraction };
        _job = null;
        _stopping = false;
        _jobPaused = false;
        _laserArmed = false;
        return () =>
        {
            try { JobProgressChanged?.Invoke(prog); } catch { }
            Emit(outcome == JobOutcome.Completed ? LogDirection.Info : LogDirection.Warning, $"Job finished: {outcome} – {message}");
            try { JobFinished?.Invoke(res); } catch { }
        };
    }

    // ───────────────────────────── Logging ─────────────────────────────

    private void Info(string s) => Emit(LogDirection.Info, s);

    private void Emit(LogDirection d, string text)
    {
        try { Log?.Invoke(new LogEntry(DateTime.Now, d, text)); } catch { }
    }

    public void Dispose() => Disconnect();
}
