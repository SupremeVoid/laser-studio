using LaserStudio.Core.Grbl;
using LaserStudio.Core.Machine;

namespace LaserStudio.Core.Gcode;

public enum IssueSeverity { Info, Warning, Error }

public sealed record ValidationIssue(IssueSeverity Severity, string Message);

public sealed class ValidationReport
{
    public List<ValidationIssue> Issues { get; } = new();
    public bool HasErrors => Issues.Any(i => i.Severity == IssueSeverity.Error);
    public void Error(string m) => Issues.Add(new(IssueSeverity.Error, m));
    public void Warn(string m) => Issues.Add(new(IssueSeverity.Warning, m));
    public void Info(string m) => Issues.Add(new(IssueSeverity.Info, m));
}

/// <summary>
/// Host-side safety validation of a program before streaming. The T1 Pro has soft limits disabled, so bounds are
/// enforced here.
/// </summary>
public static class JobValidator
{
    /// <summary>
    /// Modal preamble streamed (and analysed) at the start of every job, so the program runs in the state it was
    /// validated in regardless of what the console or a previous program left behind: mm, absolute, units/min,
    /// XY plane, G54, laser off.
    /// </summary>
    public const string SafePreamble = "G21 G90 G94 G17 G54 M5 S0";

    /// <summary>Returns the program with <see cref="SafePreamble"/> as its first line (unchanged if it already is).</summary>
    public static List<string> WithSafePreamble(IReadOnlyList<string> lines)
    {
        var o = new List<string>(lines.Count + 1);
        if (lines.Count == 0 || lines[0] != SafePreamble) o.Add(SafePreamble);
        o.AddRange(lines);
        return o;
    }

    /// <summary>Below this effective XY speed (mm/min) a burn at ≥ <see cref="ExtremeSlowPowerFraction"/> of $30 is refused.</summary>
    public const double ExtremeSlowFeed = 20;
    public const double ExtremeSlowPowerFraction = 0.5;

