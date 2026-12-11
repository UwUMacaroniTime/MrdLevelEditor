using System.ComponentModel;
using System.Drawing.Design;
using System.Globalization;
using System.Numerics;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

/// <summary>How a key eases towards the next one (key +0x80).</summary>
public enum Easing : byte { AsParent = 0, Hold = 1, Linear = 2, EaseOut = 3, EaseIn = 4, ExpOut = 5, ExpIn = 6 }

/// <summary>Key +0x84; 5 takes the parent's.</summary>
public enum KeyBlend : byte { Alpha = 0, Additive = 1, Subtract = 2, Multiply = 3, Opaque = 4, AsParent = 5 }

/// <summary>A sequence's attribute list, in the shapes the game's own animes use.</summary>
public enum Playback { Still, PlayOnce, Loop, LoopAfterIntro, Custom }

/// <summary>What the property grid edits go through: the anime editor commits them as one undo step.</summary>
public interface IAnimeEditContext
{
    AssetLibrary Assets { get; }
    Fad Bank { get; }
    /// <summary>Text for a resource ID ("tex 12 forest_ground_01", "anime gi3010").</summary>
    string Describe(int resId);
}

public sealed class SeqProxy
{
    readonly FairyAnime.Seq s;
    readonly FairyAnime anime;
    public SeqProxy(FairyAnime.Seq s, FairyAnime anime) { this.s = s; this.anime = anime; }

    const string C = "Sequence";

    [Category(C), DisplayName("Number"), Description("What stage records and scripts ask for (record Seq). Unique within the anime.")]
    public int No
    {
        get => s.No;
        set
        {
            if (value is < 0 or > ushort.MaxValue) throw new ArgumentException("0 to 65535");
            if (value != s.No && anime.Seqs.Any(q => q.No == value)) throw new ArgumentException($"seq {value} already exists");
            s.No = value;
        }
    }

    [Category(C), DisplayName("Length (frames)"), Description("60 frames per second. Keys past the end still play when the sequence loops past it or holds.")]
    public int Frames { get => s.Frames; set => s.Frames = Math.Clamp(value, 0, ushort.MaxValue); }

    [Category(C), Description("Still: one pose. Play once: stops on the last frame. Loop: repeats the whole length. Loop after intro: plays to the loop end, then repeats from the loop start.")]
    public Playback Playback
    {
        get => Classify(s);
        set
        {
            if (value == Playback.Custom) return;
            int start = LoopStart, end = Math.Max(LoopEnd, 1);
            s.Attrs.Clear();
            switch (value)
            {
                case Playback.Still: s.Attrs.Add(new FairyAnime.Attr { Frame = 0, Type = 8 }); break;
                case Playback.PlayOnce: s.Attrs.Add(new FairyAnime.Attr { Frame = s.Frames, Type = 8 }); break;
                case Playback.Loop:
                    s.Attrs.Add(new FairyAnime.Attr { Frame = 0, Type = 1 });
                    s.Attrs.Add(new FairyAnime.Attr { Frame = s.Frames > 0 ? s.Frames : end, Type = 2 });
                    break;
                case Playback.LoopAfterIntro:
                    if (start <= 0) start = Math.Min(10, Math.Max(0, (s.Frames > 0 ? s.Frames : end) - 1));
                    s.Attrs.Add(new FairyAnime.Attr { Frame = start, Type = 1 });
                    s.Attrs.Add(new FairyAnime.Attr { Frame = Math.Max(start + 1, s.Frames > 0 ? s.Frames : end), Type = 2 });
                    break;
            }
        }
    }

    [Category(C), DisplayName("Loop start"), Description("Frame the loop goes back to.")]
    public int LoopStart
    {
        get => s.Attrs.FirstOrDefault(a => a.Type == 1)?.Frame ?? 0;
        set { if (s.Attrs.FirstOrDefault(a => a.Type == 1) is { } a) a.Frame = Math.Max(0, value); }
    }

    [Category(C), DisplayName("Loop end"), Description("Frame at which playback jumps back to the loop start.")]
    public int LoopEnd
    {
        get => s.Attrs.FirstOrDefault(a => a.Type == 2)?.Frame ?? s.Frames;
        set { if (s.Attrs.FirstOrDefault(a => a.Type == 2) is { } a) a.Frame = Math.Max(0, value); }
    }

