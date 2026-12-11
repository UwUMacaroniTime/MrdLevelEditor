using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace MrdLevelEditor.Formats;

/// <summary>
/// Editable anime (FAD type-2 entry, the engine's CFairyResAnm). Layouts from the dev build's DWARF:
/// FairyResHeader (0x20) then FairyAnmHeader (0x50): u64 id, u16 seqs, attrs, lays, keys, extendTexs, keyExs, useTexs,
/// particleEffects, u32 offsets of seq, attr, lay, key, keyL, extendTex, keyEx, bloomInfo, particleEffect, callback, useTex,
/// u32[3] pad. Sections follow back to back in that order (seq at 0x70), offsets from the blob start.
/// FairyAnmSeqInfo (0x10): seqNo, attrKeys, attrKeyOffset, rootLayerOffset, frames, rqLayers, int pd. Sorted by seqNo
/// (the game binary-searches them).
/// FairyAnmAttrKey (0x10): i32 frame, i32 attr (1 loop start, 2 loop end, 4 pause, 8 stop, 16 loop skip-end), u16 loopCnt, u16 loopId, pad.
/// FairyAnmLayerInfo (0x20): u64 layerId (8-char name), i16 child, i16 next, i16 keys, i16 keysL, u32 keyOffset, u32 keyLOffset, pad.
/// FairyAnmKey (0xa0): see <see cref="Key"/>. FairyAnmKeyDivVertex (0x530): the mesh of one key.
/// <para>
/// Everything the shipped animes hold can be derived from the tree, so it is rebuilt on save:
/// a seq's attributes and layers are contiguous and in seq order, a layer's keys are contiguous and in layer order
/// (a layer without keys points at the running key count), each mesh belongs to exactly one key and they are stored in
/// key order, callback strings are NUL-terminated in key order, and useTex lists every resource ID the keys use, in
/// order of first use. The only thing not derivable is the order of a seq's layers in the table, which is kept as
/// <see cref="Seq.Layers"/>. All 126 shipped animes (anime.fad, resident.fad) rebuild byte for byte.
/// </para>
/// Animes with sections no shipped named anime uses (keyL, extendTex, bloom, particle effects) are not editable.
/// </summary>
public sealed class FairyAnime
{
    public const int HeaderEnd = 0x70, SeqSize = 0x10, AttrSize = 0x10, LayerSize = 0x20, KeySize = 0xa0, MeshSize = 0x530;

    /// <summary>The 0x20-byte resource header: name, size and type are rewritten on save, the rest is kept.</summary>
    public byte[] ResHeader { get; private set; } = new byte[0x20];
    public string Name { get; set; } = "";
    public List<Seq> Seqs { get; } = new();

    public sealed class Seq
    {
        public int No;
        public int Frames;
        /// <summary>As stored. Usually the seq's layer count, sometimes 0 or larger; kept unless layers are added.</summary>
        public int RqLayers;
        public int Pd;
        public List<Attr> Attrs { get; } = new();
        /// <summary>The seq's layers in table order (every layer of the tree exactly once).</summary>
        public List<Layer> Layers { get; } = new();
        /// <summary>Top-level layers, first to last (the game draws later siblings behind).</summary>
        public List<Layer> Roots { get; } = new();

        public IEnumerable<Layer> Walk()
        {
            var st = new Stack<Layer>();
            for (int i = Roots.Count - 1; i >= 0; i--) st.Push(Roots[i]);
            while (st.Count > 0)
            {
                var l = st.Pop();
                yield return l;
                for (int i = l.Children.Count - 1; i >= 0; i--) st.Push(l.Children[i]);
            }
        }

        public List<Layer> SiblingsOf(Layer l) => l.Parent?.Children ?? Roots;

        public int LastKeyFrame => Layers.SelectMany(l => l.Keys).Select(k => (int)k.Frame).DefaultIfEmpty(0).Max();

        public override string ToString() => $"seq {No}";
    }

    public sealed class Attr
    {
        public int Frame, Type, LoopCount, LoopId, Pd;
        public Attr Clone() => (Attr)MemberwiseClone();
    }

