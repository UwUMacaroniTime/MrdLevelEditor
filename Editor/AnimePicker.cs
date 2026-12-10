using System.ComponentModel;
using System.Drawing.Design;
using System.Drawing.Drawing2D;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

/// <summary>Modal browser: anime list (grouped by prefix) + thumbnail grid of that anime's sequences.</summary>
public sealed class AnimePicker : Form
{
    const int Thumb = 112;
    readonly AssetLibrary assets;
    // Thumbnails are rendered small into a cache of the picker's own, so browsing does not fill the map's sprite cache.
    readonly SpriteCache thumbs;
    readonly TextBox search = new() { Dock = DockStyle.Top, PlaceholderText = "search anime / texture name..." };
    readonly TreeView tree = new() { Dock = DockStyle.Fill, HideSelection = false };
    readonly ListView grid = new() { Dock = DockStyle.Fill, View = View.LargeIcon, MultiSelect = false, HideSelection = false };
    readonly ImageList images = new() { ImageSize = new Size(Thumb, Thumb), ColorDepth = ColorDepth.Depth32Bit };
    readonly AnimePreview preview;
    readonly Label info = new() { Dock = DockStyle.Bottom, Height = 22, TextAlign = ContentAlignment.MiddleLeft };
    readonly System.Windows.Forms.Timer poll = new() { Interval = 200 };
    string? currentAnime;
    readonly Dictionary<int, int> seqToItem = new();
    readonly HashSet<int> pendingSeqs = new();

    public string? SelectedAnime { get; private set; }
    public int SelectedSeq { get; private set; }