    /// <param name="workOffset">Machine position of work zero (WCO). Job coordinates + offset = machine coordinates.</param>
    /// <param name="maxSAllowed">Hard cap from the active laser module.</param>
    public static ValidationReport Validate(IReadOnlyList<string> lines, JobAnalysis a, MachineConfig m, Pt workOffset, double maxSAllowed, bool positionTrusted)
    {
        var r = new ValidationReport();
        foreach (var p in a.Problems.Take(20)) r.Error(p);
        if (a.Problems.Count > 20) r.Error($"…and {a.Problems.Count - 20} more G-code problems.");

        // Laser state in program order from numeric M words: null = never set (unknown controller state).
        bool? laserOff = null;
        bool relative = false; // G90/G91 distance mode as streamed (the safe preamble starts in G90)
        bool reportedRelative = false;
        // Absolute X and Y both set by the program (G90 axis words). Until then the head is wherever it happens to be
        // at START, which the preview cannot know (it may have been jogged or homed after Preview).
        bool xKnown = false, yKnown = false;
        int positionKnownLine = int.MaxValue;
        for (int i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (l.Length > GrblController.MaxLineLength) { r.Error($"Line {i + 1} is longer than {GrblController.MaxLineLength} characters."); break; }
            var code = GcodeInterpreter.StripComments(l).ToUpperInvariant();
            if (code.Length == 0) continue;
            if (code.StartsWith('$')) { r.Error($"Line {i + 1}: '$' system commands are not allowed inside a job (\"{l}\")."); continue; }
            if (!GcodeInterpreter.TryParseWords(code, out var words, out _)) continue; // reported by the interpreter

            bool axisWords = false;
            foreach (var w in words)
            {
                switch (w.Letter)
                {
                    case 'G':
                        {
                            double g = w.Value;
                            int gi = (int)Math.Floor(g + 1e-9);
                            if (gi is 28 or 30)
                                r.Error($"Line {i + 1}: G28/G30 (predefined positions) are not allowed.");
                            else if (gi == 53)
                                r.Error($"Line {i + 1}: G53 (machine coordinates) is not allowed inside a job – it bypasses the work offset the bounds check is based on.");
                            else if (gi == 10)
                                r.Error($"Line {i + 1}: G10 (coordinate system change) is not allowed inside a job – it would move the work origin and rewrite stored offsets.");
                            else if ((gi == 54 && g > 54 + 1e-6) || gi is >= 55 and <= 59)
                                r.Error($"Line {i + 1}: G{g.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} (work coordinate system change) is not allowed inside a job – the job runs in G54 and the bounds check uses the G54 work offset.");
                            else if (gi == 92)
                                r.Error($"Line {i + 1}: G92 (temporary offset) is not allowed inside a job – it moves the work origin the bounds check is based on.");
                            else if (g == 90) relative = false;
                            else if (g == 91) relative = true;
                            break;
                        }
                    case 'M':
                        if (w.Value is 5 or 2 or 30) laserOff = true;
                        else if (w.Value is 3 or 4) laserOff = false;
                        break;
                    case 'X': case 'Y': case 'Z': case 'A': case 'B': case 'C':
                        axisWords = true;
                        break;
                }
            }
            if (!relative && positionKnownLine == int.MaxValue)
            {
                foreach (var w in words)
                {
                    if (w.Letter == 'X') xKnown = true;
                    else if (w.Letter == 'Y') yKnown = true;
                }
                if (xKnown && yKnown) positionKnownLine = i;
            }
            if (relative && axisWords && !reportedRelative)
            {
                r.Error($"Line {i + 1}: relative (G91) motion is not allowed inside a job – it depends on where the head happens to be, so it cannot be bounds-checked.");
                reportedRelative = true;
            }
        }
        if (laserOff != true) r.Error("Program does not switch the laser off (M5) at the end.");

        // A burn that starts before the program has set an absolute X/Y position starts at the head's position at
        // START, not at the position the preview, the bounds and the material checks assumed.
        foreach (var s in a.Segments)
        {
            if (!s.Burns || s.Line > positionKnownLine || s.Line < 0) continue;
            r.Error($"Line {s.Line + 1}: the laser burns before the program has moved to an absolute X/Y position – the burn would start wherever the head happens to be at START. Add a rapid move to the start point (G0 X… Y…) before the first burn.");
            break;
        }

        // $31 (MinS) remaps power: Grbl_Esp32 runs every S>0 at full power when $31 >= $30.
        if (m.MaxS <= 0)
            r.Error($"Controller maximum power $30={m.MaxS:0} is invalid – refusing laser jobs.");
        else if (m.MinS >= m.MaxS)
            r.Error($"Controller minimum power $31={m.MinS:0} is not below $30={m.MaxS:0}: the firmware would run every S>0 at FULL power. Fix $31 first.");
        else if (m.MinS < 0)
            r.Error($"Controller minimum power $31={m.MinS:0} is negative – refusing laser jobs.");
        else if (m.MinS > 0 && a.HasBurn)
            r.Warn($"Controller minimum power $31={m.MinS:0}: S values are remapped between S{m.MinS:0} and S{m.MaxS:0}, and any S>0 below S{m.MinS:0} is raised to it – burns will not match the profile percentages.");

        // Bounds in machine coordinates.
        double minX = a.MinX + workOffset.X, maxX = a.MaxX + workOffset.X;
        double minY = a.MinY + workOffset.Y, maxY = a.MaxY + workOffset.Y;
        const double eps = 0.001;
        if (minX < -eps || minY < -eps || maxX > m.TravelX + eps || maxY > m.TravelY + eps)
            r.Error($"Motion leaves the {m.TravelX:0}×{m.TravelY:0} mm work area (machine X {minX:0.##}…{maxX:0.##}, Y {minY:0.##}…{maxY:0.##}).");
        if (!positionTrusted)
            r.Warn("Machine is not homed – the real head position may differ from what the preview shows. Home ($H) for accurate placement.");

        if (a.MaxSUsed > maxSAllowed + 0.5)
            r.Error($"Power S{a.MaxSUsed:0} exceeds the module cap S{maxSAllowed:0}.");
        if (a.MaxSUsed > m.MaxS + 0.5)
            r.Error($"Power S{a.MaxSUsed:0} exceeds the controller maximum $30={m.MaxS:0}.");

        bool usesM3 = false;
        foreach (var s in a.Segments)
        {
            if (s.Mode == LaserMode.Constant && s.S > 0) usesM3 = true;
            if (s.DwellSeconds > 0 && s.Mode == LaserMode.Constant && s.S > 0)
            {
                r.Error($"Line {s.Line + 1}: dwell (G4) with the laser on in M3 – stationary burn / fire risk.");
                break;
            }
        }
        if (usesM3) r.Warn("Program uses M3 (constant power): the laser stays on while the head decelerates or pauses. M4 is safer.");
        if (a.MaxFeedUsed > m.MaxFeed + 0.5) r.Warn($"Feed F{a.MaxFeedUsed:0} exceeds the machine maximum {m.MaxFeed:0} mm/min – GRBL will run slower than requested.");
        if (!m.LaserModeEnabled) r.Error("Laser mode ($32) is OFF on the controller – refusing laser jobs.");
        if (!a.HasBurn) r.Warn("Nothing will be burned (no laser-on moves).");

        // Slow & powerful = fire risk. Judged on the speed the head can actually reach in XY (programmed feed limited
        // by the per-axis max rates), and on raw S – with $31 = 0 this is the delivered power fraction.
        bool warnedSlow = false, refusedSlow = false;
        foreach (var s in a.Segments)
        {
            if (!s.Burns) continue;
            double v = EffectiveXySpeed(s, m);
            if (!refusedSlow && v < ExtremeSlowFeed && s.S >= ExtremeSlowPowerFraction * m.MaxS)
            {
                r.Error($"Line {s.Line + 1}: extremely slow laser-on move ({v:0.#} mm/min at S{s.S:0}) – near-stationary burn / fire risk.");
                refusedSlow = true;
            }
            else if (!warnedSlow && s.S >= 0.9 * m.MaxS && v < 100)
            {
                r.Warn($"Very slow, high-power moves (F{v:0}, S{s.S:0}) – high fire risk. Never leave the machine unattended.");
                warnedSlow = true;
            }
            if (warnedSlow && refusedSlow) break;
        }
        return r;
    }

