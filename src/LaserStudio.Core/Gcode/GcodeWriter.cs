using System.Globalization;
using System.Text;

namespace LaserStudio.Core.Gcode;

/// <summary>
/// Emits compact, GRBL-friendly G-code: modal G0/G1, X/Y/S/F only when changed, invariant culture,
/// every line ≤ 80 characters. Coordinates are in mm, work coordinates.
/// </summary>
public sealed class GcodeWriter
{
    private readonly List<string> _lines = new();
    private int _motion = -1;
    private double? _x, _y, _s, _f;
    private readonly int _decimals;

    public GcodeWriter(int decimals = 3) { _decimals = decimals; }

    public IReadOnlyList<string> Lines => _lines;
    /// <summary>
    /// Last commanded position, with unknown axes reported as 0. Only suitable as an ordering heuristic –
    /// use <see cref="KnownPosition"/> for any decision about how to move.
    /// </summary>
    public Gcode.Pt Position => new(_x ?? 0, _y ?? 0);

    /// <summary>Last commanded position, or null while it is unknown (after <see cref="Header"/> or <see cref="Raw"/>).</summary>
    public Gcode.Pt? KnownPosition => _x is { } x && _y is { } y ? new Gcode.Pt(x, y) : null;

    private string Num(double v)
    {
        var r = Math.Round(v, _decimals);
        if (r == 0) r = 0; // avoid "-0"
        return r.ToString(_decimals switch { 0 => "0", 1 => "0.#", 2 => "0.##", _ => "0.###" }, CultureInfo.InvariantCulture);
    }

    public void Raw(string line)
    {
        _lines.Add(line);
        // Raw lines may change modal state – forget everything to stay correct.
        _motion = -1; _x = _y = _s = _f = null;
    }

    public void Comment(string text)
    {
        var clean = new string(text.Where(c => c >= 0x20 && c < 0x7F && c != '(' && c != ')').ToArray());
        if (clean.Length > 70) clean = clean[..70];
        _lines.Add("(" + clean + ")");
    }

    /// <summary>Header: the safe modal preamble (mm, absolute, feed per minute, XY plane, G54, laser off), then dynamic laser power at S0.</summary>
    public void Header(string jobName)
    {
        Comment("Laser Studio – " + jobName);
        _lines.Add(JobValidator.SafePreamble);
        _lines.Add("M4 S0");
        _motion = -1; _s = 0; _f = null; _x = _y = null;
    }

    public void Footer(bool returnToOrigin)
    {
        _lines.Add("M5 S0");
        if (returnToOrigin) _lines.Add("G0 X0 Y0");
        _lines.Add("M2");
    }

    /// <summary>Rapid move (laser is always off for G0 in GRBL laser mode).</summary>
    public void Rapid(double x, double y)
    {
        if (Same(_x, x) && Same(_y, y)) return;
        var sb = new StringBuilder();
        if (_motion != 0) { sb.Append("G0"); _motion = 0; }
        AppendXY(sb, x, y);
        _lines.Add(sb.ToString());
    }

    /// <summary>Feed move with the given S value (0..maxS). Zero-length moves are skipped.</summary>
    public void Feed(double x, double y, double s, double feed)
    {
        if (Same(_x, x) && Same(_y, y)) return;
        var sv = Math.Round(Math.Max(0, s));
        var sb = new StringBuilder();
        if (_motion != 1) { sb.Append("G1"); _motion = 1; }
        AppendXY(sb, x, y);
        if (_s is not { } ps || Math.Abs(ps - sv) >= 0.5) { sb.Append('S').Append(sv.ToString(CultureInfo.InvariantCulture)); _s = sv; }
        if (!Same(_f, feed)) { sb.Append('F').Append(Num(feed)); _f = Math.Round(feed, _decimals); }
        _lines.Add(sb.ToString());
    }

    private void AppendXY(StringBuilder sb, double x, double y)
    {
        if (!Same(_x, x)) { sb.Append('X').Append(Num(x)); _x = Math.Round(x, _decimals); }
        if (!Same(_y, y)) { sb.Append('Y').Append(Num(y)); _y = Math.Round(y, _decimals); }
    }

    private bool Same(double? a, double b) => a.HasValue && Math.Abs(a.Value - Math.Round(b, _decimals)) < Math.Pow(10, -_decimals) / 2;
}
