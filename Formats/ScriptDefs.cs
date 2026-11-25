using System.Reflection;
using System.Text.Json;

namespace MrdLevelEditor.Formats;

public sealed class NamedValue
{
    public double Value { get; set; }
    public string Label { get; set; } = "";
}

/// <summary>One script argument: how the number is stored (Type) and what it means (Unit).</summary>
public sealed class ArgDef
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "int";       // int, float, bool, enum
    public string Unit { get; set; } = "";          // ref, seq, degrees, demo, notes, frames, percent, world, speed, flag
    public double Default { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }
    public string Note { get; set; } = "";
    public List<NamedValue> Options { get; set; } = new();
    public List<NamedValue> Allow { get; set; } = new();     // special values outside the normal meaning, e.g. -1 = unlimited
    public string Of { get; set; } = "self";        // seq: whose sequence, "self" or a ref argument
    public string Color { get; set; } = "";         // ref: arrow colour
    public string Label { get; set; } = "";         // ref: text on the arrow

    public bool IsRef => Unit == "ref";
    public string? Special(double v) => Allow.FirstOrDefault(a => a.Value == v)?.Label;

    /// <summary>The record ID held by this argument, or null if the value is not one.</summary>
    public uint? RefId(double v) =>
        IsRef && Special(v) == null && v >= 1 && v <= uint.MaxValue && v == Math.Floor(v) ? (uint)v : null;

    /// <summary>Why a value looks wrong, or null. References are checked by the caller, who knows the stage.</summary>
    public string? Problem(double v)
    {
        if (Special(v) != null) return null;
        if (Type != "float" && v != Math.Floor(v)) return "not a whole number";
        if (Type == "bool" && v != 0 && v != 1) return "expected 0 or 1";
        if (Type == "enum" && Options.All(o => o.Value != v)) return "not one of the options";
        if (v < Min) return $"less than {Min}";
        if (v > Max) return $"more than {Max}";
        return null;
    }
}

public sealed class GizmoDef
{
    public string Type { get; set; } = "";          // offset, point, vector, rotation
    public string? X { get; set; }
    public string? Y { get; set; }
    public string? Angle { get; set; }
    public float ScaleX { get; set; } = 1;
    public float ScaleY { get; set; } = 1;
    public float Scale { get; set; } = 1;
    public float Length { get; set; } = .25f;       // vector: screen pixels per unit
    public string Origin { get; set; } = "self";    // offset: "self" or a ref argument
    public string Base { get; set; } = "self";      // rotation: "self" or "world"
    public float Zero { get; set; }                 // rotation: where 0 points, degrees clockwise from right
    public bool Mirror { get; set; }                // rotation: also show it flipped left to right
}

public sealed class ScriptDef
{
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    public string Note { get; set; } = "";
    public bool Hidden { get; set; }
    public List<ArgDef> Args { get; set; } = new();
    public List<GizmoDef> Gizmos { get; set; } = new();
    public ArgDef? Arg(string name) => Args.FirstOrDefault(a => a.Name == name);
}

