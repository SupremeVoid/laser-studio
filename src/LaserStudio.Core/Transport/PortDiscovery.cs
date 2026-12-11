using System.IO.Ports;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace LaserStudio.Core.Transport;

public sealed record PortInfo(string PortName, string Description, string? Vid, string? Pid, bool IsLikelyEngraver)
{
    public const string SimulatorName = "SIMULATOR";
    public bool IsSimulator => PortName == SimulatorName;
    public override string ToString() => IsSimulator ? "Simulator (no hardware)" : $"{PortName} – {Description}";
}

/// <summary>Finds serial ports and flags USB-serial bridges commonly used on GRBL laser boards.</summary>
public static class PortDiscovery
{
    // VID:PID of USB-UART bridges found on hobby laser / GRBL boards.
    private static readonly (string Vid, string Pid, string Name)[] KnownBridges =
    {
        ("1A86", "7523", "CH340"),      // Hanboost T1 Pro
        ("1A86", "55D4", "CH9102"),
        ("1A86", "7522", "CH340K"),
        ("10C4", "EA60", "CP210x"),
        ("0403", "6001", "FTDI FT232"),
        ("0403", "6015", "FTDI FT231X"),
        ("2341", "0043", "Arduino Uno"),
        ("303A", "1001", "ESP32-S3 USB"),
    };

    public static IReadOnlyList<PortInfo> Enumerate(bool includeSimulator = true)
    {
        var names = SerialPort.GetPortNames().Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n.Length).ThenBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        var usb = OperatingSystem.IsWindows() ? ReadUsbMap() : new Dictionary<string, (string, string, string)>();
        var list = new List<PortInfo>();
        foreach (var n in names)
        {
            if (usb.TryGetValue(n.ToUpperInvariant(), out var u))
            {
                var bridge = KnownBridges.FirstOrDefault(b => b.Vid == u.Item1 && b.Pid == u.Item2);
                bool likely = bridge.Name is not null;
                var desc = likely ? $"{bridge.Name} USB-Serial (VID {u.Item1} PID {u.Item2})" : $"{u.Item3} (VID {u.Item1} PID {u.Item2})";
                list.Add(new PortInfo(n, desc, u.Item1, u.Item2, likely));
            }
            else list.Add(new PortInfo(n, "Serial port", null, null, false));
        }
        list = list.OrderByDescending(p => p.IsLikelyEngraver).ToList();
        if (includeSimulator) list.Add(new PortInfo(PortInfo.SimulatorName, "Built-in GRBL simulator", null, null, false));
        return list;
    }

    /// <summary>Maps COMx -> (VID, PID, friendly) by walking HKLM\SYSTEM\CurrentControlSet\Enum\USB.</summary>
    [SupportedOSPlatform("windows")]
    private static Dictionary<string, (string, string, string)> ReadUsbMap()
    {
        var map = new Dictionary<string, (string, string, string)>();
        try
        {
            using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
            if (usb is null) return map;
            foreach (var vidPid in usb.GetSubKeyNames())
            {
                // e.g. VID_1A86&PID_7523
                var up = vidPid.ToUpperInvariant();
                int vi = up.IndexOf("VID_", StringComparison.Ordinal), pi = up.IndexOf("PID_", StringComparison.Ordinal);
                if (vi < 0 || pi < 0 || vi + 8 > up.Length || pi + 8 > up.Length) continue;
                var vid = up.Substring(vi + 4, 4);
                var pid = up.Substring(pi + 4, 4);
                using var dev = usb.OpenSubKey(vidPid);
                if (dev is null) continue;
                foreach (var inst in dev.GetSubKeyNames())
                {
                    using var ik = dev.OpenSubKey(inst);
                    using var dp = ik?.OpenSubKey("Device Parameters");
                    if (dp?.GetValue("PortName") is string port && port.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
                    {
                        var friendly = ik?.GetValue("FriendlyName") as string ?? ik?.GetValue("DeviceDesc") as string ?? "USB serial";
                        int semi = friendly.LastIndexOf(';');
                        if (semi >= 0) friendly = friendly[(semi + 1)..];
                        map[port.ToUpperInvariant()] = (vid, pid, friendly);
                    }
                }
            }
        }
        catch { /* registry access is best effort */ }
        return map;
    }
}
