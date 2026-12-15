using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;

namespace MrdLevelEditor.Formats;

/// <summary>Sprite +0x84. GPU state from the game's preset table (0x3c8ab0).</summary>
public enum Blend : byte
{
    Alpha = 0,      // src*a + dst*(1-a)
    Additive = 1,   // src*a + dst
    Subtract = 2,   // dst - src*a
    Multiply = 3,   // src*dst
    Opaque = 4,     // src
    Screen = 5,     // src*dst + dst*(1-dst); particles only (theirs is numbered 4)
}

/// <summary>
/// Premultiplied BGRA pixels plus mips. A pixel may have colour brighter than its alpha: that is how additive
/// light is stored, since premultiplied "over" (src + dst*(1-a)) with a = 0 is exactly additive blending.
/// </summary>
public sealed class Surface
{
    public sealed record Level(int Width, int Height, byte[] Px);

    public List<Level> Levels { get; } = new();
    public long Bytes => Levels.Sum(l => (long)l.Px.Length);
    public int Width => Levels[0].Width;
    public int Height => Levels[0].Height;
    /// <summary>Size that source rectangles are measured in. The original Switch data stores some textures at half of it.</summary>
    public (int Width, int Height)? LogicalSize { get; init; }

    public Surface(int w, int h, byte[] premultipliedBgra)
    {
        Levels.Add(new Level(w, h, premultipliedBgra));
        while (Levels[^1].Width > 8 && Levels[^1].Height > 8 && Levels.Count < 9) Levels.Add(Halve(Levels[^1]));
    }

    public static Surface FromBitmap(Bitmap bmp, (int, int)? logicalSize = null)
    {
        int w = bmp.Width, h = bmp.Height;
        var px = new byte[w * h * 4];
        var d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try { for (int y = 0; y < h; y++) Marshal.Copy(d.Scan0 + y * d.Stride, px, y * w * 4, w * 4); }
        finally { bmp.UnlockBits(d); }
        return FromStraight(w, h, px, logicalSize);
    }

    /// <summary>From BGRA pixels that are not premultiplied (the array is taken over, not copied).</summary>
    public static Surface FromStraight(int w, int h, byte[] px, (int, int)? logicalSize = null)
    {
        for (int i = 0; i < px.Length; i += 4)
        {
            int a = px[i + 3];
            if (a == 255) continue;
            px[i] = (byte)((px[i] * a + 127) / 255);
            px[i + 1] = (byte)((px[i + 1] * a + 127) / 255);
            px[i + 2] = (byte)((px[i + 2] * a + 127) / 255);
        }
        return new Surface(w, h, px) { LogicalSize = logicalSize };
    }

    static Level Halve(Level s)
    {
        int w = Math.Max(1, s.Width / 2), h = Math.Max(1, s.Height / 2);
        var o = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int r0 = Math.Min(y * 2, s.Height - 1) * s.Width * 4, r1 = Math.Min(y * 2 + 1, s.Height - 1) * s.Width * 4;
            for (int x = 0; x < w; x++)
            {
                int x0 = Math.Min(x * 2, s.Width - 1) * 4, x1 = Math.Min(x * 2 + 1, s.Width - 1) * 4, d = (y * w + x) * 4;
                for (int c = 0; c < 4; c++)
                    o[d + c] = (byte)((s.Px[r0 + x0 + c] + s.Px[r0 + x1 + c] + s.Px[r1 + x0 + c] + s.Px[r1 + x1 + c] + 2) >> 2);
            }
        }
        return new Level(w, h, o);
    }

    /// <summary>Brightest of alpha/colour at a full-resolution pixel (so additive lights are clickable too).</summary>
    public int Coverage(int x, int y)
    {
        int i = (y * Width + x) * 4;
        var p = Levels[0].Px;
        return Math.Max(Math.Max(p[i], p[i + 1]), Math.Max(p[i + 2], p[i + 3]));
    }

    /// <summary>Flattened onto a solid background, at the smallest mip not below maxSize.</summary>
    public Bitmap ToBitmap(Color background, int maxSize)
    {
        int k = 0;
        while (k + 1 < Levels.Count && Math.Max(Levels[k + 1].Width, Levels[k + 1].Height) >= maxSize) k++;
        var l = Levels[k];
        var bmp = new Bitmap(l.Width, l.Height, PixelFormat.Format32bppRgb);
        var row = new byte[l.Width * 4];
        var d = bmp.LockBits(new Rectangle(0, 0, l.Width, l.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int y = 0; y < l.Height; y++)
            {
                for (int x = 0; x < l.Width; x++)
                {
                    int i = (y * l.Width + x) * 4, ia = 255 - l.Px[i + 3], o = x * 4;
                    row[o] = (byte)Math.Min(255, l.Px[i] + background.B * ia / 255);
                    row[o + 1] = (byte)Math.Min(255, l.Px[i + 1] + background.G * ia / 255);
                    row[o + 2] = (byte)Math.Min(255, l.Px[i + 2] + background.R * ia / 255);
                    row[o + 3] = 255;
                }
                Marshal.Copy(row, 0, d.Scan0 + y * d.Stride, row.Length);
            }
        }
        finally { bmp.UnlockBits(d); }
        return bmp;
    }
}

