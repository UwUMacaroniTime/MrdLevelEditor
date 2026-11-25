using System.ComponentModel;
using System.Globalization;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

// RopeJoint and PulleyJoint seem to go unused and I'm unsure if they even still work
public enum ObjKind { Special = 0, Actor = 1, Area = 2, RopeJoint = 3, PulleyJoint = 4, Particle = 5, Tile = 6, Region = 7 }
public enum ObjClass { Generic = 0, Enemy = 1, Goal = 2, ActionStage = 3, Water = 4, DreamPower = 5 }
public enum HitShape { None = 0, RectArea = 1, QuadArea = 2, AnimeShape = 3 }
public enum PhysBody { StaticSolid = 0, Dynamic = 1, StaticSensor = 2, DynamicSensor = 3, OneWayPlatform = 4, Kinematic = 5 }

/// <summary>Editing context shared by type converters (anime list, current proxy).</summary>
public static class EditorContext
{
    public static AssetLibrary? Assets;
    public static SpriteCache? Sprites;
}

/// <summary>PropertyGrid view of one record. Every set goes through <see cref="Edit"/> so it is undoable.</summary>
public sealed class RecordProxy
{
    readonly StageRecord r;
    readonly Action<StageRecord, string, Action<StageRecord>> edit;

    readonly Companion? meta;
    readonly Action<StageRecord, string>? rename;

    public RecordProxy(StageRecord rec, Action<StageRecord, string, Action<StageRecord>> edit, Companion? meta = null, Action<StageRecord, string>? rename = null)
    { r = rec; this.edit = edit; this.meta = meta; this.rename = rename; }
    [Browsable(false)] public StageRecord Record => r;
    void Edit(string what, Action<StageRecord> a) => edit(r, what, a);
    public void SetAnimeSeq(string anime, int seq) => Edit("Anime/seq", x => { x.AnimeName = anime; x.Seq = seq; });

    const string CId = "1. Identity", CVis = "2. Appearance", CPos = "3. Placement", CPhys = "4. Physics",
                 CGame = "5. Gameplay", CUnk = "6. Unused";

    [Category(CId), Description("Record key used by GimmickCreate / MapGetGimmick / script args. 1 = boss camera view area, 2 = player start.")]
    public uint Id { get => r.Id; set => Edit("Id", x => x.Id = value); }
    [Category(CId), DisplayName("(Name)"), Description("Editor only: Name for this object.")]
    public string Name { get => meta?.NameOf(r) ?? ""; set => rename?.Invoke(r, value ?? ""); }
    [Category(CId), DisplayName("(Group)"), Description("Editor only: Group this object is in (Ctrl+G / Ctrl+Shift+G).")]
    public string Group => string.Join(" / ", (meta?.GroupOf(r)?.Chain() ?? Enumerable.Empty<ObjectGroup>()).Reverse().Select(g => g.Name));
    [Category(CId), Description("Stage number (should match the file).")]
    public uint Stage { get => r.Stage; set => Edit("Stage", x => x.Stage = value); }
    [Category(CId), Description("6 static tile (render only, no object), 1 animated actor, 2 invisible physics area built from the hit quad, 3 rope joint, 4 pulley joint, 5 particle (3-5 appear in no shipped stage), 7 region rect, 0 special.")]
    public ObjKind Kind { get => (ObjKind)r.Kind; set => Edit("Kind", x => x.Kind = (int)value); }
    [Category(CId), Description("Official category: 0 none, 1 enemy, 2 goal, 3 action stage, 4 water, 5 dream power. C++ class chosen at spawn: 1 enemy, 4 water, anything else generic.")]
    public ObjClass Class { get => (ObjClass)r.Class; set => Edit("Class", x => x.Class = (int)value); }
    [Category(CId), DisplayName("Hit kind"), Description("Editor tag for the hit shape: none, rect area, quad area (free corners), or the anime's own shape. The game ignores it; used here for grouping and View > Hit kinds.")]
    public HitShape HitKind { get => (HitShape)r.HitKind; set => Edit("Hit kind", x => x.HitKind = (int)value); }
    [Category(CId), DisplayName("Spawn on load"), Description("Off = only exists after a script calls GimmickCreate(id).")]
    public bool SpawnOnLoad { get => r.SpawnOnLoad; set => Edit("Spawn on load", x => x.SpawnOnLoad = value); }

