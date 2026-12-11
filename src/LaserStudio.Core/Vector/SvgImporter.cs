using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using LaserStudio.Core.Gcode;

namespace LaserStudio.Core.Vector;

/// <summary>
/// Pragmatic SVG → polylines (mm) importer: path (all commands incl. arcs), rect (incl. rounded), circle, ellipse,
/// line, polyline, polygon, nested groups, transforms, viewBox and physical units. Y axis is flipped so the result
/// uses machine orientation (Y up).
/// </summary>
public static partial class SvgImporter
{
    public sealed class Result
    {
        public List<Polyline> Polylines { get; } = new();
        public double WidthMm { get; set; }
        public double HeightMm { get; set; }
        public List<string> Warnings { get; } = new();
    }

    public static Result LoadFile(string path, double tolMm = 0.02) => Parse(File.ReadAllText(path), tolMm);

    public static Result Parse(string svgText, double tolMm = 0.02)
    {
        var doc = new XmlDocument { XmlResolver = null };
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        using (var reader = XmlReader.Create(new StringReader(svgText), settings)) doc.Load(reader);
        var root = doc.DocumentElement ?? throw new FormatException("Empty SVG.");
        if (root.LocalName != "svg") throw new FormatException("Not an SVG document.");

        var res = new Result();
        // Physical size and viewBox mapping (user units → mm).
        var vb = ParseNumbers(root.GetAttribute("viewBox"));
        double wMm = LengthMm(root.GetAttribute("width"), out bool wOk);
        double hMm = LengthMm(root.GetAttribute("height"), out bool hOk);
        Affine userToMm;
        if (vb.Count == 4 && vb[2] > 0 && vb[3] > 0)
        {
            if (!wOk) wMm = vb[2] * 25.4 / 96;
            if (!hOk) hMm = vb[3] * 25.4 / 96;
            double sx = wMm / vb[2], sy = hMm / vb[3];
            double s = Math.Min(sx, sy); // preserveAspectRatio xMidYMid meet
            double tx = -vb[0] * s + (wMm - vb[2] * s) / 2, ty = -vb[1] * s + (hMm - vb[3] * s) / 2;
            userToMm = new Affine(s, 0, 0, s, tx, ty);
        }
        else
        {
            double s = 25.4 / 96;
            userToMm = Affine.Scale(s, s);
        }

        var raw = new List<Polyline>();
        Walk(root, userToMm, raw, tolMm, res.Warnings);
        if (!wOk || !hOk)
        {
            var b = GeometryOps.Bounds(raw);
            if (!wOk && vb.Count != 4) wMm = Math.Max(b.MaxX, 1);
            if (!hOk && vb.Count != 4) hMm = Math.Max(b.MaxY, 1);
        }
        res.WidthMm = wMm;
        res.HeightMm = hMm;
        // Flip Y (SVG is Y-down).
        foreach (var p in raw)
        {
            var f = GeometryOps.Simplify(p.Transform(q => new Pt(q.X, hMm - q.Y)), tolMm / 2);
            if (f.Points.Count >= 2) res.Polylines.Add(f);
        }
        if (res.Polylines.Count == 0) res.Warnings.Add("No drawable shapes found (text must be converted to paths in the editor).");
        return res;
    }

    private static readonly HashSet<string> SkipElements = new() { "defs", "clipPath", "mask", "symbol", "metadata", "title", "desc", "style", "pattern", "marker", "linearGradient", "radialGradient", "filter" };

