using System.Drawing.Drawing2D;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

/// <summary>
/// Layers of one sequence (the tree, indented) against frames, keys as diamonds. Click the ruler to move the
/// playhead, click or box-select keys, drag keys to retime them, Ctrl+wheel zooms, Shift+wheel scrolls sideways.
/// The ruler's markers (loop start/end, pause, stop, skip-end) and the length handle can be dragged; right-click the
/// ruler to add or remove them. Between keys the row shows the easing curve.
/// </summary>
public sealed class AnimeTimeline : Control
{
    const int NameW = 180, RowH = 20, HeaderH = 26, Diamond = 5;
    readonly HScrollBar hbar = new() { Dock = DockStyle.Bottom };
    readonly VScrollBar vbar = new() { Dock = DockStyle.Right };
    FairyAnime.Seq? seq;
    readonly List<(FairyAnime.Layer L, int Depth)> rows = new();
    float pxPerFrame = 8;
    float frame;

    public HashSet<FairyAnime.Key> SelectedKeys { get; } = new();
    public FairyAnime.Layer? SelectedLayer { get; set; }
    public HashSet<FairyAnime.Layer> HighlightLayers { get; } = new();

    public event Action? SelectionChanged;
    public event Action<float>? FrameChanged;
    /// <summary>Keys are being dragged (frames already changed): redraw the preview.</summary>
    public event Action? KeysDragging;
    /// <summary>A drag of keys ended: true if they moved (commit), false if it was given up.</summary>
    public event Action<bool>? KeysDragged;
    public event Action<FairyAnime.Layer?, int, Point>? MenuRequested;
    public event Action<FairyAnime.Layer>? LayerDoubleClicked;
    public event Action<FairyAnime.Layer, int>? EmptyDoubleClicked;
    /// <summary>A marker or the length is being dragged (already changed): redraw the preview.</summary>
    public event Action? SeqDragging;
    /// <summary>The sequence's markers or length were changed: commit, named for the undo list.</summary>
    public event Action<string>? SeqEdited;

    public AnimeTimeline()
    {
        DoubleBuffered = true; ResizeRedraw = true;
        BackColor = Color.FromArgb(34, 34, 40); ForeColor = Color.Gainsboro;
        Controls.Add(hbar); Controls.Add(vbar);
        hbar.Scroll += (_, _) => Invalidate();
        vbar.Scroll += (_, _) => Invalidate();
        SetStyle(ControlStyles.Selectable, true);
        TabStop = true;
    }

    public float Frame
    {
        get => frame;
        set { frame = value; EnsureVisible(value); Invalidate(); }
    }

    public void SetSeq(FairyAnime.Seq? s)
    {
        if (s != seq) { SelectedKeys.Clear(); SelectedLayer = null; }
        seq = s;
        Rebuild();
    }

    /// <summary>The tree or the keys changed.</summary>
    public void Rebuild()
    {
        rows.Clear();
        if (seq != null)
        {
            void Add(FairyAnime.Layer l, int depth) { rows.Add((l, depth)); foreach (var c in l.Children) Add(c, depth + 1); }
            foreach (var r in seq.Roots) Add(r, 0);
            var all = rows.Select(r => r.L).ToHashSet();
            SelectedKeys.RemoveWhere(k => !rows.Any(r => r.L.Keys.Contains(k)));
            if (SelectedLayer != null && !all.Contains(SelectedLayer)) SelectedLayer = null;
        }
        UpdateBars();
        Invalidate();
    }

    int Span => seq == null ? 60 : Math.Max(seq.Frames, seq.LastKeyFrame) + 30;
    int KeyArea => Math.Max(10, Width - NameW - vbar.Width);
    int RowArea => Math.Max(10, Height - HeaderH - hbar.Height);

