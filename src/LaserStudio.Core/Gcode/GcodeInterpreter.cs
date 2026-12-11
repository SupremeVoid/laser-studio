using System.Globalization;

namespace LaserStudio.Core.Gcode;

public readonly record struct Pt(double X, double Y)
{
    public static Pt operator +(Pt a, Pt b) => new(a.X + b.X, a.Y + b.Y);
    public static Pt operator -(Pt a, Pt b) => new(a.X - b.X, a.Y - b.Y);
    public static Pt operator *(Pt a, double k) => new(a.X * k, a.Y * k);
    public double Length => Math.Sqrt(X * X + Y * Y);
    public static double Dist(Pt a, Pt b) => (a - b).Length;
}

public enum LaserMode { Off, Constant /*M3*/, Dynamic /*M4*/ }

/// <summary>A straight move (arcs are flattened) or dwell produced by interpreting a G-code program.</summary>
public readonly record struct MotionSegment(
    int Line, bool Rapid, Pt From, Pt To, double Feed, double S, LaserMode Mode, double DwellSeconds = 0)
{
    public double Length => Pt.Dist(From, To);
    /// <summary>True when this segment emits laser light (feed move, laser mode on, S &gt; 0).</summary>
    public bool Burns => !Rapid && Mode != LaserMode.Off && S > 0 && Length > 0;
}

public sealed class GcodeWord
{
    public char Letter { get; init; }
    public double Value { get; init; }
    public string Text { get; init; } = "";
}

/// <summary>
/// Minimal, strict GRBL-style G-code interpreter used for preview, bounds checking, time estimation,
/// validation and the built-in simulator. Unknown commands are reported, never silently dropped.
/// </summary>
public sealed class GcodeInterpreter
{
    public Pt Position { get; private set; }
    public Pt Offset { get; private set; } // G92 offset (machine = work + offset)
    public bool Absolute { get; private set; } = true;
    public bool Inches { get; private set; }
    public bool RapidMode { get; private set; } = true; // G0 is default motion mode after reset
    public int MotionMode { get; private set; } // 0,1,2,3
    public double Feed { get; private set; }
    public double S { get; private set; }
    public LaserMode Laser { get; private set; } = LaserMode.Off;
    public double ArcTolerance { get; set; } = 0.002;

    public List<string> Problems { get; } = new();

    public GcodeInterpreter(Pt start = default) { Position = start; }

    /// <summary>Copy of the full modal state (problems list is not copied).</summary>
    public GcodeInterpreter Clone() => new(Position)
    {
        Offset = Offset, Absolute = Absolute, Inches = Inches, RapidMode = RapidMode, MotionMode = MotionMode,
        Feed = Feed, S = S, Laser = Laser, ArcTolerance = ArcTolerance,
    };

    /// <summary>Moves the tracked position without changing modal state (used after jogging / homing).</summary>
    public void SetPosition(Pt machinePos) => Position = machinePos;

    /// <summary>Sets the work offset directly (machine = work + offset).</summary>
    public void SetOffset(Pt offset) => Offset = offset;