    [Category(CVis), TypeConverter(typeof(AnimeNameConverter)), Editor(typeof(AnimePickerEditor), typeof(System.Drawing.Design.UITypeEditor)),
     Description("Model/anime name, e.g. mt0400 (tiles), gi3010 (DreamPower). Click ... to browse with previews.")]
    public string Anime { get => r.AnimeName; set => Edit("Anime", x => x.AnimeName = value ?? ""); }
    [Category(CVis), TypeConverter(typeof(SeqConverter)), Editor(typeof(AnimePickerEditor), typeof(System.Drawing.Design.UITypeEditor)),
     Description("Animation sequence inside the anime (tile variants for mt animes). Click ... to browse with previews.")]
    public int Seq { get => r.Seq; set => Edit("Seq", x => x.Seq = value); }
    [Category(CVis), DisplayName("Start frame")] public int StartFrame { get => r.StartFrame; set => Edit("Start frame", x => x.StartFrame = value); }
    [Category(CVis), DisplayName("Anim speed %")] public int AnimSpeed { get => r.AnimSpeed; set => Edit("Anim speed", x => x.AnimSpeed = value); }
    [Category(CVis), Description("Beat-synced animation mode (0 off, 1 actors, 2 characters/UI).")]
    public int Rhythm { get => r.Rhythm; set => Edit("Rhythm", x => x.Rhythm = value); }
    [Category(CVis)] public bool Visible { get => r.Visible; set => Edit("Visible", x => x.Visible = value); }
    [Category(CVis), Description("RGBA tint.")]
    public System.Drawing.Color Color
    {
        get => System.Drawing.Color.FromArgb(r.ColorA, r.ColorR, r.ColorG, r.ColorB);
        set => Edit("Color", x => { x.ColorR = value.R; x.ColorG = value.G; x.ColorB = value.B; x.ColorA = value.A; });
    }
    [Category(CVis), DisplayName("Shadow width"), Description("Drop-shadow width (0 = none).")]
    public int Shadow { get => r.Shadow; set => Edit("Shadow", x => x.Shadow = value); }

