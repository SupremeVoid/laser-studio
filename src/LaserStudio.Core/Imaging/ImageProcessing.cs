namespace LaserStudio.Core.Imaging;

public enum ImageMode
{
    Threshold,
    Grayscale,
    FloydSteinberg,
    JarvisJudiceNinke,
    Stucki,
    Atkinson,
    Burkes,
    Sierra3,
    Sierra2,
    SierraLite,
    Bayer4,
    Bayer8,
}

public sealed class ImageAdjustments
{
    /// <summary>-1..1, 0 = unchanged.</summary>
    public double Brightness { get; set; }
    /// <summary>-1..1, 0 = unchanged.</summary>
    public double Contrast { get; set; }
    /// <summary>0.2..5, 1 = unchanged. &gt;1 darkens mid-tones.</summary>
    public double Gamma { get; set; } = 1.0;
    public bool Invert { get; set; }
    /// <summary>Pixels at or above this brightness (0..255) are treated as white / not burned.</summary>
    public int WhiteClip { get; set; } = 250;
    /// <summary>Threshold for threshold mode (0..255).</summary>
    public int Threshold { get; set; } = 128;

    public ImageAdjustments Clone() => (ImageAdjustments)MemberwiseClone();
}

/// <summary>Tone adjustment and dithering. Output "darkness" map: 0 = no burn, 1 = full burn.</summary>
public static class ImageProcessing
{
    /// <summary>Applies tone settings and returns darkness values (0 = white/no burn .. 1 = black/full burn).</summary>
    public static float[] ToDarkness(GrayImage img, ImageAdjustments adj)
    {
        var lut = new float[256];
        for (int i = 0; i < 256; i++)
        {
            double v = i / 255.0;
            v = (v - 0.5) * (1 + adj.Contrast) + 0.5 + adj.Brightness;
            v = Math.Clamp(v, 0, 1);
            v = Math.Pow(v, adj.Gamma);
            if (adj.Invert) v = 1 - v;
            double d = 1 - v;
            if (v * 255 >= adj.WhiteClip) d = 0;
            lut[i] = (float)Math.Clamp(d, 0, 1);
        }
        var o = new float[img.Pixels.Length];
        for (int k = 0; k < o.Length; k++) o[k] = lut[img.Pixels[k]];
        // Pixels outside the artwork (e.g. the corners of a rotated image) never burn, whatever the tone settings.
        if (img.Mask is { } mask)
            for (int k = 0; k < o.Length; k++)
                o[k] = mask[k] == 0 ? 0f : o[k] * (mask[k] / 255f);
        return o;
    }

    private static readonly (int dx, int dy, int w)[] FS = { (1, 0, 7), (-1, 1, 3), (0, 1, 5), (1, 1, 1) };
    private static readonly (int dx, int dy, int w)[] JJN =
    {
        (1, 0, 7), (2, 0, 5), (-2, 1, 3), (-1, 1, 5), (0, 1, 7), (1, 1, 5), (2, 1, 3),
        (-2, 2, 1), (-1, 2, 3), (0, 2, 5), (1, 2, 3), (2, 2, 1),
    };
    private static readonly (int dx, int dy, int w)[] STUCKI =
    {
        (1, 0, 8), (2, 0, 4), (-2, 1, 2), (-1, 1, 4), (0, 1, 8), (1, 1, 4), (2, 1, 2),
        (-2, 2, 1), (-1, 2, 2), (0, 2, 4), (1, 2, 2), (2, 2, 1),
    };
    private static readonly (int dx, int dy, int w)[] ATKINSON = { (1, 0, 1), (2, 0, 1), (-1, 1, 1), (0, 1, 1), (1, 1, 1), (0, 2, 1) };
    private static readonly (int dx, int dy, int w)[] BURKES = { (1, 0, 8), (2, 0, 4), (-2, 1, 2), (-1, 1, 4), (0, 1, 8), (1, 1, 4), (2, 1, 2) };
    private static readonly (int dx, int dy, int w)[] SIERRA3 =
    {
        (1, 0, 5), (2, 0, 3), (-2, 1, 2), (-1, 1, 4), (0, 1, 5), (1, 1, 4), (2, 1, 2), (-1, 2, 2), (0, 2, 3), (1, 2, 2),
    };
    private static readonly (int dx, int dy, int w)[] SIERRA2 = { (1, 0, 4), (2, 0, 3), (-2, 1, 1), (-1, 1, 2), (0, 1, 3), (1, 1, 2), (2, 1, 1) };
    private static readonly (int dx, int dy, int w)[] SIERRALITE = { (1, 0, 2), (-1, 1, 1), (0, 1, 1) };

