using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace MrdLevelEditor.Formats;

/// <summary>
/// Anime (FAD type-2 entry). Offsets are from blob start (first 0x20 bytes repeat the FAD entry).
/// 0x28 u16 counts: n_seq, n_segment, n_node, n_key, ?, n_mesh, n_tex.  0x34 u32 offsets: [1] seq, [2] segment,
/// [3] node, [4] keyframe, [7] mesh, [11] texture-ID list.
/// Seq (0x10): u16 id, n_segments, first_segment, first_node, length in frames (60 per second), n_nodes.
/// Segment (0x10): i32 frame, i32 type (1 loop start, 2 jump back to loop start, 4 pause, 8 end, 16 marker), u16 loop count, u16 jump target.
/// Node (0x20): c[8] name, i16 first_child, i16 next_sibling, i16 keyframe count (0 = root), pad, i32 first keyframe.
/// Keyframe (0xa0): u32 resource ID (0xffffffff none), u32 frame, +0x0c u16 flags (1 flip x, 2 flip y), +0x0e i16 draw order,
/// f32 src x,y,w,h, pivot x,y, offset x,y, scale x,y, rot (radians); +0x40 4 x RGBA float corner colours,
/// +0x80 u8 easing to the next keyframe (0 as parent, 1 hold, 2 linear, 3 ease out, 4 ease in), +0x82 u16 easing strength,
/// +0x84 u8 blend (5 = as parent), +0x87 u8 ignore parent colour, +0x88 u8 do not ease src/pivot,
/// +0x89/8a/8b stencil func/write/ref, +0x8d u8 wrap mode (0 clamp, 1 repeat), +0x90 i32 mesh index.
/// Mesh (0x530): 41 x { f32 x,y offset, f32 u,v texture offset (pixels), f32x4 RGBA }, u32 columns, u32 rows;
/// (rows+1)(cols+1) grid points then one centre per cell.
/// A resource ID can be another anime: src.x = its seq, src.y = start frame, src.w = keep playing, src.h = mix its draw order with ours.
/// From the exe: node walk 0x1ae7f0, segments 0x1adcb0, transforms and meshes 0x1b6430, easing 0x1b5e80, nested 0x1b25f0.
/// Not drawn: particle effects, stencil masks.  Anime y points down.
/// </summary>
public sealed class Anime
{
    public sealed class Key
    {
        public uint Res; public int Frame, Order, Strength, Mesh; public byte Ease, BlendMode;
        public bool FlipX, FlipY, OwnColor, FixedSrc, MaskOnly, Repeat;
        public Vector4 Src, PivotOffset; public Vector2 Scale; public float Rot;
        public Vector4[] Colors = Array.Empty<Vector4>();   // TL TR BL BR
    }

    /// <summary>Per point: where it moves to (Offsets), where its texture is taken from (Uvs, texture pixels), its colour.</summary>
    public sealed class MeshGrid { public int Cols, Rows; public Vector2[] Offsets = Array.Empty<Vector2>(), Uvs = Array.Empty<Vector2>(); public Vector4[] Colors = Array.Empty<Vector4>(); }

    public readonly record struct Node(int FirstChild, int NextSibling, int KeyCount, int FirstKey);
    public readonly record struct Segment(int Frame, int Type, int Target);
    public sealed record Seq(int FirstNode, int Length, Segment[] Segments)
    {
        /// <summary>The loop the game settles into, if any.</summary>
        public (int Start, int End)? Loop
        {
            get
            {
                int e = Array.FindIndex(Segments, s => s.Type == 2);
                if (e < 0) return null;
                int b = Array.FindLastIndex(Segments, e, s => s.Type == 1 && s.Target == Segments[e].Target);
                int start = b >= 0 ? Segments[b].Frame : Segments[0].Frame;
                return Segments[e].Frame > start ? (start, Segments[e].Frame) : null;
            }
        }

        /// <summary>Frame shown after playing for this long, and the raw time at which that pass over the sequence began.</summary>
        public float At(float raw)
        {
            if (Loop is { } l) return raw < l.End ? raw : l.Start + (raw - l.Start) % (l.End - l.Start);
            return Math.Min(raw, Length);
        }
    }

    public string Name { get; }
    public Fad Archive { get; }
    /// <summary>Rough managed size, for the cache budget.</summary>
    public long Bytes => b.Length + Keys.Count * 240L + Nodes.Count * 32L;
    public Dictionary<int, Seq> Seqs { get; } = new();
    public List<uint> TextureIds { get; } = new();
    public List<Node> Nodes { get; } = new();
    public List<Key> Keys { get; } = new();
    readonly byte[] b;
    readonly int meshOffset, meshCount;
    readonly Dictionary<int, MeshGrid?> meshes = new();

