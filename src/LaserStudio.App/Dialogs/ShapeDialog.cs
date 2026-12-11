using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LaserStudio.App.Controls;
using LaserStudio.Core.Vector;

namespace LaserStudio.App.Dialogs;

/// <summary>
/// Parametric shape editor: rectangle (sharp / round / chamfer corners, uniform or per corner), ellipse / circle,
/// polygon, star, arc / pie and line, all by exact measurement, plus the item rotation. A live preview shows the
/// geometry produced by <see cref="ShapeFactory"/> and its messages (e.g. clamped radii).
/// The result is the <see cref="ShapeSpec"/> (stored on the VectorItem so the shape stays re-editable) and the
/// generated polylines in the local box 0..W × 0..H. Item rotation is NOT baked into the paths: the job builder and
/// the canvas apply <see cref="RotationDeg"/> via the item.
/// </summary>
public sealed class ShapeDialog : Window
{
    /// <summary>Largest box edge (mm). The bed is 55 × 55 mm; the bounds check still runs on the real job.</summary>
    public const double MaxSize = 55;
    /// <summary>Longest line (bed diagonal).</summary>
    public const double MaxLineLength = 77.7;

    public ShapeSpec? Spec { get; private set; }
    public List<Polyline>? Result { get; private set; }
    public string ShapeName { get; private set; } = "Shape";
    /// <summary>Item box for the generated geometry (for a line: its bounding box).</summary>
    public double WidthMm { get; private set; }
    public double HeightMm { get; private set; }
    public double RotationDeg { get; private set; }
    public bool Filled { get; private set; }

    private static readonly (ShapeKind Kind, string Label)[] Kinds =
    {
        (ShapeKind.Rectangle, "Rectangle / square"),
        (ShapeKind.Ellipse, "Ellipse / circle"),
        (ShapeKind.Polygon, "Polygon"),
        (ShapeKind.Star, "Star"),
        (ShapeKind.Arc, "Arc / pie slice"),
        (ShapeKind.Line, "Line"),
    };

    private readonly ComboBox _kind = new();
    private readonly TextBox _w = new() { Text = "30" };
    private readonly TextBox _h = new() { Text = "20" };
    private readonly CheckBox _lockAspect = new() { Content = "Lock aspect ratio" };
    private readonly ComboBox _corners = new() { ItemsSource = Enum.GetValues<CornerStyle>() };
    private readonly TextBox _radius = new() { Text = "0" };
    private readonly CheckBox _perCorner = new() { Content = "Different value per corner" };
    private readonly TextBox _rBL = new() { Text = "0" }, _rBR = new() { Text = "0" }, _rTR = new() { Text = "0" }, _rTL = new() { Text = "0" };
    private readonly TextBox _sides = new() { Text = "6" };
    private readonly TextBox _inner = new() { Text = "0.5" };
    private readonly TextBox _start = new() { Text = "0" };
    private readonly TextBox _sweep = new() { Text = "90" };
    private readonly CheckBox _pie = new() { Content = "Pie slice (closed through the centre)" };
    private readonly TextBox _lineAngle = new() { Text = "0" };
    private readonly TextBox _rotation = new() { Text = "0" };
    private readonly CheckBox _fill = new() { Content = "Fill (engrave the area instead of the outline)" };
    private readonly PolylinePreview _preview = new() { Height = 230 };
    private readonly TextBlock _messages = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _info = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
    private readonly Button _ok;

    private readonly FrameworkElement _cornerRow, _radiusRow, _perCornerRow, _perCornerGrid, _sidesRow, _innerRow, _arcRows, _lineRow, _heightRow;
    private readonly TextBlock _sidesLabel = new(), _radiusLabel = new(), _widthLabel = new();
    private double _aspect = 1.5;
    private bool _loading;

    public ShapeDialog() : this(null, 0, false, false) { }