    public static string StripComments(string line)
    {
        var sb = new System.Text.StringBuilder(line.Length);
        bool paren = false;
        foreach (var ch in line)
        {
            if (paren) { if (ch == ')') paren = false; continue; }
            if (ch == '(') { paren = true; continue; }
            if (ch == ';') break;
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    public static bool TryParseWords(string code, out List<GcodeWord> words, out string? error)
    {
        words = new List<GcodeWord>();
        error = null;
        int i = 0;
        code = code.ToUpperInvariant();
        while (i < code.Length)
        {
            char c = code[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c < 'A' || c > 'Z') { error = $"Unexpected character '{c}'"; return false; }
            int start = ++i;
            while (i < code.Length && (char.IsDigit(code[i]) || code[i] == '.' || code[i] == '-' || code[i] == '+' || code[i] == ' ')) i++;
            var num = code[start..i].Replace(" ", "");
            if (!double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            { error = $"Bad number for word {c}"; return false; }
            words.Add(new GcodeWord { Letter = c, Value = v, Text = c + num });
        }
        return true;
    }

    /// <summary>Interprets one line. Returns the motion produced (zero, one or many segments for arcs).</summary>
    public IEnumerable<MotionSegment> Execute(string rawLine, int lineIndex)
    {
        var line = StripComments(rawLine);
        if (line.Length == 0) yield break;
        if (line[0] == '$' || line[0] == '%') yield break; // system commands are not motion

        if (!TryParseWords(line, out var words, out var err))
        {
            Problems.Add($"Line {lineIndex + 1}: {err}");
            yield break;
        }

        double? x = null, y = null, i = null, j = null, r = null, p = null, l = null;
        string? otherAxis = null; // first Z/A/B/C word on the line (this machine is XY-only)
        bool g92 = false, g4 = false, g53 = false, g10 = false;
        int? newMotion = null;
        double unit = 1;

        foreach (var w in words)
        {
            switch (w.Letter)
            {
                case 'G':
                    {
                        var g = w.Value;
                        if (g == 0 || g == 1 || g == 2 || g == 3) newMotion = (int)g;
                        else if (g == 4) g4 = true;
                        else if (g == 20) Inches = true;
                        else if (g == 21) Inches = false;
                        else if (g == 90) Absolute = true;
                        else if (g == 91) Absolute = false;
                        else if (g == 92) g92 = true;
                        else if (g == 53) g53 = true;
                        else if (g == 10) g10 = true;
                        else if (g == 17 || g == 94 || g == 54 || g == 40 || g == 49 || g == 80) { }
                        else Problems.Add($"Line {lineIndex + 1}: G{g} is not supported by Laser Studio.");
                        break;
                    }
                case 'M':
                    {
                        var m = w.Value;
                        if (m == 3) Laser = LaserMode.Constant;
                        else if (m == 4) Laser = LaserMode.Dynamic;
                        else if (m == 5) Laser = LaserMode.Off;
                        else if (m == 2 || m == 30) Laser = LaserMode.Off;
                        else if (m == 7 || m == 8 || m == 9) { }
                        else Problems.Add($"Line {lineIndex + 1}: M{m} is not supported by Laser Studio.");
                        break;
                    }
                case 'X': x = w.Value; break;
                case 'Y': y = w.Value; break;
                case 'Z':
                case 'A':
                case 'B':
                case 'C':
                    // The firmware may still have these axes configured and would spend real time executing the move
                    // while the laser stays enabled – a stationary burn the XY preview cannot show. Never accept them.
                    otherAxis ??= w.Text;
                    Problems.Add($"Line {lineIndex + 1}: axis word {w.Text} is not allowed – the T1 Pro is an XY-only laser (non-XY motion would burn in place).");
                    break;
                case 'I': i = w.Value; break;
                case 'J': j = w.Value; break;
                case 'R': r = w.Value; break;
                case 'P': p = w.Value; break;
                case 'L': l = w.Value; break;
                case 'F': Feed = w.Value; break;
                case 'S': S = w.Value; break;
                case 'N': break;
                default:
                    Problems.Add($"Line {lineIndex + 1}: word {w.Text} is not supported.");
                    break;
            }
        }
        unit = Inches ? 25.4 : 1.0;

        if (g4)
        {
            yield return new MotionSegment(lineIndex, true, Position, Position, Feed, S, Laser, p ?? 0);
            yield break;
        }

        if (g10)
        {
            // G10 L2 P1: set G54 offset to given machine values; G10 L20 P1: make current position the given work coords.
            if (p is not 1 && p is not 0) { Problems.Add($"Line {lineIndex + 1}: only G54 (P1) is supported."); yield break; }
            if (l == 2) Offset = new Pt(x.HasValue ? x.Value * unit : Offset.X, y.HasValue ? y.Value * unit : Offset.Y);
            else if (l == 20) Offset = new Pt(x.HasValue ? Position.X - x.Value * unit : Offset.X, y.HasValue ? Position.Y - y.Value * unit : Offset.Y);
            else Problems.Add($"Line {lineIndex + 1}: G10 needs L2 or L20.");
            yield break;
        }

        if (g92)
        {
            // Set current position as given work coordinates.
            var wx = x.HasValue ? x.Value * unit : Position.X - Offset.X;
            var wy = y.HasValue ? y.Value * unit : Position.Y - Offset.Y;
            Offset = new Pt(Position.X - wx, Position.Y - wy);
            yield break;
        }

        if (newMotion.HasValue) MotionMode = newMotion.Value;
        bool arcWords = i.HasValue || j.HasValue || r.HasValue;
        if (!x.HasValue && !y.HasValue)
        {
            if (arcWords)
                Problems.Add(MotionMode is 2 or 3
                    ? $"Line {lineIndex + 1}: arc (G{MotionMode}) without an X/Y end point (error 26 on GRBL)."
                    : $"Line {lineIndex + 1}: I/J/R words without an arc move (error 36 on GRBL).");
            if (otherAxis is not null && MotionMode != 0 && Laser != LaserMode.Off && S > 0)
                Problems.Add($"Line {lineIndex + 1}: feed move with the laser on but no X/Y travel ({otherAxis}) – stationary burn / fire risk.");
            yield break;
        }
        if (arcWords && MotionMode is 0 or 1)
            Problems.Add($"Line {lineIndex + 1}: I/J/R words are only valid with G2/G3 (error 36 on GRBL).");

        Pt target;
        if (g53)
            target = new Pt(x.HasValue ? x.Value * unit : Position.X, y.HasValue ? y.Value * unit : Position.Y);
        else if (Absolute)
            target = new Pt(x.HasValue ? x.Value * unit + Offset.X : Position.X, y.HasValue ? y.Value * unit + Offset.Y : Position.Y);
        else
            target = new Pt(Position.X + (x ?? 0) * unit, Position.Y + (y ?? 0) * unit);

        var feedMm = Feed * unit;
        if (MotionMode == 0 || MotionMode == 1)
        {
            if (MotionMode == 1 && Feed <= 0) Problems.Add($"Line {lineIndex + 1}: feed move without F (error 22 on GRBL).");
            if (MotionMode == 1 && otherAxis is not null && Laser != LaserMode.Off && S > 0 && Pt.Dist(Position, target) < 1e-9)
                Problems.Add($"Line {lineIndex + 1}: feed move with the laser on but no X/Y travel ({otherAxis}) – stationary burn / fire risk.");
            var seg = new MotionSegment(lineIndex, MotionMode == 0, Position, target, feedMm, S, Laser);
            Position = target;
            yield return seg;
        }
        else
        {
            if (Feed <= 0) Problems.Add($"Line {lineIndex + 1}: arc move without F (error 22 on GRBL).");
            foreach (var s in Arc(lineIndex, target, i, j, r, unit, MotionMode == 2, feedMm)) yield return s;
            Position = target;
        }
    }

    private IEnumerable<MotionSegment> Arc(int lineIndex, Pt target, double? i, double? j, double? r, double unit, bool cw, double feed)
    {
        var start = Position;
        Pt center;
        if (r.HasValue)
        {
            double rad = r.Value * unit;
            var d = target - start;
            if (d.Length < 1e-6)
            {
                // GRBL cannot construct a radius-format arc whose end point equals its start (error 33).
                Problems.Add($"Line {lineIndex + 1}: invalid arc target – radius-format arc ends where it starts (error 33 on GRBL).");
                yield break;
            }
            double h2 = rad * rad - d.X * d.X / 4 - d.Y * d.Y / 4;
            if (h2 < 0) { Problems.Add($"Line {lineIndex + 1}: invalid arc radius."); h2 = 0; }
            // Same construction as GRBL's gc_execute_line (h_x2_div_d = sqrt(4r^2 - d^2) / d).
            double hx = -2 * Math.Sqrt(h2) / Math.Max(d.Length, 1e-9);
            if (!cw) hx = -hx;
            if (rad < 0) hx = -hx;
            center = new Pt(start.X + 0.5 * (d.X - d.Y * hx), start.Y + 0.5 * (d.Y + d.X * hx));
        }
        else center = new Pt(start.X + (i ?? 0) * unit, start.Y + (j ?? 0) * unit);

        double radius = Pt.Dist(start, center);
        if (!r.HasValue)
        {
            // GRBL's radius consistency check for offset-format arcs (gc_execute_line, error 33).
            double deltaR = Math.Abs(Pt.Dist(target, center) - radius);
            if (deltaR > 0.005 && (deltaR > 0.5 || deltaR > 0.001 * radius))
            {
                Problems.Add($"Line {lineIndex + 1}: invalid arc target – end point is not on the arc (error 33 on GRBL).");
                yield break;
            }
        }
        double a0 = Math.Atan2(start.Y - center.Y, start.X - center.X);
        double a1 = Math.Atan2(target.Y - center.Y, target.X - center.X);
        double sweep = a1 - a0;
        if (cw) { if (sweep >= -1e-9) sweep -= 2 * Math.PI; }
        else { if (sweep <= 1e-9) sweep += 2 * Math.PI; }

        double maxStep = radius > ArcTolerance ? 2 * Math.Acos(Math.Max(-1, 1 - ArcTolerance / radius)) : Math.PI / 8;
        int n = Math.Max(1, (int)Math.Ceiling(Math.Abs(sweep) / Math.Max(maxStep, 1e-3)));
        n = Math.Min(n, 2000);
        var prev = start;
        for (int k = 1; k <= n; k++)
        {
            var a = a0 + sweep * k / n;
            var pt = k == n ? target : new Pt(center.X + radius * Math.Cos(a), center.Y + radius * Math.Sin(a));
            yield return new MotionSegment(lineIndex, false, prev, pt, feed, S, Laser);
            prev = pt;
        }
    }

    /// <summary>Interprets a whole program.</summary>
    public static (List<MotionSegment> Segments, List<string> Problems) Run(IReadOnlyList<string> lines, Pt start = default)
    {
        var it = new GcodeInterpreter(start);
        var segs = new List<MotionSegment>(lines.Count);
        for (int k = 0; k < lines.Count; k++) segs.AddRange(it.Execute(lines[k], k));
        return (segs, it.Problems);
    }
}