    public Anime(byte[] blob, string name, Fad archive)
    {
        Name = name; Archive = archive;
        var b = this.b = blob;
        int nseq = BitConverter.ToUInt16(b, 0x28), nseg = BitConverter.ToUInt16(b, 0x2a), nnode = BitConverter.ToUInt16(b, 0x2c), nspr = BitConverter.ToUInt16(b, 0x2e);
        var offs = new int[12];
        for (int i = 0; i < 12; i++) offs[i] = BitConverter.ToInt32(b, 0x34 + i * 4);
        int ntex = BitConverter.ToUInt16(b, 0x34);   // = offs[0], texture count
        meshOffset = offs[7]; meshCount = offs[7] > 0 ? BitConverter.ToUInt16(b, 0x32) : 0;
        for (int k = 0; k < ntex && offs[11] > 0 && offs[11] + k * 4 + 4 <= b.Length; k++)
            TextureIds.Add(BitConverter.ToUInt32(b, offs[11] + k * 4));
        for (int k = 0; k < nseq; k++)
        {
            int a = offs[1] + k * 16;
            if (a + 12 > b.Length) break;
            int first = BitConverter.ToUInt16(b, a + 4), n = Math.Max(0, Math.Min(BitConverter.ToUInt16(b, a + 2), nseg - first));
            var segs = new Segment[n];
            for (int i = 0; i < n; i++)
            {
                int o = offs[2] + (first + i) * 16;
                segs[i] = new Segment(BitConverter.ToInt32(b, o), BitConverter.ToInt32(b, o + 4), BitConverter.ToUInt16(b, o + 10));
            }
            Seqs.TryAdd(BitConverter.ToUInt16(b, a), new Seq(BitConverter.ToUInt16(b, a + 6), BitConverter.ToUInt16(b, a + 8), segs));
        }
        for (int k = 0; k < nnode; k++)
        {
            int a = offs[3] + k * 0x20;
            if (a + 0x14 > b.Length) break;
            Nodes.Add(new Node(BitConverter.ToInt16(b, a + 8), BitConverter.ToInt16(b, a + 10), BitConverter.ToInt16(b, a + 12), BitConverter.ToInt32(b, a + 16)));
        }
        for (int k = 0; k < nspr; k++)
        {
            int a = offs[4] + k * 0xa0;
            if (a + 0xa0 > b.Length) break;
            float F(int o) => BitConverter.ToSingle(b, a + o);
            int flags = BitConverter.ToUInt16(b, a + 0xc);
            Keys.Add(new Key
            {
                Res = BitConverter.ToUInt32(b, a), Frame = BitConverter.ToInt32(b, a + 4),
                FlipX = (flags & 1) != 0, FlipY = (flags & 2) != 0, Order = BitConverter.ToInt16(b, a + 0xe),
                Src = new Vector4(F(0x10), F(0x14), F(0x18), F(0x1c)), PivotOffset = new Vector4(F(0x20), F(0x24), F(0x28), F(0x2c)),
                Scale = new Vector2(F(0x30), F(0x34)), Rot = F(0x38),
                Colors = new[] { new Vector4(F(0x40), F(0x44), F(0x48), F(0x4c)), new Vector4(F(0x50), F(0x54), F(0x58), F(0x5c)),
                                 new Vector4(F(0x60), F(0x64), F(0x68), F(0x6c)), new Vector4(F(0x70), F(0x74), F(0x78), F(0x7c)) },
                Ease = b[a + 0x80], Strength = BitConverter.ToUInt16(b, a + 0x82), BlendMode = b[a + 0x84],
                OwnColor = b[a + 0x87] != 0, FixedSrc = b[a + 0x88] != 0, MaskOnly = b[a + 0x8a] == 2, Repeat = b[a + 0x8d] == 1,
                Mesh = BitConverter.ToInt32(b, a + 0x90),
            });
        }
    }

    public MeshGrid? Mesh(int i)
    {
        if (i < 0 || i >= meshCount) return null;
        lock (meshes)
        {
            if (meshes.TryGetValue(i, out var m)) return m;
            int a = meshOffset + i * 0x530;
            int cols = a + 0x530 <= b.Length ? BitConverter.ToInt32(b, a + 0x520) : 0, rows = cols > 0 ? BitConverter.ToInt32(b, a + 0x524) : 0;
            long n = cols > 0 && rows > 0 ? ((long)cols + 1) * (rows + 1) + (long)cols * rows : 0;
            if (n is > 0 and <= 41)
            {
                m = new MeshGrid { Cols = cols, Rows = rows, Offsets = new Vector2[n], Uvs = new Vector2[n], Colors = new Vector4[n] };
                for (int k = 0; k < n; k++)
                {
                    float F(int o) => BitConverter.ToSingle(b, a + k * 32 + o);
                    m.Offsets[k] = new Vector2(F(0), F(4));
                    m.Uvs[k] = new Vector2(F(8), F(12));
                    m.Colors[k] = new Vector4(F(16), F(20), F(24), F(28));
                }
            }
            return meshes[i] = m;
        }
    }

    public static float Ease(int mode, int strength, float t) => mode switch
    {
        2 => t,
        3 => 1 - MathF.Pow(1 - t, strength / 10f + 1),
        4 => MathF.Pow(t, strength / 10f + 1),
        5 => strength == 0 ? t : 1 - (MathF.Pow(strength + 1, 1 - t) - 1) / strength,
        6 => strength == 0 ? t : (MathF.Pow(strength + 1, t) - 1) / strength,
        _ => 0,
    };
}

/// <summary>One sprite of an evaluated frame, ready to draw.</summary>
public sealed class DrawItem
{
    public Fad Archive = null!; public int Texture, Order;
    /// <summary>The layer (node index) of the top-level anime this sprite comes from.</summary>
    public int Node = -1;
    public RectangleF Src; public bool FlipX, FlipY, Repeat;
    public Matrix3x2 M;                                     // quad-local (0..w, 0..h) -> anime space
    public Vector4[] Colors = Array.Empty<Vector4>();
    public Blend Blend;
    public Vector2[]? MeshPoints; public Vector4[]? MeshColors; public int Cols, Rows;   // quad-local
    /// <summary>Per mesh point: added to where its texture is read from (texture pixels; the game's exVtx uv).</summary>
    public Vector2[]? MeshUvs;
    /// <summary>A picture made by the editor (a particle), drawn instead of <see cref="Texture"/>.</summary>
    public Surface? Builtin;
    /// <summary>One particle of an effect key (the preview's approximation).</summary>
    public bool Particle;
}

/// <summary>A layer whose key points at something the preview cannot draw as a sprite (an effect, a text).</summary>
/// <param name="M">the layer's own matrix: its origin is the layer's position (where its pivot lands)</param>
public sealed record ResMarker(int Node, Matrix3x2 M, string Kind, string Name, int Particles);

/// <summary>A rendered (anime, seq): pixels + the point that sits on the record's position.</summary>
public sealed class SpriteImage
{
    public Surface Surface = null!;
    public float OriginX, OriginY;          // in sprite units, not pixels
    public float Resolution = 1;            // surface pixels per sprite unit (< 1 for very large sequences)
    public float FullResolution = 1;        // what Resolution would be without a size cap below AssetLibrary.MaxRender
    /// <summary>A rendering at full resolution would have more detail than this one.</summary>
    public bool Reduced => Resolution < FullResolution * 0.99f;
    public float Width => Surface.Width / Resolution;
    public float Height => Surface.Height / Resolution;

