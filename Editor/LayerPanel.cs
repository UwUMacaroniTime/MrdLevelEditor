using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

/// <summary>One row per layer: show, lock, solo, and which one new objects go on.</summary>
public sealed class LayerPanel : Control
{
    const int Layers = 10;
    readonly MapView map;
    readonly int[] counts = new int[Layers];
    bool[]? beforeSolo;
    int soloLayer = -1;
    readonly ToolTip tip = new();
    int tipColumn = -2;

    public event Action? ActiveChanged;
    /// <summary>Visibility or locks changed.</summary>
    public event Action? Changed;

    public LayerPanel(MapView map)
    {
        this.map = map;
        DoubleBuffered = true; ResizeRedraw = true;
        BackColor = SystemColors.Window;
        Height = RowH * (Layers + 1) + 4;
    }

    protected override void Dispose(bool disposing) { if (disposing) tip.Dispose(); base.Dispose(disposing); }

    int RowH => Math.Max(18, Font.Height + 4);
    const int ColEye = 4, ColLock = 48, ColSolo = 92, ColName = 136, ColW = 40;

    protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); Height = RowH * (Layers + 1) + 4; }

    public static string NameOf(int l) => l switch { 0 => "backdrop", 5 => "gameplay", < 5 => "behind", _ => "in front" };

    public void SetCounts(StageFile? st)
    {
        Array.Clear(counts);
        if (st != null) foreach (var r in st.Records) if (r.Id > 2 && r.Layer >= 0 && r.Layer < Layers) counts[r.Layer]++;
        Invalidate();
    }

    public void ResetSolo() { beforeSolo = null; soloLayer = -1; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        const TextFormatFlags left = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis, mid = TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter;
        void Text(string s, int x, int y, int w, Color c, TextFormatFlags f) => TextRenderer.DrawText(g, s, Font, new Rectangle(x, y, w, RowH), c, f);
        g.FillRectangle(SystemBrushes.Control, 0, 0, Width, RowH);
        Text("Show", ColEye - 2, 0, ColW + 4, SystemColors.GrayText, mid); Text("Lock", ColLock - 2, 0, ColW + 4, SystemColors.GrayText, mid); Text("Solo", ColSolo - 2, 0, ColW + 4, SystemColors.GrayText, mid);
        Text("Layer (0-9 = active)", ColName, 0, Width - ColName, SystemColors.GrayText, left);
        for (int i = 0; i < Layers; i++)
        {
            int l = Layers - 1 - i, y = RowH * (i + 1);      // nearest on top
            bool active = l == map.ActiveLayer, shown = map.LayerVisible[l], locked = map.LockedLayers[l];
            if (active) g.FillRectangle(SystemBrushes.Highlight, 0, y, Width, RowH);
            var fg = active ? SystemColors.HighlightText : shown && !locked ? SystemColors.WindowText : SystemColors.GrayText;
            Box(g, ColEye, y, shown, fg); Box(g, ColLock, y, locked, fg); Box(g, ColSolo, y, soloLayer == l, fg);
            Text($"{l}  {NameOf(l)}" + (locked ? "  (locked)" : shown ? "" : "  (hidden)"), ColName, y, Width - ColName - 56, fg, left);
            Text(counts[l].ToString(), Width - 60, y, 54, fg, TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
        }
    }

    void Box(Graphics g, int x, int y, bool on, Color c)
    {
        using var pen = new Pen(c);
        var r = new Rectangle(x + ColW / 2 - 6, y + RowH / 2 - 6, 11, 11);
        g.DrawRectangle(pen, r);
        if (!on) return;
        using var b = new SolidBrush(c);
        g.FillRectangle(b, r.X + 3, r.Y + 3, 6, 6);
    }

    (int Layer, int Column) At(Point p)
    {
        int row = p.Y / RowH - 1;
        int col = p.X < ColLock ? 0 : p.X < ColSolo ? 1 : p.X < ColName ? 2 : 3;
        return (row >= 0 && row < Layers ? Layers - 1 - row : -1, col);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int c = At(e.Location).Column;
        if (c == tipColumn) return;
        tipColumn = c;
        tip.SetToolTip(this, c switch { 0 => "Show this layer", 1 => "Lock: can't be clicked or changed on the map", 2 => "Show only this layer", _ => "Make this the layer new objects go on" });
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        var (l, c) = At(e.Location);
        if (l < 0) return;
        switch (c)
        {
            case 0: map.LayerVisible[l] = !map.LayerVisible[l]; ResetSolo(); Changed?.Invoke(); break;
            case 1: SetLocked(l, !map.LockedLayers[l]); break;
            case 2: Solo(l); break;
            default: SetActive(l); break;
        }
        Invalidate();
    }

    public void SetLocked(int l, bool on) { map.LockedLayers[l] = on; Changed?.Invoke(); Invalidate(); }

    public void SetActive(int l)
    {
        if (l < 0 || l >= Layers) return;
        map.ActiveLayer = l;
        ActiveChanged?.Invoke();
        Invalidate();
    }

    public void Solo(int l)
    {
        if (soloLayer == l)
        {
            beforeSolo?.CopyTo(map.LayerVisible, 0);
            ResetSolo();
        }
        else
        {
            beforeSolo ??= (bool[])map.LayerVisible.Clone();
            for (int i = 0; i < Layers; i++) map.LayerVisible[i] = i == l;
            soloLayer = l;
        }
        Changed?.Invoke();
        Invalidate();
    }
}