    /// <summary>Cruise speed (mm/min) of a segment in the XY plane: programmed feed capped by the axis max rates.</summary>
    public static double EffectiveXySpeed(MotionSegment s, MachineConfig m)
    {
        double len = s.Length;
        double v = Math.Max(0, s.Feed);
        if (len <= 1e-12) return 0;
        double dx = Math.Abs(s.To.X - s.From.X) / len, dy = Math.Abs(s.To.Y - s.From.Y) / len;
        if (dx > 1e-9) v = Math.Min(v, m.MaxRateX / dx);
        if (dy > 1e-9) v = Math.Min(v, m.MaxRateY / dy);
        return v;
    }

    /// <summary>Rewrites a program so the laser can never fire: M3/M4 → M5, all S values → 0.</summary>
    public static List<string> MakeDryRun(IReadOnlyList<string> lines)
    {
        var o = new List<string>(lines.Count);
        foreach (var raw in lines)
        {
            var code = GcodeInterpreter.StripComments(raw);
            if (code.Length == 0) continue;
            if (!GcodeInterpreter.TryParseWords(code, out var words, out _)) { o.Add(code); continue; }
            var parts = new List<string>();
            foreach (var w in words)
            {
                if (w.Letter == 'M' && (w.Value == 3 || w.Value == 4)) parts.Add("M5");
                else if (w.Letter == 'S') parts.Add("S0");
                else parts.Add(w.Text);
            }
            o.Add(string.Join(' ', parts));
        }
        return o;
    }

    /// <summary>Removes comments/blank lines and upper-cases – what is actually streamed.</summary>
    public static List<string> Clean(IEnumerable<string> lines)
    {
        var o = new List<string>();
        foreach (var raw in lines)
        {
            var c = GcodeInterpreter.StripComments(raw).ToUpperInvariant();
            if (c.Length > 0) o.Add(c);
        }
        return o;
    }
}
