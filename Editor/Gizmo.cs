using System.Drawing;
using System.Drawing.Drawing2D;
using System.Numerics;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

public enum GizmoMode { Select, Move, Rotate, Scale }
public enum GizmoPart { None, X, Y, Both, Ring }

/// <summary>Screen-space look and hit testing of the transform gizmo. Axis = direction of the gizmo's X axis on screen.</summary>
public static class Gizmo
{
    public const float Arm = 72, RingRadius = 62, Grab = 7;

    public static (Vector2 X, Vector2 Y) Axes(float degrees)
    {
        float a = degrees * MathF.PI / 180;
        return (new(MathF.Cos(a), MathF.Sin(a)), new(-MathF.Sin(a), MathF.Cos(a)));
    }

    public static GizmoPart Hit(GizmoMode mode, Vector2 pivot, float axis, Vector2 p)
    {
        var d = p - pivot;
        if (mode == GizmoMode.Rotate) return Math.Abs(d.Length() - RingRadius) <= Grab ? GizmoPart.Ring : GizmoPart.None;
        if (mode is not (GizmoMode.Move or GizmoMode.Scale)) return GizmoPart.None;
        var (x, y) = Axes(axis);
        float px = Vector2.Dot(d, x), py = Vector2.Dot(d, y);
        if (Math.Abs(px) <= Grab + 1 && Math.Abs(py) <= Grab + 1) return GizmoPart.Both;
        if (px > 0 && px <= Arm + 10 && Math.Abs(py) <= Grab) return GizmoPart.X;
        if (py > 0 && py <= Arm + 10 && Math.Abs(px) <= Grab) return GizmoPart.Y;
        return GizmoPart.None;
    }

    public static void Draw(Graphics g, GizmoMode mode, Vector2 pivot, float axis, GizmoPart active)
    {
        Color C(GizmoPart part, Color normal) => part == active ? Color.White : normal;
        if (mode == GizmoMode.Rotate)
        {
            using var pen = new Pen(C(GizmoPart.Ring, Color.FromArgb(90, 190, 255)), 3);
            g.DrawEllipse(pen, pivot.X - RingRadius, pivot.Y - RingRadius, RingRadius * 2, RingRadius * 2);
            var tip = pivot + Axes(axis).X * RingRadius;
            g.DrawLine(pen, pivot.X, pivot.Y, tip.X, tip.Y);
            return;
        }
        if (mode == GizmoMode.Select) return;
        var (x, y) = Axes(axis);
        Arm_(x, C(GizmoPart.X, Color.FromArgb(255, 80, 80)));
        Arm_(y, C(GizmoPart.Y, Color.FromArgb(90, 230, 90)));
        using (var br = new SolidBrush(C(GizmoPart.Both, Color.FromArgb(255, 220, 70))))
            g.FillRectangle(br, pivot.X - 6, pivot.Y - 6, 12, 12);

        void Arm_(Vector2 dir, Color col)
        {
            var end = pivot + dir * Arm;
            using var pen = new Pen(col, 3);
            using var br = new SolidBrush(col);
            g.DrawLine(pen, pivot.X, pivot.Y, end.X, end.Y);
            if (mode == GizmoMode.Scale) { g.FillRectangle(br, end.X - 6, end.Y - 6, 12, 12); return; }
            var side = new Vector2(-dir.Y, dir.X) * 7;
            var tip = end + dir * 12;
            g.FillPolygon(br, new[] { new PointF(tip.X, tip.Y), new PointF(end.X + side.X, end.Y + side.Y), new PointF(end.X - side.X, end.Y - side.Y) });
        }
    }
}

/// <summary>Resizing a record's hit quad (0x38), in the record's own unscaled, unrotated space, relative to its position.</summary>
public sealed class QuadEdit
{
    readonly (int X, int Y)[] start;
    readonly bool[] far = new bool[8];      // per corner: x on the far side?, y on the far side?
    public bool IsRect { get; }
    readonly int x0, y0, x1, y1;

