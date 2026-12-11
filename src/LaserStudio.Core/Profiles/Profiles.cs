using System.Text.Json;
using System.Text.Json.Serialization;
using LaserStudio.Core.Imaging;

namespace LaserStudio.Core.Profiles;

/// <summary>One of the interchangeable laser heads of the T1 / T1 Pro.</summary>
public sealed class LaserModule
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public double OpticalWatts { get; set; }
    public int WavelengthNm { get; set; } = 445;
    /// <summary>Highest power % any job may use with this head (hard cap enforced by the controller).</summary>
    public double PowerCapPercent { get; set; } = 100;
    /// <summary>Power % used for the optional low-power framing.</summary>
    public double FramePowerPercent { get; set; } = 1;
    public string Notes { get; set; } = "";

    public override string ToString() => Name;

    public static LaserModule Weak() => new()
    {
        Id = "t1-500mw", Name = "T1 – 500 mW (weak)", OpticalWatts = 0.5, PowerCapPercent = 100, FramePowerPercent = 1,
        Notes = "Wood, leather, fabric, paper. Not for acrylic or metal.",
    };

    public static LaserModule Strong() => new()
    {
        Id = "t1pro-1600mw", Name = "T1 Pro – 1.6 W (strong)", OpticalWatts = 1.6, PowerCapPercent = 100, FramePowerPercent = 1,
        Notes = "Adds bamboo, painted metal, anodized aluminium, dark acrylic.",
    };
}

public enum Operation
{
    /// <summary>Raster engrave a bitmap.</summary>
    Image,
    /// <summary>Fill a closed vector shape with hatch lines.</summary>
    Fill,
    /// <summary>Trace vector outlines.</summary>
    Line,
}

/// <summary>A tested (or starting-point) set of parameters for a material on a specific laser module.</summary>
public sealed class MaterialProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Material { get; set; } = "";
    public string Surface { get; set; } = "";
    public string ModuleId { get; set; } = "";
    public Operation Operation { get; set; } = Operation.Image;
    public double SpeedMmMin { get; set; } = 500;
    public double PowerMinPercent { get; set; }
    public double PowerMaxPercent { get; set; } = 80;
    public int Passes { get; set; } = 1;
    /// <summary>Distance between scan lines (raster/fill) in mm. 0.1 mm = 254 DPI.</summary>
    public double LineIntervalMm { get; set; } = 0.1;
    public ImageMode ImageMode { get; set; } = ImageMode.JarvisJudiceNinke;
    public bool Bidirectional { get; set; } = true;
    /// <summary>Overscan in mm; negative = automatic from speed and acceleration.</summary>
    public double OverscanMm { get; set; } = -1;
    /// <summary>Right-to-left rows are shifted by this amount to compensate backlash/latency (calibrate with a bar test).</summary>
    public double ScanOffsetMm { get; set; }
    public double HatchAngleDeg { get; set; }
    public bool CrossHatch { get; set; }
    public bool Tested { get; set; }
    public bool BuiltIn { get; set; }
    public string Notes { get; set; } = "";
    public DateTime Created { get; set; } = DateTime.Now;
    /// <summary>Optional material preset: workpiece size, thickness and where it usually sits on the bed.</summary>
    public MaterialSetup? Setup { get; set; }
    /// <summary>Optional image adjustments (brightness, contrast, gamma, invert…) applied to images using this profile.</summary>
    public LaserStudio.Core.Imaging.ImageAdjustments? ImageAdjust { get; set; }

    [JsonIgnore] public double Dpi => LineIntervalMm > 0 ? 25.4 / LineIntervalMm : 0;

    public MaterialProfile Clone()
    {
        var c = (MaterialProfile)MemberwiseClone();
        c.Setup = Setup?.Clone();
        c.ImageAdjust = ImageAdjust?.Clone();
        return c;
    }

    public override string ToString() => Name;
}

/// <summary>Material preset stored in a profile: the workpiece and its usual position on the bed (work coordinates, mm).</summary>
public sealed class MaterialSetup
{
    public double Width { get; set; } = 40;
    public double Height { get; set; } = 30;
    public double ThicknessMm { get; set; } = 3;
    public bool Ellipse { get; set; }
    /// <summary>Lower-left corner position in machine (bed) coordinates; null = centre on the bed.</summary>
    public double? X { get; set; }
    public double? Y { get; set; }
    public MaterialSetup Clone() => (MaterialSetup)MemberwiseClone();
}

/// <summary>Validation of profile values against machine and module limits.</summary>
public static class ProfileRules
{
    /// <summary>Largest material thickness (mm) a material setup may declare.</summary>
    public const double MaxThicknessMm = 20;

