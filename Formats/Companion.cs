using System.Formats.Cbor;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MrdLevelEditor.Formats;

/// <summary>A named set of objects. Groups can sit inside other groups. Exists only in the editor.</summary>
public sealed class ObjectGroup
{
    public string Name = "";
    public int Color;           // RGB
    public ObjectGroup? Parent;

    /// <summary>This group, then the ones around it.</summary>
    public IEnumerable<ObjectGroup> Chain()
    {
        int guard = 0;
        for (var g = this; g != null && guard++ < 64; g = g.Parent) yield return g;
    }
    public bool IsInside(ObjectGroup other) => Chain().Contains(other);
}

/// <summary>Names and groups of some objects, detached from any stage (clipboard, prefabs). Indexes follow the objects' order.</summary>
public sealed class MetaBlock
{
    public sealed class GroupInfo { public string Name { get; set; } = ""; public int Color { get; set; } public int Parent { get; set; } = -1; }
    public List<string?> Names { get; set; } = new();
    public List<int> Group { get; set; } = new();       // index into Groups, -1 = none
    public List<GroupInfo> Groups { get; set; } = new();
}

/// <summary>
/// What the editor knows about a stage that the stage file has no room for, stored beside it as "&lt;stage file&gt;.mrd.cbor".
/// In memory everything hangs on the record object itself, so it survives ID edits, undo and redo;
/// on disk a record is found by ID plus its position among the records sharing that ID.
/// Older editors wrote the same fields as "&lt;stage file&gt;.mrd.json": that is still read, and replaced on the next save.
/// </summary>
public sealed class Companion
{
    public const int CurrentVersion = 1;
    public static string PathFor(string stagePath) => stagePath + ".mrd.cbor";
    public static string LegacyPathFor(string stagePath) => stagePath + ".mrd.json";
    /// <summary>Whether the stage has a companion file, in either format.</summary>
    public static bool Exists(string stagePath) => File.Exists(PathFor(stagePath)) || File.Exists(LegacyPathFor(stagePath));

    sealed class ObjectEntry { public uint Id { get; set; } public int Nth { get; set; } public string? Name { get; set; } public int? Group { get; set; } }
    sealed class GroupEntry { public int Id { get; set; } public string Name { get; set; } = ""; public int Color { get; set; } public int? Parent { get; set; } }
    sealed class ViewEntry { public float X { get; set; } public float Y { get; set; } public float Zoom { get; set; } }
    sealed class FileData
    {
        public int Version { get; set; } = CurrentVersion;
        public ViewEntry? View { get; set; }
        public int? ActiveLayer { get; set; }
        public List<int>? LockedLayers { get; set; }
        public List<GroupEntry>? Groups { get; set; }
        public List<ObjectEntry>? Objects { get; set; }
        /// <summary>Fields this editor doesn't know, kept as encoded CBOR so they survive a save.</summary>
        [JsonIgnore] public Dictionary<string, byte[]>? Extra { get; set; }
        [JsonExtensionData] public Dictionary<string, JsonElement>? JsonExtra { get; set; }
    }

    static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    readonly Dictionary<StageRecord, string> names = new();
    readonly Dictionary<StageRecord, ObjectGroup> groupOf = new();
    readonly List<(ObjectEntry Entry, ObjectGroup? Group)> orphans = new();
    Dictionary<string, byte[]>? extra;
    byte[]? savedBytes;
    string? legacyPath;         // the .mrd.json this was read from, removed once the .mrd.cbor is written

    public (float X, float Y, float Zoom)? View { get; set; }
    public int ActiveLayer { get; set; } = 5;
    public bool[] Locked { get; } = new bool[16];
    /// <summary>Set when the file can't be safely written (made by a newer editor, or unreadable and stuck).</summary>
    public bool ReadOnly { get; private set; }
    public string? Warning { get; private set; }

    // ---------------------------------------------------------------- names and groups

