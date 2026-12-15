using System.Numerics;
using System.Runtime.InteropServices;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

public sealed record GifOptions
{
    /// <summary>Start with what comes before the loop.</summary>
    public bool Intro;
    /// <summary>Game frames to stay on the last frame (sequences that play once).</summary>
    public int Hold = 30;
    public int LongestSide = 512;
    /// <summary>Hundredths of a second per picture.</summary>
    public int Delay = 2;
    /// <summary>Null: transparent.</summary>
    public Color? Background = SpriteImage.PreviewBack;
    public bool Dither;
}

/// <summary>Turns one sequence into an animated GIF at the game's speed.</summary>
public sealed class GifExporter
{
    const int Search = 2400, MaxPeriod = 1200, Margin = 2;
    readonly AssetLibrary assets;
    readonly Anime anime;
    readonly int seq;
    readonly List<(Vector2 Min, Vector2 Max)?> bounds = new();     // per game frame

    /// <summary>It repeats (or is a still); otherwise it plays once.</summary>
    public bool Repeats { get; }
    /// <summary>Game frames after which the picture repeats exactly, from LoopStart on. 1 = it doesn't move.</summary>
    public int Period { get; private set; } = 1;
    public int LoopStart { get; private set; }
    /// <summary>False: parts of it never line up again, so there is a jump where the GIF restarts.</summary>
    public bool Seamless { get; private set; } = true;
    readonly int length;
    readonly float? effects;        // frames they need
    float repeat;                   // frames after which endless effects repeat

    /// <summary>Looks through the sequence; takes a moment.</summary>
    public GifExporter(AssetLibrary assets, Anime anime, int seq, CancellationToken cancel = default)
    {
        this.assets = assets; this.anime = anime; this.seq = seq;
        var info = anime.Seqs[seq];
        var endless = new List<float>();
        effects = assets.EffectTail(anime, seq, endless);
        length = info.Loop != null ? info.Length : Math.Max(info.Length, (int)MathF.Ceiling(effects ?? 0));
        Repeats = info.Loop != null || info.Length == 0 && (effects == null || endless.Count > 0);
        if (Repeats)
        {
            FindPeriod(info, cancel);
            if (effects is { } tail) FitEffects(info, tail, endless, cancel);
        }
        else Scan(length + 1, null, cancel);
    }

    void Scan(int frames, List<int>? hashes, CancellationToken cancel)
    {
        for (int t = bounds.Count; t < frames; t++)
        {
            cancel.ThrowIfCancellationRequested();
            var items = assets.Evaluate(anime, seq, t, particles: hashes == null, repeat);
            hashes?.Add(Fingerprint(items));
            bounds.Add(AssetLibrary.Bounds(items.Where(x => (x.MeshColors ?? x.Colors).Any(q => q.W > 0.02f)), out var lo, out var hi) ? (lo, hi) : null);
        }
    }

    /// <summary>Nested animes run on their own clocks, so the picture may take several passes to repeat, or repeat only after a while.</summary>
    void FindPeriod(Anime.Seq info, CancellationToken cancel)
    {
        int step = info.Loop is { } l ? l.End - l.Start : 1, start = info.Loop?.Start ?? 0;
        var h = new List<int>();
        int n = Math.Max(Search, start + step * 3);
        Scan(n, h, cancel);
        for (int p = step; p <= Math.Max(MaxPeriod, step); p += step)
        {
            cancel.ThrowIfCancellationRequested();
            int s = n - p;
            while (s > start && h[s - 1] == h[s - 1 + p]) s--;
            if (s + 2 * p > n) continue;        // seen fewer than two whole passes
            Period = p; LoopStart = s;
            return;
        }
        Period = info.Loop != null ? step : 300; LoopStart = start; Seamless = false;
    }

    /// <summary>
    /// Particles are random, so they are made to repeat along with the rest: after enough time to see them move,
    /// and if possible when the effects start over anyway. The loop starts once they are in full swing.
    /// </summary>
    void FitEffects(Anime.Seq info, float tail, List<float> endless, CancellationToken cancel)
    {
        int sprites = Period, step = info.Loop is { } l ? l.End - l.Start : 1;
        if (endless.Count > 0)
        {
            int least = (Math.Max(120, (int)endless.Min()) + sprites - 1) / sprites * sprites;
            Period = least;
            for (int p = least; p <= MaxPeriod; p += sprites)
                if (endless.All(e => Math.Abs(p / e - MathF.Round(p / e)) < 0.01f)) { Period = p; break; }
        }
        repeat = Period;
        while (LoopStart < tail) LoopStart += step;
        bounds.Clear();
        Scan(LoopStart + Period, null, cancel);
    }