    /// <summary>
    /// Full validation: laser parameters (<see cref="ValidateLaser"/>) plus the optional material setup
    /// (<see cref="ValidateSetup"/>) and image adjustments (<see cref="ValidateImageAdjust"/>).
    /// </summary>
    public static List<string> Validate(MaterialProfile p, Machine.MachineConfig m, LaserModule? module)
    {
        var e = ValidateLaser(p, m, module);
        if (p.Setup is not null) e.AddRange(ValidateSetup(p.Setup, m.TravelX, m.TravelY));
        if (p.ImageAdjust is not null) e.AddRange(ValidateImageAdjust(p.ImageAdjust));
        return e;
    }

    /// <summary>Validates only the laser parameters (speed, power, passes, interval…) against machine and module limits.</summary>
    public static List<string> ValidateLaser(MaterialProfile p, Machine.MachineConfig m, LaserModule? module)
    {
        var e = new List<string>();
        // Non-finite numbers slip through every range comparison below (NaN < x is false), so reject them first.
        if (!double.IsFinite(p.SpeedMmMin) || !double.IsFinite(p.PowerMaxPercent) || !double.IsFinite(p.PowerMinPercent)
            || !double.IsFinite(p.LineIntervalMm) || !double.IsFinite(p.OverscanMm) || !double.IsFinite(p.ScanOffsetMm)
            || !double.IsFinite(p.HatchAngleDeg))
        {
            e.Add("All numeric values must be finite numbers.");
            return e;
        }
        if (!Enum.IsDefined(p.Operation)) e.Add("Unknown operation.");
        if (!Enum.IsDefined(p.ImageMode)) e.Add("Unknown image mode.");
        if (string.IsNullOrWhiteSpace(p.Name)) e.Add("Name is required.");
        if (string.IsNullOrWhiteSpace(p.ModuleId)) e.Add("A laser module must be selected.");
        if (p.SpeedMmMin < 10) e.Add("Speed must be at least 10 mm/min.");
        else if (p.SpeedMmMin < Gcode.JobValidator.ExtremeSlowFeed && p.PowerMaxPercent >= Gcode.JobValidator.ExtremeSlowPowerFraction * 100)
            e.Add($"Speeds below {Gcode.JobValidator.ExtremeSlowFeed:0} mm/min at {Gcode.JobValidator.ExtremeSlowPowerFraction * 100:0} % power or more are refused by the job checks (near-stationary burn).");
        if (p.SpeedMmMin > m.MaxFeed) e.Add($"Speed exceeds the machine maximum of {m.MaxFeed:0} mm/min.");
        if (p.PowerMaxPercent <= 0 || p.PowerMaxPercent > 100) e.Add("Max power must be between 0 and 100 %.");
        if (p.PowerMinPercent < 0 || p.PowerMinPercent > p.PowerMaxPercent) e.Add("Min power must be between 0 and max power.");
        if (module is not null && p.PowerMaxPercent > module.PowerCapPercent) e.Add($"Max power exceeds the cap of {module.PowerCapPercent:0} % for {module.Name}.");
        if (p.Passes < 1 || p.Passes > 50) e.Add("Passes must be 1–50.");
        if (p.Operation != Operation.Line && (p.LineIntervalMm < 0.03 || p.LineIntervalMm > 1.0)) e.Add("Line interval must be 0.03–1.0 mm.");
        if (Math.Abs(p.ScanOffsetMm) > 1) e.Add("Scan offset must be within ±1 mm.");
        if (p.OverscanMm > 10) e.Add("Overscan must be ≤ 10 mm.");
        var safety = MaterialSafety.Check(p.Material + " " + p.Name);
        if (safety.Blocked) e.Add(safety.Message);
        return e;
    }

    /// <summary>Checks that a material setup is physically sensible and fits on the bed (machine / bed coordinates, mm).</summary>
    public static List<string> ValidateSetup(MaterialSetup s, double bedWidthMm = 55, double bedHeightMm = 55)
    {
        var e = new List<string>();
        if (!double.IsFinite(s.Width) || !double.IsFinite(s.Height) || s.Width <= 0 || s.Height <= 0)
            e.Add("Material width and height must be greater than 0 mm.");
        else if (s.Width > bedWidthMm + 1e-9 || s.Height > bedHeightMm + 1e-9)
            e.Add($"Material ({s.Width:0.##} × {s.Height:0.##} mm) is larger than the {bedWidthMm:0.##} × {bedHeightMm:0.##} mm bed.");
        if (!double.IsFinite(s.ThicknessMm) || s.ThicknessMm < 0 || s.ThicknessMm > MaxThicknessMm)
            e.Add($"Material thickness must be 0–{MaxThicknessMm:0} mm.");
        if (s.X is double x && (!double.IsFinite(x) || x < -1e-9 || (double.IsFinite(s.Width) && x + s.Width > bedWidthMm + 1e-9)))
            e.Add("Material X position must keep the whole piece on the bed.");
        if (s.Y is double y && (!double.IsFinite(y) || y < -1e-9 || (double.IsFinite(s.Height) && y + s.Height > bedHeightMm + 1e-9)))
            e.Add("Material Y position must keep the whole piece on the bed.");
        return e;
    }