    public string? NameOf(StageRecord r) => names.GetValueOrDefault(r);
    public void SetName(StageRecord r, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) names.Remove(r); else names[r] = name.Trim();
    }
    public string LabelOf(StageRecord r) => NameOf(r) ?? r.Label;

    public ObjectGroup? GroupOf(StageRecord r) => groupOf.GetValueOrDefault(r);
    public void SetGroup(StageRecord r, ObjectGroup? g) { if (g == null) groupOf.Remove(r); else groupOf[r] = g; }
    public bool IsIn(StageRecord r, ObjectGroup g) => GroupOf(r)?.IsInside(g) == true;
    public IEnumerable<StageRecord> Members(StageFile st, ObjectGroup g) => st.Records.Where(r => IsIn(r, g));

    /// <summary>Groups with at least one object in the stage, outer ones before the ones inside them.</summary>
    public List<ObjectGroup> LiveGroups(StageFile st)
    {
        var seen = new HashSet<ObjectGroup>();
        var list = new List<ObjectGroup>();
        foreach (var r in st.Records)
            if (GroupOf(r) is { } g)
                foreach (var x in g.Chain().Reverse())
                    if (seen.Add(x)) list.Add(x);
        return list;
    }

    static readonly int[] Palette = { 0x4FC3F7, 0xFFB74D, 0x81C784, 0xE57373, 0xBA68C8, 0xFFF176, 0x4DB6AC, 0xF06292 };
    public ObjectGroup NewGroup(StageFile st, string? name, ObjectGroup? parent)
    {
        var live = LiveGroups(st);
        int n = live.Count + 1;
        if (string.IsNullOrWhiteSpace(name)) do name = $"Group {n++}"; while (live.Any(g => g.Name == name));
        return new ObjectGroup { Name = name!, Color = Palette[live.Count % Palette.Length], Parent = parent };
    }

    /// <summary>Names and wholly included groups of these records; null if there are none.</summary>
    public MetaBlock? Export(StageFile st, IReadOnlyList<StageRecord> recs)
    {
        var set = recs.ToHashSet();
        var whole = LiveGroups(st).Where(g => Members(st, g).All(set.Contains)).ToList();
        var b = new MetaBlock();
        int Index(ObjectGroup? g) => g == null ? -1 : g.Chain().Select(x => whole.IndexOf(x)).FirstOrDefault(i => i >= 0, -1);
        foreach (var g in whole) b.Groups.Add(new() { Name = g.Name, Color = g.Color, Parent = Index(g.Parent) });
        foreach (var r in recs) { b.Names.Add(NameOf(r)); b.Group.Add(Index(GroupOf(r))); }
        return whole.Count == 0 && b.Names.All(n => n == null) ? null : b;
    }

    /// <summary>Give copies the names and new instances of the groups in a block; everything lands inside <paramref name="parent"/>.</summary>
    public void Import(MetaBlock? b, IReadOnlyList<StageRecord> copies, ObjectGroup? parent)
    {
        var made = b?.Groups.Select(g => new ObjectGroup { Name = g.Name, Color = g.Color }).ToList() ?? new();
        for (int i = 0; i < made.Count; i++)
        {
            int p = b!.Groups[i].Parent;
            made[i].Parent = p >= 0 && p < i ? made[p] : parent;        // outer groups come first, so a loop is impossible
        }
        for (int i = 0; i < copies.Count; i++)
        {
            if (b != null && i < b.Names.Count) SetName(copies[i], b.Names[i]);
            int g = b != null && i < b.Group.Count ? b.Group[i] : -1;
            SetGroup(copies[i], g >= 0 && g < made.Count ? made[g] : parent);
        }
    }

    // ---------------------------------------------------------------- file

    public static Companion Load(string stagePath, StageFile st)
    {
        var c = new Companion();
        var path = PathFor(stagePath);
        bool legacy = !File.Exists(path);
        if (legacy)
        {
            path = LegacyPathFor(stagePath);
            if (!File.Exists(path)) return c;
        }
        FileData d;
        try
        {
            if (legacy) { d = FromJson(File.ReadAllText(path)); c.legacyPath = path; }
            else { var bytes = File.ReadAllBytes(path); d = Decode(bytes); c.savedBytes = bytes; }
        }
        catch (Exception ex) when (ex is CborContentException or InvalidOperationException or JsonException or InvalidDataException
                                       or NotSupportedException or FormatException or OverflowException)
        {
            var bad = $"{path}.{DateTime.Now:yyyyMMdd-HHmmss}.bad";
            try { File.Move(path, bad); c.Warning = $"{Path.GetFileName(path)} could not be read ({ex.Message}). It was kept as {Path.GetFileName(bad)}."; }
            catch (Exception mv) { c.ReadOnly = true; c.Warning = $"{Path.GetFileName(path)} could not be read ({ex.Message}) or moved aside ({mv.Message}). It will not be overwritten."; }
            return c;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            c.ReadOnly = true;
            c.Warning = $"{Path.GetFileName(path)} could not be opened ({ex.Message}). Names and groups won't be saved.";
            return c;
        }
        c.extra = d.Extra;
        if (d.Version > CurrentVersion)
        {
            c.ReadOnly = true;
            c.Warning = $"{Path.GetFileName(path)} was made by a newer version of the editor, so it is open read-only: names and groups won't be saved.";
        }
        if (d.View is { } v0 && float.IsFinite(v0.X) && float.IsFinite(v0.Y) && v0.Zoom is > 0.0001f and < 100) c.View = (v0.X, v0.Y, v0.Zoom);
        if (d.ActiveLayer is >= 0 and <= 9) c.ActiveLayer = d.ActiveLayer.Value;
        foreach (int l in d.LockedLayers ?? new()) if (l >= 0 && l < c.Locked.Length) c.Locked[l] = true;

        var groups = new Dictionary<int, ObjectGroup>();
        foreach (var g in d.Groups ?? new()) groups.TryAdd(g.Id, new ObjectGroup { Name = g.Name ?? "", Color = g.Color });
        foreach (var g in d.Groups ?? new())
            if (g.Parent is { } p && groups.TryGetValue(p, out var pg) && groups[g.Id] is { Parent: null } me && !pg.IsInside(me)) me.Parent = pg;
        var byId = st.Records.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var o in d.Objects ?? new())
        {
            var grp = o.Group is { } gi ? groups.GetValueOrDefault(gi) : null;
            if (byId.TryGetValue(o.Id, out var rs) && o.Nth >= 0 && o.Nth < rs.Count)
            {
                c.SetName(rs[o.Nth], o.Name);
                c.SetGroup(rs[o.Nth], grp);
            }
            else c.orphans.Add((o, grp));
        }
        if (c.orphans.Count > 0 && c.Warning == null)
            c.Warning = $"{c.orphans.Count} named or grouped object(s) are no longer in the stage (e.g. ID {c.orphans[0].Entry.Id}). Their names are kept in case they come back.";
        return c;
    }

    byte[] Serialize(StageFile st)
    {
        var d = new FileData { Extra = extra };
        if (View is { } v) d.View = new() { X = v.X, Y = v.Y, Zoom = v.Zoom };
        if (ActiveLayer != 5) d.ActiveLayer = ActiveLayer;
        var locked = Enumerable.Range(0, Locked.Length).Where(l => Locked[l]).ToList();
        if (locked.Count > 0) d.LockedLayers = locked;

        var live = LiveGroups(st);
        foreach (var g in orphans.Where(o => o.Group != null).SelectMany(o => o.Group!.Chain().Reverse())) if (!live.Contains(g)) live.Add(g);
        var gid = live.Select((g, i) => (g, i)).ToDictionary(x => x.g, x => x.i + 1);
        foreach (var g in live) (d.Groups ??= new()).Add(new() { Id = gid[g], Name = g.Name, Color = g.Color, Parent = g.Parent != null ? gid[g.Parent] : null });
        var nth = new Dictionary<uint, int>();
        foreach (var r in st.Records)
        {
            int n = nth.GetValueOrDefault(r.Id);
            nth[r.Id] = n + 1;
            var name = NameOf(r); var g = GroupOf(r);
            if (name != null || g != null) (d.Objects ??= new()).Add(new() { Id = r.Id, Nth = n, Name = name, Group = g != null ? gid[g] : null });
        }
        foreach (var (o, g) in orphans)
        {
            // a record that has since taken this ID's place would be given the lost one's name: leave those out
            if (o.Nth < nth.GetValueOrDefault(o.Id)) continue;
            (d.Objects ??= new()).Add(new() { Id = o.Id, Nth = o.Nth, Name = o.Name, Group = g != null ? gid[g] : null });
        }
        return Encode(d);
    }

    static readonly byte[] Nothing = new Companion().Serialize(new StageFile());
    public bool IsEmpty(StageFile st) => Serialize(st).AsSpan().SequenceEqual(Nothing);

    /// <summary>Write beside the stage. No file is made when there is nothing to keep.</summary>
    public void Save(string stagePath, StageFile st)
    {
        if (ReadOnly) return;
        var path = PathFor(stagePath);
        var bytes = Serialize(st);
        bool exists = File.Exists(path);
        bool skip = exists ? savedBytes != null && bytes.AsSpan().SequenceEqual(savedBytes) : bytes.AsSpan().SequenceEqual(Nothing);
        if (!skip)
        {
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, true);
            savedBytes = bytes;
        }
        // everything the old file held is in the new one now (or there was nothing worth keeping)
        if (legacyPath != null && legacyPath == LegacyPathFor(stagePath)) { File.Delete(legacyPath); legacyPath = null; }
    }

    // ---------------------------------------------------------------- CBOR

    static byte[] Encode(FileData d)
    {
        var w = new CborWriter(CborConformanceMode.Lax);
        var fields = new List<(string Key, Action Write)> { ("Version", () => w.WriteInt32(d.Version)) };
        if (d.View is { } v)
            fields.Add(("View", () =>
            {
                w.WriteStartMap(3);
                w.WriteTextString("X"); w.WriteSingle(v.X);
                w.WriteTextString("Y"); w.WriteSingle(v.Y);
                w.WriteTextString("Zoom"); w.WriteSingle(v.Zoom);
                w.WriteEndMap();
            }));
        if (d.ActiveLayer is { } al) fields.Add(("ActiveLayer", () => w.WriteInt32(al)));
        if (d.LockedLayers is { } ll) fields.Add(("LockedLayers", () => WriteArray(w, ll, l => w.WriteInt32(l))));
        if (d.Groups is { } gs)
            fields.Add(("Groups", () => WriteArray(w, gs, g =>
            {
                w.WriteStartMap(g.Parent != null ? 4 : 3);
                w.WriteTextString("Id"); w.WriteInt32(g.Id);
                w.WriteTextString("Name"); w.WriteTextString(g.Name);
                w.WriteTextString("Color"); w.WriteInt32(g.Color);
                if (g.Parent is { } p) { w.WriteTextString("Parent"); w.WriteInt32(p); }
                w.WriteEndMap();
            })));
        if (d.Objects is { } os)
            fields.Add(("Objects", () => WriteArray(w, os, o =>
            {
                w.WriteStartMap(2 + (o.Name != null ? 1 : 0) + (o.Group != null ? 1 : 0));
                w.WriteTextString("Id"); w.WriteUInt32(o.Id);
                w.WriteTextString("Nth"); w.WriteInt32(o.Nth);
                if (o.Name is { } n) { w.WriteTextString("Name"); w.WriteTextString(n); }
                if (o.Group is { } g) { w.WriteTextString("Group"); w.WriteInt32(g); }
                w.WriteEndMap();
            })));
        foreach (var (k, val) in d.Extra ?? new()) fields.Add((k, () => w.WriteEncodedValue(val)));
        w.WriteStartMap(fields.Count);
        foreach (var (k, write) in fields) { w.WriteTextString(k); write(); }
        w.WriteEndMap();
        return w.Encode();
    }

    static void WriteArray<T>(CborWriter w, List<T> items, Action<T> write)
    {
        w.WriteStartArray(items.Count);
        foreach (var i in items) write(i);
        w.WriteEndArray();
    }

    static FileData Decode(byte[] bytes)
    {
        var r = new CborReader(bytes, CborConformanceMode.Lax);
        if (r.PeekState() != CborReaderState.StartMap) throw new InvalidDataException("not a CBOR map");
        var d = new FileData();
        ReadMap(r, key =>
        {
            switch (key)
            {
                case "Version": d.Version = r.ReadInt32(); break;
                case "View":
                    var v = d.View = new();
                    ReadMap(r, k =>
                    {
                        switch (k) { case "X": v.X = ReadFloat(r); break; case "Y": v.Y = ReadFloat(r); break; case "Zoom": v.Zoom = ReadFloat(r); break; default: r.SkipValue(); break; }
                    });
                    break;
                case "ActiveLayer": d.ActiveLayer = ReadOptInt(r); break;
                case "LockedLayers": d.LockedLayers = ReadArray(r, r.ReadInt32); break;
                case "Groups":
                    d.Groups = ReadArray(r, () =>
                    {
                        var g = new GroupEntry();
                        ReadMap(r, k =>
                        {
                            switch (k)
                            {
                                case "Id": g.Id = r.ReadInt32(); break;
                                case "Name": g.Name = ReadOptText(r) ?? ""; break;
                                case "Color": g.Color = r.ReadInt32(); break;
                                case "Parent": g.Parent = ReadOptInt(r); break;
                                default: r.SkipValue(); break;
                            }
                        });
                        return g;
                    });
                    break;
                case "Objects":
                    d.Objects = ReadArray(r, () =>
                    {
                        var o = new ObjectEntry();
                        ReadMap(r, k =>
                        {
                            switch (k)
                            {
                                case "Id": o.Id = r.ReadUInt32(); break;
                                case "Nth": o.Nth = r.ReadInt32(); break;
                                case "Name": o.Name = ReadOptText(r); break;
                                case "Group": o.Group = ReadOptInt(r); break;
                                default: r.SkipValue(); break;
                            }
                        });
                        return o;
                    });
                    break;
                default: (d.Extra ??= new())[key] = r.ReadEncodedValue().ToArray(); break;
            }
        });
        if (r.BytesRemaining != 0) throw new InvalidDataException("data after the end");
        return d;
    }

    static void ReadMap(CborReader r, Action<string> field)
    {
        r.ReadStartMap();
        while (r.PeekState() != CborReaderState.EndMap) field(r.ReadTextString());
        r.ReadEndMap();
    }

    static List<T> ReadArray<T>(CborReader r, Func<T> item)
    {
        var list = new List<T>();
        r.ReadStartArray();
        while (r.PeekState() != CborReaderState.EndArray) list.Add(item());
        r.ReadEndArray();
        return list;
    }

    static float ReadFloat(CborReader r) =>
        r.PeekState() is CborReaderState.UnsignedInteger or CborReaderState.NegativeInteger ? r.ReadInt64() : (float)r.ReadDouble();

    static int? ReadOptInt(CborReader r)
    {
        if (r.PeekState() != CborReaderState.Null) return r.ReadInt32();
        r.ReadNull();
        return null;
    }

    static string? ReadOptText(CborReader r)
    {
        if (r.PeekState() != CborReaderState.Null) return r.ReadTextString();
        r.ReadNull();
        return null;
    }

    // ---------------------------------------------------------------- the old JSON file

    static FileData FromJson(string text)
    {
        var d = JsonSerializer.Deserialize<FileData>(text, Json) ?? throw new InvalidDataException("empty file");
        foreach (var (k, e) in d.JsonExtra ?? new())
        {
            var w = new CborWriter(CborConformanceMode.Lax);
            WriteJson(w, e);
            (d.Extra ??= new())[k] = w.Encode();
        }
        d.JsonExtra = null;
        return d;
    }

    static void WriteJson(CborWriter w, JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartMap(e.EnumerateObject().Count());
                foreach (var p in e.EnumerateObject()) { w.WriteTextString(p.Name); WriteJson(w, p.Value); }
                w.WriteEndMap();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray(e.GetArrayLength());
                foreach (var x in e.EnumerateArray()) WriteJson(w, x);
                w.WriteEndArray();
                break;
            case JsonValueKind.String: w.WriteTextString(e.GetString()!); break;
            case JsonValueKind.Number:
                if (e.TryGetInt64(out var l)) w.WriteInt64(l);
                else if (e.TryGetUInt64(out var u)) w.WriteUInt64(u);
                else w.WriteDouble(e.GetDouble());
                break;
            case JsonValueKind.True: w.WriteBoolean(true); break;
            case JsonValueKind.False: w.WriteBoolean(false); break;
            default: w.WriteNull(); break;
        }
    }

    /// <summary>After a Save As: the new file is a different one, so a read-only original no longer matters.</summary>
    public void Detach() { ReadOnly = false; savedBytes = null; legacyPath = null; }
}