    public sealed class Layer
    {
        public string Name = "";
        public Layer? Parent;
        public List<Layer> Children { get; } = new();
        public List<Key> Keys { get; } = new();
        public override string ToString() => Name.Length > 0 ? Name : "(layer)";

        public bool IsAncestorOf(Layer l)
        {
            for (var p = l.Parent; p != null; p = p.Parent) if (p == this) return true;
            return false;
        }
    }

    /// <summary>One FairyAnmKey. The raw bytes are kept so fields the editor does not show survive.</summary>
    public sealed class Key
    {
        public readonly byte[] Raw;
        public byte[]? Mesh;            // FairyAnmKeyDivVertex, 0x530 bytes
        public string? Callback;        // "kind,argument" text the game hands to the script, e.g. "10,boss_cat_eye"

        public Key(byte[] raw) { if (raw.Length != KeySize) throw new ArgumentException("bad key size"); Raw = raw; }
        public Key Clone() => new((byte[])Raw.Clone()) { Mesh = (byte[]?)Mesh?.Clone(), Callback = Callback };

        // ---- the mesh (FairyAnmKeyDivVertex): 41 x { x, y, u, v, r, g, b, a } floats, then columns, rows

        public const int MaxMeshPoints = 41;
        public int MeshCols => Mesh == null ? 0 : BinaryPrimitives.ReadInt32LittleEndian(Mesh.AsSpan(0x520));
        public int MeshRows => Mesh == null ? 0 : BinaryPrimitives.ReadInt32LittleEndian(Mesh.AsSpan(0x524));
        /// <summary>Points in use: the grid corners row by row, then one centre per cell (0 = no usable mesh).</summary>
        public int MeshPoints => MeshPointCount(MeshCols, MeshRows);
        public static int MeshPointCount(int cols, int rows) =>
            cols is > 0 and <= 40 && rows is > 0 and <= 40 && (cols + 1) * (rows + 1) + cols * rows is var n && n <= MaxMeshPoints ? n : 0;

        float MF(int o) => BinaryPrimitives.ReadSingleLittleEndian(Mesh!.AsSpan(o));
        void MF(int o, float v) => BinaryPrimitives.WriteSingleLittleEndian(Mesh!.AsSpan(o), v);
        /// <summary>How far the point is moved from its place on the grid.</summary>
        public Vector2 MeshOffset(int i) => new(MF(i * 32), MF(i * 32 + 4));
        public void SetMeshOffset(int i, Vector2 v) { MF(i * 32, v.X); MF(i * 32 + 4, v.Y); }
        /// <summary>How far the texture read at the point is moved (texture pixels).</summary>
        public Vector2 MeshUv(int i) => new(MF(i * 32 + 8), MF(i * 32 + 12));
        public void SetMeshUv(int i, Vector2 v) { MF(i * 32 + 8, v.X); MF(i * 32 + 12, v.Y); }
        public Vector4 MeshColor(int i) => new(MF(i * 32 + 16), MF(i * 32 + 20), MF(i * 32 + 24), MF(i * 32 + 28));
        public void SetMeshColor(int i, Vector4 c) { MF(i * 32 + 16, c.X); MF(i * 32 + 20, c.Y); MF(i * 32 + 24, c.Z); MF(i * 32 + 28, c.W); }

        /// <summary>A flat mesh: every point in its place, white.</summary>
        public static byte[] NewMesh(int cols, int rows)
        {
            if (MeshPointCount(cols, rows) == 0) throw new ArgumentException($"A mesh has at most {MaxMeshPoints} points: (columns+1)(rows+1) + columns*rows.");
            var m = new byte[MeshSize];
            for (int i = 0; i < MaxMeshPoints; i++)
                for (int c = 0; c < 4; c++) BinaryPrimitives.WriteSingleLittleEndian(m.AsSpan(i * 32 + 16 + c * 4), 1f);
            BinaryPrimitives.WriteInt32LittleEndian(m.AsSpan(0x520), cols);
            BinaryPrimitives.WriteInt32LittleEndian(m.AsSpan(0x524), rows);
            return m;
        }