/// <summary>Textured-quad rasteriser onto a premultiplied BGRA buffer.</summary>
public static unsafe class Raster
{
    /// <param name="src">source rectangle in texels (may exceed the texture: repeat or clamp decides)</param>
    /// <param name="m">quad-local (0..src.Width, 0..src.Height) -> destination pixels</param>
    /// <param name="tri">three destination points: draw only inside this triangle</param>
    /// <param name="disc">fade out towards the ellipse that fills the quad (the round particles)</param>
    /// <param name="corners">RGBA tint: one value, or four (top-left, top-right, bottom-left, bottom-right)</param>
    public static void Draw(byte* dst, int dw, int dh, int stride, Surface tex, RectangleF src, Matrix3x2 m,
                            bool repeat, Vector4[] corners, Blend blend, int yMin, int yMax, Vector2[]? tri = null, bool disc = false)
    {
        if (!Matrix3x2.Invert(m, out var inv)) return;
        float w = src.Width, h = src.Height;

        // destination rows touched
        float ty0 = float.MaxValue, ty1 = float.MinValue;
        for (int i = 0; i < 4; i++)
        {
            var p = tri != null ? tri[Math.Min(i, 2)] : Vector2.Transform(new Vector2((i & 1) * w, (i >> 1) * h), m);
            ty0 = Math.Min(ty0, p.Y); ty1 = Math.Max(ty1, p.Y);
        }
        int y0 = Math.Max(Math.Max(0, yMin), (int)Math.Clamp(MathF.Floor(ty0), -1e6f, 1e6f));
        int y1 = Math.Min(Math.Min(dh, yMax), (int)Math.Clamp(MathF.Ceiling(ty1), -1e6f, 1e6f));
        if (y0 >= y1) return;

        // mip: keep at most ~2 texels per destination pixel
        var (lgw, lgh) = tex.LogicalSize ?? (tex.Width, tex.Height);
        float texels = (float)tex.Width / lgw * MathF.Max(MathF.Sqrt(inv.M11 * inv.M11 + inv.M12 * inv.M12), MathF.Sqrt(inv.M21 * inv.M21 + inv.M22 * inv.M22));
        int k = 0;
        while (k + 1 < tex.Levels.Count && texels >= 2f) { k++; texels *= 0.5f; }
        var lv = tex.Levels[k];
        int lw = lv.Width, lh = lv.Height;
        float kx = (float)lw / lgw, ky = (float)lh / lgh;

        // sampling limits for clamp mode: the texture edge, and the source rectangle (no bleeding from atlas neighbours)
        float uLo = Math.Clamp(src.X * kx, 0, lw - 1), uHi = Math.Clamp((src.X + w) * kx - 1, uLo, lw - 1);
        float vLo = Math.Clamp(src.Y * ky, 0, lh - 1), vHi = Math.Clamp((src.Y + h) * ky - 1, vLo, lh - 1);

        bool uniform = corners.Length == 1 || (corners[0] == corners[1] && corners[0] == corners[2] && corners[0] == corners[3]);
        var c = corners[0];
        int tb = (int)(c.Z * c.W * 256 + .5f), tg = (int)(c.Y * c.W * 256 + .5f), tr = (int)(c.X * c.W * 256 + .5f), ta = (int)(c.W * 256 + .5f);
        if (uniform && ta == 0) return;

        fixed (byte* px = lv.Px)
        {
            for (int y = y0; y < y1; y++)
            {
                // u = inv.M11*X + cu , v = inv.M12*X + cv at pixel centres; solve for the X span inside the quad
                float Y = y + 0.5f, cu = inv.M21 * Y + inv.M31, cv = inv.M22 * Y + inv.M32;
                float lo = 0.5f, hi = dw - 0.5f;
                if (!Span(inv.M11, cu, w, ref lo, ref hi) || !Span(inv.M12, cv, h, ref lo, ref hi)) continue;
                if (tri != null && !TriSpan(tri, Y, ref lo, ref hi)) continue;
                int x0 = Math.Max(0, (int)MathF.Ceiling(lo - 0.5f)), x1 = Math.Min(dw - 1, (int)MathF.Floor(hi - 0.5f));
                byte* d = dst + (long)y * stride + x0 * 4;
                for (int x = x0; x <= x1; x++, d += 4)
                {
                    float X = x + 0.5f, u = inv.M11 * X + cu, v = inv.M12 * X + cv;
                    if (u < 0 || v < 0 || u >= w || v >= h) continue;
                    float su = (src.X + u) * kx - 0.5f, sv = (src.Y + v) * ky - 0.5f;
                    int ix0, ix1, iy0, iy1, fx, fy;
                    if (repeat)
                    {
                        int fu = (int)MathF.Floor(su), fv = (int)MathF.Floor(sv);
                        fx = (int)((su - fu) * 256); fy = (int)((sv - fv) * 256);
                        ix0 = Mod(fu, lw); ix1 = Mod(fu + 1, lw); iy0 = Mod(fv, lh); iy1 = Mod(fv + 1, lh);
                    }
                    else
                    {
                        su = su < uLo ? uLo : su > uHi ? uHi : su;
                        sv = sv < vLo ? vLo : sv > vHi ? vHi : sv;
                        ix0 = (int)su; iy0 = (int)sv;
                        fx = (int)((su - ix0) * 256); fy = (int)((sv - iy0) * 256);
                        ix1 = Math.Min(ix0 + 1, lw - 1); iy1 = Math.Min(iy0 + 1, lh - 1);
                    }
                    byte* p00 = px + ((long)iy0 * lw + ix0) * 4, p10 = px + ((long)iy0 * lw + ix1) * 4;
                    byte* p01 = px + ((long)iy1 * lw + ix0) * 4, p11 = px + ((long)iy1 * lw + ix1) * 4;
                    if ((*(uint*)p00 | *(uint*)p10 | *(uint*)p01 | *(uint*)p11) == 0 && blend <= Blend.Subtract) continue;
                    int w11 = fx * fy, w10 = (fx << 8) - w11, w01 = (fy << 8) - w11, w00 = 65536 - w11 - w10 - w01;
                    int b = (p00[0] * w00 + p10[0] * w10 + p01[0] * w01 + p11[0] * w11 + 32768) >> 16;
                    int g = (p00[1] * w00 + p10[1] * w10 + p01[1] * w01 + p11[1] * w11 + 32768) >> 16;
                    int r = (p00[2] * w00 + p10[2] * w10 + p01[2] * w01 + p11[2] * w11 + 32768) >> 16;
                    int a = (p00[3] * w00 + p10[3] * w10 + p01[3] * w01 + p11[3] * w11 + 32768) >> 16;
                    if (!uniform)
                    {
                        var cc = Vector4.Lerp(Vector4.Lerp(corners[0], corners[1], u / w), Vector4.Lerp(corners[2], corners[3], u / w), v / h);
                        tb = (int)(cc.Z * cc.W * 256); tg = (int)(cc.Y * cc.W * 256); tr = (int)(cc.X * cc.W * 256); ta = (int)(cc.W * 256);
                    }
                    if (disc)
                    {
                        float dx = u / w * 2 - 1, dy = v / h * 2 - 1, far = dx * dx + dy * dy;
                        if (far >= 1) continue;
                        if (far > .81f)
                        {
                            int k256 = (int)((1 - MathF.Sqrt(far)) * 2560);
                            b = b * k256 >> 8; g = g * k256 >> 8; r = r * k256 >> 8; a = a * k256 >> 8;
                        }
                    }
                    b = (b * tb) >> 8; g = (g * tg) >> 8; r = (r * tr) >> 8; a = (a * ta) >> 8;
                    switch (blend)
                    {
                        case Blend.Additive:
                            d[0] = Sat(d[0] + b); d[1] = Sat(d[1] + g); d[2] = Sat(d[2] + r);
                            break;
                        case Blend.Subtract:
                            d[0] = (byte)Math.Max(0, d[0] - b); d[1] = (byte)Math.Max(0, d[1] - g); d[2] = (byte)Math.Max(0, d[2] - r);
                            break;
                        case Blend.Multiply:
                            d[0] = (byte)(d[0] * b / 255); d[1] = (byte)(d[1] * g / 255); d[2] = (byte)(d[2] * r / 255);
                            break;
                        case Blend.Screen:
                            d[0] = Sat((d[0] * (b + 255 - d[0]) + 127) / 255); d[1] = Sat((d[1] * (g + 255 - d[1]) + 127) / 255); d[2] = Sat((d[2] * (r + 255 - d[2]) + 127) / 255);
                            break;
                        case Blend.Opaque:
                            d[0] = Sat(b); d[1] = Sat(g); d[2] = Sat(r); d[3] = 255;
                            break;
                        default:
                            int ia = 255 - a;
                            d[0] = Sat(b + (d[0] * ia + 127) / 255); d[1] = Sat(g + (d[1] * ia + 127) / 255);
                            d[2] = Sat(r + (d[2] * ia + 127) / 255); d[3] = Sat(a + (d[3] * ia + 127) / 255);
                            break;
                    }
                }
            }
        }
    }

