using System.Windows;
using System.Windows.Media;
using LaserStudio.Core.Gcode;
using LaserStudio.Core.Grbl;
using LaserStudio.Core.Transport;

namespace LaserStudio.App;

public partial class MainWindow
{
    private SimulatedGrblTransport? _sim;
    private GrblStatus? _lastShownStatus;

    private void RefreshPorts()
    {
        var prev = (PortCombo.SelectedItem as PortInfo)?.PortName ?? _settings.LastPort;
        var ports = PortDiscovery.Enumerate();
        PortCombo.ItemsSource = ports;
        PortCombo.SelectedItem = ports.FirstOrDefault(p => p.PortName == prev)
                                 ?? ports.FirstOrDefault(p => p.IsLikelyEngraver)
                                 ?? ports.FirstOrDefault();
    }

    private void RefreshPorts_Click(object sender, RoutedEventArgs e) => RefreshPorts();

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (_grbl.Link == LinkState.Disconnected) await ConnectAsync();
        else
        {
            if (_grbl.IsJobRunning && !Confirm("A job is running. Disconnecting stops streaming but the machine may finish buffered moves. Disconnect anyway?", "Disconnect"))
                return;
            if (_grbl.IsJobRunning) _grbl.EmergencyStop();
            _grbl.Disconnect();
        }
    }

    private async Task ConnectAsync()
    {
        if (PortCombo.SelectedItem is not PortInfo port) { Warn("Select a port first."); return; }
        ConnectButton.IsEnabled = false;
        try
        {
            ITransport t;
            if (port.IsSimulator)
            {
                _sim = new SimulatedGrblTransport(Machine) { TimeScale = Math.Max(0.1, _settings.SimulatorTimeScale) };
                _sim.Burned += (a, b, _) => Workspace.AddSimBurn(a, b);
                t = _sim;
            }
            else
            {
                _sim = null;
                t = new SerialTransport(port.PortName);
            }
            _grbl.StreamWindowBytes = _settings.StreamWindowBytes;
            _grbl.WatchdogSeconds = _settings.WatchdogSeconds;
            _grbl.MaxSAllowed = ModuleMaxS;
            StateText.Text = "Connecting…";
            await _grbl.ConnectAsync(t);
            _settings.LastPort = port.PortName;
            SaveSettings();
            ConfirmModuleOnConnect();
        }
        catch (Exception ex)
        {
            Warn($"Could not connect to {port}:\n\n{ex.Message}\n\nIs the engraver switched on and the DATA cable in the upper USB-C port? " +
                 "Close other programs (LaserGRBL, LightBurn, vendor app) that may hold the port.", "Connection failed");
        }
        finally
        {
            ConnectButton.IsEnabled = true;
            UpdateUiState();
        }
    }

    private void ConfirmModuleOnConnect()
    {
        var dlg = new Dialogs.ModuleDialog(_library.Modules, ActiveModule) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Selected is { } m)
            SetActiveModule(m);
        _grbl.MaxSAllowed = ModuleMaxS;
    }

    private void OnLinkChanged(LinkState s)
    {
        if (s == LinkState.Disconnected)
        {
            _lastShownStatus = null;
            PosText.Text = "X —  Y —";
            Workspace.SetHead(null, false);
            _wcoConfirmPending = false;
        }
        else if (s == LinkState.Connected)
        {
            // The work offset is unknown until the controller reports WCO (G54 persists in flash, G92 is lost on
            // the reboot that opening the port causes). Starting a job waits for that report.
            MarkWcoPending(DateTime.MinValue);
        }
        UpdateUiState();
    }

    private void OnLog(LogEntry e)
    {
        _logger.Write($"[{e.Direction}] {e.Text}");
        string prefix = e.Direction switch
        {
            LogDirection.Sent => "> ",
            LogDirection.Received => "< ",
            LogDirection.Warning => "⚠ ",
            LogDirection.Error => "✖ ",
            _ => "• ",
        };
        // Suppress the flood of job lines in the UI console (the log file has everything relevant).
        if (e.Direction == LogDirection.Received && e.Text == "ok" && _grbl.IsJobRunning) return;
        AddConsole(prefix + e.Text);
        if (e.Direction == LogDirection.Error) SetIssuesSummary(e.Text, Core.Gcode.IssueSeverity.Error);
    }

    private void AddConsole(string line)
    {
        _console.Add($"{DateTime.Now:HH:mm:ss} {line}");
        while (_console.Count > 1500) _console.RemoveAt(0);
        if (ConsoleList.IsVisible) ConsoleList.ScrollIntoView(_console[^1]);
    }

    private void OnStatus(GrblStatus s, DateTime receivedUtc)
    {
        // A report queued before a disconnect must not overwrite the 'Disconnected' state (#30).
        if (_grbl.Link != LinkState.Connected) return;
        NoteUiLag(receivedUtc);
        _lastShownStatus = s;
        TrackWorkOffset(s, receivedUtc);
        if (ConsoleShowStatus.IsChecked == true) AddConsole("< " + s.Raw);
        var w = s.WPos ?? Vec3.Zero;
        var m = s.MPos ?? Vec3.Zero;
        PosText.Text = string.Create(Inv, $"X {w.X,7:0.00}  Y {w.Y,7:0.00}");
        PosText.ToolTip = string.Create(Inv, $"Machine: X {m.X:0.000} Y {m.Y:0.000}\nFeed {s.Feed:0} mm/min, S {s.Spindle:0}");
        PinsText.Text = string.IsNullOrEmpty(s.Pins) ? "" : $"Pins: {s.Pins}";
        PinsText.ToolTip = "Active inputs reported by the controller (X/Y = limit switches, P = probe, D = door).";
        bool laserOn = s.Spindle > 0 && s.State is MachineState.Run or MachineState.Jog && !(_currentJob?.DryRun ?? false);
        Workspace.SetHead(new Pt(m.X, m.Y), laserOn);
        var wco = s.Wco ?? Vec3.Zero;
        Workspace.SetWorkOffset(EffectiveOffset(new Pt(wco.X, wco.Y)));
        SetStatePill(s);
        UpdateArmedPill();
        UpdateMaterialMachineButtons();
    }

    private DateTime _lagLoggedAt;
    private double _lagMaxMs;

    /// <summary>Diagnostics: logs (at most once a second) when a status report reaches the screen late.</summary>
    private void NoteUiLag(DateTime receivedUtc)
    {
        double ms = (DateTime.UtcNow - receivedUtc).TotalMilliseconds;
        _lagMaxMs = Math.Max(_lagMaxMs, ms);
        if (_lagMaxMs < 250 || DateTime.UtcNow - _lagLoggedAt < TimeSpan.FromSeconds(1)) return;
        _logger.Write($"[Perf] Display is {_lagMaxMs:0} ms behind the controller.");
        _lagLoggedAt = DateTime.UtcNow;
        _lagMaxMs = 0;
    }

    private Pt EffectiveOffset(Pt wco) => _settings.StartFrom == Core.Settings.StartFrom.CurrentPosition ? wco : wco;

    private void SetStatePill(GrblStatus s)
    {
        string text = s.State switch
        {
            MachineState.Hold => s.SubState == 0 ? "Paused" : "Pausing…",
            MachineState.Run => "Running",
            _ => s.State.ToString(),
        };
        StateText.Text = (_grbl.IsSimulator ? "SIM · " : "") + text;
        StatePill.Background = new SolidColorBrush(s.State switch
        {
            MachineState.Idle => Color.FromRgb(0x16, 0x65, 0x34),
            MachineState.Run or MachineState.Jog or MachineState.Home => Color.FromRgb(0x1D, 0x4E, 0xD8),
            MachineState.Hold => Color.FromRgb(0xB4, 0x53, 0x09),
            MachineState.Alarm or MachineState.Door => Color.FromRgb(0xB9, 0x1C, 0x1C),
            _ => Color.FromRgb(0x37, 0x41, 0x51),
        });
        if (s.State == MachineState.Alarm) StatePill.ToolTip = "ALARM – home ($H) or unlock ($X) in the Machine tab.";
        else StatePill.ToolTip = null;
    }

    private void UpdateArmedPill()
    {
        bool armed = _grbl.LaserArmed;
        ArmedText.Text = armed ? "LASER ARMED" : (_grbl.IsJobRunning && _currentJob?.DryRun == true ? "DRY RUN" : "LASER SAFE");
        ArmedPill.Background = new SolidColorBrush(armed ? Color.FromRgb(0xDC, 0x26, 0x26) : Color.FromRgb(0x37, 0x41, 0x51));
    }

    private void OnAlarm(int code)
    {
        SetIssuesSummary(GrblCodes.DescribeAlarm(code), Core.Gcode.IssueSeverity.Error);
        if (!_grbl.IsJobRunning)
            Warn(GrblCodes.DescribeAlarm(code) + "\n\nUse 'Home ($H)' (recommended) or 'Unlock ($X)' in the Machine tab.", "Machine alarm");
        UpdateUiState();
    }

    private void OnSettingsUpdated()
    {
        Workspace.SetMachine(Machine);
        _grbl.MaxSAllowed = ModuleMaxS;
        FillFirmwareList();
        UpdateMachineInfo();
        InvalidateJob();
    }

    private void UpdateUiState()
    {
        bool connected = _grbl.Link == LinkState.Connected;
        bool job = _grbl.IsJobRunning;
        ConnectButton.Content = _grbl.Link switch
        {
            LinkState.Disconnected => "Connect",
            LinkState.Connecting => "Connecting…",
            _ => "Disconnect",
        };
        PortCombo.IsEnabled = _grbl.Link == LinkState.Disconnected;
        if (!connected) { StateText.Text = _grbl.Link == LinkState.Connecting ? "Connecting…" : "Disconnected"; StatePill.Background = new SolidColorBrush(Color.FromRgb(0x37, 0x41, 0x51)); }
        StartButton.IsEnabled = connected && !job;
        PauseButton.IsEnabled = job;
        StopButton.IsEnabled = job;
        EStopButton.IsEnabled = connected;
        FrameButton.IsEnabled = connected && !job;
        MachinePanel.IsEnabled = true;
        ModuleCombo.IsEnabled = !job;
        // Design editing is locked while a job runs (#23): the streaming program must match what is shown.
        Workspace.AllowEditing = !job;
        DesignButtons.IsEnabled = !job;
        ItemPanel.IsEnabled = _sel is not null && !job;
        PreviewButton.IsEnabled = !job && !_building;
        SaveGcodeButton.IsEnabled = !job && !_building;
        ProfileApplyButton.IsEnabled = !job;
        MenuNew.IsEnabled = !job;
        MenuOpen.IsEnabled = !job;
        MenuRecent.IsEnabled = !job;
        if (_libraryLoaded) UpdateLibraryButtons();
        CalibrationButtons.IsEnabled = !job;
        if (!job) SetPauseButton(false);
        UpdateArmedPill();
        UpdateMaterialUi();
        UpdateMachineInfo();
    }

    private void UpdateMachineInfo()
    {
        HomedText.Text = _grbl.Link != LinkState.Connected ? "" : _grbl.PositionTrusted ? "✔ homed" : "⚠ not homed";
        HomedText.Foreground = _grbl.PositionTrusted ? ResBrush("Ok") : ResBrush("Warn");
        if (_grbl.Link != LinkState.Connected) { MachineInfo.Text = "Not connected."; return; }
        MachineInfo.Text =
            $"{_grbl.MachineName ?? "GRBL"} · fw {_grbl.FirmwareVersion ?? "?"}\n" +
            $"Work area {F(Machine.TravelX)}×{F(Machine.TravelY)} mm · max {F(Machine.MaxFeed)} mm/min · accel X{F(Machine.AccelX)} Y{F(Machine.AccelY)} mm/s²\n" +
            $"S max {F(Machine.MaxS)} · laser mode {(Machine.LaserModeEnabled ? "ON" : "OFF ⚠")} · soft limits {(Machine.SoftLimits ? "on" : "off (host enforces bounds)")}\n" +
            $"Module cap: S{F(ModuleMaxS, "0")} ({ActiveModule.Name}) · stream window {_grbl.StreamWindowBytes} B";
    }

    // ───────────── work offset (WCO) tracking ─────────────

    /// <summary>
    /// A command that may change the work offset was sent (console, origin buttons) or the link just came up:
    /// until a status report carrying 'WCO:' arrives that was received after <paramref name="sinceUtc"/>,
    /// <see cref="CurrentWorkOffset"/> may be stale, so jobs cannot be started or framed.
    /// </summary>
    private void MarkWcoPending(DateTime sinceUtc)
    {
        _wcoConfirmPending = true;
        _wcoPendingSinceUtc = sinceUtc;
        InvalidateJob();
    }

    private void TrackWorkOffset(GrblStatus s, DateTime receivedUtc)
    {
        // Reports are coalesced, so the one carrying WCO may have been skipped: use when the last one arrived.
        var lastWco = new DateTime(Interlocked.Read(ref _lastWcoReportTicks), DateTimeKind.Utc);
        if (_wcoConfirmPending && lastWco > _wcoPendingSinceUtc)
            _wcoConfirmPending = false;
        var wco = s.Wco ?? Vec3.Zero;
        var off = new Pt(wco.X, wco.Y);
        // A prepared (or in-flight) job built for a different offset is invalid (#11/#25).
        if ((_built is not null && !SameOffset(off, _builtOffset)) || (_building && !SameOffset(off, _buildingOffset)))
            InvalidateJob();
    }
}