    static int Fingerprint(List<DrawItem> items)
    {
        var h = new HashCode();
        foreach (var i in items)
        {
            h.Add(i.Archive); h.Add(i.Texture); h.Add(i.Src); h.Add(i.M); h.Add(i.Blend);
            h.Add((i.FlipX ? 1 : 0) | (i.FlipY ? 2 : 0) | (i.Repeat ? 4 : 0));
            foreach (var c in i.MeshColors ?? i.Colors) h.Add(c);
            foreach (var p in i.MeshPoints ?? Array.Empty<Vector2>()) h.Add(p);
            foreach (var p in i.MeshUvs ?? Array.Empty<Vector2>()) h.Add(p);
        }
        return h.ToHashCode();
    }

    /// <summary>Game frames covered, end excluded.</summary>
    public (int Start, int End) Range(GifOptions o) => Repeats
        ? (o.Intro ? 0 : LoopStart, LoopStart + Period)
        : (0, length + 1 + o.Hold);

    /// <summary>When each picture is taken (game frames) and how long it stays (1/100 s). Rounding never accumulates.</summary>
    public List<(float At, int Delay)> Schedule(GifOptions o)
    {
        var (start, end) = Range(o);
        int total = Math.Max(o.Delay, (int)MathF.Round((end - start) * 100 / 60f));
        int n = Repeats && !o.Intro && Period == 1 ? 1 : Math.Max(1, total / o.Delay);
        return Enumerable.Range(0, n).Select(i =>
            (start + (end - start) * (float)i / n, (int)((long)total * (i + 1) / n - (long)total * i / n))).ToList();
    }

    bool Area(GifOptions o, out Vector2 min, out Vector2 max)
    {
        var (start, end) = Range(o);
        min = new Vector2(float.MaxValue); max = new Vector2(float.MinValue);
        bool any = false;
        for (int t = start; t < Math.Min(end, bounds.Count); t++)
            if (bounds[t] is { } b) { min = Vector2.Min(min, b.Min); max = Vector2.Max(max, b.Max); any = true; }
        return any;
    }

    /// <summary>Picture size at one pixel per unit; null if nothing is drawn.</summary>
    public Size? NaturalSize(GifOptions o) => Area(o, out var a, out var b)
        ? new Size((int)MathF.Ceiling(b.X - a.X) + 2 * Margin, (int)MathF.Ceiling(b.Y - a.Y) + 2 * Margin) : null;

    (Size Size, Matrix3x2 View)? Layout(GifOptions o)
    {
        if (!Area(o, out var min, out var max)) return null;
        var d = max - min;
        float longest = Math.Max(d.X, d.Y), k = (o.LongestSide - 2 * Margin) / MathF.Ceiling(longest);
        int Side(float v) => Math.Max(1, (int)MathF.Ceiling(v * k - 0.001f)) + 2 * Margin;
        var size = new Size(Side(d.X), Side(d.Y));
        var centre = new Vector2(size.Width, size.Height) / 2;
        return (size, Matrix3x2.CreateTranslation(-(min + max) / 2) * Matrix3x2.CreateScale(k) * Matrix3x2.CreateTranslation(centre));
    }

    public Size? OutputSize(GifOptions o) => Layout(o)?.Size;

    /// <summary>BGRA, alpha 0 or 255.</summary>
    byte[] Render(float at, Size size, Matrix3x2 view, Color? background)
    {
        var buf = new byte[size.Width * size.Height * 4];
        if (background is { } c) MemoryMarshal.Cast<byte, int>(buf).Fill(c.ToArgb());
        assets.Draw(assets.Evaluate(anime, seq, at, repeat: repeat), view, buf, size.Width, size.Height);
        for (int i = 0; i < buf.Length; i += 4)
        {
            if (background != null) { buf[i + 3] = 255; continue; }
            // light is stored as colour without alpha, so it counts as coverage too
            int cover = Math.Max(Math.Max(buf[i], buf[i + 1]), Math.Max(buf[i + 2], buf[i + 3]));
            if (cover < 128) { buf[i] = buf[i + 1] = buf[i + 2] = buf[i + 3] = 0; continue; }
            for (int q = 0; q < 3; q++) buf[i + q] = (byte)(buf[i + q] * 255 / cover);
            buf[i + 3] = 255;
        }
        return buf;
    }

