using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Numerics;

namespace MrdLevelEditor.Formats;

/// <summary>
/// Anime (FAD type-2 entry). Offsets are from blob start (first 0x20 bytes repeat the FAD entry).
/// 0x28 u16 counts: n_seq, n_segment, n_node, n_sprite, ?, ?, n_tex.  0x34 u32 offsets: [1] seq, [2] segment,
/// [3] node, [4] sprite, [7] tracks, [11] texture-ID list.
/// Seq (0x10): u16 id, n_segments, first_segment, first_node, length, n_nodes.
/// Node (0x20): c[8] name, i16 first_child, i16 next_sibling, i16 keyframe count (0 = root), pad, i16 first sprite.
/// Sprite (0xa0): u32 global tex ID (0xffffffff none), f32 src x,y,w,h, pivot x,y, offset x,y, scale x,y, rot (radians);
/// +0x40 4 x RGBA float corner colours, +0x84 u8 blend, +0x89/8a/8b stencil func/write/ref, +0x8d u8 wrap mode (0 clamp, 1 repeat).
/// Rest pose: transforms inherit parent->child, sibling lists drawn last-to-first. Anime y points down.
/// </summary>
public sealed class Anime
{
    public sealed class Sprite
    {
        public uint Tex; public RectangleF Src; public PointF Pivot, Offset, Scale; public float Rot;
        public Vector4[] Colors = Array.Empty<Vector4>();   // +0x40 RGBA per corner (TL TR BL BR)
        public Blend Blend;                                 // +0x84
        public bool MaskOnly;                               // +0x8a == 2: writes the stencil only, never colour
        public bool Repeat;   // +0x8d wrap mode: 1 = repeat the texture when Src exceeds it (0 = clamp to edge)
    }

    public string Name { get; }
    public Dictionary<int, (int FirstNode, int NodeCount, int Length)> Seqs { get; } = new();
    public List<uint> TextureIds { get; } = new();
    readonly List<(short FirstChild, short NextSibling, short Flag, short Sprite)> nodes = new();
    readonly List<Sprite> sprites = new();

    public Anime(byte[] b, string name)
    {
        Name = name;
        int nseq = BitConverter.ToUInt16(b, 0x28), nnode = BitConverter.ToUInt16(b, 0x2c), nspr = BitConverter.ToUInt16(b, 0x2e);
        var offs = new int[12];
        for (int i = 0; i < 12; i++) offs[i] = BitConverter.ToInt32(b, 0x34 + i * 4);
        int ntex = BitConverter.ToUInt16(b, 0x34);   // = offs[0], texture count
        for (int k = 0; k < ntex && offs[11] > 0 && offs[11] + k * 4 + 4 <= b.Length; k++)
            TextureIds.Add(BitConverter.ToUInt32(b, offs[11] + k * 4));
        for (int k = 0; k < nseq; k++)
        {
            int a = offs[1] + k * 16;
            if (a + 12 > b.Length) break;
            int id = BitConverter.ToUInt16(b, a);
            if (!Seqs.ContainsKey(id))
                Seqs[id] = (BitConverter.ToUInt16(b, a + 6), BitConverter.ToUInt16(b, a + 10), BitConverter.ToUInt16(b, a + 8));
        }
        for (int k = 0; k < nnode; k++)
        {
            int a = offs[3] + k * 0x20;
            if (a + 0x12 > b.Length) break;
            nodes.Add((BitConverter.ToInt16(b, a + 8), BitConverter.ToInt16(b, a + 10),
                       BitConverter.ToInt16(b, a + 12), BitConverter.ToInt16(b, a + 16)));
        }
        for (int k = 0; k < nspr; k++)
        {
            int a = offs[4] + k * 0xa0;
            if (a + 0xa0 > b.Length) break;
            float F(int o) => BitConverter.ToSingle(b, a + o);
            sprites.Add(new Sprite
            {
                Tex = BitConverter.ToUInt32(b, a),
                Src = new RectangleF(F(0x10), F(0x14), F(0x18), F(0x1c)),
                Pivot = new PointF(F(0x20), F(0x24)), Offset = new PointF(F(0x28), F(0x2c)),
                Scale = new PointF(F(0x30), F(0x34)), Rot = F(0x38), Repeat = b[a + 0x8d] == 1,
                Colors = Enumerable.Range(0, 4).Select(q => new Vector4(F(0x40 + q * 16), F(0x44 + q * 16), F(0x48 + q * 16), F(0x4c + q * 16))).ToArray(),
                Blend = b[a + 0x84] <= 4 ? (Blend)b[a + 0x84] : Blend.Alpha, MaskOnly = b[a + 0x8a] == 2,
            });
        }
    }

