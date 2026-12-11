using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LaserStudio.Core.Gcode;
using LaserStudio.Core.Imaging;
using LaserStudio.Core.Profiles;
using LaserStudio.Core.Project;
using LaserStudio.Core.Vector;
using Microsoft.Win32;

namespace LaserStudio.App;

public partial class MainWindow
{
    private DesignItem? _sel;
    private bool _loadingItem;
    private readonly ConditionalWeakTable<DesignItem, PreviewCache> _previews = new();
    private List<string>? _importedGcode;
    private string? _importedGcodeName;

    private sealed class PreviewCache
    {
        public string Key = "";
        public ImageSource? Image;
    }

    private void InitDesignPanel()
    {
        ImgMode.ItemsSource = Enum.GetValues<ImageMode>();
        OvOperation.ItemsSource = Enum.GetValues<Operation>();
        _items.CollectionChanged += (_, _) => { Workspace.SetItems(_items.ToList(), _sel); InvalidateJob(); };
    }

    // ───────────── import ─────────────

    /// <summary>Files the design accepts as images (drag &amp; drop, import, library).</summary>
    internal static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff" };
    /// <summary>Largest image file read (bigger files are almost certainly not meant for a 55 mm bed).</summary>
    private const long MaxImageFileBytes = 50L * 1024 * 1024;
    /// <summary>Originals up to this size are kept on the item so project files can embed them losslessly.</summary>
    private const long MaxEmbeddedOriginalBytes = 20L * 1024 * 1024;

    private void ImportImage_Click(object sender, RoutedEventArgs e)
    {
        if (DesignLocked()) return;
        var dlg = new OpenFileDialog { Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff|All files|*.*" };
        if (dlg.ShowDialog(this) != true) return;
        ImportImageFile(dlg.FileName, null);
    }

    /// <summary>Loads an image file as a new item (centred on <paramref name="center"/> when given). Errors are shown, never thrown.</summary>
    private bool ImportImageFile(string path, Pt? center)
    {
        try
        {
            if (new FileInfo(path).Length > MaxImageFileBytes) { Warn($"\"{Path.GetFileName(path)}\" is larger than 50 MB."); return false; }
            return ImportImageBytes(File.ReadAllBytes(path), Path.GetFileName(path), center);
        }
        catch (Exception ex) { Warn("Could not load the image:\n" + ex.Message); return false; }
    }

    private bool ImportImageBytes(byte[] bytes, string fileName, Pt? center)
    {
        if (DesignLocked()) return false;
        try
        {
            var gray = WpfImageCodec.Instance.Decode(bytes);
            var item = new ImageItem
            {
                Name = fileName, Source = gray,
                SourceBytes = bytes.LongLength <= MaxEmbeddedOriginalBytes ? bytes : null, SourceFileName = fileName,
            };
            double maxW = Machine.TravelX - 4, maxH = Machine.TravelY - 4;
            double aspect = item.NativeAspect;
            item.Width = Math.Min(40, maxW);
            if (_material is { } m) item.Width = Math.Min(item.Width, Math.Max(5, m.Width - 2 * m.EdgeMarginMm - 2));
            item.Height = item.Width / aspect;
            if (item.Height > maxH) { item.Height = maxH; item.Width = item.Height * aspect; }
            item.Profile = DefaultProfileFor(Operation.Image);
            item.Adjust = new ImageAdjustments();
            AddItem(item, center);
            return true;
        }
        catch (Exception ex) { Warn("Could not load the image:\n" + ex.Message); return false; }
    }

    private void ImportSvg_Click(object sender, RoutedEventArgs e)
    {
        if (DesignLocked()) return;
        var dlg = new OpenFileDialog { Filter = "SVG|*.svg|All files|*.*" };
        if (dlg.ShowDialog(this) != true) return;
        ImportSvgFile(dlg.FileName, null);
    }

    private bool ImportSvgFile(string path, Pt? center)
    {
        try
        {
            if (new FileInfo(path).Length > 32L * 1024 * 1024) { Warn($"\"{Path.GetFileName(path)}\" is larger than 32 MB."); return false; }
            return ImportSvgText(File.ReadAllText(path), Path.GetFileName(path), center);
        }
        catch (Exception ex) { Warn("Could not read the SVG:\n" + ex.Message); return false; }
    }

    /// <summary>Parses SVG text into a new vector item (keeps the original text for project files).</summary>
    private bool ImportSvgText(string svg, string name, Pt? center)
    {
        if (DesignLocked()) return false;
        try
        {
            var r = SvgImporter.Parse(svg);
            if (r.Polylines.Count == 0) { Warn("No shapes found.\n" + string.Join("\n", r.Warnings)); return false; }
            var b = GeometryOps.Bounds(r.Polylines);
            var item = new VectorItem { Name = name, Paths = r.Polylines, SourceSvg = svg };
            item.Width = b.Width; item.Height = b.Height;
            double maxW = Machine.TravelX - 4, maxH = Machine.TravelY - 4;
            if (item.Width > maxW || item.Height > maxH || item.Width < 1)
            {
                double s = Math.Min(maxW / Math.Max(b.Width, 1e-6), maxH / Math.Max(b.Height, 1e-6));
                s = Math.Min(s, 40 / Math.Max(b.Width, b.Height));
                item.Width = b.Width * s; item.Height = b.Height * s;
            }
            item.Width = Math.Max(item.Width, 0.01); item.Height = Math.Max(item.Height, 0.01);
            bool allClosed = r.Polylines.All(p => p.Closed);
            item.Profile = DefaultProfileFor(allClosed ? Operation.Fill : Operation.Line);
            AddItem(item, center);
            if (r.Warnings.Count > 0) Warn(string.Join("\n", r.Warnings.Distinct()), "SVG import notes");
            return true;
        }
        catch (Exception ex) { Warn("Could not read the SVG:\n" + ex.Message); return false; }
    }

    private void AddText_Click(object sender, RoutedEventArgs e)
    {
        if (DesignLocked()) return;
        var dlg = new Dialogs.TextDialog(null, null, Machine.TravelX) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Result is not { Count: > 0 } paths || dlg.Spec is null) return;
        var item = new VectorItem
        {
            Name = dlg.Spec.DisplayName, Paths = paths, Width = dlg.NaturalWidth, Height = dlg.NaturalHeight,
            TextSpecJson = dlg.Spec.ToJson(), LockAspect = true,
        };
        FitToBed(item);
        item.Profile = DefaultProfileFor(dlg.Filled ? Operation.Fill : Operation.Line);
        AddItem(item);
    }

