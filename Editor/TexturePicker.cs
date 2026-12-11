using System.Drawing.Drawing2D;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

/// <summary>
/// Chooses what a key draws: a region of one of the bank's textures (drag a rectangle over it), another anime of
/// the bank, or nothing.
/// </summary>
public sealed class TexturePicker : Form
{
    readonly IAnimeEditContext ctx;
    readonly ComboBox kind = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top };
    readonly TextBox filter = new() { Dock = DockStyle.Top, PlaceholderText = "filter..." };
    readonly ListBox list = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    readonly Sheet sheet;
    readonly NumericUpDown nx = Num(), ny = Num(), nw = Num(), nh = Num();
    readonly CheckBox centre = new() { Text = "Pivot to the centre of the region", AutoSize = true, Checked = true };
    readonly Label info = new() { AutoSize = true, ForeColor = Color.DimGray };
    bool syncing;

    public int ResId { get; private set; }
    /// <summary>The source region, for a texture; null otherwise.</summary>
    public RectangleF? PickedRegion { get; private set; }
    public bool CentrePivot => centre.Checked && PickedRegion != null;

    sealed record Choice(int ResId, string Text, int Texture)
    {
        public override string ToString() => Text;
    }

    public TexturePicker(IAnimeEditContext ctx, int resId, RectangleF region)
    {
        this.ctx = ctx;
        ResId = resId;
        Text = "Choose what the key draws";
        Width = 1100; Height = 760; StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false; ShowIcon = false; ShowInTaskbar = false;
        sheet = new Sheet(this) { Dock = DockStyle.Fill };

        kind.Items.AddRange(new object[] { "Texture", "Anime (plays inside this one)", "Nothing (transform only)" });
        var left = new Panel { Dock = DockStyle.Left, Width = 300 };
        left.Controls.Add(list); left.Controls.Add(filter); left.Controls.Add(kind);

        var rect = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 34, Padding = new Padding(4) };
        foreach (var (lbl, n) in new[] { ("x", nx), ("y", ny), ("w", nw), ("h", nh) })
        {
            rect.Controls.Add(new Label { Text = lbl, AutoSize = true, Padding = new Padding(0, 6, 0, 0) });
            rect.Controls.Add(n);
            n.ValueChanged += (_, _) => { if (!syncing) { sheet.Selection = new RectangleF((float)nx.Value, (float)ny.Value, (float)nw.Value, (float)nh.Value); sheet.Invalidate(); } };
        }
        rect.Controls.Add(centre); rect.Controls.Add(info);

        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Width = 90 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 90 };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 38, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(4) };
        buttons.Controls.AddRange(new Control[] { cancel, ok });
        AcceptButton = ok; CancelButton = cancel;

        var right = new Panel { Dock = DockStyle.Fill };
        right.Controls.Add(sheet); right.Controls.Add(rect);
        Controls.Add(right); Controls.Add(left); Controls.Add(buttons);
        Controls.Add(new Label
        {
            Dock = DockStyle.Top, Height = 22, Padding = new Padding(4, 4, 0, 0),
            Text = "Drag on the texture to mark the region; wheel zooms, right drag pans. Only textures of this anime's own bank can be used.",
        });

        var (tex, other) = resId == -1 ? (-1, null) : ctx.Assets.ResolveId(ctx.Bank, (uint)resId);
        kind.SelectedIndex = resId == -1 ? 2 : tex >= 0 ? 0 : 1;
        sheet.Selection = tex >= 0 ? region : RectangleF.Empty;
        kind.SelectedIndexChanged += (_, _) => Fill();
        filter.TextChanged += (_, _) => Fill();
        list.SelectedIndexChanged += (_, _) => OnPick();
        sheet.SelectionChanged += () => SyncNumbers();
        FormClosing += (_, _) =>
        {
            if (DialogResult != DialogResult.OK) return;
            Commit();
        };
        Fill();
        SyncNumbers();
    }

    static NumericUpDown Num() => new() { Width = 80, Minimum = -100000, Maximum = 100000, DecimalPlaces = 1 };

    void Fill()
    {
        var f = ctx.Bank;
        int idBase = f.IdBase;
        var items = new List<Choice>();
        string q = filter.Text.Trim();
        switch (kind.SelectedIndex)
        {
            case 0:
                for (int i = 0; i < f.Textures.Count; i++)
                {
                    var e = f.Textures[i];
                    string t = $"{i,4}  {e.Name}  ({e.Width}x{e.Height})";
                    if (q.Length == 0 || t.Contains(q, StringComparison.OrdinalIgnoreCase)) items.Add(new Choice(idBase + i, t, i));
                }
                break;
            case 1:
                foreach (var e in f.Entries.Take(idBase).Where(e => e.Type == 2 && e.Name.Length > 0))
                {
                    string t = $"{e.Name}  (entry {e.Index})";
                    if (q.Length == 0 || t.Contains(q, StringComparison.OrdinalIgnoreCase)) items.Add(new Choice(e.Index, t, -1));
                }
                break;
            default:
                items.Add(new Choice(-1, "(nothing)", -1));
                break;
        }
        list.BeginUpdate();
        list.Items.Clear();
        list.Items.AddRange(items.ToArray());
        list.EndUpdate();
        int at = items.FindIndex(c => c.ResId == ResId);
        if (at >= 0) list.SelectedIndex = at;
        else if (items.Count > 0 && kind.SelectedIndex == 2) list.SelectedIndex = 0;
        else OnPick();
    }

    void OnPick()
    {
        var c = list.SelectedItem as Choice;
        if (c != null) ResId = c.ResId;
        else if (kind.SelectedIndex == 2) ResId = -1;
        bool tex = c is { Texture: >= 0 };
        sheet.Show(tex ? ctx.Assets.Texture(ctx.Bank, c!.Texture) : null, tex ? ctx.Bank.Textures[c!.Texture] : null);
        foreach (var n in new[] { nx, ny, nw, nh }) n.Enabled = tex;
        centre.Enabled = tex;
        info.Text = c == null ? "" : ctx.Describe(c.ResId);
    }

    void SyncNumbers()
    {
        syncing = true;
        var s = sheet.Selection;
        nx.Value = (decimal)Math.Clamp(s.X, -100000, 100000); ny.Value = (decimal)Math.Clamp(s.Y, -100000, 100000);
        nw.Value = (decimal)Math.Clamp(s.Width, -100000, 100000); nh.Value = (decimal)Math.Clamp(s.Height, -100000, 100000);
        syncing = false;
    }

    void Commit()
    {
        var c = list.SelectedItem as Choice;
        if (kind.SelectedIndex == 2) { ResId = -1; PickedRegion = null; return; }
        if (c == null) { DialogResult = DialogResult.Cancel; return; }
        ResId = c.ResId;
        var sel = sheet.Selection;
        PickedRegion = c.Texture >= 0 && sel.Width > 0 && sel.Height > 0 ? sel : null;
    }

    /// <summary>The texture, zoomable, with a rubber-band region in texture (logical) pixels.</summary>
    sealed class Sheet : Control
    {
        readonly TexturePicker owner;
        Bitmap? bmp;
        float texW = 1, texH = 1;          // logical size: regions are measured in it
        float zoom = 1; PointF pan;
        Point? dragFrom, panFrom; PointF panStart;
        public RectangleF Selection;
        public event Action? SelectionChanged;

        public Sheet(TexturePicker owner) { this.owner = owner; DoubleBuffered = true; ResizeRedraw = true; BackColor = Color.FromArgb(40, 40, 48); }

        public void Show(Surface? s, Fad.Entry? e)
        {
            bmp?.Dispose(); bmp = null;
            if (s != null)
            {
                bmp = s.ToBitmap(Color.FromArgb(60, 60, 70), int.MaxValue);
                (int lw, int lh) = s.LogicalSize ?? (s.Width, s.Height);
                texW = lw; texH = lh;
                Fit();
            }
            Invalidate();
        }

        void Fit()
        {
            zoom = Math.Min((Width - 20) / texW, (Height - 20) / texH);
            if (!(zoom > 0)) zoom = 1;
            pan = new PointF((Width - texW * zoom) / 2, (Height - texH * zoom) / 2);
        }

        PointF ToTex(Point p) => new((p.X - pan.X) / zoom, (p.Y - pan.Y) / zoom);
        RectangleF ToScreen(RectangleF r) => new(pan.X + r.X * zoom, pan.Y + r.Y * zoom, r.Width * zoom, r.Height * zoom);

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            if (bmp == null)
            {
                TextRenderer.DrawText(g, "No texture", Font, ClientRectangle, Color.Gray, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            g.InterpolationMode = zoom >= 2 ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(bmp, ToScreen(new RectangleF(0, 0, texW, texH)));
            using var frame = new Pen(Color.FromArgb(90, 255, 255, 255));
            var all = ToScreen(new RectangleF(0, 0, texW, texH));
            g.DrawRectangle(frame, all.X, all.Y, all.Width, all.Height);
            if (Selection.Width != 0 && Selection.Height != 0)
            {
                var r = ToScreen(Selection);
                using var dim = new SolidBrush(Color.FromArgb(110, 0, 0, 0));
                using var region = new Region(all);
                region.Exclude(r);
                g.FillRegion(dim, region);
                using var pen = new Pen(Color.Yellow, 1.5f) { DashStyle = DashStyle.Dash };
                g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
            }
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); if (bmp != null) Fit(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (e.Button == MouseButtons.Left && bmp != null) dragFrom = e.Location;
            else if (e.Button is MouseButtons.Right or MouseButtons.Middle) { panFrom = e.Location; panStart = pan; }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragFrom is { } a)
            {
                var p = ToTex(a); var q = ToTex(e.Location);
                float x0 = MathF.Round(Math.Min(p.X, q.X)), y0 = MathF.Round(Math.Min(p.Y, q.Y));
                float x1 = MathF.Round(Math.Max(p.X, q.X)), y1 = MathF.Round(Math.Max(p.Y, q.Y));
                Selection = new RectangleF(x0, y0, x1 - x0, y1 - y0);
                SelectionChanged?.Invoke();
                Invalidate();
            }
            else if (panFrom is { } f) { pan = new PointF(panStart.X + e.X - f.X, panStart.Y + e.Y - f.Y); Invalidate(); }
        }

        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); dragFrom = null; panFrom = null; }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            var at = ToTex(e.Location);
            zoom = Math.Clamp(zoom * (e.Delta > 0 ? 1.25f : 0.8f), 0.02f, 64f);
            pan = new PointF(e.X - at.X * zoom, e.Y - at.Y * zoom);
            Invalidate();
        }

        protected override void Dispose(bool disposing) { if (disposing) bmp?.Dispose(); base.Dispose(disposing); }
    }
}