        /// <summary>A visible, untextured, unit key at frame 0.</summary>
        public static Key Blank()
        {
            // the most common values among the shipped keys
            var k = new Key(new byte[KeySize]) { ResId = -1, ScaleX = 1, ScaleY = 1, Influence = 1, Lerp = 0, Blend = 0, LerpLevel = 0 };
            for (int i = 0; i < 4; i++) k.SetColor(i, Vector4.One);
            k.ExVtx = -1; k.ExtendTex = -1; k.CallbackOfs = -1;
            return k;
        }

        int I(int o) => BinaryPrimitives.ReadInt32LittleEndian(Raw.AsSpan(o));
        void I(int o, int v) => BinaryPrimitives.WriteInt32LittleEndian(Raw.AsSpan(o), v);
        short S(int o) => BinaryPrimitives.ReadInt16LittleEndian(Raw.AsSpan(o));
        void S(int o, short v) => BinaryPrimitives.WriteInt16LittleEndian(Raw.AsSpan(o), v);
        float F(int o) => BinaryPrimitives.ReadSingleLittleEndian(Raw.AsSpan(o));
        void F(int o, float v) => BinaryPrimitives.WriteSingleLittleEndian(Raw.AsSpan(o), v);

        /// <summary>Resource drawn: an entry index (another anime, a group) or a texture ID; -1 = none (pure transform).</summary>
        public int ResId { get => I(0x00); set => I(0x00, value); }
        public uint Frame { get => (uint)I(0x04); set => I(0x04, (int)value); }
        public int Pltt { get => I(0x08); set => I(0x08, value); }
        public short Opts { get => S(0x0c); set => S(0x0c, value); }
        public bool FlipX { get => (Opts & 1) != 0; set => Opts = (short)(value ? Opts | 1 : Opts & ~1); }
        public bool FlipY { get => (Opts & 2) != 0; set => Opts = (short)(value ? Opts | 2 : Opts & ~2); }
        public short Prio { get => S(0x0e); set => S(0x0e, value); }
        public float U { get => F(0x10); set => F(0x10, value); }
        public float V { get => F(0x14); set => F(0x14, value); }
        public float W { get => F(0x18); set => F(0x18, value); }
        public float H { get => F(0x1c); set => F(0x1c, value); }
        public float CenterX { get => F(0x20); set => F(0x20, value); }
        public float CenterY { get => F(0x24); set => F(0x24, value); }
        public float PosX { get => F(0x28); set => F(0x28, value); }
        public float PosY { get => F(0x2c); set => F(0x2c, value); }
        public float ScaleX { get => F(0x30); set => F(0x30, value); }
        public float ScaleY { get => F(0x34); set => F(0x34, value); }
        public float RotZ { get => F(0x38); set => F(0x38, value); }
        public float Influence { get => F(0x3c); set => F(0x3c, value); }
        public Vector4 Color(int i) => new(F(0x40 + i * 16), F(0x44 + i * 16), F(0x48 + i * 16), F(0x4c + i * 16));
        public void SetColor(int i, Vector4 c) { F(0x40 + i * 16, c.X); F(0x44 + i * 16, c.Y); F(0x48 + i * 16, c.Z); F(0x4c + i * 16, c.W); }
        public byte Lerp { get => Raw[0x80]; set => Raw[0x80] = value; }
        public byte TexFilter { get => Raw[0x81]; set => Raw[0x81] = value; }
        public ushort LerpLevel { get => BinaryPrimitives.ReadUInt16LittleEndian(Raw.AsSpan(0x82)); set => BinaryPrimitives.WriteUInt16LittleEndian(Raw.AsSpan(0x82), value); }
        public byte Blend { get => Raw[0x84]; set => Raw[0x84] = value; }
        public byte Judge { get => Raw[0x85]; set => Raw[0x85] = value; }
        public byte JudgeKind { get => Raw[0x86]; set => Raw[0x86] = value; }
        public byte ParentArgbNg { get => Raw[0x87]; set => Raw[0x87] = value; }
        public byte TexLerpNg { get => Raw[0x88]; set => Raw[0x88] = value; }
        public byte MaskUse { get => Raw[0x89]; set => Raw[0x89] = value; }
        public byte MaskSet { get => Raw[0x8a]; set => Raw[0x8a] = value; }
        public byte MaskVal { get => Raw[0x8b]; set => Raw[0x8b] = value; }
        public byte TexWrap { get => Raw[0x8d]; set => Raw[0x8d] = value; }
        public byte ImageEffectType { get => Raw[0x8e]; set => Raw[0x8e] = value; }
        public byte ImageEffectTiming { get => Raw[0x8f]; set => Raw[0x8f] = value; }
        internal int ExVtx { get => I(0x90); set => I(0x90, value); }
        internal int ExtendTex { get => I(0x94); set => I(0x94, value); }
        internal int CallbackOfs { get => I(0x98); set => I(0x98, value); }
    }