    /// <summary>Checks image adjustment ranges (brightness/contrast −1..1, gamma 0.2..5, clip/threshold 0..255).</summary>
    public static List<string> ValidateImageAdjust(ImageAdjustments a)
    {
        var e = new List<string>();
        if (!double.IsFinite(a.Brightness) || a.Brightness < -1 || a.Brightness > 1) e.Add("Brightness must be between −1 and 1.");
        if (!double.IsFinite(a.Contrast) || a.Contrast < -1 || a.Contrast > 1) e.Add("Contrast must be between −1 and 1.");
        if (!double.IsFinite(a.Gamma) || a.Gamma < 0.2 || a.Gamma > 5) e.Add("Gamma must be between 0.2 and 5.");
        if (a.WhiteClip < 0 || a.WhiteClip > 255) e.Add("White clip must be 0–255.");
        if (a.Threshold < 0 || a.Threshold > 255) e.Add("Threshold must be 0–255.");
        return e;
    }

    /// <summary>Clamps image adjustments into their valid ranges (non-finite values become neutral). Returns true if anything changed.</summary>
    public static bool SanitizeImageAdjust(ImageAdjustments a)
    {
        bool changed = false;
        double Fix(double v, double lo, double hi, double neutral)
        {
            double r = double.IsFinite(v) ? Math.Clamp(v, lo, hi) : neutral;
            if (!r.Equals(v)) changed = true;
            return r;
        }
        a.Brightness = Fix(a.Brightness, -1, 1, 0);
        a.Contrast = Fix(a.Contrast, -1, 1, 0);
        a.Gamma = Fix(a.Gamma, 0.2, 5, 1);
        int wc = Math.Clamp(a.WhiteClip, 0, 255), th = Math.Clamp(a.Threshold, 0, 255);
        if (wc != a.WhiteClip || th != a.Threshold) changed = true;
        a.WhiteClip = wc;
        a.Threshold = th;
        return changed;
    }
}

/// <summary>
/// Advice for images on coated metal (anodized aluminium, painted or powder-coated metal, metal business cards).
/// The laser removes or bleaches the coating all-or-nothing, so laser power cannot make shades there: grayscale comes
/// out uniform, and dithering (dot density) is needed. Dark coatings mark light, so photos need Invert.
/// </summary>
public static class ImageMaterialAdvice
{
    public sealed record Advice(bool IsWarning, string Text);

    private static readonly string[] MetalWords = { "metal", "alumin", "anodi", "stainless", "steel", "brass", "copper", "titan" };

    public static bool IsCoatedMetal(string? text) =>
        !string.IsNullOrWhiteSpace(text) && MetalWords.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>Is the image engraved on metal, judged by its profile and the placed material (if any)?</summary>
    public static bool OnMetal(MaterialProfile p, string? materialKind) =>
        IsCoatedMetal(p.Material + " " + p.Name) || IsCoatedMetal(materialKind);

    public const string GrayscaleOnMetal =
        "Grayscale cannot shade coated metal: the coating is removed all-or-nothing, so the result looks uniform. "
        + "Use a dithering mode (e.g. profile \"Anodized alu – photo (dithered)\").";

    public const string InvertOnMetal =
        "On dark coated metal (e.g. black metal cards) engraved spots turn light: tick Invert, or the photo comes out as a negative.";

    public static IReadOnlyList<Advice> Check(MaterialProfile p, bool inverted, string? materialKind)
    {
        var list = new List<Advice>();
        if (p.Operation != Operation.Image || !OnMetal(p, materialKind)) return list;
        if (p.ImageMode == ImageMode.Grayscale) list.Add(new(true, GrayscaleOnMetal));
        if (!inverted) list.Add(new(false, InvertOnMetal));
        return list;
    }
}

/// <summary>Materials that must never be lasered, plus warnings.</summary>
public static class MaterialSafety
{
    public sealed record Result(bool Blocked, bool Warning, string Message);

