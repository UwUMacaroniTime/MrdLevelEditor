using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;

namespace MrdLevelEditor.Formats;

/// <summary>
/// NMPLTEX1 texture: header (0x80) then the surface, mip 0 first (CImgDecoderNltex::decode, dev build 0x1f5870).
/// +0x10 u32 version (0x64, 0x65), +0x14 u16 format (6 BC7, 3 BC3, 2/1 per bits), +0x16 u16 bits per 4x4 block
/// (0x40 BC1, 0x80 BC3/BC7, 0x200 RGBA8), +0x18 u32 width, +0x1c u32 height, +0x20 u8 platform (1 PS4, 3 Switch),
/// +0x25 u8 mip count, +0x26 u8 compressed (YKCMP), +0x28 u32 pitch, +0x2c u32 data size, +0x34 extra data (+0x30 in version 0x64).
/// Switch: Tegra X1 block-linear; extra data = u8 log2 block height (GOBs), u8 log2 width alignment (GOBs). Those two bytes
/// fully describe the layout (checked against all 1074 textures' sizes).
/// PS4: tiles of 8x8 elements (pixels or 4x4 blocks) in Morton order, rows of tiles one after another, pitch elements wide
/// (pixel-identical to the Switch textures of the same size).
/// </summary>
public static class Nltx
{
    public static Bitmap Decode(byte[] blob)
    {
        int p = IndexOf(blob, "NMPLTEX1");
        if (p < 0) throw new InvalidDataException("not an NMPLTEX1 texture");
        int fmt = BitConverter.ToUInt16(blob, p + 0x14);
        int bpb = BitConverter.ToUInt16(blob, p + 0x16);
        int w = BitConverter.ToInt32(blob, p + 0x18), h = BitConverter.ToInt32(blob, p + 0x1c);
        byte[] raw;
        if (blob[p + 0x26] != 0)
        {
            int yk = IndexOf(blob, "YKCMP_V1", p);
            if (yk < 0) throw new InvalidDataException("texture has no YKCMP payload");
            raw = Ykcmp.Decompress(blob, yk);
        }
        else
        {
            int size = Math.Min(BitConverter.ToInt32(blob, p + 0x2c), blob.Length - p - 0x80);
            raw = blob.AsSpan(p + 0x80, Math.Max(0, size)).ToArray();
        }

        int bw, bpe;
        if (bpb == 0x200) { bw = 1; bpe = 4; }
        else if (bpb == 0x40 || bpb == 0x80) { bw = 4; bpe = bpb / 8; }
        else throw new NotSupportedException($"bits per block 0x{bpb:x}");

        int wb = (w + bw - 1) / bw, hb = (h + bw - 1) / bw;
        byte[] lin;
        if (blob[p + 0x20] == PlatformPs4)
        {
            // the pitch is in bytes per pixel row, so a row of 4x4 blocks is four of them
            int stride = BitConverter.ToInt32(blob, p + 0x28) * bw / bpe;
            if (stride < wb || stride % 8 != 0) stride = (wb + 7) / 8 * 8;
            lin = Untile(raw, wb, hb, bpe, stride);
        }
        else
        {
            int extra = p + (BitConverter.ToInt32(blob, p + 0x10) == 0x64 ? 0x30 : 0x34);
            int bh = 1 << blob[extra], al = 1 << blob[extra + 1];       // block height, width alignment
            int wg = (wb * bpe + 63) / 64;
            wg = (wg + al - 1) / al * al;
            lin = Deswizzle(raw, wb, hb, bpe, bh, wg);
        }

        if (bpb == 0x200) return FromRgba(lin, wb, hb, w, h);
        var format = bpb == 0x40 ? CompressionFormat.Bc1WithAlpha : (fmt == 6 ? CompressionFormat.Bc7 : CompressionFormat.Bc3);
        var px = new BcDecoder().DecodeRaw(lin, wb * 4, hb * 4, format);
        var rgba = MemoryMarshal.AsBytes(px.AsSpan()).ToArray();
        return FromRgba(rgba, wb * 4, hb * 4, w, h);
    }


    const int PlatformPs4 = 1;

    /// <summary>PS4: 8x8 tiles of elements in Morton order.</summary>
    static byte[] Untile(byte[] src, int w, int h, int bpe, int stride)
    {
        var dst = new byte[w * h * bpe];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int morton = x & 1 | (y & 1) << 1 | (x & 2) << 1 | (y & 2) << 2 | (x & 4) << 2 | (y & 4) << 3;
                long a = ((long)(y / 8) * (stride / 8) * 64 + x / 8 * 64 + morton) * bpe;
                if (a + bpe <= src.Length) Buffer.BlockCopy(src, (int)a, dst, (y * w + x) * bpe, bpe);
            }
        return dst;
    }

    static byte[] Deswizzle(byte[] src, int wblocks, int hblocks, int bpe, int bh, int wg)
    {
        var dst = new byte[wblocks * hblocks * bpe];
        int gobRows = 8 * bh;
        for (int by = 0; by < hblocks; by++)
        {
            long rowBase = (long)(by / gobRows) * (wg * bh * 512) + ((by % gobRows) / 8) * 512
                           + ((by % 8) / 2) * 64 + (by % 2) * 16;
            for (int bx = 0; bx < wblocks; bx++)
            {
                int x = bx * bpe;
                long a = rowBase + (x / 64) * (bh * 512) + ((x % 64) / 32) * 256 + ((x % 32) / 16) * 32 + (x % 16);
                int d = (by * wblocks + bx) * bpe;
                if (a + bpe <= src.Length) Buffer.BlockCopy(src, (int)a, dst, d, bpe);
            }
        }
        return dst;
    }

    /// <summary>RGBA8 buffer (fullW x fullH) -> 32bpp ARGB Bitmap cropped to w x h.</summary>
    static Bitmap FromRgba(byte[] rgba, int fullW, int fullH, int w, int h)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var row = new byte[w * 4];
            for (int y = 0; y < h; y++)
            {
                int s = y * fullW * 4;
                for (int x = 0; x < w; x++)
                {
                    int i = s + x * 4, o = x * 4;
                    row[o] = rgba[i + 2]; row[o + 1] = rgba[i + 1]; row[o + 2] = rgba[i]; row[o + 3] = rgba[i + 3];
                }
                Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, row.Length);
            }
        }
        finally { bmp.UnlockBits(data); }
        return bmp;
    }

    static int IndexOf(byte[] hay, string needle, int start = 0)
    {
        var n = Encoding.ASCII.GetBytes(needle);
        return hay.AsSpan(start).IndexOf(n) is var i and >= 0 ? i + start : -1;
    }
}
