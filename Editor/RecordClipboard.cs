using System.Runtime.InteropServices;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

/// <summary>Copying records between places: fresh IDs, and references inside the copied set follow the copies.</summary>
public static class RecordOps
{
    /// <summary>Every script argument that holds a record ID, as the script definitions say.</summary>
    public static IEnumerable<(int Slot, int Arg, ArgDef Def, uint Id)> RefsOf(StageRecord r)
    {
        for (int s = 0; s < StageRecord.ScriptCount; s++)
        {
            var script = r.ScriptName(s);
            if (script.Length == 0) continue;
            for (int a = 0; a < StageRecord.ArgCount; a++)
            {
                var (name, v) = r.Arg(s, a);
                if (name.Length > 0 && ScriptDefs.Current.Arg(script, name) is { } d && d.RefId(v) is { } id) yield return (s, a, d, id);
            }
        }
    }

    /// <summary>ID 1 (camera view area) and ID 2 (player start) must stay unique, so they are never copied.</summary>
    public static List<StageRecord> Copyable(IEnumerable<StageRecord> recs) => recs.Where(r => r.Id > 2).ToList();

    /// <summary>Independent copies of <paramref name="src"/> for <paramref name="st"/>, moved by (dx, dy). Not added to the stage.</summary>
    public static List<StageRecord> Instantiate(StageFile st, IReadOnlyList<StageRecord> src, int dx, int dy)
    {
        var used = st.Records.Select(r => r.Id).ToHashSet();
        uint id = st.NextFreeId();
        var map = new Dictionary<uint, uint>();
        var copies = new List<StageRecord>();
        foreach (var s in src)
        {
            while (used.Contains(id)) id += 10;
            used.Add(id);
            var c = s.Clone();
            c.Id = id;
            if (st.Records.Count > 0) c.Stage = st.StageNumber;
            c.X += dx; c.Y += dy;
            map.TryAdd(s.Id, id);
            copies.Add(c);
        }
        foreach (var c in copies)
            ForEachRef(c, old => map.TryGetValue(old, out var n) ? n : old);
        return copies;
    }

    /// <summary>Rewrite the anchor and every ID argument of a record (0 = none, left alone).</summary>
    public static void ForEachRef(StageRecord r, Func<uint, uint> replace)
    {
        if (r.AnchorId != 0) r.AnchorId = replace(r.AnchorId);
        foreach (var (s, a, _, id) in RefsOf(r).ToList())
        {
            uint n = replace(id);
            if (n != id) r.SetArg(s, a, r.Arg(s, a).Name, n);
        }
    }
}

public static class RecordClipboard
{
    const string Format = "MrdLevelEditor.Records.1";
    static readonly byte[] MetaMark = { (byte)'M', (byte)'E', (byte)'T', (byte)'A' };

    public static byte[] Pack(IReadOnlyList<StageRecord> recs, MetaBlock? meta = null)
    {
        // names and groups follow the records; older versions stop reading before them
        var json = meta == null ? Array.Empty<byte>() : System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(meta);
        int end = 4 + recs.Count * StageRecord.Size;
        var b = new byte[end + (meta == null ? 0 : 8 + json.Length)];
        if (meta != null)
        {
            MetaMark.CopyTo(b, end);
            BitConverter.TryWriteBytes(b.AsSpan(end + 4), json.Length);
            json.CopyTo(b, end + 8);
        }
        BitConverter.TryWriteBytes(b, recs.Count);      // the clipboard may round sizes up, so store the count
        for (int i = 0; i < recs.Count; i++) recs[i].Data.CopyTo(b, 4 + i * StageRecord.Size);
        return b;
    }

    public static List<StageRecord> Unpack(byte[] b)
    {
        var list = new List<StageRecord>();
        if (b.Length < 4) return list;
        int n = BitConverter.ToInt32(b, 0);
        if (n < 0 || 4 + (long)n * StageRecord.Size > b.Length) return list;
        for (int i = 0; i < n; i++) list.Add(new StageRecord(b.AsSpan(4 + i * StageRecord.Size, StageRecord.Size).ToArray()));
        return list;
    }

    public static MetaBlock? UnpackMeta(byte[] b)
    {
        if (b.Length < 4) return null;
        int n = BitConverter.ToInt32(b, 0);
        long o = 4 + (long)n * StageRecord.Size;
        if (n < 0 || o + 8 > b.Length || !b.AsSpan((int)o, 4).SequenceEqual(MetaMark)) return null;
        int len = BitConverter.ToInt32(b, (int)o + 4);
        if (len < 0 || o + 8 + len > b.Length) return null;
        try { return System.Text.Json.JsonSerializer.Deserialize<MetaBlock>(b.AsSpan((int)o + 8, len)); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    public static void Set(IReadOnlyList<StageRecord> recs, MetaBlock? meta = null)
    {
        var d = new DataObject();
        d.SetData(Format, false, new MemoryStream(Pack(recs, meta)));
        Clipboard.SetDataObject(d, true, 5, 50);
    }

    public static (List<StageRecord> Records, MetaBlock? Meta) Get()
    {
        try
        {
            if (Clipboard.GetDataObject()?.GetData(Format, false) is not MemoryStream ms) return (new(), null);
            var b = ms.ToArray();
            return (Unpack(b), UnpackMeta(b));
        }
        catch (ExternalException) { return (new(), null); }
    }
}