    public QuadEdit(StageRecord r)
    {
        start = Enumerable.Range(0, 4).Select(r.Corner).ToArray();
        x0 = start.Min(c => c.X); x1 = start.Max(c => c.X);
        y0 = start.Min(c => c.Y); y1 = start.Max(c => c.Y);
        IsRect = x0 < x1 && y0 < y1 && start.Distinct().Count() == 4
                 && start.All(c => (c.X == x0 || c.X == x1) && (c.Y == y0 || c.Y == y1));
        for (int i = 0; i < 4; i++) { far[i * 2] = start[i].X == x1; far[i * 2 + 1] = start[i].Y == y1; }
    }

    /// <summary>
    /// Scale that applies to the corners. The game multiplies every corner of an area by the record's scale (negative =
    /// mirrored) and then rotates about its position (exe 0x1b700); it does neither for the camera area and regions.
    /// </summary>
    public static Vector2 ScaleOf(StageRecord r)
    {
        if (r.Id <= 2 || r.Kind == 7) return Vector2.One;
        return new(r.ScaleX / 100f, r.ScaleY / 100f);
    }

    /// <summary>Corner space -> offset from the record's position.</summary>
    public static Matrix3x2 Matrix(StageRecord r)
    {
        var s = ScaleOf(r);
        return Matrix3x2.CreateScale(s) * Matrix3x2.CreateRotation((r.Id <= 2 || r.Kind == 7 ? 0 : r.Rotation) * MathF.PI / 180);
    }

    public Vector2 Centre => new((x0 + x1) / 2f, (y0 + y1) / 2f);

    /// <summary>Handles as (id, local point). Rect: id = column + 3*row (0..8 without 4). Otherwise: id = corner.</summary>
    public IEnumerable<(int Id, Vector2 P)> Handles()
    {
        if (!IsRect)
        {
            for (int i = 0; i < 4; i++) yield return (i, new(start[i].X, start[i].Y));
            yield break;
        }
        for (int row = 0; row < 3; row++)
            for (int col = 0; col < 3; col++)
                if (row != 1 || col != 1)
                    yield return (col + 3 * row, new(x0 + (x1 - x0) * col / 2f, y0 + (y1 - y0) * row / 2f));
    }

    /// <summary>Apply a handle drag of (dx, dy) local units from the start state.</summary>
    public void Drag(StageRecord r, int handle, int dx, int dy, bool fromCentre, int min)
    {
        if (!IsRect)
        {
            r.SetCorner(handle, start[handle].X + dx, start[handle].Y + dy);
            return;
        }
        var (nx0, nx1) = Side(handle % 3, x0, x1, dx);
        var (ny0, ny1) = Side(handle / 3, y0, y1, dy);
        for (int i = 0; i < 4; i++) r.SetCorner(i, far[i * 2] ? nx1 : nx0, far[i * 2 + 1] ? ny1 : ny0);

        (int, int) Side(int which, int a, int b, int d)
        {
            if (which == 1) return (a, b);
            min = Math.Min(min, b - a);             // an already tiny area must not jump bigger
            int limit = fromCentre ? (b - a - min) / 2 : b - a - min;
            if (which == 0)
            {
                d = Math.Min(d, limit);
                return (a + d, fromCentre ? b - d : b);
            }
            d = Math.Max(d, -limit);
            return (fromCentre ? a - d : a, b + d);
        }
    }

    /// <summary>Scale the quad about a local point. Factors must be positive, so the corner order never flips.</summary>
    public void Scale(StageRecord r, float sx, float sy, Vector2 about)
    {
        for (int i = 0; i < 4; i++)
            r.SetCorner(i, (int)MathF.Round(about.X + (start[i].X - about.X) * sx), (int)MathF.Round(about.Y + (start[i].Y - about.Y) * sy));
    }
}
