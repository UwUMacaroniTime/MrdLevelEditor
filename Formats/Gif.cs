using System.Drawing;

namespace MrdLevelEditor.Formats;

/// <summary>
/// One palette for a whole animation, so that colours don't flicker between frames.
/// Index 0 is transparent, 1 is the exact background colour, the rest are picked from the pictures.
/// </summary>
public sealed class GifPalette
{
    const int Bits = 6, Bins = 1 << (Bits * 3);
    readonly long[] count = new long[Bins], sumR = new long[Bins], sumG = new long[Bins], sumB = new long[Bins];
    readonly short[] nearest = new short[Bins];
    readonly int background;
    readonly List<(int R, int G, int B)> colors = new();
    public byte[] Table { get; } = new byte[768];

    public GifPalette(Color background) => this.background = background.ToArgb() & 0xffffff;

    static int Bin(int r, int g, int b) => r >> 2 << 12 | g >> 2 << 6 | b >> 2;

    /// <summary>Count the colours of a BGRA picture whose alpha is 0 or 255.</summary>
    public void Add(byte[] px)
    {
        for (int i = 0; i < px.Length; i += 4)
        {
            if (px[i + 3] == 0) continue;
            int k = Bin(px[i + 2], px[i + 1], px[i]);
            count[k]++; sumR[k] += px[i + 2]; sumG[k] += px[i + 1]; sumB[k] += px[i];
        }
    }

    sealed class Box
    {
        public List<(float[] C, float W)> Points;
        public float[] Mean = new float[3];
        public int Axis; public float Error;

        public Box(List<(float[] C, float W)> points)
        {
            Points = points;
            float total = points.Sum(p => p.W);
            for (int a = 0; a < 3; a++)
            {
                float mean = points.Sum(p => p.C[a] * p.W) / total, err = points.Sum(p => (p.C[a] - mean) * (p.C[a] - mean) * p.W);
                Mean[a] = mean;
                if (err > Error) { Error = err; Axis = a; }
            }
        }
    }

    /// <summary>Choose the colours: keep splitting whichever group is worst represented by a single colour.</summary>
    public void Build()
    {
        colors.Clear();
        colors.Add((0, 0, 0));
        colors.Add((background >> 16, background >> 8 & 255, background & 255));
        var points = new List<(float[] C, float W)>();
        for (int k = 0; k < Bins; k++)
            if (count[k] > 0)       // square root: large flat areas must not starve small details
                points.Add((new[] { (float)sumR[k] / count[k], (float)sumG[k] / count[k], (float)sumB[k] / count[k] }, MathF.Sqrt(count[k])));
        if (points.Count > 0)
        {
            var boxes = new List<Box> { new(points) };
            while (boxes.Count < 254)
            {
                var b = boxes.MaxBy(x => x.Error)!;
                var lo = b.Points.Where(p => p.C[b.Axis] < b.Mean[b.Axis]).ToList();
                var hi = b.Points.Where(p => p.C[b.Axis] >= b.Mean[b.Axis]).ToList();
                if (b.Error < 1e-3f || lo.Count == 0 || hi.Count == 0) break;
                boxes.Remove(b);
                boxes.Add(new Box(lo)); boxes.Add(new Box(hi));
            }
            foreach (var b in boxes) colors.Add(((int)(b.Mean[0] + .5f), (int)(b.Mean[1] + .5f), (int)(b.Mean[2] + .5f)));
        }
        Array.Clear(Table);
        for (int i = 0; i < colors.Count; i++) { Table[i * 3] = (byte)colors[i].R; Table[i * 3 + 1] = (byte)colors[i].G; Table[i * 3 + 2] = (byte)colors[i].B; }
        Array.Fill(nearest, (short)-1);
    }

    static readonly int[] Bayer = { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 };

    /// <summary>Palette indices of a BGRA picture whose alpha is 0 or 255. The dither pattern is fixed, so it doesn't crawl.</summary>
    public byte[] Map(byte[] px, int width, bool dither)
    {
        var o = new byte[px.Length / 4];
        for (int i = 0; i < o.Length; i++)
        {
            int k = i * 4, r = px[k + 2], g = px[k + 1], b = px[k];
            if (px[k + 3] == 0) continue;
            if ((r << 16 | g << 8 | b) == background) { o[i] = 1; continue; }
            if (dither)
            {
                int d = Bayer[(i / width & 3) * 4 + (i % width & 3)] / 2 - 4;
                r = Math.Clamp(r + d, 0, 255); g = Math.Clamp(g + d, 0, 255); b = Math.Clamp(b + d, 0, 255);
            }
            int bin = Bin(r, g, b);
            if (nearest[bin] < 0) nearest[bin] = Nearest(r >> 2 << 2 | r >> 6, g >> 2 << 2 | g >> 6, b >> 2 << 2 | b >> 6);
            o[i] = (byte)nearest[bin];
        }
        return o;
    }

