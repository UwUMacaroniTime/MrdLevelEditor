using System.Drawing;
using System.Drawing.Drawing2D;
using Blend = MrdLevelEditor.Formats.Blend;
using System.Drawing.Imaging;
using System.Numerics;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

/// <summary>Pannable/zoomable stage view. World coordinates are y-down like the screen.</summary>
public sealed class MapView : Control
{
    public StageFile? Stage { get; private set; }
    public SpriteCache? Sprites { get; set; }
    public HashSet<StageRecord> Selection { get; } = new();

    public bool[] LayerVisible { get; } = Enumerable.Repeat(true, 16).ToArray();
    public bool[] HitKindVisible { get; } = Enumerable.Repeat(true, StageRecord.HitKindNames.Length).ToArray();
    /// <summary>How opaque (0-255, record alpha included) a sprite must be under the cursor to be picked ahead of others.</summary>
    public int PickAlpha = 191;
    public bool ShowTiles = true, ShowActors = true, ShowAreas = true, ShowRuntime = false, ShowLabels = false, ShowSprites = true;
    public int Snap = 16;

    // ---- layers
    public bool[] LockedLayers { get; } = new bool[16];
    public int ActiveLayer = GameplayLayer;
    public bool IsLocked(StageRecord r) => r.Layer >= 0 && r.Layer < LockedLayers.Length && LockedLayers[r.Layer];
    /// <summary>May be clicked and changed on the map.</summary>
    public bool Editable(StageRecord r) => !IsLocked(r) && Passes(r) && !ScreenFixed(r);
    /// <summary>Layer visibility or locks changed: what can no longer be touched is no longer selected.</summary>
    public void LayersChanged()
    {
        if (Selection.RemoveWhere(r => !Editable(r)) > 0) SelectionChanged?.Invoke();
        Invalidate();
    }

    // ---- names and groups
    public Companion Meta { get; private set; } = new();
    /// <summary>The group being edited from inside: its members are picked one by one.</summary>
    public ObjectGroup? Entered { get; private set; }
    public event Action<string>? Message;

    public void EnterGroup(ObjectGroup? g)
    {
        if (Entered == g) return;
        Entered = g;
        Message?.Invoke(g == null ? "" : $"Inside group \"{g.Name}\" (Esc to leave)");
        Invalidate();
    }

    /// <summary>The group a click on this record selects as a whole, or null for the record alone.</summary>
    public ObjectGroup? UnitGroup(StageRecord r)
    {
        ObjectGroup? best = null;
        foreach (var g in Meta.GroupOf(r)?.Chain() ?? Enumerable.Empty<ObjectGroup>())
        {
            if (g == Entered) return best;
            best = g;
        }
        return best;        // not inside the entered group: the outermost one
    }

    bool InsideEntered(StageRecord r) => Entered == null || Meta.IsIn(r, Entered);

    /// <summary>Everything a click on this record selects.</summary>
    public List<StageRecord> UnitOf(StageRecord r)
    {
        if (Stage == null || UnitGroup(r) is not { } g) return new() { r };
        var all = Meta.Members(Stage, g).ToList();
        var can = all.Where(Editable).ToList();
        if (can.Count < all.Count) Message?.Invoke($"{all.Count - can.Count} object(s) of \"{g.Name}\" are locked or hidden, so they are not selected");
        return can.Contains(r) ? can : new() { r };
    }

