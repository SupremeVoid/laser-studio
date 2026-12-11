using System.Globalization;

namespace LaserStudio.Core.Machine;

/// <summary>
/// Kinematic and laser limits of the connected machine. Defaults are the values read from a
/// Hanboost T1 Pro (THMG L1 MINI V1.3, firmware 1.1h.20261006); live values replace them after connect.
/// </summary>
public sealed class MachineConfig
{
    public string Name { get; set; } = "Hanboost T1 Pro";
    public double TravelX { get; set; } = 55;       // $130
    public double TravelY { get; set; } = 55;       // $131
    public double MaxRateX { get; set; } = 1000;    // $110 mm/min
    public double MaxRateY { get; set; } = 1000;    // $111 mm/min
    public double AccelX { get; set; } = 200;       // $120 mm/s^2
    public double AccelY { get; set; } = 100;       // $121 mm/s^2
    public double JunctionDeviation { get; set; } = 0.010; // $11
    public double MaxS { get; set; } = 1000;        // $30
    public double MinS { get; set; } = 0;           // $31
    public bool LaserModeEnabled { get; set; } = true; // $32
    public bool HomingEnabled { get; set; } = true;  // $22
    public bool HardLimits { get; set; } = true;     // $21
    public bool SoftLimits { get; set; }             // $20
    public int RxBufferSize { get; set; } = 512;     // from [OPT:...,63,512]
    public int PlannerBlocks { get; set; } = 63;

    public double MaxFeed => Math.Min(MaxRateX, MaxRateY);

    public MachineConfig Clone() => (MachineConfig)MemberwiseClone();

    /// <summary>Updates fields from GRBL $$ settings (key = setting number as string, e.g. "130").</summary>
    public void ApplySettings(IReadOnlyDictionary<string, string> s)
    {
        double D(string k, double fallback) =>
            s.TryGetValue(k, out var v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : fallback;
        TravelX = D("130", TravelX);
        TravelY = D("131", TravelY);
        MaxRateX = D("110", MaxRateX);
        MaxRateY = D("111", MaxRateY);
        AccelX = D("120", AccelX);
        AccelY = D("121", AccelY);
        JunctionDeviation = D("11", JunctionDeviation);
        MaxS = D("30", MaxS);
        MinS = D("31", MinS);
        LaserModeEnabled = D("32", LaserModeEnabled ? 1 : 0) >= 1;
        HomingEnabled = D("22", HomingEnabled ? 1 : 0) >= 1;
        HardLimits = D("21", HardLimits ? 1 : 0) >= 1;
        SoftLimits = D("20", SoftLimits ? 1 : 0) >= 1;
    }

    /// <summary>Parses "[OPT:VPH,63,512]" style build options.</summary>
    public void ApplyOptions(string optLine)
    {
        var inner = optLine.Trim().TrimStart('[').TrimEnd(']');
        if (!inner.StartsWith("OPT:", StringComparison.Ordinal)) return;
        var parts = inner[4..].Split(',');
        if (parts.Length >= 2 && int.TryParse(parts[1], out var blocks) && blocks > 0) PlannerBlocks = blocks;
        if (parts.Length >= 3 && int.TryParse(parts[2], out var rx) && rx >= 64) RxBufferSize = rx;
    }
}
