using System.Diagnostics;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

/// <summary>Plays one sequence at the game's 60 frames per second. Frames are composed on a background thread.</summary>
public sealed class AnimePreview : UserControl
{
    sealed class Canvas : Control
    {
        public Canvas() { DoubleBuffered = true; ResizeRedraw = true; }
    }

    /// <summary>Everything the background thread needs for one sequence; replaced, never edited, when the selection changes.</summary>
    sealed class Clip
    {
        public required Anime Anime; public required int Seq; public required Anime.Seq Info;
        public bool Measured, Empty;
        /// <summary>How long its particle effects need, in frames (0 if it has none).</summary>
        public float Tail;
        /// <summary>It ends, and is played again. (A still pose stays, along with effects that never end.)</summary>
        public bool Restarts;
        public Vector2 Min, Max;
    }

    const float Fps = 60, Hold = 30;       // one-shot sequences pause on the last frame before replaying
    readonly AssetLibrary assets;
    readonly Canvas canvas = new() { Dock = DockStyle.Fill, BackColor = SpriteImage.PreviewBack };
    readonly Button play = new() { Dock = DockStyle.Left, Width = 64 };
    readonly Button restart = new() { Dock = DockStyle.Left, Width = 64, Text = "Restart" };
    readonly Button gif = new() { Dock = DockStyle.Right, Width = 64, Text = "GIF...", Enabled = false };
    readonly TrackBar bar = new() { Dock = DockStyle.Fill, TickStyle = TickStyle.None, AutoSize = false };
    readonly Label status = new() { Dock = DockStyle.Bottom, Height = 38, Padding = new Padding(4, 2, 4, 2) };
    readonly System.Windows.Forms.Timer timer = new() { Interval = 15 };
    readonly Stopwatch clock = new();
    Clip? clip;
    Bitmap? frame, spare;       // on screen, and the one the next frame is drawn into (swapped, not reallocated while the size holds)
    Vector2 origin;
    bool rendering, dirty, playing = true, settingBar;
    float raw;

    public AnimePreview(AssetLibrary assets)
    {
        this.assets = assets;
        var controls = new Panel { Dock = DockStyle.Bottom, Height = 30 };
        controls.Controls.Add(bar); controls.Controls.Add(gif); controls.Controls.Add(restart); controls.Controls.Add(play);
        Controls.Add(canvas); Controls.Add(controls); Controls.Add(status);
        canvas.Paint += (_, e) => PaintFrame(e.Graphics);
        canvas.Resize += (_, _) => dirty = true;
        play.Click += (_, _) => SetPlaying(!playing);
        restart.Click += (_, _) => { raw = 0; clock.Restart(); dirty = true; SetPlaying(true); };
        gif.Click += (_, _) => ExportGif();
        bar.ValueChanged += (_, _) =>
        {
            if (settingBar) return;
            SetPlaying(false);
            raw = bar.Value; dirty = true;
        };
        timer.Tick += (_, _) => Step();
        SetPlaying(true);
        timer.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { timer.Dispose(); frame?.Dispose(); frame = null; spare?.Dispose(); spare = null; clip = null; }
        base.Dispose(disposing);
    }

    /// <summary>True once a frame of the current sequence is on screen (or it has nothing to draw).</summary>
    public bool Ready => clip == null || clip.Empty || frame != null;

    public void Show(string? anime, int seq)
    {
        var a = anime == null ? null : assets.GetAnime(anime);
        if (frame != null) { spare?.Dispose(); spare = frame; frame = null; }
        clip = a != null && a.Seqs.TryGetValue(seq, out var info) ? new Clip { Anime = a, Seq = seq, Info = info } : null;
        gif.Enabled = clip != null;
        raw = 0; clock.Restart(); dirty = true;
        int len = clip?.Info.Length ?? 0;
        settingBar = true;
        bar.Value = 0; bar.Maximum = Math.Max(1, len); bar.Enabled = len > 0;
        settingBar = false;
        SetPlaying(true);
        status.Text = "";
        canvas.Invalidate();
    }

    void ExportGif()
    {
        if (clip is not { } c) return;
        bool was = playing;
        SetPlaying(false);
        using (var dlg = new GifExportDialog(assets, c.Anime, c.Seq)) dlg.ShowDialog(FindForm());
        SetPlaying(was);
    }

    void SetPlaying(bool on)
    {
        playing = on;
        play.Text = on ? "Pause" : "Play";
        clock.Restart();
    }

    void Step()
    {
        if (clip is not { } c || !Visible) { clock.Restart(); return; }
        if (playing)
        {
            raw += (float)clock.Elapsed.TotalSeconds * Fps;
            clock.Restart();
            // a sequence that ends is played again; a loop, or a still pose with moving parts, just carries on
            if (c.Restarts && raw > Math.Max(c.Info.Length, c.Tail) + Hold) raw = 0;
            dirty = true;
        }
        if (dirty) UpdateStatus(c);
        if (rendering || !dirty || canvas.Width < 8 || canvas.Height < 8) return;
        dirty = false; rendering = true;
        float at = raw; int w = canvas.Width, h = canvas.Height;
        var target = spare; spare = null;
        Task.Run(() => Compose(c, at, w, h, target)).ContinueWith(t =>
        {
            void Done()
            {
                rendering = false;
                var bmp = t.Status == TaskStatus.RanToCompletion ? t.Result.Image : null;
                if (IsDisposed) { bmp?.Dispose(); return; }
                if (clip != c) { if (bmp != null) { spare?.Dispose(); spare = bmp; } return; }
                if (bmp != null) { spare?.Dispose(); spare = frame; frame = bmp; }
                if (bmp != null) origin = t.Result.Origin;
                else if (t.IsFaulted) c.Empty = true;
                canvas.Invalidate();
            }
            try { BeginInvoke(Done); }
            catch (InvalidOperationException) { if (t.Status == TaskStatus.RanToCompletion) t.Result.Image?.Dispose(); }   // window closed meanwhile
        }, TaskScheduler.Default);
    }