    private static readonly int[,] Bayer4M = { { 0, 8, 2, 10 }, { 12, 4, 14, 6 }, { 3, 11, 1, 9 }, { 15, 7, 13, 5 } };

    private static int[,] BayerMatrix(int n)
    {
        if (n == 2) return new[,] { { 0, 2 }, { 3, 1 } };
        var h = BayerMatrix(n / 2);
        int m = n / 2;
        var r = new int[n, n];
        for (int y = 0; y < m; y++)
            for (int x = 0; x < m; x++)
            {
                int v = 4 * h[y, x];
                r[y, x] = v;
                r[y, x + m] = v + 2;
                r[y + m, x] = v + 3;
                r[y + m, x + m] = v + 1;
            }
        return r;
    }

    /// <summary>
    /// Converts darkness to per-pixel output levels 0..1. Dither/threshold modes produce exactly 0 or 1,
    /// grayscale passes the darkness through. Error diffusion uses serpentine scanning.
    /// </summary>
    public static float[] Render(float[] darkness, int w, int h, ImageMode mode, ImageAdjustments adj)
    {
        switch (mode)
        {
            case ImageMode.Grayscale:
                return (float[])darkness.Clone();
            case ImageMode.Threshold:
                {
                    double t = 1 - adj.Threshold / 255.0;
                    var o = new float[darkness.Length];
                    for (int i = 0; i < o.Length; i++) o[i] = darkness[i] > t ? 1 : 0;
                    return o;
                }
            case ImageMode.Bayer4:
            case ImageMode.Bayer8:
                {
                    int n = mode == ImageMode.Bayer4 ? 4 : 8;
                    var m = n == 4 ? Bayer4M : BayerMatrix(8);
                    var o = new float[darkness.Length];
                    for (int y = 0; y < h; y++)
                        for (int x = 0; x < w; x++)
                            o[y * w + x] = darkness[y * w + x] > (m[y % n, x % n] + 0.5) / (n * n) ? 1 : 0;
                    return o;
                }
            default:
                {
                    var (kernel, div) = mode switch
                    {
                        ImageMode.FloydSteinberg => (FS, 16),
                        ImageMode.JarvisJudiceNinke => (JJN, 48),
                        ImageMode.Stucki => (STUCKI, 42),
                        ImageMode.Atkinson => (ATKINSON, 8),
                        ImageMode.Burkes => (BURKES, 32),
                        ImageMode.Sierra3 => (SIERRA3, 32),
                        ImageMode.Sierra2 => (SIERRA2, 16),
                        ImageMode.SierraLite => (SIERRALITE, 4),
                        _ => (FS, 16),
                    };
                    return Diffuse(darkness, w, h, kernel, div);
                }
        }
    }

    private static float[] Diffuse(float[] src, int w, int h, (int dx, int dy, int w)[] kernel, int div)
    {
        var buf = (float[])src.Clone();
        var o = new float[src.Length];
        for (int y = 0; y < h; y++)
        {
            bool ltr = (y & 1) == 0;
            for (int i = 0; i < w; i++)
            {
                int x = ltr ? i : w - 1 - i;
                int idx = y * w + x;
                float old = buf[idx];
                // A pixel that was white before diffusion stays white: avoids speckles on clean backgrounds.
                float nv = src[idx] <= 0 ? 0 : (old >= 0.5f ? 1f : 0f);
                o[idx] = nv;
                float err = old - nv;
                if (err == 0) continue;
                foreach (var (dx, dy, wt) in kernel)
                {
                    int xx = ltr ? x + dx : x - dx, yy = y + dy;
                    if (xx < 0 || xx >= w || yy >= h) continue;
                    buf[yy * w + xx] += err * wt / div;
                }
            }
        }
        return o;
    }
}
