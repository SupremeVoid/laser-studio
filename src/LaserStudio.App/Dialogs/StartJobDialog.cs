using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using LaserStudio.Core.Gcode;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Profiles;
using LaserStudio.Core.Project;

namespace LaserStudio.App.Dialogs;

/// <summary>
/// Confirmation before any job. Dry run (laser off) is the default. Real engraving needs four safety confirmations
/// and a 3-second arming delay; the confirm button is never the default button (Enter cannot start the laser).
/// </summary>
public sealed class StartJobDialog : Window
{
    public bool DryRun { get; private set; }
    private readonly CheckBox _dry;
    private readonly CheckBox[] _checks;
    private readonly Button _go;
    private readonly TextBlock _countdown;
    private readonly FrameworkElement _checkCard;
    private readonly StackPanel _checkPanel;
    private int _secondsLeft;
    private readonly DispatcherTimer _timer;
    private readonly bool _sim;
    /// <summary>Extra confirmation required for a REAL run when burns leave the material's usable area.</summary>
    private readonly CheckBox? _outsideAck;

    public StartJobDialog(BuiltJob job, LaserModule module, MachineConfig m, IReadOnlyList<string> profiles, bool defaultDry, bool simulator, bool homed,
        MaterialReport? material = null)
    {
        _sim = simulator;
        DialogKit.Setup(this, "Start job – confirm", 640);
        var a = job.Analysis;
        var sp = new StackPanel { Margin = new Thickness(20) };
        sp.Children.Add(DialogKit.Text(simulator ? "Start job on the SIMULATOR" : "Start job on the engraver", 18, FontWeights.Bold));

        var summary = new StackPanel();
        void Row(string k, string v, Brush? c = null)
        {
            var g = new Grid { Margin = new Thickness(0, 1, 0, 1) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            var kt = DialogKit.Muted(k); kt.Margin = new Thickness(0);
            var vt = DialogKit.Text(v, 13, FontWeights.SemiBold, c, 0);
            Grid.SetColumn(vt, 1);
            g.Children.Add(kt); g.Children.Add(vt);
            summary.Children.Add(g);
        }
        Row("Laser module", module.Name, Brushes.Orange);
        Row("Max power", $"S{a.MaxSUsed:0} = {a.MaxSUsed / Math.Max(1, m.MaxS) * 100:0} % (module cap {module.PowerCapPercent:0} %)");
        Row("Fastest burn speed", $"{a.MaxFeedUsed:0} mm/min");
        Row("Burn area", $"X {a.BurnMinX:0.0}–{a.BurnMaxX:0.0} · Y {a.BurnMinY:0.0}–{a.BurnMaxY:0.0} mm ({a.BurnMaxX - a.BurnMinX:0.0} × {a.BurnMaxY - a.BurnMinY:0.0} mm)");
        Row("Fits work area", $"yes – {m.TravelX:0} × {m.TravelY:0} mm checked", Brushes.LightGreen);
        if (material is null) Row("Material", "none placed – only the bed limits were checked", Brushes.Orange);
        else if (!material.HasOutside)
            Row("Material", $"{material.Material.Name}: all burns inside (margin {material.Material.EdgeMarginMm:0.#} mm)", Brushes.LightGreen);
        Row("Estimated time", TimeSpan.FromSeconds(a.TotalSeconds).ToString(@"hh\:mm\:ss"));
        Row("Program", $"{job.Lines.Count:N0} lines, M4 dynamic power");
        if (!homed && !simulator) Row("Position", "NOT HOMED – placement may be off", Brushes.Orange);
        foreach (var p in profiles.Take(6)) Row("Object", p);
        int warns = job.Report.Issues.Count(i => i.Severity == IssueSeverity.Warning);
        if (warns > 0) Row("Warnings", $"{warns} – see Checks tab", Brushes.Orange);
        sp.Children.Add(DialogKit.Card(summary));

        // Burns outside the placed material: a red banner that cannot be overlooked. A real run additionally needs an
        // explicit acknowledgement; a dry run (laser off) only shows the banner.
        if (material is { HasOutside: true } mr)
        {
            var banner = new StackPanel();
            string head = mr.LeavesMaterial
                ? $"⚠ THE JOB EXTENDS BEYOND THE MATERIAL by up to {mr.MaxBeyondEdgeMm:0.0} mm"
                : $"⚠ Burns reach {mr.MaxOvershootMm:0.0} mm into the material's {mr.Material.EdgeMarginMm:0.#} mm edge margin";
            banner.Children.Add(DialogKit.Text(head, 15, FontWeights.Bold, Brushes.White, 4));
            string detail = mr.LeavesMaterial
                ? $"{mr.BeyondEdgeBurnLengthMm:0.0} mm of the burn path lies outside \"{mr.Material.Name}\" – the laser would burn the bed / honeycomb there."
                : $"{mr.OutsideBurnLengthMm:0.0} mm of the burn path is closer than the edge margin to the edge of \"{mr.Material.Name}\".";
            if (mr.OutsideBounds is { } ob) detail += $" Outside area X {ob.MinX:0.0}–{ob.MaxX:0.0}, Y {ob.MinY:0.0}–{ob.MaxY:0.0} mm (red on the canvas).";
            banner.Children.Add(DialogKit.Text(detail, 12.5, null, Brushes.White, 2));
            _outsideAck = new CheckBox
            {
                Content = "I know the job extends beyond the material", FontWeight = FontWeights.Bold, Foreground = Brushes.White,
                Margin = new Thickness(0, 6, 0, 0),
            };
            _outsideAck.Checked += (_, _) => Refresh();
            _outsideAck.Unchecked += (_, _) => Refresh();
            banner.Children.Add(_outsideAck);
            var card = DialogKit.Card(banner, new SolidColorBrush(Color.FromRgb(0x99, 0x1B, 0x1B)));
            card.BorderBrush = new SolidColorBrush(Color.FromRgb(0xFC, 0xA5, 0xA5));
            card.BorderThickness = new Thickness(2);
            sp.Children.Add(card);
        }

        _dry = new CheckBox
        {
            Content = "DRY RUN – move the head along the job with the laser OFF",
            IsChecked = defaultDry, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 4),
        };
        sp.Children.Add(_dry);

        _checkPanel = new StackPanel();
        _checkPanel.Children.Add(DialogKit.Text("Before the laser fires, confirm:", 13, FontWeights.SemiBold, Brushes.OrangeRed, 4));
        _checks = new[]
        {
            new CheckBox { Content = "I (and everyone in the room) wear 445 nm laser safety glasses (OD4+)." },
            new CheckBox { Content = "The area is ventilated and the material is safe to laser (no PVC / vinyl)." },
            new CheckBox { Content = "I will stay with the machine for the whole job – it has no flame sensor." },
            new CheckBox { Content = "I framed the job and the material is in the right place; extinguisher is within reach." },
        };
        foreach (var c in _checks) { c.Checked += (_, _) => Refresh(); c.Unchecked += (_, _) => Refresh(); _checkPanel.Children.Add(c); }
        _checkPanel.Children.Add(DialogKit.Muted("E-STOP: Esc key or the E-STOP button. Hardware stop: unplug the lower (power) USB-C."));
        _checkCard = DialogKit.Card(_checkPanel, new SolidColorBrush(Color.FromRgb(0x2A, 0x16, 0x16)));
        sp.Children.Add(_checkCard);

        _countdown = DialogKit.Muted("");
        sp.Children.Add(_countdown);

        _go = DialogKit.Button("", (_, _) => { DryRun = _dry.IsChecked == true; DialogResult = true; });
        _go.MinWidth = 220;
        _go.FontSize = 15;
        var cancel = DialogKit.Button("Cancel", (_, _) => DialogResult = false, isDefault: true, isCancel: true);
        sp.Children.Add(DialogKit.Buttons(cancel, _go));
        Content = sp;

        _dry.Checked += (_, _) => { _secondsLeft = 3; Refresh(); };
        _dry.Unchecked += (_, _) => { _secondsLeft = 3; Refresh(); };
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) => { if (_secondsLeft > 0) { _secondsLeft--; Refresh(); } }, Dispatcher);
        _secondsLeft = 3;
        Closed += (_, _) => _timer.Stop();
        Refresh();
    }

    private void Refresh()
    {
        bool dry = _dry.IsChecked == true;
        _checkCard.Visibility = dry ? Visibility.Collapsed : Visibility.Visible;
        if (_outsideAck is not null) _outsideAck.Visibility = dry ? Visibility.Collapsed : Visibility.Visible;
        if (dry)
        {
            _go.Content = "▶ Start dry run (laser off)";
            _go.Style = (Style)Application.Current.FindResource("AccentButton");
            _go.IsEnabled = true;
            _countdown.Text = _sim ? "The simulator emulates the machine – nothing moves." : "The head will move over the job area with the laser switched off.";
            return;
        }
        _go.Style = (Style)Application.Current.FindResource("DangerButton");
        bool outsideOk = _outsideAck is null || _outsideAck.IsChecked == true;
        bool allChecked = _checks.All(c => c.IsChecked == true) && outsideOk;
        _go.IsEnabled = allChecked && _secondsLeft == 0;
        _go.Content = _sim ? "● START (simulated laser)" : "● FIRE LASER – START";
        _countdown.Text = !outsideOk ? "The job extends beyond the material – tick the red acknowledgement (or fix the placement) to continue."
            : !allChecked ? "Tick all four confirmations to enable the start button."
            : _secondsLeft > 0 ? $"Arming… {_secondsLeft} s" : "Ready. The laser fires when you press the red button.";
    }
}
