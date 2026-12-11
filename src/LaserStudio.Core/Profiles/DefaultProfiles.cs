using LaserStudio.Core.Imaging;

namespace LaserStudio.Core.Profiles;

/// <summary>
/// Starting-point profiles. Strong-module rows marked "official" come from Hanboost's T1 Pro table; everything else
/// is extrapolated. ALL are flagged untested – run the material test grid to calibrate.
/// </summary>
public static class DefaultProfiles
{
    private const string S = "t1pro-1600mw";
    private const string W = "t1-500mw";

    private static MaterialProfile P(string id, string module, string material, string name, Operation op, double speed,
        double pmax, double pmin = 0, int passes = 1, double interval = 0.1, ImageMode mode = ImageMode.JarvisJudiceNinke, string notes = "")
        => new()
        {
            Id = id, ModuleId = module, Material = material, Name = name, Operation = op, SpeedMmMin = speed,
            PowerMaxPercent = pmax, PowerMinPercent = pmin, Passes = passes, LineIntervalMm = interval, ImageMode = mode,
            BuiltIn = true, Tested = false, Notes = notes, Created = new DateTime(2026, 12, 10),
        };

    public static IEnumerable<MaterialProfile> All()
    {
        // Strong module – 1.6 W
        yield return P("bi-s-wood-fill", S, "Wood (plywood, basswood)", "Wood – fill engrave", Operation.Fill, 500, 80, notes: "Official Hanboost value (500/800).");
        yield return P("bi-s-wood-image", S, "Wood (plywood, basswood)", "Wood – image (dither)", Operation.Image, 800, 70, interval: 0.08, mode: ImageMode.JarvisJudiceNinke, notes: "Extrapolated. Adjust gamma.");
        yield return P("bi-s-wood-gray", S, "Wood (plywood, basswood)", "Wood – photo (grayscale)", Operation.Image, 800, 70, pmin: 10, mode: ImageMode.Grayscale, notes: "Extrapolated.");
        yield return P("bi-s-wood-line", S, "Wood (plywood, basswood)", "Wood – line", Operation.Line, 400, 90, notes: "Extrapolated.");
        yield return P("bi-s-bamboo-fill", S, "Bamboo", "Bamboo – fill engrave", Operation.Fill, 600, 80, notes: "Extrapolated from wood.");
        yield return P("bi-s-card-fill", S, "Paperboard / cardboard", "Cardboard – fill engrave", Operation.Fill, 600, 70, notes: "Official (600/700). Fire risk – supervise.");
        yield return P("bi-s-paper-fill", S, "Paper / envelope", "Paper – fill engrave", Operation.Fill, 600, 40, notes: "Official (600/400).");
        yield return P("bi-s-leather-fill", S, "Real leather (chrome-free)", "Leather – fill engrave", Operation.Fill, 600, 70, notes: "Official max is 100 %; start at 70 %.");
        yield return P("bi-s-fabric-fill", S, "Fabric (cotton / denim)", "Fabric – fill engrave", Operation.Fill, 800, 40, notes: "Extrapolated.");
        yield return P("bi-s-anod-fill", S, "Anodized aluminium", "Anodized alu – fill", Operation.Fill, 300, 100, interval: 0.08, notes: "Official (300/1000).");
        yield return P("bi-s-paint-fill", S, "Painted / powder-coated metal", "Painted metal – fill", Operation.Fill, 300, 100, interval: 0.08, notes: "Extrapolated. Never galvanized.");
        // Coated metal marks all-or-nothing (the coating is removed or not), so photos need dithering, not grayscale.
        yield return P("bi-s-anod-photo", S, "Anodized aluminium", "Anodized alu – photo (dithered)", Operation.Image, 300, 100, interval: 0.08,
            mode: ImageMode.JarvisJudiceNinke, notes: "Official fill values, dithered. Dark anodizing marks light: tick Invert in the image settings.");
        yield return P("bi-s-paint-photo", S, "Painted / powder-coated metal", "Painted metal – photo (dithered)", Operation.Image, 300, 100, interval: 0.08,
            mode: ImageMode.JarvisJudiceNinke, notes: "Extrapolated, dithered. Dark paint marks light: tick Invert. Never galvanized.");
        yield return P("bi-s-acryl-fill", S, "Acrylic (dark / opaque only)", "Dark acrylic – fill", Operation.Fill, 400, 100, notes: "Official (400/1000). Clear acrylic will not engrave.");
        yield return P("bi-s-pla-fill", S, "3D print (PLA)", "PLA print – fill", Operation.Fill, 400, 100, notes: "Official (400/1000).");
        yield return P("bi-s-slate-fill", S, "Slate / dark stone", "Slate – fill", Operation.Fill, 500, 80, notes: "Extrapolated. Often needs an inverted image.");
        yield return P("bi-s-kraft-cut", S, "Kraft / tissue paper", "Thin paper – cut", Operation.Line, 200, 100, passes: 2, notes: "Only very thin paper can be cut. Fire risk.");

        // Weak module – 500 mW
        yield return P("bi-w-wood-fill", W, "Wood (light basswood / plywood)", "Wood – fill engrave", Operation.Fill, 300, 100, notes: "Extrapolated (~1/3 of the strong module's energy).");
        yield return P("bi-w-wood-image", W, "Wood (light basswood / plywood)", "Wood – image (dither)", Operation.Image, 500, 100, mode: ImageMode.JarvisJudiceNinke, notes: "Extrapolated. Light woods only.");
        yield return P("bi-w-wood-gray", W, "Wood (light basswood / plywood)", "Wood – photo (grayscale)", Operation.Image, 400, 100, pmin: 20, mode: ImageMode.Grayscale, notes: "Extrapolated.");
        yield return P("bi-w-wood-line", W, "Wood (light basswood / plywood)", "Wood – line", Operation.Line, 200, 100, notes: "Extrapolated.");
        yield return P("bi-w-card-fill", W, "Paperboard / cardboard", "Cardboard – fill engrave", Operation.Fill, 500, 90, notes: "Extrapolated.");
        yield return P("bi-w-paper-fill", W, "Paper / envelope", "Paper – fill engrave", Operation.Fill, 600, 70, notes: "Extrapolated.");
        yield return P("bi-w-leather-fill", W, "Real leather (chrome-free)", "Leather – fill engrave", Operation.Fill, 400, 100, notes: "Extrapolated.");
        yield return P("bi-w-fabric-fill", W, "Fabric (cotton / denim / felt)", "Fabric – fill engrave", Operation.Fill, 500, 70, notes: "Extrapolated.");
        yield return P("bi-w-pla-fill", W, "3D print (dark PLA)", "PLA print – fill", Operation.Fill, 250, 100, notes: "Extrapolated.");
        yield return P("bi-w-kraft-cut", W, "Kraft / tissue paper", "Thin paper – cut", Operation.Line, 100, 100, passes: 3, notes: "Extrapolated. Fire risk – supervise.");
    }
}
