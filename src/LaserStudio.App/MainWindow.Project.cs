using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LaserStudio.Core.Gcode;
using LaserStudio.Core.Project;
using LaserStudio.Core.Settings;
using Microsoft.Win32;

namespace LaserStudio.App;

/// <summary>
/// Project files (.lsproj): one file bundles the design items (with their full profiles, image/SVG sources and
/// placement), the material piece and the job options. Safety settings are never stored (see <see cref="ProjectFile"/>).
/// Also: dirty tracking, window title, recent files, drag &amp; drop and the File shortcuts.
/// </summary>
public partial class MainWindow
{
    private string? _projectPath;
    private string _projectNotes = "";
    private DateTime _projectCreated = DateTime.Now;
    private bool _dirty;
    /// <summary>Set while a project is loaded / reset so the resulting change events do not mark it dirty.</summary>
    private bool _suppressDirty;
    /// <summary>Closing the window sent an E-STOP for the running job; saving is allowed while it winds down.</summary>
    private bool _closeStopSent;

    private const string AppTitle = "Laser Studio";

    private string ProjectName => _projectPath is null ? "Untitled" : Path.GetFileNameWithoutExtension(_projectPath);

    private void InitProjectSupport()
    {
        _items.CollectionChanged += (_, _) => OnDesignChanged();
        Workspace.AllowDrop = true;
        Workspace.DragOver += Workspace_DragOver;
        Workspace.Drop += Workspace_Drop;
        UpdateTitle();
    }

    partial void OnDesignChangedCore()
    {
        if (_suppressDirty || _dirty) return;
        _dirty = true;
        UpdateTitle();
    }

    private void SetClean()
    {
        _dirty = false;
        UpdateTitle();
    }

    private void UpdateTitle() => Title = $"{ProjectName}{(_dirty ? "*" : "")} – {AppTitle}";

    // ───────────── unsaved changes ─────────────

    /// <summary>Asks to save unsaved changes. Returns false if the caller must not continue (cancelled or save failed).</summary>
    private bool ConfirmDiscardChanges(string action)
    {
        // Placement/size/rotation/override fields apply on LostFocus: a pending edit must count as a change.
        CommitPendingEdits();
        if (!_dirty) return true;
        var r = MessageBox.Show(this, $"\"{ProjectName}\" has unsaved changes.\n\nSave them before you {action}?", "Unsaved changes",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        return r switch
        {
            MessageBoxResult.Yes => SaveProject(saveAs: false),
            MessageBoxResult.No => true,
            _ => false,
        };
    }

    private bool ProjectActionsAllowed(string what)
    {
        if (!_grbl.IsJobRunning) return true;
        Warn($"Cannot {what} while a job is running.");
        return false;
    }

    // ───────────── menu handlers ─────────────

    private void NewProject_Click(object sender, RoutedEventArgs e) => NewProject();

    private void NewProject()
    {
        if (!ProjectActionsAllowed("start a new project") || !ConfirmDiscardChanges("start a new project")) return;
        _suppressDirty = true;
        try
        {
            _importedGcode = null;
            _importedGcodeName = null;
            _items.Clear();
            SetMaterial(null);
            _projectPath = null;
            _projectNotes = "";
            _projectCreated = DateTime.Now;
            _issues.Clear();
            SetIssuesSummary("", Core.Gcode.IssueSeverity.Info);
            InvalidateJob();
            JobInfoText.Text = "New project.";
        }
        finally { _suppressDirty = false; }
        ResetHistory();
        SetClean();
    }

    private void OpenProject_Click(object sender, RoutedEventArgs e)
    {
        if (!ProjectActionsAllowed("open a project")) return;
        var dlg = new OpenFileDialog { Filter = ProjectFile.FileFilter + "|All files|*.*", InitialDirectory = ProjectFolder() };
        if (dlg.ShowDialog(this) != true) return;
        OpenProjectPath(dlg.FileName);
    }

    private string ProjectFolder()
    {
        if (!string.IsNullOrEmpty(_settings.LastProjectFolder) && Directory.Exists(_settings.LastProjectFolder)) return _settings.LastProjectFolder;
        try { return Directory.CreateDirectory(AppPaths.ProjectsDir).FullName; }
        catch { return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments); }
    }

