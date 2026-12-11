using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using LaserStudio.Core.Vector;
using CPt = LaserStudio.Core.Gcode.Pt;
using Polyline = LaserStudio.Core.Vector.Polyline;

namespace LaserStudio.App.Dialogs;

/// <summary>
/// Text tool: creates or edits a text item. Renders system fonts to vector outlines (mm, Y up) and shows the exact
/// result (outline, size) live, so what you see is what gets engraved.
/// </summary>
public sealed class TextDialog : Window
{
    /// <summary>Outlines at natural size (cap height as entered), origin at the lower-left of their bounds.</summary>
    public List<Polyline>? Result { get; private set; }
    public TextSpec? Spec { get; private set; }
    public double NaturalWidth { get; private set; }
    public double NaturalHeight { get; private set; }
    public string TextValue => Spec?.DisplayName ?? "";
    public bool Filled => Spec?.Filled ?? true;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly TextBox _text = new() { FontSize = 16, AcceptsReturn = true, MinHeight = 64, MaxHeight = 140, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly ComboBox _font = new() { IsTextSearchEnabled = true, MaxDropDownHeight = 360 };
    private readonly TextBox _height = new();
    private readonly CheckBox _bold = new() { Content = "Bold", Margin = new Thickness(0, 0, 16, 0) };
    private readonly CheckBox _italic = new() { Content = "Italic" };
    private readonly ComboBox _align = new() { ItemsSource = new[] { "Left", "Center", "Right" } };
    private readonly TextBox _letter = new();
    private readonly TextBox _line = new();
    private readonly RadioButton _fill = new() { Content = "Filled (engrave the letters)", GroupName = "m" };
    private readonly RadioButton _outline = new() { Content = "Outline only", GroupName = "m", Margin = new Thickness(16, 0, 0, 0) };
    private readonly Path _previewPath = new() { Stretch = Stretch.Uniform, StrokeThickness = 1, Stroke = new SolidColorBrush(Color.FromRgb(0x1F, 0x29, 0x37)) };
    private readonly TextBlock _size = new() { Margin = new Thickness(0, 4, 0, 0) };
    private readonly double _bedWidth;
    private List<Polyline>? _last;
    private TextSpec? _lastSpec;

    /// <param name="existing">Spec to edit (null = new text).</param>
    /// <param name="effectiveCapHeight">Cap height the item currently shows on the bed (after resizing), used instead of the stored one.</param>
    public TextDialog(TextSpec? existing = null, double? effectiveCapHeight = null, double bedWidth = 55)
    {
        _bedWidth = bedWidth;
        bool editing = existing is not null;
        DialogKit.Setup(this, editing ? "Edit text" : "Add text", 700);
        var s = existing?.Clone() ?? new TextSpec();

        var fonts = Fonts.SystemFontFamilies.Select(f => f.Source).Distinct().OrderBy(x => x).ToList();
        _font.ItemsSource = fonts;
        var match = fonts.FirstOrDefault(f => string.Equals(f, s.Font, StringComparison.OrdinalIgnoreCase));
        _font.SelectedItem = match ?? (fonts.Contains("Segoe UI") ? "Segoe UI" : fonts.FirstOrDefault());
        _text.Text = s.Text;
        _height.Text = (effectiveCapHeight ?? s.CapHeightMm).ToString("0.##", Inv);
        _bold.IsChecked = s.Bold;
        _italic.IsChecked = s.Italic;
        _align.SelectedIndex = (int)s.Align;
        _letter.Text = s.LetterSpacingMm.ToString("0.##", Inv);
        _line.Text = s.LineSpacing.ToString("0.##", Inv);
        (s.Filled ? _fill : _outline).IsChecked = true;

        var left = new StackPanel { Width = 300, Margin = new Thickness(0, 0, 16, 0) };
        left.Children.Add(DialogKit.Text("Text (Enter = new line)", 12, null, (Brush)Application.Current.FindResource("Muted"), 2));
        left.Children.Add(_text);
        left.Children.Add(DialogKit.Form(
            ("Font", _font),
            ("Cap height (mm)", _height),
            ("Alignment", _align),
            ("Letter spacing (mm)", _letter),
            ("Line spacing (×)", _line)));
        var flags = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 4) };
        flags.Children.Add(_bold); flags.Children.Add(_italic);
        left.Children.Add(flags);
        var mode = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        mode.Children.Add(_fill); mode.Children.Add(_outline);
        left.Children.Add(mode);

