namespace LaserStudio.Core.Vector;

/// <summary>Parametric shape kinds. Generated geometry lives in ShapeFactory.</summary>
public enum ShapeKind { Rectangle, Ellipse, Polygon, Star, Arc, Line }

/// <summary>How a rectangle / polygon / star corner is finished.</summary>
public enum CornerStyle { Sharp, Round, Chamfer }

/// <summary>
/// Parametric description of a shape, stored with the design item so it stays re-editable (and in project files).
/// All sizes in mm. The generated outline fills the box 0..Width × 0..Height (Y up) before item placement/rotation.
/// </summary>
public sealed class ShapeSpec
{
    public ShapeKind Kind { get; set; } = ShapeKind.Rectangle;
    public double Width { get; set; } = 30;
    public double Height { get; set; } = 20;

    /// <summary>Corner finish for Rectangle / Polygon / Star.</summary>
    public CornerStyle Corners { get; set; } = CornerStyle.Sharp;
    /// <summary>Uniform corner radius (Round) or chamfer leg length (Chamfer), mm. Clamped to what fits.</summary>
    public double CornerRadius { get; set; }
    /// <summary>Optional per-corner radii for Rectangle, order: bottom-left, bottom-right, top-right, top-left. Null = uniform.</summary>
    public double[]? CornerRadii { get; set; }

    /// <summary>Number of sides (Polygon, ≥ 3) or points (Star, ≥ 3).</summary>
    public int Sides { get; set; } = 6;
    /// <summary>Star inner radius as a fraction of the outer radius (0.1–0.95).</summary>
    public double StarInnerRatio { get; set; } = 0.5;

    /// <summary>Arc: start angle in degrees (0 = +X, counter-clockwise).</summary>
    public double StartAngleDeg { get; set; }
    /// <summary>Arc: sweep in degrees (−360..360, sign = direction).</summary>
    public double SweepAngleDeg { get; set; } = 90;
    /// <summary>Arc: true = pie slice (closed through the centre), false = open arc stroke.</summary>
    public bool ArcPie { get; set; }

    /// <summary>Line: angle in degrees; Width is the length.</summary>
    public double LineAngleDeg { get; set; }

    public ShapeSpec Clone()
    {
        var c = (ShapeSpec)MemberwiseClone();
        c.CornerRadii = CornerRadii is null ? null : (double[])CornerRadii.Clone();
        return c;
    }
}
