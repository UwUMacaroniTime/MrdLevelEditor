using System.Buffers.Binary;
using System.Text;

namespace MrdLevelEditor.Formats;

/// <summary>
/// One 3441-byte stage record ("gimmick"). Field layout documented in tools/stage_dump.py.
/// The raw bytes are kept and patched in place so unknown/padding bytes survive a round trip.
/// </summary>
public sealed class StageRecord
{
    public const int Size = 3441;
    public const int ScriptBase = 0xB1, ScriptSize = 0x440, ScriptCount = 3, ArgCount = 20;

    public byte[] Data { get; }
    public StageRecord(byte[] data) { if (data.Length != Size) throw new ArgumentException("bad record size"); Data = data; }
    public StageRecord Clone() => new((byte[])Data.Clone());

    int I32(int o) => BinaryPrimitives.ReadInt32LittleEndian(Data.AsSpan(o));
    void I32(int o, int v) => BinaryPrimitives.WriteInt32LittleEndian(Data.AsSpan(o), v);
    uint U32(int o) => BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(o));
    void U32(int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(Data.AsSpan(o), v);
    ushort U16(int o) => BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(o));
    void U16(int o, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(Data.AsSpan(o), v);

    string Str(int o, int n) { int z = Array.IndexOf(Data, (byte)0, o, n); return Encoding.Latin1.GetString(Data, o, (z < 0 ? o + n : z) - o); }
    void Str(int o, int n, string v)
    {
        var b = Encoding.Latin1.GetBytes(v ?? "");
        if (b.Length >= n) throw new ArgumentException($"text too long (max {n - 1} chars)");
        Array.Clear(Data, o, n);
        Buffer.BlockCopy(b, 0, Data, o, b.Length);
    }

    public uint Id { get => U32(0x00); set => U32(0x00, value); }
    public uint Stage { get => U32(0x04); set => U32(0x04, value); }
    public string AnimeName { get => Str(0x08, 16); set => Str(0x08, 16, value); }
    public int Seq { get => I32(0x18); set => I32(0x18, value); }
    public int Kind { get => I32(0x1C); set => I32(0x1C, value); }
    public int Class { get => I32(0x20); set => I32(0x20, value); }
    public int Flat { get => I32(0x24); set => I32(0x24, value); }
    public int Layer { get => I32(0x28); set => I32(0x28, value); }
    public int HitKind { get => I32(0x2C); set => I32(0x2C, value); }
    public int X { get => I32(0x30); set => I32(0x30, value); }
    public int Y { get => I32(0x34); set => I32(0x34, value); }
    public (int X, int Y) Corner(int i) => (I32(0x38 + i * 8), I32(0x3C + i * 8));
    public void SetCorner(int i, int x, int y) { I32(0x38 + i * 8, x); I32(0x3C + i * 8, y); }
    public bool HasQuad => Enumerable.Range(0, 4).Any(i => Corner(i) != (0, 0));
    public int ZOffset { get => I32(0x58); set => I32(0x58, value); }
    public int StartFrame { get => I32(0x5C); set => I32(0x5C, value); }
    public int AnimSpeed { get => I32(0x60); set => I32(0x60, value); }
    public int ScaleX { get => I32(0x64); set => I32(0x64, value); }
    public int ScaleY { get => I32(0x68); set => I32(0x68, value); }
    public bool Rotatable { get => Data[0x6C] != 0; set => Data[0x6C] = (byte)(value ? 1 : 0); }
    public int Rotation { get => I32(0x6D); set => I32(0x6D, value); }
    public int Unk71 { get => I32(0x71); set => I32(0x71, value); }
    public int Unk75 { get => I32(0x75); set => I32(0x75, value); }
    public int BodyType { get => I32(0x79); set => I32(0x79, value); }
    public int Density { get => I32(0x7D); set => I32(0x7D, value); }
    public int Unk81 { get => I32(0x81); set => I32(0x81, value); }
    public int Restitution { get => I32(0x85); set => I32(0x85, value); }
    public bool SpawnOnLoad { get => Data[0x89] != 0; set => Data[0x89] = (byte)(value ? 1 : 0); }
    public bool Visible { get => Data[0x8A] != 0; set => Data[0x8A] = (byte)(value ? 1 : 0); }
    public int Rhythm { get => I32(0x8B); set => I32(0x8B, value); }
    public bool Damageable { get => Data[0x8F] != 0; set => Data[0x8F] = (byte)(value ? 1 : 0); }
    public int Hp { get => I32(0x90); set => I32(0x90, value); }
    public int Unk94 { get => I32(0x94); set => I32(0x94, value); }
    public int Unk98 { get => I32(0x98); set => I32(0x98, value); }
    public byte ColorB { get => Data[0x9C]; set => Data[0x9C] = value; }
    public byte ColorG { get => Data[0x9D]; set => Data[0x9D] = value; }
    public byte ColorR { get => Data[0x9E]; set => Data[0x9E] = value; }
    public byte ColorA { get => Data[0x9F]; set => Data[0x9F] = value; }
    public int Shadow { get => I32(0xA0); set => I32(0xA0, value); }
    public uint AnchorId { get => U32(0xA4); set => U32(0xA4, value); }
    public bool AlwaysUpdate { get => Data[0xA8] != 0; set => Data[0xA8] = (byte)(value ? 1 : 0); }
    public ushort CollCategory { get => U16(0xA9); set => U16(0xA9, value); }
    public ushort UnkAB { get => U16(0xAB); set => U16(0xAB, value); }
    public ushort CollMask { get => U16(0xAD); set => U16(0xAD, value); }

    // ---- script slots
    int SlotBase(int s) => ScriptBase + s * ScriptSize;
    public string ScriptName(int s) => Str(SlotBase(s), 0x80);
    public void SetScriptName(int s, string v) => Str(SlotBase(s), 0x80, v);
    public (string Name, double Value) Arg(int s, int a)
    {
        int o = SlotBase(s) + 0x80 + a * 0x30;
        return (Str(o, 0x28), BinaryPrimitives.ReadDoubleLittleEndian(Data.AsSpan(o + 0x28)));
    }
    public void SetArg(int s, int a, string name, double value)
    {
        int o = SlotBase(s) + 0x80 + a * 0x30;
        Str(o, 0x28, name);
        BinaryPrimitives.WriteDoubleLittleEndian(Data.AsSpan(o + 0x28), string.IsNullOrEmpty(name) ? 0 : value);
    }
    public IEnumerable<string> ScriptNames() =>
        Enumerable.Range(0, ScriptCount).Select(ScriptName).Where(n => n.Length > 0);

    public string Label
    {
        get
        {
            var scripts = string.Join(",", ScriptNames());
            var a = AnimeName.Length > 0 ? $"{AnimeName}:{Seq}" : KindName(Kind);
            return scripts.Length > 0 ? $"{a} [{scripts}]" : a;
        }
    }

    /// <summary>0x2C: how the original level editor defined the hit shape. The game never reads it.</summary>
    public static readonly string[] HitKindNames = { "No shape", "Rect area", "Quad area", "Anime shape" };
    public static string HitKindName(int k) => k >= 0 && k < HitKindNames.Length ? HitKindNames[k] : $"Hit kind {k}";

    public static string KindName(int k) => k switch
    {
        0 => "special", 1 => "actor", 2 => "area", 6 => "tile", 7 => "region", _ => $"kind{k}"
    };

    /// <summary>A blank, sensible record template.</summary>
    public static StageRecord NewBlank(uint id, uint stage)
    {
        var r = new StageRecord(new byte[Size])
        {
            Id = id, Stage = stage, Kind = 2, HitKind = 1, Layer = 5, AnimSpeed = 100, ScaleX = 100, ScaleY = 100,
            Unk81 = 100, SpawnOnLoad = true, Visible = true, ColorR = 255, ColorG = 255, ColorB = 255, ColorA = 255,
            CollCategory = 0x0004, CollMask = 0xFFFF,
        };
        r.SetCorner(0, 0, 0); r.SetCorner(1, 0, 256); r.SetCorner(2, 256, 0); r.SetCorner(3, 256, 256);
        return r;
    }
}

