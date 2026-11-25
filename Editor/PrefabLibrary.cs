using System.Reflection;
using System.IO.Compression;
using System.Text.Json;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

/// <summary>A named template of one or more records. Positions are relative to the first record.</summary>
public sealed class Prefab
{
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    public string Note { get; set; } = "";
    public List<string> Records { get; set; } = new();     // base64(deflate(3441 bytes))
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public MetaBlock? Meta { get; set; }                   // names and groups, if any

    public static Prefab From(string name, string category, string note, IReadOnlyList<StageRecord> recs, MetaBlock? meta = null)
    {
        var p = new Prefab { Name = name, Category = category, Note = note, Meta = meta };
        foreach (var r in recs)
        {
            var c = r.Clone();
            c.X -= recs[0].X; c.Y -= recs[0].Y;
            using var ms = new MemoryStream();
            using (var z = new DeflateStream(ms, CompressionLevel.SmallestSize)) z.Write(c.Data);
            p.Records.Add(Convert.ToBase64String(ms.ToArray()));
        }
        return p;
    }

    public List<StageRecord> Load()
    {
        var list = new List<StageRecord>();
        foreach (var s in Records)
        {
            using var z = new DeflateStream(new MemoryStream(Convert.FromBase64String(s)), CompressionMode.Decompress);
            var data = new byte[StageRecord.Size];
            z.ReadExactly(data);
            list.Add(new StageRecord(data));
        }
        return list;
    }
}

/// <summary>default_prefabs.json ships with the editor and is never written; prefabs.json holds the user's own and what they hid.</summary>
public sealed class PrefabLibrary
{
    sealed class FileData
    {
        public List<Prefab> Prefabs { get; set; } = new();
        public List<string> Hidden { get; set; } = new();
    }

    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    readonly string userFile;
    readonly List<Prefab> defaults;
    readonly FileData user;
    public string? Warning { get; }
    public event Action? Changed;

    public PrefabLibrary(string dir)
    {
        userFile = Path.Combine(dir, "prefabs.json");
        var assembly = Assembly.GetExecutingAssembly();
        string? err = null;
        using Stream? stream = assembly.GetManifestResourceStream("MrdLevelEditor.default_prefabs.json");
        if (stream == null) {
            throw new FileNotFoundException("Failed to find default prefabs embedded resource");
        }
        using StreamReader reader = new(stream);

        defaults = Read(reader.ReadToEnd(), out err).Prefabs;
        if (err != null) Warning = $"default_prefabs.json could not be read: {err}";
        
        if (!File.Exists(userFile)){
            user = new();
        }
        else {
            user = Read(File.ReadAllText(userFile), out err);
            if (err != null)
            {
                var bad = $"{userFile}.{DateTime.Now:yyyyMMdd-HHmmss}.bad";
                try { File.Move(userFile, bad); Warning = $"prefabs.json could not be read ({err}). It was kept as {Path.GetFileName(bad)}."; }
                catch (Exception ex) { Warning = $"prefabs.json could not be read ({err}) or moved aside ({ex.Message})."; readOnly = true; }
            }
        }
        
    }

    readonly bool readOnly;     // an unreadable file that could not be moved aside must not be overwritten

    static FileData Read(string content, out string? error)
    {
        error = null;
        try
        {
            var d = JsonSerializer.Deserialize<FileData>(content, Json) ?? throw new InvalidDataException("empty file");
            foreach (var p in d.Prefabs)
                if (string.IsNullOrWhiteSpace(p.Name) || p.Load().Count == 0) throw new InvalidDataException($"prefab '{p.Name}' is invalid");
            return d;
        }
        catch (Exception ex) { error = ex.Message; return new(); }
    }

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public IEnumerable<Prefab> All => user.Prefabs.Concat(defaults.Where(d =>
        !user.Hidden.Any(h => Same(h, d.Name)) && !user.Prefabs.Any(p => Same(p.Name, d.Name))));
    public Prefab? Find(string name) => All.FirstOrDefault(p => Same(p.Name, name));
    public IEnumerable<string> Categories => All.Select(p => p.Category).Distinct().OrderBy(c => c);
    public int HiddenCount => user.Hidden.Count;

    /// <summary>Add, or replace the one with the same name.</summary>
    public void Put(Prefab p)
    {
        user.Prefabs.RemoveAll(x => Same(x.Name, p.Name));
        user.Prefabs.Add(p);
        Save();
    }

    public void Delete(Prefab p)
    {
        user.Prefabs.Remove(p);
        if (defaults.Any(d => Same(d.Name, p.Name)) && !user.Hidden.Any(h => Same(h, p.Name))) user.Hidden.Add(p.Name);
        Save();
    }

    public void Edit(Prefab old, string name, string category, string note)
    {
        var p = new Prefab { Name = name, Category = category, Note = note, Records = old.Records, Meta = old.Meta };
        if (!Same(old.Name, name))
        {
            user.Prefabs.Remove(old);
            if (defaults.Any(d => Same(d.Name, old.Name)) && !user.Hidden.Any(h => Same(h, old.Name))) user.Hidden.Add(old.Name);
        }
        Put(p);
    }

    public void RestoreDefaults() { user.Hidden.Clear(); Save(); }

    void Save()
    {
        if (readOnly) throw new IOException("prefabs.json is unreadable and could not be moved aside, so it will not be overwritten.");
        var tmp = userFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(user, Json));
        File.Move(tmp, userFile, true);
        Changed?.Invoke();
    }

    public static void WriteDefaults(string path, List<Prefab> prefabs) =>
        File.WriteAllText(path, JsonSerializer.Serialize(new FileData { Prefabs = prefabs }, Json));
}
