using System.Numerics;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

/// <summary>One draggable thing a script argument puts on the map. Geometry only; MapView draws it.</summary>
public sealed record ScriptHandle(int Slot, GizmoDef Def, Vector2 Origin, Vector2 Tip, float BaseAngle, float Angle, string Text);

public static class ScriptGizmos
{
    public const float RingRadius = 90;     // screen pixels: outside the transform gizmo's ring

    static int Index(StageRecord r, int slot, string? name)
    {
        if (name != null)
            for (int i = 0; i < StageRecord.ArgCount; i++)
                if (r.Arg(slot, i).Name == name) return i;
        return -1;
    }

    static double Value(StageRecord r, int slot, string? name) => Index(r, slot, name) is >= 0 and var i ? r.Arg(slot, i).Value : 0;

    public static StageRecord? Target(StageRecord r, int slot, string arg, Func<uint, StageRecord?> find)
    {
        if (arg == "self") return r;
        return ScriptDefs.Current.Arg(r.ScriptName(slot), arg)?.RefId(Value(r, slot, arg)) is { } id ? find(id) : null;
    }

    /// <summary>Where a rotation argument's 0 points on screen, degrees clockwise from right.</summary>
    public static float ZeroAngle(StageRecord r, GizmoDef g) => (g.Base == "self" ? r.Rotation : 0) + g.Zero;

    /// <summary>From a record's position to its middle: an area's position is usually one of its corners.</summary>
    static Vector2 ToMiddle(StageRecord r) => r.Kind is not (2 or 7) || !r.HasQuad ? Vector2.Zero
        : Vector2.TransformNormal(new QuadEdit(r).Centre, Matrix3x2.CreateRotation((r.Kind == 2 ? r.Rotation : 0) * MathF.PI / 180));

    /// <param name="posOf">where a record is shown in the world (parallax included)</param>
    /// <param name="zoom">screen pixels per world unit: vectors and rings keep their size on screen</param>
    public static List<ScriptHandle> For(StageRecord r, Func<uint, StageRecord?> find, Func<StageRecord, Vector2> posOf, float zoom, ScriptDefs? defs = null)
    {
        var list = new List<ScriptHandle>();
        for (int s = 0; s < StageRecord.ScriptCount; s++)
        {
            if ((defs ?? ScriptDefs.Current).Find(r.ScriptName(s)) is not { } d) continue;
            foreach (var g in d.Gizmos)
            {
                // nothing to move if the record doesn't have the argument
                if (Index(r, s, g.X) < 0 && Index(r, s, g.Y) < 0 && Index(r, s, g.Angle) < 0) continue;
                var v = new Vector2((float)Value(r, s, g.X) * g.ScaleX, (float)Value(r, s, g.Y) * g.ScaleY);
                string text = string.Join(", ", new[] { g.X, g.Y, g.Angle }.Where(n => Index(r, s, n) >= 0).Select(n => $"{n} {Value(r, s, n):0.##}"));
                Vector2 own = posOf(r), mid = own + ToMiddle(r);
                switch (g.Type)
                {
                    case "offset":
                        if (Target(r, s, g.Origin, find) is not { } o) break;
                        list.Add(new(s, g, posOf(o), posOf(o) + v, 0, 0, text));
                        break;
                    case "point":
                        list.Add(new(s, g, own, new(Index(r, s, g.X) >= 0 ? v.X : own.X, Index(r, s, g.Y) >= 0 ? v.Y : own.Y), 0, 0, text));
                        break;
                    case "vector":
                        list.Add(new(s, g, mid, mid + v * (g.Length / zoom), 0, 0, text));
                        break;
                    case "rotation":
                        float b = ZeroAngle(r, g), a = b + (float)Value(r, s, g.Angle) * g.Scale;
                        list.Add(new(s, g, mid, mid + Gizmo.Axes(a).X * (RingRadius / zoom), b, a, text));
                        break;
                }
            }
        }
        return list;
    }

    /// <summary>Set the arguments so that the handle ends up at <paramref name="to"/> (world).</summary>
    public static void Drag(StageRecord r, ScriptHandle h, Vector2 to, int snap, float zoom)
    {
        var g = h.Def;
        if (g.Type == "rotation")
        {
            var d = to - h.Origin;
            if (d.LengthSquared() < 1e-6f) return;
            int step = snap <= 1 ? 1 : 15;
            // keep full turns: continue from the angle at the start of the drag
            float now = MathF.Atan2(d.Y, d.X) * 180 / MathF.PI;
            float angle = h.Angle + MathF.IEEERemainder(now - h.Angle, 360);
            Set(g.Angle, MathF.Round(MathF.Round((angle - h.BaseAngle) / step) * step / g.Scale));
            return;
        }
        var v = to - (g.Type == "point" ? Vector2.Zero : h.Origin);
        if (g.Type == "vector") v *= zoom / g.Length;
        Set(g.X, MathF.Round(v.X / g.ScaleX / snap) * snap);
        Set(g.Y, MathF.Round(v.Y / g.ScaleY / snap) * snap);

        void Set(string? name, float value)
        {
            int i = Index(r, h.Slot, name);
            if (i >= 0) r.SetArg(h.Slot, i, name!, value == 0 ? 0 : value);     // no negative zero
        }
    }
}