    void UpdateStatus(Clip c)
    {
        float now = c.Info.At(raw);
        int len = c.Info.Length;
        settingBar = true;
        bar.Value = Math.Clamp((int)now, 0, bar.Maximum);
        settingBar = false;
        var s = len == 0 ? "Still pose" : $"Frame {(int)now} / {len}  ({len / Fps:0.00} s)";
        if (c.Info.Loop is { } l) s += l.Start > 0 || l.End < len ? $", loops {l.Start}-{l.End}" : ", loops";
        else if (len > 0) s += ", plays once";
        if (status.Text != s) status.Text = s;
    }

    /// <param name="reuse">a bitmap to draw into if it is the right size (it is taken over either way)</param>
    unsafe (Bitmap? Image, Vector2 Origin) Compose(Clip c, float at, int w, int h, Bitmap? reuse)
    {
        if (!c.Measured) Measure(c);
        if (c.Empty) { reuse?.Dispose(); return (null, default); }
        var size = c.Max - c.Min;
        float k = Math.Min(2f, Math.Min((w - 12) / size.X, (h - 12) / size.Y));
        var centre = new Vector2(w, h) / 2 - (c.Min + c.Max) / 2 * k;
        if (reuse != null && (reuse.Width != w || reuse.Height != h)) { reuse.Dispose(); reuse = null; }
        var bmp = reuse ?? new Bitmap(w, h, PixelFormat.Format32bppRgb);
        // straight into the bitmap's own pixels: no per-frame buffer
        var d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppRgb);
        try
        {
            int back = SpriteImage.PreviewBack.ToArgb();
            for (int y = 0; y < h; y++)     // drawn on an opaque background, so every blend mode is right
                new Span<int>((byte*)d.Scan0 + (long)y * d.Stride, w).Fill(back);
            assets.Draw(assets.Evaluate(c.Anime, c.Seq, at), Matrix3x2.CreateScale(k) * Matrix3x2.CreateTranslation(centre), (byte*)d.Scan0, w, h, d.Stride);
        }
        catch { bmp.UnlockBits(d); bmp.Dispose(); throw; }
        bmp.UnlockBits(d);
        return (bmp, centre);
    }

    /// <summary>The area the whole animation covers, so the view stays still while it plays.</summary>
    void Measure(Clip c)
    {
        var min = new Vector2(float.MaxValue); var max = new Vector2(float.MinValue);
        bool any = false;
        var endless = new List<float>();
        c.Tail = assets.EffectTail(c.Anime, c.Seq, endless) ?? 0;
        c.Restarts = c.Info.Loop == null && (c.Info.Length > 0 || c.Tail > 0 && endless.Count == 0);
        float span = Math.Max(Math.Max(c.Info.Length, c.Tail), Fps);
        for (int i = 0; i <= 48; i++)
        {
            var items = assets.Evaluate(c.Anime, c.Seq, span * i / 48).Where(x => (x.MeshColors ?? x.Colors).Any(q => q.W > 0.02f));
            if (!AssetLibrary.Bounds(items, out var a, out var b)) continue;
            min = Vector2.Min(min, a); max = Vector2.Max(max, b);
            any = true;
        }
        c.Min = min; c.Max = max; c.Empty = !any;
        c.Measured = true;
    }

    void PaintFrame(Graphics g)
    {
        if (frame == null)
        {
            var text = clip == null ? "" : clip.Empty ? "This sequence draws nothing itself." : "loading...";
            TextRenderer.DrawText(g, text, Font, canvas.ClientRectangle, Color.Gray, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }
        g.DrawImageUnscaled(frame, 0, 0);
        // the object's position
        using var pen = new Pen(Color.FromArgb(150, 255, 255, 255));
        g.DrawLine(pen, origin.X - 6, origin.Y, origin.X + 6, origin.Y);
        g.DrawLine(pen, origin.X, origin.Y - 6, origin.X, origin.Y + 6);
    }

    /// <summary>Evenly spaced frames side by side (headless check).</summary>
    public static Bitmap Sheet(AssetLibrary assets, string anime, int seq, int count, int cell)
    {
        using var p = new AnimePreview(assets);
        p.Show(anime, seq);
        var sheet = new Bitmap(cell * count, cell);
        if (p.clip is not { } c) return sheet;
        using var g = Graphics.FromImage(sheet);
        float span = Math.Max(assets.EffectTail(c.Anime, c.Seq) ?? 0, c.Info.Length > 0 ? c.Info.Length : Fps);
        for (int i = 0; i < count; i++)
        {
            var (img, _) = p.Compose(c, span * i / count, cell, cell, null);
            if (img != null) { g.DrawImageUnscaled(img, i * cell, 0); img.Dispose(); }
        }
        return sheet;
    }
}
