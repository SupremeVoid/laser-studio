using LaserStudio.Core.Machine;

namespace LaserStudio.Core.Gcode;

/// <summary>Result of a job analysis: motion, extents, burn statistics and predicted duration.</summary>
public sealed class JobAnalysis
{
    public required List<MotionSegment> Segments { get; init; }
    public required List<string> Problems { get; init; }
    /// <summary>Cumulative predicted seconds at the END of each program line (index = line).</summary>
    public required double[] LineEndTime { get; init; }
    public double TotalSeconds => LineEndTime.Length == 0 ? 0 : LineEndTime[^1];
    public double MinX { get; init; }
    public double MinY { get; init; }
    public double MaxX { get; init; }
    public double MaxY { get; init; }
    public double BurnMinX { get; init; }
    public double BurnMinY { get; init; }
    public double BurnMaxX { get; init; }
    public double BurnMaxY { get; init; }
    public bool HasBurn { get; init; }
    public double BurnLengthMm { get; init; }
    public double TravelLengthMm { get; init; }
    public double MaxSUsed { get; init; }
    public double MaxFeedUsed { get; init; }
}

/// <summary>
/// Predicts job duration using the same model as GRBL's planner: per-axis rate/accel limits,
/// junction-deviation cornering and a forward/backward trapezoidal velocity pass.
/// </summary>
public static class TimeEstimator
{
    /// <param name="start">
    /// Where the head is when the program starts, in WORK coordinates (MPos − WCO) when known, so the first move is
    /// analysed (time, extents) from the real position. Default (0,0) when unknown.
    /// </param>
    public static JobAnalysis Analyze(IReadOnlyList<string> lines, MachineConfig m, Pt start = default)
    {
        var (segs, problems) = GcodeInterpreter.Run(lines, start);
        var lineEnd = new double[lines.Count];
        var segTimes = ComputeSegmentTimes(segs, m);

        double t = 0;
        int si = 0;
        for (int li = 0; li < lines.Count; li++)
        {
            while (si < segs.Count && segs[si].Line == li) { t += segTimes[si]; si++; }
            lineEnd[li] = t;
        }

        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        double bminX = double.MaxValue, bminY = double.MaxValue, bmaxX = double.MinValue, bmaxY = double.MinValue;
        double burn = 0, travel = 0, maxS = 0, maxF = 0;
        bool hasBurn = false;
        foreach (var s in segs)
        {
            if (s.Length <= 0) continue;
            Expand(ref minX, ref minY, ref maxX, ref maxY, s.From);
            Expand(ref minX, ref minY, ref maxX, ref maxY, s.To);
            if (s.Burns)
            {
                hasBurn = true;
                Expand(ref bminX, ref bminY, ref bmaxX, ref bmaxY, s.From);
                Expand(ref bminX, ref bminY, ref bmaxX, ref bmaxY, s.To);
                burn += s.Length;
                maxS = Math.Max(maxS, s.S);
                maxF = Math.Max(maxF, s.Feed);
            }
            else travel += s.Length;
        }
        if (minX == double.MaxValue) { minX = minY = maxX = maxY = 0; }
        if (!hasBurn) { bminX = bminY = bmaxX = bmaxY = 0; }

        return new JobAnalysis
        {
            Segments = segs, Problems = problems, LineEndTime = lineEnd,
            MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY,
            BurnMinX = bminX, BurnMinY = bminY, BurnMaxX = bmaxX, BurnMaxY = bmaxY, HasBurn = hasBurn,
            BurnLengthMm = burn, TravelLengthMm = travel, MaxSUsed = maxS, MaxFeedUsed = maxF,
        };
    }

    private static void Expand(ref double minX, ref double minY, ref double maxX, ref double maxY, Pt p)
    {
        if (p.X < minX) minX = p.X;
        if (p.Y < minY) minY = p.Y;
        if (p.X > maxX) maxX = p.X;
        if (p.Y > maxY) maxY = p.Y;
    }