    [Category("Advanced"), DisplayName("Attributes"),
     Description("Raw list, \"frame kind [loops id]\" separated by ';'. Kinds: start (loop start), end (loop end), pause, stop, skipend; or a number. Loops: 0 = forever.")]
    public string AttributesText
    {
        get => string.Join("; ", s.Attrs.Select(a => $"{a.Frame} {AttrName(a.Type)}" + (a.LoopCount != 0 || a.LoopId != 0 ? $" {a.LoopCount} {a.LoopId}" : "")));
        set
        {
            var list = new List<FairyAnime.Attr>();
            foreach (var part in (value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var t = part.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (t.Length < 2 || !int.TryParse(t[0], out int f)) throw new FormatException($"\"{part}\": expected \"frame kind\"");
                int kind = t[1].ToLowerInvariant() switch
                {
                    "start" => 1, "end" => 2, "pause" => 4, "stop" => 8, "skipend" => 16,
                    var x when int.TryParse(x, out int k) => k,
                    _ => throw new FormatException($"\"{t[1]}\": unknown kind"),
                };
                list.Add(new FairyAnime.Attr
                {
                    Frame = f, Type = kind,
                    LoopCount = t.Length > 2 ? int.Parse(t[2]) : 0, LoopId = t.Length > 3 ? int.Parse(t[3]) : 0,
                });
            }
            s.Attrs.Clear(); s.Attrs.AddRange(list.OrderBy(a => a.Frame));
        }
    }

    [Category("Advanced"), DisplayName("Draw requests"), Description("FairyAnmSeqInfo.rqLayers as stored. Usually the number of layers.")]
    public int RqLayers { get => s.RqLayers; set => s.RqLayers = Math.Clamp(value, 0, ushort.MaxValue); }

    [Category("Advanced"), DisplayName("Layers"), Description("Number of layers in this sequence.")]
    public int LayerCount => s.Layers.Count;

    public static string AttrName(int t) => t switch { 1 => "start", 2 => "end", 4 => "pause", 8 => "stop", 16 => "skipend", _ => t.ToString() };

    public static Playback Classify(FairyAnime.Seq s)
    {
        var a = s.Attrs;
        if (a.Count == 1 && a[0].Type == 8) return a[0].Frame == 0 && s.Frames == 0 ? Playback.Still : Playback.PlayOnce;
        if (a.Count == 2 && a[0].Type == 1 && a[1].Type == 2 && a[0].LoopCount == 0 && a[1].LoopCount == 0)
            return a[0].Frame == 0 ? Playback.Loop : Playback.LoopAfterIntro;
        return Playback.Custom;
    }
}

public sealed class LayerProxy
{
    readonly FairyAnime.Layer l;
    public LayerProxy(FairyAnime.Layer l) { this.l = l; }

    [Category("Layer"), Description("Up to 8 characters. Scripts can find layers by name (AnimeGetLayer), so keep the names of the game's layers.")]
    public string Name
    {
        get => l.Name;
        set
        {
            var v = value ?? "";
            if (System.Text.Encoding.Latin1.GetByteCount(v) > 8) throw new ArgumentException("at most 8 characters");
            l.Name = v;
        }
    }

    [Category("Layer"), DisplayName("Keys")] public int KeyCount => l.Keys.Count;
    [Category("Layer"), DisplayName("Children")] public int ChildCount => l.Children.Count;
}

/// <summary>One keyframe. Several can be edited at once (the grid sets each).</summary>
public sealed class KeyProxy
{
    readonly FairyAnime.Key k;
    readonly IAnimeEditContext ctx;
    public KeyProxy(FairyAnime.Key k, IAnimeEditContext ctx) { this.k = k; this.ctx = ctx; }
    [Browsable(false)] public FairyAnime.Key Key => k;
    [Browsable(false)] public IAnimeEditContext Context => ctx;

    const string CT = "1. Timing", CP = "2. Picture", CX = "3. Transform", CC = "4. Colour", CO = "5. Other";

    [Category(CT), Description("Frame this key takes effect (60 per second). Keys of a layer stay in frame order.")]
    public uint Frame { get => k.Frame; set => k.Frame = value; }
    [Category(CT), Description("How the values move towards the next key of the layer. Hold: jump at the next key. As parent: whatever the parent layer's current key uses.")]
    public Easing Easing { get => (Easing)k.Lerp; set => k.Lerp = (byte)value; }
    [Category(CT), DisplayName("Ease strength"), Description("Curve steepness for the ease and exponential modes (the game's own keys use 0-50, mostly 10 or 20).")]
    public ushort EaseStrength { get => k.LerpLevel; set => k.LerpLevel = value; }