    private static void Walk(XmlElement el, Affine ctm, List<Polyline> outp, double tol, List<string> warn)
    {
        foreach (XmlNode n in el.ChildNodes)
        {
            if (n is not XmlElement e) continue;
            if (SkipElements.Contains(e.LocalName)) continue;
            if (IsHidden(e)) continue;
            var m = ctm.Multiply(ParseTransform(e.GetAttribute("transform")));
            double localTol = tol / Math.Max(1e-9, m.MaxScale);
            switch (e.LocalName)
            {
                case "g":
                case "a":
                case "svg":
                    Walk(e, m, outp, tol, warn);
                    break;
                case "path":
                    foreach (var p in PathData(e.GetAttribute("d"), localTol)) outp.Add(p.Transform(m.Apply));
                    break;
                case "rect":
                    {
                        double x = A(e, "x"), y = A(e, "y"), w = A(e, "width"), h = A(e, "height");
                        double rx = A(e, "rx", -1), ry = A(e, "ry", -1);
                        if (rx < 0) rx = ry; if (ry < 0) ry = rx; if (rx < 0) rx = ry = 0;
                        rx = Math.Min(rx, w / 2); ry = Math.Min(ry, h / 2);
                        if (w <= 0 || h <= 0) break;
                        string d = rx > 0
                            ? FormattableString.Invariant($"M{x + rx},{y} H{x + w - rx} A{rx},{ry} 0 0 1 {x + w},{y + ry} V{y + h - ry} A{rx},{ry} 0 0 1 {x + w - rx},{y + h} H{x + rx} A{rx},{ry} 0 0 1 {x},{y + h - ry} V{y + ry} A{rx},{ry} 0 0 1 {x + rx},{y} Z")
                            : FormattableString.Invariant($"M{x},{y} H{x + w} V{y + h} H{x} Z");
                        foreach (var p in PathData(d, localTol)) outp.Add(p.Transform(m.Apply));
                        break;
                    }
                case "circle":
                case "ellipse":
                    {
                        double cx = A(e, "cx"), cy = A(e, "cy");
                        double rx = e.LocalName == "circle" ? A(e, "r") : A(e, "rx");
                        double ry = e.LocalName == "circle" ? rx : A(e, "ry");
                        if (rx <= 0 || ry <= 0) break;
                        int n2 = SegmentsForRadius(Math.Max(rx, ry), localTol);
                        var poly = new Polyline { Closed = true };
                        for (int k = 0; k < n2; k++)
                        {
                            double t = 2 * Math.PI * k / n2;
                            poly.Points.Add(m.Apply(new Pt(cx + rx * Math.Cos(t), cy + ry * Math.Sin(t))));
                        }
                        outp.Add(poly);
                        break;
                    }
                case "line":
                    outp.Add(new Polyline(new[] { m.Apply(new Pt(A(e, "x1"), A(e, "y1"))), m.Apply(new Pt(A(e, "x2"), A(e, "y2"))) }, false));
                    break;
                case "polyline":
                case "polygon":
                    {
                        var nums = ParseNumbers(e.GetAttribute("points"));
                        var poly = new Polyline { Closed = e.LocalName == "polygon" };
                        for (int k = 0; k + 1 < nums.Count; k += 2) poly.Points.Add(m.Apply(new Pt(nums[k], nums[k + 1])));
                        if (poly.Points.Count >= 2) outp.Add(poly);
                        break;
                    }
                case "text":
                    warn.Add("SVG <text> is ignored – convert text to paths, or use the built-in Text tool.");
                    break;
                case "image":
                    warn.Add("Embedded bitmaps in SVG are ignored – import the image file directly.");
                    break;
                case "use":
                    warn.Add("<use> references are not supported – ungroup/expand clones in your editor.");
                    break;
            }
        }
    }

    private static bool IsHidden(XmlElement e)
    {
        if (e.GetAttribute("display") == "none" || e.GetAttribute("visibility") == "hidden") return true;
        var style = e.GetAttribute("style").Replace(" ", "");
        return style.Contains("display:none") || style.Contains("visibility:hidden");
    }

    private static double A(XmlElement e, string name, double def = 0)
    {
        var v = e.GetAttribute(name);
        if (string.IsNullOrWhiteSpace(v)) return def;
        var m = NumberRx().Match(v);
        return m.Success ? double.Parse(m.Value, CultureInfo.InvariantCulture) : def;
    }

