namespace LaserStudio.Core.Imaging;

/// <summary>8-bit grayscale image, 0 = black (burn), 255 = white (no burn). Row-major, top row first.</summary>
public sealed class GrayImage
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Pixels { get; }

    /// <summary>
    /// Optional per-pixel coverage (0 = outside the artwork, never burned; 255 = fully inside). Null = everything is
    /// artwork. Produced by <see cref="Rotate"/> so the corners of a rotated image's bounding box stay unburned even
    /// when the tone settings invert white.
    /// </summary>
    public byte[]? Mask { get; }

    public GrayImage(int width, int height, byte[]? pixels = null) : this(width, height, pixels, null) { }

    public GrayImage(int width, int height, byte[]? pixels, byte[]? mask)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        Width = width;
        Height = height;
        Pixels = pixels ?? new byte[width * height];
        if (Pixels.Length != width * height) throw new ArgumentException("Pixel buffer size mismatch.");
        if (mask != null && mask.Length != width * height) throw new ArgumentException("Mask buffer size mismatch.");
        Mask = mask;
    }

    /// <summary>Coverage of a pixel, 0..1 (1 when there is no mask).</summary>
    public double CoverageAt(int x, int y) => Mask == null ? 1.0 : Mask[y * Width + x] / 255.0;

    public byte this[int x, int y]
    {
        get => Pixels[y * Width + x];
        set => Pixels[y * Width + x] = value;
    }

    /// <summary>Builds a gray image from BGRA32 pixels, compositing alpha onto white (Rec.601 luma).</summary>
    public static GrayImage FromBgra32(int width, int height, ReadOnlySpan<byte> bgra, int stride)
    {
        var img = new GrayImage(width, height);
        for (int y = 0; y < height; y++)
        {
            var row = bgra.Slice(y * stride, width * 4);
            for (int x = 0; x < width; x++)
            {
                double b = row[x * 4], g = row[x * 4 + 1], r = row[x * 4 + 2], a = row[x * 4 + 3] / 255.0;
                double luma = 0.299 * r + 0.587 * g + 0.114 * b;
                double v = luma * a + 255 * (1 - a);
                img.Pixels[y * width + x] = (byte)Math.Clamp(Math.Round(v), 0, 255);
            }
        }
        return img;
    }

    public GrayImage Clone() => new(Width, Height, (byte[])Pixels.Clone(), (byte[]?)Mask?.Clone());

    /// <summary>Resample to the target grid: box/area-average when shrinking, bilinear when enlarging.</summary>
    public GrayImage Resample(int newW, int newH)
    {
        newW = Math.Max(1, newW);
        newH = Math.Max(1, newH);
        var dst = ResampleChannel(newW, newH);
        if (Mask == null) return dst;
        var m = new GrayImage(Width, Height, Mask).ResampleChannel(newW, newH);
        return new GrayImage(newW, newH, dst.Pixels, m.Pixels);
    }

    private GrayImage ResampleChannel(int newW, int newH)
    {
        var dst = new GrayImage(newW, newH);
        double sx = (double)Width / newW, sy = (double)Height / newH;
        bool shrink = sx >= 1 && sy >= 1;
        for (int y = 0; y < newH; y++)
        {
            for (int x = 0; x < newW; x++)
            {
                double v;
                if (shrink)
                {
                    double x0 = x * sx, x1 = (x + 1) * sx, y0 = y * sy, y1 = (y + 1) * sy;
                    double sum = 0, area = 0;
                    for (int yy = (int)Math.Floor(y0); yy < Math.Min(Height, (int)Math.Ceiling(y1)); yy++)
                    {
                        double wy = Math.Min(y1, yy + 1) - Math.Max(y0, yy);
                        if (wy <= 0) continue;
                        for (int xx = (int)Math.Floor(x0); xx < Math.Min(Width, (int)Math.Ceiling(x1)); xx++)
                        {
                            double wx = Math.Min(x1, xx + 1) - Math.Max(x0, xx);
                            if (wx <= 0) continue;
                            sum += Pixels[yy * Width + xx] * wx * wy;
                            area += wx * wy;
                        }
                    }
                    v = area > 0 ? sum / area : 255;
                }
                else
                {
                    double fx = Math.Clamp((x + 0.5) * sx - 0.5, 0, Width - 1);
                    double fy = Math.Clamp((y + 0.5) * sy - 0.5, 0, Height - 1);
                    int ix = (int)fx, iy = (int)fy;
                    int ix1 = Math.Min(ix + 1, Width - 1), iy1 = Math.Min(iy + 1, Height - 1);
                    double tx = fx - ix, ty = fy - iy;
                    double a = Pixels[iy * Width + ix] * (1 - tx) + Pixels[iy * Width + ix1] * tx;
                    double b = Pixels[iy1 * Width + ix] * (1 - tx) + Pixels[iy1 * Width + ix1] * tx;
                    v = a * (1 - ty) + b * ty;
                }
                dst.Pixels[y * newW + x] = (byte)Math.Clamp(Math.Round(v), 0, 255);
            }
        }
        return dst;
    }

    public GrayImage FlipHorizontal() => Remap(Width, Height, (x, y) => (Width - 1 - x, y));

    public GrayImage FlipVertical() => Remap(Width, Height, (x, y) => (x, Height - 1 - y));

    public GrayImage Rotate90Clockwise() => Remap(Height, Width, (x, y) => (y, Height - 1 - x));

    /// <summary>Exact 90° counter-clockwise rotation (as displayed).</summary>
    public GrayImage Rotate90CounterClockwise() => Remap(Height, Width, (x, y) => (Width - 1 - y, x));

    public GrayImage Rotate180() => Remap(Width, Height, (x, y) => (Width - 1 - x, Height - 1 - y));

    /// <summary>Builds a new image of size w×h where dst(x,y) = this(src(x,y)); the mask follows the pixels.</summary>
    private GrayImage Remap(int w, int h, Func<int, int, (int X, int Y)> src)
    {
        var p = new byte[w * h];
        var m = Mask == null ? null : new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var (sx, sy) = src(x, y);
                int k = sy * Width + sx;
                p[y * w + x] = Pixels[k];
                if (m != null) m[y * w + x] = Mask![k];
            }
        return new GrayImage(w, h, p, m);
    }

    /// <summary>
    /// Rotates the image counter-clockwise (as displayed, i.e. with Y pointing up on the bed) by any angle about its
    /// centre. The result is the axis-aligned bounding box of the rotated image (square pixels assumed). Pixels are
    /// sampled bilinearly; everything outside the source gets <see cref="Mask"/> = 0 (no burn) and value 255 (white).
    /// Multiples of 90° are exact.
    /// </summary>
    public GrayImage Rotate(double angleDeg)
    {
        double a = NormalizeDeg(angleDeg);
        if (a == 0) return Clone();
        if (Math.Abs(a - 90) < 1e-9) return Rotate90CounterClockwise();
        if (Math.Abs(a - 180) < 1e-9) return Rotate180();
        if (Math.Abs(a - 270) < 1e-9) return Rotate90Clockwise();

        double r = a * Math.PI / 180, c = Math.Cos(r), s = Math.Sin(r);
        int w = Math.Max(1, (int)Math.Ceiling(Math.Abs(Width * c) + Math.Abs(Height * s) - 1e-6));
        int h = Math.Max(1, (int)Math.Ceiling(Math.Abs(Width * s) + Math.Abs(Height * c) - 1e-6));
        if ((long)w * h > 100_000_000) throw new InvalidOperationException("Rotated image too large.");
        var px = new byte[w * h];
        var mk = new byte[w * h];
        double dcx = w / 2.0, dcy = h / 2.0, scx = Width / 2.0, scy = Height / 2.0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                // Destination pixel centre relative to the centre, Y up.
                double wx = x + 0.5 - dcx, wy = -(y + 0.5 - dcy);
                // Inverse rotation (by -a) into source space.
                double sx = c * wx + s * wy, sy = -s * wx + c * wy;
                double fx = sx + scx - 0.5, fy = -sy + scy - 0.5; // source pixel-centre coordinates
                int ix = (int)Math.Floor(fx), iy = (int)Math.Floor(fy);
                double tx = fx - ix, ty = fy - iy;
                double cov = 0, val = 0;
                for (int k = 0; k < 4; k++)
                {
                    int xx = ix + (k & 1), yy = iy + (k >> 1);
                    if (xx < 0 || yy < 0 || xx >= Width || yy >= Height) continue;
                    double wgt = ((k & 1) == 1 ? tx : 1 - tx) * ((k >> 1) == 1 ? ty : 1 - ty);
                    int idx = yy * Width + xx;
                    double m = Mask == null ? 1.0 : Mask[idx] / 255.0;
                    cov += wgt * m;
                    val += wgt * m * Pixels[idx];
                }
                int o = y * w + x;
                if (cov <= 1e-6) { px[o] = 255; mk[o] = 0; continue; }
                px[o] = (byte)Math.Clamp(Math.Round(val / cov), 0, 255);
                mk[o] = (byte)Math.Clamp(Math.Round(cov * 255), 0, 255);
            }
        }
        return new GrayImage(w, h, px, mk);
    }

    /// <summary>Angle in [0, 360); values within 1e-9 of a full turn become 0.</summary>
    public static double NormalizeDeg(double deg)
    {
        if (double.IsNaN(deg) || double.IsInfinity(deg)) return 0;
        double a = deg % 360;
        if (a < 0) a += 360;
        if (a < 1e-9 || 360 - a < 1e-9) return 0;
        return a;
    }
}
