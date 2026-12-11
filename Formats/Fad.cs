using System.Text;

namespace MrdLevelEditor.Formats;

/// <summary>
/// FAD archive (inside Anime_EN.dat). Header 0x40 bytes of u32: [1..5] entry-type counts (sum = entry count),
/// [12] texture-name string table. Entries (0x20): c[8] name (not NUL-terminated at 8 chars), u32 size,
/// u32 type (0 texture, 1 file, 2 anime, 3 effect), u32 offset, u32 name_off, u32 w, u32 h.
/// </summary>
public sealed class Fad
{
    public sealed class Entry
    {
        public int Index; public string Name = ""; public int Size; public int Type; public int Offset;
        public int NameOff; public int Width; public int Height;
        public override string ToString() => $"{Name} ({Type})";
    }

    readonly string container;
    readonly long baseOffset;
    public string Name { get; }
    public List<Entry> Entries { get; } = new();
    public List<Entry> Textures { get; } = new();
    public List<Entry> Animes { get; } = new();
    /// <summary>Resource IDs below this are entry indexes; from here up they are textures (the [5] unnamed animes have no ID).</summary>
    public int IdBase { get; }

    public Fad(PsFs ps, string name)
    {
        Name = name;
        container = ps.Path;
        baseOffset = ps.Get(name).Offset;
        var hdr = Read(0, 0x40);
        var h = new uint[16];
        for (int i = 0; i < 16; i++) h[i] = BitConverter.ToUInt32(hdr, i * 4);
        int count = (int)(h[1] + h[2] + h[3] + h[4] + h[5]);
        var table = Read(0x40, count * 0x20);
        uint strtab = h[12];
        for (int k = 0; k < count; k++)
        {
            int a = k * 0x20;
            int z = Array.IndexOf(table, (byte)0, a, 8);
            var e = new Entry
            {
                Index = k,
                Name = Encoding.Latin1.GetString(table, a, (z < 0 ? a + 8 : z) - a),
                Size = BitConverter.ToInt32(table, a + 8),
                Type = BitConverter.ToInt32(table, a + 12),
                Offset = BitConverter.ToInt32(table, a + 16),
                NameOff = BitConverter.ToInt32(table, a + 20),
                Width = BitConverter.ToInt32(table, a + 24),
                Height = BitConverter.ToInt32(table, a + 28),
            };
            Entries.Add(e);
        }
        foreach (var e in Entries)
        {
            if (e.Type == 0)
            {
                if (strtab != 0)
                {
                    var s = Read(strtab + e.NameOff, 128);
                    int z = Array.IndexOf(s, (byte)0);
                    e.Name = Encoding.Latin1.GetString(s, 0, z < 0 ? s.Length : z);
                }
                Textures.Add(e);
            }
            else if (e.Type == 2 && e.Name.Length > 0) Animes.Add(e);
        }
        IdBase = Entries.Count - Textures.Count - (int)h[5];
    }

    public byte[] Read(long off, int n)
    {
        using var f = File.OpenRead(container);
        f.Seek(baseOffset + off, SeekOrigin.Begin);
        var buf = new byte[n];
        int got = 0;
        while (got < n) { int r = f.Read(buf, got, n - got); if (r <= 0) break; got += r; }
        return buf;
    }

    public byte[] Blob(Entry e) => Read(e.Offset, e.Size);

    /// <summary>Where this FAD starts inside its container.</summary>
    public long BaseOffset => baseOffset;
    public FileStream OpenRead() => File.OpenRead(container);
}
