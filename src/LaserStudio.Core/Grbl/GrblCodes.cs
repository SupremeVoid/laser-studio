namespace LaserStudio.Core.Grbl;

/// <summary>GRBL 1.1 realtime command bytes. These bypass the RX buffer and act immediately.</summary>
public static class Realtime
{
    public const byte StatusQuery = (byte)'?';
    public const byte FeedHold = (byte)'!';
    public const byte CycleStart = (byte)'~';
    public const byte SoftReset = 0x18;
    public const byte SafetyDoor = 0x84;
    public const byte JogCancel = 0x85;

    public const byte FeedOvReset = 0x90;
    public const byte FeedOvPlus10 = 0x91;
    public const byte FeedOvMinus10 = 0x92;
    public const byte FeedOvPlus1 = 0x93;
    public const byte FeedOvMinus1 = 0x94;

    public const byte RapidOvReset = 0x95;
    public const byte RapidOv50 = 0x96;
    public const byte RapidOv25 = 0x97;

    public const byte SpindleOvReset = 0x99;
    public const byte SpindleOvPlus10 = 0x9A;
    public const byte SpindleOvMinus10 = 0x9B;
    public const byte SpindleOvPlus1 = 0x9C;
    public const byte SpindleOvMinus1 = 0x9D;
    public const byte SpindleStop = 0x9E;
}

/// <summary>Human readable GRBL 1.1 alarm and error codes.</summary>
public static class GrblCodes
{
    public static readonly IReadOnlyDictionary<int, string> Alarms = new Dictionary<int, string>
    {
        [1] = "Hard limit triggered. Machine position is likely lost due to sudden halt. Re-homing is highly recommended.",
        [2] = "Soft limit alarm. G-code motion target exceeds machine travel. Machine position retained. Alarm may be unlocked.",
        [3] = "Reset while in motion. Machine position is likely lost due to sudden halt. Re-homing is highly recommended.",
        [4] = "Probe fail. Probe is not in the expected initial state before starting probe cycle.",
        [5] = "Probe fail. Probe did not contact the workpiece within the programmed travel.",
        [6] = "Homing fail. The active homing cycle was reset.",
        [7] = "Homing fail. Safety door was opened during homing cycle.",
        [8] = "Homing fail. Pull off travel failed to clear limit switch. Try increasing pull-off setting or check wiring.",
        [9] = "Homing fail. Could not find limit switch within search distances.",
        [10] = "Homing fail. Second dual axis limit switch failed to trigger within configured search distance.",
        [11] = "Homing fail. Homing is not enabled.",
        [10] = "Spindle/laser control fault reported by the firmware. Laser output may be unreliable – power-cycle the engraver.",
    };

    public static readonly IReadOnlyDictionary<int, string> Errors = new Dictionary<int, string>
    {
        [1] = "G-code words consist of a letter and a value. Letter was not found.",
        [2] = "Missing the expected G-code word value or numeric value format is not valid.",
        [3] = "Grbl '$' system command was not recognized or supported.",
        [4] = "Negative value received for an expected positive value.",
        [5] = "Homing cycle failure. Homing is not enabled via settings.",
        [6] = "Minimum step pulse time must be greater than 3usec.",
        [7] = "An EEPROM read failed. Auto-restoring affected EEPROM to default values.",
        [8] = "Grbl '$' command cannot be used unless Grbl is IDLE.",
        [9] = "G-code commands are locked out during alarm or jog state.",
        [10] = "Soft limits cannot be enabled without homing also enabled.",
        [11] = "Max characters per line exceeded. Received command line was not executed.",
        [12] = "Grbl '$' setting value causes the step rate to exceed the maximum supported.",
        [13] = "Safety door detected as opened and door state initiated.",
        [14] = "Build info or startup line exceeded EEPROM line length limit. Line not stored.",
        [15] = "Jog target exceeds machine travel. Jog command has been ignored.",
        [16] = "Jog command has no '=' or contains prohibited g-code.",
        [17] = "Laser mode requires PWM output.",
        [20] = "Unsupported or invalid g-code command found in block.",
        [21] = "More than one g-code command from same modal group found in block.",
        [22] = "Feed rate has not yet been set or is undefined.",
        [23] = "G-code command in block requires an integer value.",
        [24] = "More than one g-code command that requires axis words found in block.",
        [25] = "Repeated g-code word found in block.",
        [26] = "No axis words found in block for g-code command or current modal state which requires them.",
        [27] = "Line number value is invalid.",
        [28] = "G-code command is missing a required value word.",
        [29] = "G59.x work coordinate systems are not supported.",
        [30] = "G53 only allowed with G0 and G1 motion modes.",
        [31] = "Axis words found in block when no command or current modal state uses them.",
        [32] = "G2 and G3 arcs require at least one in-plane axis word.",
        [33] = "Motion command target is invalid.",
        [34] = "Arc radius value is invalid.",
        [35] = "G2 and G3 arcs require at least one in-plane offset word.",
        [36] = "Unused value words found in block.",
        [37] = "G43.1 dynamic tool length offset is not assigned to configured tool length axis.",
        [38] = "Tool number greater than max supported value.",
        // Grbl_Esp32 extended codes (as reported by the T1 Pro '$E' list)
        [18] = "No homing cycle defined in settings.",
        [39] = "P parameter exceeds maximum.",
        [48] = "Safety door is triggered.",
        [60] = "Failed to mount SD device.",
        [61] = "Failed to read file.",
        [62] = "Failed to open directory.",
        [63] = "Directory not found.",
        [64] = "File empty.",
        [65] = "File not found.",
        [66] = "Failed to open file.",
        [67] = "Device is busy.",
        [68] = "Failed to delete directory.",
        [69] = "Failed to delete file.",
        [70] = "Bluetooth failed to start.",
        [71] = "WiFi failed to start.",
        [80] = "Number out of range for setting.",
        [81] = "Invalid value for setting.",
        [90] = "Failed to send message.",
        [100] = "Failed to store setting.",
        [101] = "Failed to get setting status.",
        [110] = "Authentication failed.",
        [120] = "Another interface (WiFi/Telnet) is busy.",
        [130] = "Jog cancelled.",
    };

    public static string DescribeAlarm(int code) =>
        Alarms.TryGetValue(code, out var s) ? $"ALARM {code}: {s}" : $"ALARM {code}: Vendor alarm (possible tilt / movement protection). Check the machine stands level and nothing is burning.";

    public static string DescribeError(int code) =>
        Errors.TryGetValue(code, out var s) ? $"error {code}: {s}" : $"error {code}: Unknown error (vendor specific).";
}
