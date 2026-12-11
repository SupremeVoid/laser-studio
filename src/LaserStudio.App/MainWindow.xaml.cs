using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LaserStudio.Core.Gcode;
using LaserStudio.Core.Grbl;
using LaserStudio.Core.Imaging;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Profiles;
using LaserStudio.Core.Project;
using LaserStudio.Core.Settings;
using LaserStudio.Core.Transport;

namespace LaserStudio.App;

public sealed record IssueRow(string Icon, Brush Color, string Text);

/// <summary>Main window. Split into partial files by area (connection, design, job, machine, profiles).</summary>
public partial class MainWindow : Window
{
    private readonly GrblController _grbl = new();
    private UserSettings _settings;
    private ProfileLibrary _library;
    private readonly ObservableCollection<DesignItem> _items = new();
    private readonly ObservableCollection<string> _console = new();
    private readonly ObservableCollection<IssueRow> _issues = new();
    private readonly DispatcherTimer _uiTimer;
    private readonly FileLogger _logger;
    private MachineConfig Machine => _grbl.Config;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    /// <summary>Set once the window is closing: queued controller events are ignored from then on.</summary>
    private volatile bool _closing;

    public MainWindow()
    {
        InitializeComponent();
        InitWindowChrome();
        _settings = UserSettings.Load(AppPaths.SettingsFile);
        _library = ProfileLibrary.Load(AppPaths.ProfilesFile);
        _logger = new FileLogger(AppPaths.LogDir);

        ItemList.ItemsSource = _items;
        ConsoleList.ItemsSource = _console;
        IssueList.ItemsSource = _issues;
        Workspace.ImageProvider = GetPreviewImage;
        Workspace.SelectionChanged += it => { ItemList.SelectedItem = it; };
        Workspace.ItemMoved += it => { InvalidateJob(); ShowItem(it); OnDesignChanged(); };
        Workspace.ItemDoubleClicked += it => EditItem(it);
        Workspace.ItemTransformed += it =>
        {
            // Parametric shapes are rebuilt at the new size so rounded corners keep their radius.
            if (ReferenceEquals(it, _sel)) AfterItemEdit(); else { InvalidateJob(); OnDesignChanged(); }
            if (ReferenceEquals(it, _sel)) ShowItem(it);
        };
        Workspace.CursorMoved += p => CursorText.Text = string.Create(Inv, $"X {p.X,6:0.0}  Y {p.Y,6:0.0} mm");

        // Every handler is guarded by _closing: events queued while the window shuts down must not touch the
        // (closed) window or the (disposed) logger.
        _grbl.Log += e => Post(() => OnLog(e));
        _grbl.LinkChanged += s => Post(() => OnLinkChanged(s));
        // Status (5/s) and progress arrive faster than a busy canvas may redraw: only the newest value waits on the
        // dispatcher, so the display can never fall behind the machine (a queue of stale reports lagged 20 s+).
        _grbl.StatusReceived += s =>
        {
            var at = DateTime.UtcNow;
            if (s.Raw.Contains("WCO:", StringComparison.Ordinal)) Interlocked.Exchange(ref _lastWcoReportTicks, at.Ticks);
            _statusSlot.Post(this, new(s, at), x => OnStatus(x.Status, x.At), DispatcherPriority.Background);
        };
        _grbl.AlarmRaised += code => Post(() => OnAlarm(code));
        _grbl.JobProgressChanged += p => _progressSlot.Post(this, p, OnJobProgress, DispatcherPriority.Background);
        _grbl.JobFinished += r => Post(() => OnJobFinished(r));
        _grbl.SettingsUpdated += () => Post(OnSettingsUpdated);
        _grbl.PositionTrustChanged += _ => Post(UpdateMachineInfo);
        App.EmergencyHook = () => { if (_grbl.IsJobRunning) _grbl.EmergencyStop(); };

        _uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => UiTick(), Dispatcher);
        _uiTimer.Start();

        InitDesignPanel();
        InitMachinePanel();
        InitProfiles();
        InitSettingsPanel();
        InitMaterialPanel();
        InitProjectSupport();
        InitHistory();
        RefreshPorts();
        UpdateUiState();
        Workspace.SetMachine(Machine);
        Workspace.SetItems(_items, null);