    public static double LengthMm(string v, out bool ok)
    {
        ok = false;
        if (string.IsNullOrWhiteSpace(v)) return 0;
        v = v.Trim();
        var m = NumberRx().Match(v);
        if (!m.Success) return 0;
        double n = double.Parse(m.Value, CultureInfo.InvariantCulture);
        var unit = v[(m.Index + m.Length)..].Trim().ToLowerInvariant();
        if (unit == "%") return 0; // relative sizes are meaningless here
        ok = true;
        return unit switch
        {
            "mm" => n,
            "cm" => n * 10,
            "in" => n * 25.4,
            "pt" => n * 25.4 / 72,
            "pc" => n * 25.4 / 6,
            _ => n * 25.4 / 96, // px or unitless
        };
    }

    [GeneratedRegex(@"[+-]?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?")]
    private static partial Regex NumberRx();

    public static List<double> ParseNumbers(string s)
    {
        var l = new List<double>();
        if (string.IsNullOrEmpty(s)) return l;
        foreach (Match m in NumberRx().Matches(s)) l.Add(double.Parse(m.Value, CultureInfo.InvariantCulture));
        return l;
    }

    [GeneratedRegex(@"(matrix|translate|scale|rotate|skewX|skewY)\s*\(([^)]*)\)")]
    private static partial Regex TransformRx();

    public static Affine ParseTransform(string s)
    {
        var m = Affine.Identity;
        if (string.IsNullOrWhiteSpace(s)) return m;
        foreach (Match t in TransformRx().Matches(s))
        {
            var a = ParseNumbers(t.Groups[2].Value);
            Affine x = t.Groups[1].Value switch
            {
                "matrix" when a.Count == 6 => new Affine(a[0], a[1], a[2], a[3], a[4], a[5]),
                "translate" => Affine.Translate(a.ElementAtOrDefault(0), a.Count > 1 ? a[1] : 0),
                "scale" => Affine.Scale(a.ElementAtOrDefault(0), a.Count > 1 ? a[1] : a.ElementAtOrDefault(0)),
                "rotate" when a.Count >= 3 => Affine.Translate(a[1], a[2]).Multiply(Affine.Rotate(a[0])).Multiply(Affine.Translate(-a[1], -a[2])),
                "rotate" => Affine.Rotate(a.ElementAtOrDefault(0)),
                "skewX" => new Affine(1, 0, Math.Tan(a.ElementAtOrDefault(0) * Math.PI / 180), 1, 0, 0),
                "skewY" => new Affine(1, Math.Tan(a.ElementAtOrDefault(0) * Math.PI / 180), 0, 1, 0, 0),
                _ => Affine.Identity,
            };
            m = m.Multiply(x);
        }
        return m;
    }

    private static int SegmentsForRadius(double r, double tol)
    {
        if (r <= tol) return 8;
        double step = 2 * Math.Acos(Math.Max(-1, 1 - tol / r));
        return Math.Clamp((int)Math.Ceiling(2 * Math.PI / Math.Max(step, 1e-3)), 8, 4000);
    }

    // ───────────── path data ─────────────