    // ------------------------------------------------------------------ parse

    static readonly string[] SectionNames = { "seq", "attr", "lay", "key", "keyL", "extendTex", "keyEx", "bloomInfo", "particleEffect", "callback", "useTex" };

    /// <summary>Why this blob cannot be edited, or null if it can.</summary>
    public static string? Unsupported(byte[] b)
    {
        if (b.Length < HeaderEnd) return "too short";
        if (BitConverter.ToInt32(b, 0x0c) != 2) return "not an anime";
        int extTex = BitConverter.ToUInt16(b, 0x30), pfx = BitConverter.ToUInt16(b, 0x36);
        if (extTex != 0) return "uses extended textures";
        if (pfx != 0) return "has particle effects of its own";
        foreach (int i in new[] { 4, 5, 7, 8 })
            if (BitConverter.ToUInt32(b, 0x38 + i * 4) != 0) return $"has a {SectionNames[i]} section";
        return null;
    }

    public static FairyAnime Parse(byte[] b)
    {
        if (Unsupported(b) is { } why) throw new NotSupportedException($"This anime cannot be edited: it {why}.");
        var a = new FairyAnime { ResHeader = b[..0x20], Name = NameOf(b, 0x20) };
        int U16(int o) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o));
        int I32(int o) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(o));
        int nseq = U16(0x28), nattr = U16(0x2a), nlay = U16(0x2c), nkey = U16(0x2e), nex = U16(0x32);
        int oSeq = I32(0x38), oAttr = I32(0x3c), oLay = I32(0x40), oKey = I32(0x44), oEx = I32(0x50), oCb = I32(0x5c), oUse = I32(0x60);
        void Check(int off, int n, int size, string what)
        {
            if (n > 0 && (off < HeaderEnd || (long)off + (long)n * size > b.Length)) throw new InvalidDataException($"{what} table out of range");
        }
        Check(oSeq, nseq, SeqSize, "seq"); Check(oAttr, nattr, AttrSize, "attr"); Check(oLay, nlay, LayerSize, "layer");
        Check(oKey, nkey, KeySize, "key"); Check(oEx, nex, MeshSize, "mesh");

        var keys = new Key[nkey];
        for (int i = 0; i < nkey; i++)
        {
            var k = keys[i] = new Key(b.AsSpan(oKey + i * KeySize, KeySize).ToArray());
            if (k.ExVtx >= 0)
            {
                if (k.ExVtx >= nex) throw new InvalidDataException("mesh index out of range");
                k.Mesh = b.AsSpan(oEx + k.ExVtx * MeshSize, MeshSize).ToArray();
            }
            if (k.CallbackOfs >= 0 && oCb > 0)
            {
                int s = oCb + k.CallbackOfs, z = Array.IndexOf(b, (byte)0, s);
                k.Callback = Encoding.Latin1.GetString(b, s, (z < 0 ? b.Length : z) - s);
            }
        }
        var layers = new Layer[nlay];
        var raw = new (int Child, int Next, int Keys, int First)[nlay];
        for (int i = 0; i < nlay; i++)
        {
            int o = oLay + i * LayerSize;
            layers[i] = new Layer { Name = NameOf(b, o) };
            raw[i] = (BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(o + 8)), BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(o + 10)),
                      BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(o + 12)), I32(o + 16));
            if (raw[i].Keys < 0 || raw[i].First < 0 || raw[i].First + raw[i].Keys > nkey) throw new InvalidDataException("layer keys out of range");
            layers[i].Keys.AddRange(keys.AsSpan(raw[i].First, raw[i].Keys).ToArray());
        }
        var owner = new Seq?[nlay];
        for (int s = 0; s < nseq; s++)
        {
            int o = oSeq + s * SeqSize;
            var q = new Seq { No = U16(o), Frames = U16(o + 8), RqLayers = U16(o + 10), Pd = I32(o + 12) };
            int na = U16(o + 2), fa = U16(o + 4), root = U16(o + 6);
            if (fa + na > nattr) throw new InvalidDataException("seq attributes out of range");
            for (int i = 0; i < na; i++)
            {
                int ao = oAttr + (fa + i) * AttrSize;
                q.Attrs.Add(new Attr { Frame = I32(ao), Type = I32(ao + 4), LoopCount = U16(ao + 8), LoopId = U16(ao + 10), Pd = I32(ao + 12) });
            }
            // the layer tree: siblings by 'next', children by 'child'
            void Collect(int first, Layer? parent, List<Layer> into, int depth)
            {
                if (depth > 512) throw new InvalidDataException("layer tree too deep");
                for (int i = first; i >= 0; i = raw[i].Next)
                {
                    if (i >= nlay) throw new InvalidDataException("layer index out of range");
                    if (owner[i] != null) throw new NotSupportedException("A layer is shared between sequences; this anime cannot be edited.");
                    owner[i] = q;
                    var l = layers[i];
                    l.Parent = parent;
                    into.Add(l);
                    Collect(raw[i].Child, l, l.Children, depth + 1);
                }
            }
            if (nlay > 0) Collect(root, null, q.Roots, 0);
            a.Seqs.Add(q);
        }
        for (int i = 0; i < nlay; i++) owner[i]?.Layers.Add(layers[i]);      // table order
        return a;
    }

    static string NameOf(byte[] b, int o)
    {
        int z = Array.IndexOf(b, (byte)0, o, 8);
        return Encoding.Latin1.GetString(b, o, (z < 0 ? o + 8 : z) - o);
    }

    // ------------------------------------------------------------------ write

    /// <summary>The blob, as the game reads it.</summary>
    public byte[] Build()
    {
        var seqs = Seqs.OrderBy(s => s.No).ToList();
        if (seqs.Select(s => s.No).Distinct().Count() != seqs.Count) throw new InvalidOperationException("Two sequences have the same number.");
        foreach (var s in seqs)
        {
            if (s.No is < 0 or > ushort.MaxValue) throw new InvalidOperationException($"seq {s.No}: number out of range");
            if (s.Frames is < 0 or > ushort.MaxValue) throw new InvalidOperationException($"seq {s.No}: length out of range");
            // every layer of the tree is in Layers and nothing else is
            var tree = s.Walk().ToList();
            if (tree.Count != s.Layers.Count || tree.Except(s.Layers).Any()) throw new InvalidOperationException($"seq {s.No}: layer list out of step with the tree");
        }
        var layers = seqs.SelectMany(s => s.Layers).ToList();
        var keys = layers.SelectMany(l => l.Keys).ToList();
        int nattr = seqs.Sum(s => s.Attrs.Count);
        if (layers.Count > short.MaxValue || keys.Count > ushort.MaxValue || nattr > ushort.MaxValue || seqs.Count > ushort.MaxValue)
            throw new InvalidOperationException("Too many layers, keys or attributes for the format.");
        foreach (var l in layers) if (l.Keys.Count > short.MaxValue) throw new InvalidOperationException($"layer {l.Name}: too many keys");

        var meshes = keys.Where(k => k.Mesh != null).Select(k => k.Mesh!).ToList();
        var cb = new MemoryStream();
        var cbOfs = new Dictionary<Key, int>();
        foreach (var k in keys)
            if (k.Callback != null) { cbOfs[k] = (int)cb.Length; var t = Encoding.Latin1.GetBytes(k.Callback); cb.Write(t); cb.WriteByte(0); }
        var use = new List<uint>();
        var useSet = new HashSet<uint>();
        foreach (var k in keys) if (k.ResId != -1 && useSet.Add((uint)k.ResId)) use.Add((uint)k.ResId);

        int oSeq = HeaderEnd, oAttr = oSeq + seqs.Count * SeqSize, oLay = oAttr + nattr * AttrSize, oKey = oLay + layers.Count * LayerSize;
        int oEx = oKey + keys.Count * KeySize, oCb = oEx + meshes.Count * MeshSize, oUse = oCb + (int)cb.Length;
        int size = oUse + use.Count * 4;
        var b = new byte[size];
        var w = b.AsSpan();
        ResHeader.AsSpan(0, 0x20).CopyTo(w);
        WriteName(b, 0, Name);
        BinaryPrimitives.WriteInt32LittleEndian(w[0x08..], size);
        BinaryPrimitives.WriteInt32LittleEndian(w[0x0c..], 2);
        WriteName(b, 0x20, Name);
        void U16(int o, int v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), (ushort)v);
        void I32(int o, int v) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(o), v);
        U16(0x28, seqs.Count); U16(0x2a, nattr); U16(0x2c, layers.Count); U16(0x2e, keys.Count);
        U16(0x30, 0); U16(0x32, meshes.Count); U16(0x34, use.Count); U16(0x36, 0);
        I32(0x38, seqs.Count > 0 ? oSeq : 0); I32(0x3c, nattr > 0 ? oAttr : 0); I32(0x40, layers.Count > 0 ? oLay : 0);
        I32(0x44, keys.Count > 0 ? oKey : 0); I32(0x50, meshes.Count > 0 ? oEx : 0);
        I32(0x5c, cb.Length > 0 ? oCb : 0); I32(0x60, use.Count > 0 ? oUse : 0);

        var layerIndex = new Dictionary<Layer, int>();
        for (int i = 0; i < layers.Count; i++) layerIndex[layers[i]] = i;
        // each layer's next sibling (looked up once: searching sibling lists per layer is slow in big animes)
        var nextSibling = new Dictionary<Layer, Layer>();
        void Siblings(List<Layer> list) { for (int i = 0; i + 1 < list.Count; i++) nextSibling[list[i]] = list[i + 1]; }
        foreach (var s in seqs) Siblings(s.Roots);
        foreach (var l in layers) Siblings(l.Children);
        int attrAt = 0, layAt = 0;
        for (int si = 0; si < seqs.Count; si++)
        {
            var s = seqs[si];
            int o = oSeq + si * SeqSize;
            U16(o, s.No); U16(o + 2, s.Attrs.Count); U16(o + 4, attrAt);
            U16(o + 6, s.Roots.Count > 0 ? layerIndex[s.Roots[0]] : layAt);
            U16(o + 8, s.Frames); U16(o + 10, s.RqLayers); I32(o + 12, s.Pd);
            foreach (var at in s.Attrs)
            {
                int ao = oAttr + attrAt++ * AttrSize;
                I32(ao, at.Frame); I32(ao + 4, at.Type); U16(ao + 8, at.LoopCount); U16(ao + 10, at.LoopId); I32(ao + 12, at.Pd);
            }
            layAt += s.Layers.Count;
        }
        int keyAt = 0, meshAt = 0;
        for (int li = 0; li < layers.Count; li++)
        {
            var l = layers[li];
            int o = oLay + li * LayerSize;
            WriteName(b, o, l.Name);
            BinaryPrimitives.WriteInt16LittleEndian(w[(o + 8)..], (short)(l.Children.Count > 0 ? layerIndex[l.Children[0]] : -1));
            BinaryPrimitives.WriteInt16LittleEndian(w[(o + 10)..], (short)(nextSibling.TryGetValue(l, out var next) ? layerIndex[next] : -1));
            BinaryPrimitives.WriteInt16LittleEndian(w[(o + 12)..], (short)l.Keys.Count);
            I32(o + 16, keyAt);
            foreach (var k in l.Keys)
            {
                int ko = oKey + keyAt++ * KeySize;
                k.Raw.CopyTo(w[ko..]);
                BinaryPrimitives.WriteInt32LittleEndian(w[(ko + 0x90)..], k.Mesh != null ? meshAt : -1);
                BinaryPrimitives.WriteInt32LittleEndian(w[(ko + 0x94)..], -1);
                BinaryPrimitives.WriteInt32LittleEndian(w[(ko + 0x98)..], cbOfs.TryGetValue(k, out var c) ? c : -1);
                if (k.Mesh != null)
                {
                    if (k.Mesh.Length != MeshSize) throw new InvalidOperationException("bad mesh size");
                    k.Mesh.CopyTo(w[(oEx + meshAt++ * MeshSize)..]);
                }
            }
        }
        cb.ToArray().CopyTo(w[oCb..]);
        for (int i = 0; i < use.Count; i++) BinaryPrimitives.WriteUInt32LittleEndian(w[(oUse + i * 4)..], use[i]);
        return b;
    }

    static void WriteName(byte[] b, int o, string name)
    {
        var n = Encoding.Latin1.GetBytes(name);
        if (n.Length > 8) throw new InvalidOperationException($"\"{name}\" is longer than 8 characters");
        Array.Clear(b, o, 8);
        n.CopyTo(b, o);
    }

    public static bool ValidName(string n) => n.Length is > 0 and <= 8 && n.All(c => c is >= '!' and <= '~');

    /// <summary>Change every key's resource ID through <paramref name="map"/> (e.g. textures renumbered by an added entry).</summary>
    public void RemapResources(Func<int, int> map)
    {
        foreach (var k in Seqs.SelectMany(s => s.Layers).SelectMany(l => l.Keys))
            if (k.ResId != -1) k.ResId = map(k.ResId);
    }

    // ------------------------------------------------------------------ editing helpers

    public static Seq CloneSeq(Seq s, int newNo)
    {
        var map = new Dictionary<Layer, Layer>();
        Layer Copy(Layer l, Layer? parent)
        {
            var c = new Layer { Name = l.Name, Parent = parent };
            map[l] = c;
            c.Keys.AddRange(l.Keys.Select(k => k.Clone()));
            foreach (var ch in l.Children) c.Children.Add(Copy(ch, c));
            return c;
        }
        var n = new Seq { No = newNo, Frames = s.Frames, RqLayers = s.RqLayers, Pd = s.Pd };
        n.Attrs.AddRange(s.Attrs.Select(a => a.Clone()));
        foreach (var r in s.Roots) n.Roots.Add(Copy(r, null));
        n.Layers.AddRange(s.Layers.Select(l => map[l]));
        return n;
    }

    public FairyAnime Clone() => Parse(Build());

    /// <summary>A copy under another name (the resource header, including the fields the editor does not understand, comes along).</summary>
    public FairyAnime CloneAs(string name)
    {
        var c = Clone();
        c.Name = name;
        return c;
    }

    /// <summary>An anime with one empty, still sequence.</summary>
    public static FairyAnime CreateEmpty(string name, byte[] resHeaderTemplate)
    {
        var a = new FairyAnime { ResHeader = (byte[])resHeaderTemplate.Clone(), Name = name };
        var s = new Seq { No = 0, Frames = 0, RqLayers = 1 };
        s.Attrs.Add(new Attr { Frame = 0, Type = 8 });
        var l = new Layer { Name = "root" };
        s.Roots.Add(l); s.Layers.Add(l);
        a.Seqs.Add(s);
        return a;
    }
}
