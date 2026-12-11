using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LaserStudio.Core.Imaging;
using LaserStudio.Core.Project;

namespace LaserStudio.App;

/// <summary>
/// WPF implementation of the Core image codec hooks: decodes every format WPF knows (PNG, JPG, BMP, GIF, TIFF…) into a
/// <see cref="GrayImage"/> and encodes rasters as lossless 8-bit grayscale PNG. Registered at startup as
/// <see cref="ProjectFile.DefaultImageDecoder"/> / <see cref="ProjectFile.DefaultImageEncoder"/>.
/// </summary>
public sealed class WpfImageCodec : IImageDecoder, IImageEncoder
{
    public static readonly WpfImageCodec Instance = new();

    /// <summary>No engraving on a 55 mm bed needs more than ~2200 px (0.025 mm); larger images are downscaled to save memory.</summary>
    public const int MaxPixels = 2200;

    /// <summary>Largest declared side (px) accepted before decoding (decompression-bomb guard).</summary>
    public const int MaxDeclaredSide = 16384;
    /// <summary>Largest declared pixel count accepted before decoding (decompression-bomb guard).</summary>
    public const long MaxDeclaredPixels = 100_000_000;

    public GrayImage Decode(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length == 0) throw new InvalidDataException("The image is empty.");
        using var ms = new MemoryStream(data, writable: false);
        // Read only the header first: a tiny file can declare a gigantic image, and decoding it fully (OnLoad) before
        // scaling down would allocate gigabytes.
        var dec = BitmapDecoder.Create(ms, BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        if (dec.Frames.Count == 0) throw new InvalidDataException("The image has no frames.");
        int w = dec.Frames[0].PixelWidth, h = dec.Frames[0].PixelHeight;
        if (w <= 0 || h <= 0 || w > MaxDeclaredSide || h > MaxDeclaredSide || (long)w * h > MaxDeclaredPixels)
            throw new InvalidDataException($"The image size {w}×{h} px is outside the supported range (max {MaxDeclaredSide} px per side, {MaxDeclaredPixels / 1_000_000} megapixels).");
        ms.Position = 0;
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.PreservePixelFormat;
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.StreamSource = ms;
        // Let WIC scale while decoding (aspect ratio kept by setting only one side).
        if (w > MaxPixels || h > MaxPixels)
        {
            if (w >= h) bi.DecodePixelWidth = MaxPixels;
            else bi.DecodePixelHeight = MaxPixels;
        }
        bi.EndInit();
        bi.Freeze();
        return FromBitmapSource(bi);
    }

    /// <summary>Converts any bitmap to gray (alpha composited onto white, see <see cref="GrayImage.FromBgra32"/>), downscaling huge images.</summary>
    public static GrayImage FromBitmapSource(BitmapSource src)
    {
        if (src.PixelWidth > MaxPixels || src.PixelHeight > MaxPixels)
        {
            double s = (double)MaxPixels / Math.Max(src.PixelWidth, src.PixelHeight);
            src = new TransformedBitmap(src, new ScaleTransform(s, s));
        }
        var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int stride = conv.PixelWidth * 4;
        var buf = new byte[stride * conv.PixelHeight];
        conv.CopyPixels(buf, stride, 0);
        return GrayImage.FromBgra32(conv.PixelWidth, conv.PixelHeight, buf, stride);
    }

    public byte[] EncodePng(GrayImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var bmp = BitmapSource.Create(image.Width, image.Height, 96, 96, PixelFormats.Gray8, null, image.Pixels, image.Width);
        var enc = new PngBitmapEncoder { Interlace = PngInterlaceOption.Off };
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }
}