        PreviewKeyDown += OnPreviewKey;
        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private async void OnLoaded(object? sender, RoutedEventArgs e)
    {
        // The first-run safety notice must not hide behind the splash.
        App.CloseSplash(immediate: _settings.SafetyAcknowledged is null);
        if (_settings.SafetyAcknowledged is null)
        {
            var dlg = new Dialogs.SafetyNoticeDialog { Owner = this };
            if (dlg.ShowDialog() != true) { Close(); return; }
            _settings.SafetyAcknowledged = DateTime.Now;
            SaveSettings();
        }
        // "Open with" / drag a project onto the exe: LaserStudio.exe path\to\project.lsproj
        var arg = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault(x => x.EndsWith(".lsproj", StringComparison.OrdinalIgnoreCase));
        if (arg is not null && File.Exists(arg)) OpenProjectPath(arg);
        if (_settings.AutoConnect && !string.IsNullOrEmpty(_settings.LastPort))
        {
            var p = PortCombo.Items.OfType<PortInfo>().FirstOrDefault(x => x.PortName == _settings.LastPort);
            if (p is not null) { PortCombo.SelectedItem = p; await ConnectAsync(); }
        }
    }

    private sealed record StatusAt(GrblStatus Status, DateTime At);
    private readonly LatestSlot<StatusAt> _statusSlot = new();
    private readonly LatestSlot<JobProgress> _progressSlot = new();
    private long _lastWcoReportTicks;

    /// <summary>
    /// Coalescing post for high-rate events: a new value replaces one that has not been shown yet, and at most one
    /// dispatcher call is pending, so no backlog of stale values can build up.
    /// </summary>
    private sealed class LatestSlot<T> where T : class
    {
        private T? _value;
        private int _posted;
        public void Post(MainWindow w, T value, Action<T> handle, DispatcherPriority priority)
        {
            Interlocked.Exchange(ref _value, value);
            if (Interlocked.Exchange(ref _posted, 1) == 1) return;
            w.Post(() =>
            {
                Interlocked.Exchange(ref _posted, 0);
                if (Interlocked.Exchange(ref _value, null) is { } v) handle(v);
            }, priority);
        }
    }

    private void Post(Action a, DispatcherPriority priority = DispatcherPriority.Normal)
    {
        if (_closing) return;
        Dispatcher.BeginInvoke(() => { if (!_closing) a(); }, priority);
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closing) return;
        // A field still being edited counts as a change (it is applied on LostFocus).
        CommitPendingEdits();
        // A running job comes FIRST: no unsaved-changes prompt or Save dialog may block the window (and the E-STOP
        // button / Esc) while the laser is burning.
        if (_grbl.IsJobRunning)
        {
            var r = MessageBox.Show(this, "A job is running. Stop the job (laser off) and exit?", "Job running",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (r != MessageBoxResult.Yes) { e.Cancel = true; return; }
            // Nothing left to ask: from here on the UI ignores controller events (they would run after the logger is
            // disposed). With unsaved changes the save prompt below still needs a live UI.
            if (!_dirty) _closing = true;
            _logger.Write("[AUDIT] Application closing while a job is running – EMERGENCY STOP sent.");
            _grbl.EmergencyStop();
            _closeStopSent = true;
            Thread.Sleep(300);
        }
        if (!_closing && !ConfirmDiscardChanges("exit"))
        {
            // Cancelled after a stop: the job has already been stopped (fail safe), the app stays open.
            _closeStopSent = false;
            e.Cancel = true;
            return;
        }
        _closing = true;
        _uiTimer.Stop();
        try { _settings.Save(AppPaths.SettingsFile); } catch { }
        try { _grbl.Disconnect(); } catch { }
        _logger.Write("Application closed.");
        _logger.Dispose();
    }