    short Nearest(int r, int g, int b)
    {
        int best = 1, bestD = int.MaxValue;
        for (int i = 1; i < colors.Count; i++)
        {
            int dr = colors[i].R - r, dg = colors[i].G - g, db = colors[i].B - b, d = dr * dr * 2 + dg * dg * 4 + db * db;
            if (d < bestD) { bestD = d; best = i; }
        }
        return (short)best;
    }
}

/// <summary>Animated GIF89a, repeating forever. Frames are palette indices; only what changes is stored.</summary>
public sealed class GifWriter : IDisposable
{
    readonly Stream s;
    readonly int w, h;
    readonly bool transparent;
    byte[]? shown, pending;      // picture before the pending frame / the pending frame itself
    int pendingDelay;

    /// <summary>Frames written so far (equal neighbours become one).</summary>
    public int Frames { get; private set; }

    /// <param name="transparent">index 0 is see-through in the result; otherwise the frames must not contain it</param>
    public GifWriter(Stream stream, int width, int height, byte[] palette, bool transparent)
    {
        s = stream; w = width; h = height; this.transparent = transparent;
        s.Write("GIF89a"u8);
        U16(w); U16(h);
        s.Write(new byte[] { 0xf7, 0, 0 });
        s.Write(palette, 0, 768);
        s.Write(new byte[] { 0x21, 0xff, 11 });
        s.Write("NETSCAPE2.0"u8);
        s.Write(new byte[] { 3, 1, 0, 0, 0 });
    }

    void U16(int v) { s.WriteByte((byte)v); s.WriteByte((byte)(v >> 8)); }

    /// <param name="delay">hundredths of a second</param>
    public void Add(byte[] frame, int delay)
    {
        if (pending != null && pendingDelay + delay <= 65535 && pending.AsSpan().SequenceEqual(frame)) { pendingDelay += delay; return; }
        Flush();
        pending = frame; pendingDelay = delay;
    }

    public void Finish()
    {
        Flush();
        s.WriteByte(0x3b);
        s.Flush();
    }

    void Flush()
    {
        if (pending is not { } f) return;
        // See-through: every frame is cleared before the next, so store its visible part. Otherwise store what differs.
        var old = transparent ? null : shown;
        int x0 = w, y0 = h, x1 = -1, y1 = -1;
        for (int y = 0, i = 0; y < h; y++)
            for (int x = 0; x < w; x++, i++)
            {
                if (old != null ? f[i] == old[i] : transparent && f[i] == 0) continue;
                x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = y;
            }
        if (x1 < 0) x0 = y0 = x1 = y1 = 0;
        int fw = x1 - x0 + 1, fh = y1 - y0 + 1;
        var part = new byte[fw * fh];
        for (int y = 0; y < fh; y++)
            for (int x = 0; x < fw; x++)
            {
                int i = (y0 + y) * w + x0 + x;
                part[y * fw + x] = old != null && f[i] == old[i] ? (byte)0 : f[i];
            }
        s.Write(new byte[] { 0x21, 0xf9, 4, (byte)((transparent ? 2 : 1) << 2 | 1) });
        U16(pendingDelay);
        s.Write(new byte[] { 0, 0, 0x2c });
        U16(x0); U16(y0); U16(fw); U16(fh);
        s.WriteByte(0);
        Lzw(part);
        shown = f; pending = null;
        Frames++;
    }

    readonly short[] dict = new short[4096 * 256];
    readonly List<int> used = new();
    readonly byte[] block = new byte[255];

    void Lzw(byte[] px)
    {
        const int Clear = 256, End = 257;
        int width = 9, next = 258, bits = 0, nbits = 0, len = 0;
        void Put(int code)
        {
            bits |= code << nbits; nbits += width;
            while (nbits >= 8) { Byte((byte)bits); bits >>= 8; nbits -= 8; }
        }
        void Byte(byte b)
        {
            block[len++] = b;
            if (len == 255) FlushBlock();
        }
        void FlushBlock() { if (len > 0) { s.WriteByte((byte)len); s.Write(block, 0, len); len = 0; } }
        void Reset() { foreach (int k in used) dict[k] = 0; used.Clear(); width = 9; next = 258; }

        s.WriteByte(8);
        Reset();
        Put(Clear);
        int prefix = px[0];
        for (int i = 1; i < px.Length; i++)
        {
            int key = prefix << 8 | px[i];
            if (dict[key] != 0) { prefix = dict[key]; continue; }
            Put(prefix);
            if (next < 4096)
            {
                if (next == 1 << width) width++;
                dict[key] = (short)next++;
                used.Add(key);
            }
            else { Put(Clear); Reset(); }
            prefix = px[i];
        }
        Put(prefix);
        if (next == 1 << width && width < 12) width++;      // the reader adds an entry for that last code too
        Put(End);
        if (nbits > 0) Byte((byte)bits);
        FlushBlock();
        s.WriteByte(0);
    }

    public void Dispose() => s.Dispose();
}
