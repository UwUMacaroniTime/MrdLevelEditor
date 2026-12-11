using System.Buffers.Binary;

namespace MrdLevelEditor.Formats;

/// <summary>
/// Rebuilds a FAD (CFairyDatBank) with some entries replaced or added.
/// <para>
/// FairyDatHeader (0x40): i32 version (0x69), counts of groups, animes, textures, effects, effect shaders, texts, then
/// u32 offsets (groups, animes, textures, effects, shaders, filenames, texts; only textures and filenames are set).
/// The entry table follows at 0x40, 0x20 bytes per entry (FairyResOffsetInfo: u64 id, u32 size, u32 type, u32 offset,
/// i32 filename offset, u32 width, height): first everything but textures, then the textures.
/// The game reads everything up to the texture offset into memory, the textures one by one later.
/// Layout: non-texture blobs one after another, each 16-aligned; the filename table straight after; textures from the
/// texture offset, each 16-aligned. (Every shipped FAD follows this exactly, so an unchanged FAD is rebuilt byte for byte.)
/// </para>
/// <para>
/// Resource IDs (what keys, groups and effect emitters point at) are entry indexes for everything but effect shaders,
/// which are counted separately, then the textures from there on. An added entry therefore goes at the end of the
/// non-shader entries and moves every texture ID up by one; the writer renumbers them in every anime key (and so every
/// useTex list), group and effect emitter of the bank.
/// </para>
/// </summary>
public sealed class FadWriter
{
    sealed class Item
    {
        public required byte[] Table;       // the 0x20-byte table row as read
        public byte[]? Blob;                // replacement; null = copy from the source
        public int SourceOffset, SourceSize;
        public int Type => BinaryPrimitives.ReadInt32LittleEndian(Table.AsSpan(12));
        public bool Added;
    }

    readonly Fad source;
    readonly byte[] header;
    readonly List<Item> items = new();
    readonly byte[] strtab;
    readonly int textureCount, shaderCount;

