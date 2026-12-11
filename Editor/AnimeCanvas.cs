using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Numerics;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

public enum AnimeTool { Select, Move, Rotate, Scale, Mesh }

/// <summary>What a gizmo drag has done so far: points in anime space, the mouse movement in pixels.</summary>
public readonly record struct GizmoDragInfo(GizmoMode Mode, GizmoPart Part, Vector2 From, Vector2 To, Vector2 ScreenDelta, bool Fine);

/// <summary>
/// The anime editor's stage: one frame of the sequence being edited, the selected layer outlined. Left click picks
/// the layer under the cursor, left drag moves it, right/middle drag pans, wheel zooms. The move, rotate and scale
/// gizmos work on the primary layer as in the level editor; the mesh tool shows a mesh's points to drag.
/// </summary>
public sealed class AnimeCanvas : Control
{
    readonly AssetLibrary assets;
    Anime? anime;
    int seq;
    float frame;
    List<DrawItem> items = new();
    Bitmap? image;
    bool dirty = true, fitPending = true;
    float zoom = 1;
    Vector2 pan;
    Point? panFrom; Vector2 panStart;
    Point? dragFrom; Vector2 dragLast; bool dragMoved;

    public HashSet<int> SelectedNodes { get; } = new();
    /// <summary>A layer was clicked (-1: empty space). The bool is true when Ctrl was held.</summary>
    public event Action<int, bool>? NodePicked;
    /// <summary>The selected layer is being dragged: delta in anime space; the bool is true on release.</summary>
    public event Action<Vector2, bool>? DragMove;
    public bool ShowOrigin { get; set; } = true;

    AnimeTool tool = AnimeTool.Move;
    public AnimeTool Tool { get => tool; set { tool = value; Invalidate(); } }
    /// <summary>The layer (node) the gizmo and mesh points belong to; -1 none.</summary>
    public int PrimaryNode { get; set; } = -1;
    /// <summary>The mesh point picked with the mesh tool (-1 none).</summary>
    public int SelectedMeshPoint { get; set; } = -1;

    public event Action? GizmoBegin;
    public event Action<GizmoDragInfo>? GizmoDrag;
    /// <summary>The bool is true if the gizmo was actually moved.</summary>
    public event Action<bool>? GizmoEnd;
    /// <summary>A mesh point was clicked (index; -1 = none).</summary>
    public event Action<int>? MeshPointPicked;
    /// <summary>Dragging a mesh point: index, from, to (anime space), the keys held (Alt: with its texture). End: index -1.</summary>
    public event Action<int, Vector2, Vector2, Keys>? MeshPointDrag;

    Dictionary<int, (Matrix3x2 M, Matrix3x2 Parent)> frames = new();
    List<ResMarker> markers = new();
    bool showEffects = true;
    /// <summary>Draw the particles of effect keys (an approximation of the game's).</summary>
    public bool ShowEffects { get => showEffects; set { showEffects = value; evalFrame = float.NaN; dirty = true; Invalidate(); } }
    /// <summary>Layers showing effects, texts and other resources at the frame shown.</summary>
    public IReadOnlyList<ResMarker> Markers { get { EnsureItems(); return markers; } }
    GizmoMode dragMode; GizmoPart dragPart; Point gizmoFrom; bool gizmoMoved;
    int meshDrag = -1; Point meshFrom; bool meshMoved;

    // what is drawn depends only on these: worked out again when one changes (not only when painted)
    Anime? evalAnime; int evalSeq; float evalFrame = float.NaN;

    void EnsureItems()
    {
        if (evalAnime == anime && evalSeq == seq && evalFrame.Equals(frame)) return;
        var fr = new Dictionary<int, (Matrix3x2, Matrix3x2)>();
        var mk = new List<ResMarker>();
        items = anime != null && anime.Seqs.ContainsKey(seq) ? assets.Evaluate(anime, seq, frame, fr, showEffects, mk) : new List<DrawItem>();
        frames = fr; markers = mk;
        evalAnime = anime; evalSeq = seq; evalFrame = frame;
    }

