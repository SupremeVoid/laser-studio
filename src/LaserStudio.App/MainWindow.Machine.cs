using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LaserStudio.Core.Grbl;
using LaserStudio.Core.Settings;
using Microsoft.Win32;

namespace LaserStudio.App;

public partial class MainWindow
{
    private readonly List<string> _history = new();
    private int _historyPos;

    private static readonly Dictionary<string, string> SettingNames = new()
    {
        ["0"] = "Step pulse (µs)", ["1"] = "Step idle delay (ms)", ["2"] = "Step port invert", ["3"] = "Direction invert",
        ["4"] = "Step enable invert", ["5"] = "Limit pins invert", ["6"] = "Probe pin invert", ["10"] = "Status report mask",
        ["11"] = "Junction deviation (mm)", ["12"] = "Arc tolerance (mm)", ["13"] = "Report inches", ["20"] = "Soft limits",
        ["21"] = "Hard limits", ["22"] = "Homing enable", ["23"] = "Homing dir invert", ["24"] = "Homing feed (mm/min)",
        ["25"] = "Homing seek (mm/min)", ["26"] = "Homing debounce (ms)", ["27"] = "Homing pull-off (mm)", ["28"] = "Laser PWM frequency (Hz)",
        ["30"] = "Max S (laser full power)", ["31"] = "Min S", ["32"] = "Laser mode", ["37"] = "LC PWM duty (vendor)",
        ["38"] = "Beeper (vendor)", ["39"] = "LC PWM frequency (vendor)", ["42"] = "Movement/tilt protection (vendor)",
        ["48"] = "Safety door enable (vendor)", ["49"] = "Tilt threshold (vendor)", ["probe"] = "Probe enable (vendor)",
        ["flame"] = "Flame sensor enable (vendor)", ["wifi"] = "WiFi mode (vendor)", ["language"] = "Language (vendor)",
        ["100"] = "X steps/mm", ["101"] = "Y steps/mm", ["102"] = "Z steps/mm", ["110"] = "X max rate (mm/min)",
        ["111"] = "Y max rate (mm/min)", ["112"] = "Z max rate", ["120"] = "X accel (mm/s²)", ["121"] = "Y accel (mm/s²)",
        ["122"] = "Z accel", ["130"] = "X max travel (mm)", ["131"] = "Y max travel (mm)", ["132"] = "Z max travel",
    };

    private void InitMachinePanel()
    {
        JogStepCombo.ItemsSource = new[] { 0.1, 0.5, 1.0, 5.0, 10.0 };
        JogStepCombo.SelectedItem = _settings.JogStepMm;
        if (JogStepCombo.SelectedItem is null) JogStepCombo.SelectedIndex = 2;
        JogFeedBox.Text = F(_settings.JogFeed, "0");
        StartAbsolute.IsChecked = _settings.StartFrom == StartFrom.Absolute;
        StartCurrent.IsChecked = _settings.StartFrom == StartFrom.CurrentPosition;
    }

    private bool RequireIdle(string what)
    {
        if (_grbl.Link != LinkState.Connected) { Warn("Not connected."); return false; }
        if (_grbl.IsJobRunning) { Warn($"Cannot {what} while a job is running."); return false; }
        return true;
    }

    private async Task Run(Func<Task<CommandResult>> action, string what)
    {
        try
        {
            var r = await action();
            if (!r.Ok) Warn($"{what} failed: {r.Describe()}");
        }
        catch (Exception ex) { Warn($"{what} failed: {ex.Message}"); }
    }

    /// <summary>
    /// Runs a command that changes (or may change) the work offset. The prepared job is invalidated and starting
    /// is blocked until the controller reports the new WCO (#11/#25).
    /// </summary>
    private async Task RunOffsetCommand(Func<Task<CommandResult>> action, string what)
    {
        MarkWcoPending(DateTime.MaxValue);
        try { await Run(action, what); }
        finally { MarkWcoPending(DateTime.UtcNow); }
    }

