using LaserStudio.Core.Gcode;
using LaserStudio.Core.Imaging;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Profiles;
using LaserStudio.Core.Vector;

namespace LaserStudio.Core.Project;

/// <summary>An object on the work area: image or vector artwork with placement and an assigned profile.</summary>
public abstract class DesignItem
{
    /// <summary>Stable id (used by project files and selection).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    /// <summary>Lower-left corner in work coordinates (mm).</summary>
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 20;
    public double Height { get; set; } = 20;
    public bool LockAspect { get; set; } = true;
    public bool MirrorX { get; set; }
    public bool MirrorY { get; set; }
    /// <summary>False = excluded from the job (still shown, greyed out).</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Locked items cannot be moved, resized, rotated or edited until unlocked.</summary>
    public bool Locked { get; set; }
    /// <summary>
    /// Free rotation in degrees, counter-clockwise, about the centre of the unrotated box X,Y,Width,Height.
    /// </summary>
    public double RotationDeg { get; set; }
    public MaterialProfile Profile { get; set; } = new();
    public abstract double NativeAspect { get; }
    /// <summary>Unrotated box X, Y, Width, Height.</summary>
    public Rect Bounds => new(X, Y, X + Width, Y + Height);
    /// <summary>Centre of the unrotated box (the rotation pivot).</summary>
    public Pt Center => new(X + Width / 2, Y + Height / 2);
    /// <summary>Axis-aligned bounding box of the box after <see cref="RotationDeg"/> (equals <see cref="Bounds"/> at 0°).</summary>
    public Rect RotatedBounds => GeometryOps.RotatedBounds(Bounds, RotationDeg);
    /// <summary>True when <see cref="RotationDeg"/> is not a whole number of turns.</summary>
    public bool IsRotated => GeometryOps.NormalizeDeg(RotationDeg) != 0;

    /// <summary>
    /// Independent copy (same <see cref="Id"/>) for undo snapshots, copy/paste and background builds. Immutable payloads
    /// (the decoded image and the original file bytes) are shared; everything editable is copied.
    /// </summary>
    public DesignItem DeepClone()
    {
        DesignItem c = this switch
        {
            ImageItem img => new ImageItem
            {
                Source = img.Source, SourceBytes = img.SourceBytes, SourceFileName = img.SourceFileName, Adjust = img.Adjust.Clone(),
            },
            VectorItem v => new VectorItem
            {
                Paths = v.Paths.Select(p => new Polyline(p.Points, p.Closed)).ToList(),
                Shape = v.Shape?.Clone(), SourceSvg = v.SourceSvg, TextSpecJson = v.TextSpecJson,
            },
            _ => throw new NotSupportedException(GetType().Name),
        };
        c.Id = Id; c.Name = Name; c.X = X; c.Y = Y; c.Width = Width; c.Height = Height; c.LockAspect = LockAspect;
        c.MirrorX = MirrorX; c.MirrorY = MirrorY; c.Enabled = Enabled; c.Locked = Locked; c.RotationDeg = RotationDeg;
        c.Profile = Profile.Clone();
        return c;
    }
}

public sealed class ImageItem : DesignItem
{
    public required GrayImage Source { get; init; }
    /// <summary>Original file bytes (PNG/JPG/BMP…) so a project file can embed the image losslessly.</summary>
    public byte[]? SourceBytes { get; set; }
    public string? SourceFileName { get; set; }
    public ImageAdjustments Adjust { get; set; } = new();
    public override double NativeAspect => (double)Source.Width / Source.Height;
}

public sealed class VectorItem : DesignItem
{
    /// <summary>Artwork in its native units (mm, Y up). Fitted into the item bounds when generating.</summary>
    public required List<Polyline> Paths { get; init; }
    /// <summary>Set for parametric shapes so they stay re-editable; Paths are regenerated from it.</summary>
    public ShapeSpec? Shape { get; set; }
    /// <summary>Original SVG text for imported SVGs (embedded in project files).</summary>
    public string? SourceSvg { get; set; }
    /// <summary>Original text parameters for text items (font, size, string) as free-form JSON; null otherwise.</summary>
    public string? TextSpecJson { get; set; }
    public override double NativeAspect
    {
        get
        {
            if (ShapeBox() is { } sb) return sb.Width / sb.Height;
            var b = GeometryOps.Bounds(Paths);
            return b.Height > 1e-9 ? b.Width / b.Height : 1;
        }
    }

    /// <summary>
    /// The local box of a parametric shape (0..Shape.Width × 0..Shape.Height), or null when this is not a shape (or a
    /// line, whose box is its own bounds). A rounded/chamfered polygon or star does not reach the edges of its box, so
    /// the box, not the outline's bounds, is what maps onto the item box – preview, canvas and burn then match and
    /// the corner radii stay exact (no stretching).
    /// </summary>
    private Rect? ShapeBox() =>
        Shape is { Kind: not ShapeKind.Line } s && double.IsFinite(s.Width) && double.IsFinite(s.Height) && s.Width > 1e-9 && s.Height > 1e-9
            ? new Rect(0, 0, s.Width, s.Height)
            : null;