    public static readonly Color PreviewBack = Color.FromArgb(40, 40, 48);
    Bitmap? preview;
    /// <summary>Flattened picture for the picker (UI thread only).</summary>
    public Bitmap Preview => preview ??= Surface.ToBitmap(PreviewBack, 512);
    public void ReleasePreview() { preview?.Dispose(); preview = null; }
}

/// <summary>Loads FADs, resolves global texture IDs, caches decoded textures and rendered sprites.</summary>
public sealed class AssetLibrary
{
    PsFs ps;
    readonly Dictionary<string, Fad> fads = new();
    readonly Dictionary<string, (Fad F, Fad.Entry E)> animeIndex = new();
    // unsaved edits from the anime editor: shown everywhere in place of the archive's own (null = the anime is gone)
    readonly Dictionary<string, Anime?> overrides = new();
    // Parsed animes, most recently used last, kept to a byte budget (all of them together are several hundred MB).
    const long AnimeBudget = 48L << 20;
    readonly Dictionary<string, (Anime? A, LinkedListNode<string> Node)> animes = new();
    readonly LinkedList<string> animeLru = new();
    long animeBytes;
    // Decoded textures, most recently used last. Only needed while rendering sequences, so kept to a byte budget.
    const long TextureBudget = 160L << 20;
    readonly Dictionary<uint, (Surface? S, LinkedListNode<uint> Node)> textures = new();
    readonly Dictionary<uint, long> textureUsed = new();      // Environment.TickCount64 of the last use
    readonly LinkedList<uint> textureLru = new();
    long textureBytes;
    // textures the anime editor is showing: never trimmed or evicted (they are slow to bring back)
    readonly HashSet<uint> pinned = new();
    readonly object gate = new();

    public IReadOnlyCollection<string> AnimeNames
    {
        get
        {
            lock (gate)
            {
                if (overrides.Count == 0) return animeIndex.Keys.ToList();
                return animeIndex.Keys.Where(n => !overrides.TryGetValue(n, out var o) || o != null)
                    .Concat(overrides.Where(kv => kv.Value != null && !animeIndex.ContainsKey(kv.Key)).Select(kv => kv.Key)).ToList();
            }
        }
    }

    /// <summary>The FADs whose animes are shown, by name.</summary>
    public static readonly string[] AnimeBanks = { "anime.fad", "resident.fad" };

    /// <summary>The container the animes come from.</summary>
    public string ArchivePath => ps.Path;
    public PsFs Container => ps;

    public AssetLibrary() : this(GamePaths.ActiveAnimeDat) { }

    public AssetLibrary(string archive)
    {
        ps = new PsFs(archive);
        Open();
    }

    void Open()
    {
        fads.Clear(); animeIndex.Clear();
        foreach (var name in AnimeBanks)
        {
            var f = new Fad(ps, name);
            fads[name] = f;
            foreach (var e in f.Animes) animeIndex.TryAdd(e.Name, (f, e));
        }
    }

    /// <summary>Switch to another archive (e.g. one the anime editor just wrote). Every cache is emptied; overrides are dropped.</summary>
    public void Reload(string archive)
    {
        var next = new PsFs(archive);
        lock (gate)
        {
            ps = next;
            Open();
            overrides.Clear();
            animes.Clear(); animeLru.Clear(); animeBytes = 0;
            textures.Clear(); textureUsed.Clear(); textureLru.Clear(); textureBytes = 0;
            variations.Clear(); descriptions.Clear(); loaders.Clear();
        }
    }

    public Fad Bank(string name) => fads[name];

    /// <summary>Where an anime lives in the archive (not counting unsaved edits).</summary>
    public (Fad Fad, Fad.Entry Entry)? Locate(string anime)
    {
        lock (gate) return animeIndex.TryGetValue(anime, out var fe) ? fe : null;
    }

    /// <summary>Show an edited anime in place of the archive's (or a new one); null hides it. See <see cref="ClearOverride"/>.</summary>
    public void SetOverride(string name, Anime? a)
    {
        lock (gate) { overrides[name] = a; descriptions.Remove(name); }
    }

    public void ClearOverride(string name)
    {
        lock (gate) { overrides.Remove(name); descriptions.Remove(name); }
    }

    /// <summary>A texture of a bank, decoded (for the texture picker).</summary>
    public Surface? Texture(Fad f, int ordinal) => ordinal >= 0 && ordinal < f.Textures.Count ? GetTexture(f, ordinal) : null;

    /// <summary>What a key's resource ID stands for in a bank: a texture ordinal, or another entry.</summary>
    public (int Texture, Fad.Entry? Other) ResolveId(Fad f, uint id) => Resolve(f, id);

    public Anime? GetAnime(string name)
    {
        lock (gate)
        {
            if (overrides.TryGetValue(name, out var o)) return o;
            if (animes.TryGetValue(name, out var hit))
            {
                animeLru.Remove(hit.Node); animeLru.AddLast(hit.Node);
                return hit.A;
            }
            Anime? a = null;
            if (animeIndex.TryGetValue(name, out var fe))
            {
                try { a = new Anime(fe.F.Blob(fe.E), name, fe.F); } catch { a = null; }
            }
            animes[name] = (a, animeLru.AddLast(name));
            animeBytes += a?.Bytes ?? 0;
            // whoever is drawing an evicted anime still holds it; it is only parsed again when asked for later
            while (animeBytes > AnimeBudget && animeLru.Count > 1)
            {
                var victim = animeLru.First!.Value;
                animeLru.RemoveFirst();
                animes.Remove(victim, out var v);
                animeBytes -= v.A?.Bytes ?? 0;
            }
            return a;
        }
    }

    public long TextureBytes { get { lock (gate) return textureBytes; } }

    /// <summary>
    /// What a sprite's resource ID means inside its archive: a texture ordinal, or an entry that is not a texture.
    /// Variation files (type 1) stand for one of several textures that the game picks; the first one is used.
    /// </summary>
    (int Texture, Fad.Entry? Other) Resolve(Fad f, uint id)
    {
        for (int hop = 0; hop < 4; hop++)
        {
            if (id >= f.IdBase) return id - f.IdBase < (uint)f.Textures.Count ? ((int)(id - f.IdBase), null) : (-1, null);
            var e = f.Entries[(int)id];
            if (e.Type != 1) return (-1, e);
            id = Variation(f, e);
        }
        return (-1, null);
    }

