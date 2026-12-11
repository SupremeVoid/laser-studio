using System.IO;
using System.Windows;
using System.Windows.Media;
using LaserStudio.Core.Gcode;
using LaserStudio.Core.Grbl;
using LaserStudio.Core.Profiles;
using LaserStudio.Core.Project;
using Microsoft.Win32;

namespace LaserStudio.App;

public partial class MainWindow
{
    private BuiltJob? _built;          // real (laser) program + validation
    private GcodeJob? _currentJob;     // what is streaming right now
    private bool _building;
    private Task<BuiltJob?>? _buildTask;
    private DateTime _presenceLastAck = DateTime.Now;
    private DateTime? _presenceAskedAt;
    private bool _jobPaused;

    // Conditions the prepared job (_built) was generated and validated for (#11/#25). BuiltJob belongs to Core,
    // so they are kept here. Start re-checks them and re-validates against the CURRENT offset before arming.
    private Pt _builtOffset;
    private double _builtMaxS;
    private bool _builtTrusted;
    private Pt _buildingOffset;        // offset captured by the build that is currently running
    // Incremented on every invalidation; a background build whose captured version is outdated is discarded (#24).
    private int _designVersion;
    private bool _invalidatedDuringJob;
    // True after a command that may change the work offset (or a new connection) until a fresh WCO report arrives.
    private bool _wcoConfirmPending;
    private DateTime _wcoPendingSinceUtc;

    private Pt CurrentWorkOffset()
    {
        var w = _grbl.LastStatus?.Wco;
        return w is { } v ? new Pt(v.X, v.Y) : new Pt(0, 0);
    }

    private static bool SameOffset(Pt a, Pt b) => Math.Abs(a.X - b.X) < 0.0005 && Math.Abs(a.Y - b.Y) < 0.0005;

    /// <summary>Trust flag passed to validation (the simulator always knows its position).</summary>
    private bool TrustedForValidation => _grbl.PositionTrusted || _grbl.IsSimulator;

    /// <summary>True if the prepared job was built for the current work offset, module cap and trust state.</summary>
    private bool BuiltMatchesCurrent() =>
        _built is not null
        && SameOffset(_builtOffset, CurrentWorkOffset())
        && Math.Abs(_builtMaxS - ModuleMaxS) < 0.5
        && _builtTrusted == TrustedForValidation;

    /// <summary>
    /// Called whenever the design, the work offset or a setting changes: the prepared job is no longer valid.
    /// During a job only the cached program is dropped (the streaming job keeps its own lines); the UI is reset
    /// when the job ends.
    /// </summary>
    private void InvalidateJob()
    {
        _designVersion++;
        if (_grbl.IsJobRunning)
        {
            if (_built is not null) _invalidatedDuringJob = true;
            _built = null;
            return;
        }
        if (_built is not null)
        {
            _built = null;
            Workspace.SetToolpath(null);
            JobInfoText.Text = "Design, work offset or settings changed – press Preview & check.";
            JobTimeText.Text = "";
            JobProgress.Value = 0;
        }
    }

    /// <summary>Returns the prepared job if it is still valid for the current conditions, otherwise builds a new one.</summary>
    private async Task<BuiltJob?> GetCurrentBuiltAsync()
    {
        if (_built is not null && !BuiltMatchesCurrent()) InvalidateJob();
        return _built ?? await BuildAsync();
    }

    /// <summary>Builds the job. A second caller while a build is running awaits the same build instead of getting null.</summary>
    private Task<BuiltJob?> BuildAsync()
    {
        if (_building && _buildTask is not null) return _buildTask;
        _buildTask = BuildCoreAsync();
        return _buildTask;
    }

    /// <summary>Deep copy of a design item so the background build never reads objects the UI thread mutates.</summary>
    private static DesignItem CloneItem(DesignItem it) => it.DeepClone();

