using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LaserStudio.Core.Library;
using LaserStudio.Core.Project;
using LaserStudio.Core.Settings;
using LaserStudio.Core.Vector;
using Microsoft.Win32;

namespace LaserStudio.App;

/// <summary>One tile in the library grid.</summary>
public sealed record LibraryRow(AssetEntry Entry, ImageSource? Thumb, string ToolTip)
{
    public string Name => Entry.Name;
    public string Badge => Entry.IsBuiltIn ? "built-in" : Entry.Kind == AssetKind.ProjectTemplate ? "project" : Entry.Category;
}

/// <summary>Category filter entry (Value null = all categories, "" = files directly in the library folder).</summary>
public sealed record LibraryCategory(string Display, string? Value)
{
    public override string ToString() => Display;
}

/// <summary>
/// Graphics library: built-in graphics plus the user's library folder (sub-folders = categories). Graphics are inserted
/// into the design centred on the material (or the bed); .lsproj templates open as new, unsaved projects.
/// </summary>
public partial class MainWindow
{
    private AssetLibrary? _assets;
    private bool _libraryLoaded;
    private readonly Dictionary<string, ImageSource?> _thumbCache = new();
    private bool _refreshingLibrary;

    private AssetLibrary Assets
    {
        get
        {
            if (_assets is not null) return _assets;
            try { _assets = AssetLibrary.CreateDefault(_settings); }
            catch (Exception ex)
            {
                _logger.Write($"Library folder '{_settings.LibraryFolder}' unusable ({ex.Message}); using the default.");
                _assets = new AssetLibrary(AppPaths.LibraryDir);
            }
            return _assets;
        }
    }