    /// <summary>Artwork fitted (and mirrored) into the UNROTATED box. See <see cref="PlacedRotated"/> for the burned geometry.</summary>
    public List<Polyline> Placed() => ShapeBox() is { } sb
        ? GeometryOps.Fit(Paths, sb, Bounds, MirrorX, MirrorY)
        : GeometryOps.Fit(Paths, Bounds, MirrorX, MirrorY);

    /// <summary>Artwork as it is burned: fitted, mirrored, then rotated by <see cref="DesignItem.RotationDeg"/> about the box centre.</summary>
    public List<Polyline> PlacedRotated()
    {
        var placed = Placed();
        return IsRotated ? GeometryOps.Rotate(placed, RotationDeg, Center) : placed;
    }
}

public enum MaterialShape { Rectangle, Ellipse }

/// <summary>
/// The physical workpiece the user placed somewhere on the 55 × 55 mm bed. The machine cannot detect it, so position
/// and size come from the user (typed, dragged or captured from the head position). Burns outside it trigger warnings.
/// <para>
/// Its position is in MACHINE (bed) coordinates, 0..travel: the piece lies still on the bed when the work origin
/// (WCO) changes, so it must not move with it. Design items are in work coordinates (machine = work + WCO).
/// </para>
/// </summary>
public sealed class MaterialPiece
{
    public string Name { get; set; } = "Material";
    /// <summary>Material type, e.g. "Wood (plywood, basswood)" – matches MaterialProfile.Material.</summary>
    public string Kind { get; set; } = "";
    public MaterialShape Shape { get; set; } = MaterialShape.Rectangle;
    /// <summary>Lower-left corner in MACHINE (bed) coordinates (mm), unrotated box.</summary>
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 40;
    public double Height { get; set; } = 30;
    public double ThicknessMm { get; set; } = 3;
    /// <summary>Keep burns this far inside the material edge (mm).</summary>
    public double EdgeMarginMm { get; set; } = 0.5;
    public bool Locked { get; set; }
    public Rect Bounds => new(X, Y, X + Width, Y + Height);
    public MaterialPiece Clone() => (MaterialPiece)MemberwiseClone();
}

public sealed class BuiltJob
{
    public required List<string> Lines { get; init; }
    public required JobAnalysis Analysis { get; init; }
    public required ValidationReport Report { get; init; }
    public bool DryRun { get; init; }
    /// <summary>Burns vs. the placed material, computed from the REAL program (also for dry runs). Null when no material was given.</summary>
    public MaterialReport? MaterialReport { get; init; }
}

/// <summary>Combines design items into one validated program.</summary>
public static class JobBuilder
{
    public static List<string> Generate(IEnumerable<DesignItem> items, MachineConfig m, string name, bool returnToOrigin, Pt workOffset)
    {
        var w = new GcodeWriter();
        w.Header(name);
        foreach (var it in items.Where(i => i.Enabled))
        {
            var p = it.Profile;
            w.Comment($"{it.Name} – {p.Name}");
            switch (it)
            {
                case ImageItem img:
                    {
                        var src = img.Source;
                        if (img.MirrorX) src = src.FlipHorizontal();
                        if (img.MirrorY) src = src.FlipVertical();
                        double rx = img.X, ry = img.Y, rw = img.Width, rh = img.Height;
                        if (img.IsRotated) (src, rx, ry, rw, rh) = RotateImage(src, img, p.LineIntervalMm);
                        RasterGenerator.Generate(w, src, new RasterOptions
                        {
                            X = rx, Y = ry, WidthMm = rw, HeightMm = rh,
                            LineIntervalMm = p.LineIntervalMm, SpeedMmMin = p.SpeedMmMin,
                            PowerMinPercent = p.PowerMinPercent, PowerMaxPercent = p.PowerMaxPercent,
                            Passes = p.Passes, Bidirectional = p.Bidirectional, OverscanMm = p.OverscanMm,
                            ScanOffsetMm = p.ScanOffsetMm, Mode = p.ImageMode, Adjust = img.Adjust,
                            ClampMinX = -workOffset.X, ClampMaxX = m.TravelX - workOffset.X,
                        }, m);
                        break;
                    }
                case VectorItem vec:
                    {
                        var placed = vec.PlacedRotated();
                        var vo = new VectorOptions
                        {
                            SpeedMmMin = p.SpeedMmMin, PowerPercent = p.PowerMaxPercent, Passes = p.Passes,
                            LineIntervalMm = p.LineIntervalMm, HatchAngleDeg = p.HatchAngleDeg, CrossHatch = p.CrossHatch,
                        };
                        if (p.Operation == Operation.Fill) VectorGenerator.GenerateFill(w, placed, vo, m);
                        else VectorGenerator.GenerateLines(w, placed, vo, m);
                        break;
                    }
            }
        }
        w.Footer(returnToOrigin);
        return JobValidator.Clean(w.Lines);
    }