    private async Task<BuiltJob?> BuildCoreAsync()
    {
        _building = true;
        PreviewButton.IsEnabled = false;
        SaveGcodeButton.IsEnabled = false;
        JobInfoText.Text = "Generating toolpath…";
        try
        {
            // Everything the build needs is captured (and deep-copied) on the UI thread.
            int version = _designVersion;
            var machine = Machine.Clone();
            var offset = CurrentWorkOffset();
            _buildingOffset = offset;
            double maxS = ModuleMaxS;
            bool trusted = TrustedForValidation;
            bool returnOrigin = _settings.ReturnToOriginAfterJob;
            var gcode = _importedGcode?.ToList();
            var items = _items.Where(i => i.Enabled).Select(CloneItem).ToList();
            var activeModule = ActiveModule;
            // Material (machine coordinates; JobBuilder converts the burns with the offset captured above) and the real
            // head position (work coordinates) for the first move. A program that burns before it has moved to an
            // absolute position is refused by the validator, so the head position only affects the first rapid.
            var material = _material?.Clone();
            Pt? start = _grbl.LastStatus?.State == MachineState.Idle ? HeadWorkPosition() : null;
            if (gcode is null && items.Count == 0) { JobInfoText.Text = "Nothing to engrave – add an image, SVG, text or shape."; return null; }

            var built = await Task.Run(() =>
            {
                // Profiles travel with the items (project files, the library): re-validate every one BEFORE generating,
                // so absurd values (millions of passes, a near-zero line interval) never reach the generators.
                var profileErrors = items
                    .SelectMany(it => ProfileRules.ValidateLaser(it.Profile, machine, activeModule)
                        .Select(err => $"\"{it.Name}\": profile \"{it.Profile.Name}\": {err}"))
                    .ToList();
                var lines = gcode ?? (profileErrors.Count > 0 ? new List<string>() : JobBuilder.Generate(items, machine, "design", returnOrigin, offset));
                var b = JobBuilder.Build(lines, machine, offset, maxS, trusted, dryRun: false, material, start);
                foreach (var err in profileErrors) b.Report.Error(err);
                if (profileErrors.Count > 0) b.Report.Error("No toolpath was generated – fix the profile errors above (Profiles tab or the object's settings).");
                foreach (var it in items)
                {
                    if (it.Profile.ModuleId != activeModule.Id)
                        b.Report.Error($"\"{it.Name}\" uses profile \"{it.Profile.Name}\" made for a different laser module. Pick a profile for {activeModule.Name}.");
                    var ms = MaterialSafety.Check(it.Profile.Material + " " + it.Profile.Name);
                    if (ms.Blocked) b.Report.Error($"\"{it.Name}\": {ms.Message}");
                    else if (ms.Warning) b.Report.Warn($"\"{it.Name}\": {ms.Message}");
                    if (!it.Profile.Tested) b.Report.Info($"\"{it.Name}\": profile \"{it.Profile.Name}\" is an untested starting point.");
                    if (it is ImageItem img)
                        foreach (var adv in ImageMaterialAdvice.Check(img.Profile, img.Adjust.Invert, material?.Kind))
                            if (adv.IsWarning) b.Report.Warn($"\"{it.Name}\": {adv.Text}"); else b.Report.Info($"\"{it.Name}\": {adv.Text}");
                }
                if (gcode is not null) b.Report.Warn("Imported G-code: verify it was made for this machine (55×55 mm, S0–1000, M4).");
                return b;
            });
            if (version != _designVersion || !SameOffset(offset, CurrentWorkOffset()) || Math.Abs(maxS - ModuleMaxS) >= 0.5)
            {
                // The design, offset or settings changed while generating: this result is stale (#24).
                JobInfoText.Text = "The design or work offset changed while generating – press Preview & check again.";
                return null;
            }
            if (_grbl.IsJobRunning)
            {
                // Never replace the toolpath of a running job.
                JobInfoText.Text = "A job is running – preview again when it has finished.";
                return null;
            }
            _built = built;
            _builtOffset = offset;
            _builtMaxS = maxS;
            _builtTrusted = trusted;
            ShowBuilt(built);
            return built;
        }
        catch (Exception ex)
        {
            Warn("Could not generate the job:\n" + ex.Message);
            return null;
        }
        finally
        {
            _building = false;
            bool job = _grbl.IsJobRunning;
            PreviewButton.IsEnabled = !job;
            SaveGcodeButton.IsEnabled = !job;
        }
    }

