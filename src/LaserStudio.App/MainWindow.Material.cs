using System.Windows;
using LaserStudio.Core.Gcode;
using LaserStudio.Core.Grbl;
using LaserStudio.Core.Project;
using LaserStudio.Core.Vector;

namespace LaserStudio.App;

/// <summary>
/// The material piece: the physical workpiece placed somewhere on the 55 × 55 mm bed. The machine cannot detect it,
/// so the user enters, drags or captures (from the head position) its placement. Jobs are checked against it and
/// warn clearly when the burn path leaves it. Its position is in MACHINE (bed) coordinates: the piece lies still on the
/// bed when the work origin changes ('Set origin here', G10 from the console, the real WCO arriving after connect), so
/// it must not move with the work offset. Design items are in work coordinates (machine = work + WCO).
/// </summary>
public partial class MainWindow
{
    private MaterialPiece? _material;

    private void InitMaterialPanel()
    {
        Workspace.MaterialMoved += m => { InvalidateJob(); OnMaterialChanged(); };
        Workspace.MaterialDoubleClicked += _ => EditMaterial_Click(this, new RoutedEventArgs());
        UpdateMaterialUi();
    }

    /// <summary>Bed limits in machine coordinates (the material's frame): 0..travel.</summary>
    private (double MinX, double MinY, double MaxX, double MaxY) BedLimits() => (0, 0, Machine.TravelX, Machine.TravelY);

    /// <summary>Machine (bed) position → work coordinates with the current work offset.</summary>
    private Pt MachineToWork(Pt machine)
    {
        var off = CurrentWorkOffset();
        return new Pt(machine.X - off.X, machine.Y - off.Y);
    }

    private IEnumerable<string> ProfileMaterialKinds() => _library.Profiles.Select(p => p.Material);

    /// <summary>Sets (or clears) the material and refreshes everything that depends on it.</summary>
    private void SetMaterial(MaterialPiece? m)
    {
        _material = m;
        InvalidateJob();
        OnMaterialChanged();
    }

    private void OnMaterialChanged()
    {
        Workspace.SetMaterial(_material);
        UpdateMaterialUi();
        OnDesignChanged();
    }

    private void UpdateMaterialUi()
    {
        var m = _material;
        bool job = _grbl.IsJobRunning;
        MaterialInfo.Text = m is null
            ? "No material placed – only the bed limits are checked. Add the piece you engrave on so the job can warn when it leaves it."
            : $"{m.Name}{(string.IsNullOrEmpty(m.Kind) || m.Kind == m.Name ? "" : " · " + m.Kind)}\n" +
              $"{(m.Shape == MaterialShape.Ellipse ? "Ellipse " : "")}{F(m.Width)} × {F(m.Height)} mm · {F(m.ThicknessMm)} mm thick · margin {F(m.EdgeMarginMm)} mm\n" +
              $"lower-left X {F(m.X)} Y {F(m.Y)} (bed)";
        MaterialAddButton.Content = m is null ? "Add material…" : "Edit…";
        MaterialRemoveButton.IsEnabled = m is not null && !job;
        MaterialAddButton.IsEnabled = !job;
        MaterialLockCheck.IsEnabled = m is not null && !job;
        MaterialLockCheck.IsChecked = m?.Locked == true;
        MaterialCenterButton.IsEnabled = m is not null && !job;
        UpdateMaterialMachineButtons();
    }

    /// <summary>Head-capture and framing need a connection, a known head position and no running job.</summary>
    private void UpdateMaterialMachineButtons()
    {
        bool connected = _grbl.Link == LinkState.Connected;
        bool job = _grbl.IsJobRunning;
        bool posKnown = HeadMachinePosition() is not null;
        // Only a head at rest gives a corner: during a jog the last status report is already out of date.
        bool idle = _grbl.LastStatus?.State == MachineState.Idle;
        MaterialFromHeadLL.IsEnabled = connected && posKnown && idle && !job;
        MaterialFromHeadUR.IsEnabled = connected && posKnown && idle && !job && _material is not null;
        MaterialFrameButton.IsEnabled = connected && !job && _material is not null;
        MaterialHeadHint.Text = !connected ? "Connect to capture corners from the head position."
            : !posKnown ? "Head position unknown – wait for a status report."
            : !idle ? "Wait until the head has stopped (Idle) to capture a corner."
            : _grbl.PositionTrusted || _grbl.IsSimulator ? "Jog the head (laser off) to a corner of the piece, then capture it."
            : "⚠ Not homed: captured positions may be off. Home ($H) first for accurate corners.";
    }