    void UpdateBars()
    {
        int visibleFrames = (int)(KeyArea / pxPerFrame);
        hbar.Minimum = 0; hbar.Maximum = Math.Max(0, Span); hbar.LargeChange = Math.Max(1, visibleFrames); hbar.SmallChange = Math.Max(1, visibleFrames / 10);
        if (hbar.Value > Math.Max(0, hbar.Maximum - hbar.LargeChange + 1)) hbar.Value = Math.Max(0, hbar.Maximum - hbar.LargeChange + 1);
        int visibleRows = RowArea / RowH;
        vbar.Minimum = 0; vbar.Maximum = Math.Max(0, rows.Count); vbar.LargeChange = Math.Max(1, visibleRows); vbar.SmallChange = 1;
        if (vbar.Value > Math.Max(0, vbar.Maximum - vbar.LargeChange + 1)) vbar.Value = Math.Max(0, vbar.Maximum - vbar.LargeChange + 1);
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); UpdateBars(); }

    const int KeyPad = 8;       // room for the whole diamond of a key on the first visible frame
    float X(float f) => NameW + KeyPad + (f - hbar.Value) * pxPerFrame;
    float FrameAt(int x) => (x - NameW - KeyPad) / pxPerFrame + hbar.Value;
    int Y(int row) => HeaderH + (row - vbar.Value) * RowH;
    int RowAt(int y) => y < HeaderH ? -1 : (y - HeaderH) / RowH + vbar.Value;

    void EnsureVisible(float f)
    {
        float x = X(f);
        if (x < NameW || x > NameW + KeyArea - 10)
        {
            int v = Math.Max(0, (int)f - (int)(KeyArea / pxPerFrame / 4));
            hbar.Value = Math.Min(v, Math.Max(0, hbar.Maximum - hbar.LargeChange + 1));
        }
    }

    public void EnsureLayerVisible(FairyAnime.Layer l)
    {
        int r = rows.FindIndex(x => x.L == l);
        if (r < 0) return;
        int visible = RowArea / RowH;
        if (r < vbar.Value) vbar.Value = r;
        else if (r >= vbar.Value + visible) vbar.Value = Math.Min(Math.Max(0, vbar.Maximum - vbar.LargeChange + 1), r - visible + 1);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        if (seq == null) { TextRenderer.DrawText(g, "No sequence", Font, ClientRectangle, Color.Gray, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter); return; }
        int right = NameW + KeyArea, bottom = HeaderH + RowArea;
        // rows
        using var rowAlt = new SolidBrush(Color.FromArgb(40, 40, 47));
        using var rowSel = new SolidBrush(Color.FromArgb(60, 70, 100));
        using var rowHi = new SolidBrush(Color.FromArgb(48, 56, 72));
        for (int r = vbar.Value; r < rows.Count && Y(r) < bottom; r++)
        {
            var (l, depth) = rows[r];
            int y = Y(r);
            var b = l == SelectedLayer ? rowSel : HighlightLayers.Contains(l) ? rowHi : r % 2 == 1 ? rowAlt : null;
            if (b != null) g.FillRectangle(b, 0, y, right, RowH);
            // most game layers have no name: number them in table order
            var name = l.Name.Length > 0 ? l.Name : $"layer {seq!.Layers.IndexOf(l)}";
            var col = l.Keys.Count == 0 ? Color.Gray : l.Keys.All(k => k.ResId == -1) ? Color.LightSteelBlue : ForeColor;
            TextRenderer.DrawText(g, name, Font, new Rectangle(4 + depth * 12, y, NameW - 8 - depth * 12, RowH), col, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
        g.SetClip(new Rectangle(NameW, 0, KeyArea, bottom));
        // frame grid
        int step = pxPerFrame >= 12 ? 5 : pxPerFrame >= 4 ? 10 : pxPerFrame >= 1.5f ? 30 : 60;
        using var grid = new Pen(Color.FromArgb(52, 52, 60));
        using var grid60 = new Pen(Color.FromArgb(75, 75, 88));
        int f0 = hbar.Value / step * step;
        for (int f = f0; X(f) < right; f += step)
        {
            float x = X(f);
            g.DrawLine(f % 60 == 0 ? grid60 : grid, x, HeaderH, x, bottom);
            TextRenderer.DrawText(g, f.ToString(), Font, new Point((int)x + 2, 2), Color.Silver);
        }
        // the loops, the sequence's length and its attributes
        foreach (var (a0, a1) in Loops())
        {
            using var lb = new SolidBrush(Color.FromArgb(40, 50, 205, 50));
            using var lr = new SolidBrush(Color.FromArgb(12, 50, 205, 50));
            g.FillRectangle(lb, X(a0), HeaderH - 14, X(a1) - X(a0), 14);
            g.FillRectangle(lr, X(a0), HeaderH, X(a1) - X(a0), bottom - HeaderH);
        }
        using (var endPen = new Pen(Color.FromArgb(200, 90, 90), 1.5f) { DashStyle = DashStyle.Dash })
            g.DrawLine(endPen, X(seq.Frames), 0, X(seq.Frames), bottom);
        using (var lenBrush = new SolidBrush(drag == Drag.Length ? Color.White : Color.FromArgb(200, 90, 90)))
            g.FillRectangle(lenBrush, X(seq.Frames) - 3, 0, 6, 8);
        foreach (var a in seq.Attrs)
        {
            float x = X(a.Frame);
            var c = AttrColor(a.Type);
            if (a == dragAttr) c = Color.White;
            using var br = new SolidBrush(c);
            g.FillPolygon(br, new[] { new PointF(x, HeaderH - 1), new PointF(x - 5, HeaderH - 9), new PointF(x + 5, HeaderH - 9) });
            TextRenderer.DrawText(g, SeqProxy.AttrName(a.Type) + (a.LoopCount != 0 ? $" x{a.LoopCount}" : ""), Font, new Point((int)x + 6, HeaderH - 13), c);
        }
        // keys
        using var span = new Pen(Color.FromArgb(90, 120, 150), 2);
        using var hold = new Pen(Color.FromArgb(70, 80, 90), 2);
        for (int r = vbar.Value; r < rows.Count && Y(r) < bottom; r++)
        {
            var l = rows[r].L;
            float cy = Y(r) + RowH / 2f;
            for (int i = 0; i + 1 < l.Keys.Count; i++)
            {
                float x0 = X(l.Keys[i].Frame), x1 = X(l.Keys[i + 1].Frame);
                if (x1 < NameW || x0 > right) continue;
                var (ease, inherited) = EffectiveEase(l, l.Keys[i]);
                if (ease < 2) { g.DrawLine(hold, x0, cy, x1, cy); continue; }
                DrawEase(g, ease, l.Keys[i].LerpLevel, inherited, x0, x1, cy);
            }
            foreach (var k in l.Keys)
            {
                float x = X(k.Frame);
                if (x < NameW - Diamond || x > right + Diamond) continue;
                var pts = new[] { new PointF(x, cy - Diamond), new PointF(x + Diamond, cy), new PointF(x, cy + Diamond), new PointF(x - Diamond, cy) };
                bool sel = SelectedKeys.Contains(k);
                var fill = sel ? Color.Orange : k.ResId == -1 ? Color.FromArgb(34, 34, 40) : k.Mesh != null ? Color.MediumPurple : Color.SteelBlue;
                using var fb = new SolidBrush(fill);
                using var op = new Pen(sel ? Color.White : Color.LightSteelBlue);
                g.FillPolygon(fb, pts); g.DrawPolygon(op, pts);
            }
        }
        if (box is { } bx)
        {
            using var bp = new Pen(Color.White) { DashStyle = DashStyle.Dot };
            g.DrawRectangle(bp, bx);
        }
        // playhead
        using (var ph = new Pen(Color.Orange, 1.5f)) g.DrawLine(ph, X(frame), 0, X(frame), bottom);
        g.ResetClip();
        using var sep = new Pen(Color.FromArgb(70, 70, 80));
        g.DrawLine(sep, NameW, 0, NameW, bottom);
        g.DrawLine(sep, 0, HeaderH, right, HeaderH);
    }

    static Color AttrColor(int t) => t switch { 1 => Color.LimeGreen, 2 => Color.OrangeRed, 4 => Color.DeepSkyBlue, 8 => Color.Silver, _ => Color.Violet };

    /// <summary>Each loop end with the start it jumps back to (the last start before it, else frame 0).</summary>
    IEnumerable<(int Start, int End)> Loops()
    {
        if (seq == null) yield break;
        var a = seq.Attrs;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Type != 2) continue;
            int s0 = 0;
            for (int j = i - 1; j >= 0; j--) if (a[j].Type == 1 && a[j].LoopId == a[i].LoopId) { s0 = a[j].Frame; break; }
            if (a[i].Frame > s0) yield return (s0, a[i].Frame);
        }
    }

    /// <summary>The easing a key's segment uses: its own, else its parents' at that frame (0 at the top: no easing).</summary>
    public static (int Ease, bool Inherited) EffectiveEase(FairyAnime.Layer l, FairyAnime.Key k)
    {
        if (k.Lerp != 0) return (k.Lerp, false);
        for (var p = l.Parent; p != null; p = p.Parent)
        {
            FairyAnime.Key? cur = null;
            foreach (var pk in p.Keys) { if (pk.Frame <= k.Frame) cur = pk; else break; }
            if (cur == null) continue;      // not started yet: its children take what it would have been given
            if (cur.Lerp != 0) return (cur.Lerp, true);
        }
        return (0, true);
    }

    static Color EaseColor(int e) => e switch
    {
        2 => Color.FromArgb(110, 150, 190), 3 => Color.FromArgb(120, 200, 140), 4 => Color.FromArgb(220, 170, 90),
        5 => Color.FromArgb(90, 200, 200), 6 => Color.FromArgb(220, 120, 150), _ => Color.Gray,
    };

    /// <summary>The curve from one key's value (bottom) to the next's (top); dashed if taken from a parent.</summary>
    void DrawEase(Graphics g, int ease, int strength, bool inherited, float x0, float x1, float cy)
    {
        using var pen = new Pen(Color.FromArgb(inherited ? 130 : 230, EaseColor(ease)), 1.5f);
        if (inherited) pen.DashStyle = DashStyle.Dash;
        float w = x1 - x0;
        if (w < 14) { g.DrawLine(pen, x0, cy, x1, cy); return; }
        float lo = cy + RowH * 0.32f, hi = cy - RowH * 0.32f;
        int n = Math.Clamp((int)(w / 3), 4, 48);
        var pts = new PointF[n + 1];
        for (int i = 0; i <= n; i++)
        {
            float t = (float)i / n;
            pts[i] = new PointF(x0 + w * t, lo + (hi - lo) * Math.Clamp(Anime.Ease(ease, strength, t), -0.5f, 1.5f));
        }
        var old = g.SmoothingMode; g.SmoothingMode = SmoothingMode.AntiAlias;
        g.DrawLines(pen, pts);
        g.SmoothingMode = old;
    }

    /// <summary>Easing of the segment under a point (for the tooltip).</summary>
    public string? EaseTextAt(Point p)
    {
        int r = RowAt(p.Y);
        if (seq == null || r < 0 || r >= rows.Count || p.X < NameW) return null;
        var l = rows[r].L;
        for (int i = 0; i + 1 < l.Keys.Count; i++)
            if (p.X > X(l.Keys[i].Frame) + Diamond && p.X < X(l.Keys[i + 1].Frame) - Diamond)
            {
                var (e, inh) = EffectiveEase(l, l.Keys[i]);
                string name = e == 0 ? "none (holds)" : ((Easing)e).ToString();
                if (e is 3 or 4 or 5 or 6) name += $", strength {l.Keys[i].LerpLevel}";
                return $"frames {l.Keys[i].Frame}-{l.Keys[i + 1].Frame}: {name}" + (inh ? " (from a parent layer)" : "");
            }
        return null;
    }

    // ------------------------------------------------------------------ mouse

    enum Drag { None, Scrub, Keys, Box, Attr, Length }
    FairyAnime.Attr? dragAttr; int dragOrig;
    List<(FairyAnime.Attr A, int F)>? lengthRiders;
    readonly ToolTip tip = new() { InitialDelay = 400, ReshowDelay = 100 };
    string? tipText;

    FairyAnime.Attr? AttrAt(Point p)
    {
        if (seq == null || p.Y < HeaderH - 15 || p.Y > HeaderH || p.X < NameW) return null;
        FairyAnime.Attr? best = null; float bd = 7;
        foreach (var a in seq.Attrs)
        {
            float d = Math.Abs(X(a.Frame) - p.X);
            if (d <= bd) { bd = d; best = a; }
        }
        return best;
    }

    bool OnLengthHandle(Point p) => seq != null && p.Y < HeaderH - 15 && p.X >= NameW && Math.Abs(X(seq.Frames) - p.X) <= 5;
    Drag drag;
    Point downAt;
    Rectangle? box;
    Dictionary<FairyAnime.Key, uint>? origFrames;
    int dragDelta;

    (FairyAnime.Layer L, FairyAnime.Key K)? KeyAt(Point p)
    {
        int r = RowAt(p.Y);
        if (r < 0 || r >= rows.Count || p.X < NameW) return null;
        var l = rows[r].L;
        float cy = Y(r) + RowH / 2f;
        FairyAnime.Key? best = null; float bd = Diamond + 3;
        foreach (var k in l.Keys)
        {
            float d = Math.Abs(X(k.Frame) - p.X);
            if (d <= bd && Math.Abs(cy - p.Y) <= Diamond + 3) { bd = d; best = k; }
        }
        return best != null ? (l, best) : null;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (seq == null) return;
        downAt = e.Location;
        int r = RowAt(e.Y);
        var layer = r >= 0 && r < rows.Count ? rows[r].L : null;
        bool ctrl = (ModifierKeys & Keys.Control) != 0, shift = (ModifierKeys & Keys.Shift) != 0;
        if (e.Button == MouseButtons.Right && e.Y < HeaderH && e.X >= NameW)
        {
            HeaderMenu(Math.Max(0, (int)MathF.Round(FrameAt(e.X))), AttrAt(e.Location)).Show(this, e.Location);
            return;
        }
        if (e.Button == MouseButtons.Right)
        {
            if (KeyAt(e.Location) is { } hit && !SelectedKeys.Contains(hit.K)) { SelectedKeys.Clear(); SelectedKeys.Add(hit.K); SelectedLayer = hit.L; SelectionChanged?.Invoke(); }
            else if (layer != null && layer != SelectedLayer && SelectedKeys.Count == 0) { SelectedLayer = layer; SelectionChanged?.Invoke(); }
            Invalidate();
            MenuRequested?.Invoke(layer, Math.Max(0, (int)MathF.Round(FrameAt(e.X))), e.Location);
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        if (AttrAt(e.Location) is { } at) { drag = Drag.Attr; dragAttr = at; dragOrig = at.Frame; Invalidate(); return; }
        if (OnLengthHandle(e.Location))
        {
            drag = Drag.Length; dragOrig = seq.Frames;
            // markers sitting on the end (a stop or loop end, as most sequences have) go with it; Alt leaves them
            lengthRiders = (ModifierKeys & Keys.Alt) != 0 ? new() : seq.Attrs.Where(a => a.Frame == seq.Frames).Select(a => (a, a.Frame)).ToList();
            Invalidate(); return;
        }
        if (e.Y < HeaderH && e.X >= NameW) { drag = Drag.Scrub; Scrub(e.X); return; }
        if (e.X < NameW)
        {
            if (layer == null) return;
            SelectedLayer = layer;
            if (!ctrl) SelectedKeys.Clear();
            SelectionChanged?.Invoke(); Invalidate();
            return;
        }
        if (KeyAt(e.Location) is { } k)
        {
            if (ctrl) { if (!SelectedKeys.Remove(k.K)) SelectedKeys.Add(k.K); }
            else if (!SelectedKeys.Contains(k.K)) { if (!shift) SelectedKeys.Clear(); SelectedKeys.Add(k.K); }
            SelectedLayer = k.L;
            SelectionChanged?.Invoke(); Invalidate();
            if (SelectedKeys.Contains(k.K))
            {
                drag = Drag.Keys; dragDelta = 0;
                origFrames = SelectedKeys.ToDictionary(x => x, x => x.Frame);
            }
            return;
        }
        // empty key area: box select (and a plain click moves the playhead and selects the row)
        drag = Drag.Box;
        if (!ctrl && !shift) SelectedKeys.Clear();
        if (layer != null) SelectedLayer = layer;
        SelectionChanged?.Invoke(); Invalidate();
    }

    void Scrub(int x)
    {
        frame = Math.Max(0, MathF.Round(FrameAt(x)));
        FrameChanged?.Invoke(frame);
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (drag == Drag.None)
        {
            Cursor = AttrAt(e.Location) != null || OnLengthHandle(e.Location) ? Cursors.SizeWE : Cursors.Default;
            var t = e.Y < HeaderH ? (AttrAt(e.Location) is { } ha ? AttrHelp(ha) : OnLengthHandle(e.Location) ? $"Length {seq?.Frames} frames: drag to change (markers on the end go along; Alt leaves them)" : null)
                : KeyAt(e.Location) == null ? EaseTextAt(e.Location) : null;
            if (t != tipText) { tipText = t; tip.SetToolTip(this, t); }
        }
        switch (drag)
        {
            case Drag.Scrub: Scrub(e.X); break;
            case Drag.Attr when dragAttr != null:
            {
                int f = Math.Max(0, (int)MathF.Round(FrameAt(e.X)));
                if (f == dragAttr.Frame) break;
                dragAttr.Frame = f;
                SeqDragging?.Invoke(); Invalidate();
                break;
            }
            case Drag.Length when seq != null:
            {
                int f = Math.Clamp((int)MathF.Round(FrameAt(e.X)), 0, ushort.MaxValue);
                if (f == seq.Frames) break;
                seq.Frames = f;
                foreach (var (a, _) in lengthRiders!) a.Frame = f;
                UpdateBars(); SeqDragging?.Invoke(); Invalidate();
                break;
            }
            case Drag.Keys when origFrames != null:
            {
                int d = (int)MathF.Round((e.X - downAt.X) / pxPerFrame);
                int min = (int)origFrames.Values.Min();
                d = Math.Max(d, -min);
                if (d == dragDelta) break;
                dragDelta = d;
                foreach (var (k, f) in origFrames) k.Frame = (uint)(f + d);
                KeysDragging?.Invoke();
                Invalidate();
                break;
            }
            case Drag.Box:
            {
                var r = Rectangle.FromLTRB(Math.Min(downAt.X, e.X), Math.Min(downAt.Y, e.Y), Math.Max(downAt.X, e.X), Math.Max(downAt.Y, e.Y));
                if (r.Width + r.Height < 4) break;
                box = r;
                Invalidate();
                break;
            }
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        var was = drag; drag = Drag.None;
        if (was == Drag.Attr && dragAttr != null && seq != null)
        {
            var a = dragAttr; dragAttr = null;
            if (a.Frame != dragOrig) { SortAttrs(); SeqEdited?.Invoke($"Move {SeqProxy.AttrName(a.Type)} marker to frame {a.Frame}"); }
            Invalidate();
            return;
        }
        if (was == Drag.Length && seq != null)
        {
            lengthRiders = null;
            if (seq.Frames != dragOrig) { SortAttrs(); SeqEdited?.Invoke($"Sequence length {seq.Frames} frames"); }
            Invalidate();
            return;
        }
        if (was == Drag.Keys && origFrames != null)
        {
            var orig = origFrames; origFrames = null;
            if (dragDelta == 0) return;
            // keys of a layer stay in frame order, two keys on one frame would be ambiguous
            var layers = rows.Select(r => r.L).Where(l => l.Keys.Any(orig.ContainsKey)).ToList();
            bool clash = layers.Any(l => l.Keys.GroupBy(k => k.Frame).Any(g => g.Count() > 1));
            if (clash)
            {
                foreach (var (k, f) in orig) k.Frame = f;
                KeysDragged?.Invoke(false);
                MessageBox.Show(FindForm(), "Two keys of a layer would land on the same frame.", "Move keys", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                foreach (var l in layers) l.Keys.Sort((a, b) => a.Frame.CompareTo(b.Frame));
                KeysDragged?.Invoke(true);
            }
            Invalidate();
        }
        else if (was == Drag.Box)
        {
            if (box is { } r)
            {
                for (int i = vbar.Value; i < rows.Count; i++)
                {
                    float cy = Y(i) + RowH / 2f;
                    if (cy < r.Top || cy > r.Bottom) continue;
                    foreach (var k in rows[i].L.Keys) if (X(k.Frame) >= r.Left && X(k.Frame) <= r.Right) SelectedKeys.Add(k);
                }
                box = null;
            }
            else Scrub(e.X);
            SelectionChanged?.Invoke();
            Invalidate();
        }
    }

    void SortAttrs()
    {
        if (seq == null) return;
        var sorted = seq.Attrs.OrderBy(a => a.Frame).ToList();      // stable: markers on one frame keep their order
        seq.Attrs.Clear(); seq.Attrs.AddRange(sorted);
    }

    static string AttrHelp(FairyAnime.Attr a) => $"{SeqProxy.AttrName(a.Type)} at frame {a.Frame}: " + a.Type switch
    {
        1 => "a loop end jumps back here",
        2 => "jumps back to the loop start before it" + (a.LoopCount != 0 ? $", {a.LoopCount} times" : " (forever)"),
        4 => "playback pauses here until the game resumes it",
        8 => "playback stops here and holds this frame",
        16 => "skip-end: where a loop goes when told to finish",
        _ => "an attribute the game's animes do not use",
    } + ". Drag to move, right-click for more.";

    ContextMenuStrip? headerMenu;

    ContextMenuStrip HeaderMenu(int frame, FairyAnime.Attr? hit)
    {
        headerMenu?.Dispose();
        var m = headerMenu = new ContextMenuStrip();
        if (seq == null) return m;
        var s = seq;
        void Edit(string what, Action change) { change(); SortAttrs(); UpdateBars(); Invalidate(); SeqEdited?.Invoke(what); }
        if (hit != null)
        {
            m.Items.Add($"Delete the {SeqProxy.AttrName(hit.Type)} marker at frame {hit.Frame}", null, (_, _) => Edit($"Delete {SeqProxy.AttrName(hit.Type)} marker", () => s.Attrs.Remove(hit)));
            var to = new ToolStripMenuItem("Change to");
            foreach (int t in new[] { 1, 2, 4, 8, 16 })
                to.DropDownItems.Add(new ToolStripMenuItem(SeqProxy.AttrName(t), null, (_, _) => Edit($"{SeqProxy.AttrName(t)} marker at frame {hit.Frame}", () => hit.Type = t)) { Checked = hit.Type == t });
            m.Items.Add(to);
            if (hit.Type == 2)
                m.Items.Add("Loop count...", null, (_, _) =>
                {
                    var txt = AskText("Times to go round before playing on (0 = forever). The game's own animes always loop forever.", "Loop count", hit.LoopCount.ToString());
                    if (txt != null && int.TryParse(txt, out int n) && n is >= 0 and <= ushort.MaxValue) Edit($"Loop count {n}", () => hit.LoopCount = n);
                });
            m.Items.Add(new ToolStripSeparator());
        }
        void AddAt(int type, string label) =>
            m.Items.Add($"Add {label} at frame {frame}", null, (_, _) => Edit($"Add {SeqProxy.AttrName(type)} marker at frame {frame}", () => s.Attrs.Add(new FairyAnime.Attr { Frame = frame, Type = type })));
        AddAt(1, "loop start");
        AddAt(2, "loop end");
        AddAt(4, "pause");
        AddAt(8, "stop");
        AddAt(16, "skip-end");
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add($"Set length to {frame} frames", null, (_, _) => Edit($"Sequence length {frame} frames", () =>
        {
            foreach (var a in s.Attrs.Where(a => a.Frame == s.Frames)) a.Frame = frame;
            s.Frames = frame;
        }));
        var pb = new ToolStripMenuItem("Playback");
        var proxy = new SeqProxy(s, null!);
        foreach (var p in new[] { Playback.Still, Playback.PlayOnce, Playback.Loop, Playback.LoopAfterIntro })
            pb.DropDownItems.Add(new ToolStripMenuItem(p switch { Playback.PlayOnce => "Play once", Playback.LoopAfterIntro => "Loop after an intro", _ => p.ToString() }, null,
                (_, _) => Edit($"Playback: {p}", () => proxy.Playback = p)) { Checked = SeqProxy.Classify(s) == p });
        m.Items.Add(pb);
        return m;
    }

    static string? AskText(string prompt, string title, string value)
    {
        using var f = new Form { Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false, ClientSize = new Size(380, 110) };
        var l = new Label { Text = prompt, Left = 10, Top = 8, Width = 360, Height = 36 };
        var t = new TextBox { Text = value, Left = 10, Top = 46, Width = 360 };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Left = 214, Top = 76, Width = 75 };
        var no = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 295, Top = 76, Width = 75 };
        f.Controls.AddRange(new Control[] { l, t, ok, no }); f.AcceptButton = ok; f.CancelButton = no;
        return f.ShowDialog() == DialogResult.OK ? t.Text : null;
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        int r = RowAt(e.Y);
        if (r < 0 || r >= rows.Count || e.Button != MouseButtons.Left) return;
        if (e.X < NameW) LayerDoubleClicked?.Invoke(rows[r].L);
        else if (KeyAt(e.Location) == null) EmptyDoubleClicked?.Invoke(rows[r].L, Math.Max(0, (int)MathF.Round(FrameAt(e.X))));
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if ((ModifierKeys & Keys.Control) != 0)
        {
            float at = FrameAt(e.X);
            pxPerFrame = Math.Clamp(pxPerFrame * (e.Delta > 0 ? 1.25f : 0.8f), 0.5f, 40f);
            UpdateBars();
            int v = (int)(at - (e.X - NameW) / pxPerFrame);
            hbar.Value = Math.Clamp(v, 0, Math.Max(0, hbar.Maximum - hbar.LargeChange + 1));
        }
        else if ((ModifierKeys & Keys.Shift) != 0)
            hbar.Value = Math.Clamp(hbar.Value - Math.Sign(e.Delta) * hbar.SmallChange * 2, 0, Math.Max(0, hbar.Maximum - hbar.LargeChange + 1));
        else
            vbar.Value = Math.Clamp(vbar.Value - Math.Sign(e.Delta) * 3, 0, Math.Max(0, vbar.Maximum - vbar.LargeChange + 1));
        Invalidate();
    }

    /// <summary>For tests: a press, a move and a release, as the mouse would make them.</summary>
    internal void TestDrag(Point from, Point to)
    {
        OnMouseDown(new MouseEventArgs(MouseButtons.Left, 1, from.X, from.Y, 0));
        OnMouseMove(new MouseEventArgs(MouseButtons.Left, 0, to.X, to.Y, 0));
        OnMouseUp(new MouseEventArgs(MouseButtons.Left, 1, to.X, to.Y, 0));
    }
    /// <summary>For tests: where a frame is on the ruler (y: 3 = the length handle's row, HeaderH-5 = the markers').</summary>
    internal Point RulerPoint(float f, bool markerRow) => new((int)MathF.Round(X(f)), markerRow ? HeaderH - 5 : 3);
    internal ContextMenuStrip TestHeaderMenu(int frame, FairyAnime.Attr? hit) => HeaderMenu(frame, hit);

    /// <summary>The layers in the order shown (depth-first).</summary>
    public IReadOnlyList<(FairyAnime.Layer L, int Depth)> Rows => rows;
}