    private void ShowBuilt(BuiltJob b)
    {
        var a = b.Analysis;
        Workspace.ClearSimBurns();
        Workspace.SetToolpath(a);
        Workspace.SetMaterialOutside(b.MaterialReport?.OutsideSegments);
        var t = TimeSpan.FromSeconds(a.TotalSeconds);
        JobInfoText.Text = $"{b.Lines.Count:N0} lines · burn {a.BurnLengthMm / 1000:0.00} m · travel {a.TravelLengthMm / 1000:0.00} m · " +
                           $"max S{a.MaxSUsed:0} ({a.MaxSUsed / Math.Max(1, Machine.MaxS) * 100:0}%) · burn area X {a.BurnMinX:0.0}–{a.BurnMaxX:0.0}, Y {a.BurnMinY:0.0}–{a.BurnMaxY:0.0} mm";
        JobTimeText.Text = $"est. {t:hh\\:mm\\:ss}";
        JobProgress.Value = 0;
        _issues.Clear();
        foreach (var i in b.Report.Issues.OrderByDescending(i => i.Severity))
        {
            var (icon, color) = i.Severity switch
            {
                IssueSeverity.Error => ("✖", Brushes.IndianRed),
                IssueSeverity.Warning => ("⚠", Brushes.Orange),
                _ => ("ℹ", Brushes.LightSkyBlue),
            };
            _issues.Add(new IssueRow(icon, color, i.Message));
        }
        if (_issues.Count == 0) _issues.Add(new IssueRow("✔", Brushes.LightGreen, "All checks passed."));
        int errors = b.Report.Issues.Count(i => i.Severity == IssueSeverity.Error);
        int warns = b.Report.Issues.Count(i => i.Severity == IssueSeverity.Warning);
        var mr = b.MaterialReport;
        if (errors > 0) SetIssuesSummary($"✖ {errors} error(s) – job blocked. See Checks tab.", IssueSeverity.Error);
        else if (mr is { LeavesMaterial: true })
            SetIssuesSummary($"⚠ The job extends up to {mr.MaxBeyondEdgeMm:0.0} mm BEYOND the material (red on the canvas). See Checks tab.", IssueSeverity.Warning);
        else if (mr is { HasOutside: true })
            SetIssuesSummary($"⚠ Burns reach {mr.MaxOvershootMm:0.0} mm into the material's edge margin (red on the canvas).", IssueSeverity.Warning);
        else if (warns > 0) SetIssuesSummary($"⚠ {warns} warning(s)", IssueSeverity.Warning);
        else SetIssuesSummary("✔ checks passed", IssueSeverity.Info, ok: true);
        if (errors > 0 || warns > 0) RightTabs.SelectedItem = ChecksTab;
    }

    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (DesignLocked()) return;
        await BuildAsync();
    }

    // ───────────── start / pause / stop ─────────────

    /// <summary>Adds the issues of a start-time re-validation to the Checks list and shows the summary.</summary>
    private void ShowRevalidationErrors(ValidationReport r)
    {
        _issues.Clear();
        foreach (var i in r.Issues.Where(i => i.Severity == IssueSeverity.Error))
            _issues.Add(new IssueRow("✖", Brushes.IndianRed, i.Message));
        SetIssuesSummary("✖ start refused – checks against the current work offset failed. See Checks tab.", IssueSeverity.Error);
        RightTabs.SelectedItem = ChecksTab;
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_grbl.Link != LinkState.Connected) { Warn("Connect to the engraver (or the simulator) first."); return; }
        if (_grbl.IsJobRunning) return;
        if (_wcoConfirmPending)
        {
            Warn("Waiting for the controller to report the current work offset (WCO).\nTry again in a moment.", "Job not started");
            return;
        }
        var built = await GetCurrentBuiltAsync();
        if (built is null) return;
        if (built.Report.HasErrors)
        {
            RightTabs.SelectedItem = ChecksTab;
            Warn("The job did not pass the safety checks. Fix the errors listed in the Checks tab.", "Job blocked");
            return;
        }
        var st = _grbl.LastStatus?.State;
        if (st != MachineState.Idle)
        {
            Warn($"The machine must be Idle to start (currently {st}).\nIf it shows ALARM, home it ($H) in the Machine tab.");
            return;
        }

        var profiles = _importedGcode is not null
            ? new List<string> { $"G-code file {_importedGcodeName}" }
            : _items.Where(i => i.Enabled).Select(i => $"{i.Name}: {i.Profile.Name} – {i.Profile.SpeedMmMin:0} mm/min, {i.Profile.PowerMaxPercent:0} %, {i.Profile.Passes}×").ToList();
        var dlg = new Dialogs.StartJobDialog(built, ActiveModule, Machine, profiles, _settings.DefaultDryRun, _grbl.IsSimulator, _grbl.PositionTrusted, built.MaterialReport) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        // ── Final gate, right before arming (dry and real runs): the conditions may have changed while the dialog
        //    was open (status reports keep arriving). Re-validate against the CURRENT work offset and module cap.
        if (_grbl.Link != LinkState.Connected || _grbl.IsJobRunning) return;
        if (_wcoConfirmPending || !ReferenceEquals(built, _built) || !BuiltMatchesCurrent())
        {
            Warn("The design, work offset or settings changed while the start dialog was open.\nPress Preview & check, then START again.", "Job not started");
            return;
        }
        var offset = CurrentWorkOffset();
        double maxS = ModuleMaxS;
        var recheck = JobValidator.Validate(built.Lines, built.Analysis, Machine, offset, maxS, TrustedForValidation);
        if (recheck.HasErrors)
        {
            _logger.Write($"[AUDIT] Start refused: re-validation at WCO X{offset.X:0.###} Y{offset.Y:0.###} failed.");
            ShowRevalidationErrors(recheck);
            Warn("The job does not pass the safety checks for the current work offset.\nSee the Checks tab.", "Job blocked");
            return;
        }

        bool dry = dlg.DryRun;
        GcodeJob job;
        if (dry)
        {
            var d = JobBuilder.Build(built.Lines, Machine, offset, maxS, _grbl.PositionTrusted, dryRun: true, built.MaterialReport?.Material, HeadWorkPosition());
            if (d.Report.HasErrors)
            {
                ShowRevalidationErrors(d.Report);
                Warn("The dry run does not pass the safety checks for the current work offset.\nSee the Checks tab.", "Job blocked");
                return;
            }
            job = new GcodeJob { Name = "Dry run", Lines = d.Lines, Analysis = d.Analysis, DryRun = true };
        }
        else
        {
            job = new GcodeJob { Name = "Engrave", Lines = built.Lines, Analysis = built.Analysis, DryRun = false };
        }

        try
        {
            _grbl.MaxSAllowed = maxS;
            if (!dry)
            {
                _grbl.ArmLaser();
                _logger.Write($"[AUDIT] Laser ARMED by user confirmation. Module={ActiveModule.Name}, maxS={built.Analysis.MaxSUsed:0}, lines={job.Lines.Count}, WCO=X{offset.X:0.###} Y{offset.Y:0.###}");
            }
            _currentJob = job;
            _invalidatedDuringJob = false;
            Workspace.ClearSimBurns();
            Workspace.SetToolpath(built.Analysis); // always show the real burn shapes; progress overlays them
            _presenceLastAck = DateTime.Now;
            _presenceAskedAt = null;
            PresenceBanner.Visibility = Visibility.Collapsed;
            _grbl.StartJob(job);
            StartButtonText.Text = dry ? "DRY RUN…" : "ENGRAVING…";
            JobInfoText.Text = $"{(dry ? "DRY RUN (laser off)" : "ENGRAVING")} – starting…";
            JobTimeText.Text = "";
            JobProgress.Value = 0;
            SetPauseButton(false);
            UpdateUiState();
        }
        catch (Exception ex)
        {
            _grbl.DisarmLaser();
            _currentJob = null;
            Warn("Could not start the job:\n" + ex.Message);
            UpdateUiState();
        }
    }

    /// <summary>Pause/Resume button text follows the actual pause state (#c).</summary>
    private void SetPauseButton(bool paused)
    {
        _jobPaused = paused;
        PauseButton.Content = paused ? "▶ Resume" : "❚❚ Pause";
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (!_grbl.IsJobRunning) return;
        if (_jobPaused)
        {
            if (_currentJob is { DryRun: false } && !Confirm("Resume engraving? The laser will fire again.\n\nCheck that nothing is smouldering before you continue.", "Resume"))
                return;
            if (!_grbl.IsJobRunning) return; // job ended while the question was open
            _grbl.ResumeJob();
            SetPauseButton(false);
            // Restart the presence check from now; a banner shown before the pause is answered by this resume (#29).
            _presenceLastAck = DateTime.Now;
            _presenceAskedAt = null;
            PresenceBanner.Visibility = Visibility.Collapsed;
        }
        else
        {
            _grbl.PauseJob();
            SetPauseButton(true);
        }
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (!_grbl.IsJobRunning) return;
        StopButton.IsEnabled = false;
        await _grbl.StopJobAsync();
    }

    private void EStop_Click(object sender, RoutedEventArgs e)
    {
        _grbl.EmergencyStop();
        _logger.Write("[AUDIT] EMERGENCY STOP pressed.");
    }

    private void OnJobProgress(JobProgress p)
    {
        // Progress events run at Background priority and can arrive after JobFinished: never let them overwrite
        // the final outcome text (bug a).
        if (_currentJob is null || !_grbl.IsJobRunning) return;
        JobProgress.Value = p.Fraction;
        JobTimeText.Text = $"{p.Fraction * 100,5:0.0}%  ·  elapsed {p.Elapsed:hh\\:mm\\:ss}  ·  remaining {p.EstimatedRemaining:hh\\:mm\\:ss}  ·  {p.LinesAcked:N0} sent" + (p.Paused ? "  ·  PAUSED" : "");
        JobInfoText.Text = $"{(_currentJob.DryRun ? "DRY RUN (laser off)" : "ENGRAVING")} – line {p.LinesExecuted:N0} of {p.LinesTotal:N0}" + (p.Paused ? " (paused)" : "");
        Workspace.SetProgress(p.LinesExecuted);
    }

    /// <summary>Bottom-bar text for a finished job, for every outcome.</summary>
    internal static string DescribeOutcome(JobOutcome o, bool dry, string message, TimeSpan elapsed)
    {
        string what = dry ? "Dry run" : "Job";
        string t = elapsed.ToString(@"hh\:mm\:ss");
        return o switch
        {
            JobOutcome.Completed => $"{what} completed in {t}.",
            JobOutcome.Stopped => $"{what} stopped after {t} – laser off. {message}",
            JobOutcome.EmergencyStopped => $"EMERGENCY STOP – {what.ToLowerInvariant()} aborted after {t}. {message}",
            JobOutcome.Alarm => $"ALARM – {what.ToLowerInvariant()} aborted after {t}. {message}",
            JobOutcome.Error => $"ERROR – {what.ToLowerInvariant()} aborted after {t}. {message}",
            JobOutcome.ConnectionLost => $"CONNECTION LOST – {what.ToLowerInvariant()} aborted after {t}. {message}",
            JobOutcome.DeviceReset => $"CONTROLLER RESET – {what.ToLowerInvariant()} aborted after {t}. {message}",
            _ => $"{what} ended ({o}) after {t}. {message}",
        };
    }

    private void OnJobFinished(JobResult r)
    {
        _logger.Write($"[AUDIT] Job finished: {r.Outcome} – {r.Message}");
        bool wasDry = _currentJob?.DryRun ?? false;
        _currentJob = null;
        _grbl.DisarmLaser();
        StartButtonText.Text = "● START";
        SetPauseButton(false);
        _presenceAskedAt = null;
        PresenceBanner.Visibility = Visibility.Collapsed;
        UpdateUiState();
        if (_sel is not null) ShowItem(_sel);

        // Settle the bottom bar for EVERY outcome (bug a): no 'RUNNING …' / 'PAUSED' left behind.
        JobInfoText.Text = DescribeOutcome(r.Outcome, wasDry, r.Message, r.Elapsed);
        JobTimeText.Text = r.Outcome == JobOutcome.Completed
            ? $"100%  ·  elapsed {r.Elapsed:hh\\:mm\\:ss}  ·  {r.LinesAcked:N0} / {r.LinesTotal:N0} lines"
            : $"{r.Outcome}  ·  elapsed {r.Elapsed:hh\\:mm\\:ss}  ·  {r.LinesAcked:N0} / {r.LinesTotal:N0} lines confirmed";
        if (_invalidatedDuringJob)
        {
            _invalidatedDuringJob = false;
            JobInfoText.Text += " The design, work offset or settings changed – press Preview & check before the next run.";
        }

        if (r.Outcome == JobOutcome.Completed)
        {
            JobProgress.Value = 1;
            SetIssuesSummary(JobInfoText.Text, IssueSeverity.Info, ok: true);
            System.Media.SystemSounds.Asterisk.Play();
        }
        else
        {
            SetIssuesSummary($"{r.Outcome}: {r.Message}", r.Outcome is JobOutcome.Stopped ? IssueSeverity.Warning : IssueSeverity.Error);
            var icon = r.Outcome is JobOutcome.Stopped ? MessageBoxImage.Information : MessageBoxImage.Warning;
            if (IsLoaded && IsVisible)
                MessageBox.Show(this, $"{r.Message}\n\nLines confirmed: {r.LinesAcked:N0} / {r.LinesTotal:N0}\nElapsed: {r.Elapsed:hh\\:mm\\:ss}",
                    $"Job {r.Outcome}", MessageBoxButton.OK, icon);
        }
    }

    // ───────────── presence check ─────────────

    private void PresenceTick()
    {
        if (!_grbl.IsJobRunning || _currentJob is null || _currentJob.DryRun || _settings.PresenceCheckMinutes <= 0)
        {
            if (PresenceBanner.Visibility == Visibility.Visible && !_grbl.IsJobRunning) PresenceBanner.Visibility = Visibility.Collapsed;
            return;
        }
        if (_jobPaused)
        {
            // Frozen while paused: nothing is burning, and Resume restarts the countdown (#29).
            _presenceLastAck = DateTime.Now;
            _presenceAskedAt = null;
            PresenceBanner.Visibility = Visibility.Collapsed;
            return;
        }
        if (_presenceAskedAt is null && DateTime.Now - _presenceLastAck > TimeSpan.FromMinutes(_settings.PresenceCheckMinutes))
        {
            _presenceAskedAt = DateTime.Now;
            PresenceBanner.Visibility = Visibility.Visible;
            System.Media.SystemSounds.Exclamation.Play();
        }
        if (_presenceAskedAt is { } asked)
        {
            int left = 60 - (int)(DateTime.Now - asked).TotalSeconds;
            PresenceText.Text = $"Are you still watching the laser? The job pauses automatically in {Math.Max(0, left)} s.";
            if (left <= 0 && _grbl.LastStatus?.State == MachineState.Run)
            {
                _grbl.PauseJob();
                SetPauseButton(true);
                _presenceAskedAt = null;
                _presenceLastAck = DateTime.Now;
                PresenceBanner.Visibility = Visibility.Collapsed;
                _logger.Write("[AUDIT] Job paused – presence check not acknowledged.");
                Warn("The job was paused because the presence check was not acknowledged.\nPress Resume when you are back at the machine.", "Job paused");
            }
        }
    }

    private void PresenceAck_Click(object sender, RoutedEventArgs e)
    {
        _presenceAskedAt = null;
        _presenceLastAck = DateTime.Now;
        PresenceBanner.Visibility = Visibility.Collapsed;
    }

    // ───────────── framing & export ─────────────

    private async void Frame_Click(object sender, RoutedEventArgs e)
    {
        if (_grbl.IsJobRunning) return;
        if (_wcoConfirmPending && _grbl.Link == LinkState.Connected)
        {
            Warn("Waiting for the controller to report the current work offset (WCO).\nTry again in a moment.", "Frame");
            return;
        }
        var built = await GetCurrentBuiltAsync();
        if (built is null) return;
        var a = built.Analysis;
        if (!a.HasBurn) { Warn("Nothing to frame."); return; }
        if (_grbl.LastStatus?.State != MachineState.Idle) { Warn("The machine must be Idle to frame."); return; }
        try
        {
            FrameButton.IsEnabled = false;
            await _grbl.FrameAsync(a.BurnMinX, a.BurnMinY, a.BurnMaxX, a.BurnMaxY, _settings.FrameFeed);
        }
        catch (Exception ex) { Warn("Framing failed:\n" + ex.Message); }
        finally { FrameButton.IsEnabled = _grbl.Link == LinkState.Connected && !_grbl.IsJobRunning; }
    }

    private async void SaveGcode_Click(object sender, RoutedEventArgs e)
    {
        if (_grbl.IsJobRunning) return;
        var built = await GetCurrentBuiltAsync();
        if (built is null) return;
        var dlg = new SaveFileDialog { Filter = "G-code|*.nc;*.gcode|All files|*.*", FileName = "laser-job.nc" };
        if (dlg.ShowDialog(this) != true) return;
        var header = new[] { $"(Laser Studio – {DateTime.Now:yyyy-MM-dd HH:mm}, est. {TimeSpan.FromSeconds(built.Analysis.TotalSeconds):hh\\:mm\\:ss})" };
        // A file error must not reach the crash handler (#26).
        TryFileOp(() => File.WriteAllLines(dlg.FileName, header.Concat(built.Lines)), "Saving the G-code");
    }

    private void ShowTravel_Click(object sender, RoutedEventArgs e)
    {
        Workspace.ShowTravel = ShowTravelCheck.IsChecked == true;
        Workspace.InvalidateVisual();
    }
}