    /// <summary>Opens a project file (asks to save unsaved changes first). Errors are shown, never thrown.</summary>
    private void OpenProjectPath(string path, bool asTemplate = false)
    {
        if (!ProjectActionsAllowed("open a project")) return;
        if (!File.Exists(path))
        {
            Warn($"The project file was not found:\n{path}");
            if (_settings.RemoveRecentProject(path)) SaveSettings();
            return;
        }
        if (!ConfirmDiscardChanges("open another project")) return;
        ProjectDocument doc;
        try
        {
            doc = ProjectFile.Load(path, new ProjectLoadOptions
            {
                ImageDecoder = WpfImageCodec.Instance, BedWidthMm = Machine.TravelX, BedHeightMm = Machine.TravelY,
            });
        }
        catch (ProjectFileException ex) { Warn("The project could not be opened:\n\n" + ex.Message, "Open project"); return; }
        catch (Exception ex) { Warn("The project could not be opened:\n\n" + ex.Message, "Open project"); return; }

        _suppressDirty = true;
        try
        {
            _importedGcode = null;
            _importedGcodeName = null;
            _items.Clear();
            foreach (var it in doc.Items) _items.Add(it);
            SetMaterial(doc.Material);
            // A template opens as a new, unsaved project so the library file is never overwritten.
            _projectPath = asTemplate ? null : path;
            _projectNotes = doc.Notes ?? "";
            _projectCreated = asTemplate ? DateTime.Now : doc.Created;
            doc.Settings?.ApplyConvenienceTo(_settings);
            ShowTravelCheck.IsChecked = _settings.ShowTravelMoves;
            Workspace.ShowTravel = _settings.ShowTravelMoves;
            if (JogStepCombo.Items.Contains(_settings.JogStepMm)) JogStepCombo.SelectedItem = _settings.JogStepMm;
            _issues.Clear();
            SetIssuesSummary("", Core.Gcode.IssueSeverity.Info);
            InvalidateJob();
            ItemList.SelectedItem = _items.FirstOrDefault();
            RefreshItemList();
        }
        finally { _suppressDirty = false; }
        ResetHistory();
        SetClean();
        if (!asTemplate)
        {
            _settings.AddRecentProject(path);
            _settings.LastProjectFolder = Path.GetDirectoryName(path);
            SaveSettings();
        }
        JobInfoText.Text = $"{(asTemplate ? "Template" : "Project")} \"{doc.Name}\" opened: {doc.Items.Count} object(s)" +
                           (doc.Material is null ? ", no material." : $", material {doc.Material.Name}.") + " Press Preview & check.";

        // Report everything that was repaired or skipped, and differences the user must know about.
        var notes = doc.LoadWarnings.ToList();
        if (doc.Options.OriginMode != _settings.StartFrom)
            notes.Add($"The project was set up for job origin \"{Describe(doc.Options.OriginMode)}\", the current setting is \"{Describe(_settings.StartFrom)}\". " +
                      "Positions are work coordinates – check the job origin in the Machine tab before you start.");
        if (notes.Count > 0)
        {
            var shown = notes.Take(15).ToList();
            if (notes.Count > shown.Count) shown.Add($"… and {notes.Count - shown.Count} more.");
            Warn("Please check:\n\n• " + string.Join("\n• ", shown) +
                 (doc.Items.Any(i => !i.Enabled) ? "\n\nObjects that were repaired are excluded from the job (unticked) until you check and include them." : ""),
                 "Project opened with notes");
        }
        ConfirmModuleForProject(doc.ModuleId);
    }

    private static string Describe(StartFrom s) => s == StartFrom.Absolute ? "Absolute (bed 0,0)" : "Work origin (G54)";

    /// <summary>The machine cannot detect the fitted laser module: after loading, the user confirms it.</summary>
    private void ConfirmModuleForProject(string? projectModuleId)
    {
        var projectModule = projectModuleId is null ? null : _library.Module(projectModuleId);
        var dlg = new Dialogs.ModuleDialog(_library.Modules, projectModule ?? ActiveModule,
            projectModule is null ? null : $"This project was made for the {projectModule.Name}. Confirm the module that is fitted NOW.")
        { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Selected is { } m) SetActiveModule(m);
    }

    private void SaveProject_Click(object sender, RoutedEventArgs e) => SaveProject(saveAs: false);
    private void SaveProjectAs_Click(object sender, RoutedEventArgs e) => SaveProject(saveAs: true);