    readonly Dictionary<(Fad, int), uint> variations = new();
    uint Variation(Fad f, Fad.Entry e)
    {
        lock (gate)
        {
            if (variations.TryGetValue((f, e.Index), out var id)) return id;
            var b = f.Blob(e);      // 0x20 count, 0x28 rows of { c[8] name, u32 id, u32 }
            id = b.Length >= 0x38 && BitConverter.ToInt32(b, 0x20) > 0 ? BitConverter.ToUInt32(b, 0x30) : 0xffffffff;
            return variations[(f, e.Index)] = id;
        }
    }

    /// <summary>FNV-1a over the entry's size and its first and last bytes.</summary>
    static uint Fingerprint(Fad f, Fad.Entry e)
    {
        uint h = 2166136261;
        void Add(ReadOnlySpan<byte> d) { foreach (byte b in d) h = (h ^ b) * 16777619; }
        Add(BitConverter.GetBytes(e.Size));
        int n = Math.Min(0x400, e.Size);
        Add(f.Read(e.Offset, n));
        Add(f.Read(e.Offset + e.Size - n, n));
        return h;
    }

    static uint Gid(Fad f, int idx) => (f.Name == "anime.fad" ? 0u : 0x10000u) + (uint)idx;

    /// <summary>Is the texture decoded and in memory (so drawing with it does not stall)?</summary>
    public bool TextureLoaded(Fad f, int idx) { lock (gate) return textures.ContainsKey(Gid(f, idx)); }

    /// <summary>Keep these textures in memory until the next call (null or empty: none).</summary>
    public void PinTextures(IEnumerable<(Fad F, int Texture)>? set)
    {
        lock (gate)
        {
            pinned.Clear();
            if (set != null) foreach (var (f, i) in set) pinned.Add(Gid(f, i));
        }
    }

    Surface? GetTexture(Fad f, int idx)
    {
        uint gid = Gid(f, idx);
        // the thumbnails and the preview want the same textures at the same time: one thread loads, the other waits for it
        object loading;
        lock (gate)
            if (!loaders.TryGetValue(gid, out loading!)) loaders[gid] = loading = new object();
        lock (loading) return LoadTexture(f, idx, gid);
    }

    readonly Dictionary<uint, object> loaders = new();

    static Surface? ReadCached(string path, (int, int)? logical)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var img = SKBitmap.Decode(path, new SKImageInfo(0, 0, SKColorType.Bgra8888, SKAlphaType.Unpremul)) ?? throw new InvalidDataException();
            using var bgra = img.ColorType == SKColorType.Bgra8888 && img.AlphaType == SKAlphaType.Unpremul ? null : new SKBitmap(new SKImageInfo(img.Width, img.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
            if (bgra != null && !img.CopyTo(bgra, SKColorType.Bgra8888)) throw new InvalidDataException();
            var src = bgra ?? img;
            var px = new byte[src.Width * src.Height * 4];
            for (int y = 0; y < src.Height; y++)
                Marshal.Copy(src.GetPixels() + y * src.RowBytes, px, y * src.Width * 4, src.Width * 4);
            return Surface.FromStraight(src.Width, src.Height, px, logical);
        }
        catch (Exception) { return null; }       // unfinished or damaged: decode it again
    }

