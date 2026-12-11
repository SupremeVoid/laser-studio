using System.Text.Json;

namespace LaserStudio.Core.Vector;

public enum TextAlign { Left, Center, Right }

/// <summary>
/// Editable parameters of a text item, stored as JSON in VectorItem.TextSpecJson (and therefore in project files).
/// Rendering to outlines needs system fonts and lives in the App.
/// </summary>
public sealed class TextSpec
{
    public string Text { get; set; } = "Hello";
    public string Font { get; set; } = "Segoe UI";
    /// <summary>Height of a capital "H" in mm at natural size (before the item box is stretched).</summary>
    public double CapHeightMm { get; set; } = 8;
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public bool Filled { get; set; } = true;
    public TextAlign Align { get; set; } = TextAlign.Left;
    /// <summary>Extra space between letters in mm (0 = font default incl. kerning; may be negative).</summary>
    public double LetterSpacingMm { get; set; }
    /// <summary>Line distance as a multiple of the font's normal line height (multi-line text).</summary>
    public double LineSpacing { get; set; } = 1.0;

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = false };

    public string ToJson() => JsonSerializer.Serialize(this, Opts);

    /// <summary>Parses a stored spec; null when absent, malformed, or from an older free-form format.</summary>
    public static TextSpec? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var s = JsonSerializer.Deserialize<TextSpec>(json, Opts);
            if (s is null || string.IsNullOrEmpty(s.Text) || string.IsNullOrWhiteSpace(s.Font)) return null;
            if (!double.IsFinite(s.CapHeightMm) || s.CapHeightMm <= 0) s.CapHeightMm = 8;
            if (!double.IsFinite(s.LetterSpacingMm)) s.LetterSpacingMm = 0;
            if (!double.IsFinite(s.LineSpacing) || s.LineSpacing <= 0) s.LineSpacing = 1;
            return s;
        }
        catch (JsonException) { return null; }
    }

    public TextSpec Clone() => (TextSpec)MemberwiseClone();

    /// <summary>Short label for the object list, e.g. Text "Hello wor…".</summary>
    public string DisplayName
    {
        get
        {
            var one = Text.Replace("\r", "").Replace('\n', ' ');
            return $"Text \"{(one.Length > 20 ? one[..20] + "…" : one)}\"";
        }
    }
}
