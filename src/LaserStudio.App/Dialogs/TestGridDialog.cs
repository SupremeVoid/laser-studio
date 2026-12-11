using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using LaserStudio.Core.Gcode;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Profiles;

namespace LaserStudio.App.Dialogs;

/// <summary>Power × speed material test configuration (must fit the 55 × 55 mm bed).</summary>
public sealed class TestGridDialog : Window
{
    public TestGridOptions Options { get; } = new();
    private readonly MachineConfig _m;
    private readonly TextBox _cols = new() { Text = "5" }, _rows = new() { Text = "5" }, _cell = new() { Text = "5" }, _gap = new() { Text = "2" };
    private readonly TextBox _pmin = new() { Text = "20" }, _pmax = new() { Text = "100" }, _smin = new() { Text = "200" }, _smax = new() { Text = "1000" };
    private readonly TextBox _interval = new() { Text = "0.1" }, _x = new() { Text = "3" }, _y = new() { Text = "3" };
    private readonly TextBlock _info = DialogKit.Muted("");

    public TestGridDialog(MachineConfig m, LaserModule module)
    {
        _m = m;
        DialogKit.Setup(this, "Material test grid", 500);
        var sp = new StackPanel { Margin = new Thickness(20) };
        sp.Children.Add(DialogKit.Text($"Power × speed grid for {module.Name}", 15, FontWeights.SemiBold));
        sp.Children.Add(DialogKit.Muted("Columns = power (left → right), rows = speed (bottom → top). Each cell is hatch-filled. Labels are engraved along the bottom and left edges."));
        sp.Children.Add(DialogKit.Form(
            ("Power columns", _cols), ("Speed rows", _rows), ("Cell size (mm)", _cell), ("Gap (mm)", _gap),
            ("Power from / to (%)", Pair(_pmin, _pmax)), ("Speed from / to (mm/min)", Pair(_smin, _smax)),
            ("Line interval (mm)", _interval), ("Lower-left X / Y (mm)", Pair(_x, _y))));
        sp.Children.Add(_info);
        sp.Children.Add(DialogKit.Buttons(DialogKit.Button("Create", Ok, "AccentButton"), DialogKit.Button("Cancel", (_, _) => DialogResult = false, isCancel: true)));
        Content = sp;
        foreach (var tb in new[] { _cols, _rows, _cell, _gap, _pmin, _pmax, _smin, _smax, _interval, _x, _y }) tb.TextChanged += (_, _) => Read(out _);
        _smax.Text = Math.Min(1000, m.MaxFeed).ToString(CultureInfo.InvariantCulture);
        Read(out _);
    }

    private static UIElement Pair(TextBox a, TextBox b)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(b, 1);
        g.Children.Add(a); g.Children.Add(b);
        return g;
    }

    private static double N(TextBox t) => double.TryParse(t.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;

    private bool Read(out string error)
    {
        error = "";
        var o = Options;
        o.Columns = (int)N(_cols); o.Rows = (int)N(_rows); o.CellMm = N(_cell); o.GapMm = N(_gap);
        o.PowerMinPercent = N(_pmin); o.PowerMaxPercent = N(_pmax); o.SpeedMin = N(_smin); o.SpeedMax = N(_smax);
        o.LineIntervalMm = N(_interval); o.X = N(_x); o.Y = N(_y);
        o.LabelRenderer = _ => new List<LaserStudio.Core.Vector.Polyline> { new(new[] { new Pt(0, 0), new Pt(1, 1) }, false) }; // size estimate only
        if (new[] { o.CellMm, o.GapMm, o.PowerMinPercent, o.PowerMaxPercent, o.SpeedMin, o.SpeedMax, o.LineIntervalMm, o.X, o.Y }.Any(double.IsNaN)) error = "All fields must be numbers.";
        else if (o.Columns < 1 || o.Columns > 10 || o.Rows < 1 || o.Rows > 10) error = "1–10 columns and rows.";
        else if (o.PowerMinPercent <= 0 || o.PowerMaxPercent > 100 || o.PowerMinPercent > o.PowerMaxPercent) error = "Power must be 0 < from ≤ to ≤ 100 %.";
        else if (o.SpeedMin < 10 || o.SpeedMax > _m.MaxFeed || o.SpeedMin > o.SpeedMax) error = $"Speed must be 10 ≤ from ≤ to ≤ {_m.MaxFeed:0} mm/min.";
        else if (o.LineIntervalMm < 0.03 || o.LineIntervalMm > 1) error = "Line interval 0.03–1 mm.";
        else
        {
            var (w, h) = TestPatternGenerator.GridSize(o);
            if (o.X < 0 || o.Y < 0 || o.X + w > _m.TravelX || o.Y + h > _m.TravelY) error = $"Grid is {w:0.#} × {h:0.#} mm and does not fit at this position.";
            else _info.Text = $"Grid size {w:0.#} × {h:0.#} mm. Power steps: {string.Join(", ", Enumerable.Range(0, o.Columns).Select(i => TestPatternGenerator.Lerp(o.PowerMinPercent, o.PowerMaxPercent, i, o.Columns).ToString("0", CultureInfo.InvariantCulture)))} %";
        }
        if (error.Length > 0) _info.Text = "⚠ " + error;
        return error.Length == 0;
    }

    private void Ok(object sender, RoutedEventArgs e)
    {
        if (!Read(out var err)) { MessageBox.Show(this, err); return; }
        DialogResult = true;
    }
}