    /// <summary>Scales an item down (keeping its aspect) so it fits on the bed with a small margin.</summary>
    private void FitToBed(DesignItem item)
    {
        double s = Math.Min(1, Math.Min((Machine.TravelX - 4) / Math.Max(item.Width, 1e-9), (Machine.TravelY - 4) / Math.Max(item.Height, 1e-9)));
        if (s < 1) { item.Width *= s; item.Height *= s; }
    }

    /// <summary>Text spec of an item, or null when it is not an editable text.</summary>
    private static TextSpec? TextSpecOf(DesignItem? it) => it is VectorItem v ? TextSpec.FromJson(v.TextSpecJson) : null;

    /// <summary>
    /// Re-opens the text editor. Keeps id, profile, flags, rotation and the centre; the cap height shown is the one the
    /// text has on the bed now (after any resizing).
    /// </summary>
    private void EditText(VectorItem v, TextSpec spec)
    {
        if (v.Locked) { Warn($"\"{v.Name}\" is locked. Unlock it first to edit the text."); return; }
        var nb = GeometryOps.Bounds(v.Paths);
        double natH = nb.MaxY - nb.MinY;
        double effCap = natH > 1e-9 ? spec.CapHeightMm * v.Height / natH : spec.CapHeightMm;
        spec.Filled = v.Profile.Operation == Operation.Fill;
        var dlg = new Dialogs.TextDialog(spec, Math.Round(effCap, 2), Machine.TravelX) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Result is not { Count: > 0 } paths || dlg.Spec is null) return;
        if (DesignLocked() || !_items.Contains(v)) return;
        var c = v.Center;
        var edited = new VectorItem
        {
            Id = v.Id, Name = dlg.Spec.DisplayName, Paths = paths, TextSpecJson = dlg.Spec.ToJson(),
            Width = dlg.NaturalWidth, Height = dlg.NaturalHeight, RotationDeg = v.RotationDeg,
            LockAspect = v.LockAspect, MirrorX = v.MirrorX, MirrorY = v.MirrorY, Enabled = v.Enabled, Locked = v.Locked,
            Profile = v.Profile.Clone(),
        };
        FitToBed(edited);
        edited.X = Math.Round(c.X - edited.Width / 2, 3);
        edited.Y = Math.Round(c.Y - edited.Height / 2, 3);
        if (edited.Profile.Operation != Operation.Image) edited.Profile.Operation = dlg.Filled ? Operation.Fill : Operation.Line;
        ReplaceItem(v, edited);
    }

    private void AddShape_Click(object sender, RoutedEventArgs e)
    {
        if (DesignLocked()) return;
        var dlg = new Dialogs.ShapeDialog(null, 0, false, editing: false) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Result is null || dlg.Spec is null) return;
        var item = new VectorItem
        {
            Name = dlg.ShapeName, Paths = dlg.Result, Shape = dlg.Spec, Width = dlg.WidthMm, Height = dlg.HeightMm,
            LockAspect = true, RotationDeg = dlg.RotationDeg,
        };
        item.Profile = DefaultProfileFor(dlg.Filled ? Operation.Fill : Operation.Line);
        AddItem(item);
    }

    private void EditItem_Click(object sender, RoutedEventArgs e) => EditItem(_sel);

    /// <summary>
    /// Re-opens the editor of a parametric shape. The edited shape keeps id, profile, flags and its centre; only the
    /// geometry, size and rotation change. Other items have no editor (their placement is edited in the panel).
    /// </summary>
    private void EditItem(DesignItem? it)
    {
        if (it is null || DesignLocked()) return;
        if (it is VectorItem tv && TextSpecOf(tv) is { } ts) { EditText(tv, ts); return; }
        if (it is not VectorItem { Shape: { } spec } v)
        {
            JobInfoText.Text = $"\"{it.Name}\" has no editor – change size, position and rotation in the Object tab or with the handles on the canvas.";
            return;
        }
        if (it.Locked) { Warn($"\"{it.Name}\" is locked. Unlock it first to edit the shape."); return; }
        var dlg = new Dialogs.ShapeDialog(spec, v.RotationDeg, v.Profile.Operation == Operation.Fill, editing: true) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Result is null || dlg.Spec is null) return;
        if (DesignLocked() || !_items.Contains(v)) return;
        var c = v.Center;
        var edited = new VectorItem
        {
            Id = v.Id, Name = dlg.ShapeName, Paths = dlg.Result, Shape = dlg.Spec,
            Width = dlg.WidthMm, Height = dlg.HeightMm, RotationDeg = dlg.RotationDeg,
            X = Math.Round(c.X - dlg.WidthMm / 2, 3), Y = Math.Round(c.Y - dlg.HeightMm / 2, 3),
            LockAspect = v.LockAspect, MirrorX = v.MirrorX, MirrorY = v.MirrorY, Enabled = v.Enabled, Locked = v.Locked,
            Profile = v.Profile.Clone(),
        };
        if (edited.Profile.Operation != Operation.Image) edited.Profile.Operation = dlg.Filled ? Operation.Fill : Operation.Line;
        ReplaceItem(v, edited);
    }

    /// <summary>Swaps an item in the design list (keeps its position in the list and selects the new one).</summary>
    private void ReplaceItem(DesignItem old, DesignItem replacement)
    {
        int idx = _items.IndexOf(old);
        if (idx < 0) return;
        _items[idx] = replacement;
        ItemList.SelectedItem = replacement;
    }

    /// <summary>
    /// Parametric shapes are regenerated at their new size so radii, chamfers and stroke geometry stay exact instead of
    /// being stretched. Lines keep their geometry (their box is the line's bounding box).
    /// </summary>
    private static void RegenerateShapeIfResized(DesignItem it)
    {
        if (it is not VectorItem { Shape: { Kind: not ShapeKind.Line } spec } v) return;
        if (Math.Abs(spec.Width - v.Width) < 1e-9 && Math.Abs(spec.Height - v.Height) < 1e-9) return;
        var s = spec.Clone();
        s.Width = v.Width;
        s.Height = v.Height;
        var paths = ShapeFactory.Build(s);
        if (paths.Count == 0) return; // keep the old geometry (stretched) rather than an empty item
        v.Shape = s;
        v.Paths.Clear();
        v.Paths.AddRange(paths);
        v.Name = Dialogs.ShapeDialog.DescribeShape(s);
    }

    private void ImportGcode_Click(object sender, RoutedEventArgs e)
    {
        if (DesignLocked()) return;
        var dlg = new OpenFileDialog { Filter = "G-code|*.nc;*.gcode;*.gc;*.ngc;*.tap;*.txt|All files|*.*" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var lines = File.ReadAllLines(dlg.FileName).ToList();
            if (lines.Count > 2_000_000) { Warn("File too large."); return; }
            _items.Clear();
            _importedGcode = lines;
            _importedGcodeName = Path.GetFileName(dlg.FileName);
            ResetHistory();
            JobInfoText.Text = $"G-code file loaded: {_importedGcodeName} ({lines.Count} lines). Design objects are disabled while a G-code file is loaded.";
            InvalidateJob();
            Preview_Click(this, new RoutedEventArgs());
        }
        catch (Exception ex) { Warn("Could not read the file:\n" + ex.Message); }
    }

    /// <summary>True (with a hint) while a job runs: the design must not change under a streaming job (#23).</summary>
    private bool DesignLocked()
    {
        if (!_grbl.IsJobRunning) return false;
        JobInfoText.Text = "The design is locked while a job is running.";
        return true;
    }

    private void AddItem(DesignItem item, Pt? center = null)
    {
        if (DesignLocked()) return;
        if (_importedGcode is not null)
        {
            _importedGcode = null;
            _importedGcodeName = null;
        }
        item.X = Math.Round((Machine.TravelX - item.Width) / 2, 1);
        item.Y = Math.Round((Machine.TravelY - item.Height) / 2, 1);
        if (_settings.StartFrom == Core.Settings.StartFrom.CurrentPosition) { item.X = 0; item.Y = 0; }
        // New designs land in the middle of the material when one is placed.
        // The material is in machine (bed) coordinates, the item in work coordinates.
        if (_material is { } m) { var mc = MachineToWork(MaterialCenter(m)); item.X = Math.Round(mc.X - item.Width / 2, 2); item.Y = Math.Round(mc.Y - item.Height / 2, 2); }
        if (center is { } c) { item.X = Math.Round(c.X - item.Width / 2, 2); item.Y = Math.Round(c.Y - item.Height / 2, 2); }
        _items.Add(item);
        ItemList.SelectedItem = item;
    }

    private MaterialProfile DefaultProfileFor(Operation op)
    {
        var p = _library.ForModule(ActiveModule.Id).FirstOrDefault(x => x.Operation == op)
                ?? _library.ForModule(ActiveModule.Id).FirstOrDefault()
                ?? new MaterialProfile { Name = "Unnamed", ModuleId = ActiveModule.Id, Operation = op };
        var c = p.Clone();
        c.Operation = op;
        return c;
    }

    private void RemoveItem_Click(object sender, RoutedEventArgs e)
    {
        if (DesignLocked()) return;
        if (_importedGcode is not null && _items.Count == 0)
        {
            _importedGcode = null;
            JobInfoText.Text = "G-code file removed.";
            InvalidateJob();
            return;
        }
        if (_sel is null) return;
        if (_sel.Locked && !Confirm($"\"{_sel.Name}\" is locked. Remove it anyway?", "Remove locked object")) return;
        _items.Remove(_sel);
    }

    // ───────────── lock / include in job ─────────────

    /// <summary>True when the selected item may be edited (exists, not locked, no job running).</summary>
    [System.Diagnostics.CodeAnalysis.MemberNotNullWhen(true, nameof(_sel))]
    private bool SelEditable => _sel is not null && !_sel.Locked && !_grbl.IsJobRunning;

    /// <summary>The item list has no change notification: refresh its rows after a flag or name change.</summary>
    private void RefreshItemList()
    {
        var sel = ItemList.SelectedItem;
        ItemList.Items.Refresh();
        if (sel is not null && !ReferenceEquals(ItemList.SelectedItem, sel)) ItemList.SelectedItem = sel;
    }

    private void SetItemLocked(DesignItem it, bool locked)
    {
        if (it.Locked == locked) return;
        it.Locked = locked;
        RefreshItemList();
        if (ReferenceEquals(it, _sel)) ShowItem(it);
        Workspace.SetItems(_items.ToList(), _sel);
        OnDesignChanged();
    }

    private void SetItemEnabled(DesignItem it, bool enabled)
    {
        if (it.Enabled == enabled) return;
        if (DesignLocked()) { RefreshItemList(); return; }
        it.Enabled = enabled;
        RefreshItemList();
        if (ReferenceEquals(it, _sel)) ShowItem(it);
        Workspace.SetItems(_items.ToList(), _sel);
        InvalidateJob();
        OnDesignChanged();
    }

    private void ItemLocked_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingItem || _sel is null) return;
        SetItemLocked(_sel, ItemLockedCheck.IsChecked == true);
    }

    private void ItemEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingItem || _sel is null) return;
        SetItemEnabled(_sel, ItemEnabledCheck.IsChecked == true);
    }

    private void ListLock_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DesignItem it) SetItemLocked(it, !it.Locked);
        e.Handled = true;
    }

    private void ListInclude_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DesignItem it) SetItemEnabled(it, !it.Enabled);
        e.Handled = true;
    }

    // ───────────── selection & properties ─────────────

    private void ItemList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var prev = _sel;
        _sel = ItemList.SelectedItem as DesignItem;
        Workspace.SetItems(_items.ToList(), _sel);
        ShowItem(_sel);
        // Selecting another object brings its properties to the front (not on undo/redo, which restore the selection).
        if (_sel is not null && !ReferenceEquals(prev, _sel) && !_restoring) RightTabs.SelectedItem = ObjectTab;
    }

    private void ItemList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Only a double-click on a row itself opens the editor for THAT row – not one on the row's lock button or
        // include checkbox (each click already toggled it), the scrollbar or the empty area.
        if (RowUnderDoubleClick(e.OriginalSource) is { DataContext: DesignItem it }) EditItem(it);
    }

    /// <summary>
    /// The list row a double-click landed on, or null when it landed on a button/checkbox inside the row or outside
    /// any row (scrollbar, empty area).
    /// </summary>
    internal static ListBoxItem? RowUnderDoubleClick(object? originalSource)
    {
        for (var d = originalSource as DependencyObject; d is not null; d = ParentOf(d))
        {
            if (d is System.Windows.Controls.Primitives.ButtonBase) return null;
            if (d is System.Windows.Controls.Primitives.ScrollBar) return null;
            if (d is ListBoxItem row) return row;
        }
        return null;
    }

    private static DependencyObject? ParentOf(DependencyObject d) =>
        d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
            ? System.Windows.Media.VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d)
            : LogicalTreeHelper.GetParent(d);

    private void ShowItem(DesignItem? it)
    {
        _loadingItem = true;
        try
        {
            ItemPanel.IsEnabled = it is not null && !_grbl.IsJobRunning;
            ItemPanel.Visibility = it is null ? Visibility.Collapsed : Visibility.Visible;
            ObjectTitle.Text = it?.Name ?? "No object selected";
            ObjectSubtitle.Text = it is null
                ? "Click an object on the canvas or in the DESIGN list to edit its size, position, rotation, profile and image settings here."
                : ObjectKind(it) + (_grbl.IsJobRunning ? " · locked while the job runs" : "");
            if (it is null) { ImagePanel.Visibility = Visibility.Collapsed; return; }
            ItemX.Text = F(it.X); ItemY.Text = F(it.Y);
            ItemW.Text = F(it.Width); ItemH.Text = F(it.Height);
            ItemRot.Text = F(GeometryOps.NormalizeDeg(it.RotationDeg), "0.###");
            ItemLockedCheck.IsChecked = it.Locked;
            ItemEnabledCheck.IsChecked = it.Enabled;
            ItemEditPanel.IsEnabled = !it.Locked;
            ItemLockedHint.Visibility = it.Locked ? Visibility.Visible : Visibility.Collapsed;
            ItemLock.IsChecked = it.LockAspect;
            ItemMirrorX.IsChecked = it.MirrorX; ItemMirrorY.IsChecked = it.MirrorY;
            bool isText = TextSpecOf(it) is not null;
            EditShapeButton.Visibility = it is VectorItem { Shape: not null } || isText ? Visibility.Visible : Visibility.Collapsed;
            EditShapeButton.Content = isText ? "✎ Edit text…" : "✎ Edit shape…";
            EditShapeButton.ToolTip = isText ? "Change text, font, size, style, alignment and spacing" : "Re-open the shape editor (exact size, corners, rotation)";
            RefreshItemProfileCombo(it);
            OvSpeed.Text = F(it.Profile.SpeedMmMin, "0");
            OvPower.Text = F(it.Profile.PowerMaxPercent, "0.#");
            OvPasses.Text = it.Profile.Passes.ToString(Inv);
            OvOperation.ItemsSource = it is ImageItem ? new[] { Operation.Image } : new[] { Operation.Line, Operation.Fill };
            OvOperation.SelectedItem = it.Profile.Operation;
            UpdateProfileInfo(it);
            if (it is ImageItem img)
            {
                ImagePanel.Visibility = Visibility.Visible;
                ImgMode.SelectedItem = img.Profile.ImageMode;
                ImgBright.Value = img.Adjust.Brightness;
                ImgContrast.Value = img.Adjust.Contrast;
                ImgGamma.Value = img.Adjust.Gamma;
                ImgThresh.Value = img.Adjust.Threshold;
                ImgInvert.IsChecked = img.Adjust.Invert;
                UpdateImgLabels(img);
            }
            else ImagePanel.Visibility = Visibility.Collapsed;
        }
        finally { _loadingItem = false; }
    }

    private static string ObjectKind(DesignItem it) => it switch
    {
        ImageItem img => $"Image · {img.Source.Width} × {img.Source.Height} px",
        VectorItem { Shape: not null } => "Shape (editable)",
        VectorItem v when TextSpecOf(v) is not null => "Text (editable)",
        VectorItem { SourceSvg: not null } => "SVG graphic",
        _ => "Vector graphic",
    };

    private void RefreshItemProfileCombo(DesignItem it)
    {
        var compatible = _library.ForModule(ActiveModule.Id)
            .Where(p => it is ImageItem ? p.Operation == Operation.Image : p.Operation != Operation.Image)
            .ToList();
        ItemProfileCombo.ItemsSource = compatible;
        ItemProfileCombo.SelectedItem = compatible.FirstOrDefault(p => p.Id == it.Profile.Id);
    }

    private void UpdateProfileInfo(DesignItem it)
    {
        var p = it.Profile;
        var lib = _library.Profiles.FirstOrDefault(x => x.Id == p.Id);
        bool modified = lib is not null && (lib.SpeedMmMin != p.SpeedMmMin || lib.PowerMaxPercent != p.PowerMaxPercent || lib.Passes != p.Passes || lib.Operation != p.Operation);
        string module = _library.Module(p.ModuleId)?.Name ?? "?";
        ItemProfileInfo.Text = $"{p.Material} · {module}\n{p.Operation} · {F(p.SpeedMmMin, "0")} mm/min · {F(p.PowerMinPercent, "0")}–{F(p.PowerMaxPercent, "0")} % · " +
                               $"{p.Passes}× · {F(p.LineIntervalMm, "0.###")} mm ({F(p.Dpi, "0")} DPI)" +
                               (modified ? "\n(modified for this object)" : "") +
                               (p.Tested ? "" : "\n⚠ untested starting point – run a test grid first");
        bool metalWarn = false;
        if (it is ImageItem img)
            foreach (var adv in ImageMaterialAdvice.Check(p, img.Adjust.Invert, _material?.Kind))
            {
                ItemProfileInfo.Text += (adv.IsWarning ? "\n⚠ " : "\nⓘ ") + adv.Text;
                metalWarn |= adv.IsWarning;
            }
        ItemProfileInfo.Foreground = p.ModuleId != ActiveModule.Id || metalWarn ? Brushes.OrangeRed : (Brush)FindResource("Muted");
        if (p.ModuleId != ActiveModule.Id) ItemProfileInfo.Text += "\n✖ profile belongs to a different laser module!";
    }

    private void ItemField_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingItem || !SelEditable) return;
        double ox = _sel.X, oy = _sel.Y;
        if (TryNum(ItemX, out var x) && double.IsFinite(x)) _sel.X = Math.Round(x, 2);
        if (TryNum(ItemY, out var y) && double.IsFinite(y)) _sel.Y = Math.Round(y, 2);
        if (_sel.X == ox && _sel.Y == oy) { ItemX.Text = F(ox); ItemY.Text = F(oy); return; } // focus left without a change
        AfterItemEdit();
    }

    private void ItemSize_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingItem || !SelEditable) return;
        bool wChanged = sender == ItemW;
        if (!TryNum(wChanged ? ItemW : ItemH, out var v) || v < 0.5 || v > 500) { ShowItem(_sel); return; }
        if (Math.Abs(v - (wChanged ? _sel.Width : _sel.Height)) < 1e-9) return; // focus left without a change
        double aspect = _sel.LockAspect ? _sel.Width / Math.Max(_sel.Height, 1e-9) : 0;
        if (wChanged) { _sel.Width = v; if (aspect > 0) _sel.Height = v / aspect; }
        else { _sel.Height = v; if (aspect > 0) _sel.Width = v * aspect; }
        AfterItemEdit();
    }

    private void ItemFlags_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingItem || !SelEditable) return;
        _sel.LockAspect = ItemLock.IsChecked == true;
        _sel.MirrorX = ItemMirrorX.IsChecked == true;
        _sel.MirrorY = ItemMirrorY.IsChecked == true;
        AfterItemEdit();
    }

    private void CenterItem_Click(object sender, RoutedEventArgs e)
    {
        if (_sel is null || DesignLocked() || _sel.Locked) return;
        var off = CurrentWorkOffset();
        _sel.X = Math.Round((Machine.TravelX - _sel.Width) / 2 - off.X, 2);
        _sel.Y = Math.Round((Machine.TravelY - _sel.Height) / 2 - off.Y, 2);
        AfterItemEdit();
    }

    /// <summary>Restores the object's own proportions (undoes stretching), keeping its width and centre.</summary>
    private void OriginalAspect_Click(object sender, RoutedEventArgs e)
    {
        if (!SelEditable) return;
        double a = _sel.NativeAspect;
        if (!double.IsFinite(a) || a <= 0) return;
        var c = _sel.Center;
        _sel.Height = Math.Round(_sel.Width / a, 2);
        _sel.X = Math.Round(c.X - _sel.Width / 2, 2);
        _sel.Y = Math.Round(c.Y - _sel.Height / 2, 2);
        AfterItemEdit();
    }

    private void FitItem_Click(object sender, RoutedEventArgs e)
    {
        if (_sel is null || DesignLocked() || _sel.Locked) return;
        // Leave room for raster overscan on both sides.
        double margin = _sel is ImageItem ? Math.Min(3, RasterGenerator.AutoOverscan(_sel.Profile.SpeedMmMin, Machine)) + 0.5 : 1;
        double maxW = Machine.TravelX - 2 * margin, maxH = Machine.TravelY - 2;
        double aspect = _sel.Width / Math.Max(_sel.Height, 1e-9);
        // Fit the ROTATED footprint: scale a unit box of the same aspect so its rotated bounds fill the area.
        var rb = GeometryOps.RotatedBounds(new Core.Vector.Rect(0, 0, aspect, 1), _sel.RotationDeg);
        double k = Math.Min(maxW / Math.Max(rb.Width, 1e-9), maxH / Math.Max(rb.Height, 1e-9));
        _sel.Width = Math.Round(aspect * k, 2); _sel.Height = Math.Round(k, 2);
        CenterItem_Click(sender, e);
    }

    private void RotateItem_Click(object sender, RoutedEventArgs e)
    {
        if (!SelEditable || DesignLocked()) return;
        double delta = sender is FrameworkElement { Tag: string t } && double.TryParse(t, System.Globalization.NumberStyles.Float, Inv, out var d) ? d : 90;
        _sel.RotationDeg = Math.Round(GeometryOps.NormalizeDeg(_sel.RotationDeg + delta), 6);
        ShowItem(_sel);
        AfterItemEdit();
    }

    private void ItemRotation_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingItem || !SelEditable) return;
        if (!TryNum(ItemRot, out var r) || !double.IsFinite(r)) { ShowItem(_sel); return; }
        double n = Math.Round(GeometryOps.NormalizeDeg(r), 6);
        if (Math.Abs(n - GeometryOps.NormalizeDeg(_sel.RotationDeg)) < 1e-9) { ItemRot.Text = F(n, "0.###"); return; }
        _sel.RotationDeg = n;
        ItemRot.Text = F(n, "0.###");
        AfterItemEdit();
    }

    private void ItemProfile_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingItem || !SelEditable || ItemProfileCombo.SelectedItem is not MaterialProfile p) return;
        var c = p.Clone();
        if (_sel is not ImageItem && c.Operation == Operation.Image) c.Operation = Operation.Line;
        _sel.Profile = c;
        ApplyProfileExtras(p, _sel);
        ShowItem(_sel);
        AfterItemEdit();
    }

    private void ItemOverride_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingItem || !SelEditable) return;
        var p = _sel.Profile;
        var before = (p.SpeedMmMin, p.PowerMaxPercent, p.Passes, p.PowerMinPercent);
        if (TryNum(OvSpeed, out var s)) p.SpeedMmMin = Math.Clamp(s, 10, Machine.MaxFeed);
        if (TryNum(OvPower, out var pw)) p.PowerMaxPercent = Math.Clamp(pw, 0, Math.Min(100, ActiveModule.PowerCapPercent));
        if (TryNum(OvPasses, out var ps)) p.Passes = (int)Math.Clamp(Math.Round(ps), 1, 50);
        if (p.PowerMinPercent > p.PowerMaxPercent) p.PowerMinPercent = p.PowerMaxPercent;
        ShowItem(_sel);
        if (before == (p.SpeedMmMin, p.PowerMaxPercent, p.Passes, p.PowerMinPercent)) return; // focus left without a change
        AfterItemEdit();
    }

    private void ItemOperation_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingItem || !SelEditable || OvOperation.SelectedItem is not Operation op) return;
        _sel.Profile.Operation = op;
        UpdateProfileInfo(_sel);
        AfterItemEdit();
    }

    private void ImgAdjust_Changed(object sender, RoutedEventArgs e) => ApplyImageAdjust();
    private void ImgSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) => ApplyImageAdjust();

    private void ApplyImageAdjust()
    {
        if (_loadingItem || !SelEditable || _sel is not ImageItem img) return;
        img.Adjust.Brightness = Math.Round(ImgBright.Value, 2);
        img.Adjust.Contrast = Math.Round(ImgContrast.Value, 2);
        img.Adjust.Gamma = Math.Round(ImgGamma.Value, 2);
        img.Adjust.Threshold = (int)ImgThresh.Value;
        img.Adjust.Invert = ImgInvert.IsChecked == true;
        if (ImgMode.SelectedItem is ImageMode m) img.Profile.ImageMode = m;
        UpdateImgLabels(img);
        UpdateProfileInfo(img);
        AfterItemEdit();
    }

    private void UpdateImgLabels(ImageItem img)
    {
        ImgBrightV.Text = F(img.Adjust.Brightness);
        ImgContrastV.Text = F(img.Adjust.Contrast);
        ImgGammaV.Text = F(img.Adjust.Gamma);
        ImgThreshV.Text = img.Adjust.Threshold.ToString(Inv);
        int cols = (int)Math.Round(img.Width / img.Profile.LineIntervalMm), rows = (int)Math.Round(img.Height / img.Profile.LineIntervalMm);
        ImgInfo.Text = $"Source {img.Source.Width}×{img.Source.Height} px → burn grid {cols}×{rows} dots ({F(img.Profile.Dpi, "0")} DPI).";
    }

    private void AfterItemEdit()
    {
        if (_sel is not null)
        {
            RegenerateShapeIfResized(_sel);
            _loadingItem = true;
            ItemX.Text = F(_sel.X); ItemY.Text = F(_sel.Y); ItemW.Text = F(_sel.Width); ItemH.Text = F(_sel.Height);
            _loadingItem = false;
        }
        Workspace.SetItems(_items.ToList(), _sel);
        InvalidateJob();
        OnDesignChanged();
    }

    /// <summary>Called after every change of the design (items, flags, material, profiles on items).</summary>
    partial void OnDesignChangedCore();
    private void OnDesignChanged()
    {
        OnDesignChangedCore();
        ScheduleHistoryCommit();
    }

    // ───────────── preview bitmaps ─────────────

    private ImageSource? GetPreviewImage(DesignItem it)
    {
        if (it is not ImageItem img) return null;
        var a = img.Adjust;
        // Preview at burn resolution, capped to keep the UI responsive.
        double interval = Math.Max(img.Profile.LineIntervalMm, Math.Max(img.Width, img.Height) / 700.0);
        string key = $"{img.Width:0.###}|{img.Height:0.###}|{interval:0.####}|{img.Profile.ImageMode}|{a.Brightness}|{a.Contrast}|{a.Gamma}|{a.Threshold}|{a.Invert}|{a.WhiteClip}|{img.Profile.PowerMinPercent}|{img.Profile.PowerMaxPercent}";
        var cache = _previews.GetOrCreateValue(img);
        if (cache.Key == key && cache.Image is not null) return cache.Image;
        try
        {
            var (levels, cols, rows) = RasterGenerator.Prepare(img.Source, new RasterOptions
            {
                WidthMm = img.Width, HeightMm = img.Height, LineIntervalMm = interval, Mode = img.Profile.ImageMode, Adjust = a,
            });
            var px = new byte[cols * rows];
            bool gray = img.Profile.ImageMode == ImageMode.Grayscale;
            double pmin = img.Profile.PowerMinPercent / 100, pmax = img.Profile.PowerMaxPercent / 100;
            for (int i = 0; i < px.Length; i++)
            {
                double lv = levels[i];
                double burn = lv <= 0 ? 0 : gray ? pmin + lv * (pmax - pmin) : 1;
                px[i] = (byte)(255 - Math.Round(burn * 215)); // brown-ish burn look on the bed
            }
            var bmp = BitmapSource.Create(cols, rows, 96, 96, PixelFormats.Gray8, null, px, cols);
            bmp.Freeze();
            cache.Key = key;
            cache.Image = bmp;
            return bmp;
        }
        catch { return null; }
    }
}