    private void OnPreviewKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _grbl.Link == LinkState.Connected && (_grbl.IsJobRunning || _grbl.LastStatus?.State is MachineState.Run or MachineState.Jog or MachineState.Hold))
        {
            _grbl.EmergencyStop();
            e.Handled = true;
            return;
        }
        if (!e.Handled && HandleFileShortcut(e)) e.Handled = true;
        if (!e.Handled && HandleEditShortcut(e)) e.Handled = true;
    }

    // ───────────── helpers ─────────────

    private static bool TryNum(TextBox tb, out double v) =>
        double.TryParse(tb.Text.Replace(',', '.'), NumberStyles.Float, Inv, out v) && double.IsFinite(v); // NaN/∞ never pass

    private static string F(double v, string fmt = "0.##") => v.ToString(fmt, Inv);

    private void Field_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox tb)
        {
            tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            // Commit by moving focus away and back.
            var parent = (FrameworkElement)tb.Parent;
            tb.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
        }
    }

    private void Warn(string msg, string title = "Laser Studio") =>
        MessageBox.Show(this, msg, title, MessageBoxButton.OK, MessageBoxImage.Warning);

    private bool Confirm(string msg, string title) =>
        MessageBox.Show(this, msg, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    /// <summary>Saves the user settings. File errors are reported, never thrown (they must not reach the crash handler,
    /// which would E-stop a running job).</summary>
    private bool SaveSettings()
    {
        try { _settings.Save(AppPaths.SettingsFile); return true; }
        catch (Exception ex) { Warn("Could not save the settings:\n" + ex.Message); return false; }
    }

    private bool SaveLibrary()
    {
        try { _library.Save(AppPaths.ProfilesFile); return true; }
        catch (Exception ex) { Warn("Could not save the profile library:\n" + ex.Message); return false; }
    }

    /// <summary>Runs a file / shell operation; failures show a warning instead of reaching the crash handler.</summary>
    private bool TryFileOp(Action op, string what)
    {
        try { op(); return true; }
        catch (Exception ex)
        {
            _logger.Write($"{what} failed: {ex.Message}");
            Warn($"{what} failed:\n{ex.Message}");
            return false;
        }
    }

    private Brush ResBrush(string key) => TryFindResource(key) as Brush ?? Brushes.Gray;

    /// <summary>Status line next to 'Show travel moves'. Alarms and errors use the Danger brush, warnings Warn.</summary>
    private void SetIssuesSummary(string text, IssueSeverity severity, bool ok = false)
    {
        IssuesSummary.Text = text;
        IssuesSummary.Foreground = ok ? ResBrush("Ok") : severity switch
        {
            IssueSeverity.Error => ResBrush("Danger"),
            IssueSeverity.Warning => ResBrush("Warn"),
            _ => ResBrush("Muted"),
        };
    }

    private LaserModule ActiveModule =>
        _library.Module(_settings.ActiveModuleId) ?? _library.Modules.First();

    private double ModuleMaxS => Machine.MaxS * Math.Min(100, ActiveModule.PowerCapPercent) / 100.0;

    private void UiTick()
    {
        // Throttled redraw for simulator burn traces (only when new segments arrived).
        Workspace.RefreshSimBurns();
        PresenceTick();
    }
}

/// <summary>Background file logger (one file per day) – also the audit trail for arm/e-stop events.</summary>
public sealed class FileLogger : IDisposable
{
    private readonly string _dir;
    private readonly System.Collections.Concurrent.BlockingCollection<string> _q = new(10000);
    private readonly Thread _t;

    public FileLogger(string dir)
    {
        _dir = dir;
        _t = new Thread(Run) { IsBackground = true, Name = "log writer" };
        _t.Start();
    }

    /// <summary>Queues a line. A no-op once the logger is disposed (late events during shutdown must not throw).</summary>
    public void Write(string line)
    {
        if (_q.IsAddingCompleted) return;
        try { _q.TryAdd($"{DateTime.Now:HH:mm:ss.fff} {line}"); }
        catch (InvalidOperationException) { } // CompleteAdding raced with this call (incl. ObjectDisposedException)
    }

    private void Run()
    {
        foreach (var l in _q.GetConsumingEnumerable())
        {
            try { File.AppendAllText(Path.Combine(_dir, $"{DateTime.Now:yyyy-MM-dd}.log"), l + Environment.NewLine); } catch { }
        }
    }

    public void Dispose()
    {
        if (_q.IsAddingCompleted) return;
        _q.CompleteAdding();
        _t.Join(1000);
    }
}