    /// <summary>
    /// Textured sprites of a sequence's rest pose, in draw order, with their anime-space matrices.
    /// Node +0x08 = first child, +0x0a = next sibling; transforms inherit parent -> child;
    /// each sibling list is drawn last-to-first (later siblings are behind); a node draws before its children.
    /// The root (flag 0) contributes no transform. Verified against in-game screenshots and floor contact.
    /// </summary>
    public List<(Sprite S, Matrix M)> DrawList(int seq)
    {
        var outp = new List<(Sprite, Matrix)>();
        if (!Seqs.TryGetValue(seq, out var info)) return outp;
        int budget = 20000;

        void VisitList(int first, Matrix parent, int depth)
        {
            var sibs = new List<int>();
            for (int ni = first; ni >= 0 && ni < nodes.Count && sibs.Count < 4096; ni = nodes[ni].NextSibling) sibs.Add(ni);
            for (int k = sibs.Count - 1; k >= 0 && budget-- > 0; k--) Visit(sibs[k], parent, depth);
        }

        void Visit(int ni, Matrix parent, int depth)
        {
            if (depth > 256) return;
            var (firstChild, _, flag, si) = nodes[ni];
            var m = parent.Clone();
            if (flag != 0 && si >= 0 && si < sprites.Count)
            {
                var s = sprites[si];
                m.Translate(s.Offset.X, s.Offset.Y);
                m.Rotate(s.Rot * 180f / MathF.PI);   // sprite rotation is stored in radians
                m.Scale(s.Scale.X, s.Scale.Y);
                if (s.Tex != 0xffffffff && !s.MaskOnly && s.Src.Width > 0 && s.Src.Height > 0)
                {
                    var dm = m.Clone();
                    dm.Translate(-s.Pivot.X, -s.Pivot.Y);
                    outp.Add((s, dm));
                }
            }
            if (firstChild >= 0) VisitList(firstChild, m, depth + 1);
            m.Dispose();
        }

        using var ident = new Matrix();
        VisitList(info.FirstNode, ident, 0);
        return outp;
    }
}

/// <summary>A rendered (anime, seq): pixels + the point that sits on the record's position.</summary>
public sealed class SpriteImage
{
    public Surface Surface = null!;
    public float OriginX, OriginY;          // in sprite units, not pixels
    public float Resolution = 1;            // surface pixels per sprite unit (< 1 for very large sequences)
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
    static readonly (string Fad, int Base)[] TexBases = { ("anime.fad", 207), ("resident.fad", 0) };