    /// <summary>Render in parallel, hand over in order.</summary>
    void RenderAll(IReadOnlyList<float> times, Size size, Matrix3x2 view, GifOptions o, CancellationToken cancel, Action<int, byte[]> use)
    {
        int batch = Math.Clamp(Environment.ProcessorCount, 1, 8);
        for (int i = 0; i < times.Count; i += batch)
        {
            cancel.ThrowIfCancellationRequested();
            int first = i;
            var done = new byte[Math.Min(batch, times.Count - i)][];
            Parallel.For(0, done.Length, k => done[k] = Render(times[first + k], size, view, o.Background));
            for (int k = 0; k < done.Length; k++) use(first + k, done[k]);
        }
    }

    /// <summary>The file is only replaced once the new one is complete.</summary>
    public void Export(string path, GifOptions o, IProgress<float>? progress = null, CancellationToken cancel = default)
    {
        if (Layout(o) is not { } lay) throw new InvalidOperationException("This sequence draws nothing itself.");
        var plan = Schedule(o);
        var times = plan.Select(x => x.At).ToList();
        var palette = new GifPalette(o.Background ?? Color.Black);
        const int Samples = 48;
        var some = times.Count <= Samples ? times : Enumerable.Range(0, Samples).Select(i => times[(int)((long)i * times.Count / Samples)]).ToList();
        float work = some.Count + times.Count;
        RenderAll(some, lay.Size, lay.View, o, cancel, (i, px) => { palette.Add(px); progress?.Report((i + 1) / work); });
        palette.Build();

        var temp = path + ".part";
        try
        {
            using (var gif = new GifWriter(File.Create(temp), lay.Size.Width, lay.Size.Height, palette.Table, o.Background == null))
            {
                RenderAll(times, lay.Size, lay.View, o, cancel, (i, px) =>
                {
                    gif.Add(palette.Map(px, lay.Size.Width, o.Dither), plan[i].Delay);
                    progress?.Report((some.Count + i + 1) / work);
                });
                gif.Finish();
            }
            File.Move(temp, path, true);
        }
        catch
        {
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}

/// <summary>Options + progress for exporting one sequence.</summary>
public sealed class GifExportDialog : Form
{
    static GifOptions last = new();
    static string? lastFolder;

    static readonly int[] Delays = { 2, 3, 4, 5, 8, 10 };
    readonly ComboBox range = Combo("Loop only", "Intro + loop");
    readonly NumericUpDown hold = new() { DecimalPlaces = 1, Increment = .1m, Maximum = 10, Dock = DockStyle.Fill };
    readonly NumericUpDown size = new() { Minimum = 16, Maximum = 2048, Increment = 16, Dock = DockStyle.Fill };
    readonly ComboBox rate = Combo(Delays.Select(d => $"{100f / d:0.#} per second").ToArray());
    readonly ComboBox back = Combo("Viewer grey", "Transparent (hard edges)", "Black", "White", "Custom...");
    readonly CheckBox dither = new() { Text = "Smooth gradients (dither)", AutoSize = true };
    readonly Label info = new() { Dock = DockStyle.Fill, Text = "Looking through the sequence..." };
    readonly ProgressBar progress = new() { Dock = DockStyle.Fill, Maximum = 1000 };
    readonly Button export = new() { Text = "Export...", Width = 90, Height = 30, Enabled = false };
    readonly Button cancel = new() { Text = "Cancel", Width = 90, Height = 30, DialogResult = DialogResult.Cancel };
    readonly TableLayoutPanel table = new() { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(8) };
    readonly CancellationTokenSource stop = new();
    readonly string name;
    GifExporter? exporter;
    Color custom = Color.FromArgb(0, 255, 0);
    bool busy, loading = true;

    static ComboBox Combo(params string[] items)
    {
        var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        c.Items.AddRange(items);
        c.SelectedIndex = 0;
        return c;
    }

    public GifExportDialog(AssetLibrary assets, Anime anime, int seq)
    {
        name = $"{anime.Name}_{seq}";
        Text = $"Export {anime.Name} seq {seq} as GIF";
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(400, 330);
        FormBorderStyle = FormBorderStyle.FixedDialog; StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = false; ShowIcon = false; ShowInTaskbar = false;

        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Row(string label, Control c)
        {
            table.Controls.Add(new Label { Text = label, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft });
            table.Controls.Add(c);
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }
        Row("Part", range);
        Row("Hold at end (s)", hold);
        Row("Longest side (px)", size);
        Row("Pictures", rate);
        Row("Background", back);
        Row("", dither);
        table.Controls.Add(info); table.SetColumnSpan(info, 2); table.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        table.Controls.Add(progress); table.SetColumnSpan(progress, 2); table.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(4) };
        buttons.Controls.AddRange(new Control[] { cancel, export });
        Controls.Add(table); Controls.Add(buttons);
        AcceptButton = export; CancelButton = cancel;

        range.SelectedIndex = last.Intro ? 1 : 0;
        hold.Value = Math.Min(10, last.Hold / 60m);
        rate.SelectedIndex = Math.Max(0, Array.IndexOf(Delays, last.Delay));
        dither.Checked = last.Dither;
        if (last.Background is not { } c) back.SelectedIndex = 1;
        else if (c == Color.Black) back.SelectedIndex = 2;
        else if (c == Color.White) back.SelectedIndex = 3;
        else if (c != SpriteImage.PreviewBack) { custom = c; back.SelectedIndex = 4; }
        table.Enabled = false;

        foreach (var box in new[] { range, rate, back }) box.SelectedIndexChanged += (_, _) => UpdateInfo();
        back.SelectionChangeCommitted += (_, _) =>
        {
            if (back.SelectedIndex != 4) return;
            using var pick = new ColorDialog { Color = custom, FullOpen = true };
            if (pick.ShowDialog(this) == DialogResult.OK) custom = pick.Color;
        };
        hold.ValueChanged += (_, _) => UpdateInfo();
        size.ValueChanged += (_, _) => UpdateInfo();
        export.Click += async (_, _) => await Export();
        Shown += async (_, _) =>
        {
            try { exporter = await Task.Run(() => new GifExporter(assets, anime, seq, stop.Token)); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { if (!IsDisposed) info.Text = "Could not read the sequence: " + ex.Message; return; }
            if (!IsDisposed && !stop.IsCancellationRequested) Ready();
        };
        FormClosing += (_, e) =>
        {
            stop.Cancel();
            if (busy) { e.Cancel = true; info.Text = "Cancelling..."; }     // closes once the worker has let go of the file
        };
    }

    GifOptions Options => new()
    {
        Intro = range.SelectedIndex == 1, Hold = (int)Math.Round(hold.Value * 60), LongestSide = (int)size.Value,
        Delay = Delays[rate.SelectedIndex], Dither = dither.Checked,
        Background = back.SelectedIndex switch { 0 => SpriteImage.PreviewBack, 1 => null, 2 => Color.Black, 3 => Color.White, _ => custom },
    };

    void Ready()
    {
        table.Enabled = true;
        range.Enabled = exporter!.Repeats && exporter.LoopStart > 0;
        if (!range.Enabled) range.SelectedIndex = 0;
        hold.Enabled = !exporter.Repeats;
        if (exporter.NaturalSize(Options) is { } n) size.Value = Math.Clamp(Math.Max(n.Width, n.Height), 16, 512);
        loading = false;
        UpdateInfo();
    }

    void UpdateInfo()
    {
        if (loading || busy || exporter == null) return;
        var o = Options;
        export.Enabled = false;
        if (exporter.OutputSize(o) is not { } px) { info.Text = "This sequence draws nothing itself."; return; }
        var plan = exporter.Schedule(o);
        var natural = exporter.NaturalSize(o)!.Value;
        var s = $"{px.Width} x {px.Height} px (game size {natural.Width} x {natural.Height}), ";
        s += plan.Count == 1 ? "still picture" : $"{plan.Count} pictures, {plan.Sum(p => p.Delay) / 100f:0.00} s";
        if (!exporter.Seamless) s += "\nIts parts never line up again, so there is a jump where it restarts.";
        info.Text = s;
        export.Enabled = true;
    }

    async Task Export()
    {
        using var dlg = new SaveFileDialog { Filter = "Animated GIF|*.gif", DefaultExt = "gif", FileName = name + ".gif" };
        if (lastFolder != null) dlg.InitialDirectory = lastFolder;
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        lastFolder = Path.GetDirectoryName(dlg.FileName);
        var o = Options;
        last = exporter!.Repeats ? o with { Intro = range.Enabled ? o.Intro : last.Intro, Hold = last.Hold } : o with { Intro = last.Intro };
        busy = true; table.Enabled = export.Enabled = false;
        var path = dlg.FileName;
        var report = new Progress<float>(v => { if (busy) progress.Value = Math.Clamp((int)(v * 1000), 0, 1000); });
        string? error = null;
        bool done = false;
        try { await Task.Run(() => exporter.Export(path, o, report, stop.Token)); done = true; }
        catch (OperationCanceledException) { }
        catch (Exception ex) { error = ex.Message; }
        busy = false;
        if (error != null && !stop.IsCancellationRequested)
        {
            MessageBox.Show(this, $"Could not export the GIF:\n{error}", Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            progress.Value = 0; table.Enabled = true;
            UpdateInfo();
            return;
        }
        DialogResult = done ? DialogResult.OK : DialogResult.Cancel;
        Close();
    }
}