    /// <summary>
    /// Rotates an image item's (already mirrored) source by its RotationDeg on a square-pixel grid and returns the
    /// rotated image plus the raster rectangle (its rotated AABB, centred on the item centre). The corners outside the
    /// artwork are masked as "no burn".
    /// </summary>
    private static (GrayImage Src, double X, double Y, double W, double H) RotateImage(GrayImage src, ImageItem img, double lineInterval)
    {
        double w = Math.Max(1e-6, img.Width), h = Math.Max(1e-6, img.Height);
        // Square pixels: keep the source resolution, but no finer than half the line interval (the raster resamples
        // to the line interval anyway) and never more than ~4000 px on the long side.
        double pitch = Math.Min(w / src.Width, h / src.Height);
        if (lineInterval > 0) pitch = Math.Max(pitch, lineInterval / 2);
        pitch = Math.Max(pitch, Math.Max(w, h) / 4000);
        int nw = Math.Max(1, (int)Math.Round(w / pitch)), nh = Math.Max(1, (int)Math.Round(h / pitch));
        if (nw != src.Width || nh != src.Height) src = src.Resample(nw, nh);
        // Rounding nw/nh can make the grid slightly non-square; use the mean pitch for placement.
        double px = (w / nw + h / nh) / 2;
        var rot = src.Rotate(img.RotationDeg);
        var c = img.Center;
        double rw = rot.Width * px, rh = rot.Height * px;
        return (rot, c.X - rw / 2, c.Y - rh / 2, rw, rh);
    }

    /// <summary>Validates and prepares a program (original signature; no material, start at work 0,0).</summary>
    public static BuiltJob Build(IReadOnlyList<string> lines, MachineConfig m, Pt workOffset, double maxSAllowed, bool positionTrusted, bool dryRun)
        => Build(lines, m, workOffset, maxSAllowed, positionTrusted, dryRun, material: null, startPosition: null);

    /// <param name="material">
    /// The material placed on the bed, in MACHINE (bed) coordinates; burns are converted with machine = work +
    /// <paramref name="workOffset"/> before they are compared. When given, burns outside it (shrunk by
    /// its edge margin) produce a prominent warning, burns that miss it entirely an error, and
    /// <see cref="BuiltJob.MaterialReport"/> is filled. Null = no material placed (only the bed limits are checked).
    /// </param>
    /// <param name="startPosition">
    /// Where the head really is, in WORK coordinates (MPos − WCO), when known. The first move is analysed from here
    /// instead of from work 0,0. It is clamped into the machine travel so the head's own current position can never by
    /// itself fail the bounds check; every move of the program is still checked. Null = unknown → (0,0).
    /// </param>
    public static BuiltJob Build(IReadOnlyList<string> lines, MachineConfig m, Pt workOffset, double maxSAllowed, bool positionTrusted, bool dryRun,
        MaterialPiece? material, Pt? startPosition = null)
    {
        // Every job (generated or imported) starts with the safe modal preamble, which is both analysed and streamed,
        // so the controller state left by the console or a previous program cannot change what the program does.
        var clean = JobValidator.WithSafePreamble(JobValidator.Clean(lines));
        var start = ClampStart(startPosition, m, workOffset);
        // Validate the REAL program (bounds, power, material) even for dry runs; then strip the laser.
        var analysis = TimeEstimator.Analyze(clean, m, start);
        var report = JobValidator.Validate(clean, analysis, m, workOffset, maxSAllowed, positionTrusted);
        MaterialReport? mat = null;
        if (material != null)
        {
            mat = MaterialCheck.Analyze(analysis, material, workOffset);
            MaterialCheck.AddIssues(report, mat);
        }
        else report.Info("No material placed – the bed limits are the only check.");
        if (dryRun)
        {
            var dry = JobValidator.MakeDryRun(clean);
            var dryAnalysis = TimeEstimator.Analyze(dry, m, start);
            report.Info("DRY RUN: all laser commands replaced by M5 / S0 – the head moves, the laser stays off.");
            return new BuiltJob { Lines = dry, Analysis = dryAnalysis, Report = report, DryRun = true, MaterialReport = mat };
        }
        return new BuiltJob { Lines = clean, Analysis = analysis, Report = report, DryRun = false, MaterialReport = mat };
    }

    /// <summary>Real start position in work coordinates, clamped into the machine travel; (0,0) when unknown or invalid.</summary>
    public static Pt ClampStart(Pt? startPosition, MachineConfig m, Pt workOffset)
    {
        if (startPosition is not { } s || !double.IsFinite(s.X) || !double.IsFinite(s.Y)) return default;
        double x = Math.Clamp(s.X, -workOffset.X, Math.Max(-workOffset.X, m.TravelX - workOffset.X));
        double y = Math.Clamp(s.Y, -workOffset.Y, Math.Max(-workOffset.Y, m.TravelY - workOffset.Y));
        return new Pt(x, y);
    }
}