    private static readonly (string Key, string Why)[] Blocked =
    {
        ("pvc", "PVC releases chlorine gas / hydrochloric acid – corrodes the machine and damages lungs."),
        ("vinyl", "Vinyl (PVC) releases chlorine gas."),
        ("pleather", "Faux leather is usually PVC/PU – toxic fumes."),
        ("faux leather", "Faux leather is usually PVC/PU – toxic fumes."),
        ("kunstleder", "Kunstleder ist meist PVC/PU – giftige Dämpfe."),
        ("ptfe", "PTFE/Teflon releases fluorine compounds."),
        ("teflon", "PTFE/Teflon releases fluorine compounds."),
        ("neoprene", "Neoprene releases chlorine compounds."),
        ("hdpe", "HDPE melts and catches fire."),
        ("polycarbonate", "Polycarbonate burns, discolours and releases toxic fumes."),
        ("lexan", "Polycarbonate burns, discolours and releases toxic fumes."),
        ("foam", "Foams (PU/PS) catch fire and release toxic fumes."),
        ("styrofoam", "Polystyrene foam catches fire."),
        ("galvanized", "Galvanized coatings release zinc oxide fumes."),
        ("fiberglass", "Fibreglass releases toxic fumes and glass dust."),
        ("carbon fiber", "Carbon fibre epoxy releases toxic fumes."),
    };

    private static readonly (string Key, string Why)[] Warn =
    {
        ("abs", "ABS releases hydrogen cyanide – only with strong extraction, never indoors without venting."),
        ("pcb", "FR4 / PCB fumes are toxic and copper reflects the beam."),
        ("mdf", "MDF binder releases formaldehyde – use extraction."),
        ("leather", "Use only vegetable-tanned (chrome-free) real leather."),
        ("acrylic", "Clear acrylic does not absorb 445 nm light – use dark/opaque acrylic only."),
        ("glass", "Glass passes 445 nm light and does not engrave – risk of reflections."),
        ("mirror", "Reflective surfaces can redirect the beam."),
        ("metal", "Bare metal reflects the beam; only coated/anodized metal works with diode lasers."),
        ("treated", "Treated / pressure-impregnated wood can release toxic fumes."),
    };

    public static Result Check(string text)
    {
        var t = (text ?? "").ToLowerInvariant();
        foreach (var (k, why) in Blocked)
            if (t.Contains(k)) return new Result(true, true, $"Blocked material \"{k}\": {why}");
        foreach (var (k, why) in Warn)
            if (t.Contains(k)) return new Result(false, true, why);
        return new Result(false, false, "");
    }
}

/// <summary>Persistent collection of modules and material profiles (JSON).</summary>
public sealed class ProfileLibrary
{
    public int Version { get; set; } = 1;
    public List<LaserModule> Modules { get; set; } = new();
    public List<MaterialProfile> Profiles { get; set; } = new();

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static ProfileLibrary CreateDefault()
    {
        var lib = new ProfileLibrary();
        lib.Modules.Add(LaserModule.Weak());
        lib.Modules.Add(LaserModule.Strong());
        lib.Profiles.AddRange(DefaultProfiles.All());
        return lib;
    }

    public static ProfileLibrary Load(string path)
    {
        if (!File.Exists(path))
        {
            var d = CreateDefault();
            d.Save(path);
            return d;
        }
        try
        {
            var lib = JsonSerializer.Deserialize<ProfileLibrary>(File.ReadAllText(path), Json) ?? CreateDefault();
            // Tolerate "null" lists / entries written by hand or by other tools.
            lib.Modules = (lib.Modules ?? new()).Where(m => m is not null).ToList();
            lib.Profiles = (lib.Profiles ?? new()).Where(p => p is not null).ToList();
            if (lib.Modules.Count == 0) { lib.Modules.Add(LaserModule.Weak()); lib.Modules.Add(LaserModule.Strong()); }
            // Add built-ins introduced by newer versions without touching user profiles.
            foreach (var bi in DefaultProfiles.All())
                if (!lib.Profiles.Any(p => p.Id == bi.Id)) lib.Profiles.Add(bi);
            return lib;
        }
        catch (Exception)
        {
            // Keep the broken file for the user and start fresh.
            try { File.Copy(path, path + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), true); } catch { }
            var d = CreateDefault();
            d.Save(path);
            return d;
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, path, true);
    }

    public LaserModule? Module(string id) => Modules.FirstOrDefault(m => m.Id == id);

    public IEnumerable<MaterialProfile> ForModule(string moduleId) => Profiles.Where(p => p.ModuleId == moduleId);

    public string ExportProfiles(IEnumerable<MaterialProfile> profiles) => JsonSerializer.Serialize(profiles.ToList(), Json);

    public int ImportProfiles(string json)
    {
        var list = JsonSerializer.Deserialize<List<MaterialProfile>>(json, Json) ?? new();
        int n = 0;
        foreach (var p in list)
        {
            p.BuiltIn = false;
            if (Profiles.Any(x => x.Id == p.Id)) p.Id = Guid.NewGuid().ToString("N");
            Profiles.Add(p);
            n++;
        }
        return n;
    }
}