    [Category(CP), Editor(typeof(ResourceEditor), typeof(UITypeEditor)), TypeConverter(typeof(ReadOnlyTextConverter)),
     Description("What the layer draws: a region of a texture of this bank, another anime (played inside this one), or nothing (a pure transform for its children). Click ... to choose.")]
    public string Resource { get => ctx.Describe(k.ResId); set { } }
    [Category(CP), DisplayName("Resource ID"), Description("Raw resource ID: an entry index (anime, group) or, from the bank's texture base up, a texture. -1 = none.")]
    public int ResId { get => k.ResId; set => k.ResId = value; }
    [Category(CP), DisplayName("Source X"), Description("Texture region, in texture pixels. For a nested anime: the seq it plays.")] public float U { get => k.U; set => k.U = value; }
    [Category(CP), DisplayName("Source Y"), Description("For a nested anime: the frame it starts at.")] public float V { get => k.V; set => k.V = value; }
    [Category(CP), DisplayName("Source width"), Description("For a nested anime: non-zero = it keeps its own clock across our keys and loops.")] public float W { get => k.W; set => k.W = value; }
    [Category(CP), DisplayName("Source height"), Description("For a nested anime: non-zero = mix its draw order with ours.")] public float H { get => k.H; set => k.H = value; }
    [Category(CP), DisplayName("Flip X")] public bool FlipX { get => k.FlipX; set => k.FlipX = value; }
    [Category(CP), DisplayName("Flip Y")] public bool FlipY { get => k.FlipY; set => k.FlipY = value; }
    [Category(CP), DisplayName("Repeat texture"), Description("Wrap the texture instead of clamping it, for regions larger than the texture.")]
    public bool Repeat { get => k.TexWrap == 1; set => k.TexWrap = (byte)(value ? 1 : 0); }
    [Category(CP), DisplayName("Blend")] public KeyBlend Blend { get => (KeyBlend)k.Blend; set => k.Blend = (byte)value; }
    [Category(CP), DisplayName("Draw order"), Description("Sprites are drawn lowest first.")] public short Prio { get => k.Prio; set => k.Prio = value; }
    [Category(CP), DisplayName("Fixed source"), Description("Do not ease the texture region (and pivot) towards the next key: jump instead.")]
    public bool FixedSource { get => k.TexLerpNg != 0; set => k.TexLerpNg = (byte)(value ? 1 : 0); }
    [Category(CP), DisplayName("Texture filter")] public byte TexFilter { get => k.TexFilter; set => k.TexFilter = value; }

    [Category(CX), DisplayName("Position X"), Description("Relative to the parent layer. Anime y points down.")] public float PosX { get => k.PosX; set => k.PosX = value; }
    [Category(CX), DisplayName("Position Y")] public float PosY { get => k.PosY; set => k.PosY = value; }
    [Category(CX), DisplayName("Pivot X"), Description("Point of the picture (in its own pixels) that sits on the position, and that it scales and turns about.")]
    public float CenterX { get => k.CenterX; set => k.CenterX = value; }
    [Category(CX), DisplayName("Pivot Y")] public float CenterY { get => k.CenterY; set => k.CenterY = value; }
    [Category(CX), DisplayName("Scale X")] public float ScaleX { get => k.ScaleX; set => k.ScaleX = value; }
    [Category(CX), DisplayName("Scale Y")] public float ScaleY { get => k.ScaleY; set => k.ScaleY = value; }
    [Category(CX), DisplayName("Rotation (degrees)"), Description("Clockwise on screen.")]
    public float Rotation { get => (float)Math.Round(k.RotZ * 180 / MathF.PI, 4); set => k.RotZ = value * MathF.PI / 180; }

    [Category(CC), DisplayName("Colour"), Description("Multiplies the picture, all four corners at once (each keeps its own opacity).")]
    public Color Tint
    {
        get { var c = k.Color(0); return Color.FromArgb(255, B(c.X), B(c.Y), B(c.Z)); }
        set { for (int i = 0; i < 4; i++) { var c = k.Color(i); k.SetColor(i, new Vector4(value.R / 255f, value.G / 255f, value.B / 255f, c.W)); } }
    }
    [Category(CC), DisplayName("Opacity"), Description("0 to 1, all four corners.")]
    public float Opacity
    {
        get => (float)Math.Round(Enumerable.Range(0, 4).Average(i => k.Color(i).W), 4);
        set { for (int i = 0; i < 4; i++) { var c = k.Color(i); k.SetColor(i, c with { W = Math.Clamp(value, 0, 1) }); } }
    }
    [Category(CC), DisplayName("Corners"), Description("r g b a of the top-left, top-right, bottom-left, bottom-right corners, 0 to 1, separated by ';'.")]
    public string Corners
    {
        get => string.Join("; ", Enumerable.Range(0, 4).Select(i => { var c = k.Color(i); return string.Join(" ", new[] { c.X, c.Y, c.Z, c.W }.Select(f => f.ToString("0.###", CultureInfo.InvariantCulture))); }));
        set
        {
            var parts = (value ?? "").Split(';', StringSplitOptions.TrimEntries);
            if (parts.Length != 4) throw new FormatException("four corners separated by ';'");
            var cs = parts.Select(p => p.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(x => float.Parse(x, CultureInfo.InvariantCulture)).ToArray()).ToArray();
            if (cs.Any(c => c.Length != 4)) throw new FormatException("each corner is r g b a");
            for (int i = 0; i < 4; i++) k.SetColor(i, new Vector4(cs[i][0], cs[i][1], cs[i][2], cs[i][3]));
        }
    }
    [Category(CC), DisplayName("Ignore parent colour"), Description("Do not multiply by the parent layer's colour.")]
    public bool OwnColour { get => k.ParentArgbNg != 0; set => k.ParentArgbNg = (byte)(value ? 1 : 0); }