    private sealed class Tok
    {
        private readonly string _s;
        private int _i;
        public Tok(string s) { _s = s ?? ""; }
        private void SkipSep() { while (_i < _s.Length && (char.IsWhiteSpace(_s[_i]) || _s[_i] == ',')) _i++; }
        public bool End { get { SkipSep(); return _i >= _s.Length; } }
        public bool PeekIsCommand { get { SkipSep(); return _i < _s.Length && char.IsLetter(_s[_i]) && _s[_i] != 'e' && _s[_i] != 'E'; } }
        public char Command() { SkipSep(); return _s[_i++]; }
        public double Number()
        {
            SkipSep();
            int st = _i;
            if (_i < _s.Length && (_s[_i] == '+' || _s[_i] == '-')) _i++;
            bool dot = false;
            while (_i < _s.Length && (char.IsDigit(_s[_i]) || (_s[_i] == '.' && !dot)))
            {
                if (_s[_i] == '.') dot = true;
                _i++;
            }
            if (_i < _s.Length && (_s[_i] == 'e' || _s[_i] == 'E'))
            {
                int save = _i;
                _i++;
                if (_i < _s.Length && (_s[_i] == '+' || _s[_i] == '-')) _i++;
                if (_i < _s.Length && char.IsDigit(_s[_i])) { while (_i < _s.Length && char.IsDigit(_s[_i])) _i++; }
                else _i = save;
            }
            if (st == _i) throw new FormatException($"Number expected in path data at {st}.");
            return double.Parse(_s.AsSpan(st, _i - st), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        public bool Flag()
        {
            SkipSep();
            char c = _s[_i++];
            if (c != '0' && c != '1') throw new FormatException("Arc flag expected.");
            return c == '1';
        }
    }

    public static List<Polyline> PathData(string d, double tol)
    {
        var result = new List<Polyline>();
        var t = new Tok(d);
        Polyline? cur = null;
        Pt p = default, start = default, lastCtrl = default;
        char prevCmd = ' ';
        char cmd = ' ';
        void Begin(Pt at)
        {
            if (cur is { Points.Count: >= 2 }) result.Add(cur);
            cur = new Polyline();
            cur.Points.Add(at);
            start = at;
        }
        void LineTo(Pt q) { cur ??= new Polyline { Points = { p } }; cur.Points.Add(q); }

        try
        {
            while (!t.End)
            {
                if (t.PeekIsCommand) cmd = t.Command();
                else if (cmd == ' ') throw new FormatException("Path must start with a command.");
                bool rel = char.IsLower(cmd);
                char C = char.ToUpperInvariant(cmd);
                switch (C)
                {
                    case 'M':
                        {
                            var q = new Pt(t.Number(), t.Number());
                            if (rel) q += p;
                            Begin(q);
                            p = q;
                            cmd = rel ? 'l' : 'L'; // implicit lineto after moveto
                            break;
                        }
                    case 'L':
                        {
                            var q = new Pt(t.Number(), t.Number());
                            if (rel) q += p;
                            LineTo(q); p = q; break;
                        }
                    case 'H':
                        {
                            double x = t.Number();
                            var q = new Pt(rel ? p.X + x : x, p.Y);
                            LineTo(q); p = q; break;
                        }
                    case 'V':
                        {
                            double y = t.Number();
                            var q = new Pt(p.X, rel ? p.Y + y : y);
                            LineTo(q); p = q; break;
                        }
                    case 'Z':
                        if (cur is not null) { cur.Closed = true; if (Pt.Dist(cur.Points[^1], start) < 1e-9 && cur.Points.Count > 1) cur.Points.RemoveAt(cur.Points.Count - 1); result.Add(cur); cur = null; }
                        p = start;
                        cmd = ' ';
                        break;
                    case 'C':
                    case 'S':
                        {
                            Pt c1;
                            if (C == 'C') { c1 = new Pt(t.Number(), t.Number()); if (rel) c1 += p; }
                            else c1 = "CScs".Contains(prevCmd) ? p * 2 - lastCtrl : p;
                            var c2 = new Pt(t.Number(), t.Number());
                            var q = new Pt(t.Number(), t.Number());
                            if (rel) { c2 += p; q += p; }
                            Cubic(p, c1, c2, q, tol, LineTo);
                            lastCtrl = c2; p = q; break;
                        }
                    case 'Q':
                    case 'T':
                        {
                            Pt c1;
                            if (C == 'Q') { c1 = new Pt(t.Number(), t.Number()); if (rel) c1 += p; }
                            else c1 = "QTqt".Contains(prevCmd) ? p * 2 - lastCtrl : p;
                            var q = new Pt(t.Number(), t.Number());
                            if (rel) q += p;
                            Quad(p, c1, q, tol, LineTo);
                            lastCtrl = c1; p = q; break;
                        }
                    case 'A':
                        {
                            double rx = t.Number(), ry = t.Number(), rot = t.Number();
                            bool large = t.Flag(), sweep = t.Flag();
                            var q = new Pt(t.Number(), t.Number());
                            if (rel) q += p;
                            Arc(p, rx, ry, rot, large, sweep, q, tol, LineTo);
                            p = q; break;
                        }
                    default:
                        throw new FormatException($"Unknown path command '{cmd}'.");
                }
                prevCmd = cmd == ' ' ? 'Z' : cmd;
            }
        }
        catch (FormatException) { /* keep what was parsed so far – SVG spec says render up to the error */ }
        catch (IndexOutOfRangeException) { }
        if (cur is { Points.Count: >= 2 }) result.Add(cur);
        return result;
    }

    private static void Cubic(Pt p0, Pt p1, Pt p2, Pt p3, double tol, Action<Pt> emit)
    {
        double dd = Math.Max((p0 - p1 * 2 + p2).Length, (p1 - p2 * 2 + p3).Length);
        int n = Math.Clamp((int)Math.Ceiling(Math.Sqrt(0.75 * dd / Math.Max(tol, 1e-9))), 1, 1000);
        for (int i = 1; i <= n; i++)
        {
            double t = (double)i / n, u = 1 - t;
            emit(p0 * (u * u * u) + p1 * (3 * u * u * t) + p2 * (3 * u * t * t) + p3 * (t * t * t));
        }
    }

    private static void Quad(Pt p0, Pt p1, Pt p2, double tol, Action<Pt> emit)
    {
        double dd = (p0 - p1 * 2 + p2).Length;
        int n = Math.Clamp((int)Math.Ceiling(Math.Sqrt(0.25 * dd / Math.Max(tol, 1e-9))), 1, 1000);
        for (int i = 1; i <= n; i++)
        {
            double t = (double)i / n, u = 1 - t;
            emit(p0 * (u * u) + p1 * (2 * u * t) + p2 * (t * t));
        }
    }

    /// <summary>SVG implementation notes F.6.5: endpoint → center parameterisation.</summary>
    private static void Arc(Pt p1, double rx, double ry, double phiDeg, bool large, bool sweep, Pt p2, double tol, Action<Pt> emit)
    {
        if (Pt.Dist(p1, p2) < 1e-12) return;
        rx = Math.Abs(rx); ry = Math.Abs(ry);
        if (rx < 1e-12 || ry < 1e-12) { emit(p2); return; }
        double phi = phiDeg * Math.PI / 180, cos = Math.Cos(phi), sin = Math.Sin(phi);
        double dx = (p1.X - p2.X) / 2, dy = (p1.Y - p2.Y) / 2;
        double x1 = cos * dx + sin * dy, y1 = -sin * dx + cos * dy;
        double lambda = x1 * x1 / (rx * rx) + y1 * y1 / (ry * ry);
        if (lambda > 1) { double s = Math.Sqrt(lambda); rx *= s; ry *= s; }
        double num = rx * rx * ry * ry - rx * rx * y1 * y1 - ry * ry * x1 * x1;
        double den = rx * rx * y1 * y1 + ry * ry * x1 * x1;
        double coef = Math.Sqrt(Math.Max(0, num / den)) * (large == sweep ? -1 : 1);
        double cx1 = coef * rx * y1 / ry, cy1 = -coef * ry * x1 / rx;
        double cx = cos * cx1 - sin * cy1 + (p1.X + p2.X) / 2, cy = sin * cx1 + cos * cy1 + (p1.Y + p2.Y) / 2;
        double Ang(double ux, double uy, double vx, double vy)
        {
            double a = Math.Atan2(ux * vy - uy * vx, ux * vx + uy * vy);
            return a;
        }
        double th1 = Ang(1, 0, (x1 - cx1) / rx, (y1 - cy1) / ry);
        double dth = Ang((x1 - cx1) / rx, (y1 - cy1) / ry, (-x1 - cx1) / rx, (-y1 - cy1) / ry);
        if (!sweep && dth > 0) dth -= 2 * Math.PI;
        else if (sweep && dth < 0) dth += 2 * Math.PI;
        double r = Math.Max(rx, ry);
        double step = r > tol ? 2 * Math.Acos(Math.Max(-1, 1 - tol / r)) : Math.PI / 4;
        int n = Math.Clamp((int)Math.Ceiling(Math.Abs(dth) / Math.Max(step, 1e-3)), 1, 2000);
        for (int i = 1; i <= n; i++)
        {
            double th = th1 + dth * i / n;
            double ex = rx * Math.Cos(th), ey = ry * Math.Sin(th);
            emit(i == n ? p2 : new Pt(cos * ex - sin * ey + cx, sin * ex + cos * ey + cy));
        }
    }
}