    /// <summary>A layer's matrix and its parent's, at the frame shown.</summary>
    public (Matrix3x2 M, Matrix3x2 Parent)? NodeFrame(int node) { EnsureItems(); return frames.TryGetValue(node, out var f) ? f : null; }

    /// <summary>The drawn sprite of a layer that has a mesh (for turning mesh drags into its own space).</summary>
    public DrawItem? MeshItem(int node) { EnsureItems(); return items.FirstOrDefault(i => i.Node == node && i.MeshPoints != null); }

    public AnimeCanvas(AssetLibrary assets)
    {
        this.assets = assets;
        DoubleBuffered = true; ResizeRedraw = true;
        BackColor = SpriteImage.PreviewBack;
    }

    public void Show(Anime? a, int seq, float frame, bool fit = false)
    {
        anime = a; this.seq = seq; this.frame = frame;
        if (fit) fitPending = true;
        dirty = true;
        Invalidate();
    }

    public void SetFrame(float f) { if (f != frame) { frame = f; dirty = true; Invalidate(); } }

    public void Fit() { fitPending = true; dirty = true; Invalidate(); }

    Matrix3x2 View => Matrix3x2.CreateScale(zoom) * Matrix3x2.CreateTranslation(pan);

    void DoFit()
    {
        fitPending = false;
        var min = new Vector2(-64); var max = new Vector2(64);
        if (anime != null && anime.Seqs.TryGetValue(seq, out var q))
        {
            float span = Math.Max(q.Length, 1);
            for (int i = 0; i <= 12; i++)
                if (AssetLibrary.Bounds(assets.Evaluate(anime, seq, span * i / 12), out var a, out var b)) { min = Vector2.Min(min, a); max = Vector2.Max(max, b); }
        }
        var size = max - min;
        zoom = Math.Clamp(Math.Min((Width - 40) / size.X, (Height - 40) / size.Y), 0.01f, 8f);
        pan = new Vector2(Width, Height) / 2 - (min + max) / 2 * zoom;
    }