    static byte Sat(int v) => v > 255 ? (byte)255 : (byte)v;
    static int Mod(int a, int n) { a %= n; return a < 0 ? a + n : a; }

    static bool TriSpan(Vector2[] t, float y, ref float lo, ref float hi)
    {
        float a = float.MaxValue, b = float.MinValue;
        for (int i = 0; i < 3; i++)
        {
            var p = t[i]; var q = t[(i + 1) % 3];
            if (p.Y > q.Y) (p, q) = (q, p);
            if (y < p.Y || y > q.Y || q.Y - p.Y < 1e-6f) continue;
            float x = p.X + (q.X - p.X) * (y - p.Y) / (q.Y - p.Y);
            a = Math.Min(a, x); b = Math.Max(b, x);
        }
        lo = Math.Max(lo, a); hi = Math.Min(hi, b);
        return lo <= hi;
    }

    /// <summary>Narrow [lo,hi] to the X where 0 &lt;= k*X + c &lt; size.</summary>
    static bool Span(float k, float c, float size, ref float lo, ref float hi)
    {
        if (MathF.Abs(k) < 1e-9f) return c >= 0 && c < size;
        float a = -c / k, b = (size - c) / k;
        if (a > b) (a, b) = (b, a);
        lo = Math.Max(lo, a); hi = Math.Min(hi, b);
        return lo <= hi;
    }
}