    [Category(CPos)] public int X { get => r.X; set => Edit("X", x => x.X = value); }
    [Category(CPos), Description("World Y (points down).")] public int Y { get => r.Y; set => Edit("Y", x => x.Y = value); }
    [Category(CPos), Description("Lower = farther back (0 backdrop, 5 gameplay).")]
    public int Layer { get => r.Layer; set => Edit("Layer", x => x.Layer = value); }
    [Category(CPos), DisplayName("Z offset"), Description("Draw order within the layer; higher = nearer.")]
    public int ZOffset { get => r.ZOffset; set => Edit("Z offset", x => x.ZOffset = value); }
    [Category(CPos), DisplayName("Scale X %"), Description("Negative mirrors.")] public int ScaleX { get => r.ScaleX; set => Edit("Scale X", x => x.ScaleX = value); }
    [Category(CPos), DisplayName("Scale Y %")] public int ScaleY { get => r.ScaleY; set => Edit("Scale Y", x => x.ScaleY = value); }
    [Category(CPos), Description("Degrees, clockwise.")] public int Rotation { get => r.Rotation; set => Edit("Rotation", x => x.Rotation = value); }
    [Category(CPos), Description("0 = in the world, at its layer's depth (parallax). Nonzero = fixed to the screen: X/Y are pixels from the centre of a 1920x1080 screen (backdrops, vignettes).")]
    public int Flat { get => r.Flat; set => Edit("Flat", x => x.Flat = value); }
    [Category(CPos), DisplayName("Anchor ID"), Description("Record whose position is the parallax anchor.")]
    public uint AnchorId { get => r.AnchorId; set => Edit("Anchor", x => x.AnchorId = value); }
    [Category(CPos), DisplayName("Hit quad"), Description("Corner points (x,y) relative to the position, y down. Order: c0 c1 c2 c3 (polygon c0-c1-c3-c2).")]
    public string HitQuad
    {
        get => string.Join("  ", Enumerable.Range(0, 4).Select(i => { var c = r.Corner(i); return $"{c.X},{c.Y}"; }));
        set
        {
            var parts = (value ?? "").Split(new[] { ' ', ';' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 4) throw new ArgumentException("enter 4 corners like: 0,0  0,256  256,0  256,256");
            var pts = parts.Select(p => p.Split(',')).Select(a => (int.Parse(a[0].Trim()), int.Parse(a[1].Trim()))).ToArray();
            Edit("Hit quad", x => { for (int i = 0; i < 4; i++) x.SetCorner(i, pts[i].Item1, pts[i].Item2); });
        }
    }

    [Category(CPhys), DisplayName("Body type")] public PhysBody BodyType { get => (PhysBody)r.BodyType; set => Edit("Body type", x => x.BodyType = (int)value); }
    [Category(CPhys)] public int Density { get => r.Density; set => Edit("Density", x => x.Density = value); }
    [Category(CPhys), DisplayName("Restitution %")] public int Restitution { get => r.Restitution; set => Edit("Restitution", x => x.Restitution = value); }
    [Category(CPhys), Description("Allow the physics body to rotate (Barrel).")] public bool Rotatable { get => r.Rotatable; set => Edit("Rotatable", x => x.Rotatable = value); }
    [Category(CPhys), DisplayName("Collision category"), TypeConverter(typeof(HexUIntConverter)),
     Description("Box2D categoryBits: 0x04 terrain, 0x02 enemy/sensor, 0x08 water, 0x10 DreamPower, 0x20 wind, 0x8000 player/barrel.")]
    public uint CollCategory { get => r.CollCategory; set => Edit("Collision category", x => x.CollCategory = value); }
    [Category(CPhys), DisplayName("Collision mask"), TypeConverter(typeof(HexUIntConverter))]
    public uint CollMask { get => r.CollMask; set => Edit("Collision mask", x => x.CollMask = value); }

    [Category(CGame), Description("Hit points; negative = immortal.")] public int Hp { get => r.Hp; set => Edit("HP", x => x.Hp = value); }
    [Category(CGame)] public bool Damageable { get => r.Damageable; set => Edit("Damageable", x => x.Damageable = value); }
    [Category(CGame), DisplayName("Always update"), Description("Keep updating when off-screen.")] public bool AlwaysUpdate { get => r.AlwaysUpdate; set => Edit("Always update", x => x.AlwaysUpdate = value); }

    [Category(CUnk), DisplayName("Rotation limit min"), Description("No reads found in the game code; appears inert.")] public int RotLimitMin { get => r.RotLimitMin; set => Edit("Rotation limit min", x => x.RotLimitMin = value); }
    [Category(CUnk), DisplayName("Rotation limit max"), Description("No reads found in the game code; appears inert.")] public int RotLimitMax { get => r.RotLimitMax; set => Edit("Rotation limit max", x => x.RotLimitMax = value); }
    [Category(CUnk), DisplayName("Friction"), Description("No reads found in the game code; appears inert.")] public int Friction { get => r.Friction; set => Edit("Friction", x => x.Friction = value); }
    [Category(CUnk), DisplayName("Knockback power"), Description("No reads found in the game code; appears inert.")] public int KnockBackPower { get => r.KnockBackPower; set => Edit("Knockback power", x => x.KnockBackPower = value); }
    [Category(CUnk), DisplayName("Knockback angle"), Description("No reads found in the game code; appears inert.")] public int KnockBackAngle { get => r.KnockBackAngle; set => Edit("Knockback angle", x => x.KnockBackAngle = value); }
}

public sealed class HexUIntConverter : TypeConverter
{
    public override bool CanConvertFrom(ITypeDescriptorContext? c, Type t) => t == typeof(string) || base.CanConvertFrom(c, t);
    public override object? ConvertFrom(ITypeDescriptorContext? c, CultureInfo? ci, object v)
    {
        if (v is string s)
        {
            s = s.Trim();
            return s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? uint.Parse(s[2..], NumberStyles.HexNumber) : uint.Parse(s);
        }
        return base.ConvertFrom(c, ci, v);
    }
    public override object? ConvertTo(ITypeDescriptorContext? c, CultureInfo? ci, object? v, Type t) =>
        t == typeof(string) && v is uint u ? $"0x{u:X4}" : base.ConvertTo(c, ci, v, t);
}

public sealed class AnimeNameConverter : StringConverter
{
    public override bool GetStandardValuesSupported(ITypeDescriptorContext? c) => true;
    public override bool GetStandardValuesExclusive(ITypeDescriptorContext? c) => false;
    public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? c) =>
        new((EditorContext.Assets?.AnimeNames ?? Array.Empty<string>()).OrderBy(n => n).Prepend("").ToList());
}

public sealed class SeqConverter : Int32Converter
{
    public override bool GetStandardValuesSupported(ITypeDescriptorContext? c) => true;
    public override bool GetStandardValuesExclusive(ITypeDescriptorContext? c) => false;
    public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? c)
    {
        var name = (c?.Instance as RecordProxy)?.Anime;
        if (string.IsNullOrEmpty(name) || EditorContext.Assets == null) return new(new List<int>());
        return new(EditorContext.Assets.SeqIds(name).ToList());
    }
}
