namespace LolAi.Core;

public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public double CenterX => X + Width / 2.0;
    public double CenterY => Y + Height / 2.0;
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public PixelRect Clamp(int w, int h)
    {
        var x = Math.Clamp(X, 0, w);
        var y = Math.Clamp(Y, 0, h);
        return new(x, y, Math.Clamp(Right, 0, w) - x, Math.Clamp(Bottom, 0, h) - y);
    }
    public bool Fits(int w, int h) => X >= 0 && Y >= 0 && Width > 0 && Height > 0 && (long)X + Width <= w && (long)Y + Height <= h;
    public PixelRect Union(PixelRect o)
    {
        if (IsEmpty) return o;
        if (o.IsEmpty) return this;
        var x = Math.Min(X, o.X);
        var y = Math.Min(Y, o.Y);
        return new(x, y, Math.Max(Right, o.Right) - x, Math.Max(Bottom, o.Bottom) - y);
    }
}

// 32-bit BGRA pixel buffer with the small set of preprocessing steps needed for OCR and icon hashing.
public sealed class PixelImage
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Bgra { get; }

    public PixelImage(int width, int height, byte[] bgra)
    {
        if (width <= 0 || height <= 0 || bgra.Length != (long)width * height * 4)
            throw new ArgumentException("Invalid BGRA buffer.");
        Width = width;
        Height = height;
        Bgra = bgra;
    }

    public PixelImage Crop(PixelRect r)
    {
        r = r.Clamp(Width, Height);
        if (r.IsEmpty) throw new ArgumentException("Crop outside image.");
        var dst = new byte[r.Width * r.Height * 4];
        for (var y = 0; y < r.Height; y++)
            Buffer.BlockCopy(Bgra, ((r.Y + y) * Width + r.X) * 4, dst, y * r.Width * 4, r.Width * 4);
        return new(r.Width, r.Height, dst);
    }

    // Bilinear resample.
    public PixelImage Resize(int width, int height)
    {
        var dst = new byte[width * height * 4];
        var sx = (double)Width / width;
        var sy = (double)Height / height;
        for (var y = 0; y < height; y++)
        {
            var fy = Math.Max(0, (y + 0.5) * sy - 0.5);
            var y0 = Math.Min((int)fy, Height - 1);
            var y1 = Math.Min(y0 + 1, Height - 1);
            var wy = fy - y0;
            for (var x = 0; x < width; x++)
            {
                var fx = Math.Max(0, (x + 0.5) * sx - 0.5);
                var x0 = Math.Min((int)fx, Width - 1);
                var x1 = Math.Min(x0 + 1, Width - 1);
                var wx = fx - x0;
                for (var c = 0; c < 4; c++)
                {
                    double a = Bgra[(y0 * Width + x0) * 4 + c], b = Bgra[(y0 * Width + x1) * 4 + c];
                    double d = Bgra[(y1 * Width + x0) * 4 + c], e = Bgra[(y1 * Width + x1) * 4 + c];
                    dst[(y * width + x) * 4 + c] = (byte)Math.Round((a * (1 - wx) + b * wx) * (1 - wy) + (d * (1 - wx) + e * wx) * wy);
                }
            }
        }
        return new(width, height, dst);
    }

    public PixelImage Scale(double factor) =>
        Resize(Math.Max(1, (int)Math.Round(Width * factor)), Math.Max(1, (int)Math.Round(Height * factor)));

    public static byte Luma(byte b, byte g, byte r) => (byte)((r * 299 + g * 587 + b * 114) / 1000);

    // Grayscale with a 1st–99th percentile contrast stretch, for dim or low-contrast text.
    public PixelImage ContrastStretched()
    {
        var gray = new byte[Width * Height];
        var hist = new int[256];
        for (var i = 0; i < gray.Length; i++)
        {
            gray[i] = Luma(Bgra[i * 4], Bgra[i * 4 + 1], Bgra[i * 4 + 2]);
            hist[gray[i]]++;
        }
        int lo = Percentile(hist, gray.Length, 0.01), hi = Percentile(hist, gray.Length, 0.99);
        if (hi - lo < 8) { lo = 0; hi = 255; }
        var dst = new byte[Bgra.Length];
        for (var i = 0; i < gray.Length; i++)
        {
            var v = (byte)Math.Clamp((gray[i] - lo) * 255 / (hi - lo), 0, 255);
            dst[i * 4] = dst[i * 4 + 1] = dst[i * 4 + 2] = v;
            dst[i * 4 + 3] = 255;
        }
        return new(Width, Height, dst);
    }

    // Card text is white/pale gold; icons are saturated. Darkening saturated pixels keeps busy
    // icons from disrupting OCR layout analysis, then the contrast stretch helps dim text.
    public PixelImage TextEmphasis(double maxSaturation = 0.35)
    {
        var dst = (byte[])Bgra.Clone();
        for (var i = 0; i < dst.Length; i += 4)
        {
            int b = dst[i], g = dst[i + 1], r = dst[i + 2];
            int max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            if (max > 0 && (max - min) / (double)max > maxSaturation) dst[i] = dst[i + 1] = dst[i + 2] = 0;
        }
        return new PixelImage(Width, Height, dst).ContrastStretched();
    }

    static int Percentile(int[] hist, int total, double p)
    {
        var target = total * p;
        var sum = 0;
        for (var i = 0; i < 256; i++) if ((sum += hist[i]) >= target) return i;
        return 255;
    }

    // 64-bit difference hash over a 9x8 grayscale thumbnail; robust to scale and mild color shifts.
    public ulong DifferenceHash()
    {
        var small = Resize(9, 8);
        ulong hash = 0;
        var bit = 0;
        for (var y = 0; y < 8; y++)
            for (var x = 0; x < 8; x++, bit++)
            {
                int i = (y * 9 + x) * 4, j = (y * 9 + x + 1) * 4;
                if (Luma(small.Bgra[i], small.Bgra[i + 1], small.Bgra[i + 2]) > Luma(small.Bgra[j], small.Bgra[j + 1], small.Bgra[j + 2]))
                    hash |= 1UL << bit;
            }
        return hash;
    }

    public static int HammingDistance(ulong a, ulong b) => System.Numerics.BitOperations.PopCount(a ^ b);

    // Composites transparent icon pixels over black, matching the dark card background.
    public PixelImage OverBlack()
    {
        var dst = new byte[Bgra.Length];
        for (var i = 0; i < Bgra.Length; i += 4)
        {
            var a = Bgra[i + 3];
            dst[i] = (byte)(Bgra[i] * a / 255);
            dst[i + 1] = (byte)(Bgra[i + 1] * a / 255);
            dst[i + 2] = (byte)(Bgra[i + 2] * a / 255);
            dst[i + 3] = 255;
        }
        return new(Width, Height, dst);
    }
}