    public event Action? SelectionChanged;
    public event Action<List<(StageRecord R, int OldX, int OldY, int NewX, int NewY)>>? MoveCommitted;
    public event Action<PointF>? CursorWorld;

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button != MouseButtons.Left || Stage == null || pickedOnLastPress) return;
        Open(e.Location);
    }

    /// <summary>Double click: go into the group under the point. False if there is none.</summary>
    public bool Open(Point p)
    {
        var (solid, faint) = HitsAt(p);
        var hits = solid.Count > 0 ? solid : faint;
        var hit = hits.FirstOrDefault(Selection.Contains) ?? hits.FirstOrDefault();
        if (hit == null || UnitGroup(hit) is not { } g) return false;
        CancelDrag();
        EnterGroup(g);
        Selection.Clear();
        foreach (var r in UnitOf(hit)) Selection.Add(r);
        SelectionChanged?.Invoke();
        Invalidate();
        return true;
    }

    float zoom = 0.1f;
    PointF pan;                       // world coord at screen (0,0)
    List<StageRecord> order = new();

    Point mouseDown, lastMouse;
    enum Drag { None, Pan, Move, Band, Gizmo, Resize, Script }
    Drag drag;
    List<(StageRecord R, int X, int Y)> moveStart = new();
    Rectangle band;

    public MapView()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Color.FromArgb(28, 28, 36);
        SetStyle(ControlStyles.Selectable, true);
        TabStop = true;
        AllowDrop = true;
    }

    // ---- transform gizmo and area handles
    GizmoMode gizmoMode = GizmoMode.Move;
    GizmoPart part;                                         // being dragged
    Vector2 dragPivot;                                      // world
    float dragAxis;
    GizmoMode dragMode;
    List<(StageRecord R, byte[] Before, QuadEdit Quad)> snapshot = new();
    int resizeHandle;
    public event Action<List<(StageRecord R, byte[] Before)>, string>? EditCommitted;

    public GizmoMode GizmoMode
    {
        get => gizmoMode;
        set { if (drag == Drag.None) { gizmoMode = value; Invalidate(); } }
    }

    static bool IsArea(StageRecord r) => r.Kind is 2 or 7 || r.Id == 1;
    /// <summary>The game ignores rotation and scale on the camera area, player start and regions.</summary>
    static bool CanTransform(StageRecord r) => r.Id > 2 && r.Kind != 7;
    static float QuadRotation(StageRecord r) => CanTransform(r) ? r.Rotation : 0;

    List<StageRecord> GizmoTargets() => Selection.Where(Editable).ToList();

    StageRecord? ResizeTarget()
    {
        if (!ShowAreas || Selection.Count != 1) return null;
        var r = Selection.First();
        return IsArea(r) && r.HasQuad && Editable(r) ? r : null;
    }

    /// <summary>What the gizmo acts on: mode, pivot (world) and axis angle. Null = nothing to show.</summary>
    (GizmoMode Mode, Vector2 Pivot, float Axis)? GizmoState()
    {
        if (gizmoMode == GizmoMode.Select) return null;
        if (drag == Drag.Gizmo && dragMode != GizmoMode.Move) return (dragMode, dragPivot, dragMode == GizmoMode.Rotate && snapshot.Count == 1 ? snapshot[0].R.Rotation : dragAxis);
        var t = GizmoTargets();
        if (t.Count == 0) return null;
        var mode = gizmoMode;
        if (mode != GizmoMode.Move)
        {
            var can = t.Where(CanTransform).ToList();
            if (can.Count == 0) mode = GizmoMode.Move; else t = can;
        }
        if (t.Count == 1)
        {
            var r = t[0];
            // an area's position is usually one of its corners: keep the arms clear of that handle, but rotate about the real origin
            var pivot = PosOf(r);
            if (IsArea(r) && r.HasQuad && mode != GizmoMode.Rotate)
                pivot += Vector2.TransformNormal(new QuadEdit(r).Centre, QuadEdit.Matrix(r));
            return (mode, pivot, mode == GizmoMode.Move ? 0 : r.Rotation);
        }
        return (mode, new((t.Min(r => r.X) + t.Max(r => r.X)) / 2f, (t.Min(r => r.Y) + t.Max(r => r.Y)) / 2f), 0);
    }

    GizmoPart GizmoHit(Point p) =>
        GizmoState() is { } s ? Gizmo.Hit(s.Mode, ToScreen(s.Pivot.X, s.Pivot.Y), s.Axis, new(p.X, p.Y)) : GizmoPart.None;

    IEnumerable<(int Id, Vector2 P)> ScreenHandles(StageRecord r)
    {
        var q = new QuadEdit(r);
        var m = QuadMatrix(r);
        var all = q.Handles().Select(h => (h.Id, P: Vector2.Transform(h.P, m))).ToList();
        if (!q.IsRect) return all;
        // no room for edge handles on a short side
        float w = Vector2.Distance(all[0].P, all[2].P), h = Vector2.Distance(all[0].P, all[5].P);
        return all.Where(x => !(x.Id is 1 or 7 && w < 36) && !(x.Id is 3 or 5 && h < 36));
    }

    int HandleHit(Point p)
    {
        if (ResizeTarget() is not { } r) return -1;
        foreach (var h in ScreenHandles(r))
            if (Math.Abs(h.P.X - p.X) <= 6 && Math.Abs(h.P.Y - p.Y) <= 6) return h.Id;
        return -1;
    }

    void Snapshot(IEnumerable<StageRecord> recs) =>
        snapshot = recs.Select(r => (r, (byte[])r.Data.Clone(), new QuadEdit(r))).ToList();

    void Restore() { foreach (var (r, b, _) in snapshot) b.CopyTo(r.Data, 0); }

    static Vector2 Rotate(Vector2 v, float degrees) => Vector2.TransformNormal(v, Matrix3x2.CreateRotation(degrees * MathF.PI / 180));

    void DragGizmo(Point p, bool shift)
    {
        Restore();      // always work from the start state so rounding can't build up
        var world = new Vector2(p.X, p.Y) / zoom + new Vector2(pan.X, pan.Y);
        var from = new Vector2(mouseDown.X, mouseDown.Y) / zoom + new Vector2(pan.X, pan.Y);
        if (dragMode == GizmoMode.Move)
        {
            int sn = shift ? 1 : Math.Max(1, Snap);
            int dx = part == GizmoPart.Y ? 0 : (int)MathF.Round((world.X - from.X) / sn) * sn;
            int dy = part == GizmoPart.X ? 0 : (int)MathF.Round((world.Y - from.Y) / sn) * sn;
            foreach (var (r, _, _) in snapshot) { r.X += dx; r.Y += dy; }
        }
        else if (dragMode == GizmoMode.Rotate)
        {
            Vector2 a = from - dragPivot, b = world - dragPivot;
            int step = shift ? 1 : 15;
            float deg = (MathF.Atan2(b.Y, b.X) - MathF.Atan2(a.Y, a.X)) * 180 / MathF.PI;
            int d = (int)MathF.Round(MathF.IEEERemainder(deg, 360) / step) * step;
            if (d == 0) return;
            foreach (var (r, _, _) in snapshot)
            {
                r.Rotation = (r.Rotation + d) % 360;
                if (snapshot.Count == 1) continue;
                var v = dragPivot + Rotate(new Vector2(r.X, r.Y) - dragPivot, d);
                r.X = (int)MathF.Round(v.X); r.Y = (int)MathF.Round(v.Y);
            }
        }
        else
        {
            var (ax, ay) = Gizmo.Axes(dragAxis);
            float Along(Vector2 axis)
            {
                float s = Vector2.Dot(from - dragPivot, axis);
                return Math.Abs(s) < 1e-3f ? 1 : Vector2.Dot(world - dragPivot, axis) / s;
            }
            float uniform = 1 + ((p.X - mouseDown.X) - (p.Y - mouseDown.Y)) / 100f;
            float Step(float f)
            {
                float st = shift ? .01f : .05f;
                float v = MathF.Round(f / st) * st;
                return Math.Abs(v) < st / 2 ? (f < 0 ? -st : st) : v;
            }
            float fx = part == GizmoPart.Y ? 1 : Step(part == GizmoPart.X ? Along(ax) : uniform);
            float fy = part == GizmoPart.X ? 1 : Step(part == GizmoPart.Y ? Along(ay) : uniform);
            foreach (var (r, _, q) in snapshot)
            {
                bool multi = snapshot.Count > 1;
                if (multi)
                {
                    var v = dragPivot + (new Vector2(r.X, r.Y) - dragPivot) * new Vector2(fx, fy);
                    r.X = (int)MathF.Round(v.X); r.Y = (int)MathF.Round(v.Y);
                }
                float sx = fx, sy = fy;
                if (multi && Math.Abs(MathF.IEEERemainder(r.Rotation, 180)) > 45) (sx, sy) = (sy, sx);   // lying on its side
                if (r.Kind == 2) q.Scale(r, Math.Max(.01f, Math.Abs(sx)), Math.Max(.01f, Math.Abs(sy)), multi ? Vector2.Zero : q.Centre);
                else { r.ScaleX = Scaled(r.ScaleX, sx); r.ScaleY = Scaled(r.ScaleY, sy); }
            }
        }

        static int Scaled(int v, float f)
        {
            int n = (int)MathF.Round(v * f);
            return n != 0 || v == 0 ? n : Math.Sign(v) * (f < 0 ? -1 : 1);
        }
    }

    void DragResize(Point p, bool shift, bool alt)
    {
        Restore();
        var (r, _, q) = snapshot[0];
        var d = Rotate(new Vector2(p.X - mouseDown.X, p.Y - mouseDown.Y) / zoom, -QuadRotation(r));
        int sn = shift ? 1 : Math.Max(1, Snap);
        // snap to the size seen on the map, then take the record's scale out again
        var s = QuadEdit.ScaleOf(r);
        int Local(float v, float scale) => Math.Abs(scale) < 0.005f ? 0 : (int)MathF.Round(MathF.Round(v / sn) * sn / scale);
        q.Drag(r, resizeHandle, Local(d.X, s.X), Local(d.Y, s.Y), alt, sn);
    }

    /// <summary>Esc: put everything back as it was before the current drag.</summary>
    public bool CancelDrag()
    {
        if (Picking) { EndPick(null); return true; }
        if (drag is Drag.Gizmo or Drag.Resize or Drag.Script) Restore();
        else if (drag == Drag.Move) foreach (var (r, x, y) in moveStart) { r.X = x; r.Y = y; }
        else return false;
        drag = Drag.None; part = GizmoPart.None; snapshot = new(); scriptDrag = null;
        Invalidate();
        return true;
    }

    void DrawGizmo(Graphics g)
    {
        if (GizmoState() is { } s)
            Gizmo.Draw(g, s.Mode, ToScreen(s.Pivot.X, s.Pivot.Y), s.Axis, part);
        if (ResizeTarget() is { } r)
            foreach (var h in ScreenHandles(r))
            {
                g.FillRectangle(Brushes.White, h.P.X - 5, h.P.Y - 5, 10, 10);
                g.DrawRectangle(Pens.Black, h.P.X - 5, h.P.Y - 5, 10, 10);
            }
    }

    // ---- script arguments: references and handles
    public bool ShowScriptRefs = true, ShowScriptGizmos = true;
    readonly Dictionary<uint, List<(StageRecord From, ArgDef Def)>> incoming = new();
    ScriptHandle? scriptDrag;
    Action<StageRecord?>? pick;
    bool pickedOnLastPress;         // so the second half of a double click doesn't open anything
    const int MaxArrows = 50;

    public bool Picking => pick != null;
    public IReadOnlyList<(StageRecord From, ArgDef Def)> IncomingRefs(uint id) =>
        incoming.TryGetValue(id, out var l) ? l : Array.Empty<(StageRecord, ArgDef)>();
    /// <summary>The first record with this ID, which is the one the game finds for references.</summary>
    public StageRecord? ById(uint id) => byId.GetValueOrDefault(id);

    /// <summary>The next click on an object goes to <paramref name="done"/> instead of selecting; null = cancelled.</summary>
    public void BeginPick(Action<StageRecord?> done)
    {
        EndPick(null);
        CancelDrag();
        pick = done;
        Cursor = Cursors.Cross;
        Focus();
        Invalidate();
    }

    public void CancelPick() => EndPick(null);

    void EndPick(StageRecord? r)
    {
        if (pick is not { } done) return;
        pick = null;
        Cursor = Cursors.Default;
        Invalidate();
        done(r);
    }

    StageRecord? ScriptTarget() => ShowScriptGizmos && Selection.Count == 1 && Selection.First() is var r && Editable(r) ? r : null;

    List<ScriptHandle> ScriptHandles() => ScriptTarget() is { } r ? ScriptGizmos.For(r, ById, PosOf, zoom) : new();

    /// <summary>Where the knob is drawn. A zero offset sits on the object itself, so it is moved clear of the move gizmo.</summary>
    Vector2 KnobAt(ScriptHandle h)
    {
        var t = ToScreen(h.Tip.X, h.Tip.Y);
        return Vector2.Distance(t, ToScreen(h.Origin.X, h.Origin.Y)) < 16 ? t + new Vector2(-24, 24) : t;
    }

    ScriptHandle? ScriptHit(Point p) =>
        ScriptHandles().FirstOrDefault(h => Vector2.Distance(KnobAt(h), new(p.X, p.Y)) <= 8);

    void DragScript(Point p, bool shift)
    {
        Restore();
        var h = scriptDrag!;
        var by = new Vector2(p.X - mouseDown.X, p.Y - mouseDown.Y) / zoom;
        if (by == Vector2.Zero) return;         // a click must not snap the value
        ScriptGizmos.Drag(snapshot[0].R, h, h.Tip + by, shift ? 1 : Math.Max(1, Snap), zoom);
    }

    static Color RefColor(ArgDef d)
    {
        try { if (d.Color.Length > 0) return ColorTranslator.FromHtml(d.Color); }
        catch (Exception) { /* not a colour: use the default (FromHtml wraps its errors in plain Exception) */ }
        return Color.FromArgb(255, 60, 60);
    }

    /// <summary>Where arrows meet an object: the middle of an area (its position is usually a corner).</summary>
    Vector2 RefPoint(StageRecord r)
    {
        if (!IsArea(r) || !r.HasQuad) return ScreenPos(r);
        var q = QuadScreen(r);
        return new(q.Average(p => p.X), q.Average(p => p.Y));
    }

    void DrawRefs(Graphics g)
    {
        int left = MaxArrows;
        using var font = new Font("Segoe UI", 8f);
        foreach (var r in Selection)
        {
            var from = RefPoint(r);
            int missing = 0;
            foreach (var group in RecordOps.RefsOf(r).GroupBy(x => x.Id))
            {
                if (left-- <= 0) return;
                var refs = group.ToList();
                var label = string.Join(", ", refs.Select(x => x.Def.Label.Length > 0 ? x.Def.Label : x.Def.Name).Distinct());
                if (ById(group.Key) is { } to) DrawArrow(g, font, from, RefPoint(to), RefColor(refs[0].Def), false, label);
                else
                {
                    using var pen = new Pen(Color.OrangeRed, 2);
                    var c = from + new Vector2(0, -24 - 18 * missing++);
                    g.DrawLine(pen, c.X - 6, c.Y - 6, c.X + 6, c.Y + 6); g.DrawLine(pen, c.X - 6, c.Y + 6, c.X + 6, c.Y - 6);
                    TextRenderer.DrawText(g, $"missing {group.Key} ({label})", font, new Point((int)c.X + 10, (int)c.Y - 8), Color.OrangeRed);
                }
            }
            if (ById(r.Id) != r) continue;       // a duplicate ID: references reach the other one
            foreach (var (source, def) in IncomingRefs(r.Id).DistinctBy(x => x.From))
            {
                if (source == r || Selection.Contains(source)) continue;     // already drawn as outgoing
                if (left-- <= 0) return;
                DrawArrow(g, font, RefPoint(source), from, Color.FromArgb(150, RefColor(def)), true, $"{source.Id}");
            }
        }
    }

    void DrawArrow(Graphics g, Font font, Vector2 a, Vector2 b, Color col, bool dashed, string label)
    {
        using var pen = new Pen(col, dashed ? 1.5f : 2.5f);
        if (dashed) pen.DashStyle = DashStyle.Dash;
        var d = b - a;
        float len = d.Length();
        Vector2 text;
        if (len < 12)
        {
            g.DrawEllipse(pen, a.X - 14, a.Y - 34, 28, 28);
            text = a + new Vector2(16, -30);
        }
        else
        {
            d /= len;
            var tip = b - d * 8;
            var side = new Vector2(-d.Y, d.X) * 6;
            var back = tip - d * 12;
            g.DrawLine(pen, a.X, a.Y, back.X, back.Y);
            using var br = new SolidBrush(col);
            g.FillPolygon(br, new[] { new PointF(tip.X, tip.Y), new PointF(back.X + side.X, back.Y + side.Y), new PointF(back.X - side.X, back.Y - side.Y) });
            text = (a + b) / 2 + new Vector2(4, 4);
        }
        if (label.Length > 0) TextRenderer.DrawText(g, label, font, new Point((int)text.X, (int)text.Y), Color.FromArgb(255, col), BackColor);
    }

    void DrawScriptHandles(Graphics g)
    {
        var handles = ScriptHandles();
        if (handles.Count == 0) return;
        var r = ScriptTarget()!;
        using var pen = new Pen(Color.FromArgb(80, 230, 230), 2);
        using var ghost = new Pen(Color.FromArgb(170, 80, 230, 230), 1) { DashStyle = DashStyle.Dash };
        using var font = new Font("Segoe UI", 8f);
        foreach (var h in handles)
        {
            Vector2 o = ToScreen(h.Origin.X, h.Origin.Y), t = ToScreen(h.Tip.X, h.Tip.Y), knob = KnobAt(h);
            if (h.Def.Type == "rotation")
            {
                float rad = ScriptGizmos.RingRadius, sweep = MathF.IEEERemainder(h.Angle - h.BaseAngle, 360);
                g.DrawEllipse(ghost, o.X - rad, o.Y - rad, rad * 2, rad * 2);
                if (Math.Abs(sweep) > .01f) g.DrawArc(pen, o.X - rad, o.Y - rad, rad * 2, rad * 2, h.BaseAngle, sweep);
                if (h.Def.Mirror)
                {
                    var flip = Gizmo.Axes(180 - h.Angle).X * rad;
                    g.DrawLine(ghost, o.X, o.Y, o.X + flip.X, o.Y + flip.Y);
                }
            }
            g.DrawLine(h.Def.Type == "point" ? ghost : pen, o.X, o.Y, knob.X, knob.Y);
            if (h.Def.Type is "offset" or "point")
            {
                // where the moved object ends up
                var moved = ScriptGizmos.Target(r, h.Slot, h.Def.Type == "offset" ? h.Def.Origin : "self", ById) ?? r;
                var b = ScreenBounds(moved);
                var by = t - ScreenPos(moved);
                g.DrawRectangle(ghost, b.X + by.X, b.Y + by.Y, b.Width, b.Height);
            }
            g.FillEllipse(Brushes.Black, knob.X - 7, knob.Y - 7, 14, 14);
            g.DrawEllipse(pen, knob.X - 6, knob.Y - 6, 12, 12);
            TextRenderer.DrawText(g, h.Text, font, new Point((int)knob.X + 10, (int)knob.Y + 6), Color.FromArgb(80, 230, 230), BackColor);
        }
    }

    // ---- dropping prefabs
    public const string PrefabFormat = "MrdLevelEditor.Prefab";
    public event Action<string, PointF>? PrefabDropped;
    public event Action<Point>? MenuRequested;
    protected override void OnDragEnter(DragEventArgs e)
    {
        e.Effect = Stage != null && e.Data?.GetDataPresent(PrefabFormat) == true ? DragDropEffects.Copy : DragDropEffects.None;
    }
    protected override void OnDragDrop(DragEventArgs e)
    {
        if (Stage != null && e.Data?.GetData(PrefabFormat) is string name)
        {
            Focus();
            PrefabDropped?.Invoke(name, SnapWorld(ToWorld(PointToClient(new Point(e.X, e.Y)))));
        }
    }

    public PointF SnapWorld(PointF p)
    {
        int s = Math.Max(1, Snap);
        return new(MathF.Round(p.X / s) * s, MathF.Round(p.Y / s) * s);
    }

    /// <summary>Where a paste should land: under the cursor if it is over the map, else the middle of the view.</summary>
    public PointF PasteTarget
    {
        get
        {
            var c = PointToClient(MousePosition);
            return SnapWorld(ClientRectangle.Contains(c) ? ToWorld(c) : ViewCenterWorld);
        }
    }

    public float Zoom => zoom;
    public (float X, float Y, float Zoom) CurrentView { get { var c = ViewCenterWorld; return (c.X, c.Y, zoom); } }

    public void SetStage(StageFile? s, Companion? meta = null)
    {
        Stage = s;
        Meta = meta ?? new();
        Entered = null;
        Meta.Locked.CopyTo(LockedLayers, 0);
        ActiveLayer = Meta.ActiveLayer;
        mapDb = MapDatabase.ForStage(s?.StageNumber ?? 0);
        Selection.Clear();
        moveStart = new(); drag = Drag.None; part = GizmoPart.None; snapshot = new(); scriptDrag = null;
        EndPick(null);
        RefreshOrder();
        FrameAll();
        SelectionChanged?.Invoke();
    }

    public void RefreshOrder()
    {
        byId.Clear(); incoming.Clear();
        if (Stage == null) { order = new(); Invalidate(); return; }
        foreach (var r in Stage.Records)
        {
            byId.TryAdd(r.Id, r);
            foreach (var x in RecordOps.RefsOf(r))
            {
                if (!incoming.TryGetValue(x.Id, out var from)) incoming[x.Id] = from = new();
                from.Add((r, x.Def));
            }
        }
        var idx = new Dictionary<StageRecord, int>();
        for (int i = 0; i < Stage.Records.Count; i++) idx[Stage.Records[i]] = i;
        order = Stage.Records.OrderBy(r => r.Layer).ThenBy(r => r.ZOffset).ThenBy(r => idx[r]).ToList();
        Selection.RemoveWhere(r => !idx.ContainsKey(r));
        if (Entered != null && !Stage.Records.Any(r => Meta.IsIn(r, Entered))) EnterGroup(null);
        Invalidate();
    }

    // ---------------------------------------------------------------- transforms

    Vector2 ToScreen(float wx, float wy) => new((wx - pan.X) * zoom, (wy - pan.Y) * zoom);
    PointF ToWorld(Point p) => new(p.X / zoom + pan.X, p.Y / zoom + pan.Y);
    Matrix3x2 WorldToScreen => Matrix3x2.CreateTranslation(-pan.X, -pan.Y) * Matrix3x2.CreateScale(zoom);

    // ---- parallax preview
    readonly Dictionary<uint, StageRecord> byId = new();
    MapDatabase mapDb = new();
    bool parallax;
    public const int GameplayLayer = 5;

    public bool Parallax
    {
        get => parallax;
        set
        {
            if (parallax == value) return;
            parallax = value;
            SelectionChanged?.Invoke();
            Invalidate();
        }
    }

    // ---- screen-space objects: backdrops and vignettes
    /// <summary>
    /// Records with "flat" set are drawn by the game in screen space (clsObject::SetIs3D(flat == 0)): x/y are pixels from the
    /// middle of a 1920x1080 screen. Only the parallax preview shows them that way, and
    /// they can't be clicked there; while editing they are ordinary objects at their own X/Y.
    /// </summary>
    public bool ScreenFixed(StageRecord r) =>
        parallax && r.Flat != 0 && r.Id > 2 && r.Kind is not (2 or 7);      // an area has nothing to draw, and its body is in the world

    /// <summary>Game screen pixels from the centre -> this view.</summary>
    Matrix3x2 ScreenFixedMatrix =>
        Matrix3x2.CreateScale(mapDb.ViewHeight * zoom / MapDatabase.ScreenHeight)
        * Matrix3x2.CreateTranslation(Width / 2f, Height / 2f);

    /// <summary>Zoom so that the whole of what the game shows just fits the view.</summary>
    public void GameZoom()
    {
        if (Width <= 0 || Height <= 0) return;
        var c = ViewCenterWorld;
        zoom = Math.Clamp(Math.Min(Width / mapDb.ViewWidth, Height / mapDb.ViewHeight), 0.002f, 8f);
        CenterOn(c.X, c.Y);
    }

    /// <summary>The edge of the game's screen, around the view centre.</summary>
    public RectangleF GameFrame
    {
        get
        {
            float w = mapDb.ViewWidth * zoom, h = mapDb.ViewHeight * zoom;
            return new((Width - w) / 2, (Height - h) / 2, w, h);
        }
    }

    float FactorOf(StageRecord r) => parallax && r.Flat == 0 ? mapDb.Factor(r.Layer) : 0;

    /// <summary>Records without an anchor (id 0 or missing) are anchored to the world origin.</summary>
    Vector2 AnchorOf(StageRecord r) => byId.TryGetValue(r.AnchorId, out var a) ? new(a.X, a.Y) : Vector2.Zero;

    /// <summary>
    /// The game scales an object at depth z about its anchor by k = (z+d)/d so that perspective leaves its size alone;
    /// what remains is a displacement of (camera - anchor) * z/(z+d).
    /// </summary>
    public Vector2 ShiftOf(StageRecord r)
    {
        float f = FactorOf(r);
        if (f == 0) return Vector2.Zero;
        return (new Vector2(pan.X + Width / 2f / zoom, pan.Y + Height / 2f / zoom) - AnchorOf(r)) * f;
    }

    Vector2 PosOf(StageRecord r) => new Vector2(r.X, r.Y) + ShiftOf(r);
    Vector2 ScreenPos(StageRecord r)
    {
        if (ScreenFixed(r)) return Vector2.Transform(new Vector2(r.X, r.Y), ScreenFixedMatrix);
        var p = PosOf(r);
        return ToScreen(p.X, p.Y);
    }

    /// <summary>Camera position at which the object appears in the middle of the view.</summary>
    Vector2 FocusOf(StageRecord r)
    {
        float f = FactorOf(r);
        return (new Vector2(r.X, r.Y) - AnchorOf(r) * f) / (1 - f);
    }

    /// <summary>Object space -> screen.</summary>
    Matrix3x2 ObjMatrix(StageRecord r) =>
        Matrix3x2.CreateScale(r.ScaleX / 100f, r.ScaleY / 100f)
        * Matrix3x2.CreateRotation(r.Rotation * MathF.PI / 180f)
        * (ScreenFixed(r) ? Matrix3x2.CreateTranslation(r.X, r.Y) * ScreenFixedMatrix : Matrix3x2.CreateTranslation(PosOf(r)) * WorldToScreen);

    bool Passes(StageRecord r)
    {
        if (r.Layer >= 0 && r.Layer < LayerVisible.Length && !LayerVisible[r.Layer]) return false;
        if (r.HitKind >= 0 && r.HitKind < HitKindVisible.Length && !HitKindVisible[r.HitKind]) return false;
        if (!r.SpawnOnLoad && !ShowRuntime) return false;
        if (r.Kind == 6 && !ShowTiles) return false;
        if (r.Kind == 1 && !ShowActors) return false;
        if ((r.Kind == 2 || r.Kind == 7) && !ShowAreas && string.IsNullOrEmpty(r.AnimeName)) return false;
        return true;
    }

    SpriteImage? SpriteOf(StageRecord r)
    {
        if (!ShowSprites || Sprites == null || string.IsNullOrEmpty(r.AnimeName)) return null;
        return Sprites.TryGet(r.AnimeName, r.Seq, out var img) ? img : null;
    }

    /// <summary>
    /// The full-resolution picture instead, once it is ready, if the base one would be shown magnified.
    /// <paramref name="m"/> maps sprite units to the screen; both pictures put their origin at the same point.
    /// </summary>
    SpriteImage DetailOf(StageRecord r, SpriteImage si, Matrix3x2 m)
    {
        if (!si.Reduced || Sprites == null) return si;
        float screenPerUnit = MathF.Max(MathF.Sqrt(m.M11 * m.M11 + m.M12 * m.M12), MathF.Sqrt(m.M21 * m.M21 + m.M22 * m.M22));
        if (screenPerUnit / si.Resolution <= 1.25f) return si;      // a base pixel covers at most ~1 screen pixel
        return Sprites.TryGetDetail(r.AnimeName, r.Seq, out var d) && d != null ? d : si;
    }

    /// <summary>Sprite pixel space -> screen.</summary>
    Matrix3x2 SpriteMatrix(StageRecord r, SpriteImage si) =>
        Matrix3x2.CreateTranslation(-si.OriginX, -si.OriginY) * ObjMatrix(r);

    /// <summary>Hit-quad space -> screen: scaled, then rotated about the position (except the camera area and regions).</summary>
    Matrix3x2 QuadMatrix(StageRecord r) =>
        QuadEdit.Matrix(r) * Matrix3x2.CreateTranslation(PosOf(r)) * WorldToScreen;

    PointF[] QuadScreen(StageRecord r)
    {
        var m = QuadMatrix(r);
        PointF P(int i) { var c = r.Corner(i); var v = Vector2.Transform(new Vector2(c.X, c.Y), m); return new PointF(v.X, v.Y); }
        return new[] { P(0), P(1), P(3), P(2) };
    }

    public RectangleF ScreenRect(StageRecord r) => ScreenBounds(r);
    RectangleF ScreenBounds(StageRecord r)
    {
        var pts = new List<Vector2>();
        var si = SpriteOf(r);
        if (si != null)
        {
            var m = SpriteMatrix(r, si);
            float w = si.Width, h = si.Height;
            pts.Add(Vector2.Transform(new(0, 0), m)); pts.Add(Vector2.Transform(new(w, 0), m));
            pts.Add(Vector2.Transform(new(0, h), m)); pts.Add(Vector2.Transform(new(w, h), m));
        }
        if (r.HasQuad && (si == null || ShowAreas)) pts.AddRange(QuadScreen(r).Select(p => new Vector2(p.X, p.Y)));
        if (pts.Count == 0)
        {
            var c = ScreenPos(r);
            return new RectangleF(c.X - 6, c.Y - 6, 12, 12);
        }
        float x0 = pts.Min(p => p.X), y0 = pts.Min(p => p.Y), x1 = pts.Max(p => p.X), y1 = pts.Max(p => p.Y);
        return RectangleF.FromLTRB(x0, y0, x1, y1);
    }

    // ---------------------------------------------------------------- painting

    static readonly Dictionary<int, Color> BodyColors = new()
    {
        [0] = Color.FromArgb(70, 60, 140, 255),   // solid
        [1] = Color.FromArgb(70, 255, 150, 40),   // dynamic
        [2] = Color.FromArgb(50, 255, 230, 60),   // sensor
        [3] = Color.FromArgb(50, 255, 120, 200),  // dynamic sensor
        [4] = Color.FromArgb(70, 80, 255, 120),   // one-way
        [5] = Color.FromArgb(70, 200, 120, 255),  // kinematic
    };

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        if (Stage == null)
        {
            TextRenderer.DrawText(g, "File > Open stage... (game_data/romfs/Data/Map/StageXXXX.dat or a .dec)", Font, ClientRectangle, Color.Gray);
            return;
        }
        g.InterpolationMode = zoom < 0.2f ? InterpolationMode.Bilinear : InterpolationMode.HighQualityBilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var client = new RectangleF(0, 0, Width, Height);
        using var labelFont = new Font("Segoe UI", 8f);

        DrawSprites(g);
        foreach (var r in order)
        {
            if (!Passes(r)) continue;
            bool hasSprite = SpriteOf(r) != null;
            if (r.Id == 1 && r.HasQuad) { DrawViewArea(g, r); continue; }
            if (r.Id == 2) { DrawStart(g, r); continue; }
            if (!InsideEntered(r) && !hasSprite && !(ShowAreas && r.HasQuad)) continue;
            if (ShowAreas && r.HasQuad && (r.Kind == 2 || r.Kind == 7))
            {
                var q = QuadScreen(r);
                if (!InsideEntered(r)) { using var faintPen = new Pen(Color.FromArgb(60, 160, 160, 160)); g.DrawPolygon(faintPen, q); continue; }
                var col = r.Kind == 7 ? Color.FromArgb(40, 255, 255, 255) : BodyColors.GetValueOrDefault(r.BodyType, Color.FromArgb(60, 200, 200, 200));
                using (var br = new SolidBrush(col)) g.FillPolygon(br, q);
                bool scripted = r.ScriptNames().Any();
                using var pen = new Pen(scripted ? Color.FromArgb(220, 230, 120, 255) : Color.FromArgb(200, col.R, col.G, col.B), scripted ? 2 : 1);
                if (r.Kind == 7) pen.DashStyle = DashStyle.Dash;
                g.DrawPolygon(pen, q);
            }
            else if (!hasSprite)
            {
                var c = ScreenPos(r);
                var col = string.IsNullOrEmpty(r.AnimeName) ? Color.Orange : Color.FromArgb(150, 160, 160, 160);
                using var br = new SolidBrush(col);
                g.FillRectangle(br, c.X - 4, c.Y - 4, 8, 8);
            }
            if (ShowLabels && zoom > 0.08f)
            {
                var c = ScreenPos(r);
                TextRenderer.DrawText(g, Meta.NameOf(r) is { } nm ? $"{r.Id} {nm}" : r.Id.ToString(), labelFont, new Point((int)c.X + 5, (int)c.Y - 14), Color.White);
            }
        }
        using (var selPen = new Pen(Color.Yellow, 1.5f) { DashStyle = DashStyle.Dash })
            foreach (var r in Selection)
            {
                var b = ScreenBounds(r);
                g.DrawRectangle(selPen, b.X, b.Y, b.Width, b.Height);
                var c = ScreenPos(r);
                g.DrawLine(Pens.Yellow, c.X - 6, c.Y, c.X + 6, c.Y);
                g.DrawLine(Pens.Yellow, c.X, c.Y - 6, c.X, c.Y + 6);
            }
        if (ShowScriptRefs) DrawRefs(g);
        if (ShowScriptGizmos) DrawScriptHandles(g);
        DrawGroupFrames(g, labelFont);
        DrawGizmo(g);
        if (parallax)
        {
            using var fp = new Pen(Color.FromArgb(150, 255, 255, 255)) { DashStyle = DashStyle.Dash };
            var f = GameFrame;
            g.DrawRectangle(fp, f.X, f.Y, f.Width - 1, f.Height - 1);
        }
        if (drag == Drag.Band)
        {
            using var bp = new Pen(Color.White) { DashStyle = DashStyle.Dot };
            g.DrawRectangle(bp, band);
        }
    }

    /// <summary>A labelled frame around every group that is selected as a whole.</summary>
    void DrawGroupFrames(Graphics g, Font font)
    {
        foreach (var grp in Selection.Select(UnitGroup).Where(x => x != null).Distinct().Take(50))
        {
            var rects = Selection.Where(r => UnitGroup(r) == grp).Select(ScreenBounds).ToList();
            float x0 = rects.Min(r => r.Left) - 6, y0 = rects.Min(r => r.Top) - 6, x1 = rects.Max(r => r.Right) + 6, y1 = rects.Max(r => r.Bottom) + 6;
            var c = Color.FromArgb(255, Color.FromArgb(grp!.Color));
            using var pen = new Pen(c, 2);
            g.DrawRectangle(pen, x0, y0, x1 - x0, y1 - y0);
            TextRenderer.DrawText(g, grp.Name, font, new Point((int)Math.Clamp(x0, -30000, 30000), (int)Math.Clamp(y0 - 16, -30000, 30000)), c);
        }
    }

    public double LastSpriteMs { get; private set; }
    Bitmap? frame;
    static readonly Vector4[] NoTint = { Vector4.One };

    /// <summary>Software-composite every visible sprite back to front (GDI+ has no additive blending).</summary>
    unsafe void DrawSprites(Graphics g)
    {
        int fw = Math.Max(1, Width), fh = Math.Max(1, Height);
        if (frame == null || frame.Width != fw || frame.Height != fh)
        {
            frame?.Dispose();
            frame = new Bitmap(fw, fh, PixelFormat.Format32bppRgb);
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var items = new List<(SpriteImage Si, Matrix3x2 M, Vector4[] Tint, float Y0, float Y1)>();
        foreach (var r in order)
        {
            if (!Passes(r)) continue;
            var si = SpriteOf(r);
            if (si == null) continue;
            var m = SpriteMatrix(r, si);
            float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
            for (int i = 0; i < 4; i++)
            {
                var p = Vector2.Transform(new Vector2((i & 1) * si.Width, (i >> 1) * si.Height), m);
                x0 = Math.Min(x0, p.X); x1 = Math.Max(x1, p.X); y0 = Math.Min(y0, p.Y); y1 = Math.Max(y1, p.Y);
            }
            if (x1 < 0 || y1 < 0 || x0 > fw || y0 > fh) continue;
            si = DetailOf(r, si, m);
            bool white = r.ColorR == 255 && r.ColorG == 255 && r.ColorB == 255 && r.ColorA == 255;
            bool dim = !InsideEntered(r);
            var tint = white && !dim ? NoTint : new[] { new Vector4(r.ColorR, r.ColorG, r.ColorB, r.ColorA * (dim ? .3f : 1)) / 255f };
            // surface pixels -> sprite units -> screen
            items.Add((si, Matrix3x2.CreateScale(1 / si.Resolution) * m, tint, y0, y1));
        }
        var d = frame.LockBits(new Rectangle(0, 0, fw, fh), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            byte* dst = (byte*)d.Scan0;
            int stride = d.Stride;
            uint back = (uint)BackColor.ToArgb();
            const int Band = 32;
            Parallel.For(0, (fh + Band - 1) / Band, bi =>
            {
                int by0 = bi * Band, by1 = Math.Min(fh, by0 + Band);
                for (int y = by0; y < by1; y++) new Span<uint>(dst + (long)y * stride, fw).Fill(back);
                foreach (var it in items)
                    if (it.Y1 >= by0 && it.Y0 <= by1)
                        Raster.Draw(dst, fw, fh, stride, it.Si.Surface, new RectangleF(0, 0, it.Si.Surface.Width, it.Si.Surface.Height),
                                    it.M, false, it.Tint, Blend.Alpha, by0, by1);
            });
        }
        finally { frame.UnlockBits(d); }
        LastSpriteMs = sw.Elapsed.TotalMilliseconds;
        g.DrawImage(frame, new Rectangle(0, 0, fw, fh), 0, 0, fw, fh, GraphicsUnit.Pixel);
    }

    void DrawViewArea(Graphics g, StageRecord r)
    {
        var a = r.Corner(0); var b = r.Corner(3);
        var p = ToScreen(r.X + Math.Min(a.X, b.X), r.Y + Math.Min(a.Y, b.Y));
        var q = ToScreen(r.X + Math.Max(a.X, b.X), r.Y + Math.Max(a.Y, b.Y));
        using var pen = new Pen(Color.FromArgb(90, 255, 255, 255), 1.5f) { DashStyle = DashStyle.DashDot };
        g.DrawRectangle(pen, p.X, p.Y, q.X - p.X, q.Y - p.Y);
        TextRenderer.DrawText(g, "boss camera view area (id 1)", Font, new Point((int)p.X + 4, (int)p.Y + 4), Color.Gray);
    }

    void DrawStart(Graphics g, StageRecord r)
    {
        var c = ScreenPos(r);
        using var br = new SolidBrush(Color.FromArgb(220, 255, 60, 60));
        g.FillEllipse(br, c.X - 7, c.Y - 7, 14, 14);
        TextRenderer.DrawText(g, "START", Font, new Point((int)c.X + 9, (int)c.Y - 8), Color.FromArgb(255, 120, 120));
    }

    // ---------------------------------------------------------------- hit testing

    /// <summary>Everything under the point, topmost first: solid hits, and separately what is only faintly there.</summary>
    (List<StageRecord> Solid, List<StageRecord> Faint) HitsAt(Point p)
    {
        List<StageRecord> solid = new(), faint = new();
        for (int i = order.Count - 1; i >= 0; i--)
        {
            var r = order[i];
            if (Picking ? !Passes(r) || ScreenFixed(r) : !Editable(r)) continue;     // a reference may lead to a locked layer
            var h = Hit(r, p);
            if (h == HitStrength.Solid) solid.Add(r); else if (h == HitStrength.Faint) faint.Add(r);
        }
        return (solid, faint);
    }

    enum HitStrength { None, Faint, Solid }

    HitStrength Hit(StageRecord r, Point p)
    {
        var best = HitStrength.None;
        var c = ScreenPos(r);
        if (Math.Abs(p.X - c.X) <= 6 && Math.Abs(p.Y - c.Y) <= 6) return HitStrength.Solid;
        var si = SpriteOf(r);
        if (si != null)
        {
            if (Matrix3x2.Invert(SpriteMatrix(r, si), out var inv))
            {
                var l = Vector2.Transform(new Vector2(p.X, p.Y), inv);
                int x = (int)MathF.Floor(l.X * si.Resolution), y = (int)MathF.Floor(l.Y * si.Resolution);
                if (x >= 0 && y >= 0 && x < si.Surface.Width && y < si.Surface.Height)
                {
                    int cover = si.Surface.Coverage(x, y) * r.ColorA / 255;
                    if (cover >= PickAlpha) return HitStrength.Solid;
                    if (cover > 8) best = HitStrength.Faint;
                }
            }
        }
        if (ShowAreas && r.HasQuad && (r.Kind == 2 || r.Kind == 7 || r.Id == 1))
        {
            if (r.Id == 1) return best; // camera view area: only by its position marker
            using var path = new GraphicsPath();
            path.AddPolygon(QuadScreen(r));
            if (path.IsVisible(p)) return HitStrength.Solid;
        }
        return best;
    }

    // ---------------------------------------------------------------- input

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        if (e.Clicks < 2) pickedOnLastPress = Picking;
        mouseDown = lastMouse = e.Location;
        if (Stage == null) return;
        if (e.Button == MouseButtons.Middle || e.Button == MouseButtons.Right) { drag = Drag.Pan; return; }
        if (e.Button != MouseButtons.Left) return;

        Press(e.Location, (ModifierKeys & Keys.Control) != 0, (ModifierKeys & Keys.Alt) != 0);
    }

    /// <summary>Left button down. A plain press on anything already selected keeps the selection, even if it is covered.</summary>
    public void Press(Point at, bool ctrl, bool alt)
    {
        mouseDown = at;
        if (Picking)
        {
            var (under, underFaint) = HitsAt(at);
            if (under.Concat(underFaint).FirstOrDefault() is { } target) EndPick(target);
            return;
        }
        if (!ctrl && !alt)
        {
            int h = HandleHit(at);
            if (h >= 0)
            {
                resizeHandle = h;
                Snapshot(new[] { ResizeTarget()! });
                drag = Drag.Resize;
                return;
            }
            if (ScriptHit(at) is { } sh)
            {
                scriptDrag = sh;
                Snapshot(Selection);
                drag = Drag.Script;
                return;
            }
            var hitPart = GizmoHit(at);
            if (hitPart != GizmoPart.None)
            {
                (dragMode, dragPivot, dragAxis) = GizmoState()!.Value;
                part = hitPart;
                Snapshot(GizmoTargets().Where(r => dragMode == GizmoMode.Move || CanTransform(r)));
                drag = Drag.Gizmo;
                Invalidate();
                return;
            }
        }
        // plain: what is already selected is checked before everything else, then topmost. Ctrl: topmost.
        // Alt: the next one down from what is selected. Faint pixels only count when nothing solid is there (Alt reaches both).
        var (solid, faint) = HitsAt(at);
        var hits = alt ? solid.Concat(faint).ToList() : solid.Count > 0 ? solid : faint;
        int at0 = ctrl ? -1 : hits.FindIndex(Selection.Contains);
        StageRecord? hit = hits.Count == 0 ? null : hits[alt ? (at0 + 1) % hits.Count : Math.Max(0, at0)];

        if (hit == null)
        {
            if (!ctrl) { Selection.Clear(); EnterGroup(null); }
            drag = Drag.Band; band = new Rectangle(at, Size.Empty);
            SelectionChanged?.Invoke(); Invalidate();
            return;
        }
        if (ctrl)
        {
            bool off = Selection.Contains(hit);
            foreach (var r in UnitOf(hit)) if (off) Selection.Remove(r); else Selection.Add(r);
        }
        else if (alt) { Selection.Clear(); Selection.Add(hit); }        // always the one object, even in a group
        else if (!Selection.Contains(hit))
        {
            if (!InsideEntered(hit)) EnterGroup(null);
            Selection.Clear();
            foreach (var r in UnitOf(hit)) Selection.Add(r);
        }
        SelectionChanged?.Invoke();
        drag = Drag.Move;
        moveStart = Selection.Where(Editable).Select(r => (r, r.X, r.Y)).ToList();
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        CursorWorld?.Invoke(ToWorld(e.Location));
        if (drag == Drag.Pan)
        {
            pan.X -= (e.X - lastMouse.X) / zoom; pan.Y -= (e.Y - lastMouse.Y) / zoom;
            Invalidate();
        }
        else if (Picking) Cursor = Cursors.Cross;
        else if (drag == Drag.None) Cursor = Stage != null && (HandleHit(e.Location) >= 0 || ScriptHit(e.Location) != null || GizmoHit(e.Location) != GizmoPart.None) ? Cursors.Hand : Cursors.Default;
        else DragTo(e.Location, (ModifierKeys & Keys.Shift) != 0, (ModifierKeys & Keys.Alt) != 0);
        lastMouse = e.Location;
    }

    public void DragTo(Point e, bool shift, bool alt)
    {
        if (drag == Drag.Script) { DragScript(e, shift); Invalidate(); }
        else if (drag == Drag.Gizmo) { DragGizmo(e, shift); Invalidate(); }
        else if (drag == Drag.Resize) { DragResize(e, shift, alt); Invalidate(); }
        else if (drag == Drag.Move)
        {
            float dx = (e.X - mouseDown.X) / zoom, dy = (e.Y - mouseDown.Y) / zoom;
            int sn = shift ? 1 : Math.Max(1, Snap);
            int ix = (int)MathF.Round(dx / sn) * sn, iy = (int)MathF.Round(dy / sn) * sn;
            foreach (var (r, x, y) in moveStart) { r.X = x + ix; r.Y = y + iy; }
            Invalidate();
        }
        else if (drag == Drag.Band)
        {
            band = Rectangle.FromLTRB(Math.Min(mouseDown.X, e.X), Math.Min(mouseDown.Y, e.Y), Math.Max(mouseDown.X, e.X), Math.Max(mouseDown.Y, e.Y));
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        bool click = e.Button == MouseButtons.Right && drag == Drag.Pan && Math.Abs(e.X - mouseDown.X) + Math.Abs(e.Y - mouseDown.Y) < 4;
        Release();
        if (click) MenuRequested?.Invoke(e.Location);
    }

    public void Release()
    {
        if (drag is Drag.Gizmo or Drag.Resize or Drag.Script)
        {
            var changed = snapshot.Where(s => !s.Before.AsSpan().SequenceEqual(s.R.Data)).Select(s => (s.R, s.Before)).ToList();
            string what = drag == Drag.Resize ? "Resize area" : drag == Drag.Script ? "Script gizmo" : dragMode.ToString() + (changed.Count > 1 ? $" {changed.Count} objects" : "");
            drag = Drag.None; part = GizmoPart.None; snapshot = new(); scriptDrag = null;
            if (changed.Count > 0) EditCommitted?.Invoke(changed, what);
            Invalidate();
            return;
        }
        if (drag == Drag.Move)
        {
            var moved = moveStart.Where(m => m.R.X != m.X || m.R.Y != m.Y).Select(m => (m.R, m.X, m.Y, m.R.X, m.R.Y)).ToList();
            if (moved.Count > 0) MoveCommitted?.Invoke(moved);
        }
        else if (drag == Drag.Band && band.Width > 3 && band.Height > 3)
        {
            foreach (var r in order)
                if (Editable(r) && !Selection.Contains(r) && band.Contains(Rectangle.Round(ScreenBounds(r))))
                    foreach (var m in UnitOf(r)) Selection.Add(m);
            SelectionChanged?.Invoke();
        }
        drag = Drag.None;
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        var before = ToWorld(e.Location);
        zoom = Math.Clamp(zoom * (e.Delta > 0 ? 1.2f : 1 / 1.2f), 0.002f, 8f);
        pan = new PointF(before.X - e.X / zoom, before.Y - e.Y / zoom);
        Invalidate();
    }

    protected override bool IsInputKey(Keys k) => (k & Keys.KeyCode) is Keys.Left or Keys.Right or Keys.Up or Keys.Down || base.IsInputKey(k);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            e.Handled = true;
            if (CancelDrag()) return;
            if (Entered is { } left)
            {
                EnterGroup(left.Parent);
                Selection.Clear();
                if (Stage != null) foreach (var r in Meta.Members(Stage, left).Where(Editable)) Selection.Add(r);
                SelectionChanged?.Invoke();
            }
            return;
        }
        if (drag != Drag.None) return;
        if (Selection.Count == 0) return;
        int step = Math.Max(1, Snap) * (e.Shift ? 8 : 1);
        int dx = e.KeyCode switch { Keys.Left => -step, Keys.Right => step, _ => 0 };
        int dy = e.KeyCode switch { Keys.Up => -step, Keys.Down => step, _ => 0 };
        if (dx == 0 && dy == 0) return;
        var moved = Selection.Where(Editable).Select(r => (r, r.X, r.Y, r.X + dx, r.Y + dy)).ToList();
        if (moved.Count == 0) return;
        foreach (var m in moved) { m.r.X = m.Item4; m.r.Y = m.Item5; }
        MoveCommitted?.Invoke(moved);
        Invalidate();
        e.Handled = true;
    }

    // ---------------------------------------------------------------- framing

    public void FrameAll()
    {
        if (Stage == null || Stage.Records.Count == 0) return;
        var rs = Stage.Records.Where(r => r.SpawnOnLoad && r.Id > 2).ToList();
        if (rs.Count == 0) rs = Stage.Records;
        FrameWorld(rs.Min(r => r.X) - 2000, rs.Min(r => r.Y) - 2000, rs.Max(r => r.X) + 2000, rs.Max(r => r.Y) + 2000);
    }

    public void FrameSelection()
    {
        if (Selection.Count == 0) return;
        var at = Selection.Select(FocusOf).ToList();
        FrameWorld(at.Min(p => p.X) - 1500, at.Min(p => p.Y) - 1500, at.Max(p => p.X) + 1500, at.Max(p => p.Y) + 1500);
    }

    public void SetView(float x, float y, float z) { zoom = z; CenterOn(x, y); }

    public void CenterOn(float x, float y)
    {
        pan = new PointF(x - Width / 2f / zoom, y - Height / 2f / zoom);
        Invalidate();
    }

    public PointF ViewCenterWorld => ToWorld(new Point(Width / 2, Height / 2));

    void FrameWorld(float x0, float y0, float x1, float y1)
    {
        if (Width <= 0 || Height <= 0) return;
        zoom = Math.Clamp(Math.Min(Width / (x1 - x0), Height / (y1 - y0)), 0.002f, 8f);
        CenterOn((x0 + x1) / 2, (y0 + y1) / 2);
    }
}