    /// <summary>Saves the project (asks for a file name when needed). Returns true when it was written.</summary>
    private bool SaveProject(bool saveAs)
    {
        // The Save dialog is modal and writing runs on the UI thread: never while the laser burns (the E-STOP button
        // and Esc must stay reachable). After closing sent an E-STOP the job is only winding down.
        if (_grbl.IsJobRunning && !_closeStopSent && !ProjectActionsAllowed("save the project")) return false;
        CommitPendingEdits();
        string? path = _projectPath;
        if (saveAs || path is null)
        {
            var dlg = new SaveFileDialog
            {
                Filter = ProjectFile.FileFilter, DefaultExt = ProjectFile.Extension, AddExtension = true,
                FileName = ProjectName + ProjectFile.Extension, InitialDirectory = ProjectFolder(),
            };
            if (dlg.ShowDialog(this) != true) return false;
            path = dlg.FileName;
        }
        var doc = BuildProjectDocument(Path.GetFileNameWithoutExtension(path));
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            ProjectFile.Save(doc, path, new ProjectSaveOptions { ImageEncoder = WpfImageCodec.Instance });
        }
        catch (Exception ex)
        {
            _logger.Write($"Saving project failed: {ex.Message}");
            Warn("The project could not be saved:\n\n" + ex.Message, "Save project");
            return false;
        }
        finally { Mouse.OverrideCursor = null; }
        _projectPath = path;
        _settings.AddRecentProject(path);
        _settings.LastProjectFolder = Path.GetDirectoryName(path);
        SaveSettings();
        SetClean();
        JobInfoText.Text = $"Project saved: {path}" + (_importedGcode is not null ? " (the loaded G-code file is not stored in projects)" : "");
        return true;
    }

    /// <summary>Snapshot of the current project. Items are the live objects (saving only reads them, on the UI thread).</summary>
    private ProjectDocument BuildProjectDocument(string name) => new()
    {
        Name = name,
        Notes = _projectNotes,
        Created = _projectCreated,
        Modified = DateTime.Now,
        ModuleId = ActiveModule.Id,
        Material = _material?.Clone(),
        Items = _items.ToList(),
        Options = new ProjectJobOptions { ReturnToOrigin = _settings.ReturnToOriginAfterJob, OriginMode = _settings.StartFrom },
        Settings = ProjectSettingsSnapshot.From(_settings),
    };

    /// <summary>
    /// Text fields commit on LostFocus. Menus and shortcuts do not move logical focus, so commit the focused field
    /// explicitly before saving.
    /// </summary>
    private void CommitPendingEdits()
    {
        if (FocusManager.GetFocusedElement(this) is TextBox tb)
        {
            FocusManager.SetFocusedElement(FocusManager.GetFocusScope(tb), null);
            Keyboard.ClearFocus();
        }
    }

    private void FileMenu_Opened(object sender, RoutedEventArgs e)
    {
        bool job = _grbl.IsJobRunning;
        MenuNew.IsEnabled = !job;
        MenuOpen.IsEnabled = !job;
        MenuRecent.IsEnabled = !job;
        MenuRecent.Items.Clear();
        _settings.PruneRecentProjects(dropMissing: false);
        foreach (var p in _settings.RecentProjects)
        {
            var mi = new MenuItem { Header = Path.GetFileName(p).Replace("_", "__"), ToolTip = p, IsEnabled = File.Exists(p) };
            var path = p;
            mi.Click += (_, _) => OpenProjectPath(path);
            MenuRecent.Items.Add(mi);
        }
        if (MenuRecent.Items.Count == 0) MenuRecent.Items.Add(new MenuItem { Header = "(no recent projects)", IsEnabled = false });
        else
        {
            MenuRecent.Items.Add(new Separator());
            var clear = new MenuItem { Header = "Clear list" };
            clear.Click += (_, _) => { _settings.RecentProjects.Clear(); SaveSettings(); };
            MenuRecent.Items.Add(clear);
        }
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>Ctrl+N / Ctrl+O / Ctrl+S / Ctrl+Shift+S. Returns true when handled.</summary>
    private bool HandleFileShortcut(KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0 || (Keyboard.Modifiers & ModifierKeys.Alt) != 0) return false;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        switch (e.Key)
        {
            case Key.N when !shift: NewProject(); return true;
            case Key.O when !shift: OpenProject_Click(this, new RoutedEventArgs()); return true;
            case Key.S: SaveProject(saveAs: shift); return true;
            default: return false;
        }
    }

    // ───────────── drag & drop onto the canvas ─────────────

    private static bool IsDroppable(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext == ProjectFile.Extension || ext == ".svg" || ImageExtensions.Contains(ext);
    }

    private void Workspace_DragOver(object sender, DragEventArgs e)
    {
        bool ok = !_grbl.IsJobRunning && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Any(IsDroppable);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Workspace_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        e.Handled = true;
        if (DesignLocked()) return;
        var droppable = files.Where(IsDroppable).ToList();
        var project = droppable.FirstOrDefault(f => Path.GetExtension(f).Equals(ProjectFile.Extension, StringComparison.OrdinalIgnoreCase));
        if (project is not null)
        {
            // Defer: a modal dialog inside the drop handler would block the drag source (Explorer).
            Dispatcher.BeginInvoke(() => OpenProjectPath(project));
            return;
        }
        Pt at = Workspace.ScreenToWork(e.GetPosition(Workspace));
        Dispatcher.BeginInvoke(() =>
        {
            int i = 0;
            foreach (var f in droppable)
            {
                var c = new Pt(at.X + 3 * i, at.Y - 3 * i);
                bool ok = Path.GetExtension(f).Equals(".svg", StringComparison.OrdinalIgnoreCase) ? ImportSvgFile(f, c) : ImportImageFile(f, c);
                if (ok) i++;
            }
        });
    }
}
