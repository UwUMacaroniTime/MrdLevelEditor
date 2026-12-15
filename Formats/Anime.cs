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
/// Or a particle effect (<see cref="FairyEffect"/>): src.x = loop it, src.y / src.z = its particles follow its position / rotation,
/// pivot = speed and number of particles in percent. It ignores the key's colour and blend mode.
/// From the exe: node walk 0x1ae7f0, segments 0x1adcb0, transforms and meshes 0x1b6430, easing 0x1b5e80, nested 0x1b25f0, effects 0x1e0cf0.
/// Not drawn: stencil masks.  Anime y points down.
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
    /// <summary>A stretch of keyframes that keep one particle effect going. End: the first frame without it.</summary>
    public sealed record EffectRun(FairyEffect Effect, uint Res, int FirstKey, int LastKey, float Start, float End);
    /// <summary>By node; filled in by <see cref="AssetLibrary"/>, which can tell what a resource ID is.</summary>
    internal Dictionary<int, EffectRun[]>? EffectRuns;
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
    public Fad Archive = null!; public int Texture, Order;  // Texture -1: plain colour
    public bool Particle, Round;                            // Round: cut to a disc
    public RectangleF Src; public bool FlipX, FlipY, Repeat;
    public Matrix3x2 M;                                     // quad-local (0..w, 0..h) -> anime space
    public Vector4[] Colors = Array.Empty<Vector4>();
    public Blend Blend;
    public Vector2[]? MeshPoints; public Vector4[]? MeshColors; public int Cols, Rows;   // quad-local
    /// <summary>Per mesh point: added to where its texture is read from (texture pixels; the game's exVtx uv).</summary>
    public Vector2[]? MeshUvs;
}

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
    readonly PsFs ps;
    readonly Dictionary<string, Fad> fads = new();
    readonly Dictionary<string, (Fad F, Fad.Entry E)> animeIndex = new();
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
    readonly object gate = new();

    public IReadOnlyCollection<string> AnimeNames => animeIndex.Keys;

    public AssetLibrary()
    {
        ps = new PsFs(GamePaths.AnimeDat);
        foreach (var name in new[] { "anime.fad", "resident.fad" })
        {
            var f = new Fad(ps, name);
            fads[name] = f;
            foreach (var e in f.Animes) animeIndex.TryAdd(e.Name, (f, e));
        }
    }

    public Anime? GetAnime(string name)
    {
        lock (gate)
        {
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

    Surface? GetTexture(Fad f, int idx)
    {
        uint gid = (f.Name == "anime.fad" ? 0u : 0x10000u) + (uint)idx;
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
            while (textureBytes > TextureBudget && textureLru.Count > 1) DropOldestTexture();
        }
        return surf;
    }

    void DropOldestTexture()
    {
        uint victim = textureLru.First!.Value;
        textureLru.RemoveFirst();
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
            while (textureLru.First is { } n && textureUsed.GetValueOrDefault(n.Value) < cutoff) DropOldestTexture();
    }

    static readonly Vector4[] White = { Vector4.One, Vector4.One, Vector4.One, Vector4.One };
    static readonly Surface Plain = new(4, 4, Enumerable.Repeat((byte)255, 64).ToArray());

    /// <param name="Shift">from the clock of the sequence we are walking to that of <paramref name="From"/></param>
    readonly record struct Inherit(Matrix3x2 M, Vector4[] Colors, byte Ease, byte Blend, Link? From, float Shift);

    /// <summary>The way up from a node, to find where it was at another time.</summary>
    /// <param name="Seed">tells apart the particles of nodes, and of the same node in two copies of an anime</param>
    sealed record Link(Link? Up, float Shift, Anime A, Anime.Seq Seq, int Node, uint Seed);

    /// <summary>Sprites of a sequence after it has played for <paramref name="raw"/> frames, in draw order.</summary>
    /// <param name="repeat">particle effects that go on forever repeat exactly after this many frames (0: they never do, as in the game)</param>
    public List<DrawItem> Evaluate(Anime a, int seq, float raw, bool particles = true, float repeat = 0)
    {
        var items = new List<DrawItem>();
        int budget = 20000;
        Walk(a, seq, raw, new Inherit(Matrix3x2.Identity, White, 0, 0, null, 0), items, 0, particles ? repeat : null, ref budget);
        return items.OrderBy(i => i.Order).ToList();        // stable, as in the game
    }

    void Walk(Anime a, int seqId, float raw, Inherit root, List<DrawItem> outp, int nest, float? repeat, ref int budget)
    {
        if (nest > 6 || !a.Seqs.TryGetValue(seqId, out var seq)) return;
        float now = seq.At(raw);
        bool looping = seq.Loop != null;
        var effects = EffectRuns(a);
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
            var link = new Link(parent.From, parent.Shift, a, seq, ni, FairyEffect.Mix(parent.From?.Seed ?? 0, ni));
            if (!KeyAt(a, n, now, parent.Ease, out int cur, out var next, out byte ease, out float t))     // root, or not started yet: adds nothing
            {
                if (n.FirstChild >= 0) VisitList(n.FirstChild, parent with { From = link, Shift = 0 }, depth + 1, ref left);
                if (repeat is { } r && effects.TryGetValue(ni, out var gone)) AddParticles(link, gone, raw, r, outp, ref left);
                return;
            }
            var key = a.Keys[cur];
            byte blend = key.BlendMode != 5 ? key.BlendMode : parent.Blend;
            var po = key.PivotOffset; var src = key.Src; var colors = key.Colors;
            if (t != 0)
            {
                po = Vector4.Lerp(po, next!.PivotOffset, t);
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
            var m = Local(key, next, t, out _) * parent.M;
            var state = new Inherit(m, own, ease, blend, link, 0);
            if (n.FirstChild >= 0) VisitList(n.FirstChild, state, depth + 1, ref left);
            if (repeat is { } again && effects.TryGetValue(ni, out var runs)) AddParticles(link, runs, raw, again, outp, ref left);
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
                float clock = Math.Max(0, key.Src.Y + since);
                Walk(child, (int)key.Src.X, clock, state with { Shift = raw - clock }, sub, nest + 1, repeat, ref left);
                if (key.Src.W == 0)
                {
                    sub = sub.OrderBy(i => i.Order).ToList();
                    foreach (var i in sub) i.Order = key.Order;
                }
                outp.AddRange(sub);
                return;
            }
            if (tex < 0 || key.MaskOnly || src.Z <= 0 || src.W <= 0) return;
            var item = new DrawItem
            {
                Archive = a.Archive, Texture = tex, Order = key.Order, Src = new RectangleF(src.X, src.Y, src.Z, src.W),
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

    /// <summary>The keyframe a node is at, and how far it has eased into the next. False: none yet.</summary>
    static bool KeyAt(Anime a, Anime.Node n, float now, byte parentEase, out int cur, out Anime.Key? next, out byte ease, out float t)
    {
        cur = -1; next = null; ease = parentEase; t = 0;
        int last = n.FirstKey + n.KeyCount - 1;
        if (n.FirstKey >= 0 && last < a.Keys.Count)
            for (int k = n.FirstKey; k <= last && a.Keys[k].Frame <= now; k++) cur = k;
        if (cur < 0) return false;
        var key = a.Keys[cur];
        if (cur < last) next = a.Keys[cur + 1];
        if (key.Ease != 0) ease = key.Ease;
        if (next != null && ease >= 2) t = Anime.Ease(ease, key.Strength, (now - key.Frame) / (next.Frame - key.Frame));
        return true;
    }

    static Matrix3x2 Local(Anime.Key key, Anime.Key? next, float t, out float rot)
    {
        var po = key.PivotOffset; var scale = key.Scale; rot = key.Rot;
        if (t != 0) { po = Vector4.Lerp(po, next!.PivotOffset, t); scale = Vector2.Lerp(scale, next.Scale, t); rot += (next.Rot - rot) * t; }
        return Matrix3x2.CreateScale(scale) * Matrix3x2.CreateRotation(rot) * Matrix3x2.CreateTranslation(po.Z, po.W);
    }

    /// <summary>Where a node is (or was, or will be); its rotation is the sum of all rotations above it, as in the game.</summary>
    static (Matrix3x2 M, float Rot, byte Ease) Where(Link? at, float raw)
    {
        if (at == null) return (Matrix3x2.Identity, 0, 0);
        var up = Where(at.Up, raw + at.Shift);
        if (!KeyAt(at.A, at.A.Nodes[at.Node], at.Seq.At(raw), up.Ease, out int cur, out var next, out byte ease, out float t)) return up;
        return (Local(at.A.Keys[cur], next, t, out float rot) * up.M, up.Rot + rot, ease);
    }

    readonly Dictionary<(Fad, int), FairyEffect?> effects = new();

    /// <summary>The particle effects of an anime by node. Keyframes in a row with the same effect keep one going.</summary>
    Dictionary<int, Anime.EffectRun[]> EffectRuns(Anime a)
    {
        if (a.EffectRuns is { } known) return known;
        var found = new Dictionary<int, Anime.EffectRun[]>();
        for (int ni = 0; ni < a.Nodes.Count; ni++)
        {
            var n = a.Nodes[ni];
            int end = n.FirstKey + n.KeyCount;
            if (n.FirstKey < 0 || end > a.Keys.Count) continue;
            List<Anime.EffectRun>? runs = null;
            for (int k = n.FirstKey; k < end; k++)
            {
                uint res = a.Keys[k].Res;
                if (res == 0xffffffff || EffectOf(a.Archive, res) is not { } fx) continue;
                int first = k;
                while (k + 1 < end && a.Keys[k + 1].Res == res) k++;
                float stop = k + 1 < end ? a.Keys[k + 1].Frame : float.PositiveInfinity;
                if (stop > a.Keys[first].Frame) (runs ??= new()).Add(new Anime.EffectRun(fx, res, first, k, a.Keys[first].Frame, stop));
            }
            if (runs != null) found[ni] = runs.ToArray();
        }
        return a.EffectRuns = found;
    }

    FairyEffect? EffectOf(Fad f, uint id)
    {
        if (Resolve(f, id).Other is not { Type: 3 } e) return null;
        lock (gate)
        {
            if (effects.TryGetValue((f, e.Index), out var fx)) return fx;
            try { fx = FairyEffect.Read(f.Blob(e)); } catch { fx = null; }
            return effects[(f, e.Index)] = fx;
        }
    }

    /// <summary>
    /// When a node's effects play, in frames since its sequence started: those whose particles can still be around.
    /// An effect that is there at the end of the loop and again at its start just carries on.
    /// </summary>
    static List<(float Start, float End, Anime.EffectRun Run, int Nth)> Plays(Anime.Seq seq, Anime.EffectRun[] runs, float raw, float linger)
    {
        var plays = new List<(float Start, float End, Anime.EffectRun Run, int Nth)>();
        if (seq.Loop is not { } loop)
        {
            for (int i = 0; i < runs.Length; i++)
                if (runs[i].Start <= seq.Length) plays.Add((runs[i].Start, runs[i].End <= seq.Length ? runs[i].End : float.PositiveInfinity, runs[i], i));
            return plays;
        }
        int length = loop.End - loop.Start, passes = raw < loop.End ? 0 : (int)((raw - loop.Start) / length);
        if (passes > 0 && runs.Any(r => r.Start <= loop.Start && r.End >= loop.End))
            passes = 0;     // never interrupted again
        else if (passes == 0 && raw >= loop.End) passes = 1;
        bool forever = passes == 0 && raw >= loop.End;
        for (int p = Math.Max(0, passes - (int)Math.Min(linger / length, 1e6f) - 2); p <= passes; p++)
            for (int i = 0; i < runs.Length; i++)
            {
                float start = p == 0 ? runs[i].Start : Math.Max(runs[i].Start, loop.Start), end = Math.Min(runs[i].End, loop.End);
                if (start >= end) continue;
                start += p * length; end += p * length;
                if (forever && runs[i].End >= loop.End) end = float.PositiveInfinity;
                if (plays.Count > 0 && plays[^1].End == start && plays[^1].Run.Res == runs[i].Res) plays[^1] = plays[^1] with { End = end };
                else plays.Add((start, end, runs[i], p * runs.Length + i));
            }
        return plays;
    }

    void AddParticles(Link node, Anime.EffectRun[] runs, float raw, float repeat, List<DrawItem> outp, ref int left)
    {
        var keys = node.A.Keys;
        static float Speed(Anime.Key k) => k.PivotOffset.X / 100;
        float linger = runs.Max(r => Speed(keys[r.FirstKey]) is > 0 and var s ? r.Effect.LongestLife / s * 60 : 0);
        Dictionary<int, FairyEffect.Place>? places = null;
        foreach (var (start, end, run, nth) in Plays(node.Seq, runs, raw, linger))
        {
            // once stopped, it stays where it last was while its particles live on
            float there = Math.Min(raw, Math.Max(start, end - 1));
            Anime.Key KeyOf(float at)
            {
                float f = node.Seq.At(at); int k = run.FirstKey;
                while (k < run.LastKey && keys[k + 1].Frame <= f) k++;
                return keys[k];
            }
            var key = KeyOf(there);
            float speed = Speed(key);
            double time = (raw - start) / 60.0 * speed, stop = (Math.Min(raw, end) - start) / 60.0 * speed;
            if (!(speed > 0) || time < 0 || time - stop > run.Effect.LongestLife) continue;

            // whether to go around again is looked up each time the effect is through
            int passes = int.MaxValue;
            bool Loops(Anime.Key k) => k.Src.X != 0;
            if (!Loops(key) || Enumerable.Range(run.FirstKey, run.LastKey - run.FirstKey + 1).Any(k => !Loops(keys[k])))
                for (passes = 1; passes * run.Effect.PassTime <= stop && Loops(KeyOf(start + (float)(passes * run.Effect.PassTime / speed * 60))); ) passes++;

            var (m, rot, _) = Where(node, there);
            var scale = new Vector2(MathF.Sqrt(m.M11 * m.M11 + m.M12 * m.M12) * (key.FlipX ? -1 : 1), MathF.Sqrt(m.M21 * m.M21 + m.M22 * m.M22) * (key.FlipY ? -1 : 1));
            var here = new FairyEffect.Place(m.Translation, rot);
            FairyEffect.Place BornAt(double at)
            {
                int frame = (int)Math.Min(Math.Ceiling(start + at / speed * 60), Math.Ceiling(there));
                places ??= new();
                if (places.TryGetValue(frame, out var p)) return p;
                var w = Where(node, frame);
                return places[frame] = new FairyEffect.Place(w.M.Translation, w.Rot);
            }

            IEnumerable<FairyEffect.Emission> Born(FairyEffect.Emitter e)
            {
                double from = time - e.LongestLife, round = repeat / 60.0 * speed; float rate = key.PivotOffset.Y / 100;
                if (repeat <= 0 || passes < int.MaxValue || end < float.PositiveInfinity) return run.Effect.Emissions(e, from, stop, rate, passes);
                int first = (int)Math.Max(0, from / round), last = (int)(stop / round);
                return Enumerable.Range(first, last - first + 1).SelectMany(i =>
                    run.Effect.Emissions(e, from - i * round, Math.Min(stop - i * round, Math.BitDecrement(round)), rate, passes).Select(b => b with { At = b.At + i * round }));
            }

            uint seed = FairyEffect.Mix(node.Seed, repeat > 0 ? nth % runs.Length : nth);
            for (int ei = run.Effect.Emitters.Count - 1; ei >= 0; ei--)     // the first one ends up in front
            {
                var e = run.Effect.Emitters[ei];
                int tex = -1; var sheet = new SizeF(Plain.Width, Plain.Height);
                if (e.Textured)
                {
                    tex = Resolve(node.A.Archive, e.Texture).Texture;
                    if (tex < 0) continue;
                    var info = node.A.Archive.Textures[tex];
                    sheet = info.Width > 0 && info.Height > 0 ? new SizeF(info.Width, info.Height) : GetTexture(node.A.Archive, tex) is { } s ? new SizeF(s.Width, s.Height) : default;
                }
                float w = tex < 0 ? sheet.Width : sheet.Width / e.DivX, h = tex < 0 ? sheet.Height : sheet.Height / e.DivY;
                if (w <= 0 || h <= 0) continue;
                var born = new List<(uint Id, DrawItem Item)>();
                foreach (var (at, pass, index) in Born(e))
                {
                    if (left-- <= 0) break;
                    uint id = FairyEffect.Mix(FairyEffect.Mix(FairyEffect.Mix(seed, ei), pass), index);
                    var p = FairyEffect.Spawn(e, id);
                    var from = BornAt(at);
                    var now = new FairyEffect.Place(key.Src.Y != 0 ? here.Pos : from.Pos, key.Src.Z != 0 ? here.Rot : from.Rot);
                    if (FairyEffect.Pose(e, p, (float)(time - at), from, now, scale) is not { } q) continue;
                    var c = new Vector4(Vector3.Clamp(new(q.Color.X, q.Color.Y, q.Color.Z), Vector3.Zero, tex < 0 ? Vector3.One : new(4)), Math.Clamp(q.Color.W, 0, 1));
                    if (e.Blend is Blend.Multiply or Blend.Screen) c.W = 1;     // these two do not look at alpha
                    if (c.W < 1 / 512f) continue;
                    Vector2 x = (q.Right - q.Left) / w, y = (q.Right + q.Left) / h, corner = q.Centre - q.Right;
                    int cell = tex < 0 ? 0 : q.Cell;
                    born.Add((id, new DrawItem
                    {
                        Archive = node.A.Archive, Texture = tex, Order = key.Order, Particle = true, Round = e.Round, Blend = e.Blend, Colors = new[] { c },
                        Src = new RectangleF(cell % e.DivX * w, cell / e.DivX * h, w, h), M = new Matrix3x2(x.X, x.Y, y.X, y.Y, corner.X, corner.Y),
                    }));
                }
                // new ones go in anywhere between the others
                outp.AddRange(born.OrderBy(b => b.Id).Select(b => b.Item));
            }
        }
    }

    /// <summary>Undeformed position (0..1) of a mesh point: the grid row by row, then one centre per cell.</summary>
    static Vector2 GridPoint(int i, int cols, int rows)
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
        var ready = items.Select(i => (Item: i, Tex: i.Texture < 0 ? Plain : GetTexture(i.Archive, i.Texture)!)).Where(x => x.Tex != null).ToArray();
        // hundreds of large particles on top of each other are a lot of pixels: share the rows out
        int bands = ready.Any(x => x.Item.Particle) && W * (long)H > 10000 ? Math.Clamp(Environment.ProcessorCount, 1, 16) : 1;
        if (bands == 1) DrawRows(ready, view, dst, W, H, stride, 0, H);
        else
        {
            nint at = (nint)dst;
            // thin slices, taken in turn: the particles are rarely spread evenly
            int slices = Math.Min(H, bands * 4);
            Parallel.For(0, slices, new ParallelOptions { MaxDegreeOfParallelism = bands },
                b => DrawRows(ready, view, (byte*)at, W, H, stride, (int)((long)H * b / slices), (int)((long)H * (b + 1) / slices)));
        }
        return ready.Length > 0;
    }

    static unsafe void DrawRows((DrawItem Item, Surface Tex)[] items, Matrix3x2 view, byte* dst, int W, int H, int stride, int y0, int y1)
    {
        foreach (var (i, tex) in items)
        {
            float w = i.Src.Width, h = i.Src.Height;
            var flip = Matrix3x2.CreateScale(i.FlipX ? -1 : 1, i.FlipY ? -1 : 1) * Matrix3x2.CreateTranslation(i.FlipX ? w : 0, i.FlipY ? h : 0);
            var m = i.M * view;
            if (i.Particle)
            {
                Raster.Draw(dst, W, H, stride, tex, i.Src, m, false, i.Colors, i.Blend, y0, y1, null, i.Round);
                continue;
            }
            if (i.MeshPoints == null)
            {
                int f = (i.FlipX ? 1 : 0) | (i.FlipY ? 2 : 0);      // the colours stay with the corners, only the picture flips
                var c = f == 0 ? i.Colors : new[] { i.Colors[f], i.Colors[1 ^ f], i.Colors[2 ^ f], i.Colors[3 ^ f] };
                Raster.Draw(dst, W, H, stride, tex, i.Src, flip * m, i.Repeat, c, i.Blend, y0, y1);
                continue;
            }
            int g = (i.Cols + 1) * (i.Rows + 1);
            for (int y = 0; y < i.Rows; y++)
                for (int x = 0; x < i.Cols; x++)
                {
                    int tl = y * (i.Cols + 1) + x, mid = g + y * i.Cols + x;
                    int[] ring = { tl, tl + 1, tl + i.Cols + 2, tl + i.Cols + 1 };
                    for (int e = 0; e < 4; e++)
                        DrawTriangle(dst, W, H, stride, y0, y1, tex, i, flip, m, ring[e], ring[(e + 1) % 4], mid);
                }
        }
    }

    static unsafe void DrawTriangle(byte* dst, int W, int H, int stride, int y0, int y1, Surface tex, DrawItem it, Matrix3x2 flip, Matrix3x2 m, int a, int b, int c)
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
        Raster.Draw(dst, W, H, stride, tex, it.Src, inv * d, it.Repeat, corners, it.Blend, y0, y1, t);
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
            var at = new List<float> { q.Loop?.Start ?? 0f, 0f, q.Length / 2f, q.Length };
            var endless = new List<float>();
            if (EffectTail(a, s, endless) is { } tail)
            {
                // once its effects are in full swing, if it goes on; others may take a moment to show anything
                if (q.Loop is { } l) at.Insert(0, l.Start + (l.End - l.Start) * MathF.Ceiling(tail / (l.End - l.Start)));
                else if (q.Length == 0 && endless.Count > 0) at.Insert(0, tail);
                at.AddRange(new[] { tail / 4, 3, tail / 2, tail / 10 });
            }
            foreach (var f in at.Distinct())
                if (RenderFrame(a, s, f, maxSize) is { } r) return r;
        }
        return null;
    }

    public const float MaxRender = 4096;

    SpriteImage? RenderFrame(Anime a, int seq, float frame, float maxSize)
    {
        var list = Evaluate(a, seq, frame).Where(i => (i.MeshColors ?? i.Colors).Any(c => c.W > 0)).ToList();
        // Sparks can fly a long way: those far from everything else would only shrink the rest of the picture.
        if (Bounds(list.Where(i => !i.Particle), out var min, out var max))
        {
            var room = new Vector2(Math.Max(1024, Math.Max(max.X - min.X, max.Y - min.Y)));
            var (lo, hi) = (min - room, max + room);
            list.RemoveAll(i => i.Particle && Bounds(new[] { i }, out var a, out var b) && (a.X < lo.X || a.Y < lo.Y || b.X > hi.X || b.Y > hi.Y));
        }
        if (!Bounds(list, out min, out max)) return null;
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
            if (i.Texture < 0)      // no texture, but a disc's edge takes some pixels to show
            {
                float size = Math.Min(new Vector2(i.M.M11, i.M.M12).Length() * i.Src.Width, new Vector2(i.M.M21, i.M.M22).Length() * i.Src.Height);
                if (size > 0) best = Math.Max(best, Math.Min(1, 128 / size));
                continue;
            }
            var tex = GetTexture(i.Archive, i.Texture);
            if (tex == null) continue;
            var (lgw, _) = tex.LogicalSize ?? (tex.Width, tex.Height);
            float k = (float)tex.Width / lgw;       // texels per source-rectangle unit
            float sx = MathF.Sqrt(i.M.M11 * i.M.M11 + i.M.M12 * i.M.M12), sy = MathF.Sqrt(i.M.M21 * i.M.M21 + i.M.M22 * i.M.M22);
            float s = Math.Min(sx, sy);
            if (i.MeshPoints != null) s *= 0.5f;    // a mesh can squeeze parts of its picture: allow for it
            if (s > 1e-4f && float.IsFinite(s)) best = Math.Max(best, k / s);
            else if (!i.Particle) return 1;     // (a particle may well start from nothing)
        }
        return best > 0 ? best : 1;
    }

    /// <summary>Frames (from the sequence's start) after which its effects that play once have no particles left, and the others are in full swing; null if it has no effects.</summary>
    /// <param name="endless">receives the frames each looping effect takes to start over</param>
    public float? EffectTail(Anime a, int seq, List<float>? endless = null, int nest = 0)
    {
        if (nest > 6 || !a.Seqs.TryGetValue(seq, out var s)) return null;
        var effects = EffectRuns(a);
        float? tail = null;
        var todo = new Stack<int>(); var seen = new HashSet<int>();
        todo.Push(s.FirstNode);
        while (todo.Count > 0)
        {
            int ni = todo.Pop();
            if (ni < 0 || ni >= a.Nodes.Count || !seen.Add(ni)) continue;
            var n = a.Nodes[ni];
            todo.Push(n.FirstChild); todo.Push(n.NextSibling);
            if (effects.TryGetValue(ni, out var runs))
                foreach (var r in runs.Where(r => r.Start <= s.Length))
                {
                    var k = a.Keys[r.LastKey];
                    float speed = k.PivotOffset.X / 100, emit = (float)r.Effect.PassTime;
                    if (k.Src.X != 0 && speed > 0) endless?.Add(emit / speed * 60);
                    tail = Math.Max(tail ?? 0, speed > 0 ? Math.Min(r.Start + (emit + r.Effect.LongestLife) / speed * 60, 3600) : 0);
                }
            int last = -1;
            for (int k = Math.Max(0, n.FirstKey); k < Math.Min(a.Keys.Count, n.FirstKey + n.KeyCount); k++)
            {
                var key = a.Keys[k];
                if (key.Res == 0xffffffff || key.Frame > s.Length || Resolve(a.Archive, key.Res).Other is not { Type: 2 } e) continue;
                if (last == (int)key.Src.X) continue;
                last = (int)key.Src.X;
                if ((e.Name == a.Name ? a : GetAnime(e.Name)) is { } child && EffectTail(child, last, endless, nest + 1) is { } t) tail = Math.Max(tail ?? 0, key.Frame + t);
            }
        }
        return tail;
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