    public FadWriter(Fad source)
    {
        this.source = source;
        header = source.Read(0, 0x40);
        int H(int i) => BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(i * 4));
        if (H(0) != 0x69) throw new InvalidDataException($"{source.Name}: unknown FAD version 0x{H(0):x}");
        int count = H(1) + H(2) + H(3) + H(4) + H(5) + H(6);
        textureCount = H(3); shaderCount = H(5);
        var table = source.Read(0x40, count * 0x20);
        for (int k = 0; k < count; k++)
        {
            var row = table.AsSpan(k * 0x20, 0x20).ToArray();
            items.Add(new Item { Table = row, SourceOffset = BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(16)), SourceSize = BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(8)) });
        }
        if (items.Skip(count - textureCount).Any(i => i.Type != 0) || items.Take(count - textureCount).Any(i => i.Type == 0))
            throw new InvalidDataException($"{source.Name}: textures are not all at the end of the table");
        int texOff = H(9), names = H(12);
        strtab = names > 0 && texOff >= names ? source.Read(names, texOff - names) : Array.Empty<byte>();
        filler = Filler();
    }

    /// <summary>
    /// The original tool left the alignment gaps holding whatever was in its buffer, the same 16 bytes throughout a
    /// bank. The game never reads them; they are copied only so that an unchanged bank is rebuilt exactly.
    /// </summary>
    readonly byte[] filler;

    byte[] Filler()
    {
        var best = Array.Empty<byte>();
        var order = items.Where(i => i.SourceSize > 0).OrderBy(i => i.SourceOffset).ToList();
        for (int i = 0; i + 1 < order.Count && best.Length < 15; i++)
        {
            int gap = order[i + 1].SourceOffset - (order[i].SourceOffset + order[i].SourceSize);
            if (gap > best.Length && gap < 16) best = source.Read(order[i].SourceOffset + order[i].SourceSize, gap);
        }
        var f = new byte[16];
        best.CopyTo(f, 0);
        return f;
    }

    int NonTexture => items.Count - textureCount;
    /// <summary>Resource IDs from here up are textures.</summary>
    public int IdBase => NonTexture - shaderCount;

    public byte[] Blob(int index) => items[index].Blob ?? source.Read(items[index].SourceOffset, items[index].SourceSize);

    public void Replace(int index, byte[] blob)
    {
        if (items[index].Type == 0) throw new NotSupportedException("Replacing textures is not supported.");
        items[index].Blob = blob;
    }

    /// <summary>
    /// Add an anime. Its keys must use the resource IDs of the bank as it was (textures included); they are
    /// renumbered with everything else when written. Returns the new entry's index.
    /// </summary>
    public int AddAnime(byte[] blob)
    {
        var row = new byte[0x20];
        blob.AsSpan(0, 8).CopyTo(row);
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(8), blob.Length);
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(12), 2);
        // after the last entry that has a resource ID of its own (the shaders, then the textures, come after)
        int at = items.Take(NonTexture).Select((it, i) => (it, i)).Where(x => !IsShader(x.i)).Select(x => x.i + 1).DefaultIfEmpty(0).Max();
        items.Insert(at, new Item { Table = row, Blob = blob, Added = true });
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(2 * 4), BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(2 * 4)) + 1);
        return at;
    }

    /// <summary>Effect shaders are the entries just before the textures (their blobs say type 4).</summary>
    bool IsShader(int index) => index >= NonTexture - shaderCount && index < NonTexture && !items[index].Added;

    public int Added => items.Count(i => i.Added);

    /// <summary>Write the whole FAD.</summary>
    public void Write(Stream o)
    {
        int added = Added;
        int oldBase = IdBase - added;
        int Map(int id) => id >= oldBase ? id + added : id;
        var blobs = new byte[NonTexture][];
        for (int i = 0; i < NonTexture; i++)
        {
            var it = items[i];
            var b = Blob(i);
            if (added > 0 && !IsShader(i)) b = Renumber(b, it.Type, Map, i);
            blobs[i] = b;
        }

        var table = new byte[items.Count * 0x20];
        long pos = 0x40 + table.Length;
        var offsets = new long[items.Count];
        for (int i = 0; i < NonTexture; i++)
        {
            pos = Align(pos, 16);
            offsets[i] = pos;
            pos += blobs[i].Length;
        }
        long names = pos;
        long texOff = names + strtab.Length;
        pos = texOff;
        for (int i = NonTexture; i < items.Count; i++)
        {
            pos = Align(pos, 16);
            offsets[i] = pos;
            pos += items[i].SourceSize;
        }
        if (pos > int.MaxValue) throw new InvalidOperationException("The FAD would be larger than 2 GB.");
        for (int i = 0; i < items.Count; i++)
        {
            var row = (byte[])items[i].Table.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(8), i < NonTexture ? blobs[i].Length : items[i].SourceSize);
            BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(16), (int)offsets[i]);
            row.CopyTo(table, i * 0x20);
        }
        var hdr = (byte[])header.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(9 * 4), (int)texOff);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(12 * 4), strtab.Length > 0 ? (int)names : 0);

        long start = o.Position;
        void Pad(long to)
        {
            long n = to - (o.Position - start);
            if (n < 0) throw new InvalidOperationException("layout overlap");
            if (n > 0) o.Write(n <= filler.Length ? filler.AsSpan(0, (int)n) : new byte[n]);
        }
        o.Write(hdr); o.Write(table);
        for (int i = 0; i < NonTexture; i++) { Pad(offsets[i]); o.Write(blobs[i]); }
        Pad(names); o.Write(strtab);
        using var src = source.OpenRead();
        var buf = new byte[1 << 20];
        for (int i = NonTexture; i < items.Count; i++)
        {
            Pad(offsets[i]);
            src.Seek(source.BaseOffset + items[i].SourceOffset, SeekOrigin.Begin);
            for (int left = items[i].SourceSize; left > 0;)
            {
                int n = src.Read(buf, 0, Math.Min(buf.Length, left));
                if (n <= 0) throw new EndOfStreamException("texture data cut short");
                o.Write(buf, 0, n); left -= n;
            }
        }
        Pad(pos);
    }

    static long Align(long x, int a) => (x + a - 1) / a * a;

    /// <summary>Move texture IDs in one blob. Types: 1 group, 2 anime, 3 effect.</summary>
    static byte[] Renumber(byte[] b, int type, Func<int, int> map, int index)
    {
        switch (type)
        {
            case 2:
                if (FairyAnime.Unsupported(b) is { } why)
                    throw new NotSupportedException($"Entry {index} is an anime the editor cannot renumber ({why}), so nothing can be added to this bank.");
                var a = FairyAnime.Parse(b);
                a.RemapResources(map);
                return a.Build();
            case 1:
            {
                // 0x20 u32 count, 0x24 u32 ?, then GroupList { u64 id; i32 resIdx; pad } from 0x28
                var c = (byte[])b.Clone();
                int n = BinaryPrimitives.ReadInt32LittleEndian(c.AsSpan(0x20));
                for (int k = 0; k < n && 0x28 + k * 16 + 12 <= c.Length; k++)
                {
                    var s = c.AsSpan(0x28 + k * 16 + 8);
                    BinaryPrimitives.WriteInt32LittleEndian(s, map(BinaryPrimitives.ReadInt32LittleEndian(s)));
                }
                return c;
            }
            case 3:
            {
                // FairyEffectHeader at 0x20: u16 emitters at +8, u32 emitterOffset at +0x10 (from the header);
                // FairyEffectEmitter (0x380): i64 texRes at +8
                var c = (byte[])b.Clone();
                int n = BinaryPrimitives.ReadUInt16LittleEndian(c.AsSpan(0x28));
                int first = 0x20 + BinaryPrimitives.ReadInt32LittleEndian(c.AsSpan(0x30));
                for (int k = 0; k < n && first + k * 0x380 + 16 <= c.Length; k++)
                {
                    var s = c.AsSpan(first + k * 0x380 + 8);
                    long v = BinaryPrimitives.ReadInt64LittleEndian(s);
                    if (v >= 0 && v <= int.MaxValue) BinaryPrimitives.WriteInt64LittleEndian(s, map((int)v));
                }
                return c;
            }
            default:
                return b;
        }
    }
}