    /// <summary>
    /// Current head position in WORK coordinates, read-only from the last status report (no command is sent).
    /// Null when unknown.
    /// </summary>
    private Pt? HeadWorkPosition()
    {
        var s = _grbl.LastStatus;
        if (_grbl.Link != LinkState.Connected || s is null) return null;
        if (s.WPos is { } w) return new Pt(w.X, w.Y);
        if (s.MPos is { } mp) { var off = CurrentWorkOffset(); return new Pt(mp.X - off.X, mp.Y - off.Y); }
        return null;
    }

    /// <summary>
    /// Current head position in MACHINE (bed) coordinates, read-only from the last status report (no command is sent).
    /// Null when unknown.
    /// </summary>
    private Pt? HeadMachinePosition()
    {
        var s = _grbl.LastStatus;
        if (_grbl.Link != LinkState.Connected || s is null) return null;
        if (s.MPos is { } mp) return new Pt(mp.X, mp.Y);
        if (s.WPos is { } w) { var off = CurrentWorkOffset(); return new Pt(w.X + off.X, w.Y + off.Y); }
        return null;
    }

    /// <summary>Head position for a corner capture: known, and the machine at rest (Idle). Warns and returns null otherwise.</summary>
    private Pt? HeadForCapture()
    {
        if (HeadMachinePosition() is not { } p) { Warn("The head position is not known yet."); return null; }
        if (_grbl.LastStatus?.State != MachineState.Idle)
        {
            Warn("Wait until the head has stopped (Idle) – a position captured while it moves is out of date.", "Capture corner");
            return null;
        }
        if (_wcoConfirmPending && _grbl.LastStatus?.MPos is null)
        {
            Warn("Waiting for the controller to report the current work offset (WCO).\nTry again in a moment.", "Capture corner");
            return null;
        }
        return p;
    }

