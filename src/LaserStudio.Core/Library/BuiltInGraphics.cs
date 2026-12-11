using System.Globalization;
using System.Text;

namespace LaserStudio.Core.Library;

/// <summary>A read-only starter graphic shipped with the app.</summary>
public sealed record BuiltInGraphic(string Key, string Name, string[] Tags, string Svg);

/// <summary>
/// Starter set of simple, original line graphics (authored for Laser Studio, no third-party artwork). Every graphic is a
/// 100 × 100 user-unit drawing (wave line: 100 × 40) with a physical size in mm, using only elements the SVG importer
/// understands (path, rect, circle, ellipse, polygon, groups, transforms).
/// </summary>
public static class BuiltInGraphics
{
    public const string Category = "Built-in";

    private static string Doc(string body, double wMm = 30, double hMm = 30, string viewBox = "0 0 100 100")
        => $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{F(wMm)}mm\" height=\"{F(hMm)}mm\" viewBox=\"{viewBox}\" fill=\"none\" stroke=\"#000\" stroke-width=\"1\">{body}</svg>";

    private static string F(double v) => Math.Round(v, 2).ToString(CultureInfo.InvariantCulture);

    /// <summary>Points of a regular polygon/star outline as an SVG "points" string (SVG y down, first point at the top).</summary>
    private static string StarPoints(double cx, double cy, double rOuter, double rInner, int points)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < points * 2; i++)
        {
            double r = i % 2 == 0 ? rOuter : rInner;
            double a = (-90 + i * 180.0 / points) * Math.PI / 180;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(F(cx + r * Math.Cos(a))).Append(',').Append(F(cy + r * Math.Sin(a)));
        }
        return sb.ToString();
    }

    private static string GearPoints(double cx, double cy, double rOuter, double rRoot, int teeth)
    {
        var sb = new StringBuilder();
        double pitch = 360.0 / teeth;
        for (int t = 0; t < teeth; t++)
        {
            double c = t * pitch;
            foreach (var (frac, r) in new[] { (-0.30, rRoot), (-0.17, rOuter), (0.17, rOuter), (0.30, rRoot) })
            {
                double a = (c + frac * pitch - 90) * Math.PI / 180;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(F(cx + r * Math.Cos(a))).Append(',').Append(F(cy + r * Math.Sin(a)));
            }
        }
        return sb.ToString();
    }

    private static string Rotated(string body, int copies)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < copies; i++)
            sb.Append($"<g transform=\"rotate({F(i * 360.0 / copies)} 50 50)\">{body}</g>");
        return sb.ToString();
    }

    private static readonly Lazy<IReadOnlyList<BuiltInGraphic>> _all = new(Create);

    public static IReadOnlyList<BuiltInGraphic> All => _all.Value;

    public static BuiltInGraphic? Find(string key) => All.FirstOrDefault(g => string.Equals(g.Key, key, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<BuiltInGraphic> Create() => new List<BuiltInGraphic>
    {
        new("rounded-frame", "Rounded frame", new[] { "frame", "border", "rounded" },
            Doc("<rect x=\"4\" y=\"4\" width=\"92\" height=\"92\" rx=\"12\"/>")),

        new("double-frame", "Double frame", new[] { "frame", "border", "double" },
            Doc("<rect x=\"3\" y=\"3\" width=\"94\" height=\"94\"/><rect x=\"10\" y=\"10\" width=\"80\" height=\"80\" rx=\"4\"/>")),

        new("ornamental-corner", "Ornamental corner", new[] { "corner", "ornament", "frame", "decoration" },
            Doc("<path d=\"M5 95 V5 H95\"/><path d=\"M15 95 V30 Q15 15 30 15 H95\"/><circle cx=\"30\" cy=\"30\" r=\"6\"/>" +
                "<path d=\"M38 38 Q60 38 60 60 Q60 74 46 74 Q36 74 36 64 Q36 56 44 56\"/>")),

        new("heart", "Heart", new[] { "heart", "love", "valentine" },
            Doc("<path d=\"M50 90 C22 68 5 50 5 31 C5 15 17 6 30 6 C40 6 47 12 50 21 C53 12 60 6 70 6 C83 6 95 15 95 31 C95 50 78 68 50 90 Z\"/>")),

        new("star-5", "Five-point star", new[] { "star", "shape" },
            Doc($"<polygon points=\"{StarPoints(50, 52, 46, 18.5, 5)}\"/>")),

        new("leaf", "Leaf", new[] { "leaf", "nature", "plant" },
            Doc("<path d=\"M50 82 C16 66 16 26 50 5 C84 26 84 66 50 82 Z\"/>" +
                "<path d=\"M50 96 V20 M50 64 L36 52 M50 64 L64 52 M50 46 L39 36 M50 46 L61 36\"/>")),

        new("wave-line", "Wave line", new[] { "wave", "line", "divider", "water" },
            Doc("<path d=\"M5 20 C15 5 25 5 35 20 S55 35 65 20 S85 5 95 20\"/>", 40, 16, "0 0 100 40")),

        new("laurel-branch", "Laurel branch", new[] { "laurel", "branch", "leaves", "nature", "award" },
            Doc("<path d=\"M52 96 Q28 64 46 8\"/>" +
                "<ellipse cx=\"30\" cy=\"76\" rx=\"9\" ry=\"3.6\" transform=\"rotate(-35 30 76)\"/>" +
                "<ellipse cx=\"52\" cy=\"72\" rx=\"9\" ry=\"3.6\" transform=\"rotate(-145 52 72)\"/>" +
                "<ellipse cx=\"25\" cy=\"58\" rx=\"9\" ry=\"3.6\" transform=\"rotate(-45 25 58)\"/>" +
                "<ellipse cx=\"46\" cy=\"52\" rx=\"9\" ry=\"3.6\" transform=\"rotate(-140 46 52)\"/>" +
                "<ellipse cx=\"26\" cy=\"40\" rx=\"8\" ry=\"3.2\" transform=\"rotate(-55 26 40)\"/>" +
                "<ellipse cx=\"46\" cy=\"34\" rx=\"8\" ry=\"3.2\" transform=\"rotate(-130 46 34)\"/>" +
                "<ellipse cx=\"32\" cy=\"23\" rx=\"7\" ry=\"2.8\" transform=\"rotate(-65 32 23)\"/>" +
                "<ellipse cx=\"49\" cy=\"18\" rx=\"7\" ry=\"2.8\" transform=\"rotate(-120 49 18)\"/>")),

        new("compass-rose", "Compass rose", new[] { "compass", "rose", "map", "travel", "nautical" },
            Doc("<circle cx=\"50\" cy=\"50\" r=\"42\"/><circle cx=\"50\" cy=\"50\" r=\"3\"/>" +
                "<polygon points=\"50,4 57,43 96,50 57,57 50,96 43,57 4,50 43,43\"/>" +
                "<polygon points=\"71.2,28.8 54,50 71.2,71.2 50,54 28.8,71.2 46,50 28.8,28.8 50,46\"/>")),

        new("sun", "Sun", new[] { "sun", "sky", "weather", "summer" },
            Doc("<circle cx=\"50\" cy=\"50\" r=\"20\"/>" + Rotated("<path d=\"M50 24 V8\"/>", 12))),

        new("snowflake", "Snowflake", new[] { "snowflake", "winter", "christmas", "snow" },
            Doc(Rotated("<path d=\"M50 50 V6 M50 20 L41 11 M50 20 L59 11 M50 33 L42 26 M50 33 L58 26\"/>", 6))),

        new("arrow", "Arrow", new[] { "arrow", "direction", "sign" },
            Doc("<polygon points=\"5,42 62,42 62,24 95,50 62,76 62,58 5,58\"/>")),

        new("paw-print", "Paw print", new[] { "paw", "pet", "dog", "cat", "animal" },
            Doc("<path d=\"M50 92 C30 92 21 80 27 67 C32 57 41 52 50 52 C59 52 68 57 73 67 C79 80 70 92 50 92 Z\"/>" +
                "<ellipse cx=\"21\" cy=\"44\" rx=\"8\" ry=\"11\" transform=\"rotate(-25 21 44)\"/>" +
                "<ellipse cx=\"39\" cy=\"24\" rx=\"8\" ry=\"12\" transform=\"rotate(-8 39 24)\"/>" +
                "<ellipse cx=\"61\" cy=\"24\" rx=\"8\" ry=\"12\" transform=\"rotate(8 61 24)\"/>" +
                "<ellipse cx=\"79\" cy=\"44\" rx=\"8\" ry=\"11\" transform=\"rotate(25 79 44)\"/>")),

        new("mountains", "Mountain silhouette", new[] { "mountain", "landscape", "nature", "outdoor" },
            Doc("<path d=\"M3 86 L35 24 L50 50 L66 30 L97 86 Z\"/><path d=\"M27 40 L35 24 L43 40 L39 37 L35 42 L31 37 Z\"/>")),

        new("monogram-frame", "Monogram frame", new[] { "monogram", "frame", "oval", "initials" },
            Doc("<ellipse cx=\"50\" cy=\"50\" rx=\"36\" ry=\"45\"/><ellipse cx=\"50\" cy=\"50\" rx=\"30\" ry=\"39\"/>" +
                "<path d=\"M3 50 L8 45 L13 50 L8 55 Z M87 50 L92 45 L97 50 L92 55 Z\"/>")),

        new("gear", "Gear", new[] { "gear", "cog", "machine", "technical" },
            Doc($"<polygon points=\"{GearPoints(50, 50, 46, 37, 12)}\"/><circle cx=\"50\" cy=\"50\" r=\"12\"/>")),
    };
}