/// <summary>Writes a PS_FS_V1 container (Anime_EN.dat) with some of its files replaced.</summary>
public static class PsFsWriter
{
    /// <summary>Entries start 0x200-aligned, always leaving a gap after the previous one (as the shipped file does).</summary>
    static long Next(long end) => (end + 0x200) & ~0x1ffL;

    /// <param name="replace">name -> writer of that file's new contents</param>
    public static void Write(PsFs src, string path, IReadOnlyDictionary<string, Action<Stream>> replace, IProgress<string>? progress = null)
    {
        var tmp = path + ".tmp";
        try
        {
            using (var o = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 20))
            using (var input = File.OpenRead(src.Path))
            {
                int n = src.Entries.Count;
                long dir = 16 + n * 0x40;
                long pos = Next(dir);
                var spans = new List<(string Name, long Size, long Offset)>();
                o.Position = pos;
                var buf = new byte[1 << 20];
                foreach (var e in src.Entries)
                {
                    progress?.Report($"writing {e.Name}...");
                    o.Position = pos;
                    if (replace.TryGetValue(e.Name, out var write)) write(o);
                    else
                    {
                        input.Seek(e.Offset, SeekOrigin.Begin);
                        for (long left = e.Size; left > 0;)
                        {
                            int r = input.Read(buf, 0, (int)Math.Min(buf.Length, left));
                            if (r <= 0) throw new EndOfStreamException($"{e.Name} cut short");
                            o.Write(buf, 0, r); left -= r;
                        }
                    }
                    long size = o.Position - pos;
                    spans.Add((e.Name, size, pos));
                    pos = Next(pos + size);
                }
                o.SetLength(pos);
                o.Position = 0;
                o.Write("PS_FS_V1"u8);
                var w = new byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(w, n); o.Write(w);
                foreach (var (name, size, off) in spans)
                {
                    var row = new byte[0x40];
                    var nb = System.Text.Encoding.UTF8.GetBytes(name);
                    nb.AsSpan(0, Math.Min(nb.Length, 0x2f)).CopyTo(row);
                    BinaryPrimitives.WriteInt64LittleEndian(row.AsSpan(0x30), size);
                    BinaryPrimitives.WriteInt64LittleEndian(row.AsSpan(0x38), off);
                    o.Write(row);
                }
            }
            // a texture being decoded in the background may have the old file open for a moment
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(tmp, path, true); break; }
                catch (IOException) when (attempt < 20) { Thread.Sleep(100); }
                catch (UnauthorizedAccessException) when (attempt < 20) { Thread.Sleep(100); }
            }
        }
        catch { try { File.Delete(tmp); } catch { } throw; }
    }
}