    /// <param name="initial">Existing spec to edit (cloned) or null for a new shape.</param>
    public ShapeDialog(ShapeSpec? initial, double rotationDeg, bool filled, bool editing)
    {
        DialogKit.Setup(this, editing ? "Edit shape" : "Add shape", 860);
        _ok = DialogKit.Button(editing ? "Apply" : "Add", Ok, "AccentButton");
        _kind.ItemsSource = Kinds.Select(k => k.Label).ToList();
        foreach (var tb in new[] { _w, _h, _radius, _rBL, _rBR, _rTR, _rTL, _sides, _inner, _start, _sweep, _lineAngle, _rotation })
            tb.TextChanged += (_, _) => Changed(tb);
        _kind.SelectionChanged += (_, _) => Changed(_kind);
        _corners.SelectionChanged += (_, _) => Changed(_corners);
        foreach (var cb in new[] { _perCorner, _pie, _fill }) { cb.Checked += (_, _) => Changed(cb); cb.Unchecked += (_, _) => Changed(cb); }
        _lockAspect.Checked += (_, _) => { if (Num(_w, out var w) && Num(_h, out var h) && w > 0 && h > 0) _aspect = w / h; };

        // ── left column: parameters
        var left = new StackPanel { Width = 380, Margin = new Thickness(0, 0, 16, 0) };
        left.Children.Add(DialogKit.Form(("Shape", _kind)));
        left.Children.Add(Row(_widthLabel, _w));
        _heightRow = Row("Height (mm)", _h);
        left.Children.Add(_heightRow);
        left.Children.Add(_lockAspect);

        _cornerRow = Row("Corners", _corners);
        left.Children.Add(_cornerRow);
        _radiusRow = Row(_radiusLabel, _radius);
        left.Children.Add(_radiusRow);
        _perCornerRow = _perCorner;
        left.Children.Add(_perCorner);
        var pc = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        for (int i = 0; i < 4; i++) pc.ColumnDefinitions.Add(new ColumnDefinition());
        pc.RowDefinitions.Add(new RowDefinition()); pc.RowDefinitions.Add(new RowDefinition());
        void Cell(string label, TextBox tb, int row, int col)
        {
            var l = DialogKit.Muted(label); l.Margin = new Thickness(4, 0, 0, 0);
            Grid.SetRow(l, row * 1); Grid.SetColumn(l, col);
            var sp = new StackPanel(); sp.Children.Add(l); sp.Children.Add(tb);
            Grid.SetRow(sp, row); Grid.SetColumn(sp, col);
            pc.Children.Add(sp);
        }
        // Laid out like the corners they describe: top-left, top-right / bottom-left, bottom-right.
        Cell("Top-left", _rTL, 0, 0); Cell("Top-right", _rTR, 0, 1);
        Cell("Bottom-left", _rBL, 1, 0); Cell("Bottom-right", _rBR, 1, 1);
        _perCornerGrid = pc;
        left.Children.Add(pc);

        _sidesRow = Row(_sidesLabel, _sides);
        left.Children.Add(_sidesRow);
        _innerRow = Row("Inner radius ratio (0.1–0.95)", _inner);
        left.Children.Add(_innerRow);

        var arc = new StackPanel();
        arc.Children.Add(Row("Start angle (°)", _start));
        arc.Children.Add(Row("Sweep (°, − = clockwise)", _sweep));
        arc.Children.Add(_pie);
        _arcRows = arc;
        left.Children.Add(arc);

        _lineRow = Row("Line angle (°)", _lineAngle);
        left.Children.Add(_lineRow);

        var rotRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var rotButtons = new StackPanel { Orientation = Orientation.Horizontal };
        rotButtons.Children.Add(SmallButton("−90°", () => AddRotation(-90)));
        rotButtons.Children.Add(SmallButton("+90°", () => AddRotation(90)));
        DockPanel.SetDock(rotButtons, Dock.Right);
        rotRow.Children.Add(rotButtons);
        rotRow.Children.Add(Row("Rotation (°, CCW)", _rotation));
        left.Children.Add(rotRow);
        left.Children.Add(_fill);

        // ── right column: preview + messages
        var right = new StackPanel { Width = 420 };
        right.Children.Add(DialogKit.Text("Preview", 12, FontWeights.SemiBold, (Brush)Application.Current.FindResource("Muted"), 4));
        right.Children.Add(new Border { Child = _preview, BorderBrush = (Brush)Application.Current.FindResource("BorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4) });
        _info.Foreground = (Brush)Application.Current.FindResource("Muted");
        _info.FontSize = 12;
        _messages.Foreground = (Brush)Application.Current.FindResource("Warn");
        _messages.FontSize = 12;
        right.Children.Add(_info);
        right.Children.Add(_messages);
        right.Children.Add(DialogKit.Muted("Sizes are exact millimetres. Rotation turns the whole object about its centre; the burn path follows it."));

        var columns = new StackPanel { Orientation = Orientation.Horizontal };
        columns.Children.Add(left);
        columns.Children.Add(right);
        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(columns);
        root.Children.Add(DialogKit.Buttons(_ok, DialogKit.Button("Cancel", (_, _) => DialogResult = false, isCancel: true)));
        Content = root;

        Load(initial?.Clone() ?? new ShapeSpec(), rotationDeg, filled);
    }

    private static FrameworkElement Row(string label, UIElement field) => DialogKit.Form((label, field));

    private static FrameworkElement Row(TextBlock label, UIElement field)
    {
        var g = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        label.Foreground = (Brush)Application.Current.FindResource("Muted");
        label.VerticalAlignment = VerticalAlignment.Center;
        label.TextWrapping = TextWrapping.Wrap;
        Grid.SetColumn(field, 1);
        g.Children.Add(label);
        g.Children.Add(field);
        return g;
    }

    private static Button SmallButton(string text, Action click)
    {
        var b = new Button { Content = text, Padding = new Thickness(8, 3, 8, 3) };
        b.Click += (_, _) => click();
        return b;
    }

    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private static bool Num(TextBox t, out double v) =>
        double.TryParse(t.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && double.IsFinite(v);

    private void Load(ShapeSpec s, double rotation, bool filled)
    {
        _loading = true;
        try
        {
            _kind.SelectedIndex = Math.Max(0, Array.FindIndex(Kinds, k => k.Kind == s.Kind));
            _w.Text = F(s.Width);
            _h.Text = F(s.Height);
            _aspect = s.Height > 0 ? s.Width / s.Height : 1;
            _corners.SelectedItem = s.Corners;
            _radius.Text = F(s.CornerRadius);
            bool per = s.CornerRadii is { Length: 4 };
            _perCorner.IsChecked = per;
            var r = per ? s.CornerRadii! : new[] { s.CornerRadius, s.CornerRadius, s.CornerRadius, s.CornerRadius };
            _rBL.Text = F(r[0]); _rBR.Text = F(r[1]); _rTR.Text = F(r[2]); _rTL.Text = F(r[3]);
            _sides.Text = s.Sides.ToString(CultureInfo.InvariantCulture);
            _inner.Text = F(s.StarInnerRatio);
            _start.Text = F(s.StartAngleDeg);
            _sweep.Text = F(s.SweepAngleDeg);
            _pie.IsChecked = s.ArcPie;
            _lineAngle.Text = F(s.LineAngleDeg);
            _rotation.Text = F(rotation);
            _fill.IsChecked = filled;
        }
        finally { _loading = false; }
        Changed(null);
    }

    private void AddRotation(double delta)
    {
        Num(_rotation, out var r);
        _rotation.Text = F(GeometryOps.NormalizeDeg(r + delta));
    }

    private ShapeKind SelectedKind => Kinds[Math.Max(0, _kind.SelectedIndex)].Kind;

    private void Changed(object? source)
    {
        if (_loading) return;
        // Lock aspect: typing a width updates the height and vice versa.
        if (_lockAspect.IsChecked == true && _aspect > 0 && (ReferenceEquals(source, _w) || ReferenceEquals(source, _h)))
        {
            _loading = true;
            try
            {
                if (ReferenceEquals(source, _w) && Num(_w, out var w) && w > 0) _h.Text = F(Math.Round(w / _aspect, 3));
                else if (ReferenceEquals(source, _h) && Num(_h, out var h) && h > 0) _w.Text = F(Math.Round(h * _aspect, 3));
            }
            finally { _loading = false; }
        }
        // Switching uniform → per corner starts from the uniform value.
        if (ReferenceEquals(source, _perCorner) && _perCorner.IsChecked == true)
        {
            _loading = true;
            try { _rBL.Text = _rBR.Text = _rTR.Text = _rTL.Text = _radius.Text; }
            finally { _loading = false; }
        }
        UpdateVisibility();
        Rebuild();
    }

    private void UpdateVisibility()
    {
        var k = SelectedKind;
        var style = _corners.SelectedItem is CornerStyle cs ? cs : CornerStyle.Sharp;
        bool cornered = k is ShapeKind.Rectangle or ShapeKind.Polygon or ShapeKind.Star;
        _widthLabel.Text = k == ShapeKind.Line ? "Length (mm)" : "Width (mm)";
        _heightRow.Visibility = Vis(k != ShapeKind.Line);
        _lockAspect.Visibility = Vis(k != ShapeKind.Line);
        _cornerRow.Visibility = Vis(cornered);
        _radiusRow.Visibility = Vis(cornered && style != CornerStyle.Sharp && !(k == ShapeKind.Rectangle && _perCorner.IsChecked == true));
        _radiusLabel.Text = style == CornerStyle.Chamfer ? "Chamfer length (mm)" : "Corner radius (mm)";
        _perCornerRow.Visibility = Vis(k == ShapeKind.Rectangle && style != CornerStyle.Sharp);
        _perCornerGrid.Visibility = Vis(k == ShapeKind.Rectangle && style != CornerStyle.Sharp && _perCorner.IsChecked == true);
        _sidesRow.Visibility = Vis(k is ShapeKind.Polygon or ShapeKind.Star);
        _sidesLabel.Text = k == ShapeKind.Star ? "Points" : "Sides";
        _innerRow.Visibility = Vis(k == ShapeKind.Star);
        _arcRows.Visibility = Vis(k == ShapeKind.Arc);
        _lineRow.Visibility = Vis(k == ShapeKind.Line);
    }

    private static Visibility Vis(bool v) => v ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Reads the fields into a spec; errors are collected (the spec is still returned for the preview).</summary>
    private ShapeSpec ReadSpec(List<string> errors, out double rotation)
    {
        var k = SelectedKind;
        var s = new ShapeSpec { Kind = k };
        if (!Num(_w, out var w)) { errors.Add((k == ShapeKind.Line ? "Length" : "Width") + ": not a number."); w = 0; }
        double h = w;
        if (k != ShapeKind.Line && !Num(_h, out h)) { errors.Add("Height: not a number."); h = 0; }
        double maxW = k == ShapeKind.Line ? MaxLineLength : MaxSize;
        if (w < 0.1 || w > maxW) errors.Add(string.Create(CultureInfo.InvariantCulture, $"{(k == ShapeKind.Line ? "Length" : "Width")} must be 0.1–{maxW:0.#} mm."));
        if (k != ShapeKind.Line && (h < 0.1 || h > MaxSize)) errors.Add($"Height must be 0.1–{MaxSize:0} mm.");
        s.Width = w;
        s.Height = k == ShapeKind.Line ? Math.Max(w, 0.1) : h;
        s.Corners = _corners.SelectedItem is CornerStyle cs ? cs : CornerStyle.Sharp;
        if (k is ShapeKind.Rectangle or ShapeKind.Polygon or ShapeKind.Star && s.Corners != CornerStyle.Sharp)
        {
            if (k == ShapeKind.Rectangle && _perCorner.IsChecked == true)
            {
                var r = new double[4];
                var boxes = new[] { _rBL, _rBR, _rTR, _rTL };
                string[] names = { "Bottom-left", "Bottom-right", "Top-right", "Top-left" };
                for (int i = 0; i < 4; i++)
                {
                    if (!Num(boxes[i], out r[i])) { errors.Add($"{names[i]} radius: not a number."); r[i] = 0; }
                    else if (r[i] < 0) errors.Add($"{names[i]} radius must not be negative.");
                }
                s.CornerRadii = r;
                s.CornerRadius = r.Max();
            }
            else
            {
                if (!Num(_radius, out var rr)) { errors.Add("Corner radius: not a number."); rr = 0; }
                else if (rr < 0) errors.Add("Corner radius must not be negative.");
                s.CornerRadius = rr;
            }
        }
        if (k is ShapeKind.Polygon or ShapeKind.Star)
        {
            if (!int.TryParse(_sides.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) { errors.Add("Sides / points: whole number required."); n = 6; }
            else if (n < 3 || n > 200) errors.Add("Sides / points must be 3–200.");
            s.Sides = n;
        }
        if (k == ShapeKind.Star)
        {
            if (!Num(_inner, out var ir)) { errors.Add("Inner ratio: not a number."); ir = 0.5; }
            s.StarInnerRatio = ir;
        }
        if (k == ShapeKind.Arc)
        {
            if (!Num(_start, out var a0)) { errors.Add("Start angle: not a number."); a0 = 0; }
            if (!Num(_sweep, out var sw)) { errors.Add("Sweep: not a number."); sw = 90; }
            else if (Math.Abs(sw) < 0.01 || Math.Abs(sw) > 360) errors.Add("Sweep must be between 0.01° and 360° (either sign).");
            s.StartAngleDeg = a0;
            s.SweepAngleDeg = sw;
            s.ArcPie = _pie.IsChecked == true;
        }
        if (k == ShapeKind.Line)
        {
            if (!Num(_lineAngle, out var la)) { errors.Add("Line angle: not a number."); la = 0; }
            s.LineAngleDeg = la;
        }
        if (!Num(_rotation, out rotation)) { errors.Add("Rotation: not a number."); rotation = 0; }
        return s;
    }

    /// <summary>True when the generated geometry has a closed outline that can be filled.</summary>
    private static bool CanFill(IReadOnlyList<Polyline> polys) => polys.Any(p => p.Closed);

    private void Rebuild()
    {
        var errors = new List<string>();
        var spec = ReadSpec(errors, out var rot);
        var res = ShapeFactory.BuildDetailed(spec);
        bool canFill = CanFill(res.Polylines);
        _fill.IsEnabled = canFill;
        bool filled = canFill && _fill.IsChecked == true;
        var b = GeometryOps.Bounds(res.Polylines);
        double boxW = spec.Kind == ShapeKind.Line ? b.Width : spec.Width;
        double boxH = spec.Kind == ShapeKind.Line ? b.Height : spec.Height;
        _preview.Set(res.Polylines, Math.Max(boxW, 1e-6), Math.Max(boxH, 1e-6), rot, filled,
            res.Polylines.Count == 0 ? "" : FormattableString.Invariant($"{boxW:0.###} × {boxH:0.###} mm") + (GeometryOps.NormalizeDeg(rot) != 0 ? FormattableString.Invariant($" · rotated {GeometryOps.NormalizeDeg(rot):0.##}°") : ""));

        var info = new List<string>();
        if (res.EffectiveCornerRadii is { } er && spec.Kind == ShapeKind.Rectangle && spec.Corners != CornerStyle.Sharp)
            info.Add(string.Create(CultureInfo.InvariantCulture, $"Effective {(spec.Corners == CornerStyle.Chamfer ? "chamfers" : "radii")}: BL {er[0]:0.###} · BR {er[1]:0.###} · TR {er[2]:0.###} · TL {er[3]:0.###} mm"));
        if (res.EffectiveSides > 0 && spec.Kind is ShapeKind.Polygon or ShapeKind.Star)
            info.Add($"{res.EffectiveSides} {(spec.Kind == ShapeKind.Star ? "points" : "sides")}");
        if (spec.Kind == ShapeKind.Line) info.Add(string.Create(CultureInfo.InvariantCulture, $"Bounding box {b.Width:0.###} × {b.Height:0.###} mm"));
        if (!canFill && res.Polylines.Count > 0) info.Add("Open path – engraved as a line (no fill).");
        _info.Text = string.Join("\n", info);

        var msgs = errors.Concat(res.Messages).Distinct().ToList();
        if (res.Polylines.Count == 0 && msgs.Count == 0) msgs.Add("The shape is empty.");
        _messages.Text = string.Join("\n", msgs.Select(m => "⚠ " + m));
        _ok.IsEnabled = errors.Count == 0 && res.Polylines.Count > 0;
    }

    private void Ok(object sender, RoutedEventArgs e)
    {
        var errors = new List<string>();
        var spec = ReadSpec(errors, out var rot);
        var res = ShapeFactory.BuildDetailed(spec);
        if (errors.Count > 0 || res.Polylines.Count == 0)
        {
            MessageBox.Show(this, string.Join("\n", errors.Concat(res.Messages).DefaultIfEmpty("The shape is empty.")), "Shape", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var b = GeometryOps.Bounds(res.Polylines);
        Spec = spec;
        Result = res.Polylines;
        // A line's box is its own bounding box (a horizontal line has ~0 height; keep a tiny height so the item stays valid).
        WidthMm = spec.Kind == ShapeKind.Line ? Math.Max(b.Width, 0.01) : spec.Width;
        HeightMm = spec.Kind == ShapeKind.Line ? Math.Max(b.Height, 0.01) : spec.Height;
        RotationDeg = GeometryOps.NormalizeDeg(rot);
        Filled = CanFill(res.Polylines) && _fill.IsChecked == true;
        ShapeName = DescribeShape(spec);
        DialogResult = true;
    }

    /// <summary>Short human-readable name, e.g. "Rectangle 30×20 r2".</summary>
    public static string DescribeShape(ShapeSpec s)
    {
        var inv = CultureInfo.InvariantCulture;
        string size = string.Create(inv, $"{s.Width:0.##}×{s.Height:0.##}");
        string corners = s.Corners switch
        {
            CornerStyle.Round when s.CornerRadii is { Length: 4 } => " r(per corner)",
            CornerStyle.Round when s.CornerRadius > 0 => string.Create(inv, $" r{s.CornerRadius:0.##}"),
            CornerStyle.Chamfer when s.CornerRadii is { Length: 4 } => " chamfer(per corner)",
            CornerStyle.Chamfer when s.CornerRadius > 0 => string.Create(inv, $" chamfer {s.CornerRadius:0.##}"),
            _ => "",
        };
        return s.Kind switch
        {
            ShapeKind.Rectangle => (Math.Abs(s.Width - s.Height) < 1e-9 ? "Square " : "Rectangle ") + size + corners,
            ShapeKind.Ellipse => Math.Abs(s.Width - s.Height) < 1e-9 ? string.Create(inv, $"Circle Ø{s.Width:0.##}") : "Ellipse " + size,
            ShapeKind.Polygon => $"{s.Sides}-gon " + size + corners,
            ShapeKind.Star => $"Star ({s.Sides}) " + size + corners,
            ShapeKind.Arc => (s.ArcPie ? "Pie " : "Arc ") + string.Create(inv, $"{s.SweepAngleDeg:0.#}° ") + size,
            ShapeKind.Line => string.Create(inv, $"Line {s.Width:0.##} mm @ {s.LineAngleDeg:0.#}°"),
            _ => "Shape",
        };
    }
}