    public static double[] ComputeSegmentTimes(IReadOnlyList<MotionSegment> segs, MachineConfig m)
    {
        int n = segs.Count;
        var times = new double[n];
        var len = new double[n];
        var vNom = new double[n];   // mm/s
        var acc = new double[n];    // mm/s^2
        var vJ = new double[n];     // max entry speed (junction limit), mm/s
        var ux = new double[n];
        var uy = new double[n];

        for (int i = 0; i < n; i++)
        {
            var s = segs[i];
            len[i] = s.Length;
            if (len[i] <= 1e-9) continue;
            double dx = (s.To.X - s.From.X) / len[i], dy = (s.To.Y - s.From.Y) / len[i];
            ux[i] = dx; uy[i] = dy;
            double requested = s.Rapid ? double.MaxValue : Math.Max(s.Feed, 1) / 60.0;
            // Axis-limited max speed / accel along this direction (GRBL limit_value_by_axis_maximum).
            double vLim = double.MaxValue, aLim = double.MaxValue;
            if (Math.Abs(dx) > 1e-9) { vLim = Math.Min(vLim, m.MaxRateX / 60.0 / Math.Abs(dx)); aLim = Math.Min(aLim, m.AccelX / Math.Abs(dx)); }
            if (Math.Abs(dy) > 1e-9) { vLim = Math.Min(vLim, m.MaxRateY / 60.0 / Math.Abs(dy)); aLim = Math.Min(aLim, m.AccelY / Math.Abs(dy)); }
            vNom[i] = Math.Min(requested, vLim);
            acc[i] = aLim;
        }

        // Junction speeds.
        int prev = -1;
        for (int i = 0; i < n; i++)
        {
            if (len[i] <= 1e-9) continue;
            if (prev < 0) { vJ[i] = 0; prev = i; continue; }
            double cos = -(ux[prev] * ux[i] + uy[prev] * uy[i]);
            double v;
            if (cos > 0.999999) v = 0; // reversal
            else if (cos < -0.999999) v = double.MaxValue; // straight
            else
            {
                double sinHalf = Math.Sqrt(0.5 * (1.0 - cos));
                v = Math.Sqrt(Math.Max(0, acc[i] * m.JunctionDeviation * sinHalf / (1.0 - sinHalf)));
            }
            vJ[i] = Math.Min(v, Math.Min(vNom[i], vNom[prev]));
            prev = i;
        }

        // Dwell breaks the chain (machine stops).
        var entry = new double[n];
        var exit = new double[n];
        for (int i = 0; i < n; i++) entry[i] = vJ[i];

        // Backward pass: must be able to decelerate to next entry (last block ends at 0).
        double nextEntry = 0;
        for (int i = n - 1; i >= 0; i--)
        {
            if (segs[i].DwellSeconds > 0) { nextEntry = 0; continue; }
            if (len[i] <= 1e-9) continue;
            exit[i] = nextEntry;
            entry[i] = Math.Min(entry[i], Math.Sqrt(exit[i] * exit[i] + 2 * acc[i] * len[i]));
            nextEntry = entry[i];
        }
        // Forward pass.
        double prevExit = 0;
        for (int i = 0; i < n; i++)
        {
            if (segs[i].DwellSeconds > 0) { prevExit = 0; times[i] = segs[i].DwellSeconds; continue; }
            if (len[i] <= 1e-9) continue;
            entry[i] = Math.Min(entry[i], prevExit);
            exit[i] = Math.Min(exit[i], Math.Sqrt(entry[i] * entry[i] + 2 * acc[i] * len[i]));
            times[i] = TrapezoidTime(len[i], entry[i], vNom[i], exit[i], acc[i]);
            prevExit = exit[i];
        }
        return times;
    }

    /// <summary>Time to travel L with entry v0, cruise vMax, exit v1 and acceleration a.</summary>
    public static double TrapezoidTime(double L, double v0, double vMax, double v1, double a)
    {
        if (L <= 0) return 0;
        if (vMax <= 1e-9) return 0;
        v0 = Math.Min(v0, vMax); v1 = Math.Min(v1, vMax);
        double dAcc = (vMax * vMax - v0 * v0) / (2 * a);
        double dDec = (vMax * vMax - v1 * v1) / (2 * a);
        if (dAcc + dDec <= L)
            return (vMax - v0) / a + (vMax - v1) / a + (L - dAcc - dDec) / vMax;
        // Triangle profile: peak speed vp where accel and decel distances sum to L.
        double vp = Math.Sqrt(Math.Max(0, (2 * a * L + v0 * v0 + v1 * v1) / 2));
        vp = Math.Max(vp, Math.Max(v0, v1));
        return Math.Max(0, (vp - v0) / a) + Math.Max(0, (vp - v1) / a);
    }
}