    unsafe void Render()
    {
        dirty = false;
        if (Width < 4 || Height < 4) return;
        if (fitPending) DoFit();
        if (image == null || image.Width != Width || image.Height != Height) { image?.Dispose(); image = new Bitmap(Width, Height, PixelFormat.Format32bppRgb); }
        EnsureItems();
        var d = image.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppRgb);
        try
        {
            int back = BackColor.ToArgb();
            for (int y = 0; y < Height; y++) new Span<int>((byte*)d.Scan0 + (long)y * d.Stride, Width).Fill(back);
            assets.Draw(Drawable(items), View, (byte*)d.Scan0, Width, Height, d.Stride);
        }
        finally { image.UnlockBits(d); }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (dirty) Render();
        var g = e.Graphics;
        if (image != null) g.DrawImageUnscaled(image, 0, 0);
        if (anime == null) { TextRenderer.DrawText(g, "No sequence", Font, ClientRectangle, Color.Gray, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter); return; }
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (ShowOrigin)
        {
            var o = Vector2.Transform(Vector2.Zero, View);
            using var pen = new Pen(Color.FromArgb(120, 255, 255, 255));
            g.DrawLine(pen, o.X - 10, o.Y, o.X + 10, o.Y);
            g.DrawLine(pen, o.X, o.Y - 10, o.X, o.Y + 10);
        }
        using var sel = new Pen(Color.Gold, 1.5f);
        foreach (var it in items.Where(i => !i.Particle && SelectedNodes.Contains(i.Node)))
        {
            var q = Quad(it);
            g.DrawPolygon(sel, q);
        }
        foreach (var mk in markers) DrawMarker(g, mk, SelectedNodes.Contains(mk.Node));
        foreach (var n in EmptyNodes()) if (SelectedNodes.Contains(n)) DrawEmpty(g, n);
        if (tool == AnimeTool.Mesh) DrawMesh(g);
        else if (GizmoState() is { } gs) Gizmo.Draw(g, gs.Mode, gs.Pivot, gs.Axis, dragPart);
        TextRenderer.DrawText(g, $"frame {frame:0.#}   zoom {zoom:0.##}" + (waiting > 0 ? $"   loading {waiting} texture(s)..." : ""),
            Font, new Point(6, Height - 20), waiting > 0 ? Color.Orange : Color.Silver);
    }

    /// <summary>A sparkle (effect) or a "T" (text) where such a layer sits, named when selected.</summary>
    void DrawMarker(Graphics g, ResMarker mk, bool selected)
    {
        var o = Vector2.Transform(Vector2.Zero, mk.M * View);
        if (!float.IsFinite(o.X) || !float.IsFinite(o.Y)) return;
        var col = selected ? Color.Gold : Color.FromArgb(200, 120, 220, 255);
        using var pen = new Pen(col, selected ? 2f : 1.5f);
        if (mk.Kind == "text")
        {
            g.DrawRectangle(pen, o.X - 8, o.Y - 8, 16, 16);
            TextRenderer.DrawText(g, "T", Font, new Rectangle((int)o.X - 8, (int)o.Y - 8, 17, 17), col, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
        else
        {
            for (int k = 0; k < 4; k++)
            {
                float a = k * MathF.PI / 4, r = k % 2 == 0 ? 10 : 6;
                g.DrawLine(pen, o.X - MathF.Cos(a) * r, o.Y - MathF.Sin(a) * r, o.X + MathF.Cos(a) * r, o.Y + MathF.Sin(a) * r);
            }
        }
        if (selected || SelectedNodes.Count == 0)
        {
            string label = mk.Name.Length > 0 ? $"{mk.Kind} {mk.Name}" : mk.Kind;
            if (mk.Kind == "effect") label += mk.Particles > 0 ? $"  ({mk.Particles} particles)" : showEffects ? "  (no particles now)" : "";
            TextRenderer.DrawText(g, label, Font, new Point((int)o.X + 12, (int)o.Y - 7), col);
        }
    }

    /// <summary>A cross where a selected layer with an empty key sits (its position), turned with the layer.</summary>
    void DrawEmpty(Graphics g, int node)
    {
        if (!frames.TryGetValue(node, out var f)) return;
        var m = f.M * View;
        var o = Vector2.Transform(Vector2.Zero, m);
        if (!float.IsFinite(o.X) || !float.IsFinite(o.Y)) return;
        // the layer's own axes, so a rotated or mirrored group shows it
        var ax = Vector2.TransformNormal(Vector2.UnitX, m); var ay = Vector2.TransformNormal(Vector2.UnitY, m);
        ax = ax.LengthSquared() > 1e-8f ? Vector2.Normalize(ax) : Vector2.UnitX;
        ay = ay.LengthSquared() > 1e-8f ? Vector2.Normalize(ay) : Vector2.UnitY;
        var d1 = (ax + ay) * 0.7071f * 9; var d2 = (ax - ay) * 0.7071f * 9;
        using var back = new Pen(Color.FromArgb(160, 0, 0, 0), 4f);
        using var pen = new Pen(Color.Gold, 2f);
        foreach (var pn in new[] { back, pen })
        {
            g.DrawLine(pn, o.X - d1.X, o.Y - d1.Y, o.X + d1.X, o.Y + d1.Y);
            g.DrawLine(pn, o.X - d2.X, o.Y - d2.Y, o.X + d2.X, o.Y + d2.Y);
        }
        if (SelectedNodes.Count <= 3) TextRenderer.DrawText(g, "empty key", Font, new Point((int)o.X + 11, (int)o.Y + 4), Color.Gold);
    }

    PointF[] Quad(DrawItem it)
    {
        var m = it.M * View;
        float w = it.Src.Width, h = it.Src.Height;
        return new[] { new Vector2(0, 0), new Vector2(w, 0), new Vector2(w, h), new Vector2(0, h) }
            .Select(p => { var q = Vector2.Transform(p, m); return new PointF(q.X, q.Y); }).ToArray();
    }

    /// <summary>How opaque (0-255, the key's colour alpha included) a sprite must be under the cursor to be picked
    /// ahead of others, as in the level editor. Fainter pixels only count when nothing solid is there.</summary>
    public int PickAlpha = 191;
    const int FaintAlpha = 8;

    /// <summary>
    /// The layer to select for a click: what is already selected is kept if it is under the point, else the topmost
    /// solid sprite, else the topmost faint one. Ctrl: the topmost. Alt: the next one down from the selection (faint
    /// ones included), going round. Markers and the crosses of selected empty keys count as solid. -1 if nothing.
    /// </summary>
    int Pick(Point p, bool ctrl = false, bool alt = false)
    {
        var (solid, faint) = HitsAt(p);
        var hits = alt ? solid.Concat(faint).Distinct().ToList() : solid.Count > 0 ? solid : faint;
        if (hits.Count == 0) return -1;
        int at = ctrl ? -1 : hits.FindIndex(SelectedNodes.Contains);
        return hits[alt ? (at + 1) % hits.Count : Math.Max(0, at)];
    }

    /// <summary>Layers under a point, topmost first: the solid hits, and those only faintly there.</summary>
    internal (List<int> Solid, List<int> Faint) HitsAt(Point p)
    {
        EnsureItems();
        List<int> solid = new(), faint = new();
        if (!Matrix3x2.Invert(View, out var iv)) return (solid, faint);
        var pt = new Vector2(p.X, p.Y);
        foreach (var mk in markers)
            if (Vector2.Distance(Vector2.Transform(Vector2.Zero, mk.M * View), pt) <= 10) solid.Add(mk.Node);
        foreach (var n in EmptyNodes())
            if (SelectedNodes.Contains(n) && frames.TryGetValue(n, out var f) && Vector2.Distance(Vector2.Transform(Vector2.Zero, f.M * View), pt) <= 8) solid.Add(n);
        var a = Vector2.Transform(pt, iv);
        for (int i = items.Count - 1; i >= 0; i--)
        {
            var it = items[i];
            if (it.Node < 0 || it.Particle || solid.Contains(it.Node)) continue;
            int cover = Coverage(it, a);
            if (cover >= PickAlpha) { solid.Add(it.Node); faint.Remove(it.Node); }
            else if (cover > FaintAlpha && !faint.Contains(it.Node)) faint.Add(it.Node);
        }
        return (solid.Distinct().ToList(), faint);
    }

    /// <summary>How opaque (0-255) a sprite is at a point in anime space: its texture's pixel times its colour's alpha.</summary>
    int Coverage(DrawItem it, Vector2 a)
    {
        float w = it.Src.Width, h = it.Src.Height;
        Vector2 tl; float alpha;        // texture-local position (Src units) and colour alpha there
        if (it.MeshPoints == null)
        {
            if (!Matrix3x2.Invert(it.M, out var inv)) return 0;
            var l = Vector2.Transform(a, inv);
            if (l.X < 0 || l.Y < 0 || l.X > w || l.Y > h) return 0;
            float u = l.X / w, v = l.Y / h;
            var c = it.Colors;
            alpha = c.Length < 4 ? 1 : (c[0].W * (1 - u) + c[1].W * u) * (1 - v) + (c[2].W * (1 - u) + c[3].W * u) * v;
            tl = new Vector2(it.FlipX ? w - l.X : l.X, it.FlipY ? h - l.Y : l.Y);
        }
        else
        {
            if (!MeshCoverage(it, a, out tl, out alpha)) return 0;
        }
        if (alpha <= 0) return 0;
        var tex = TexAt(it);
        if (tex == null) return (int)(Math.Clamp(alpha, 0, 1) * 255);       // not loaded yet: the rectangle counts
        var (lw, lh) = tex.LogicalSize ?? (tex.Width, tex.Height);
        float tx = (it.Src.X + tl.X) * tex.Width / lw, ty = (it.Src.Y + tl.Y) * tex.Height / lh;
        int x = (int)MathF.Floor(tx), y = (int)MathF.Floor(ty);
        if (it.Repeat) { x = ((x % tex.Width) + tex.Width) % tex.Width; y = ((y % tex.Height) + tex.Height) % tex.Height; }
        else { x = Math.Clamp(x, 0, tex.Width - 1); y = Math.Clamp(y, 0, tex.Height - 1); }
        return (int)(tex.Coverage(x, y) * Math.Clamp(alpha, 0, 1));
    }

    Surface? TexAt(DrawItem it)
    {
        if (it.Builtin != null) return it.Builtin;
        if (it.Texture < 0 || !assets.TextureLoaded(it.Archive, it.Texture)) return null;     // never load from a click
        return assets.Texture(it.Archive, it.Texture);
    }

    /// <summary>For a mesh sprite: which triangle holds the point, and the texture position and colour alpha there.</summary>
    static bool MeshCoverage(DrawItem it, Vector2 a, out Vector2 tl, out float alpha)
    {
        tl = default; alpha = 0;
        var size = new Vector2(it.Src.Width, it.Src.Height);
        Vector2 U(int i)
        {
            var g = AssetLibrary.GridPoint(i, it.Cols, it.Rows) * size;
            if (it.FlipX) g.X = size.X - g.X;
            if (it.FlipY) g.Y = size.Y - g.Y;
            return g + (it.MeshUvs?[i] ?? Vector2.Zero);
        }
        int grid = (it.Cols + 1) * (it.Rows + 1);
        for (int y = 0; y < it.Rows; y++)
            for (int x = 0; x < it.Cols; x++)
            {
                int t0 = y * (it.Cols + 1) + x, mid = grid + y * it.Cols + x;
                int[] ring = { t0, t0 + 1, t0 + it.Cols + 2, t0 + it.Cols + 1 };
                for (int e = 0; e < 4; e++)
                {
                    int i0 = ring[e], i1 = ring[(e + 1) % 4];
                    Vector2 p0 = Vector2.Transform(it.MeshPoints![i0], it.M), p1 = Vector2.Transform(it.MeshPoints[i1], it.M), p2 = Vector2.Transform(it.MeshPoints[mid], it.M);
                    float d = (p1.Y - p2.Y) * (p0.X - p2.X) + (p2.X - p1.X) * (p0.Y - p2.Y);
                    if (MathF.Abs(d) < 1e-6f) continue;
                    float b0 = ((p1.Y - p2.Y) * (a.X - p2.X) + (p2.X - p1.X) * (a.Y - p2.Y)) / d;
                    float b1 = ((p2.Y - p0.Y) * (a.X - p2.X) + (p0.X - p2.X) * (a.Y - p2.Y)) / d;
                    float b2 = 1 - b0 - b1;
                    if (b0 < -1e-4f || b1 < -1e-4f || b2 < -1e-4f) continue;
                    tl = U(i0) * b0 + U(i1) * b1 + U(mid) * b2;
                    alpha = it.MeshColors![i0].W * b0 + it.MeshColors[i1].W * b1 + it.MeshColors[mid].W * b2;
                    return true;
                }
            }
        return false;
    }

    /// <summary>For tests: a point on screen where the layer's sprite has a coverage the test accepts.</summary>
    internal Point? FindPoint(int node, Func<int, bool> want)
    {
        EnsureItems();
        foreach (var it in items.Where(i => i.Node == node && !i.Particle))
        {
            // over the sprite's rectangle, or the box around a mesh's points
            Vector2 lo = Vector2.Zero, hi = new(it.Src.Width, it.Src.Height);
            if (it.MeshPoints != null) { lo = it.MeshPoints.Aggregate(Vector2.Min); hi = it.MeshPoints.Aggregate(Vector2.Max); }
            for (int y = 1; y < 32; y++)
                for (int x = 1; x < 32; x++)
                {
                    var q = Vector2.Transform(lo + (hi - lo) * new Vector2(x / 32f, y / 32f), it.M * View);
                    var pt = new Point((int)MathF.Round(q.X), (int)MathF.Round(q.Y));
                    if (pt.X < 0 || pt.Y < 0 || pt.X >= Width || pt.Y >= Height) continue;
                    if (!Matrix3x2.Invert(View, out var iv)) return null;
                    if (want(Coverage(it, Vector2.Transform(new Vector2(pt.X, pt.Y), iv)))) return pt;
                }
        }
        return null;
    }
    internal IEnumerable<int> EmptyNodesShown { get { EnsureItems(); return EmptyNodes().ToList(); } }
    internal Point? ScreenOrigin(int node) => NodeFrame(node) is { } f ? (Vector2.Transform(Vector2.Zero, f.M * View) is var o ? new Point((int)MathF.Round(o.X), (int)MathF.Round(o.Y)) : null) : null;

    /// <summary>Layers whose key in effect draws nothing (an empty key: a group's transform), at the frame shown.</summary>
    IEnumerable<int> EmptyNodes()
    {
        var drawn = new HashSet<int>(items.Select(i => i.Node));
        foreach (var mk in markers) drawn.Add(mk.Node);
        foreach (var n in frames.Keys) if (!drawn.Contains(n)) yield return n;
    }

    /// <summary>How the selected layer's sprite is placed (for turning a drag into a change of its position).</summary>
    // ---- textures load on background threads: a big anime's take seconds, and the window must not freeze meanwhile

    readonly object texLock = new();
    readonly HashSet<(Fad, int)> requested = new(), loadedOnce = new();
    readonly Queue<(Fad, int)> wanted = new();
    bool loaderRunning;
    int waiting;        // textures the last frame drawn was missing
    internal int Waiting => waiting;
    internal bool Preloading { get { lock (texLock) return loaderRunning; } }

    /// <summary>Start decoding these textures in the background (e.g. all of an anime's, when it is opened).</summary>
    public void Preload(IEnumerable<(Fad F, int Texture)> list)
    {
        lock (texLock)
        {
            foreach (var t in list) if (!assets.TextureLoaded(t.F, t.Texture) && requested.Add(t)) wanted.Enqueue(t);
            if (loaderRunning || wanted.Count == 0) return;
            loaderRunning = true;
        }
        Task.Run(LoadTextures);
    }

    void LoadTextures()
    {
        while (true)
        {
            List<(Fad, int)> batch;
            lock (texLock)
            {
                if (wanted.Count == 0) { loaderRunning = false; return; }
                // a few at a time, so what is on screen is not stuck behind a whole anime's worth
                batch = new();
                while (wanted.Count > 0 && batch.Count < Math.Max(2, Environment.ProcessorCount)) batch.Add(wanted.Dequeue());
            }
            Parallel.ForEach(batch, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) },
                t => { try { assets.Texture(t.Item1, t.Item2); } catch { } });
            lock (texLock) foreach (var t in batch) { requested.Remove(t); loadedOnce.Add(t); }
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(() => { if (waiting > 0) { dirty = true; Invalidate(); } }); }
            catch (InvalidOperationException) { }       // closing
        }
    }

    /// <summary>What can be drawn now; the rest is asked for (to the front of the queue).</summary>
    List<DrawItem> Drawable(List<DrawItem> all)
    {
        List<(Fad, int)>? missing = null;
        foreach (var i in all)
        {
            if (i.Texture < 0 || assets.TextureLoaded(i.Archive, i.Texture)) continue;
            lock (texLock) if (loadedOnce.Contains((i.Archive, i.Texture))) continue;      // loaded and evicted since: just draw it
            (missing ??= new()).Add((i.Archive, i.Texture));
        }
        if (missing == null) { waiting = 0; return all; }
        missing = missing.Distinct().ToList();
        waiting = missing.Count;
        lock (texLock)
        {
            // jump the queue: rebuild it with these first
            var rest = wanted.Where(t => !missing.Contains(t)).ToList();
            wanted.Clear();
            foreach (var t in missing) { requested.Add(t); wanted.Enqueue(t); }
            foreach (var t in rest) wanted.Enqueue(t);
        }
        Preload(Array.Empty<(Fad, int)>());     // make sure the loader runs
        var skip = missing.ToHashSet();
        return all.Where(i => i.Texture < 0 || !skip.Contains((i.Archive, i.Texture))).ToList();
    }

    public Matrix3x2? NodeMatrix(int node) { EnsureItems(); return items.FirstOrDefault(i => i.Node == node)?.M; }

    // ---- gizmo

    static float AngleOf(Vector2 v) => MathF.Atan2(v.Y, v.X) * 180 / MathF.PI;

    /// <summary>Screen pivot and axis of the gizmo, if the tool has one and the primary layer was drawn.</summary>
    (GizmoMode Mode, Vector2 Pivot, float Axis)? GizmoState()
    {
        var mode = tool switch { AnimeTool.Move => GizmoMode.Move, AnimeTool.Rotate => GizmoMode.Rotate, AnimeTool.Scale => GizmoMode.Scale, _ => GizmoMode.Select };
        if (mode == GizmoMode.Select || NodeFrame(PrimaryNode) is not { } f) return null;
        var v = View;
        var pivot = Vector2.Transform(Vector2.Zero, f.M * v);
        // move along the parent's axes (what the position is in), rotate and scale along the layer's own
        var axisM = mode == GizmoMode.Move ? f.Parent : f.M;
        var x = Vector2.TransformNormal(Vector2.UnitX, axisM);
        return (mode, pivot, x.LengthSquared() < 1e-12f ? 0 : AngleOf(x));
    }

    // ---- mesh points

    List<(int Index, Vector2 Screen)> MeshScreenPoints()
    {
        var it = MeshItem(PrimaryNode);
        if (it == null) return new();
        var m = it.M * View;
        return it.MeshPoints!.Select((p, i) => (i, Vector2.Transform(p, m))).ToList();
    }

    void DrawMesh(Graphics g)
    {
        var it = MeshItem(PrimaryNode);
        if (it == null)
        {
            TextRenderer.DrawText(g, PrimaryNode < 0 ? "Mesh tool: select a layer" : "Mesh tool: this layer's key has no mesh (Key > Add mesh grid...)",
                Font, new Point(6, 6), Color.Orange);
            return;
        }
        var pts = MeshScreenPoints();
        int w = it.Cols, h = it.Rows, gcount = (w + 1) * (h + 1);
        using var line = new Pen(Color.FromArgb(150, 120, 220, 255));
        PointF P(int i) => new(pts[i].Screen.X, pts[i].Screen.Y);
        for (int y = 0; y <= h; y++)
            for (int x = 0; x <= w; x++)
            {
                int i = y * (w + 1) + x;
                if (x < w) g.DrawLine(line, P(i), P(i + 1));
                if (y < h) g.DrawLine(line, P(i), P(i + w + 1));
            }
        using var thin = new Pen(Color.FromArgb(70, 120, 220, 255)) { DashStyle = DashStyle.Dot };
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int tl = y * (w + 1) + x, c = gcount + y * w + x;
                foreach (var corner in new[] { tl, tl + 1, tl + w + 1, tl + w + 2 }) g.DrawLine(thin, P(c), P(corner));
            }
        foreach (var (i, sp) in pts)
        {
            bool sel = i == SelectedMeshPoint, centre = i >= gcount;
            using var br = new SolidBrush(sel ? Color.Gold : centre ? Color.FromArgb(120, 200, 255) : Color.White);
            float r = sel ? 5 : 4;
            if (centre) g.FillEllipse(br, sp.X - r, sp.Y - r, r * 2, r * 2);
            else g.FillRectangle(br, sp.X - r, sp.Y - r, r * 2, r * 2);
            g.DrawRectangle(Pens.Black, sp.X - r, sp.Y - r, r * 2, r * 2);
        }
    }

    int MeshHit(Point p)
    {
        int best = -1; float bd = 8 * 8;
        foreach (var (i, sp) in MeshScreenPoints())
        {
            float d = Vector2.DistanceSquared(sp, new Vector2(p.X, p.Y));
            if (d <= bd) { bd = d; best = i; }
        }
        return best;
    }

    // ---- mouse

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button is MouseButtons.Right or MouseButtons.Middle) { panFrom = e.Location; panStart = pan; return; }
        if (e.Button != MouseButtons.Left) return;
        if (tool == AnimeTool.Mesh)
        {
            int mi = MeshHit(e.Location);
            if (mi >= 0)
            {
                SelectedMeshPoint = mi;
                MeshPointPicked?.Invoke(mi);
                meshDrag = mi; meshFrom = e.Location; meshMoved = false;
                Invalidate();
                return;
            }
        }
        else if (GizmoState() is { } gs && Gizmo.Hit(gs.Mode, gs.Pivot, gs.Axis, new Vector2(e.X, e.Y)) is var part && part != GizmoPart.None)
        {
            dragMode = gs.Mode; dragPart = part; gizmoFrom = e.Location; gizmoMoved = false;
            GizmoBegin?.Invoke();
            Invalidate();
            return;
        }
        bool ctrlDown = (ModifierKeys & Keys.Control) != 0, altDown = (ModifierKeys & Keys.Alt) != 0;
        int node = Pick(e.Location, ctrlDown, altDown);
        bool keep = SelectedNodes.Contains(node) && !ctrlDown && !altDown;
        if (!keep) NodePicked?.Invoke(node, (ModifierKeys & Keys.Control) != 0);
        if (node >= 0) { dragFrom = e.Location; dragLast = ToAnime(e.Location); dragMoved = false; }
    }

    Vector2 ToAnime(Point p) => Matrix3x2.Invert(View, out var iv) ? Vector2.Transform(new Vector2(p.X, p.Y), iv) : Vector2.Zero;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (panFrom is { } f) { pan = panStart + new Vector2(e.X - f.X, e.Y - f.Y); dirty = true; Invalidate(); return; }
        if (dragPart != GizmoPart.None)
        {
            if (!gizmoMoved && Math.Abs(e.X - gizmoFrom.X) + Math.Abs(e.Y - gizmoFrom.Y) <= 2) return;
            gizmoMoved = true;
            GizmoDrag?.Invoke(new GizmoDragInfo(dragMode, dragPart, ToAnime(gizmoFrom), ToAnime(e.Location),
                new Vector2(e.X - gizmoFrom.X, e.Y - gizmoFrom.Y), (ModifierKeys & Keys.Shift) != 0));
            return;
        }
        if (meshDrag >= 0)
        {
            if (!meshMoved && Math.Abs(e.X - meshFrom.X) + Math.Abs(e.Y - meshFrom.Y) <= 2) return;
            meshMoved = true;
            MeshPointDrag?.Invoke(meshDrag, ToAnime(meshFrom), ToAnime(e.Location), ModifierKeys);
            return;
        }
        if (dragFrom is { } d && (dragMoved || Math.Abs(e.X - d.X) + Math.Abs(e.Y - d.Y) > 3))
        {
            dragMoved = true;
            var now = ToAnime(e.Location);
            DragMove?.Invoke(now - dragLast, false);
            dragLast = now;
            return;
        }
        if (e.Button == MouseButtons.None)
        {
            bool hot = tool == AnimeTool.Mesh ? MeshHit(e.Location) >= 0
                : GizmoState() is { } gs && Gizmo.Hit(gs.Mode, gs.Pivot, gs.Axis, new Vector2(e.X, e.Y)) != GizmoPart.None;
            Cursor = hot ? Cursors.Hand : Cursors.Default;
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (dragPart != GizmoPart.None)
        {
            dragPart = GizmoPart.None; gizmoFrom = Point.Empty;
            GizmoEnd?.Invoke(gizmoMoved);
            Invalidate();
        }
        if (meshDrag >= 0)
        {
            meshDrag = -1;
            if (meshMoved) MeshPointDrag?.Invoke(-1, default, default, Keys.None);
        }
        if (dragFrom != null && dragMoved) DragMove?.Invoke(Vector2.Zero, true);
        dragFrom = null; panFrom = null;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        var at = ToAnime(e.Location);
        zoom = Math.Clamp(zoom * (e.Delta > 0 ? 1.2f : 1 / 1.2f), 0.005f, 32f);
        pan = new Vector2(e.X, e.Y) - at * zoom;
        dirty = true; Invalidate();
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); dirty = true; }

    protected override void Dispose(bool disposing) { if (disposing) image?.Dispose(); base.Dispose(disposing); }
}