    readonly PsFs ps;
    readonly Dictionary<string, Fad> fads = new();
    readonly Dictionary<string, (Fad F, Fad.Entry E)> animeIndex = new();
    readonly Dictionary<string, Anime?> animes = new();
    // Decoded textures, most recently used last. Only needed while rendering sequences, so kept to a byte budget.
    const long TextureBudget = 256L << 20;
    readonly Dictionary<uint, (Surface? S, LinkedListNode<uint> Node)> textures = new();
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
            if (animes.TryGetValue(name, out var a)) return a;
            a = null;
            if (animeIndex.TryGetValue(name, out var fe))
            {
                try { a = new Anime(fe.F.Blob(fe.E), name); } catch { a = null; }
            }
            animes[name] = a;
            return a;
        }
    }

    public long TextureBytes { get { lock (gate) return textureBytes; } }

    Surface? GetTexture(uint gid)
    {
        lock (gate)
            if (textures.TryGetValue(gid, out var t))
            {
                textureLru.Remove(t.Node); textureLru.AddLast(t.Node);
                return t.S;
            }
        Surface? surf = null;
        foreach (var (fn, b) in TexBases)
        {
            var f = fads[fn];
            if (gid < b || gid >= b + f.Textures.Count) continue;
            int idx = (int)gid - b;
            var e = f.Textures[idx];
            string stem = e.Name.Contains('.') ? e.Name[..e.Name.LastIndexOf('.')] : e.Name;
            string path = Path.Combine(GamePaths.TextureCache, $"{fn[..^4]}_{idx:0000}_{stem}.png");
            try
            {
                if (File.Exists(path))
                {
                    using var tmp = new Bitmap(path);
                    surf = Surface.FromBitmap(tmp);
                }
                else
                {
                    using var bmp = Nltx.Decode(f.Blob(e));
                    surf = Surface.FromBitmap(bmp);
                    Directory.CreateDirectory(GamePaths.TextureCache);
                    bmp.Save(path, ImageFormat.Png);
                }
            }
            catch { surf = null; }
            break;
        }
        lock (gate)
        {
            if (textures.TryGetValue(gid, out var raced)) return raced.S;
            textures[gid] = (surf, textureLru.AddLast(gid));
            textureBytes += surf?.Bytes ?? 0;
            while (textureBytes > TextureBudget && textureLru.Count > 1)
            {
                uint victim = textureLru.First!.Value;
                textureLru.RemoveFirst();
                textures.Remove(victim, out var v);
                textureBytes -= v.S?.Bytes ?? 0;
            }
        }
        return surf;
    }

    /// <summary>Render a sequence's rest pose. Falls back to seq 0 / any drawable seq if the requested one is track-only.</summary>
    public SpriteImage? Render(string animeName, int seq)
    {
        var a = GetAnime(animeName);
        if (a == null) return null;
        var order = new List<int> { seq, 0 };
        order.AddRange(a.Seqs.Keys.OrderBy(k => k));
        foreach (var s in order.Distinct())
        {
            var r = RenderSeq(a, s);
            if (r != null) return r;
        }
        return null;
    }

    const float MaxRender = 4096;

    SpriteImage? RenderSeq(Anime a, int seq)
    {
        var list = a.DrawList(seq);
        if (list.Count == 0) return null;
        float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
        foreach (var (s, m) in list)
        {
            var pts = new[] { new PointF(0, 0), new PointF(s.Src.Width, 0), new PointF(0, s.Src.Height), new PointF(s.Src.Width, s.Src.Height) };
            m.TransformPoints(pts);
            foreach (var p in pts) { x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y); }
        }
        if (x1 - x0 < 0.01f || y1 - y0 < 0.01f) return null;
        // Some backdrops span 16384 units: render those at reduced resolution instead of cropping them.
        float res = Math.Min(1f, MaxRender / Math.Max(x1 - x0, y1 - y0));
        int W = Math.Max(1, (int)Math.Ceiling((x1 - x0) * res)), H = Math.Max(1, (int)Math.Ceiling((y1 - y0) * res));
        var buf = new byte[W * H * 4];
        bool any = false;
        unsafe
        {
            fixed (byte* dst = buf)
                foreach (var (s, m) in list)
                {
                    var tex = GetTexture(s.Tex);
                    if (tex == null) continue;
                    var e = m.Elements;
                    var mm = new Matrix3x2(e[0], e[1], e[2], e[3], e[4] - x0, e[5] - y0) * Matrix3x2.CreateScale(res);
                    Raster.Draw(dst, W, H, W * 4, tex, s.Src, mm, s.Repeat, s.Colors, s.Blend, 0, H);
                    any = true;
                }
        }
        foreach (var (_, m) in list) m.Dispose();
        return any ? new SpriteImage { Surface = new Surface(W, H, buf), OriginX = -x0, OriginY = -y0, Resolution = res } : null;
    }

    readonly Dictionary<string, string> descriptions = new();

    /// <summary>Short theme label for an anime, from its first texture's file name (e.g. "forest_ground").</summary>
    public string Describe(string anime)
    {
        lock (gate) if (descriptions.TryGetValue(anime, out var d)) return d;
        string desc = "";
        var a = GetAnime(anime);
        if (a != null)
            foreach (var gid in a.TextureIds)
            {
                foreach (var (fn, b) in TexBases)
                {
                    var f = fads[fn];
                    if (gid < b || gid >= b + f.Textures.Count) continue;
                    var n = f.Textures[(int)(gid - b)].Name;
                    n = n.Contains('.') ? n[..n.LastIndexOf('.')] : n;
                    int us = n.LastIndexOf('_');
                    desc = us > 0 ? n[..us] : n;
                    break;
                }
                if (desc.Length > 0) break;
            }
        lock (gate) descriptions[anime] = desc;
        return desc;
    }

    public IEnumerable<int> SeqIds(string anime) => GetAnime(anime)?.Seqs.Keys.OrderBy(k => k) ?? Enumerable.Empty<int>();
}