    private async void Jog_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireIdle("jog") || sender is not Button { Tag: string tag }) return;
        if (_grbl.LastStatus?.State == MachineState.Alarm) { Warn("Machine is in ALARM – home or unlock first."); return; }
        var parts = tag.Split(',');
        double step = JogStepCombo.SelectedItem is double d ? d : 1;
        double dx = double.Parse(parts[0], Inv) * step, dy = double.Parse(parts[1], Inv) * step;
        await Run(() => _grbl.JogAsync(dx, dy, _settings.JogFeed), "Jog");
    }

    private void JogCancel_Click(object sender, RoutedEventArgs e) => _grbl.JogCancel();

    private void JogStep_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (JogStepCombo.SelectedItem is double d) { _settings.JogStepMm = d; }
    }

    private void JogFeed_Changed(object sender, RoutedEventArgs e)
    {
        if (TryNum(JogFeedBox, out var f)) _settings.JogFeed = Math.Clamp(f, 10, Machine.MaxFeed);
        JogFeedBox.Text = F(_settings.JogFeed, "0");
    }

    private async void GoOrigin_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireIdle("move")) return;
        var wco = _grbl.LastStatus?.Wco ?? Vec3.Zero;
        await Run(() => _grbl.JogToMachineAsync(wco.X, wco.Y, _settings.JogFeed), "Go to origin");
    }

    private async void Home_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireIdle("home")) return;
        string pinWarn = _grbl.LastStatus?.Pins.Contains('Y') == true || _grbl.LastStatus?.Pins.Contains('X') == true
            ? $"\n\nNote: a limit switch currently reads ACTIVE (Pn:{_grbl.LastStatus!.Pins}). If homing fails with ALARM 8/9, check the switch and the head position."
            : "";
        if (!Confirm("Run the homing cycle? The head moves towards the limit switches (laser off)." + pinWarn, "Home")) return;
        await Run(() => _grbl.HomeAsync(), "Homing");
        UpdateMachineInfo();
    }

    private async void Unlock_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireIdle("unlock")) return;
        if (!Confirm("Unlock without homing?\n\nThe machine position may be wrong, so jobs can land in the wrong place or hit the frame. Homing ($H) is recommended instead.", "Unlock ($X)")) return;
        await Run(() => _grbl.UnlockAsync(), "Unlock");
    }

    private async void SetOrigin_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireIdle("set origin")) return;
        await RunOffsetCommand(() => _grbl.SetWorkOriginHereAsync(), "Set origin");
        SetStartFrom(StartFrom.CurrentPosition);
        StartCurrent.IsChecked = true;
        InvalidateJob();
    }

    private async void ClearOrigin_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireIdle("clear origin")) return;
        await RunOffsetCommand(() => _grbl.ClearWorkOriginAsync(), "Clear origin");
        SetStartFrom(StartFrom.Absolute);
        StartAbsolute.IsChecked = true;
        InvalidateJob();
    }

    /// <summary>Sets the job origin mode; it is saved in the project, so a change marks the project as changed.</summary>
    private void SetStartFrom(StartFrom value)
    {
        if (_settings.StartFrom == value) return;
        _settings.StartFrom = value;
        OnDesignChanged();
    }

    private async void StartFrom_Click(object sender, RoutedEventArgs e)
    {
        if (StartAbsolute.IsChecked == true)
        {
            SetStartFrom(StartFrom.Absolute);
            var wco = _grbl.LastStatus?.Wco ?? Vec3.Zero;
            if (_grbl.Link == LinkState.Connected && !_grbl.IsJobRunning && (Math.Abs(wco.X) > 0.001 || Math.Abs(wco.Y) > 0.001))
                await RunOffsetCommand(() => _grbl.ClearWorkOriginAsync(), "Clear origin");
        }
        else
        {
            SetStartFrom(StartFrom.CurrentPosition);
            Warn("Jog the head to where the design's lower-left corner should be, then press 'Set origin here'.\nDesign coordinates are then relative to that point.", "Work origin");
        }
        SaveSettings();
        InvalidateJob();
    }

    private void SoftReset_Click(object sender, RoutedEventArgs e)
    {
        if (_grbl.Link != LinkState.Connected) return;
        if (_grbl.IsJobRunning) { _grbl.EmergencyStop(); return; }
        _grbl.SendRealtime(Realtime.SoftReset);
    }

    private async void ReadSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireIdle("read settings")) return;
        try { await _grbl.RefreshSettingsAsync(); }
        catch (Exception ex) { Warn(ex.Message); }
    }

    // ───────────── console ─────────────

    private async void ConsoleSend_Click(object sender, RoutedEventArgs e) => await SendConsole();

    private async void ConsoleInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { await SendConsole(); e.Handled = true; }
        else if (e.Key == Key.Up && _history.Count > 0)
        {
            _historyPos = Math.Max(0, _historyPos - 1);
            ConsoleInput.Text = _history[_historyPos];
            ConsoleInput.CaretIndex = ConsoleInput.Text.Length;
        }
        else if (e.Key == Key.Down && _history.Count > 0)
        {
            _historyPos = Math.Min(_history.Count, _historyPos + 1);
            ConsoleInput.Text = _historyPos < _history.Count ? _history[_historyPos] : "";
            ConsoleInput.CaretIndex = ConsoleInput.Text.Length;
        }
    }

    private async Task SendConsole()
    {
        var cmd = ConsoleInput.Text.Trim();
        if (cmd.Length == 0) return;
        if (!RequireIdle("send commands")) return;
        if (GrblController.CanEmitLight(cmd))
        {
            Warn("Commands that can switch the laser on (M3, M4 or S>0) are blocked in the console.\nUse a job – it is validated and needs the start confirmation.", "Blocked for safety");
            return;
        }
        var up = cmd.ToUpperInvariant().Replace(" ", "");
        if (up.StartsWith("$RST") || (up.StartsWith('$') && up.Contains('=') && !up.StartsWith("$J=")))
        {
            if (!Confirm($"'{cmd}' changes or resets firmware settings stored in the controller.\n\nA backup of the current settings is written to the data folder first. Continue?", "Change firmware settings"))
                return;
            // Without a backup the change is not sent.
            if (!BackupSettingsTo(Path.Combine(AppPaths.BackupDir, $"grbl-settings-{DateTime.Now:yyyyMMdd-HHmmss}.txt")))
                return;
        }
        _history.Add(cmd);
        _historyPos = _history.Count;
        ConsoleInput.Clear();
        // Any console command may change the work offset or modal state (G92, G10, G54…G59, …): drop the prepared
        // job and wait for a fresh WCO report before a job can start (#11).
        MarkWcoPending(DateTime.MaxValue);
        try
        {
            var r = await _grbl.SendCommandAsync(cmd, TimeSpan.FromSeconds(cmd.StartsWith("$H", StringComparison.OrdinalIgnoreCase) ? 90 : 10));
            if (!r.Ok) AddConsole("⚠ " + r.Describe());
            if (up.StartsWith('$') && up.Contains('=') && !up.StartsWith("$J=")) await _grbl.RefreshSettingsAsync();
        }
        catch (Exception ex) { AddConsole("✖ " + ex.Message); }
        finally { MarkWcoPending(DateTime.UtcNow); }
    }

    // ───────────── firmware settings ─────────────

    private void FillFirmwareList()
    {
        var rows = _grbl.Settings
            .OrderBy(k => int.TryParse(k.Key, out var n) ? n : 10000)
            .Select(k => $"${k.Key,-9}= {k.Value,-10} {(SettingNames.TryGetValue(k.Key, out var n2) ? n2 : "")}")
            .ToList();
        FirmwareList.ItemsSource = rows;
    }

    private void BackupSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_grbl.Settings.Count == 0) { Warn("Connect first so the settings can be read."); return; }
        var dlg = new SaveFileDialog { Filter = "Text|*.txt", FileName = $"t1pro-settings-{DateTime.Now:yyyyMMdd}.txt" };
        if (dlg.ShowDialog(this) == true) BackupSettingsTo(dlg.FileName);
    }

    /// <summary>Writes the firmware settings backup; returns false (after a warning) if the file cannot be written.</summary>
    private bool BackupSettingsTo(string path)
    {
        var lines = new List<string> { $"; GRBL settings backup {DateTime.Now:O}", $"; {_grbl.MachineName} fw {_grbl.FirmwareVersion}" };
        lines.AddRange(_grbl.Settings.Select(k => $"${k.Key}={k.Value}"));
        return TryFileOp(() =>
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllLines(path, lines);
        }, "Settings backup");
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e) =>
        TryFileOp(() => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.DataRoot}\"") { UseShellExecute = true }), "Opening the data folder");

    private void ShowSafety_Click(object sender, RoutedEventArgs e) => new Dialogs.SafetyNoticeDialog { Owner = this }.ShowDialog();

    // ───────────── settings tab ─────────────

    private void InitSettingsPanel()
    {
        SetAutoConnect.IsChecked = _settings.AutoConnect;
        SetWindow.Text = _settings.StreamWindowBytes.ToString(Inv);
        SetWatchdog.Text = F(_settings.WatchdogSeconds);
        SetSimSpeed.Text = F(_settings.SimulatorTimeScale);
        SetDryRunDefault.IsChecked = _settings.DefaultDryRun;
        SetReturnOrigin.IsChecked = _settings.ReturnToOriginAfterJob;
        SetPresence.Text = _settings.PresenceCheckMinutes.ToString(Inv);
        AboutText.Text = $"Laser Studio {AppInfo.Version} – lightweight GRBL laser control for the Hanboost T1 / T1 Pro.\nData folder: {AppPaths.DataRoot}";
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoConnect = SetAutoConnect.IsChecked == true;
        if (int.TryParse(SetWindow.Text, out var w)) _settings.StreamWindowBytes = Math.Clamp(w, 96, 511); // >= max line (80) + 1, see review #7
        if (TryNum(SetWatchdog, out var wd)) _settings.WatchdogSeconds = Math.Clamp(wd, 1.5, 20);
        if (TryNum(SetSimSpeed, out var ss)) _settings.SimulatorTimeScale = Math.Clamp(ss, 0.1, 100);
        _settings.DefaultDryRun = SetDryRunDefault.IsChecked == true;
        bool returnOrigin = SetReturnOrigin.IsChecked == true;
        bool returnOriginChanged = returnOrigin != _settings.ReturnToOriginAfterJob;
        _settings.ReturnToOriginAfterJob = returnOrigin;
        if (returnOriginChanged) OnDesignChanged(); // saved in the project
        if (int.TryParse(SetPresence.Text, out var pm)) _settings.PresenceCheckMinutes = Math.Clamp(pm, 0, 120);
        SaveSettings();
        InitSettingsPanel();
        if (!_grbl.IsJobRunning)
        {
            _grbl.StreamWindowBytes = _settings.StreamWindowBytes;
            _grbl.WatchdogSeconds = _settings.WatchdogSeconds;
        }
        if (_sim is not null) _sim.TimeScale = _settings.SimulatorTimeScale;
        InvalidateJob();
        UpdateMachineInfo();
    }
}