    private void EditMaterial_Click(object sender, RoutedEventArgs e)
    {
        if (DesignLocked()) return;
        var (minX, minY, maxX, maxY) = BedLimits();
        var dlg = new Dialogs.MaterialDialog(_material, ProfileMaterialKinds(), minX, minY, maxX, maxY) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Result is null || DesignLocked()) return;
        SetMaterial(dlg.Result);
    }

    private void RemoveMaterial_Click(object sender, RoutedEventArgs e)
    {
        if (_material is null || DesignLocked()) return;
        if (!Confirm($"Remove the material \"{_material.Name}\"?\n\nWithout a material only the bed limits are checked.", "Remove material")) return;
        SetMaterial(null);
    }

    private void MaterialLock_Click(object sender, RoutedEventArgs e)
    {
        if (_material is null) return;
        _material.Locked = MaterialLockCheck.IsChecked == true;
        OnMaterialChanged();
    }

    private bool MaterialEditable(string what)
    {
        if (DesignLocked()) return false;
        if (_material is { Locked: true })
        {
            Warn($"The material is locked. Unlock it to {what}.", "Material locked");
            return false;
        }
        return true;
    }

    /// <summary>Head position → lower-left corner. Keeps the upper-right corner if that still leaves a valid piece, otherwise keeps the size.</summary>
    private void MaterialFromHeadLL_Click(object sender, RoutedEventArgs e)
    {
        if (HeadForCapture() is not { } p) return;
        if (!MaterialEditable("set its corner")) return;
        var (minX, minY, maxX, maxY) = BedLimits();
        if (p.X < minX - 0.01 || p.Y < minY - 0.01 || p.X > maxX + 0.01 || p.Y > maxY + 0.01) { Warn("The head is outside the bed area."); return; }
        var m = _material?.Clone() ?? new MaterialPiece { Name = "Material", Width = 30, Height = 20 };
        double urX = m.X + m.Width, urY = m.Y + m.Height;
        m.X = Math.Round(p.X, 2);
        m.Y = Math.Round(p.Y, 2);
        if (_material is not null && urX - m.X >= 1 && urY - m.Y >= 1) { m.Width = Math.Round(urX - m.X, 2); m.Height = Math.Round(urY - m.Y, 2); }
        m.Width = Math.Min(m.Width, maxX - m.X);
        m.Height = Math.Min(m.Height, maxY - m.Y);
        if (m.Width < 1 || m.Height < 1) { Warn("The head is too close to the bed edge for a material corner here."); return; }
        SetMaterial(m);
        JobInfoText.Text = $"Material lower-left set from the head: X {F(m.X)} Y {F(m.Y)}. Now jog to the upper-right corner and capture it.";
    }

    /// <summary>Head position → upper-right corner (the lower-left corner stays).</summary>
    private void MaterialFromHeadUR_Click(object sender, RoutedEventArgs e)
    {
        if (HeadForCapture() is not { } p) return;
        if (_material is null) { Warn("Capture the lower-left corner first."); return; }
        if (!MaterialEditable("set its corner")) return;
        double w = Math.Round(p.X - _material.X, 2), h = Math.Round(p.Y - _material.Y, 2);
        if (w < 1 || h < 1)
        {
            Warn("The head must be above and to the right of the lower-left corner (at least 1 mm in X and Y).", "Upper-right corner");
            return;
        }
        var m = _material.Clone();
        m.Width = w;
        m.Height = h;
        SetMaterial(m);
        JobInfoText.Text = $"Material upper-right set from the head: {F(w)} × {F(h)} mm.";
    }

    /// <summary>Moves all unlocked designs together so their combined (rotated) footprint is centred on the material.</summary>
    private void CenterDesignsOnMaterial_Click(object sender, RoutedEventArgs e)
    {
        if (_material is null || DesignLocked()) return;
        var movable = _items.Where(i => !i.Locked).ToList();
        if (movable.Count == 0) { Warn(_items.Count == 0 ? "There are no designs to center." : "All designs are locked."); return; }
        var rb = movable.Select(i => i.RotatedBounds).ToList();
        double minX = rb.Min(r => r.MinX), minY = rb.Min(r => r.MinY), maxX = rb.Max(r => r.MaxX), maxY = rb.Max(r => r.MaxY);
        var mc = MachineToWork(MaterialCenter(_material)); // designs are in work coordinates
        double dx = mc.X - (minX + maxX) / 2, dy = mc.Y - (minY + maxY) / 2;
        foreach (var it in movable) { it.X = Math.Round(it.X + dx, 2); it.Y = Math.Round(it.Y + dy, 2); }
        if (maxX - minX > _material.Width - 2 * _material.EdgeMarginMm || maxY - minY > _material.Height - 2 * _material.EdgeMarginMm)
            Warn("The designs are larger than the usable area of the material – they will extend beyond it.", "Center on material");
        if (_sel is not null) ShowItem(_sel);
        AfterItemEdit();
    }

    /// <summary>Centre of the material in machine (bed) coordinates.</summary>
    private static Pt MaterialCenter(MaterialPiece m) => new(m.X + m.Width / 2, m.Y + m.Height / 2);

    /// <summary>Traces the material outline with the laser OFF (same jog path and checks as '② Frame').</summary>
    private async void FrameMaterial_Click(object sender, RoutedEventArgs e)
    {
        if (_material is null || _grbl.IsJobRunning) return;
        if (_grbl.Link != LinkState.Connected) { Warn("Connect first."); return; }
        if (_wcoConfirmPending)
        {
            Warn("Waiting for the controller to report the current work offset (WCO).\nTry again in a moment.", "Frame material");
            return;
        }
        if (_grbl.LastStatus?.State != MachineState.Idle) { Warn("The machine must be Idle to frame."); return; }
        var m = _material;
        try
        {
            MaterialFrameButton.IsEnabled = false;
            // FrameAsync takes work coordinates and adds the WCO of the last status report – the same offset used here.
            var ll = MachineToWork(new Pt(m.X, m.Y));
            await _grbl.FrameAsync(ll.X, ll.Y, ll.X + m.Width, ll.Y + m.Height, _settings.FrameFeed);
        }
        catch (Exception ex) { Warn("Framing failed:\n" + ex.Message); }
        finally { UpdateMaterialMachineButtons(); }
    }
}
