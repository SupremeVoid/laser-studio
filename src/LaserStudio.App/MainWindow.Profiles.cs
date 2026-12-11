using System.IO;
using System.Windows;
using System.Windows.Controls;
using LaserStudio.Core.Gcode;
using LaserStudio.Core.Imaging;
using LaserStudio.Core.Profiles;
using LaserStudio.Core.Project;
using LaserStudio.Core.Vector;
using Microsoft.Win32;

namespace LaserStudio.App;

public partial class MainWindow
{
    private MaterialProfile? _editing;
    private bool _editingIsNew;

    private void InitProfiles()
    {
        ModuleCombo.ItemsSource = _library.Modules;
        ModuleCombo.SelectedItem = ActiveModule;
        PModule.ItemsSource = _library.Modules;
        POperation.ItemsSource = Enum.GetValues<Operation>();
        PImageMode.ItemsSource = Enum.GetValues<ImageMode>();
        RefreshProfileList();
    }

    private bool _settingModule;

    private void ModuleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingModule) return;
        if (ModuleCombo.SelectedItem is not LaserModule m || m.Id == _settings.ActiveModuleId) { RefreshProfileList(); return; }
        if (_grbl.IsJobRunning) { ModuleCombo.SelectedItem = ActiveModule; return; }
        SetActiveModule(m);
    }

    /// <summary>
    /// Single place that switches the active laser module (combo box and the connect-time dialog, #31): stores it,
    /// updates the S cap, refreshes the profile UI, invalidates the prepared job and warns about mismatched objects.
    /// </summary>
    private void SetActiveModule(LaserModule m)
    {
        if (_grbl.IsJobRunning) return;
        bool changed = m.Id != _settings.ActiveModuleId;
        _settings.ActiveModuleId = m.Id;
        SaveSettings();
        _settingModule = true;
        try { ModuleCombo.SelectedItem = m; }
        finally { _settingModule = false; }
        _grbl.MaxSAllowed = ModuleMaxS;
        RefreshProfileList();
        if (_sel is not null) ShowItem(_sel);
        InvalidateJob();
        UpdateMachineInfo();
        // The module is saved in the project (suppressed while a project is being loaded).
        if (changed) OnDesignChanged();
        if (changed && _items.Any(i => i.Profile.ModuleId != m.Id))
            Warn($"Some objects still use profiles for the other laser module. Assign a {m.Name} profile to each object before starting.", "Module changed");
    }

    private void RefreshProfileList()
    {
        var f = ProfileFilter.Text.Trim().ToLowerInvariant();
        var list = _library.ForModule(ActiveModule.Id)
            .Where(p => f.Length == 0 || p.Name.ToLowerInvariant().Contains(f) || p.Material.ToLowerInvariant().Contains(f))
            .OrderBy(p => p.Material).ThenBy(p => p.Name)
            .ToList();
        ProfileList.ItemsSource = list.Select(p => new ListBoxItem
        {
            Content = $"{(p.Tested ? "✔" : "○")} {p.Name}   ·  {p.Material}  ·  {p.SpeedMmMin:0} mm/min {p.PowerMaxPercent:0}%",
            Tag = p,
            ToolTip = string.IsNullOrEmpty(p.Notes) ? null : p.Notes,
        }).ToList();
    }

    private void ProfileFilter_Changed(object sender, TextChangedEventArgs e) => RefreshProfileList();

    private void ProfileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if ((ProfileList.SelectedItem as ListBoxItem)?.Tag is MaterialProfile p) EditProfile(p.Clone(), isNew: false);
    }

    private void EditProfile(MaterialProfile p, bool isNew)
    {
        _editing = p;
        _editingIsNew = isNew;
        ProfileEditor.IsEnabled = true;
        PName.Text = p.Name; PMaterial.Text = p.Material; PSurface.Text = p.Surface;
        PModule.SelectedItem = _library.Module(p.ModuleId) ?? ActiveModule;
        POperation.SelectedItem = p.Operation;
        PSpeed.Text = F(p.SpeedMmMin, "0"); PPowerMax.Text = F(p.PowerMaxPercent, "0.#"); PPowerMin.Text = F(p.PowerMinPercent, "0.#");
        PPasses.Text = p.Passes.ToString(Inv); PInterval.Text = F(p.LineIntervalMm, "0.###");
        PImageMode.SelectedItem = p.ImageMode; POverscan.Text = F(p.OverscanMm, "0.##"); PScanOffset.Text = F(p.ScanOffsetMm, "0.###");
        PHatch.Text = F(p.HatchAngleDeg, "0"); PNotes.Text = p.Notes;
        PBidir.IsChecked = p.Bidirectional; PCross.IsChecked = p.CrossHatch; PTested.IsChecked = p.Tested;
        PErrors.Text = p.BuiltIn ? "Built-in starting point. Saving creates your own copy." : "";
        ShowSetupFields(p.Setup);
        ShowAdjustFields(p.ImageAdjust);
        UpdateDpi();
    }

    // ───────────── material preset & image adjustments in the editor ─────────────

    private void ShowSetupFields(MaterialSetup? s)
    {
        PHasSetup.IsChecked = s is not null;
        var v = s ?? (_material is { } m ? m.ToMaterialSetup() : new MaterialSetup());
        PSetupW.Text = F(v.Width); PSetupH.Text = F(v.Height); PSetupT.Text = F(v.ThicknessMm);
        PSetupEllipse.IsChecked = v.Ellipse;
        PSetupX.Text = v.X is double x ? F(x) : "";
        PSetupY.Text = v.Y is double y ? F(y) : "";
        PSetupGrid.IsEnabled = s is not null;
    }

    private void ShowAdjustFields(ImageAdjustments? a)
    {
        PHasAdjust.IsChecked = a is not null;
        var v = a ?? (_sel is ImageItem img ? img.Adjust : new ImageAdjustments());
        PAdjBright.Text = F(v.Brightness); PAdjContrast.Text = F(v.Contrast); PAdjGamma.Text = F(v.Gamma);
        PAdjThresh.Text = v.Threshold.ToString(Inv);
        PAdjInvert.IsChecked = v.Invert;
        PAdjustGrid.IsEnabled = a is not null;
    }

    private void PSetupToggle_Click(object sender, RoutedEventArgs e) => PSetupGrid.IsEnabled = PHasSetup.IsChecked == true;
    private void PAdjustToggle_Click(object sender, RoutedEventArgs e) => PAdjustGrid.IsEnabled = PHasAdjust.IsChecked == true;

    private void PSetupFromMaterial_Click(object sender, RoutedEventArgs e)
    {
        if (_material is null) { Warn("No material is placed. Add one in the Material section first."); return; }
        ShowSetupFields(_material.ToMaterialSetup());
        if (PMaterial.Text.Trim().Length == 0 && _material.Kind.Length > 0) PMaterial.Text = _material.Kind;
    }

    private void PAdjustFromImage_Click(object sender, RoutedEventArgs e)
    {
        if (_sel is not ImageItem img) { Warn("Select an image object first."); return; }
        ShowAdjustFields(img.Adjust.Clone());
    }

    private void PInterval_Changed(object sender, TextChangedEventArgs e) => UpdateDpi();

    private void UpdateDpi()
    {
        PDpiText.Text = TryNum(PInterval, out var iv) && iv > 0 ? $"Line interval {F(iv, "0.###")} mm = {25.4 / iv:0} DPI · auto overscan at this speed ≈ {(TryNum(PSpeed, out var sp) ? RasterGenerator.AutoOverscan(sp, Machine) : 0):0.0} mm" : "";
    }

    private MaterialProfile? ReadEditor(out List<string> errorsOut)
    {
        var errors = new List<string>();
        errorsOut = errors;
        if (_editing is null) return null;
        var p = _editing.Clone();
        p.Name = PName.Text.Trim(); p.Material = PMaterial.Text.Trim(); p.Surface = PSurface.Text.Trim();
        p.ModuleId = (PModule.SelectedItem as LaserModule)?.Id ?? "";
        if (POperation.SelectedItem is Operation op) p.Operation = op;
        if (PImageMode.SelectedItem is ImageMode im) p.ImageMode = im;
        void Num(TextBox tb, string name, Action<double> set) { if (TryNum(tb, out var v)) set(v); else errors.Add($"{name}: not a number."); }
        Num(PSpeed, "Speed", v => p.SpeedMmMin = v);
        Num(PPowerMax, "Max power", v => p.PowerMaxPercent = v);
        Num(PPowerMin, "Min power", v => p.PowerMinPercent = v);
        Num(PPasses, "Passes", v => p.Passes = (int)Math.Round(v));
        Num(PInterval, "Line interval", v => p.LineIntervalMm = v);
        Num(POverscan, "Overscan", v => p.OverscanMm = v);
        Num(PScanOffset, "Scan offset", v => p.ScanOffsetMm = v);
        Num(PHatch, "Hatch angle", v => p.HatchAngleDeg = v);
        p.Notes = PNotes.Text;
        p.Bidirectional = PBidir.IsChecked == true; p.CrossHatch = PCross.IsChecked == true; p.Tested = PTested.IsChecked == true;
        if (PHasSetup.IsChecked == true)
        {
            var st = new MaterialSetup { Ellipse = PSetupEllipse.IsChecked == true };
            Num(PSetupW, "Material width", v => st.Width = v);
            Num(PSetupH, "Material height", v => st.Height = v);
            Num(PSetupT, "Material thickness", v => st.ThicknessMm = v);
            if (PSetupX.Text.Trim().Length > 0) Num(PSetupX, "Material X", v => st.X = v);
            if (PSetupY.Text.Trim().Length > 0) Num(PSetupY, "Material Y", v => st.Y = v);
            p.Setup = st;
        }
        else p.Setup = null;
        if (PHasAdjust.IsChecked == true)
        {
            var a = p.ImageAdjust?.Clone() ?? new ImageAdjustments();
            Num(PAdjBright, "Brightness", v => a.Brightness = v);
            Num(PAdjContrast, "Contrast", v => a.Contrast = v);
            Num(PAdjGamma, "Gamma", v => a.Gamma = v);
            Num(PAdjThresh, "Threshold", v => a.Threshold = (int)Math.Round(v));
            a.Invert = PAdjInvert.IsChecked == true;
            p.ImageAdjust = a;
        }
        else p.ImageAdjust = null;
        errors.AddRange(ProfileRules.Validate(p, Machine, _library.Module(p.ModuleId)));
        return p;
    }

    private void ProfileSave_Click(object sender, RoutedEventArgs e)
    {
        var p = ReadEditor(out var errors);
        if (p is null) return;
        if (errors.Count > 0) { PErrors.Text = string.Join("\n", errors); return; }
        var warn = MaterialSafety.Check(p.Material + " " + p.Name);
        if (warn.Warning && !Confirm(warn.Message + "\n\nSave anyway?", "Material warning")) return;
        var existing = _library.Profiles.FirstOrDefault(x => x.Id == p.Id);
        if (existing is not null && existing.BuiltIn)
        {
            p.Id = Guid.NewGuid().ToString("N");
            p.BuiltIn = false;
            p.Created = DateTime.Now;
            if (p.Name == existing.Name) p.Name += " (mine)";
            _library.Profiles.Add(p);
        }
        else if (existing is not null && !_editingIsNew)
        {
            _library.Profiles[_library.Profiles.IndexOf(existing)] = p;
        }
        else
        {
            p.BuiltIn = false;
            _library.Profiles.Add(p);
        }
        SaveLibrary();
        _editing = p.Clone();
        _editingIsNew = false;
        PErrors.Text = "✔ Saved.";
        RefreshProfileList();
    }

    private void ProfileApply_Click(object sender, RoutedEventArgs e)
    {
        if (DesignLocked()) return;
        var p = ReadEditor(out var errors);
        if (p is null || _sel is null) { Warn("Select an object on the work area first."); return; }
        if (errors.Count > 0) { PErrors.Text = string.Join("\n", errors); return; }
        if (_sel is ImageItem && p.Operation != Operation.Image) { Warn("Images need an 'Image' profile."); return; }
        if (_sel is not ImageItem && p.Operation == Operation.Image) { Warn("Vector objects need a 'Line' or 'Fill' profile."); return; }
        if (_sel.Locked) { Warn($"\"{_sel.Name}\" is locked. Unlock it to change its profile."); return; }
        _sel.Profile = p.Clone();
        ApplyProfileExtras(p, _sel);
        ShowItem(_sel);
        AfterItemEdit();
    }

    /// <summary>
    /// A profile can carry more than laser settings: image adjustments are applied to an image item, and a material
    /// preset creates or updates the material piece. Moving a LOCKED material needs confirmation.
    /// </summary>
    private void ApplyProfileExtras(MaterialProfile p, DesignItem target)
    {
        if (p.ImageAdjust is { } adj && target is ImageItem img)
        {
            var a = adj.Clone();
            ProfileRules.SanitizeImageAdjust(a);
            img.Adjust = a;
        }
        if (p.Setup is not { } setup) return;
        if (ProfileRules.ValidateSetup(setup, Machine.TravelX, Machine.TravelY) is { Count: > 0 } errs)
        {
            Warn($"The material preset of \"{p.Name}\" is not valid and was not applied:\n" + string.Join("\n", errs), "Material preset");
            return;
        }
        var piece = setup.ToMaterialPiece(p.Material, null, Machine.TravelX, Machine.TravelY);
        // The preset is stored in machine (bed) coordinates; with no position it is centred on the bed. Keep it on the bed.
        var (minX, minY, maxX, maxY) = BedLimits();
        double x = setup.X ?? (minX + maxX - piece.Width) / 2, y = setup.Y ?? (minY + maxY - piece.Height) / 2;
        piece.X = Math.Round(Math.Clamp(x, minX, Math.Max(minX, maxX - piece.Width)), 2);
        piece.Y = Math.Round(Math.Clamp(y, minY, Math.Max(minY, maxY - piece.Height)), 2);
        if (_material is { } cur)
        {
            bool same = Math.Abs(cur.X - piece.X) < 1e-6 && Math.Abs(cur.Y - piece.Y) < 1e-6 && Math.Abs(cur.Width - piece.Width) < 1e-6
                        && Math.Abs(cur.Height - piece.Height) < 1e-6 && Math.Abs(cur.ThicknessMm - piece.ThicknessMm) < 1e-6 && cur.Shape == piece.Shape;
            if (same) return;
            if (cur.Locked && !Confirm($"Profile \"{p.Name}\" includes a material preset ({F(piece.Width)} × {F(piece.Height)} × {F(piece.ThicknessMm)} mm at X {F(piece.X)} Y {F(piece.Y)}).\n\n" +
                                       $"The current material \"{cur.Name}\" is LOCKED. Move / resize it to the preset?", "Locked material"))
                return;
            piece.Name = string.IsNullOrWhiteSpace(p.Material) ? cur.Name : piece.Name;
            piece.EdgeMarginMm = cur.EdgeMarginMm;
            piece.Locked = cur.Locked;
        }
        SetMaterial(piece);
        JobInfoText.Text = $"Material set from profile \"{p.Name}\": {F(piece.Width)} × {F(piece.Height)} mm, {F(piece.ThicknessMm)} mm thick. Check that your piece really lies there (Frame material).";
    }

    /// <summary>
    /// Creates a new profile from everything that is set up now: the selected object's laser settings, its image
    /// adjustments (images) and the current material (type, size, thickness, position).
    /// </summary>
    private void SaveCurrentAsProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_sel is null && _material is null) { Warn("Select an object (and place the material) first."); return; }
        var p = _sel?.Profile.Clone() ?? DefaultProfileFor(Operation.Fill);
        string suggested = _material is not null ? $"{p.Name} – {_material.Name} {F(_material.ThicknessMm)} mm" : p.Name + " (mine)";
        var dlg = new Dialogs.InputDialog("Save current as profile",
            "Saves the laser settings of the selected object" + (_sel is ImageItem ? ", its image adjustments" : "") +
            (_material is not null ? " and the current material (type, size, thickness, position)" : "") + " as a new profile.",
            "Profile name", suggested) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        p.Id = Guid.NewGuid().ToString("N");
        p.Name = dlg.Value;
        p.BuiltIn = false;
        p.Created = DateTime.Now;
        string note = "";
        if (_material is not null)
        {
            p.CaptureSetup(_material, includePosition: true);
            // A position only makes sense on the bed in machine terms; with a work offset it may not validate.
            if (ProfileRules.ValidateSetup(p.Setup!, Machine.TravelX, Machine.TravelY).Count > 0)
            {
                p.CaptureSetup(_material, includePosition: false);
                note = "\n\nThe material position could not be stored (it lies outside 0–55 mm in work coordinates); the preset centres the piece instead.";
            }
        }
        if (_sel is ImageItem img) p.ImageAdjust = img.Adjust.Clone();
        var errors = ProfileRules.Validate(p, Machine, _library.Module(p.ModuleId));
        if (errors.Count > 0) { Warn("The profile cannot be saved:\n" + string.Join("\n", errors), "Save as profile"); return; }
        var warn = MaterialSafety.Check(p.Material + " " + p.Name);
        if (warn.Warning && !Confirm(warn.Message + "\n\nSave anyway?", "Material warning")) return;
        _library.Profiles.Add(p);
        if (!SaveLibrary()) return;
        RefreshProfileList();
        if (_sel is not null && !_sel.Locked && !_grbl.IsJobRunning)
        {
            _sel.Profile = p.Clone();
            ShowItem(_sel);
            AfterItemEdit();
        }
        JobInfoText.Text = $"Profile \"{p.Name}\" saved." + note.Replace("\n", " ");
        if (note.Length > 0) Warn($"Profile \"{p.Name}\" saved.{note}", "Save as profile");
    }

    private void ProfileNew_Click(object sender, RoutedEventArgs e)
    {
        EditProfile(new MaterialProfile
        {
            Name = "New profile", Material = "", ModuleId = ActiveModule.Id, Operation = Operation.Fill,
            SpeedMmMin = 500, PowerMaxPercent = 60, LineIntervalMm = 0.1,
        }, isNew: true);
        PName.Focus();
        PName.SelectAll();
    }

    private void ProfileDuplicate_Click(object sender, RoutedEventArgs e)
    {
        if ((ProfileList.SelectedItem as ListBoxItem)?.Tag is not MaterialProfile p) return;
        var c = p.Clone();
        c.Id = Guid.NewGuid().ToString("N");
        c.Name += " (copy)";
        c.BuiltIn = false;
        c.Tested = false;
        c.Created = DateTime.Now;
        EditProfile(c, isNew: true);
    }

    private void ProfileDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((ProfileList.SelectedItem as ListBoxItem)?.Tag is not MaterialProfile p) return;
        if (p.BuiltIn) { Warn("Built-in profiles cannot be deleted (they are restored on start). Duplicate and edit instead."); return; }
        if (!Confirm($"Delete profile \"{p.Name}\"?", "Delete profile")) return;
        _library.Profiles.Remove(p);
        SaveLibrary();
        ProfileEditor.IsEnabled = false;
        RefreshProfileList();
    }

    private void ProfileExport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "Laser Studio profiles|*.json", FileName = "laser-profiles.json" };
        if (dlg.ShowDialog(this) != true) return;
        TryFileOp(() => File.WriteAllText(dlg.FileName, _library.ExportProfiles(_library.Profiles.Where(p => !p.BuiltIn))), "Profile export");
    }

    private void ProfileImport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Laser Studio profiles|*.json" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            int n = _library.ImportProfiles(File.ReadAllText(dlg.FileName));
            SaveLibrary();
            RefreshProfileList();
            Warn($"{n} profile(s) imported.", "Import");
        }
        catch (Exception ex) { Warn("Import failed: " + ex.Message); }
    }

    // ───────────── calibration patterns ─────────────

    private void TestGrid_Click(object sender, RoutedEventArgs e)
    {
        if (DesignLocked()) return;
        var dlg = new Dialogs.TestGridDialog(Machine, ActiveModule) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        var o = dlg.Options;
        o.LabelRenderer = s => Dialogs.TextDialog.RenderText(s, "Consolas", 10, bold: false, italic: false);
        LoadCalibration($"Test grid {o.PowerMinPercent:0}-{o.PowerMaxPercent:0}% × {o.SpeedMin:0}-{o.SpeedMax:0} mm/min", w => TestPatternGenerator.PowerSpeedGrid(w, o, Machine));
    }

    private void TestInterval_Click(object sender, RoutedEventArgs e)
    {
        var p = ReadEditor(out _) ?? new MaterialProfile { SpeedMmMin = 500, PowerMaxPercent = 60 };
        LoadCalibration($"Line interval strips at {p.SpeedMmMin:0} mm/min, {p.PowerMaxPercent:0}%",
            w => TestPatternGenerator.LineIntervalStrips(w, 5, 5, p.PowerMaxPercent, p.SpeedMmMin, Machine));
    }

    private void TestScanOffset_Click(object sender, RoutedEventArgs e)
    {
        var p = ReadEditor(out _) ?? new MaterialProfile { SpeedMmMin = 800, PowerMaxPercent = 60 };
        LoadCalibration($"Scan offset bars at {p.SpeedMmMin:0} mm/min, {p.PowerMaxPercent:0}%",
            w => TestPatternGenerator.ScanOffsetBars(w, 5, 5, p.PowerMaxPercent, p.SpeedMmMin, Machine));
    }

    private void LoadCalibration(string name, Action<GcodeWriter> gen)
    {
        if (DesignLocked()) return;
        var w = new GcodeWriter();
        w.Header(name);
        gen(w);
        w.Footer(_settings.ReturnToOriginAfterJob);
        _items.Clear();
        _importedGcode = w.Lines.ToList();
        _importedGcodeName = name;
        ResetHistory();
        JobInfoText.Text = $"Calibration pattern loaded: {name}. Place scrap material, frame, then start.";
        Preview_Click(this, new RoutedEventArgs());
    }
}