    public AnimePicker(AssetLibrary assets, string? anime, int seq, bool lockAnime = false)
    {
        this.assets = assets;
        thumbs = new SpriteCache(assets, Thumb * 2);
        preview = new AnimePreview(assets) { Dock = DockStyle.Fill };
        Text = "Choose anime / sequence";
        Width = 1150; Height = 760; StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false; ShowIcon = false; ShowInTaskbar = false;
        grid.LargeImageList = images;
        grid.BackColor = Color.FromArgb(40, 40, 48); grid.ForeColor = Color.White;

        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Width = 90 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 90 };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 38, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(4) };
        buttons.Controls.AddRange(new Control[] { cancel, ok });
        AcceptButton = ok; CancelButton = cancel;

        var left = new Panel { Dock = DockStyle.Fill };
        left.Controls.Add(tree); left.Controls.Add(search);
        var right = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
        right.Panel1.Controls.Add(grid);
        right.Panel2.Controls.Add(preview); right.Panel2.Controls.Add(info);
        var split = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1 };
        split.Panel1.Controls.Add(left); split.Panel2.Controls.Add(right);
        if (lockAnime) { split.Panel1Collapsed = true; Text = $"Choose a sequence of {anime}"; }
        Controls.Add(split); Controls.Add(buttons);
        Load += (_, _) => { if (!lockAnime) split.SplitterDistance = 260; right.SplitterDistance = Math.Max(300, right.Width - 330); };

        BuildTree("");
        search.TextChanged += (_, _) => BuildTree(search.Text.Trim());
        tree.AfterSelect += (_, e) => { if (e.Node?.Tag is string a) ShowAnime(a, null); };
        grid.SelectedIndexChanged += (_, _) => OnSeqSelected();
        grid.DoubleClick += (_, _) => { if (SelectedAnime != null) { DialogResult = DialogResult.OK; Close(); } };
        poll.Tick += (_, _) => FillThumbs();
        poll.Start();
        FormClosed += (_, _) => { poll.Dispose(); images.Dispose(); thumbs.Retain(new()); thumbs.Dispose(); };

        if (!string.IsNullOrEmpty(anime)) { SelectInTree(anime); ShowAnime(anime, seq); }
    }

    static string Group(string name) =>
        name.StartsWith("mt") ? "Map tiles (mt)" :
        name.StartsWith("gi") ? "Gimmicks / enemies (gi)" :
        name.StartsWith("ui") ? "UI (ui)" :
        name.Length > 0 && char.IsDigit(name[0]) ? "Characters (0000...)" : "Other";

    void BuildTree(string filter)
    {
        tree.BeginUpdate();
        tree.Nodes.Clear();
        foreach (var g in assets.AnimeNames.OrderBy(n => n).GroupBy(Group).OrderBy(g => g.Key))
        {
            var gn = new TreeNode(g.Key);
            foreach (var a in g)
            {
                var desc = assets.Describe(a);
                if (filter.Length > 0 && !a.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    && !desc.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                gn.Nodes.Add(new TreeNode(desc.Length > 0 ? $"{a}  ({desc})" : a) { Tag = a });
            }
            if (gn.Nodes.Count > 0) tree.Nodes.Add(gn);
        }
        if (filter.Length > 0) tree.ExpandAll();
        tree.EndUpdate();
    }

    void SelectInTree(string anime)
    {
        foreach (TreeNode g in tree.Nodes)
            foreach (TreeNode n in g.Nodes)
                if ((string?)n.Tag == anime) { g.Expand(); tree.SelectedNode = n; n.EnsureVisible(); return; }
    }

    void ShowAnime(string anime, int? selectSeq)
    {
        if (anime == currentAnime && selectSeq == null) return;
        currentAnime = anime;
        grid.BeginUpdate();
        grid.Items.Clear(); images.Images.Clear(); seqToItem.Clear(); pendingSeqs.Clear();
        thumbs.Retain(new());       // the previous anime's thumbnails are in the image list already; stop rendering any still queued
        foreach (var s in assets.SeqIds(anime))
        {
            images.Images.Add(Placeholder());
            var it = new ListViewItem($"seq {s}", images.Images.Count - 1) { Tag = s };
            seqToItem[s] = grid.Items.Count;
            grid.Items.Add(it);
            pendingSeqs.Add(s);
        }
        grid.EndUpdate();
        if (grid.Items.Count > 0)
        {
            int idx = selectSeq != null && seqToItem.TryGetValue(selectSeq.Value, out var i) ? i : 0;
            grid.Items[idx].Selected = true;
            grid.Items[idx].EnsureVisible();
        }
        FillThumbs();
    }

    void FillThumbs()
    {
        if (currentAnime == null || pendingSeqs.Count == 0) return;
        foreach (var s in pendingSeqs.ToList())
        {
            if (!thumbs.TryGet(currentAnime, s, out var img)) continue;
            pendingSeqs.Remove(s);
            images.Images[seqToItem[s]] = img != null ? MakeThumb(img.Preview) : Placeholder("(none)");
            img?.ReleasePreview();
            grid.Invalidate();
            if (SelectedSeq == s && SelectedAnime == currentAnime) ShowInfo(img);
        }
    }

    void OnSeqSelected()
    {
        if (grid.SelectedItems.Count == 0 || currentAnime == null) return;
        SelectedAnime = currentAnime;
        SelectedSeq = (int)grid.SelectedItems[0].Tag!;
        preview.Show(currentAnime, SelectedSeq);
        ShowInfo(thumbs.TryGet(currentAnime, SelectedSeq, out var img) ? img : null);
    }

    /// <summary>For the headless screenshot.</summary>
    public bool PreviewReady => preview.Ready;
    /// <summary>For the headless memory test: what clicking the anime in the tree does.</summary>
    internal void Browse(string anime) => SelectInTree(anime);
    internal bool ThumbsPending => pendingSeqs.Count > 0;

    void ShowInfo(SpriteImage? img)
    {
        info.Text = $"  {SelectedAnime}  seq {SelectedSeq}" + (img != null ? $"   {img.Width:0}x{img.Height:0} units" : "");
    }

    static Bitmap MakeThumb(Bitmap src)
    {
        var b = new Bitmap(Thumb, Thumb);
        using var g = Graphics.FromImage(b);
        g.Clear(Color.FromArgb(40, 40, 48));
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        float k = Math.Min((Thumb - 4f) / src.Width, (Thumb - 4f) / src.Height);
        float w = src.Width * k, h = src.Height * k;
        lock (src) g.DrawImage(src, (Thumb - w) / 2, (Thumb - h) / 2, w, h);
        return b;
    }

    static Bitmap Placeholder(string text = "...")
    {
        var b = new Bitmap(Thumb, Thumb);
        using var g = Graphics.FromImage(b);
        g.Clear(Color.FromArgb(40, 40, 48));
        TextRenderer.DrawText(g, text, SystemFonts.DefaultFont, new Rectangle(0, 0, Thumb, Thumb), Color.Gray,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        return b;
    }
}

/// <summary>PropertyGrid "..." button for Anime / Seq: opens the picker and sets both in one undo step.</summary>
public sealed class AnimePickerEditor : UITypeEditor
{
    public override UITypeEditorEditStyle GetEditStyle(ITypeDescriptorContext? context) => UITypeEditorEditStyle.Modal;

    public override object? EditValue(ITypeDescriptorContext? context, IServiceProvider provider, object? value)
    {
        // The main window applies it to the whole selection; the grid refreshes itself afterwards.
        if (EditorContext.BrowseAnime is { } browse) { browse(); return value; }
        if (context?.Instance is not RecordProxy p || EditorContext.Assets == null) return value;
        using var dlg = new AnimePicker(EditorContext.Assets, p.Anime, p.Seq);
        if (dlg.ShowDialog() != DialogResult.OK || dlg.SelectedAnime == null) return value;
        p.SetAnimeSeq(dlg.SelectedAnime, dlg.SelectedSeq);
        return context.PropertyDescriptor?.Name == nameof(RecordProxy.Seq) ? dlg.SelectedSeq : dlg.SelectedAnime;
    }
}