    /// <summary>Lossless WebP, so a cached texture is exactly the decoded one.</summary>
    static void WriteCached(string path, Bitmap bmp)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = $"{path}.{Guid.NewGuid():N}.tmp";      // appears under its real name only when complete
            var d = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var info = new SKImageInfo(bmp.Width, bmp.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                using var pix = new SKPixmap(info, d.Scan0, d.Stride);
                using var data = pix.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 75)) ?? throw new IOException("WebP encoding failed");
                using (var f = File.Create(tmp)) data.SaveTo(f);
            }
            finally { bmp.UnlockBits(d); }
            File.Move(tmp, path, true);
        }
        catch (Exception) { }                    // only a cache: the picture itself is fine
    }

    Surface? LoadTexture(Fad f, int idx, uint gid)
    {
        lock (gate)
            if (textures.TryGetValue(gid, out var t))
            {
                textureLru.Remove(t.Node); textureLru.AddLast(t.Node);
                textureUsed[gid] = Environment.TickCount64;
                return t.S;
            }
        Surface? surf = null;
        {
            var e = f.Textures[idx];
            string fn = f.Name;
            string stem = e.Name.Contains('.') ? e.Name[..e.Name.LastIndexOf('.')] : e.Name;
            // the name carries a fingerprint of the packed texture, so another Anime_EN.dat (PS4, modded) never gets these pictures
            string path = Path.Combine(GamePaths.TextureCache, $"{fn[..^4]}_{idx:0000}_{stem}_{Fingerprint(f, e):x8}.webp");
            (int, int)? logical = e.Width > 0 && e.Height > 0 ? (e.Width, e.Height) : null;
            try
            {
                surf = ReadCached(path, logical);
                if (surf == null)
                {
                    using var bmp = Nltx.Decode(f.Blob(e));
                    surf = Surface.FromBitmap(bmp, logical);
                    WriteCached(path, bmp);
                }
            }
            catch { surf = null; }
        }
        lock (gate)
        {
            if (textures.TryGetValue(gid, out var raced)) return raced.S;
            textures[gid] = (surf, textureLru.AddLast(gid));
            textureUsed[gid] = Environment.TickCount64;
            textureBytes += surf?.Bytes ?? 0;
            for (var n = textureLru.First; textureBytes > TextureBudget && n != null && n != textureLru.Last;)
            {
                var next = n.Next;
                if (!pinned.Contains(n.Value)) DropTexture(n);
                n = next;
            }
        }
        return surf;
    }

    void DropTexture(LinkedListNode<uint> n)
    {
        uint victim = n.Value;
        textureLru.Remove(n);
        textures.Remove(victim, out var v);
        textureUsed.Remove(victim);
        textureBytes -= v.S?.Bytes ?? 0;
    }

    /// <summary>
    /// Forget decoded textures nobody has drawn with for a while. They are only needed while rendering
    /// (sprites, the anime preview), and come back quickly from the WebP cache.
    /// </summary>
    public void TrimTextures(TimeSpan unused)
    {
        long cutoff = Environment.TickCount64 - (long)unused.TotalMilliseconds;
        lock (gate)
            for (var n = textureLru.First; n != null && textureUsed.GetValueOrDefault(n.Value) < cutoff;)
            {
                var next = n.Next;
                if (!pinned.Contains(n.Value)) DropTexture(n);
                n = next;
            }
    }

    static readonly Vector4[] White = { Vector4.One, Vector4.One, Vector4.One, Vector4.One };
    readonly record struct Inherit(Matrix3x2 M, Vector4[] Colors, byte Ease, byte Blend);

    /// <summary>Sprites of a sequence after it has played for <paramref name="raw"/> frames, in draw order.</summary>
    /// <param name="frames">if given, filled with each layer's (node's) matrix and its parent's, for the top-level anime</param>
    /// <param name="effects">also draw the particles of effect keys (an approximation of the game's; off for map sprites)</param>
    /// <param name="markers">if given, filled with the layers showing effects, texts and other resources</param>
    public List<DrawItem> Evaluate(Anime a, int seq, float raw, Dictionary<int, (Matrix3x2 M, Matrix3x2 Parent)>? frames = null,
        bool effects = false, List<ResMarker>? markers = null)
    {
        var items = new List<DrawItem>();
        int budget = 20000;
        Walk(a, seq, raw, new Inherit(Matrix3x2.Identity, White, 0, 0), items, 0, ref budget, frames, effects, markers);
        return items.OrderBy(i => i.Order).ToList();        // stable, as in the game
    }

    void Walk(Anime a, int seqId, float raw, Inherit root, List<DrawItem> outp, int nest, ref int budget,
        Dictionary<int, (Matrix3x2 M, Matrix3x2 Parent)>? frames = null, bool effects = false, List<ResMarker>? markers = null)
    {
        if (nest > 6 || !a.Seqs.TryGetValue(seqId, out var seq)) return;
        float now = seq.At(raw);
        bool looping = seq.Loop != null;
        VisitList(seq.FirstNode, root, 0, ref budget);

        // later siblings first (behind), then a node's children, then the node itself
        void VisitList(int first, Inherit parent, int depth, ref int left)
        {
            var sibs = new List<int>();
            for (int ni = first; ni >= 0 && ni < a.Nodes.Count && sibs.Count < 4096; ni = a.Nodes[ni].NextSibling) sibs.Add(ni);
            for (int k = sibs.Count - 1; k >= 0 && left-- > 0; k--) Visit(sibs[k], parent, depth, ref left);
        }

        void Visit(int ni, Inherit parent, int depth, ref int left)
        {
            if (depth > 256) return;
            var n = a.Nodes[ni];
            int cur = -1, last = n.FirstKey + n.KeyCount - 1;
            if (n.FirstKey >= 0 && last < a.Keys.Count)
                for (int k = n.FirstKey; k <= last && a.Keys[k].Frame <= now; k++) cur = k;
            if (cur < 0)        // root, or not started yet: adds nothing
            {
                if (n.FirstChild >= 0) VisitList(n.FirstChild, parent, depth + 1, ref left);
                return;
            }
            var key = a.Keys[cur];
            var next = cur < last ? a.Keys[cur + 1] : null;
            byte ease = key.Ease != 0 ? key.Ease : parent.Ease, blend = key.BlendMode != 5 ? key.BlendMode : parent.Blend;
            float t = next == null || ease < 2 ? 0 : Anime.Ease(ease, key.Strength, (now - key.Frame) / (next.Frame - key.Frame));
            var po = key.PivotOffset; var src = key.Src; var scale = key.Scale; float rot = key.Rot; var colors = key.Colors;
            if (t != 0)
            {
                po = Vector4.Lerp(po, next!.PivotOffset, t); scale = Vector2.Lerp(scale, next.Scale, t); rot += (next.Rot - rot) * t;
                colors = colors.Select((c, i) => Vector4.Lerp(c, next.Colors[i], t)).ToArray();
                if (key.FixedSrc) { po.X = key.PivotOffset.X; po.Y = key.PivotOffset.Y; }
                else src = Vector4.Lerp(src, next.Src, t);
            }
            var own = colors;
            var mesh = a.Mesh(key.Mesh);
            var mesh2 = mesh != null && next != null ? a.Mesh(next.Mesh) : null;
            bool morph = t != 0 && mesh2 != null && mesh2.Cols == mesh!.Cols && mesh2.Rows == mesh.Rows;
            Vector4 MeshColor(int i) => morph ? Vector4.Lerp(mesh!.Colors[i], mesh2!.Colors[i], t) : mesh!.Colors[i];
            if (mesh != null && mesh2 != null)      // children take their colour from the mesh corners
            {
                int w = mesh.Cols, br = (w + 1) * (mesh.Rows + 1) - 1;
                own = new[] { MeshColor(0), MeshColor(w), MeshColor(br - w), MeshColor(br) };
            }
            if (!key.OwnColor) own = own.Select((c, i) => c * parent.Colors[i]).ToArray();
            var m = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateRotation(rot) * Matrix3x2.CreateTranslation(po.Z, po.W) * parent.M;
            if (frames != null && nest == 0) frames[ni] = (m, parent.M);
            var state = new Inherit(m, own, ease, blend);
            if (n.FirstChild >= 0) VisitList(n.FirstChild, state, depth + 1, ref left);
            if (key.Res == 0xffffffff) return;
            var (tex, other) = Resolve(a.Archive, key.Res);
            if (other is { Type: 2 })
            {
                var child = other.Name == a.Name ? a : GetAnime(other.Name);
                if (child == null) return;
                float since = now - key.Frame;
                // a nested anime runs on its own clock: "keep playing" survives our keyframes and loops
                if (key.Src.Z != 0)
                {
                    int s0 = cur;
                    while (s0 > n.FirstKey && a.Keys[s0 - 1].Res == key.Res && a.Keys[s0 - 1].Src.X == key.Src.X) s0--;
                    since = raw - a.Keys[s0].Frame;
                }
                else if (!looping) since = raw - key.Frame;
                var sub = new List<DrawItem>();
                Walk(child, (int)key.Src.X, Math.Max(0, key.Src.Y + since), state, sub, nest + 1, ref left, null, effects);
                if (key.Src.W == 0)
                {
                    sub = sub.OrderBy(i => i.Order).ToList();
                    foreach (var i in sub) i.Order = key.Order;
                }
                foreach (var i in sub) i.Node = ni;      // the nested anime's sprites belong to this layer
                outp.AddRange(sub);
                return;
            }
            if (other != null && other.Type != 2)
            {
                var at = Matrix3x2.CreateTranslation(-po.X, -po.Y) * m;
                int s0 = cur;       // the effect starts when its first key in a row of keys on it does
                while (s0 > n.FirstKey && a.Keys[s0 - 1].Res == key.Res) s0--;
                var fx = other.Type == 3 ? Effect(a.Archive, other) : null;
                int shown = 0;
                if (fx != null && effects && !key.MaskOnly)
                    shown = AddParticles(a.Archive, fx, (now - a.Keys[s0].Frame) / 60f, at, own, key.Order, ni, outp);
                if (nest == 0) markers?.Add(new ResMarker(ni, m,
                    other.Type switch { 3 => "effect", 5 => "text", 4 => "effect shader", _ => $"resource type {other.Type}" },
                    other.Name, shown));
                return;
            }
            if (tex < 0 || key.MaskOnly || src.Z <= 0 || src.W <= 0) return;
            var item = new DrawItem
            {
                Archive = a.Archive, Texture = tex, Order = key.Order, Node = ni, Src = new RectangleF(src.X, src.Y, src.Z, src.W),
                FlipX = key.FlipX, FlipY = key.FlipY, Repeat = key.Repeat, Colors = own,
                Blend = blend <= 4 ? (Blend)blend : Blend.Alpha, M = Matrix3x2.CreateTranslation(-po.X, -po.Y) * m,
            };
            if (mesh != null)
            {
                int w = mesh.Cols, h = mesh.Rows, g = (w + 1) * (h + 1);
                item.Cols = w; item.Rows = h;
                item.MeshPoints = new Vector2[g + w * h]; item.MeshColors = new Vector4[g + w * h]; item.MeshUvs = new Vector2[g + w * h];
                for (int i = 0; i < item.MeshPoints.Length; i++)
                {
                    var off = morph ? Vector2.Lerp(mesh.Offsets[i], mesh2!.Offsets[i], t) : mesh.Offsets[i];
                    item.MeshPoints[i] = GridPoint(i, w, h) * new Vector2(src.Z, src.W) + off;
                    item.MeshUvs[i] = morph ? Vector2.Lerp(mesh.Uvs[i], mesh2!.Uvs[i], t) : mesh.Uvs[i];
                    var f = GridPoint(i, w, h);
                    var pc = key.OwnColor ? Vector4.One : Vector4.Lerp(Vector4.Lerp(parent.Colors[0], parent.Colors[1], f.X), Vector4.Lerp(parent.Colors[2], parent.Colors[3], f.X), f.Y);
                    item.MeshColors[i] = MeshColor(i) * pc;
                }
            }
            outp.Add(item);
        }
    }

    readonly Dictionary<(Fad, int), FairyEffect?> effectCache = new();

    /// <summary>The effect bank entry, read once.</summary>
    public FairyEffect? Effect(Fad f, Fad.Entry e)
    {
        lock (gate) if (effectCache.TryGetValue((f, e.Index), out var hit)) return hit;
        FairyEffect? fx;
        try { fx = FairyEffect.Read(f.Blob(e), e.Name); } catch { fx = null; }
        lock (gate) effectCache[(f, e.Index)] = fx;
        return fx;
    }

    static Surface? softDot, square;
    /// <summary>A white disc fading at its rim, for untextured round particles.</summary>
    static Surface SoftDot => softDot ??= MakeDot(32, true);
    static Surface Square => square ??= MakeDot(8, false);
    static Surface MakeDot(int n, bool round)
    {
        var px = new byte[n * n * 4];
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                float dx = (x + .5f) / n * 2 - 1, dy = (y + .5f) / n * 2 - 1;
                float a = round ? Math.Clamp((1 - MathF.Sqrt(dx * dx + dy * dy)) * 3, 0, 1) : 1;
                byte v = (byte)(a * 255);
                int o = (y * n + x) * 4;
                px[o] = px[o + 1] = px[o + 2] = px[o + 3] = v;
            }
        return new Surface(n, n, px);
    }

    int AddParticles(Fad f, FairyEffect fx, float seconds, Matrix3x2 at, Vector4[] tint, int order, int node, List<DrawItem> outp)
    {
        var list = fx.At(seconds);
        var texOf = new Dictionary<int, (int Tex, Surface? S, float W, float H)>();
        foreach (var p in list)
        {
            var e = fx.Emitters[p.Emitter];
            if (!texOf.TryGetValue(p.Emitter, out var t))
            {
                int tex = e.TexRes is >= 0 and <= uint.MaxValue ? Resolve(f, (uint)e.TexRes).Texture : -1;
                var surf = tex >= 0 ? GetTexture(f, tex) : null;
                if (surf == null) tex = -1;
                var (lw, lh) = surf?.LogicalSize ?? (surf?.Width ?? 0, surf?.Height ?? 0);
                texOf[p.Emitter] = t = (tex, tex < 0 ? (e.ParticleType == 1 ? SoftDot : Square) : null, lw, lh);
            }
            RectangleF src;
            if (t.Tex >= 0)
            {
                float cw = t.W / e.DivX, ch = t.H / e.DivY;
                src = new RectangleF(p.Cell % e.DivX * cw, p.Cell / e.DivX % e.DivY * ch, cw, ch);
            }
            else src = new RectangleF(0, 0, t.S!.Width, t.S.Height);
            var c = p.Color * tint[0];
            outp.Add(new DrawItem
            {
                Archive = f, Texture = t.Tex, Builtin = t.S, Particle = true, Order = order, Node = node, Src = src,
                Colors = new[] { c, c, c, c },
                Blend = e.Blend switch { 1 or 4 => Blend.Additive, 2 => Blend.Subtract, 3 => Blend.Multiply, _ => Blend.Alpha },
                M = Matrix3x2.CreateTranslation(-src.Width / 2, -src.Height / 2) * Matrix3x2.CreateScale(p.Size.X / src.Width, p.Size.Y / src.Height)
                    * Matrix3x2.CreateRotation(p.Rot) * Matrix3x2.CreateTranslation(p.Pos) * at,
            });
        }
        return list.Count;
    }

    /// <summary>Undeformed position (0..1) of a mesh point: the grid row by row, then one centre per cell.</summary>
    public static Vector2 GridPoint(int i, int cols, int rows)
    {
        int g = (cols + 1) * (rows + 1);
        if (i < g) return new Vector2((float)(i % (cols + 1)) / cols, (float)(i / (cols + 1)) / rows);
        i -= g;
        return new Vector2((i % cols + .5f) / cols, (i / cols + .5f) / rows);
    }

    /// <summary>Extent of some sprites in anime space.</summary>
    public static bool Bounds(IEnumerable<DrawItem> items, out Vector2 min, out Vector2 max)
    {
        min = new Vector2(float.MaxValue); max = new Vector2(float.MinValue);
        foreach (var i in items)
        {
            IEnumerable<Vector2> pts = i.MeshPoints ?? new[] { Vector2.Zero, new(i.Src.Width, 0), new(0, i.Src.Height), new(i.Src.Width, i.Src.Height) };
            foreach (var p in pts)
            {
                var q = Vector2.Transform(p, i.M);
                if (!float.IsFinite(q.X) || !float.IsFinite(q.Y)) continue;
                min = Vector2.Min(min, q); max = Vector2.Max(max, q);
            }
        }
        return max.X - min.X >= 0.01f && max.Y - min.Y >= 0.01f;
    }

    /// <summary>Compose sprites into a premultiplied BGRA buffer. False if nothing could be drawn.</summary>
    public unsafe bool Draw(IEnumerable<DrawItem> items, Matrix3x2 view, byte[] buf, int W, int H)
    {
        fixed (byte* dst = buf) return Draw(items, view, dst, W, H, W * 4);
    }

    /// <summary>Compose sprites straight into locked pixels (e.g. a bitmap's), rows <paramref name="stride"/> bytes apart.</summary>
    public unsafe bool Draw(IEnumerable<DrawItem> items, Matrix3x2 view, byte* dst, int W, int H, int stride)
    {
        bool any = false;
        foreach (var i in items)
        {
            var tex = i.Builtin ?? GetTexture(i.Archive, i.Texture);
            if (tex == null) continue;
            any = true;
            float w = i.Src.Width, h = i.Src.Height;
            var flip = Matrix3x2.CreateScale(i.FlipX ? -1 : 1, i.FlipY ? -1 : 1) * Matrix3x2.CreateTranslation(i.FlipX ? w : 0, i.FlipY ? h : 0);
            var m = i.M * view;
            if (i.MeshPoints == null)
            {
                int f = (i.FlipX ? 1 : 0) | (i.FlipY ? 2 : 0);      // the colours stay with the corners, only the picture flips
                var c = f == 0 ? i.Colors : new[] { i.Colors[f], i.Colors[1 ^ f], i.Colors[2 ^ f], i.Colors[3 ^ f] };
                Raster.Draw(dst, W, H, stride, tex, i.Src, flip * m, i.Repeat, c, i.Blend, 0, H);
                continue;
            }
            int g = (i.Cols + 1) * (i.Rows + 1);
            for (int y = 0; y < i.Rows; y++)
                for (int x = 0; x < i.Cols; x++)
                {
                    int tl = y * (i.Cols + 1) + x, mid = g + y * i.Cols + x;
                    int[] ring = { tl, tl + 1, tl + i.Cols + 2, tl + i.Cols + 1 };
                    for (int e = 0; e < 4; e++)
                        DrawTriangle(dst, W, H, stride, tex, i, flip, m, ring[e], ring[(e + 1) % 4], mid);
                }
        }
        return any;
    }

    static unsafe void DrawTriangle(byte* dst, int W, int H, int stride, Surface tex, DrawItem it, Matrix3x2 flip, Matrix3x2 m, int a, int b, int c)
    {
        var size = new Vector2(it.Src.Width, it.Src.Height);
        // texture-local position of each point, and where it lands
        // the game adds each point's uv offset (texture pixels) after flipping (exe calcCore 0x1e55c0)
        Vector2 U(int i) => Vector2.Transform(GridPoint(i, it.Cols, it.Rows) * size, flip) + (it.MeshUvs?[i] ?? Vector2.Zero);
        Vector2 ua = U(a), ub = U(b), uc = U(c);
        var t = new[] { Vector2.Transform(it.MeshPoints![a], m), Vector2.Transform(it.MeshPoints[b], m), Vector2.Transform(it.MeshPoints[c], m) };
        var e = new Matrix3x2(ub.X - ua.X, ub.Y - ua.Y, uc.X - ua.X, uc.Y - ua.Y, ua.X, ua.Y);       // barycentric -> local
        if (!Matrix3x2.Invert(e, out var inv)) return;
        var d = new Matrix3x2(t[1].X - t[0].X, t[1].Y - t[0].Y, t[2].X - t[0].X, t[2].Y - t[0].Y, t[0].X, t[0].Y);
        Vector4 ca = it.MeshColors![a], cb = it.MeshColors[b], cc = it.MeshColors[c];
        Vector4[] corners;
        if (ca == cb && ca == cc) corners = new[] { ca };
        else
        {
            corners = new Vector4[4];
            for (int k = 0; k < 4; k++)
            {
                var q = Vector2.Transform(new Vector2((k & 1) * size.X, (k >> 1) * size.Y), inv);
                corners[k] = ca + (cb - ca) * q.X + (cc - ca) * q.Y;
            }
        }
        Raster.Draw(dst, W, H, stride, tex, it.Src, inv * d, it.Repeat, corners, it.Blend, 0, H, t);
    }

    /// <summary>Still picture of a sequence. Falls back to seq 0 / any drawable seq if the requested one draws nothing.</summary>
    /// <param name="maxSize">longest side in pixels; larger sequences are rendered at reduced resolution</param>
    public SpriteImage? Render(string animeName, int seq, float maxSize = MaxRender)
    {
        var a = GetAnime(animeName);
        if (a == null) return null;
        var order = new List<int> { seq, 0 };
        order.AddRange(a.Seqs.Keys.OrderBy(k => k));
        foreach (var s in order.Distinct())
        {
            if (!a.Seqs.TryGetValue(s, out var q)) continue;
            // where the loop starts (an intro may hide or squash things), else the first frame, unless that is blank
            foreach (var f in new[] { q.Loop?.Start ?? 0f, 0f, q.Length / 2f, q.Length }.Distinct())
                if (RenderFrame(a, s, f, maxSize) is { } r) return r;
        }
        return null;
    }

    public const float MaxRender = 4096;

    SpriteImage? RenderFrame(Anime a, int seq, float frame, float maxSize)
    {
        var list = Evaluate(a, seq, frame).Where(i => (i.MeshColors ?? i.Colors).Any(c => c.W > 0)).ToList();
        if (!Bounds(list, out var min, out var max)) return null;
        // Some backdrops span 16384 units: render those at reduced resolution instead of cropping them.
        float extent = Math.Max(max.X - min.X, max.Y - min.Y);
        // Nor finer than the textures themselves: a backdrop stretched from a small texture gains nothing from more pixels.
        float full = Math.Min(Math.Min(1f, MaxRender / extent), Math.Max(TexelsPerUnit(list), 1f / 16));
        float res = Math.Min(full, maxSize / extent);
        int W = Math.Max(1, (int)Math.Ceiling((max.X - min.X) * res)), H = Math.Max(1, (int)Math.Ceiling((max.Y - min.Y) * res));
        var buf = new byte[W * H * 4];
        if (!Draw(list, Matrix3x2.CreateTranslation(-min) * Matrix3x2.CreateScale(res), buf, W, H)) return null;
        return new SpriteImage { Surface = new Surface(W, H, buf), OriginX = -min.X, OriginY = -min.Y, Resolution = res, FullResolution = full };
    }

    /// <summary>Most texture pixels any of the sprites puts into one anime unit (along its less stretched axis).</summary>
    float TexelsPerUnit(List<DrawItem> items)
    {
        float best = 0;
        foreach (var i in items)
        {
            var tex = GetTexture(i.Archive, i.Texture);
            if (tex == null) continue;
            var (lgw, _) = tex.LogicalSize ?? (tex.Width, tex.Height);
            float k = (float)tex.Width / lgw;       // texels per source-rectangle unit
            float sx = MathF.Sqrt(i.M.M11 * i.M.M11 + i.M.M12 * i.M.M12), sy = MathF.Sqrt(i.M.M21 * i.M.M21 + i.M.M22 * i.M.M22);
            float s = Math.Min(sx, sy);
            if (i.MeshPoints != null) s *= 0.5f;    // a mesh can squeeze parts of its picture: allow for it
            if (s > 1e-4f && float.IsFinite(s)) best = Math.Max(best, k / s);
            else return 1;
        }
        return best > 0 ? best : 1;
    }

    /// <summary>Particle effects the sequence spawns (they are not drawn).</summary>
    public bool UsesEffects(Anime a, int seq)
    {
        if (!a.Seqs.TryGetValue(seq, out var s)) return false;
        var todo = new Stack<int>(); var seen = new HashSet<int>();
        todo.Push(s.FirstNode);
        while (todo.Count > 0)
        {
            int ni = todo.Pop();
            if (ni < 0 || ni >= a.Nodes.Count || !seen.Add(ni)) continue;
            var n = a.Nodes[ni];
            todo.Push(n.FirstChild); todo.Push(n.NextSibling);
            for (int k = Math.Max(0, n.FirstKey); k < Math.Min(a.Keys.Count, n.FirstKey + n.KeyCount); k++)
                if (a.Keys[k].Res != 0xffffffff && Resolve(a.Archive, a.Keys[k].Res).Other is { Type: 3 }) return true;
        }
        return false;
    }

    readonly Dictionary<string, string> descriptions = new();

    /// <summary>Short theme label for an anime, from its first texture's file name (e.g. "forest_ground").</summary>
    public string Describe(string anime)
    {
        lock (gate) if (descriptions.TryGetValue(anime, out var d)) return d;
        string desc = "";
        if (animeIndex.TryGetValue(anime, out var fe))
            foreach (var gid in TextureIdsOf(fe.F, fe.E))
            {
                var (tex, _) = Resolve(fe.F, gid);
                if (tex >= 0)
                {
                    var n = fe.F.Textures[tex].Name;
                    n = n.Contains('.') ? n[..n.LastIndexOf('.')] : n;
                    int us = n.LastIndexOf('_');
                    desc = us > 0 ? n[..us] : n;
                }
                if (desc.Length > 0) break;
            }
        lock (gate) descriptions[anime] = desc;
        return desc;
    }

    /// <summary>An anime's texture-ID list (see <see cref="Anime"/>), read without loading the whole anime: the picker describes all of them.</summary>
    static List<uint> TextureIdsOf(Fad f, Fad.Entry e)
    {
        var ids = new List<uint>();
        if (e.Size < 0x64) return ids;
        var h = f.Read(e.Offset, 0x64);
        int ntex = BitConverter.ToUInt16(h, 0x34), at = BitConverter.ToInt32(h, 0x60);
        if (at <= 0 || ntex <= 0) return ids;
        ntex = Math.Min(ntex, (e.Size - at) / 4);
        if (ntex <= 0) return ids;
        var b = f.Read(e.Offset + at, ntex * 4);
        for (int k = 0; k < ntex; k++) ids.Add(BitConverter.ToUInt32(b, k * 4));
        return ids;
    }

    public IEnumerable<int> SeqIds(string anime) => GetAnime(anime)?.Seqs.Keys.OrderBy(k => k) ?? Enumerable.Empty<int>();
}