/// <summary>A whole stage file. On disk (.dat): u32 3441, u32 count, YKCMP blob. Decompressed (.dec): records only.</summary>
public sealed class StageFile
{
    public List<StageRecord> Records { get; } = new();
    public string? Path { get; set; }

    public static StageFile Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        byte[] raw;
        if (bytes.Length > 16 && Encoding.ASCII.GetString(bytes, 8, 8) == "YKCMP_V1")
        {
            int recSize = BitConverter.ToInt32(bytes, 0);
            if (recSize != StageRecord.Size) throw new InvalidDataException($"unexpected record size {recSize}");
            raw = Ykcmp.Decompress(bytes, 8);
        }
        else raw = bytes;
        if (raw.Length % StageRecord.Size != 0)
            throw new InvalidDataException($"{path}: size {raw.Length} is not a multiple of {StageRecord.Size}");
        var sf = new StageFile { Path = path };
        for (int o = 0; o < raw.Length; o += StageRecord.Size)
            sf.Records.Add(new StageRecord(raw.AsSpan(o, StageRecord.Size).ToArray()));
        return sf;
    }

    public byte[] Raw()
    {
        var raw = new byte[Records.Count * StageRecord.Size];
        for (int i = 0; i < Records.Count; i++) Buffer.BlockCopy(Records[i].Data, 0, raw, i * StageRecord.Size, StageRecord.Size);
        return raw;
    }

    /// <summary>Save as .dec (raw) or game-ready .dat (header + YKCMP) depending on extension.</summary>
    public void Save(string path, int compressionLevel = 1)
    {
        var raw = Raw();
        byte[] outBytes;
        if (path.EndsWith(".dec", StringComparison.OrdinalIgnoreCase)) outBytes = raw;
        else
        {
            var blob = Ykcmp.Compress(raw, compressionLevel);
            outBytes = new byte[8 + blob.Length];
            BitConverter.TryWriteBytes(outBytes.AsSpan(0), StageRecord.Size);
            BitConverter.TryWriteBytes(outBytes.AsSpan(4), Records.Count);
            Buffer.BlockCopy(blob, 0, outBytes, 8, blob.Length);
        }
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, outBytes);
        if (File.Exists(path)) File.Replace(tmp, path, null);
        else File.Move(tmp, path);
        Path = path;
    }

    public uint StageNumber => Records.Count > 0 ? Records[0].Stage : 0;

    public uint NextFreeId(uint start = 100000)
    {
        var used = Records.Select(r => r.Id).ToHashSet();
        uint id = Math.Max(start, used.Count > 0 ? used.Max() + 10 : start);
        while (used.Contains(id)) id += 10;
        return id;
    }
}
