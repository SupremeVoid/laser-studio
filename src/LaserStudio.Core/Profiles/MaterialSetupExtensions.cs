using LaserStudio.Core.Project;

namespace LaserStudio.Core.Profiles;

/// <summary>Conversions between a profile's <see cref="MaterialSetup"/> preset and a placed <see cref="MaterialPiece"/>.</summary>
public static class MaterialSetupExtensions
{
    /// <summary>
    /// Creates a material piece from a setup. A null X/Y in the setup means "centre on the bed". The piece is clamped so
    /// that it lies on the bed; non-finite or non-positive sizes fall back to the MaterialPiece defaults.
    /// </summary>
    public static MaterialPiece ToMaterialPiece(this MaterialSetup setup, string kind = "", string? name = null,
        double bedWidthMm = 55, double bedHeightMm = 55)
    {
        ArgumentNullException.ThrowIfNull(setup);
        var piece = new MaterialPiece { Kind = kind ?? "", Name = string.IsNullOrWhiteSpace(name) ? (string.IsNullOrWhiteSpace(kind) ? "Material" : kind) : name };
        double w = double.IsFinite(setup.Width) && setup.Width > 0 ? setup.Width : piece.Width;
        double h = double.IsFinite(setup.Height) && setup.Height > 0 ? setup.Height : piece.Height;
        piece.Width = Math.Min(w, bedWidthMm);
        piece.Height = Math.Min(h, bedHeightMm);
        piece.ThicknessMm = double.IsFinite(setup.ThicknessMm) ? Math.Clamp(setup.ThicknessMm, 0, ProfileRules.MaxThicknessMm) : piece.ThicknessMm;
        piece.Shape = setup.Ellipse ? MaterialShape.Ellipse : MaterialShape.Rectangle;
        double x = setup.X is double sx && double.IsFinite(sx) ? sx : (bedWidthMm - piece.Width) / 2;
        double y = setup.Y is double sy && double.IsFinite(sy) ? sy : (bedHeightMm - piece.Height) / 2;
        piece.X = Math.Clamp(x, 0, Math.Max(0, bedWidthMm - piece.Width));
        piece.Y = Math.Clamp(y, 0, Math.Max(0, bedHeightMm - piece.Height));
        return piece;
    }

    /// <summary>Creates a setup preset from a placed piece (optionally without its position, i.e. "centre on the bed").</summary>
    public static MaterialSetup ToMaterialSetup(this MaterialPiece piece, bool includePosition = true)
    {
        ArgumentNullException.ThrowIfNull(piece);
        return new MaterialSetup
        {
            Width = piece.Width,
            Height = piece.Height,
            ThicknessMm = piece.ThicknessMm,
            Ellipse = piece.Shape == MaterialShape.Ellipse,
            X = includePosition ? piece.X : null,
            Y = includePosition ? piece.Y : null,
        };
    }

    /// <summary>The material piece described by a profile's setup (Kind = profile material), or null when the profile has none.</summary>
    public static MaterialPiece? ToMaterialPiece(this MaterialProfile profile, double bedWidthMm = 55, double bedHeightMm = 55)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.Setup?.ToMaterialPiece(profile.Material, null, bedWidthMm, bedHeightMm);
    }

    /// <summary>Stores the piece's size, thickness, shape and (optionally) position as the profile's setup.</summary>
    public static void CaptureSetup(this MaterialProfile profile, MaterialPiece piece, bool includePosition = true)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Setup = piece.ToMaterialSetup(includePosition);
        if (string.IsNullOrWhiteSpace(profile.Material) && !string.IsNullOrWhiteSpace(piece.Kind)) profile.Material = piece.Kind;
    }
}