    [Category(CO), Description("Text the game passes to the object's script when this key is reached, \"kind,argument\" (e.g. \"10,boss_cat_eye\" plays a sound, \"1,1300\"). Empty = none.")]
    public string Callback { get => k.Callback ?? ""; set => k.Callback = string.IsNullOrEmpty(value) ? null : value; }
    [Category(CO), DisplayName("Mesh"), Description("A mesh bends the key's picture over a grid of points. Edit the points with the mesh tool (T); Key > Add mesh grid makes one.")]
    public string Mesh => k.Mesh == null ? "none" : $"{BitConverter.ToInt32(k.Mesh, 0x520)} x {BitConverter.ToInt32(k.Mesh, 0x524)} grid";
    [Category(CO), DisplayName("Remove mesh"), Description("Set to drop this key's mesh (the picture becomes a flat quad).")]
    public bool RemoveMesh { get => false; set { if (value) k.Mesh = null; } }
    [Category(CO), DisplayName("Stencil use")] public byte MaskUse { get => k.MaskUse; set => k.MaskUse = value; }
    [Category(CO), DisplayName("Stencil set"), Description("2 = only writes the stencil mask, draws nothing.")] public byte MaskSet { get => k.MaskSet; set => k.MaskSet = value; }
    [Category(CO), DisplayName("Stencil value")] public byte MaskVal { get => k.MaskVal; set => k.MaskVal = value; }
    [Category(CO), DisplayName("Hit judge")] public byte Judge { get => k.Judge; set => k.Judge = value; }
    [Category(CO), DisplayName("Hit judge kind")] public byte JudgeKind { get => k.JudgeKind; set => k.JudgeKind = value; }
    [Category(CO), DisplayName("Palette")] public int Pltt { get => k.Pltt; set => k.Pltt = value; }
    [Category(CO), DisplayName("Image effect")] public byte ImageEffect { get => k.ImageEffectType; set => k.ImageEffectType = value; }
    [Category(CO), DisplayName("Image effect influence")] public float Influence { get => k.Influence; set => k.Influence = value; }

    static int B(float f) => (int)Math.Clamp(MathF.Round(f * 255), 0, 255);
}

/// <summary>Shows a string without letting it be typed over (the ... button does the editing).</summary>
public sealed class ReadOnlyTextConverter : StringConverter
{
    public override bool CanConvertFrom(ITypeDescriptorContext? c, Type t) => false;
}

/// <summary>The ... button of <see cref="KeyProxy.Resource"/>: texture/region picker. Applies to every selected key.</summary>
public sealed class ResourceEditor : UITypeEditor
{
    public override UITypeEditorEditStyle GetEditStyle(ITypeDescriptorContext? context) => UITypeEditorEditStyle.Modal;

    public override object? EditValue(ITypeDescriptorContext? context, IServiceProvider provider, object? value)
    {
        var proxies = context?.Instance switch
        {
            KeyProxy p => new[] { p },
            object[] arr => arr.OfType<KeyProxy>().ToArray(),
            _ => Array.Empty<KeyProxy>(),
        };
        if (proxies.Length == 0) return value;
        var first = proxies[0];
        using var dlg = new TexturePicker(first.Context, first.Key.ResId, new RectangleF(first.Key.U, first.Key.V, first.Key.W, first.Key.H));
        if (dlg.ShowDialog() != DialogResult.OK) return value;
        foreach (var p in proxies)
        {
            p.Key.ResId = dlg.ResId;
            if (dlg.PickedRegion is { } r)
            {
                p.Key.U = r.X; p.Key.V = r.Y; p.Key.W = r.Width; p.Key.H = r.Height;
                if (dlg.CentrePivot) { p.Key.CenterX = r.Width / 2; p.Key.CenterY = r.Height / 2; }
            }
        }
        return first.Context.Describe(dlg.ResId);
    }
}
