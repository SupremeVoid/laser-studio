using System.Globalization;

namespace LaserStudio.Core.Grbl;

public enum MachineState
{
    Unknown, Idle, Run, Hold, Jog, Alarm, Door, Check, Home, Sleep,
}

public readonly record struct Vec3(double X, double Y, double Z)
{
    public static readonly Vec3 Zero = new(0, 0, 0);
    public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"X{X:0.000} Y{Y:0.000} Z{Z:0.000}");
}

/// <summary>Parsed GRBL 1.1 real-time status report, e.g. &lt;Idle|WPos:0.000,0.000,0.000|FS:0,0|Pn:Y&gt;.</summary>
public sealed class GrblStatus
{
    public MachineState State { get; init; }
    /// <summary>Sub state, e.g. Hold:0 / Hold:1 / Door:2.</summary>
    public int SubState { get; init; } = -1;
    public Vec3? MPos { get; init; }
    public Vec3? WPos { get; init; }
    public Vec3? Wco { get; init; }
    public double Feed { get; init; }
    public double Spindle { get; init; }
    public int? PlannerBlocksFree { get; init; }
    public int? RxBytesFree { get; init; }
    public int? FeedOverride { get; init; }
    public int? RapidOverride { get; init; }
    public int? SpindleOverride { get; init; }
    public string Pins { get; init; } = "";
    public int? LineNumber { get; init; }
    public string Raw { get; init; } = "";

    public static bool TryParse(string line, out GrblStatus status)
    {
        status = null!;
        line = line.Trim();
        if (line.Length < 3 || line[0] != '<' || line[^1] != '>') return false;
        var parts = line[1..^1].Split('|');
        if (parts.Length == 0) return false;

        var stateParts = parts[0].Split(':');
        var state = ParseState(stateParts[0]);
        int sub = -1;
        if (stateParts.Length > 1 && int.TryParse(stateParts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)) sub = s;

        Vec3? mpos = null, wpos = null, wco = null;
        double feed = 0, spindle = 0;
        int? bfBlocks = null, bfBytes = null, ovF = null, ovR = null, ovS = null, ln = null;
        string pins = "";

        for (int i = 1; i < parts.Length; i++)
        {
            var p = parts[i];
            int c = p.IndexOf(':');
            if (c < 0) continue;
            var key = p[..c];
            var val = p[(c + 1)..];
            switch (key)
            {
                case "MPos": mpos = ParseVec(val); break;
                case "WPos": wpos = ParseVec(val); break;
                case "WCO": wco = ParseVec(val); break;
                case "FS":
                    {
                        var v = val.Split(',');
                        if (v.Length > 0) feed = ParseD(v[0]);
                        if (v.Length > 1) spindle = ParseD(v[1]);
                        break;
                    }
                case "F": feed = ParseD(val); break;
                case "Bf":
                    {
                        var v = val.Split(',');
                        if (v.Length > 0 && int.TryParse(v[0], out var b)) bfBlocks = b;
                        if (v.Length > 1 && int.TryParse(v[1], out var r)) bfBytes = r;
                        break;
                    }
                case "Ov":
                    {
                        var v = val.Split(',');
                        if (v.Length > 0 && int.TryParse(v[0], out var a)) ovF = a;
                        if (v.Length > 1 && int.TryParse(v[1], out var b)) ovR = b;
                        if (v.Length > 2 && int.TryParse(v[2], out var d)) ovS = d;
                        break;
                    }
                case "Pn": pins = val; break;
                case "Ln": if (int.TryParse(val, out var l)) ln = l; break;
            }
        }

        status = new GrblStatus
        {
            State = state, SubState = sub, MPos = mpos, WPos = wpos, Wco = wco,
            Feed = feed, Spindle = spindle, PlannerBlocksFree = bfBlocks, RxBytesFree = bfBytes,
            FeedOverride = ovF, RapidOverride = ovR, SpindleOverride = ovS, Pins = pins, LineNumber = ln, Raw = line,
        };
        return true;
    }

    public static MachineState ParseState(string s) => s switch
    {
        "Idle" => MachineState.Idle,
        "Run" => MachineState.Run,
        "Hold" => MachineState.Hold,
        "Jog" => MachineState.Jog,
        "Alarm" => MachineState.Alarm,
        "Door" => MachineState.Door,
        "Check" => MachineState.Check,
        "Home" => MachineState.Home,
        "Sleep" => MachineState.Sleep,
        _ => MachineState.Unknown,
    };

    private static Vec3? ParseVec(string v)
    {
        var a = v.Split(',');
        if (a.Length < 2) return null;
        return new Vec3(ParseD(a[0]), ParseD(a[1]), a.Length > 2 ? ParseD(a[2]) : 0);
    }

    private static double ParseD(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
}