        var right = new StackPanel { Width = 300 };
        right.Children.Add(DialogKit.Text("Preview (exact outlines)", 12, FontWeights.SemiBold, (Brush)Application.Current.FindResource("Muted"), 4));
        right.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xF4, 0xEE, 0xE2)), CornerRadius = new CornerRadius(4),
            Width = 300, Height = 190, Padding = new Thickness(12), Child = _previewPath,
        });
        _size.TextWrapping = TextWrapping.Wrap;
        right.Children.Add(_size);
        right.Children.Add(Wrap(DialogKit.Muted(editing
            ? "Position, rotation, lock and profile are kept. The cap height is the size the text has on the bed now."
            : "Cap height = height of a capital H. You can resize the text later on the canvas or in the panel.")));

        var cols = new StackPanel { Orientation = Orientation.Horizontal };
        cols.Children.Add(left);
        cols.Children.Add(right);
        var sp = new StackPanel { Margin = new Thickness(20) };
        sp.Children.Add(cols);
        sp.Children.Add(DialogKit.Buttons(
            DialogKit.Button(editing ? "Apply" : "Add", Ok, "AccentButton"),
            DialogKit.Button("Cancel", (_, _) => DialogResult = false, isCancel: true)));
        Content = sp;

        _text.TextChanged += (_, _) => UpdatePreview();
        _font.SelectionChanged += (_, _) => UpdatePreview();
        foreach (var tb in new[] { _height, _letter, _line }) tb.TextChanged += (_, _) => UpdatePreview();
        _align.SelectionChanged += (_, _) => UpdatePreview();
        foreach (var cb in new[] { _bold, _italic }) { cb.Checked += (_, _) => UpdatePreview(); cb.Unchecked += (_, _) => UpdatePreview(); }
        _fill.Checked += (_, _) => UpdatePreview();
        _outline.Checked += (_, _) => UpdatePreview();
        Loaded += (_, _) => { _text.Focus(); _text.SelectAll(); };
        UpdatePreview();
    }

    private static TextBlock Wrap(TextBlock t) { t.TextWrapping = TextWrapping.Wrap; return t; }

    private static bool Num(TextBox tb, out double v) =>
        double.TryParse(tb.Text.Replace(',', '.'), NumberStyles.Float, Inv, out v) && double.IsFinite(v);

    /// <summary>Reads the form; returns an error message or null.</summary>
    private string? ReadSpec(out TextSpec spec)
    {
        spec = new TextSpec
        {
            Text = _text.Text.Replace("\r\n", "\n"),
            Font = (_font.SelectedItem as string ?? "").Trim(),
            Bold = _bold.IsChecked == true,
            Italic = _italic.IsChecked == true,
            Filled = _fill.IsChecked == true,
            Align = (TextAlign)Math.Max(0, _align.SelectedIndex),
        };
        if (string.IsNullOrWhiteSpace(spec.Text)) return "Enter some text.";
        var fontName = spec.Font;
        if (!Fonts.SystemFontFamilies.Any(f => string.Equals(f.Source, fontName, StringComparison.OrdinalIgnoreCase))) return $"Font \"{fontName}\" is not installed.";
        if (!Num(_height, out var h) || h < 0.5 || h > 55) return "Cap height must be 0.5–55 mm.";
        if (!Num(_letter, out var ls) || ls < -5 || ls > 20) return "Letter spacing must be −5…20 mm.";
        if (!Num(_line, out var lh) || lh < 0.5 || lh > 4) return "Line spacing must be 0.5–4 ×.";
        spec.CapHeightMm = h;
        spec.LetterSpacingMm = ls;
        spec.LineSpacing = lh;
        return null;
    }

    private void UpdatePreview()
    {
        var err = ReadSpec(out var spec);
        _last = null; _lastSpec = null;
        if (err is not null)
        {
            _previewPath.Data = null;
            _size.Text = err;
            _size.Foreground = Brushes.OrangeRed;
            return;
        }
        var polys = RenderText(spec);
        if (polys.Count == 0)
        {
            _previewPath.Data = null;
            _size.Text = "This font produced no outlines for the text.";
            _size.Foreground = Brushes.OrangeRed;
            return;
        }
        var b = GeometryOps.Bounds(polys);
        var g = new StreamGeometry { FillRule = FillRule.EvenOdd };
        using (var ctx = g.Open())
            foreach (var p in polys)
            {
                ctx.BeginFigure(new Point(p.Points[0].X, -p.Points[0].Y), spec.Filled, p.Closed);
                for (int i = 1; i < p.Points.Count; i++) ctx.LineTo(new Point(p.Points[i].X, -p.Points[i].Y), true, false);
            }
        g.Freeze();
        _previewPath.Data = g;
        _previewPath.Fill = spec.Filled ? new SolidColorBrush(Color.FromRgb(0x3A, 0x2A, 0x1A)) : null;
        _previewPath.StrokeThickness = spec.Filled ? 0 : 1;
        bool tooWide = b.Width > _bedWidth || b.Height > _bedWidth;
        _size.Text = $"Size {b.Width:0.#} × {b.Height:0.#} mm" + (tooWide ? $" – larger than the {_bedWidth:0} mm bed; it will be scaled down." : "");
        _size.Foreground = tooWide ? Brushes.Orange : (Brush)Application.Current.FindResource("Text");
        _last = polys; _lastSpec = spec;
    }

    private void Ok(object sender, RoutedEventArgs e)
    {
        UpdatePreview();
        if (_last is null || _lastSpec is null) { MessageBox.Show(this, _size.Text, "Text"); return; }
        var b = GeometryOps.Bounds(_last);
        Result = _last.Select(p => p.Transform(q => new CPt(q.X - b.MinX, q.Y - b.MinY))).ToList();
        NaturalWidth = b.Width;
        NaturalHeight = b.Height;
        Spec = _lastSpec;
        DialogResult = true;
    }

    /// <summary>Simple variant used for calibration labels.</summary>
    public static List<Polyline> RenderText(string text, string font, double capHeightMm, bool bold, bool italic) =>
        RenderText(new TextSpec { Text = text, Font = font, CapHeightMm = capHeightMm, Bold = bold, Italic = italic });

    /// <summary>
    /// Text → closed polylines in mm, Y up. The em size is chosen so that the height of a capital "H" equals the cap
    /// height. Supports several lines, alignment, extra letter spacing and line spacing.
    /// </summary>
    public static List<Polyline> RenderText(TextSpec spec)
    {
        var tf = new Typeface(new FontFamily(spec.Font), spec.Italic ? FontStyles.Italic : FontStyles.Normal,
            spec.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
        const double em = 100; // render big, scale later
        double capRatio = tf.TryGetGlyphTypeface(out var gt) ? gt.CapsHeight : 0.7;
        if (capRatio <= 0.05) capRatio = 0.7;
        double scale = spec.CapHeightMm / (capRatio * em);
        double extra = spec.LetterSpacingMm / scale; // letter spacing in em units
        FormattedText Ft(string s) => new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf, em, Brushes.Black, 1.0);

        var lines = spec.Text.Replace("\r\n", "\n").Split('\n');
        double lineHeight = Ft("Hg").Height * spec.LineSpacing;
        var perLine = new List<(GeometryGroup G, double W)>();
        foreach (var line in lines)
        {
            var grp = new GeometryGroup { FillRule = FillRule.Nonzero };
            double w;
            if (Math.Abs(extra) < 1e-9)
            {
                var ft = Ft(line);
                if (line.Length > 0) grp.Children.Add(ft.BuildGeometry(new Point(0, 0)));
                w = ft.WidthIncludingTrailingWhitespace;
            }
            else
            {
                double x = 0;
                var e = StringInfo.GetTextElementEnumerator(line);
                bool first = true;
                while (e.MoveNext())
                {
                    if (!first) x += extra;
                    first = false;
                    var ft = Ft(e.GetTextElement());
                    grp.Children.Add(ft.BuildGeometry(new Point(x, 0)));
                    x += ft.WidthIncludingTrailingWhitespace;
                }
                w = x;
            }
            perLine.Add((grp, w));
        }
        double maxW = perLine.Count == 0 ? 0 : perLine.Max(l => l.W);
        var all = new GeometryGroup();
        for (int i = 0; i < perLine.Count; i++)
        {
            var (grp, w) = perLine[i];
            if (grp.Children.Count == 0) continue;
            double dx = spec.Align switch { TextAlign.Center => (maxW - w) / 2, TextAlign.Right => maxW - w, _ => 0 };
            grp.Transform = new TranslateTransform(dx, i * lineHeight);
            all.Children.Add(grp);
        }
        var geom = all.GetFlattenedPathGeometry(0.05, ToleranceType.Absolute);
        var result = new List<Polyline>();
        foreach (var fig in geom.Figures)
        {
            var pl = new Polyline { Closed = true };
            pl.Points.Add(new CPt(fig.StartPoint.X * scale, -fig.StartPoint.Y * scale));
            foreach (var seg in fig.Segments)
            {
                switch (seg)
                {
                    case PolyLineSegment pls:
                        foreach (var p in pls.Points) pl.Points.Add(new CPt(p.X * scale, -p.Y * scale));
                        break;
                    case LineSegment ls:
                        pl.Points.Add(new CPt(ls.Point.X * scale, -ls.Point.Y * scale));
                        break;
                }
            }
            if (pl.Points.Count >= 3) result.Add(GeometryOps.Simplify(pl, 0.01));
        }
        return result;
    }
}
