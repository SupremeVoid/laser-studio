using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LaserStudio.Core.Profiles;
using LaserStudio.Core.Project;

namespace LaserStudio.App.Dialogs;

/// <summary>
/// Adds or edits the material piece: the machine cannot detect the workpiece, so its size, thickness and position on the
/// bed come from the user. Positions are machine (bed) coordinates: the piece does not move when the work origin changes.
/// </summary>
public sealed class MaterialDialog : Window
{
    public MaterialPiece? Result { get; private set; }

    private readonly TextBox _name = new();
    private readonly ComboBox _kind = new();
    private readonly ComboBox _shape = new() { ItemsSource = Enum.GetValues<MaterialShape>() };
    private readonly TextBox _w = new(), _h = new(), _t = new(), _margin = new(), _x = new(), _y = new();
    private readonly CheckBox _lock = new() { Content = "Lock the material (cannot be dragged or moved by accident)" };
    private readonly TextBlock _errors = new() { TextWrapping = TextWrapping.Wrap };
    private readonly double _minX, _minY, _maxX, _maxY;

    /// <param name="bedMinX">Bed limits in machine (bed) coordinates, normally 0..travel.</param>
    public MaterialDialog(MaterialPiece? existing, IEnumerable<string> materialKinds, double bedMinX, double bedMinY, double bedMaxX, double bedMaxY)
    {
        _minX = bedMinX; _minY = bedMinY; _maxX = bedMaxX; _maxY = bedMaxY;
        DialogKit.Setup(this, existing is null ? "Add material" : "Edit material", 520);
        var m = existing?.Clone() ?? new MaterialPiece
        {
            Width = 40, Height = 30,
            X = Math.Round((bedMinX + bedMaxX) / 2 - 20, 1), Y = Math.Round((bedMinY + bedMaxY) / 2 - 15, 1),
        };
        var kinds = materialKinds.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(k => k).ToList();
        if (!string.IsNullOrWhiteSpace(m.Kind) && !kinds.Contains(m.Kind, StringComparer.OrdinalIgnoreCase)) kinds.Insert(0, m.Kind);
        kinds.Insert(0, "(unspecified)");
        _kind.ItemsSource = kinds;
        _kind.SelectedItem = string.IsNullOrWhiteSpace(m.Kind) ? kinds[0] : kinds.First(k => string.Equals(k, m.Kind, StringComparison.OrdinalIgnoreCase));

        _name.Text = m.Name;
        _shape.SelectedItem = m.Shape;
        _w.Text = F(m.Width); _h.Text = F(m.Height); _t.Text = F(m.ThicknessMm); _margin.Text = F(m.EdgeMarginMm);
        _x.Text = F(m.X); _y.Text = F(m.Y);
        _lock.IsChecked = m.Locked;
        _errors.Foreground = (Brush)Application.Current.FindResource("Warn");

        var sp = new StackPanel { Margin = new Thickness(20) };
        sp.Children.Add(DialogKit.Muted("The engraver cannot detect the workpiece. Enter its size and where it lies on the bed; the job is checked against it and warns when the burn path leaves it."));
        sp.Children.Add(DialogKit.Form(
            ("Name", _name), ("Material type", _kind), ("Shape", _shape),
            ("Width (mm)", _w), ("Height (mm)", _h), ("Thickness (mm)", _t), ("Edge margin (mm)", _margin),
            ("Lower-left X (mm)", _x), ("Lower-left Y (mm)", _y)));
        sp.Children.Add(DialogKit.Muted(FormattableString.Invariant(
            $"X / Y are bed (machine) coordinates – the piece stays put when you set a new work origin. The bed spans X {bedMinX:0.#}…{bedMaxX:0.#}, Y {bedMinY:0.#}…{bedMaxY:0.#} mm. ") +
            "Tip: jog the head to the corners and use the 'Corner ↙ = head' and 'Corner ↗ = head' buttons."));
        sp.Children.Add(_lock);
        sp.Children.Add(_errors);
        sp.Children.Add(DialogKit.Buttons(DialogKit.Button(existing is null ? "Add" : "Apply", Ok, "AccentButton"),
            DialogKit.Button("Cancel", (_, _) => DialogResult = false, isCancel: true)));
        Content = sp;
    }

    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private static bool Num(TextBox t, out double v) =>
        double.TryParse(t.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && double.IsFinite(v);

    private void Ok(object sender, RoutedEventArgs e)
    {
        var errors = new List<string>();
        double Read(TextBox tb, string name)
        {
            if (Num(tb, out var v)) return v;
            errors.Add($"{name}: not a number.");
            return 0;
        }
        double w = Read(_w, "Width"), h = Read(_h, "Height"), t = Read(_t, "Thickness"), margin = Read(_margin, "Edge margin");
        double x = Read(_x, "X"), y = Read(_y, "Y");
        double bedW = _maxX - _minX, bedH = _maxY - _minY;
        if (w < 1 || w > bedW) errors.Add($"Width must be 1–{bedW:0.#} mm (the bed).");
        if (h < 1 || h > bedH) errors.Add($"Height must be 1–{bedH:0.#} mm (the bed).");
        if (t < 0 || t > ProfileRules.MaxThicknessMm) errors.Add($"Thickness must be 0–{ProfileRules.MaxThicknessMm:0} mm.");
        if (margin < 0 || margin > 10) errors.Add("Edge margin must be 0–10 mm.");
        else if (2 * margin >= Math.Min(w, h) && errors.Count == 0) errors.Add("The edge margin leaves no usable area on this piece.");
        const double eps = 1e-6;
        if (errors.Count == 0 && (x < _minX - eps || y < _minY - eps || x + w > _maxX + eps || y + h > _maxY + eps))
            errors.Add(string.Create(CultureInfo.InvariantCulture,
                $"The material must lie on the bed: X {_minX:0.#}…{_maxX - w:0.#}, Y {_minY:0.#}…{_maxY - h:0.#} mm for this size."));
        if (errors.Count > 0) { _errors.Text = string.Join("\n", errors.Select(m => "⚠ " + m)); return; }

        string kind = _kind.SelectedIndex <= 0 ? "" : (string)_kind.SelectedItem;
        Result = new MaterialPiece
        {
            Name = string.IsNullOrWhiteSpace(_name.Text) ? (kind.Length > 0 ? kind : "Material") : _name.Text.Trim(),
            Kind = kind,
            Shape = _shape.SelectedItem is MaterialShape s ? s : MaterialShape.Rectangle,
            Width = w, Height = h, ThicknessMm = t, EdgeMarginMm = margin, X = x, Y = y,
            Locked = _lock.IsChecked == true,
        };
        DialogResult = true;
    }
}