    private void LibraryPane_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (LibraryPane.IsVisible && !_libraryLoaded) RefreshLibrary();
    }

    private void RefreshLibrary(string? selectId = null)
    {
        _libraryLoaded = true;
        _refreshingLibrary = true;
        try
        {
            var prevCat = (LibCategory.SelectedItem as LibraryCategory)?.Value;
            var cats = new List<LibraryCategory> { new("All categories", null) };
            IReadOnlyList<string> found;
            try { found = Assets.Categories(); }
            catch (Exception ex) { found = Array.Empty<string>(); LibInfo.Text = "Library folder not readable: " + ex.Message; }
            cats.AddRange(found.Select(c => new LibraryCategory(c.Length == 0 ? "My graphics" : c, c)));
            LibCategory.ItemsSource = cats;
            LibCategory.SelectedItem = cats.FirstOrDefault(c => c.Value == prevCat) ?? cats[0];
        }
        finally { _refreshingLibrary = false; }
        FillLibraryList(selectId);
    }

    private void FillLibraryList(string? selectId = null)
    {
        selectId ??= (LibList.SelectedItem as LibraryRow)?.Entry.Id;
        IReadOnlyList<AssetEntry> entries;
        try { entries = Assets.Search(LibSearch.Text); }
        catch (Exception ex) { entries = Array.Empty<AssetEntry>(); LibInfo.Text = "Library folder not readable: " + ex.Message; }
        if (LibCategory.SelectedItem is LibraryCategory { Value: { } cat })
            entries = entries.Where(e => string.Equals(e.Category, cat, StringComparison.OrdinalIgnoreCase)).ToList();
        var rows = entries.Select(e => new LibraryRow(e, Thumbnail(e),
            $"{e.Name}\n{(e.IsBuiltIn ? "Built-in (read-only)" : e.FileName)} · {e.Kind}" +
            (e.Tags.Count > 0 ? "\nTags: " + string.Join(", ", e.Tags) : "") +
            (e.Kind == AssetKind.ProjectTemplate ? "\nDouble-click opens it as a new project." : "\nDouble-click inserts it into the design."))).ToList();
        LibList.ItemsSource = rows;
        LibList.SelectedItem = rows.FirstOrDefault(r => r.Entry.Id == selectId);
        UpdateLibraryButtons();
    }

    private void UpdateLibraryButtons()
    {
        var row = LibList.SelectedItem as LibraryRow;
        bool job = _grbl.IsJobRunning;
        LibInsertButton.IsEnabled = row is not null && !job;
        LibInsertButton.Content = row?.Entry.Kind == AssetKind.ProjectTemplate ? "Open project" : "Insert";
        LibRemoveButton.IsEnabled = row is { Entry.IsBuiltIn: false };
        int n = (LibList.ItemsSource as IList<LibraryRow>)?.Count ?? 0;
        LibInfo.Text = row is null ? $"{n} graphic(s). Folder: {Assets.Root}" : $"{row.Entry.Name} – {(row.Entry.IsBuiltIn ? "built-in, read-only" : row.Entry.FilePath)}";
    }

    private void LibFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (_refreshingLibrary || !_libraryLoaded) return;
        FillLibraryList();
    }

    private void LibList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateLibraryButtons();

    private void LibList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Only a double-click on a row (not on a button inside it, the scrollbar or the empty area); select that row
        // first so the action applies to the row that was clicked.
        if (RowUnderDoubleClick(e.OriginalSource) is not { DataContext: LibraryRow row }) return;
        if (!ReferenceEquals(LibList.SelectedItem, row)) LibList.SelectedItem = row;
        LibInsert_Click(sender, e);
    }

    /// <summary>Inserts the selected graphic centred on the material (or the bed); a project template opens as a new project.</summary>
    private void LibInsert_Click(object sender, RoutedEventArgs e)
    {
        if (LibList.SelectedItem is not LibraryRow { Entry: var entry }) return;
        try
        {
            switch (entry.Kind)
            {
                case AssetKind.Svg:
                    if (DesignLocked()) return;
                    ImportSvgText(Assets.ReadSvgText(entry), entry.Name, null);
                    break;
                case AssetKind.Image:
                    if (DesignLocked()) return;
                    ImportImageBytes(Assets.ReadBytes(entry), entry.FileName, null);
                    break;
                case AssetKind.ProjectTemplate when entry.FilePath is { } path:
                    OpenProjectPath(path, asTemplate: true);
                    break;
            }
        }
        catch (Exception ex) { Warn($"Could not use \"{entry.Name}\":\n{ex.Message}", "Library"); }
    }

    private void LibImport_Click(object sender, RoutedEventArgs e)
    {
        var exts = string.Join(";", AssetLibrary.SupportedExtensions.Select(x => "*" + x));
        var dlg = new OpenFileDialog { Filter = $"Graphics and project templates|{exts}|All files|*.*", Multiselect = true };
        if (dlg.ShowDialog(this) != true) return;
        string defCat = LibCategory.SelectedItem is LibraryCategory { Value: { } v } && v != BuiltInGraphics.Category ? v : "";
        var ask = new Dialogs.InputDialog("Import into library", $"{dlg.FileNames.Length} file(s) will be copied into the library folder.",
            "Name prefix (optional)", "", "Category (folder, optional)", defCat, allowEmptyFirst: true) { Owner = this };
        if (ask.ShowDialog() != true) return;
        string? category = ask.SecondValue.Length == 0 ? null : ask.SecondValue;
        if (string.Equals(category, BuiltInGraphics.Category, StringComparison.OrdinalIgnoreCase)) category = null;
        string prefix = ask.Value;
        var errors = new List<string>();
        string? last = null;
        foreach (var f in dlg.FileNames)
        {
            try
            {
                string name = (prefix.Length > 0 ? prefix + " " : "") + Path.GetFileNameWithoutExtension(f);
                last = Assets.Add(f, name, category).Id;
            }
            catch (Exception ex) { errors.Add($"{Path.GetFileName(f)}: {ex.Message}"); }
        }
        RefreshLibrary(last);
        if (errors.Count > 0) Warn("Some files were not imported:\n\n" + string.Join("\n", errors.Take(15)), "Library import");
    }

    /// <summary>Stores the selected design object in the library (original SVG / image when known, otherwise generated).</summary>
    private void LibAddSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_sel is null) { Warn("Select an object on the work area first."); return; }
        string defCat = LibCategory.SelectedItem is LibraryCategory { Value: { } v } && v != BuiltInGraphics.Category ? v : "";
        var ask = new Dialogs.InputDialog("Add to library", "Stores this object's artwork in your graphics library.",
            "Name", Path.GetFileNameWithoutExtension(_sel.Name), "Category (folder, optional)", defCat) { Owner = this };
        if (ask.ShowDialog() != true) return;
        string? category = ask.SecondValue.Length == 0 || string.Equals(ask.SecondValue, BuiltInGraphics.Category, StringComparison.OrdinalIgnoreCase) ? null : ask.SecondValue;
        try
        {
            AssetEntry added;
            switch (_sel)
            {
                case VectorItem vec:
                    {
                        string svg = vec.SourceSvg ?? PolylinesToSvg(vec);
                        added = Assets.Add(Encoding.UTF8.GetBytes(svg), "graphic.svg", ask.Value, category);
                        break;
                    }
                case ImageItem img:
                    {
                        var ext = Path.GetExtension(img.SourceFileName ?? "").ToLowerInvariant();
                        bool keep = img.SourceBytes is { Length: > 0 } && ext is ".png" or ".jpg" or ".jpeg" or ".bmp";
                        added = keep
                            ? Assets.Add(img.SourceBytes!, "image" + ext, ask.Value, category)
                            : Assets.Add(WpfImageCodec.Instance.EncodePng(img.Source), "image.png", ask.Value, category);
                        break;
                    }
                default: return;
            }
            RefreshLibrary(added.Id);
            JobInfoText.Text = $"\"{added.Name}\" added to the library.";
        }
        catch (Exception ex) { Warn("Could not add to the library:\n" + ex.Message, "Library"); }
    }

    private void LibRemove_Click(object sender, RoutedEventArgs e)
    {
        if (LibList.SelectedItem is not LibraryRow { Entry: var entry }) return;
        if (entry.IsBuiltIn) { Warn("Built-in graphics are read-only."); return; }
        if (!Confirm($"Remove \"{entry.Name}\" from the library?\n\nThe file is moved to the library's .trash folder.", "Remove from library")) return;
        try
        {
            Assets.Remove(entry);
            _thumbCache.Remove(ThumbKey(entry));
            RefreshLibrary();
        }
        catch (Exception ex) { Warn("Could not remove it:\n" + ex.Message, "Library"); }
    }

    private void LibOpenFolder_Click(object sender, RoutedEventArgs e) =>
        TryFileOp(() =>
        {
            var dir = Directory.CreateDirectory(Assets.Root).FullName;
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }, "Opening the library folder");

    private void LibRefresh_Click(object sender, RoutedEventArgs e)
    {
        _thumbCache.Clear();
        RefreshLibrary();
    }

    // ───────────── thumbnails ─────────────

    private static string ThumbKey(AssetEntry e) => $"{e.Id}|{e.Modified.Ticks}|{e.SizeBytes}";

    private ImageSource? Thumbnail(AssetEntry e)
    {
        var key = ThumbKey(e);
        if (_thumbCache.TryGetValue(key, out var cached)) return cached;
        ImageSource? img = null;
        try
        {
            img = e.Kind switch
            {
                AssetKind.Svg => SvgThumbnail(Assets.ReadSvgText(e)),
                AssetKind.Image => BitmapThumbnail(Assets.ReadBytes(e)),
                _ => ProjectGlyph,
            };
        }
        catch { img = null; } // a broken file never breaks the library view
        _thumbCache[key] = img;
        return img;
    }

    private static readonly Pen ThumbPen = CreateThumbPen();
    private static Pen CreateThumbPen() { var p = new Pen(new SolidColorBrush(Color.FromRgb(0x1F, 0x29, 0x37)), 1); p.Freeze(); return p; }

    /// <summary>Renders SVG artwork (as parsed for engraving) into a frozen drawing.</summary>
    private static ImageSource? SvgThumbnail(string svg)
    {
        var r = SvgImporter.Parse(svg);
        return PolylineThumbnail(r.Polylines);
    }

    internal static ImageSource? PolylineThumbnail(IReadOnlyList<Polyline> polys)
    {
        if (polys.Count == 0) return null;
        var b = GeometryOps.Bounds(polys);
        double span = Math.Max(Math.Max(b.Width, b.Height), 1e-6);
        var g = new StreamGeometry { FillRule = FillRule.EvenOdd };
        int points = 0;
        using (var ctx = g.Open())
            foreach (var p in polys)
            {
                if (p.Points.Count < 2) continue;
                // Y up (mm) → Y down (screen).
                ctx.BeginFigure(new Point(p.Points[0].X, -p.Points[0].Y), p.Closed, p.Closed);
                for (int i = 1; i < p.Points.Count && points < 200_000; i++, points++) ctx.LineTo(new Point(p.Points[i].X, -p.Points[i].Y), true, false);
            }
        g.Freeze();
        var pen = new Pen(ThumbPen.Brush, span / 70);
        pen.Freeze();
        var fill = new SolidColorBrush(Color.FromArgb(0x40, 0x1F, 0x29, 0x37));
        fill.Freeze();
        var d = new DrawingImage(new GeometryDrawing(fill, pen, g));
        d.Freeze();
        return d;
    }

    private static ImageSource BitmapThumbnail(byte[] bytes)
    {
        var bmp = new BitmapImage();
        using var ms = new MemoryStream(bytes, writable: false);
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.DecodePixelWidth = 128;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static readonly ImageSource ProjectGlyph = CreateProjectGlyph();

    private static ImageSource CreateProjectGlyph()
    {
        var page = Geometry.Parse("M10,4 L44,4 L56,16 L56,60 L10,60 Z M44,4 L44,16 L56,16");
        var lines = Geometry.Parse("M18,28 L48,28 M18,36 L48,36 M18,44 L38,44");
        var grp = new DrawingGroup();
        grp.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB)), new Pen(new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)), 2), page));
        grp.Children.Add(new GeometryDrawing(null, new Pen(new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80)), 2), lines));
        var d = new DrawingImage(grp);
        d.Freeze();
        return d;
    }

    /// <summary>Exports a vector item's artwork (fitted to its size, mirrored as set, unrotated) as an SVG in mm.</summary>
    private static string PolylinesToSvg(VectorItem v)
    {
        var inv = CultureInfo.InvariantCulture;
        double w = Math.Max(v.Width, 0.01), h = Math.Max(v.Height, 0.01);
        // Same placement as the canvas and the job (a parametric shape maps its own box, not its outline's bounds).
        var placed = v.Placed().Select(p => p.Transform(q => new Core.Gcode.Pt(q.X - v.X, q.Y - v.Y))).ToList();
        var sb = new StringBuilder();
        sb.Append(string.Create(inv, $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{w:0.###}mm\" height=\"{h:0.###}mm\" viewBox=\"0 0 {w:0.###} {h:0.###}\">\n"));
        sb.Append("<path fill=\"none\" stroke=\"black\" stroke-width=\"0.1\" d=\"");
        foreach (var p in placed)
        {
            if (p.Points.Count < 2) continue;
            for (int i = 0; i < p.Points.Count; i++)
            {
                var q = p.Points[i];
                sb.Append(string.Create(inv, $"{(i == 0 ? "M" : "L")}{q.X:0.####} {h - q.Y:0.####} "));
            }
            if (p.Closed) sb.Append("Z ");
        }
        sb.Append("\"/>\n</svg>\n");
        return sb.ToString();
    }
}
