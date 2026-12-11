using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LaserStudio.Core.Project;

namespace LaserStudio.App;

/// <summary>
/// Undo/redo, clipboard and keyboard editing of the design.
/// <para>
/// History is snapshot based: after every change (debounced, and once per mouse drag) the whole design – items and
/// material – is deep-copied. Undo/redo restore a snapshot. This catches every kind of edit (panel fields, canvas,
/// dialogs, profile overrides, image sliders) without each handler having to record its own inverse.
/// </para>
/// </summary>
public partial class MainWindow
{
    private sealed record DesignState(List<DesignItem> Items, string? SelectedId, MaterialPiece? Material, string Fingerprint);

    private const int MaxHistory = 100;
    private readonly List<DesignState> _undo = new();
    private readonly List<DesignState> _redo = new();
    private DesignState? _histCurrent;
    private DispatcherTimer? _histTimer;
    private bool _restoring;

    private const string ClipFormat = "LaserStudio.DesignItem";
    private DesignItem? _clip;

    private void InitHistory()
    {
        _histTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(450) };
        _histTimer.Tick += (_, _) => { _histTimer.Stop(); CommitHistory(); };
        Workspace.InteractionEnded += () => { _histTimer.Stop(); CommitHistory(); };
        // A change still waiting for the debounce becomes its own step before a drag starts.
        Workspace.PreviewMouseLeftButtonDown += (_, _) => FlushHistory();
        ResetHistory();
    }

    private void ScheduleHistoryCommit()
    {
        if (_restoring || _histTimer is null) return;
        _histTimer.Stop();
        _histTimer.Start();
    }

    /// <summary>Commits a pending (debounced) change now, e.g. before an undo.</summary>
    private void FlushHistory()
    {
        if (_histTimer is { IsEnabled: true })
        {
            _histTimer.Stop();
            CommitHistory();
        }
    }

    /// <summary>Forgets all history (new/opened project, G-code import); the current design becomes the baseline.</summary>
    private void ResetHistory()
    {
        _histTimer?.Stop();
        _undo.Clear();
        _redo.Clear();
        _histCurrent = Capture();
    }

    private void CommitHistory()
    {
        if (_restoring) return;
        if (Workspace.IsInteracting) { _histTimer?.Start(); return; } // one step per drag, committed at mouse-up
        var s = Capture();
        if (_histCurrent is not null && s.Fingerprint == _histCurrent.Fingerprint)
        {
            _histCurrent = _histCurrent with { SelectedId = s.SelectedId };
            return;
        }
        if (_histCurrent is not null)
        {
            _undo.Add(_histCurrent);
            if (_undo.Count > MaxHistory) _undo.RemoveAt(0);
        }
        _redo.Clear();
        _histCurrent = s;
    }

    private DesignState Capture()
    {
        var items = _items.Select(i => i.DeepClone()).ToList();
        return new DesignState(items, _sel?.Id, _material?.Clone(), Fingerprint(items, _material));
    }

    /// <summary>Content signature of a design: equal signatures mean "nothing to record".</summary>
    internal static string Fingerprint(IEnumerable<DesignItem> items, MaterialPiece? material)
    {
        var sb = new StringBuilder();
        foreach (var it in items)
        {
            sb.Append(it.GetType().Name).Append('|').Append(it.Id).Append('|').Append(it.Name).Append('|')
              .Append(string.Join(",", new[] { it.X, it.Y, it.Width, it.Height, it.RotationDeg }.Select(d => d.ToString("R", Inv))))
              .Append('|').Append(it.LockAspect).Append(it.MirrorX).Append(it.MirrorY).Append(it.Enabled).Append(it.Locked)
              .Append('|').Append(JsonSerializer.Serialize(it.Profile));
            switch (it)
            {
                case ImageItem img:
                    sb.Append('|').Append(RuntimeHelpers.GetHashCode(img.Source)).Append('|').Append(JsonSerializer.Serialize(img.Adjust));
                    break;
                case VectorItem v:
                    var h = new HashCode();
                    foreach (var p in v.Paths)
                    {
                        h.Add(p.Closed);
                        foreach (var q in p.Points) { h.Add(q.X); h.Add(q.Y); }
                    }
                    sb.Append('|').Append(v.Paths.Count).Append(':').Append(h.ToHashCode())
                      .Append('|').Append(v.Shape is null ? "" : JsonSerializer.Serialize(v.Shape))
                      .Append('|').Append(v.TextSpecJson).Append('|').Append(v.SourceSvg?.Length ?? -1);
                    break;
            }
            sb.Append('\n');
        }
        sb.Append("M|").Append(material is null ? "" : JsonSerializer.Serialize(material));
        return sb.ToString();
    }

    private void Undo()
    {
        if (DesignLocked()) return;
        FlushHistory();
        if (_undo.Count == 0 || _histCurrent is null) { JobInfoText.Text = "Nothing to undo."; return; }
        _redo.Add(_histCurrent);
        var s = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        Restore(s);
        JobInfoText.Text = $"Undo ({_undo.Count} more step{(_undo.Count == 1 ? "" : "s")} available).";
    }

    private void Redo()
    {
        if (DesignLocked()) return;
        FlushHistory();
        if (_redo.Count == 0 || _histCurrent is null) { JobInfoText.Text = "Nothing to redo."; return; }
        _undo.Add(_histCurrent);
        var s = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        Restore(s);
        JobInfoText.Text = "Redo.";
    }

    private void Restore(DesignState s)
    {
        _restoring = true;
        try
        {
            _importedGcode = null;
            _importedGcodeName = null;
            _items.Clear();
            foreach (var it in s.Items) _items.Add(it.DeepClone()); // snapshots stay untouched
            SetMaterial(s.Material?.Clone());
            var sel = _items.FirstOrDefault(i => i.Id == s.SelectedId);
            ItemList.SelectedItem = sel;
            Workspace.SetItems(_items.ToList(), sel);
            ShowItem(sel);
            InvalidateJob();
            OnDesignChangedCore();
        }
        finally { _restoring = false; }
        _histCurrent = s;
    }

    // ───────────── clipboard / duplicate / delete / nudge ─────────────

    private void CopySelected()
    {
        if (_sel is null) return;
        _clip = _sel.DeepClone();
        try
        {
            var data = new DataObject();
            data.SetData(ClipFormat, _sel.Id);
            if (_sel is ImageItem { SourceBytes: { } bytes } && WpfImageDecode(bytes) is { } bmp) data.SetImage(bmp); // paste into other apps too
            Clipboard.SetDataObject(data, false);
        }
        catch { /* the internal clipboard still works */ }
        JobInfoText.Text = $"Copied \"{_sel.Name}\".";
    }

    private static BitmapSource? WpfImageDecode(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var dec = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            return dec.Frames[0];
        }
        catch { return null; }
    }

    private void Paste()
    {
        if (DesignLocked()) return;
        bool own = false, image = false;
        try { own = Clipboard.ContainsData(ClipFormat); image = Clipboard.ContainsImage(); } catch { }
        if (own && _clip is not null) { InsertCopy(_clip); return; }
        if (image)
        {
            try
            {
                var bmp = Clipboard.GetImage();
                if (bmp is not null)
                {
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(bmp));
                    using var ms = new MemoryStream();
                    enc.Save(ms);
                    ImportImageBytes(ms.ToArray(), "Pasted image.png", null);
                    return;
                }
            }
            catch (Exception ex) { Warn("Could not paste the image:\n" + ex.Message); return; }
        }
        try
        {
            if (Clipboard.ContainsText() && Clipboard.GetText() is { } t && t.TrimStart().StartsWith('<') && t.Contains("<svg", StringComparison.OrdinalIgnoreCase))
            {
                ImportSvgText(t, "Pasted SVG", null);
                return;
            }
        }
        catch { }
        if (_clip is not null) { InsertCopy(_clip); return; }
        JobInfoText.Text = "Nothing to paste – copy an object, an image or SVG text first.";
    }

    private void DuplicateSelected()
    {
        if (_sel is null || DesignLocked()) return;
        InsertCopy(_sel);
    }

    /// <summary>Adds an unlocked copy with a new id, offset 2 mm right/down (further if that spot is taken).</summary>
    private void InsertCopy(DesignItem source)
    {
        var c = source.DeepClone();
        c.Id = Guid.NewGuid().ToString("N");
        c.Locked = false;
        do { c.X = Math.Round(c.X + 2, 2); c.Y = Math.Round(c.Y - 2, 2); }
        while (_items.Any(i => Math.Abs(i.X - c.X) < 1e-6 && Math.Abs(i.Y - c.Y) < 1e-6));
        if (_importedGcode is not null) { _importedGcode = null; _importedGcodeName = null; }
        int idx = _sel is null ? -1 : _items.IndexOf(_sel);
        if (idx >= 0) _items.Insert(idx + 1, c); else _items.Add(c);
        ItemList.SelectedItem = c;
        JobInfoText.Text = $"Pasted \"{c.Name}\".";
    }

    private void DeleteSelected() => RemoveItem_Click(this, new RoutedEventArgs());

    private void Nudge(double dx, double dy)
    {
        if (_sel is null || DesignLocked()) return;
        if (_sel.Locked) { JobInfoText.Text = $"\"{_sel.Name}\" is locked."; return; }
        _sel.X = Math.Round(_sel.X + dx, 3);
        _sel.Y = Math.Round(_sel.Y + dy, 3);
        AfterItemEdit();
        ShowItem(_sel);
    }

    /// <summary>True when the keyboard focus is in a control that needs the key itself (text entry, sliders, lists of choices).</summary>
    private static bool FocusWantsKeys(bool arrows)
    {
        var f = Keyboard.FocusedElement as DependencyObject;
        if (f is TextBoxBase or PasswordBox) return true;
        for (var d = f; d is not null; d = System.Windows.Media.VisualTreeHelper.GetParent(d) as DependencyObject ?? LogicalTreeHelper.GetParent(d))
        {
            if (d is ComboBox { IsEditable: true } or TextBoxBase) return true;
            if (arrows && d is ComboBox or Slider or Menu or ScrollBar) return true;
            if (d is Window) break;
        }
        return false;
    }

    private bool HandleEditShortcut(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) != 0, shift = (mods & ModifierKeys.Shift) != 0, alt = (mods & ModifierKeys.Alt) != 0;
        if (alt) return false;
        if (ctrl)
        {
            if (FocusWantsKeys(false)) return false; // text fields keep their own undo/copy/paste
            switch (key)
            {
                case Key.Z when shift: Redo(); return true;
                case Key.Z: Undo(); return true;
                case Key.Y: Redo(); return true;
                case Key.C when !shift: CopySelected(); return _sel is not null;
                case Key.X when !shift: if (_sel is null) return false; CopySelected(); DeleteSelected(); return true;
                case Key.V when !shift: Paste(); return true;
                case Key.D when !shift: DuplicateSelected(); return true;
            }
        }
        if (key == Key.Delete && !ctrl && _sel is not null && !FocusWantsKeys(false)) { DeleteSelected(); return true; }
        if (key is Key.Left or Key.Right or Key.Up or Key.Down && _sel is not null && !FocusWantsKeys(true))
        {
            double step = shift ? 10 : ctrl ? 0.1 : 1;
            double dx = key == Key.Left ? -step : key == Key.Right ? step : 0;
            double dy = key == Key.Down ? -step : key == Key.Up ? step : 0; // Y up
            Nudge(dx, dy);
            return true;
        }
        return false;
    }

    // ───────────── Edit menu ─────────────

    private void EditMenu_Opened(object sender, RoutedEventArgs e)
    {
        FlushHistory();
        bool job = _grbl.IsJobRunning;
        MenuUndo.IsEnabled = !job && _undo.Count > 0;
        MenuRedo.IsEnabled = !job && _redo.Count > 0;
        MenuCopy.IsEnabled = _sel is not null;
        MenuCut.IsEnabled = MenuDelete.IsEnabled = !job && _sel is not null;
        MenuDuplicate.IsEnabled = !job && _sel is not null;
        bool canPaste = _clip is not null;
        try { canPaste |= Clipboard.ContainsImage() || Clipboard.ContainsText(); } catch { }
        MenuPaste.IsEnabled = !job && canPaste;
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => Redo();
    private void Cut_Click(object sender, RoutedEventArgs e) { CopySelected(); DeleteSelected(); }
    private void Copy_Click(object sender, RoutedEventArgs e) => CopySelected();
    private void Paste_Click(object sender, RoutedEventArgs e) => Paste();
    private void Duplicate_Click(object sender, RoutedEventArgs e) => DuplicateSelected();
    private void Delete_Click(object sender, RoutedEventArgs e) => DeleteSelected();
}