/// <summary>
/// What scripts exist and what their arguments mean. default_scripts.json is built in;
/// script_defs.json beside the editor (never written) adds scripts or replaces them by name.
/// </summary>
public sealed class ScriptDefs
{
    sealed class FileData
    {
        public Dictionary<string, ArgDef>? ArgDefaults { get; set; }
        public Dictionary<string, JsonElement>? Scripts { get; set; }
    }

    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true, AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip,
    };
    static readonly HashSet<string> Types = new() { "int", "float", "bool", "enum" };
    static readonly HashSet<string> Units = new() { "", "ref", "seq", "degrees", "demo", "notes", "frames", "percent", "world", "speed", "flag" };
    static readonly HashSet<string> GizmoTypes = new() { "offset", "point", "vector", "rotation" };

    static ScriptDefs? current;
    public static ScriptDefs Current => current ??= new(AppContext.BaseDirectory);

    readonly Dictionary<string, ScriptDef> scripts = new(StringComparer.Ordinal);
    readonly Dictionary<string, ArgDef> argDefaults = new(StringComparer.OrdinalIgnoreCase);
    readonly List<string> problems = new();

    public string? Warning => problems.Count == 0 ? null
        : string.Join("\n", problems.Take(15)) + (problems.Count > 15 ? $"\n... and {problems.Count - 15} more" : "");

    public ScriptDefs(string dir)
    {
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("MrdLevelEditor.default_scripts.json")
                       ?? throw new FileNotFoundException("default_scripts.json is not embedded"))
        using (var r = new StreamReader(s)) Read("default_scripts.json", r.ReadToEnd());
        var user = Path.Combine(dir, "script_defs.json");
        if (!File.Exists(user)) return;
        try { Read("script_defs.json", File.ReadAllText(user)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { problems.Add($"script_defs.json: {ex.Message}"); }
    }

    public ScriptDef? Find(string name) => scripts.GetValueOrDefault(name);
    public IEnumerable<string> Names => scripts.Values.Where(s => !s.Hidden).Select(s => s.Name).OrderBy(n => n, StringComparer.Ordinal);

    /// <summary>Scripts without a definition fall back on the argument's name alone.</summary>
    public ArgDef? Arg(string script, string arg) =>
        scripts.TryGetValue(script, out var d) ? d.Arg(arg) : argDefaults.GetValueOrDefault(arg);

    void Read(string file, string text)
    {
        FileData data;
        try { data = JsonSerializer.Deserialize<FileData>(text, Json) ?? new(); }
        catch (JsonException ex) { problems.Add($"{file}: {ex.Message}"); return; }
        foreach (var (name, a) in data.ArgDefaults ?? new())
        {
            if (a == null) continue;
            a.Name = name;
            if (CheckArg(a) is { } err) problems.Add($"{file}: {name}: {err}"); else argDefaults[name] = a;
        }
        foreach (var (name, el) in data.Scripts ?? new())
        {
            // one bad script must not cost the others
            try
            {
                var d = el.Deserialize<ScriptDef>(Json) ?? throw new InvalidDataException("empty entry");
                d.Name = name;
                Check(d, msg => problems.Add($"{file}: {name}: {msg}"));
                scripts[name] = d;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { problems.Add($"{file}: {name}: {ex.Message}"); }
        }
    }

    string? CheckArg(ArgDef a)
    {
        a.Options ??= new(); a.Allow ??= new(); a.Note ??= ""; a.Unit ??= ""; a.Color ??= ""; a.Label ??= ""; a.Of ??= "self";
        if (string.IsNullOrEmpty(a.Name) || a.Name.Length > 0x27) return "argument name must be 1 to 39 characters";
        if (!Types.Contains(a.Type ?? "")) return $"{a.Name}: unknown type '{a.Type}'";
        if (a.Type == "enum" && a.Options.Count == 0) return $"{a.Name}: enum without options";
        if (a.Options.Concat(a.Allow).Any(o => o == null)) return $"{a.Name}: empty option";
        if (!Units.Contains(a.Unit))
        {
            problems.Add($"{a.Name}: unknown unit '{a.Unit}' (treated as a plain number)");
            a.Unit = "";
        }
        return null;
    }

    void Check(ScriptDef d, Action<string> warn)
    {
        if (d.Name.Length is 0 or > 0x7F) throw new InvalidDataException("script name must be 1 to 127 characters");
        d.Category ??= ""; d.Note ??= ""; d.Args ??= new(); d.Gizmos ??= new();
        if (d.Args.Count > StageRecord.ArgCount) throw new InvalidDataException($"more than {StageRecord.ArgCount} arguments");
        var seen = new HashSet<string>();
        d.Args.RemoveAll(a =>
        {
            var err = a == null ? "empty argument" : CheckArg(a) ?? (seen.Add(a.Name) ? null : $"{a.Name} appears twice");
            if (err != null) warn(err);
            return err != null;
        });
        bool Ref(string? n) => n == "self" || n != null && d.Arg(n)?.IsRef == true;
        foreach (var a in d.Args)
            if (a.Unit == "seq" && !Ref(a.Of)) { warn($"{a.Name}: 'of' must be self or a ref argument"); a.Unit = ""; }
        d.Gizmos.RemoveAll(g =>
        {
            string? err = null;
            if (g == null || !GizmoTypes.Contains(g.Type ?? "")) err = $"unknown gizmo '{g?.Type}'";
            else if (g.Type == "rotation" ? g.Angle == null : g.X == null && g.Y == null) err = $"{g.Type} gizmo names no argument";
            else if (new[] { g.X, g.Y, g.Angle }.FirstOrDefault(n => n != null && d.Arg(n) == null) is { } missing) err = $"{g.Type} gizmo names missing argument '{missing}'";
            else if (!Ref(g.Origin)) err = "gizmo origin must be self or a ref argument";
            else if (g.Base is not ("self" or "world")) err = "gizmo base must be self or world";
            else if (!float.IsFinite(g.Zero) || new[] { g.ScaleX, g.ScaleY, g.Scale, g.Length }.Any(v => v == 0 || !float.IsFinite(v))) err = "gizmo numbers must be finite, and scale and length not 0";
            if (err != null) warn(err);
            return err != null;
        });
    }
}
