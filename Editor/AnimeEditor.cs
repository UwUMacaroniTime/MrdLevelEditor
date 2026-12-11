using System.Diagnostics;
using System.Numerics;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

/// <summary>
/// Edits the animes of the anime archive: their sequences, layer trees and keyframes, and adds new sequences and
/// animes. Edits show in the level editor at once; File > Save writes a new Anime_EN.dat (for a mod's romfs).
/// </summary>
public sealed class AnimeEditorForm : Form, IAnimeEditContext
{
    readonly AnimeWorkspace ws;
    readonly AssetLibrary assets;
    readonly TextBox filter = new() { Dock = DockStyle.Top, PlaceholderText = "filter animes..." };
    readonly ListBox animeList = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    readonly ListBox seqList = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    readonly AnimeCanvas canvas;
    readonly AnimeTimeline timeline = new() { Dock = DockStyle.Fill };
    readonly PropertyGrid props = new() { Dock = DockStyle.Fill, PropertySort = PropertySort.Categorized, ToolbarVisible = false };
    readonly Label propsTitle = new() { Dock = DockStyle.Top, Height = 22, TextAlign = ContentAlignment.MiddleLeft, Font = new Font(SystemFonts.DefaultFont, FontStyle.Bold) };
    readonly ToolStripStatusLabel status = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    readonly Dictionary<AnimeTool, ToolStripButton> toolButtons = new();
    readonly ToolStripButton playButton = new("Play") { DisplayStyle = ToolStripItemDisplayStyle.Text };
    readonly ToolStripLabel frameLabel = new();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 15 };
    readonly Stopwatch clock = new();
    ToolStripMenuItem miUndo = null!, miRedo = null!;

    AnimeWorkspace.Doc? doc;
    FairyAnime.Seq? seq;
    Anime? preview;
    /// <summary>Every layer of the built anime in node order (the renderer's node indexes).</summary>
    List<FairyAnime.Layer> nodeOrder = new();
    byte[] committed = Array.Empty<byte>();
    float raw;              // time since the sequence started, in frames (the renderer handles loops)
    bool playing, syncingLists;
    readonly Dictionary<AnimeWorkspace.Doc, Snapshots> history = new();
    List<(FairyAnime.Layer Layer, FairyAnime.Key Key)>? clipboard;

    public AnimeEditorForm(AnimeWorkspace ws)
    {
        this.ws = ws;
        assets = ws.Assets;
        canvas = new AnimeCanvas(assets) { Dock = DockStyle.Fill };
        Text = "Anime editor";
        Width = 1500; Height = 950; StartPosition = FormStartPosition.CenterParent;
        KeyPreview = true;
        BuildLayout();
        BuildMenu();        // added last so it docks first, above everything

        filter.TextChanged += (_, _) => FillAnimeList();
        animeList.SelectedIndexChanged += (_, _) => { if (!syncingLists && animeList.SelectedItem is AnimeItem a) OpenAnime(a.Name, null); };
        seqList.SelectedIndexChanged += (_, _) => { if (!syncingLists && seqList.SelectedItem is SeqItem s) ShowSeq(s.Seq, true); };
        props.PropertyValueChanged += (_, e) => Commit($"Edit {e.ChangedItem?.Label}");
        timeline.SelectionChanged += OnTimelineSelection;
        timeline.FrameChanged += f => { SetPlaying(false); raw = f; ShowFrame(); };
        timeline.KeysDragging += RefreshPreview;
        timeline.KeysDragged += moved => { if (moved) Commit("Move keys"); else RefreshPreview(); };
        timeline.SeqDragging += () => { RefreshPreview(); ShowFrame(); };
        timeline.SeqEdited += Commit;
        timeline.MenuRequested += (l, f, at) => BuildTimelineMenu(l, f).Show(timeline, at);
        timeline.LayerDoubleClicked += l => RenameLayer(l);
        timeline.EmptyDoubleClicked += (l, f) => { timeline.SelectedLayer = l; AddKey(l, f); };
        canvas.NodePicked += OnCanvasPick;
        canvas.DragMove += OnCanvasDrag;
        canvas.GizmoBegin += OnGizmoBegin;
        canvas.GizmoDrag += OnGizmoDrag;
        canvas.GizmoEnd += moved => { if (moved) Commit(gizmoWhat); gizmoStart.Clear(); };
        canvas.MeshPointPicked += i => SayMeshPoint(i);
        canvas.MeshPointDrag += OnMeshDrag;
        SetTool(AnimeTool.Move);
        timer.Tick += (_, _) => Tick();
        timer.Start();
        ws.Changed += OnWorkspaceChanged;
        FormClosed += (_, _) => { ws.Changed -= OnWorkspaceChanged; timer.Dispose(); assets.PinTextures(null); };
        FillAnimeList();
        UpdateUndo();
        Say("Pick an anime on the left. Edits show in the level editor at once; File > Save writes the archive.");
    }

    // ------------------------------------------------------------------ layout

    void BuildMenu()
    {
        var ms = new MenuStrip();
        var file = new ToolStripMenuItem("&File");
        file.DropDownItems.Add(new ToolStripMenuItem("&Save archive", null, (_, _) => Save(false), Keys.Control | Keys.S));
        file.DropDownItems.Add(new ToolStripMenuItem("Save archive &as...", null, (_, _) => Save(true), Keys.Control | Keys.Shift | Keys.S));
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add(new ToolStripMenuItem("Show the &game's own archive", null, (_, _) => UseGameArchive()));
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add(new ToolStripMenuItem("&Close", null, (_, _) => Close()));

        var edit = new ToolStripMenuItem("&Edit");
        miUndo = new ToolStripMenuItem("&Undo", null, (_, _) => Undo(), Keys.Control | Keys.Z);
        miRedo = new ToolStripMenuItem("&Redo", null, (_, _) => Redo(), Keys.Control | Keys.Y);
        edit.DropDownItems.AddRange(new ToolStripItem[]
        {
            miUndo, miRedo, new ToolStripSeparator(),
            new ToolStripMenuItem("&Copy keys", null, (_, _) => CopyKeys()) { ShortcutKeyDisplayString = "Ctrl+C" },
            new ToolStripMenuItem("&Paste keys at the playhead", null, (_, _) => PasteKeys()) { ShortcutKeyDisplayString = "Ctrl+V" },
            new ToolStripMenuItem("&Delete keys", null, (_, _) => DeleteKeys()) { ShortcutKeyDisplayString = "Del" },
        });

        var anime = new ToolStripMenuItem("&Anime");
        anime.DropDownItems.AddRange(new ToolStripItem[]
        {
            new ToolStripMenuItem("&New empty anime...", null, (_, _) => NewAnime(false)),
            new ToolStripMenuItem("&Duplicate as a new anime...", null, (_, _) => NewAnime(true)),
            new ToolStripMenuItem("&Rename (added animes)...", null, (_, _) => RenameAnime()),
            new ToolStripSeparator(),
            new ToolStripMenuItem("Remove this added anime", null, (_, _) => RemoveAnime()),
            new ToolStripMenuItem("Re&vert this anime's unsaved edits", null, (_, _) => RevertAnime()),
        });

        var sq = new ToolStripMenuItem("&Sequence");
        sq.DropDownItems.AddRange(new ToolStripItem[]
        {
            new ToolStripMenuItem("&New sequence...", null, (_, _) => NewSeq(false)),
            new ToolStripMenuItem("&Duplicate sequence...", null, (_, _) => NewSeq(true)),
            new ToolStripMenuItem("De&lete sequence", null, (_, _) => DeleteSeq()),
            new ToolStripSeparator(),
            new ToolStripMenuItem("Set length to the &last key", null, (_, _) => FitLength()),
        });

        var layer = new ToolStripMenuItem("&Layer");
        layer.DropDownItems.AddRange(new ToolStripItem[]
        {
            new ToolStripMenuItem("Add layer &after", null, (_, _) => AddLayer(false), Keys.Control | Keys.L),
            new ToolStripMenuItem("Add &child layer", null, (_, _) => AddLayer(true), Keys.Control | Keys.Shift | Keys.L),
            new ToolStripMenuItem("D&uplicate layer", null, (_, _) => DuplicateLayer()),
            new ToolStripMenuItem("&Rename layer...", null, (_, _) => { if (timeline.SelectedLayer is { } l) RenameLayer(l); }) { ShortcutKeyDisplayString = "F2" },
            new ToolStripMenuItem("&Delete layer", null, (_, _) => DeleteLayer()),
            new ToolStripSeparator(),
            new ToolStripMenuItem("Move &up (drawn in front)", null, (_, _) => MoveLayer(-1), Keys.Alt | Keys.Up),
            new ToolStripMenuItem("Move d&own (drawn behind)", null, (_, _) => MoveLayer(1), Keys.Alt | Keys.Down),
            new ToolStripMenuItem("&Indent (child of the layer above)", null, (_, _) => Indent(), Keys.Alt | Keys.Right),
            new ToolStripMenuItem("&Outdent", null, (_, _) => Outdent(), Keys.Alt | Keys.Left),
        });

        var key = new ToolStripMenuItem("&Key");
        key.DropDownItems.AddRange(new ToolStripItem[]
        {
            new ToolStripMenuItem("&Add key at the playhead", null, (_, _) => AddKeyHere()) { ShortcutKeyDisplayString = "K" },
            new ToolStripMenuItem("&Choose picture...", null, (_, _) => ChooseResource()),
            new ToolStripSeparator(),
            new ToolStripMenuItem("Add &mesh grid...", null, (_, _) => AddMesh()),
            new ToolStripMenuItem("&Flatten mesh (points back in place)", null, (_, _) => FlattenMesh()),
            new ToolStripMenuItem("Mesh point co&lour...", null, (_, _) => MeshPointColour()),
            new ToolStripMenuItem("&Remove mesh", null, (_, _) => RemoveMesh()),
        });

        var help = new ToolStripMenuItem("&Help");
        help.DropDownItems.Add(new ToolStripMenuItem("Anime editor", null, (_, _) => MessageBox.Show(this,
            "An anime has numbered sequences (what a stage record's Seq picks). A sequence is a tree of layers; each layer has keys.\n" +
            "A key says, from its frame on, what the layer draws (a region of one of the bank's textures, or another anime) and where:\n" +
            "position, pivot, scale, rotation and colour relative to its parent layer. Values ease towards the layer's next key.\n\n" +
            "Timeline: click the ruler to move the playhead; click keys (Ctrl toggles, drag a box for several), drag them to retime.\n" +
            "Double-click an empty spot to add a key there, double-click a layer name to rename it. Right click for more.\n" +
            "Ctrl+wheel zooms the timeline, Shift+wheel scrolls it.\n" +
            "Between keys the timeline draws the easing curve (dashed: taken from a parent layer; flat: holds). Right-click keys > Easing.\n" +
            "Ruler: drag the markers (loop start/end, pause, stop, skip-end) and the red length handle; markers on the end move with it\n" +
            "    (Alt leaves them). Right-click the ruler to add, change or delete markers, set the length or pick a playback.\n" +
            "Preview: click a sprite to select its layer, drag to move it (changes the layer's key in effect at the playhead).\n" +
            "Right drag pans, wheel zooms. Space plays and pauses, , and . step a frame.\n" +
            "    Clicks pick what is solid under the cursor (as in the level editor): see-through pixels and layers at opacity 0 do not\n" +
            "    count unless nothing solid is there. A selected layer under the cursor stays selected; Ctrl picks the topmost,\n" +
            "    Alt the next one down. A selected layer with an empty key shows a cross at its position.\n" +
            "Tools (as in the level editor): Q select, W move, E rotate (15 deg, Shift 1), R scale (5%, Shift 1%), T mesh.\n" +
            "    The gizmo sits on the selected layer's pivot. Move arms follow the parent layer's axes, rotate and scale the layer's own.\n" +
            "    Move snaps to whole units; hold Shift for fine moves.\n" +
            "Mesh: Key > Add mesh grid gives a key a grid of points (up to 41) that bend its picture. With the mesh tool, drag a point\n" +
            "    to bend the picture; Alt+drag carries the texture with it; Ctrl+drag slides the texture under the point.\n" +
            "    Meshes ease between keys whose grids are the same size, so give every key of the layer one to animate it.\n" +
            "Effects: keys showing a particle effect get a sparkle marker; the Effects button previews their particles. The preview\n" +
            "    follows the effect's data (rates, lifetimes, colour and size curves) but is an approximation of the game's.\n\n" +
            "Several keys can be edited at once in the property grid.\n" +
            "New animes go into anime.fad and can use that bank's textures and animes. Adding an anime moves every texture ID of\n" +
            "the bank up by one; the editor renumbers all of them when saving.\n" +
            "Save writes a whole new Anime_EN.dat. Put it in your mod's romfs/Data/Anime/ (the game's own file is kept unless you choose it).",
            "Anime editor")));

        ms.Items.AddRange(new ToolStripItem[] { file, edit, anime, sq, layer, key, help });
        MainMenuStrip = ms;
        Controls.Add(ms);
    }

    void BuildLayout()
    {
        var seqPanel = new Panel { Dock = DockStyle.Fill };
        var seqButtons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 32, Padding = new Padding(2) };
        seqButtons.Controls.Add(SmallButton("New", () => NewSeq(false)));
        seqButtons.Controls.Add(SmallButton("Duplicate", () => NewSeq(true)));
        seqButtons.Controls.Add(SmallButton("Delete", DeleteSeq));
        seqPanel.Controls.Add(seqList); seqPanel.Controls.Add(seqButtons);
        seqPanel.Controls.Add(new Label { Text = "Sequences", Dock = DockStyle.Top, Height = 18 });

        var animePanel = new Panel { Dock = DockStyle.Fill };
        var animeButtons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 32, Padding = new Padding(2) };
        animeButtons.Controls.Add(SmallButton("New", () => NewAnime(false)));
        animeButtons.Controls.Add(SmallButton("Duplicate", () => NewAnime(true)));
        animePanel.Controls.Add(animeList); animePanel.Controls.Add(animeButtons); animePanel.Controls.Add(filter);
        animePanel.Controls.Add(new Label { Text = "Animes  (* edited, + added)", Dock = DockStyle.Top, Height = 18 });

        var leftSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        leftSplit.Panel1.Controls.Add(animePanel); leftSplit.Panel2.Controls.Add(seqPanel);

        var bar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
        playButton.Click += (_, _) => SetPlaying(!playing);
        bar.Items.Add(playButton);
        bar.Items.Add(new ToolStripButton("|<", null, (_, _) => { SetPlaying(false); raw = 0; ShowFrame(); }) { ToolTipText = "To the start" });
        bar.Items.Add(new ToolStripButton("<", null, (_, _) => Step(-1)) { ToolTipText = "Previous frame (,)" });
        bar.Items.Add(new ToolStripButton(">", null, (_, _) => Step(1)) { ToolTipText = "Next frame (.)" });
        bar.Items.Add(new ToolStripSeparator());
        bar.Items.Add(frameLabel);
        bar.Items.Add(new ToolStripSeparator());
        bar.Items.Add(new ToolStripButton("Fit view", null, (_, _) => canvas.Fit()));
        var fxButton = new ToolStripButton("Effects") { Checked = true, CheckOnClick = true, ToolTipText = "Preview the particles of effect keys (an approximation: the game's own differ in detail)" };
        fxButton.CheckedChanged += (_, _) => canvas.ShowEffects = fxButton.Checked;
        bar.Items.Add(fxButton);
        bar.Items.Add(new ToolStripSeparator());
        foreach (var (t, text, keyName) in new[] { (AnimeTool.Select, "Select", "Q"), (AnimeTool.Move, "Move", "W"), (AnimeTool.Rotate, "Rotate", "E"),
                                                    (AnimeTool.Scale, "Scale", "R"), (AnimeTool.Mesh, "Mesh", "T") })
        {
            var tb = new ToolStripButton(text, null, (_, _) => SetTool(t)) { ToolTipText = $"{text} tool ({keyName})", CheckOnClick = false };
            toolButtons[t] = tb;
            bar.Items.Add(tb);
        }
        bar.Items.Add(new ToolStripSeparator());
        bar.Items.Add(new ToolStripButton("Add key", null, (_, _) => AddKeyHere()) { ToolTipText = "Add a key to the selected layer at the playhead (K)" });
        bar.Items.Add(new ToolStripButton("Picture...", null, (_, _) => ChooseResource()) { ToolTipText = "Choose the texture region (or anime) the selected keys draw" });
        bar.Items.Add(new ToolStripButton("Add layer", null, (_, _) => AddLayer(false)));
        var stage = new Panel { Dock = DockStyle.Fill };
        stage.Controls.Add(canvas); stage.Controls.Add(bar);

        var centre = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        centre.Panel1.Controls.Add(stage); centre.Panel2.Controls.Add(timeline);

        var right = new Panel { Dock = DockStyle.Fill };
        right.Controls.Add(props); right.Controls.Add(propsTitle);

        var main = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel2 };
        main.Panel1.Controls.Add(centre); main.Panel2.Controls.Add(right);
        var outer = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1 };
        outer.Panel1.Controls.Add(leftSplit); outer.Panel2.Controls.Add(main);

        var st = new StatusStrip();
        st.Items.Add(status);
        Controls.Add(outer); Controls.Add(st);
        Load += (_, _) =>
        {
            outer.SplitterDistance = 230;
            main.SplitterDistance = Math.Max(400, main.Width - 360);
            centre.SplitterDistance = Math.Max(200, centre.Height * 55 / 100);
            leftSplit.SplitterDistance = Math.Max(150, leftSplit.Height * 55 / 100);
        };
    }

    static Button SmallButton(string text, Action a)
    {
        var b = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Height = 24, Margin = new Padding(1), Padding = new Padding(4, 0, 4, 0) };
        b.Click += (_, _) => a();
        return b;
    }

    void Say(string s) => status.Text = s;

    // ------------------------------------------------------------------ lists

    sealed record AnimeItem(string Name, string Text) { public override string ToString() => Text; }
    sealed record SeqItem(FairyAnime.Seq Seq, string Text) { public override string ToString() => Text; }

    string AnimeText(string n, Dictionary<string, AnimeWorkspace.Doc>? docs = null)
    {
        AnimeWorkspace.Doc? d = null;
        if (docs != null) docs.TryGetValue(n, out d); else d = ws.Docs.FirstOrDefault(x => x.Name == n);
        string mark = d == null ? "" : d.IsNew ? "+ " : d.Dirty ? "* " : "";
        var desc = assets.Describe(n);
        return $"{mark}{n}" + (desc.Length > 0 ? $"  ({desc})" : "");
    }

    /// <summary>Re-label one anime in the list; false if it is not there.</summary>
    bool UpdateAnimeItem(string name)
    {
        for (int i = 0; i < animeList.Items.Count; i++)
        {
            if (animeList.Items[i] is not AnimeItem a || a.Name != name) continue;
            var text = AnimeText(name);
            if (text != a.Text)
            {
                syncingLists = true;
                bool sel = animeList.SelectedIndex == i;
                animeList.Items[i] = new AnimeItem(name, text);
                if (sel) animeList.SelectedIndex = i;
                syncingLists = false;
            }
            return true;
        }
        return false;
    }

    void FillAnimeList()
    {
        syncingLists = true;
        animeList.BeginUpdate();
        animeList.Items.Clear();
        var q = filter.Text.Trim();
        var docs = ws.Docs.ToDictionary(d => d.Name);
        foreach (var n in ws.Names.OrderBy(n => n, StringComparer.Ordinal))
        {
            var text = AnimeText(n, docs);
            if (q.Length > 0 && !text.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            animeList.Items.Add(new AnimeItem(n, text));
            if (doc != null && n == doc.Name) animeList.SelectedIndex = animeList.Items.Count - 1;
        }
        animeList.EndUpdate();
        syncingLists = false;
    }

    void FillSeqList()
    {
        syncingLists = true;
        seqList.BeginUpdate();
        seqList.Items.Clear();
        if (doc != null)
            foreach (var s in doc.Anime.Seqs.OrderBy(s => s.No))
            {
                seqList.Items.Add(new SeqItem(s, $"seq {s.No}   {(s.Frames > 0 ? $"{s.Frames} f" : "still")}, {s.Layers.Count} layers"));
                if (s == seq) seqList.SelectedIndex = seqList.Items.Count - 1;
            }
        seqList.EndUpdate();
        syncingLists = false;
    }

    // ------------------------------------------------------------------ opening

    /// <summary>Open an anime (and optionally one of its sequences).</summary>
    public void OpenAnime(string name, int? seqNo)
    {
        if (doc?.Name == name && seqNo == null) return;
        try { doc = ws.Open(name); }
        catch (NotSupportedException ex) { Say($"{name}: {ex.Message}"); return; }
        catch (Exception ex) { Say($"{name} cannot be edited: {ex.Message}"); return; }
        committed = doc.Anime.Build();
        if (!history.ContainsKey(doc)) history[doc] = new Snapshots(committed);
        RebuildPreview(committed);
        // all of its textures, in the background: switching sequences is then quick
        var bank = assets.Bank(doc.Bank);
        var texs = doc.Anime.Seqs.SelectMany(q => q.Layers).SelectMany(l => l.Keys).Select(k => k.ResId).Where(id => id >= 0).Distinct()
            .Select(id => assets.ResolveId(bank, (uint)id).Texture).Where(t => t >= 0).Distinct().Select(t => (bank, t)).ToList();
        assets.PinTextures(texs);
        canvas.Preload(texs);
        var s = seqNo is { } n ? doc.Anime.Seqs.FirstOrDefault(q => q.No == n) : null;
        s ??= doc.Anime.Seqs.OrderBy(q => q.No).FirstOrDefault();
        seq = null;
        FillAnimeList();
        ShowSeq(s, true);
        UpdateUndo();
        UpdateTitle();
    }

    void ShowSeq(FairyAnime.Seq? s, bool fit)
    {
        bool changed = s != seq;
        seq = s;
        if (changed) { raw = 0; SetPlaying(false); }
        FillSeqList();
        timeline.SetSeq(s);
        canvas.SelectedNodes.Clear();
        canvas.Show(preview, s?.No ?? -1, raw, fit && changed);
        ShowProperties();
        ShowFrame();
    }

    // ------------------------------------------------------------------ preview

    /// <summary>Re-make the renderable anime from the model (after any change, committed or not).</summary>
    /// <param name="built">the model already built, or already made into an <see cref="Anime"/></param>
    void RebuildPreview(object? built = null)
    {
        if (doc == null) { preview = null; nodeOrder = new(); return; }
        try
        {
            preview = built as Anime ?? new Anime(built as byte[] ?? doc.Anime.Build(), doc.Name, assets.Bank(doc.Bank));
            nodeOrder = doc.Anime.Seqs.OrderBy(s => s.No).SelectMany(s => s.Layers).ToList();
        }
        catch (Exception ex) { Say("Cannot show: " + ex.Message); }
    }

    void RefreshPreview()
    {
        RebuildPreview();
        SyncCanvasSelection();
        canvas.Show(preview, seq?.No ?? -1, raw);
        timeline.Invalidate();
    }

    float CurrentFrame => preview != null && seq != null && preview.Seqs.TryGetValue(seq.No, out var q) ? q.At(raw) : raw;

    void ShowFrame()
    {
        float f = CurrentFrame;
        timeline.Frame = MathF.Floor(f);
        canvas.SetFrame(raw);
        string mode = seq == null ? "" : SeqProxy.Classify(seq) switch
        {
            Playback.Still => "still", Playback.PlayOnce => "plays once", Playback.Loop => "loops", Playback.LoopAfterIntro => "loops after an intro", _ => "custom",
        };
        frameLabel.Text = seq == null ? "" : $"frame {f:0} / {seq.Frames}   ({seq.Frames / 60f:0.00} s, {mode})";
    }

    void SetPlaying(bool on)
    {
        playing = on;
        playButton.Text = on ? "Pause" : "Play";
        clock.Restart();
    }

    void Tick()
    {
        if (!playing || seq == null || !Visible) { clock.Restart(); return; }
        raw += (float)clock.Elapsed.TotalSeconds * 60;
        clock.Restart();
        if (preview != null && preview.Seqs.TryGetValue(seq.No, out var q) && q.Loop == null && raw > Math.Max(q.Length, seq.LastKeyFrame) + 30) raw = 0;
        ShowFrame();
    }

    void Step(int d)
    {
        SetPlaying(false);
        raw = Math.Max(0, MathF.Floor(CurrentFrame) + d);
        ShowFrame();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        bool typing = ActiveControl is TextBoxBase || props.ContainsFocus || filter.Focused;
        if (!typing)
        {
            switch (keyData)
            {
                case Keys.Space: SetPlaying(!playing); return true;
                case Keys.Oemcomma: Step(-1); return true;
                case Keys.OemPeriod: Step(1); return true;
                case Keys.Delete: if (timeline.SelectedKeys.Count > 0) DeleteKeys(); else DeleteLayer(); return true;
                case Keys.F2: if (timeline.SelectedLayer is { } l) RenameLayer(l); return true;
                case Keys.K: AddKeyHere(); return true;
                case Keys.Q: SetTool(AnimeTool.Select); return true;
                case Keys.W: SetTool(AnimeTool.Move); return true;
                case Keys.E: SetTool(AnimeTool.Rotate); return true;
                case Keys.R: SetTool(AnimeTool.Scale); return true;
                case Keys.T: SetTool(AnimeTool.Mesh); return true;
                case Keys.Control | Keys.C: CopyKeys(); return true;
                case Keys.Control | Keys.V: PasteKeys(); return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    void AddKeyHere()
    {
        if (timeline.SelectedLayer is { } l) AddKey(l, (int)CurrentFrame);
        else Say("Select a layer first (click its name in the timeline).");
    }

    // ------------------------------------------------------------------ selection

    void OnTimelineSelection()
    {
        SyncCanvasSelection();
        ShowProperties();
        canvas.Invalidate();
    }

    void SyncCanvasSelection()
    {
        canvas.SelectedNodes.Clear();
        var layers = new HashSet<FairyAnime.Layer>();
        if (timeline.SelectedLayer != null) layers.Add(timeline.SelectedLayer);
        if (seq != null) foreach (var l in seq.Layers) if (l.Keys.Any(timeline.SelectedKeys.Contains)) layers.Add(l);
        foreach (var l in layers) { int i = nodeOrder.IndexOf(l); if (i >= 0) canvas.SelectedNodes.Add(i); }
        var primary = timeline.SelectedLayer ?? seq?.Layers.FirstOrDefault(l => l.Keys.Any(timeline.SelectedKeys.Contains));
        int pn = primary == null ? -1 : nodeOrder.IndexOf(primary);
        if (pn != canvas.PrimaryNode) canvas.SelectedMeshPoint = -1;
        canvas.PrimaryNode = pn;
        timeline.HighlightLayers.Clear();
        timeline.HighlightLayers.UnionWith(layers);
    }

    void OnCanvasPick(int node, bool ctrl)
    {
        if (node < 0 || node >= nodeOrder.Count) { if (!ctrl) { timeline.SelectedKeys.Clear(); timeline.SelectedLayer = null; } }
        else
        {
            var l = nodeOrder[node];
            timeline.SelectedLayer = l;
            if (!ctrl) timeline.SelectedKeys.Clear();
            if (ActiveKey(l) is { } k) timeline.SelectedKeys.Add(k);
            timeline.EnsureLayerVisible(l);
        }
        OnTimelineSelection();
        timeline.Invalidate();
    }

    /// <summary>The key of a layer in effect at the playhead (the first key if it has not started yet).</summary>
    FairyAnime.Key? ActiveKey(FairyAnime.Layer l)
    {
        float f = CurrentFrame;
        return l.Keys.LastOrDefault(k => k.Frame <= f) ?? l.Keys.FirstOrDefault();
    }

    void OnCanvasDrag(Vector2 delta, bool done)
    {
        if (done) { Commit("Move in the preview"); return; }
        if (seq == null) return;
        var layers = canvas.SelectedNodes.Where(n => n < nodeOrder.Count).Select(n => nodeOrder[n]).ToList();
        foreach (var l in layers)
        {
            if (ActiveKey(l) is not { } k) continue;
            // turn the drag into the parent's space: the sprite's matrix is (scale * rotation) * parent
            var d = delta;
            if (canvas.NodeMatrix(nodeOrder.IndexOf(l)) is { } m && k.ResId != -1)
            {
                var own = Matrix3x2.CreateScale(k.ScaleX, k.ScaleY) * Matrix3x2.CreateRotation(k.RotZ);
                var lin = m with { M31 = 0, M32 = 0 };
                if (Matrix3x2.Invert(own, out var iown))
                {
                    var parent = iown * lin;
                    if (Matrix3x2.Invert(parent, out var ip)) d = Vector2.TransformNormal(delta, ip);
                }
            }
            k.PosX += d.X; k.PosY += d.Y;
        }
        RefreshPreview();
        if (layers.Count > 0 && ActiveKey(layers[0]) is { } k0) Say($"Moving the key at frame {k0.Frame} of {layers[0]}: ({k0.PosX:0.#}, {k0.PosY:0.#})");
    }

    // ------------------------------------------------------------------ tools: gizmos and meshes

    void SetTool(AnimeTool t)
    {
        canvas.Tool = t;
        foreach (var (k, b) in toolButtons) b.Checked = k == t;
        if (t == AnimeTool.Mesh && canvas.PrimaryNode >= 0 && canvas.MeshItem(canvas.PrimaryNode) == null)
            Say("This layer's key has no mesh: Key > Add mesh grid... gives it one.");
    }

    /// <summary>Keys being transformed by the gizmo, as they were when the drag started, with their layer's matrices.</summary>
    readonly List<(FairyAnime.Key K, float PosX, float PosY, float ScaleX, float ScaleY, float RotZ, Matrix3x2 M, Matrix3x2 Parent)> gizmoStart = new();
    Matrix3x2 gizmoM, gizmoParent;
    string gizmoWhat = "";

    void OnGizmoBegin()
    {
        gizmoStart.Clear();
        if (seq == null || canvas.NodeFrame(canvas.PrimaryNode) is not { } pf) return;
        (gizmoM, gizmoParent) = pf;
        var nodes = canvas.SelectedNodes.Append(canvas.PrimaryNode).Distinct();
        foreach (var n in nodes)
        {
            if (n < 0 || n >= nodeOrder.Count || ActiveKey(nodeOrder[n]) is not { } k || canvas.NodeFrame(n) is not { } f) continue;
            if (gizmoStart.Any(g => g.K == k)) continue;
            gizmoStart.Add((k, k.PosX, k.PosY, k.ScaleX, k.ScaleY, k.RotZ, f.M, f.Parent));
        }
    }

    static Matrix3x2 Linear(Matrix3x2 m) => m with { M31 = 0, M32 = 0 };
    static float Det(Matrix3x2 m) => m.M11 * m.M22 - m.M12 * m.M21;
    static Vector2 Dir(Vector2 v) => v.LengthSquared() < 1e-12f ? Vector2.UnitX : Vector2.Normalize(v);

    void OnGizmoDrag(GizmoDragInfo g)
    {
        if (gizmoStart.Count == 0) return;
        foreach (var s in gizmoStart) { s.K.PosX = s.PosX; s.K.PosY = s.PosY; s.K.ScaleX = s.ScaleX; s.K.ScaleY = s.ScaleY; s.K.RotZ = s.RotZ; }
        var pivot = Vector2.Transform(Vector2.Zero, gizmoM);
        string text;
        if (g.Mode == GizmoMode.Move)
        {
            var d = g.To - g.From;
            if (g.Part == GizmoPart.X) { var ax = Dir(Vector2.TransformNormal(Vector2.UnitX, gizmoParent)); d = ax * Vector2.Dot(d, ax); }
            if (g.Part == GizmoPart.Y) { var ay = Dir(Vector2.TransformNormal(Vector2.UnitY, gizmoParent)); d = ay * Vector2.Dot(d, ay); }
            foreach (var s in gizmoStart)
            {
                var dl = Matrix3x2.Invert(Linear(s.Parent), out var ip) ? Vector2.TransformNormal(d, ip) : d;
                if (!g.Fine) dl = new Vector2(MathF.Round(dl.X), MathF.Round(dl.Y));
                s.K.PosX = s.PosX + dl.X; s.K.PosY = s.PosY + dl.Y;
            }
            var k0 = gizmoStart[0].K;
            text = $"Position ({k0.PosX:0.##}, {k0.PosY:0.##})";
            gizmoWhat = "Move";
        }
        else if (g.Mode == GizmoMode.Rotate)
        {
            Vector2 a = g.From - pivot, b = g.To - pivot;
            float deg = (MathF.Atan2(b.Y, b.X) - MathF.Atan2(a.Y, a.X)) * 180 / MathF.PI;
            float step = g.Fine ? 1 : 15;
            deg = MathF.Round(MathF.IEEERemainder(deg, 360) / step) * step;
            foreach (var s in gizmoStart)
                s.K.RotZ = s.RotZ + (Det(s.Parent) < 0 ? -deg : deg) * MathF.PI / 180;     // a mirrored parent turns the other way
            text = $"Rotation {gizmoStart[0].K.RotZ * 180 / MathF.PI:0.#} deg ({(deg >= 0 ? "+" : "")}{deg:0.#})";
            gizmoWhat = "Rotate";
        }
        else
        {
            var ax = Dir(Vector2.TransformNormal(Vector2.UnitX, gizmoM));
            var ay = Dir(Vector2.TransformNormal(Vector2.UnitY, gizmoM));
            float Along(Vector2 axis)
            {
                float s0 = Vector2.Dot(g.From - pivot, axis);
                return Math.Abs(s0) < 1e-3f ? 1 : Vector2.Dot(g.To - pivot, axis) / s0;
            }
            float uniform = 1 + (g.ScreenDelta.X - g.ScreenDelta.Y) / 100f;
            float Step(float f)
            {
                float st = g.Fine ? .01f : .05f;
                float v = MathF.Round(f / st) * st;
                return Math.Abs(v) < st / 2 ? (f < 0 ? -st : st) : v;
            }
            float fx = g.Part == GizmoPart.Y ? 1 : Step(g.Part == GizmoPart.X ? Along(ax) : uniform);
            float fy = g.Part == GizmoPart.X ? 1 : Step(g.Part == GizmoPart.Y ? Along(ay) : uniform);
            foreach (var s in gizmoStart) { s.K.ScaleX = s.ScaleX * fx; s.K.ScaleY = s.ScaleY * fy; }
            var k0 = gizmoStart[0].K;
            text = $"Scale {k0.ScaleX:0.###} x {k0.ScaleY:0.###}";
            gizmoWhat = "Scale";
        }
        RefreshPreview();
        Say($"{text}   (key at frame {gizmoStart[0].K.Frame}{(gizmoStart.Count > 1 ? $", and {gizmoStart.Count - 1} more" : "")})");
    }

    FairyAnime.Key? MeshKey() =>
        canvas.PrimaryNode >= 0 && canvas.PrimaryNode < nodeOrder.Count && ActiveKey(nodeOrder[canvas.PrimaryNode]) is { Mesh: not null } k ? k : null;

    void SayMeshPoint(int i)
    {
        if (i < 0 || MeshKey() is not { } k || i >= k.MeshPoints) return;
        var o = k.MeshOffset(i); var uv = k.MeshUv(i); var c = k.MeshColor(i);
        Say($"Mesh point {i}{(i >= (k.MeshCols + 1) * (k.MeshRows + 1) ? " (cell centre)" : "")}: moved ({o.X:0.##}, {o.Y:0.##}), texture moved ({uv.X:0.##}, {uv.Y:0.##}), " +
            $"colour {c.X:0.##} {c.Y:0.##} {c.Z:0.##} {c.W:0.##}   (key at frame {k.Frame})");
    }

    byte[]? meshStart;
    FairyAnime.Key? meshKey;
    Matrix3x2 meshInv;

    void OnMeshDrag(int i, Vector2 from, Vector2 to, Keys mods)
    {
        if (i < 0)
        {
            if (meshStart != null) Commit("Move mesh point");
            meshStart = null; meshKey = null;
            return;
        }
        if (meshStart == null)
        {
            if (MeshKey() is not { } k || canvas.MeshItem(canvas.PrimaryNode) is not { } item || i >= k.MeshPoints) return;
            if (!Matrix3x2.Invert(Linear(item.M), out meshInv)) return;
            meshKey = k; meshStart = (byte[])k.Mesh!.Clone();
        }
        var key = meshKey!;
        meshStart.CopyTo(key.Mesh!, 0);
        var dl = Vector2.TransformNormal(to - from, meshInv);
        if ((mods & Keys.Shift) == 0) dl = new Vector2(MathF.Round(dl.X), MathF.Round(dl.Y));
        // the texture offset is in texture space: a flipped picture runs the other way
        var duv = new Vector2(key.FlipX ? -dl.X : dl.X, key.FlipY ? -dl.Y : dl.Y);
        bool carry = (mods & Keys.Alt) != 0, slide = (mods & Keys.Control) != 0;
        if (!slide) key.SetMeshOffset(i, key.MeshOffset(i) + dl);
        if (carry || slide) key.SetMeshUv(i, key.MeshUv(i) + duv);
        RefreshPreview();
        SayMeshPoint(i);
    }

    /// <summary>Keys a mesh command applies to: the selected keys, else the key in effect on the selected layer.</summary>
    List<FairyAnime.Key> MeshTargets()
    {
        if (timeline.SelectedKeys.Count > 0) return timeline.SelectedKeys.ToList();
        return timeline.SelectedLayer is { } l && ActiveKey(l) is { } k ? new() { k } : new();
    }

    void AddMesh()
    {
        var keys = MeshTargets();
        if (keys.Count == 0) { Say("Select keys (or a layer) first."); return; }
        var text = Ask("Mesh grid as columns x rows. A grid has (columns+1)(rows+1) corner points and one centre per cell,\n" +
                       $"{FairyAnime.Key.MaxMeshPoints} points at most: 1x1, 2x1, 2x2, 3x2, 3x3, 4x4 ...", "Add mesh grid", "2x2");
        if (text == null) return;
        var parts = text.ToLowerInvariant().Split('x', '*', ' ', ',').Where(p => p.Length > 0).ToArray();
        if (parts.Length != 2 || !int.TryParse(parts[0], out int cols) || !int.TryParse(parts[1], out int rows) || FairyAnime.Key.MeshPointCount(cols, rows) == 0)
        {
            Say($"\"{text}\" is not a grid of at most {FairyAnime.Key.MaxMeshPoints} points (try 2x2 or 3x3)."); return;
        }
        if (keys.Any(k => k.Mesh != null) && MessageBox.Show(this, "Some of these keys already have a mesh. Replace it?", "Add mesh grid",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        foreach (var k in keys) k.Mesh = FairyAnime.Key.NewMesh(cols, rows);
        Commit($"Add {cols}x{rows} mesh");
        SetTool(AnimeTool.Mesh);
        if (keys.Any(k => k.ResId == -1)) Say("A key with no picture has nothing for its mesh to bend: choose a picture for it.");
    }

    void FlattenMesh()
    {
        var keys = MeshTargets().Where(k => k.Mesh != null).ToList();
        if (keys.Count == 0) { Say("None of the selected keys has a mesh."); return; }
        foreach (var k in keys)
            for (int i = 0; i < FairyAnime.Key.MaxMeshPoints; i++) { k.SetMeshOffset(i, Vector2.Zero); k.SetMeshUv(i, Vector2.Zero); }
        Commit("Flatten mesh");
    }

    void RemoveMesh()
    {
        var keys = MeshTargets().Where(k => k.Mesh != null).ToList();
        if (keys.Count == 0) { Say("None of the selected keys has a mesh."); return; }
        foreach (var k in keys) k.Mesh = null;
        canvas.SelectedMeshPoint = -1;
        Commit("Remove mesh");
    }

    void MeshPointColour()
    {
        int i = canvas.SelectedMeshPoint;
        if (MeshKey() is not { } k || i < 0 || i >= k.MeshPoints) { Say("Pick a mesh point with the mesh tool (T) first."); return; }
        var c = k.MeshColor(i);
        using var dlg = new ColorDialog { FullOpen = true, Color = Color.FromArgb((int)Math.Clamp(c.X * 255, 0, 255), (int)Math.Clamp(c.Y * 255, 0, 255), (int)Math.Clamp(c.Z * 255, 0, 255)) };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        k.SetMeshColor(i, new Vector4(dlg.Color.R / 255f, dlg.Color.G / 255f, dlg.Color.B / 255f, c.W));
        Commit("Mesh point colour");
    }

    void ShowProperties()
    {
        if (seq == null || doc == null) { props.SelectedObject = null; propsTitle.Text = ""; return; }
        if (timeline.SelectedKeys.Count > 0)
        {
            var keys = timeline.SelectedKeys.ToList();
            props.SelectedObjects = keys.Select(k => (object)new KeyProxy(k, this)).ToArray();
            propsTitle.Text = keys.Count == 1 ? $"Key at frame {keys[0].Frame} of {LayerLabel(LayerOf(keys[0]))}" : $"{keys.Count} keys";
        }
        else if (timeline.SelectedLayer is { } l)
        {
            props.SelectedObject = new LayerProxy(l);
            propsTitle.Text = $"Layer: {LayerLabel(l)}";
        }
        else
        {
            props.SelectedObject = new SeqProxy(seq, doc.Anime);
            propsTitle.Text = $"{doc.Name} seq {seq.No}";
        }
    }

    FairyAnime.Layer? LayerOf(FairyAnime.Key k) => seq?.Layers.FirstOrDefault(l => l.Keys.Contains(k));

    /// <summary>As the timeline shows it: most game layers have no name, so they go by their number.</summary>
    string LayerLabel(FairyAnime.Layer? l) => l == null ? "?" : l.Name.Length > 0 ? l.Name : $"layer {seq?.Layers.IndexOf(l)}";

    // ------------------------------------------------------------------ IAnimeEditContext

    AssetLibrary IAnimeEditContext.Assets => assets;
    Fad IAnimeEditContext.Bank => assets.Bank(doc?.Bank ?? AnimeWorkspace.NewAnimeBank);

    public string Describe(int resId)
    {
        if (resId == -1) return "(nothing)";
        var bank = assets.Bank(doc?.Bank ?? AnimeWorkspace.NewAnimeBank);
        var (tex, other) = assets.ResolveId(bank, (uint)resId);
        if (tex >= 0)
        {
            var e = bank.Textures[tex];
            return resId - bank.IdBase == tex ? $"texture {tex}: {e.Name}" : $"group {resId} -> texture {tex}: {e.Name}";
        }
        if (other != null) return other.Type == 2 ? $"anime {other.Name}" : $"{other} (entry {resId})";
        return $"unknown ({resId})";
    }

    // ------------------------------------------------------------------ committing and undo

    /// <summary>
    /// The model was changed directly: check it still builds, record an undo step, and show it everywhere.
    /// If it does not build, the change is undone.
    /// </summary>
    void Commit(string what)
    {
        if (doc == null) return;
        byte[] after;
        try { after = doc.Anime.Build(); }
        catch (Exception ex)
        {
            if (smokeErrors != null) smokeErrors.Add($"{what} refused: {ex.Message}");
            else MessageBox.Show(this, ex.Message, what, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            Restore(committed);
            return;
        }
        object shown = after;
        if (!after.AsSpan().SequenceEqual(committed))
        {
            history[doc].Push(what, after);
            committed = after;
            shown = ws.Touch(doc, after);
            Say(what);
        }
        AfterChange(shown);
    }

    /// <param name="built">the model as built, or made into an <see cref="Anime"/></param>
    void AfterChange(object? built = null)
    {
        RebuildPreview(built);
        FillSeqList();
        timeline.Rebuild();
        SyncCanvasSelection();
        canvas.Show(preview, seq?.No ?? -1, raw);
        ShowProperties();
        ShowFrame();
        UpdateUndo();
        UpdateTitle();
    }

    void Undo()
    {
        if (doc == null || !history.TryGetValue(doc, out var h) || h.Undo() is not { } state) return;
        Restore(state.Bytes);
        Say($"Undid {state.Name}");
    }

    void Redo()
    {
        if (doc == null || !history.TryGetValue(doc, out var h) || h.Redo() is not { } state) return;
        Restore(state.Bytes);
        Say($"Redid {state.Name}");
    }

    /// <summary>Put the document back to a saved state, keeping the selection where it can.</summary>
    void Restore(byte[] bytes)
    {
        if (doc == null) return;
        int? seqNo = seq?.No;
        int layerIdx = seq != null && timeline.SelectedLayer != null ? seq.Layers.IndexOf(timeline.SelectedLayer) : -1;
        var keyPaths = seq == null ? new() : timeline.SelectedKeys.Select(k => { var l = LayerOf(k); return l == null ? (-1, -1) : (seq.Layers.IndexOf(l), l.Keys.IndexOf(k)); }).ToList();
        doc.Anime = FairyAnime.Parse(bytes);
        committed = bytes;
        var shown = ws.Touch(doc, bytes);
        seq = seqNo is { } n ? doc.Anime.Seqs.FirstOrDefault(q => q.No == n) : null;
        seq ??= doc.Anime.Seqs.OrderBy(q => q.No).FirstOrDefault();
        timeline.SetSeq(seq);
        timeline.SelectedKeys.Clear();
        if (seq != null)
        {
            timeline.SelectedLayer = layerIdx >= 0 && layerIdx < seq.Layers.Count ? seq.Layers[layerIdx] : null;
            foreach (var (li, ki) in keyPaths)
                if (li >= 0 && li < seq.Layers.Count && ki >= 0 && ki < seq.Layers[li].Keys.Count) timeline.SelectedKeys.Add(seq.Layers[li].Keys[ki]);
        }
        AfterChange(shown);
    }

    void UpdateUndo()
    {
        var h = doc != null && history.TryGetValue(doc, out var x) ? x : null;
        miUndo.Enabled = h?.UndoName != null; miUndo.Text = h?.UndoName is { } u ? $"&Undo {u}" : "&Undo";
        miRedo.Enabled = h?.RedoName != null; miRedo.Text = h?.RedoName is { } r ? $"&Redo {r}" : "&Redo";
    }

    void UpdateTitle()
    {
        Text = $"Anime editor - {(doc == null ? "" : doc.Name + (doc.Dirty ? " *" : ""))}   [{Path.GetFileName(assets.ArchivePath)} in {Path.GetDirectoryName(assets.ArchivePath)}]"
            + (ws.Dirty ? $"   {ws.DirtyDocs.Count()} unsaved" : "");
    }

    void OnWorkspaceChanged(string name)
    {
        if (name == "") { history.Clear(); doc = null; seq = null; preview = null; timeline.SetSeq(null); canvas.Show(null, -1, 0); ShowProperties(); FillSeqList(); }
        // an edit only changes one line's mark: refilling a list of hundreds on every edit is slow
        if (name == "" || !ws.Exists(name) || !UpdateAnimeItem(name)) FillAnimeList();
        UpdateTitle();
    }

    // ------------------------------------------------------------------ anime commands

    static string? Ask(string prompt, string title, string value) =>
        Microsoft.VisualBasic.Interaction.InputBox(prompt, title, value) is { Length: > 0 } s ? s.Trim() : null;

    void NewAnime(bool copy)
    {
        if (copy && doc == null) { Say("Open the anime to copy first."); return; }
        string suggestion = copy ? NextFreeName(doc!.Name) : "zz0001";
        var name = Ask(copy ? $"Name of the copy of {doc!.Name} (up to 8 characters; stage records use it as Anime):" : "Name of the new anime (up to 8 characters):",
            copy ? "Duplicate anime" : "New anime", suggestion);
        if (name == null) return;
        try
        {
            var d = copy ? ws.AddCopy(doc!.Name, name) : ws.AddEmpty(name);
            filter.Text = "";
            OpenAnime(d.Name, copy ? seq?.No : null);
            Say($"Added {d.Name}. Save the archive to keep it.");
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "New anime", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    string NextFreeName(string from)
    {
        string stem = from.Length >= 8 ? from[..7] : from;
        for (char c = 'a'; c <= 'z'; c++) if (!ws.Exists(stem + c)) return stem + c;
        return stem;
    }

    void RenameAnime()
    {
        if (doc is not { IsNew: true }) { Say("Only animes added here can be renamed: stages refer to the game's by name."); return; }
        var name = Ask("New name:", "Rename anime", doc.Name);
        if (name == null || name == doc.Name) return;
        try { ws.Rename(doc, name); FillAnimeList(); UpdateTitle(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Rename", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    void RemoveAnime()
    {
        if (doc is not { IsNew: true }) { Say("Only animes added here can be removed."); return; }
        if (MessageBox.Show(this, $"Remove {doc.Name}? This cannot be undone.", "Remove anime", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        var d = doc;
        history.Remove(d);
        doc = null; seq = null;
        ws.Remove(d);
        ShowSeq(null, false);
        FillAnimeList();
    }

    void RevertAnime()
    {
        if (doc == null) return;
        if (doc.IsNew) { RemoveAnime(); return; }
        if (!doc.Dirty) { Say("Nothing to revert."); return; }
        if (MessageBox.Show(this, $"Drop every unsaved edit of {doc.Name}?", "Revert", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        var name = doc.Name; int? no = seq?.No;
        history.Remove(doc);
        ws.Revert(doc);
        doc = null;
        OpenAnime(name, no);
    }

    // ------------------------------------------------------------------ sequence commands

    void NewSeq(bool copy)
    {
        if (doc == null) return;
        if (copy && seq == null) return;
        int next = doc.Anime.Seqs.Count == 0 ? 0 : doc.Anime.Seqs.Max(s => s.No) + 1;
        var text = Ask(copy ? $"Number of the copy of seq {seq!.No}:" : "Number of the new sequence:", copy ? "Duplicate sequence" : "New sequence", next.ToString());
        if (text == null) return;
        if (!int.TryParse(text, out int no) || no is < 0 or > ushort.MaxValue) { Say("A sequence number is 0 to 65535."); return; }
        if (doc.Anime.Seqs.Any(s => s.No == no)) { Say($"seq {no} already exists."); return; }
        FairyAnime.Seq s;
        if (copy) s = FairyAnime.CloneSeq(seq!, no);
        else
        {
            s = new FairyAnime.Seq { No = no, Frames = 0, RqLayers = 1 };
            s.Attrs.Add(new FairyAnime.Attr { Frame = 0, Type = 8 });
            var l = new FairyAnime.Layer { Name = "root" };
            s.Roots.Add(l); s.Layers.Add(l);
        }
        doc.Anime.Seqs.Add(s);
        seq = s;
        timeline.SetSeq(s);
        Commit(copy ? "Duplicate sequence" : "New sequence");
        canvas.Fit();
    }

    void DeleteSeq()
    {
        if (doc == null || seq == null) return;
        if (doc.Anime.Seqs.Count == 1) { Say("An anime keeps at least one sequence."); return; }
        if (!doc.IsNew && MessageBox.Show(this, $"Delete seq {seq.No}? Stages or scripts that use it will show nothing.", "Delete sequence",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        doc.Anime.Seqs.Remove(seq);
        seq = doc.Anime.Seqs.OrderBy(s => s.No).First();
        timeline.SetSeq(seq);
        Commit("Delete sequence");
    }

    void FitLength()
    {
        if (seq == null) return;
        int last = seq.LastKeyFrame;
        var p = new SeqProxy(seq, doc!.Anime);
        var mode = SeqProxy.Classify(seq);
        seq.Frames = last;
        if (mode is Playback.PlayOnce or Playback.Loop) p.Playback = mode;
        else if (mode == Playback.LoopAfterIntro) p.LoopEnd = last;
        Commit("Set length");
    }

    // ------------------------------------------------------------------ layer commands

    void AddLayer(bool child)
    {
        if (seq == null) return;
        var sel = timeline.SelectedLayer;
        var l = new FairyAnime.Layer { Name = UniqueLayerName("layer") };
        if (child && sel != null) { l.Parent = sel; sel.Children.Add(l); }
        else if (sel != null)
        {
            var sibs = seq.SiblingsOf(sel);
            l.Parent = sel.Parent;
            sibs.Insert(sibs.IndexOf(sel) + 1, l);
        }
        else seq.Roots.Add(l);
        seq.Layers.Add(l);
        GrowRq();
        timeline.SelectedLayer = l;
        timeline.SelectedKeys.Clear();
        Commit(child ? "Add child layer" : "Add layer");
    }

    string UniqueLayerName(string stem)
    {
        var used = seq?.Layers.Select(l => l.Name).ToHashSet() ?? new();
        for (int i = 1; ; i++) { var n = $"{stem}{i}"; if (n.Length <= 8 && !used.Contains(n)) return n; if (i > 999) return stem; }
    }

    /// <summary>The seq's draw-request count should not fall below its layer count.</summary>
    void GrowRq() { if (seq != null && seq.RqLayers < seq.Layers.Count) seq.RqLayers = seq.Layers.Count; }

    void DuplicateLayer()
    {
        if (seq == null || timeline.SelectedLayer is not { } sel) return;
        var copies = new List<FairyAnime.Layer>();
        FairyAnime.Layer Copy(FairyAnime.Layer src, FairyAnime.Layer? parent)
        {
            var c = new FairyAnime.Layer { Name = src.Name, Parent = parent };
            copies.Add(c);
            c.Keys.AddRange(src.Keys.Select(k => k.Clone()));
            foreach (var ch in src.Children) c.Children.Add(Copy(ch, c));
            return c;
        }
        var top = Copy(sel, sel.Parent);
        var sibs = seq.SiblingsOf(sel);
        sibs.Insert(sibs.IndexOf(sel) + 1, top);
        seq.Layers.AddRange(copies);
        GrowRq();
        timeline.SelectedLayer = top;
        timeline.SelectedKeys.Clear();
        Commit("Duplicate layer");
    }

    void DeleteLayer()
    {
        if (seq == null || timeline.SelectedLayer is not { } sel) return;
        if (seq.Layers.Count == 1) { Say("A sequence keeps at least one layer."); return; }
        var gone = new HashSet<FairyAnime.Layer> { sel };
        foreach (var l in seq.Layers) if (sel.IsAncestorOf(l)) gone.Add(l);
        seq.SiblingsOf(sel).Remove(sel);
        seq.Layers.RemoveAll(gone.Contains);
        timeline.SelectedLayer = null;
        timeline.SelectedKeys.Clear();
        Commit(gone.Count > 1 ? $"Delete layer and {gone.Count - 1} below it" : "Delete layer");
    }

    void RenameLayer(FairyAnime.Layer l)
    {
        var name = Microsoft.VisualBasic.Interaction.InputBox("Layer name (up to 8 characters):", "Rename layer", l.Name);
        if (name.Length == 0 || name == l.Name) return;
        if (System.Text.Encoding.Latin1.GetByteCount(name) > 8) { Say("A layer name is at most 8 characters."); return; }
        l.Name = name;
        Commit("Rename layer");
    }

    void MoveLayer(int d)
    {
        if (seq == null || timeline.SelectedLayer is not { } l) return;
        var sibs = seq.SiblingsOf(l);
        int i = sibs.IndexOf(l), j = i + d;
        if (j < 0 || j >= sibs.Count) return;
        sibs.RemoveAt(i); sibs.Insert(j, l);
        Commit(d < 0 ? "Move layer up" : "Move layer down");
    }

    void Indent()
    {
        if (seq == null || timeline.SelectedLayer is not { } l) return;
        var sibs = seq.SiblingsOf(l);
        int i = sibs.IndexOf(l);
        if (i <= 0) { Say("The layer above (at the same level) becomes the parent: there is none."); return; }
        var parent = sibs[i - 1];
        sibs.RemoveAt(i);
        parent.Children.Add(l); l.Parent = parent;
        Commit("Indent layer");
    }

    void Outdent()
    {
        if (seq == null || timeline.SelectedLayer is not { Parent: { } p } l) return;
        p.Children.Remove(l);
        var outer = seq.SiblingsOf(p);
        outer.Insert(outer.IndexOf(p) + 1, l);
        l.Parent = p.Parent;
        Commit("Outdent layer");
    }

    // ------------------------------------------------------------------ key commands

    void AddKey(FairyAnime.Layer l, int frame)
    {
        if (l.Keys.FirstOrDefault(k => k.Frame == frame) is { } existing)
        {
            timeline.SelectedKeys.Clear(); timeline.SelectedKeys.Add(existing);
            OnTimelineSelection(); timeline.Invalidate();
            return;
        }
        // a copy of the pose in effect there, so adding a key changes nothing until it is edited
        var from = l.Keys.LastOrDefault(k => k.Frame <= frame) ?? l.Keys.FirstOrDefault();
        var key = from?.Clone() ?? FairyAnime.Key.Blank();
        key.Frame = (uint)frame;
        key.Callback = null;
        l.Keys.Add(key);
        l.Keys.Sort((a, b) => a.Frame.CompareTo(b.Frame));
        timeline.SelectedLayer = l;
        timeline.SelectedKeys.Clear(); timeline.SelectedKeys.Add(key);
        if (seq != null && frame > seq.Frames && SeqProxy.Classify(seq) != Playback.Still) Say($"Frame {frame} is past the sequence's length ({seq.Frames}); see Sequence > Set length to the last key.");
        Commit("Add key");
    }

    void DeleteKeys()
    {
        if (seq == null || timeline.SelectedKeys.Count == 0) return;
        int n = 0;
        foreach (var l in seq.Layers) n += l.Keys.RemoveAll(timeline.SelectedKeys.Contains);
        timeline.SelectedKeys.Clear();
        Commit(n == 1 ? "Delete key" : $"Delete {n} keys");
    }

    void CopyKeys()
    {
        if (seq == null || timeline.SelectedKeys.Count == 0) return;
        clipboard = seq.Layers.SelectMany(l => l.Keys.Where(timeline.SelectedKeys.Contains).Select(k => (l, k.Clone()))).ToList();
        Say($"Copied {clipboard.Count} key(s).");
    }

    /// <summary>Paste at the playhead, keeping the keys' spacing: into their own layers if they are in this sequence, else the selected layer.</summary>
    void PasteKeys()
    {
        if (seq == null || clipboard is not { Count: > 0 } clip) return;
        uint first = clip.Min(c => c.Key.Frame);
        int at = (int)CurrentFrame;
        var fallback = timeline.SelectedLayer;
        if (fallback == null && clip.Any(c => !seq.Layers.Contains(c.Layer))) { Say("Select a layer to paste into."); return; }
        var added = new List<FairyAnime.Key>();
        foreach (var (layer, key) in clip)
        {
            var target = seq.Layers.Contains(layer) ? layer : fallback!;
            var k = key.Clone();
            k.Frame = (uint)(at + key.Frame - first);
            target.Keys.RemoveAll(x => x.Frame == k.Frame);
            target.Keys.Add(k);
            target.Keys.Sort((a, b) => a.Frame.CompareTo(b.Frame));
            added.Add(k);
        }
        timeline.SelectedKeys.Clear();
        timeline.SelectedKeys.UnionWith(added);
        Commit($"Paste {added.Count} key(s)");
    }

    void ChooseResource()
    {
        if (timeline.SelectedKeys.Count == 0) { Say("Select one or more keys first."); return; }
        var keys = timeline.SelectedKeys.ToList();
        var k0 = keys[0];
        using var dlg = new TexturePicker(this, k0.ResId, new RectangleF(k0.U, k0.V, k0.W, k0.H));
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        foreach (var k in keys)
        {
            k.ResId = dlg.ResId;
            if (dlg.PickedRegion is { } r)
            {
                k.U = r.X; k.V = r.Y; k.W = r.Width; k.H = r.Height;
                if (dlg.CentrePivot) { k.CenterX = r.Width / 2; k.CenterY = r.Height / 2; }
            }
        }
        Commit("Choose picture");
    }

    ContextMenuStrip? menu;
    /// <summary>Easing of the selected keys (how each eases towards the next), with the curve beside each choice.</summary>
    ToolStripMenuItem EasingMenu()
    {
        var keys = timeline.SelectedKeys.ToList();
        var m = new ToolStripMenuItem("Easing") { Enabled = keys.Count > 0 };
        if (keys.Count == 0) return m;
        int? same = keys.Select(k => (int)k.Lerp).Distinct().Count() == 1 ? keys[0].Lerp : null;
        int strength = keys[0].LerpLevel;
        foreach (Easing e in Enum.GetValues<Easing>())
        {
            string text = e switch
            {
                Easing.AsParent => "As parent (none at the top level)", Easing.Hold => "Hold (jump at the next key)",
                Easing.EaseOut => "Ease out (fast, then slow)", Easing.EaseIn => "Ease in (slow, then fast)",
                Easing.ExpOut => "Exponential out", Easing.ExpIn => "Exponential in", _ => e.ToString(),
            };
            var it = new ToolStripMenuItem(text, EaseIcon((int)e, strength), (_, _) =>
            {
                foreach (var k in keys) k.Lerp = (byte)e;
                Commit($"Easing: {e}");
            }) { Checked = same == (int)e };
            m.DropDownItems.Add(it);
        }
        m.DropDownItems.Add(new ToolStripSeparator());
        m.DropDownItems.Add($"Strength ({(keys.Select(k => k.LerpLevel).Distinct().Count() == 1 ? strength.ToString() : "mixed")})...", null, (_, _) =>
        {
            var t = Ask("Ease strength for ease in/out and exponential easing. Ease in/out: power 1 + strength/10 (10 = quadratic, 20 = cubic).\n" +
                        "Exponential: the base of the curve (0 = straight).", "Ease strength", strength.ToString());
            if (t == null) return;
            if (!ushort.TryParse(t, out var v)) { Say($"\"{t}\" is not 0 to 65535."); return; }
            foreach (var k in keys) k.LerpLevel = v;
            Commit($"Ease strength {v}");
        });
        return m;
    }

    static Bitmap? EaseIcon(int ease, int strength)
    {
        if (ease < 2) return null;
        var b = new Bitmap(16, 16);
        using var g = Graphics.FromImage(b);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var pts = Enumerable.Range(0, 13).Select(i => { float t = i / 12f; return new PointF(1 + t * 14, 15 - Math.Clamp(Anime.Ease(ease, strength, t), 0, 1) * 14); }).ToArray();
        using var pen = new Pen(Color.SteelBlue, 1.5f);
        g.DrawLines(pen, pts);
        return b;
    }

    ContextMenuStrip BuildTimelineMenu(FairyAnime.Layer? l, int frame)
    {
        menu?.Dispose();
        menu = new ContextMenuStrip();
        bool keys = timeline.SelectedKeys.Count > 0;
        if (l != null) menu.Items.Add($"Add key at frame {frame}", null, (_, _) => AddKey(l, frame));
        menu.Items.Add("Choose picture...", null, (_, _) => ChooseResource()).Enabled = keys;
        menu.Items.Add("Copy keys", null, (_, _) => CopyKeys()).Enabled = keys;
        menu.Items.Add($"Paste keys at frame {(int)CurrentFrame}", null, (_, _) => PasteKeys()).Enabled = clipboard is { Count: > 0 };
        menu.Items.Add("Delete keys", null, (_, _) => DeleteKeys()).Enabled = keys;
        menu.Items.Add(EasingMenu());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Add layer after", null, (_, _) => AddLayer(false));
        menu.Items.Add("Add child layer", null, (_, _) => AddLayer(true)).Enabled = l != null;
        menu.Items.Add("Duplicate layer", null, (_, _) => DuplicateLayer()).Enabled = l != null;
        menu.Items.Add("Rename layer...", null, (_, _) => { if (l != null) RenameLayer(l); }).Enabled = l != null;
        menu.Items.Add("Delete layer", null, (_, _) => DeleteLayer()).Enabled = l != null;
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Move up", null, (_, _) => MoveLayer(-1)).Enabled = l != null;
        menu.Items.Add("Move down", null, (_, _) => MoveLayer(1)).Enabled = l != null;
        menu.Items.Add("Indent", null, (_, _) => Indent()).Enabled = l != null;
        menu.Items.Add("Outdent", null, (_, _) => Outdent()).Enabled = l?.Parent != null;
        return menu;
    }

    // ------------------------------------------------------------------ saving

    /// <summary>Write the archive. True if it was saved (or there was nothing to save).</summary>
    public bool Save(bool saveAs)
    {
        if (!ws.Dirty) { Say("Nothing to save."); return true; }
        string path = assets.ArchivePath;
        bool isGame = string.Equals(Path.GetFullPath(path), Path.GetFullPath(GamePaths.AnimeDat), StringComparison.OrdinalIgnoreCase);
        if (saveAs || isGame)
        {
            using var dlg = new SaveFileDialog
            {
                Title = "Save the anime archive (a mod's romfs/Data/Anime/Anime_EN.dat)",
                Filter = "Anime archive (Anime_EN.dat)|*.dat|All files|*.*", FileName = "Anime_EN.dat",
                InitialDirectory = Path.GetDirectoryName(path), OverwritePrompt = true,
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return false;
            path = dlg.FileName;
            if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(GamePaths.AnimeDat), StringComparison.OrdinalIgnoreCase)
                && MessageBox.Show(this, "This replaces the game's own anime archive in game_data\\romfs. Keep a copy of it first if you have none.\n\nReplace it?",
                    "Save", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return false;
        }
        var list = string.Join(", ", ws.DirtyDocs.Select(d => (d.IsNew ? "+" : "") + d.Name));
        string? openName = doc?.Name; int? openSeq = seq?.No;
        UseWaitCursor = true;
        try
        {
            Say("Saving...");
            Application.DoEvents();
            ws.Save(path, new Progress<string>(s => { Say(s); }));
            Say($"Saved {list} to {path}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Save failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        finally { UseWaitCursor = false; }
        if (openName != null) OpenAnime(openName, openSeq);
        UpdateTitle();
        return true;
    }

    void UseGameArchive()
    {
        if (ws.Dirty && MessageBox.Show(this, "Drop every unsaved anime edit and show the game's own archive?", "Anime archive", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        foreach (var d in ws.Docs.ToList()) { if (d.IsNew) ws.Remove(d); else ws.Revert(d); }
        assets.Reload(GamePaths.AnimeDat);
        GamePaths.ActiveAnimeDat = GamePaths.AnimeDat;
        history.Clear();
        doc = null;
        OnWorkspaceChanged("");
        ws.NotifyReloaded();
        Say("Showing the game's own archive.");
    }

    // ------------------------------------------------------------------ for screenshots / tests

    internal void SelectFirstKeyOf(string layerName)
    {
        var l = seq?.Layers.FirstOrDefault(l => l.Name == layerName && l.Keys.Count > 0);
        if (l == null && int.TryParse(layerName, out int li) && seq != null && li >= 0 && li < seq.Layers.Count && seq.Layers[li].Keys.Count > 0) l = seq.Layers[li];
        if (l == null) return;
        timeline.SelectedLayer = l;
        timeline.SelectedKeys.Clear(); timeline.SelectedKeys.Add(l.Keys[0]);
        OnTimelineSelection();
        timeline.Invalidate();
    }

    internal void SetTime(float f) { raw = f; ShowFrame(); }
    internal void SetToolForShot(AnimeTool t) { SetTool(t); if (t == AnimeTool.Mesh) canvas.SelectedMeshPoint = 0; }

    /// <summary>
    /// For --anime-editor-smoke: run the layer and key commands on the open sequence, then undo and redo them all.
    /// Returns what went wrong (empty = nothing).
    /// </summary>
    /// <summary>For --anime-editor-profile: time the editor's common operations on an anime (milliseconds).</summary>
    internal List<string> Profile(string name)
    {
        var o = new List<string>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        double T(string what, Action a)
        {
            sw.Restart(); a(); Application.DoEvents(); canvas.Refresh(); timeline.Refresh();
            double ms = sw.Elapsed.TotalMilliseconds;
            o.Add($"{what,-40} {ms,8:0.0} ms");
            return ms;
        }
        doc = null; seq = null;
        T("  Unsupported", () => ws.Unsupported(name));
        AnimeWorkspace.Doc? d0 = null;
        T("  ws.Open", () => d0 = ws.Open(name));
        T("  snapshot", () => new Snapshots(d0!.Anime.Build()));
        T("  FillAnimeList", FillAnimeList);
        T("open anime", () => OpenAnime(name, null));
        void Settle(bool all) { for (int i = 0; i < 6000 && (canvas.Waiting > 0 || (all && canvas.Preloading)); i++) { Thread.Sleep(5); Application.DoEvents(); canvas.Refresh(); } }
        T("  until the first view has its textures", () => Settle(false));
        T("  until all textures are loaded", () => Settle(true));
        o.Add($"  texture memory {assets.TextureBytes >> 20} MB");
        if (doc == null) { o.Add("not opened"); return o; }
        o.Add($"  {doc.Anime.Seqs.Count} seqs, {doc.Anime.Seqs.Sum(q => q.Layers.Count)} layers, {doc.Anime.Seqs.Sum(q => q.Layers.Sum(l => l.Keys.Count))} keys, {committed.Length / 1024} KB");
        var big = doc.Anime.Seqs.OrderByDescending(q => q.Layers.Count).First();
        o.Add($"  biggest seq {big.No}: {big.Layers.Count} layers");
        sw.Restart(); var bytes = doc.Anime.Build(); o.Add($"{"  Build",-40} {sw.Elapsed.TotalMilliseconds,8:0.0} ms");
        sw.Restart(); FairyAnime.Parse(bytes); o.Add($"{"  Parse",-40} {sw.Elapsed.TotalMilliseconds,8:0.0} ms");
        sw.Restart(); var an = new Anime(bytes, doc.Name, assets.Bank(doc.Bank)); o.Add($"{"  new Anime (renderer)",-40} {sw.Elapsed.TotalMilliseconds,8:0.0} ms");
        sw.Restart(); assets.Evaluate(an, big.No, 10); o.Add($"{"  Evaluate one frame",-40} {sw.Elapsed.TotalMilliseconds,8:0.0} ms");
        foreach (var q in doc.Anime.Seqs.OrderBy(q => q.No).Take(6)) T($"show seq {q.No} ({q.Layers.Count} layers)", () => ShowSeq(q, true));
        T($"show seq {big.No} ({big.Layers.Count} layers)", () => ShowSeq(big, true));
        T("frame step", () => Step(1));
        T("frame step", () => Step(1));
        T("select a layer", () => SelectFirstKeyOf("0"));
        var l = seq!.Layers.First(x => x.Keys.Count > 0);
        T("add key (commit)", () => AddKey(l, (int)l.Keys[^1].Frame + 3));
        {
            l.Keys[^1].PosX += 1;
            byte[] after = null!; object shown = null!;
            T("  commit: Build", () => after = doc.Anime.Build());
            T("  commit: snapshot", () => history[doc].Push("x", after));
            committed = after;
            T("  commit: ws.Touch", () => shown = ws.Touch(doc, after));
            T("  commit: RebuildPreview", () => RebuildPreview(shown));
            T("  commit: FillSeqList", FillSeqList);
            T("  commit: timeline.Rebuild", timeline.Rebuild);
            T("  commit: SyncCanvasSelection", SyncCanvasSelection);
            T("  commit: canvas.Show", () => canvas.Show(preview, seq?.No ?? -1, raw));
            T("  commit: ShowProperties", ShowProperties);
            T("  commit: ShowFrame+UpdateUndo+Title", () => { ShowFrame(); UpdateUndo(); UpdateTitle(); });
        }
        {
            int g0 = GC.CollectionCount(2), g1 = GC.CollectionCount(1);
            sw.Restart();
            for (int i = 0; i < 10; i++) { l.Keys[^1].PosX += 1; Commit("x"); Application.DoEvents(); canvas.Refresh(); }
            o.Add($"{"10 small edits, each committed",-40} {sw.Elapsed.TotalMilliseconds / 10,8:0.0} ms each, {GC.CollectionCount(2) - g0} gen2 / {GC.CollectionCount(1) - g1} gen1 GCs");
            g0 = GC.CollectionCount(2);
            sw.Restart();
            for (int i = 0; i < 10; i++) { l.Keys[^1].PosX += 1; RefreshPreview(); Application.DoEvents(); canvas.Refresh(); }
            o.Add($"{"10 drag steps",-40} {sw.Elapsed.TotalMilliseconds / 10,8:0.0} ms each, {GC.CollectionCount(2) - g0} gen2 GCs");
        }
        T("refresh preview (one drag step)", RefreshPreview);
        T("undo", Undo);
        T("redo", Redo);
        T("timeline repaint", () => timeline.Invalidate());
        T("canvas repaint (new frame)", () => { raw += 1; ShowFrame(); });
        return o;
    }

    List<string>? smokeErrors;
    internal static string? SmokeLog;
    internal List<string> Smoke()
    {
        var bad = smokeErrors = new List<string>();
        if (doc == null || seq == null) { bad.Add("nothing open"); smokeErrors = null; return bad; }
        var start = doc.Anime.Build();
        var l0 = seq.Layers.FirstOrDefault(l => l.Keys.Count > 0) ?? seq.Layers[0];
        void Sel(FairyAnime.Layer? l) { timeline.SelectedLayer = l; timeline.SelectedKeys.Clear(); }
        int steps = 0;
        void Step(string what, Action a)
        {
            var before = committed;
            if (SmokeLog != null) File.AppendAllText(SmokeLog, "  " + what + "\n");
            try { a(); } catch (Exception ex) { bad.Add($"{what}: {ex.GetType().Name} {ex.Message}"); return; }
            if (!committed.AsSpan().SequenceEqual(before)) steps++;
            try { FairyAnime.Parse(committed).Build(); } catch (Exception ex) { bad.Add($"{what}: result does not rebuild: {ex.Message}"); }
        }
        if (l0.Keys.Count == 0) { Step("first key", () => AddKey(l0, 0)); Step("second key", () => AddKey(l0, 5)); }
        Step("add layer", () => { Sel(l0); AddLayer(false); });
        var added = timeline.SelectedLayer!;
        Step("add key", () => AddKey(added, 3));
        Step("add second key", () => AddKey(added, 9));
        Step("add child layer", () => { Sel(added); AddLayer(true); });
        var child = timeline.SelectedLayer!;
        Step("key on child", () => AddKey(child, 0));
        Step("outdent", () => { Sel(child); Outdent(); });
        Step("indent", () => { Sel(child); Indent(); });
        Step("move up", () => { Sel(added); MoveLayer(-1); });
        Step("move down", () => { Sel(added); MoveLayer(1); });
        Step("duplicate layer", () => { Sel(added); DuplicateLayer(); });
        Step("copy and paste keys", () =>
        {
            Sel(l0); timeline.SelectedKeys.UnionWith(l0.Keys.Take(2));
            CopyKeys(); raw = 40; PasteKeys();
        });
        Step("delete keys", () => { Sel(l0); timeline.SelectedKeys.Add(l0.Keys[^1]); DeleteKeys(); });
        Step("set length", FitLength);
        Step("delete layer", () => { Sel(added); DeleteLayer(); });
        // gizmos and meshes, on a layer that draws a picture at the playhead
        canvas.Refresh();
        var bankF = assets.Bank(doc.Bank);
        var pic = seq.Layers.FirstOrDefault(l => ActiveKey(l) is { ResId: not -1 } ak && assets.ResolveId(bankF, (uint)ak.ResId).Texture >= 0
                                                 && ak.W > 0 && ak.H > 0 && canvas.NodeFrame(nodeOrder.IndexOf(l)) != null);
        if (pic != null)
        {
            var onKey = ActiveKey(pic)!.Frame;
            void Prep() { raw = onKey; ShowFrame(); Sel(pic); SyncCanvasSelection(); canvas.Refresh(); }
            Prep();
            if (canvas.NodeFrame(canvas.PrimaryNode) is not { } f) bad.Add("gizmo: the layer has no frame");
            else
            {
                var k = ActiveKey(pic)!;
                var p0 = Vector2.Transform(Vector2.Zero, f.M);
                float x0 = k.PosX, r0 = k.RotZ, sx0 = k.ScaleX;
                Step("gizmo move", () =>
                {
                    OnGizmoBegin();
                    var screen = Vector2.TransformNormal(new Vector2(30, 0), f.Parent);    // 30 units along the parent's x
                    OnGizmoDrag(new GizmoDragInfo(GizmoMode.Move, GizmoPart.X, p0, p0 + screen, Vector2.Zero, false));
                    Commit("Move"); gizmoStart.Clear();
                });
                if (Math.Abs(k.PosX - x0 - 30) > 0.01f) bad.Add($"gizmo move: x went {x0} -> {k.PosX}, wanted +30");
                Prep();
                f = canvas.NodeFrame(canvas.PrimaryNode)!.Value;
                p0 = Vector2.Transform(Vector2.Zero, f.M);
                Step("gizmo rotate", () =>
                {
                    OnGizmoBegin();
                    OnGizmoDrag(new GizmoDragInfo(GizmoMode.Rotate, GizmoPart.Ring, p0 + new Vector2(50, 0), p0 + new Vector2(0, 50), Vector2.Zero, false));
                    Commit("Rotate"); gizmoStart.Clear();
                });
                if (Math.Abs(Math.Abs(k.RotZ - r0) - MathF.PI / 2) > 0.001f) bad.Add($"gizmo rotate: {r0} -> {k.RotZ}, wanted a quarter turn");
                Prep();
                f = canvas.NodeFrame(canvas.PrimaryNode)!.Value;
                Step("gizmo scale", () =>
                {
                    OnGizmoBegin();
                    var ax = Dir(Vector2.TransformNormal(Vector2.UnitX, f.M));
                    var pv = Vector2.Transform(Vector2.Zero, f.M);
                    OnGizmoDrag(new GizmoDragInfo(GizmoMode.Scale, GizmoPart.X, pv + ax * 40, pv + ax * 80, Vector2.Zero, false));
                    Commit("Scale"); gizmoStart.Clear();
                });
                if (Math.Abs(k.ScaleX - sx0 * 2) > 0.01f * Math.Max(1, Math.Abs(sx0))) bad.Add($"gizmo scale: {sx0} -> {k.ScaleX}, wanted double");
                // picking: solid pixels pick the layer, transparent ones do not, nor does anything at opacity 0
                {
                    Prep();
                    int pn = canvas.PrimaryNode;
                    if (canvas.FindPoint(pn, c => c >= canvas.PickAlpha) is { } solidPt)
                    {
                        if (!canvas.HitsAt(solidPt).Solid.Contains(pn)) bad.Add($"pick: a solid pixel at {solidPt} does not pick the layer");
                        var kp = ActiveKey(pic)!;
                        var oldColors = Enumerable.Range(0, 4).Select(kp.Color).ToArray();
                        var oldMesh = kp.Mesh?.ToArray();
                        // a mesh sprite takes its colour from its points, not the key's corners
                        Step("opacity 0", () =>
                        {
                            new KeyProxy(kp, this).Opacity = 0;
                            if (kp.Mesh != null) for (int mi = 0; mi < kp.MeshPoints; mi++) kp.SetMeshColor(mi, kp.MeshColor(mi) with { W = 0 });
                            Commit("Opacity 0");
                        });
                        Prep();
                        var hz = canvas.HitsAt(solidPt);
                        if (hz.Solid.Contains(pn) || hz.Faint.Contains(pn)) bad.Add("pick: a layer at opacity 0 is still picked");
                        Step("opacity back", () => { for (int ci = 0; ci < 4; ci++) kp.SetColor(ci, oldColors[ci]); kp.Mesh = oldMesh; Commit("Opacity back"); });
                        Prep();
                    }
                    else
                    {
                        int best = 0, tried = 0; canvas.FindPoint(pn, c => { tried++; best = Math.Max(best, c); return false; });
                        var ak = ActiveKey(pic)!;
                        bad.Add($"pick: no solid pixel found on the layer (best {best} of {tried} points, canvas {canvas.Width}x{canvas.Height}, items {canvas.MeshItem(pn) != null}, alpha {string.Join(",", Enumerable.Range(0, 4).Select(i => ak.Color(i).W))}, blend {ak.Blend}, {pic.Name}/{seq.Layers.IndexOf(pic)} tex loaded {canvas.Waiting})");
                    }
                    if (canvas.FindPoint(pn, c => c == 0) is { } clearPt)
                    {
                        var hc = canvas.HitsAt(clearPt);
                        if (hc.Solid.Contains(pn) || hc.Faint.Contains(pn)) bad.Add($"pick: a transparent pixel at {clearPt} picks the layer");
                    }
                }
                Step("add mesh", () => { k.Mesh = FairyAnime.Key.NewMesh(2, 2); Commit("Add mesh"); });
                Prep();
                string Dbg() => $"[layer {seq.Layers.IndexOf(pic)}, keys at {string.Join(",", pic.Keys.Select(x => x.Frame + (x.Mesh != null ? "m" : "")))}, edited key {k.Frame}, playhead {CurrentFrame}]";
                if (canvas.MeshItem(canvas.PrimaryNode) is not { } mi) bad.Add("mesh: not drawn as a mesh " + Dbg());
                else
                {
                    var from = Vector2.Transform(mi.MeshPoints![4], mi.M);
                    var want = new Vector2(10, -6);
                    var to = from + Vector2.TransformNormal(want, mi.M);
                    Step("drag mesh point", () => { OnMeshDrag(4, from, to, Keys.None); OnMeshDrag(-1, default, default, Keys.None); });
                    var got = k.MeshOffset(4);
                    if (Vector2.Distance(got, want) > 0.6f) bad.Add($"mesh drag: point moved {got}, wanted {want}");
                    Prep();
                    var moved = Vector2.Transform(canvas.MeshItem(canvas.PrimaryNode)!.MeshPoints![4], canvas.MeshItem(canvas.PrimaryNode)!.M);
                    if (Vector2.Distance(moved, to) > 1f) bad.Add($"mesh drag: drawn at {moved}, wanted {to} " + Dbg());
                    Step("slide texture", () => { OnMeshDrag(2, from, from + Vector2.TransformNormal(new Vector2(3, 0), mi.M), Keys.Control); OnMeshDrag(-1, default, default, Keys.None); });
                    if (Math.Abs(Math.Abs(k.MeshUv(2).X) - 3) > 0.6f || k.MeshOffset(2) != Vector2.Zero) bad.Add($"mesh slide: uv {k.MeshUv(2)}, offset {k.MeshOffset(2)}");
                }
                Step("flatten mesh", () => { Sel(pic); FlattenMesh(); });
                Step("remove mesh", () => { Sel(pic); RemoveMesh(); });
                if (k.Mesh != null) bad.Add("mesh not removed");
            }
        }
        // the ruler: the length handle (markers on the end go along), dragging a marker, adding and removing one
        {
            timeline.Refresh();
            int len0 = seq.Frames;
            var riders = seq.Attrs.Where(a => a.Frame == len0).ToList();
            Step("drag length", () => timeline.TestDrag(timeline.RulerPoint(len0, false), timeline.RulerPoint(len0 + 10, false)));
            if (seq.Frames != len0 + 10) bad.Add($"length drag: {len0} -> {seq.Frames}, wanted {len0 + 10}");
            if (riders.Any(a => a.Frame != len0 + 10)) bad.Add("length drag: the markers on the end stayed behind");
            Step("add pause marker", () => timeline.TestHeaderMenu(3, null).Items.OfType<ToolStripMenuItem>().First(i => i.Text.StartsWith("Add pause")).PerformClick());
            var pause = seq.Attrs.FirstOrDefault(a => a.Type == 4 && a.Frame == 3);
            if (pause == null) bad.Add("add pause: no pause marker at frame 3");
            else
            {
                Step("drag marker", () => timeline.TestDrag(timeline.RulerPoint(3, true), timeline.RulerPoint(7, true)));
                if (pause.Frame != 7) bad.Add($"marker drag: pause at {pause.Frame}, wanted 7");
                if (!seq.Attrs.Select(a => a.Frame).SequenceEqual(seq.Attrs.Select(a => a.Frame).Order())) bad.Add("markers out of frame order");
                Step("delete marker", () => timeline.TestHeaderMenu(7, pause).Items[0].PerformClick());
                if (seq.Attrs.Contains(pause)) bad.Add("delete marker: still there");
            }
            Step("playback loop", () => timeline.TestHeaderMenu(0, null).Items.OfType<ToolStripMenuItem>().First(i => i.Text == "Playback").DropDownItems
                .OfType<ToolStripMenuItem>().First(i => i.Text == "Loop").PerformClick());
            if (SeqProxy.Classify(seq) != Playback.Loop) bad.Add($"playback: {SeqProxy.Classify(seq)}, wanted Loop");
        }
        // easing from the key menu, and what the timeline shows for it
        {
            var el = seq.Layers.FirstOrDefault(l => l.Keys.Count >= 2);
            if (el != null)
            {
                Step("easing menu", () =>
                {
                    Sel(el); timeline.SelectedKeys.Add(el.Keys[0]);
                    EasingMenu().DropDownItems.OfType<ToolStripMenuItem>().First(i => i.Text.StartsWith("Ease in")).PerformClick();
                });
                if (el.Keys[0].Lerp != (byte)Easing.EaseIn) bad.Add($"easing menu: lerp {el.Keys[0].Lerp}, wanted {(byte)Easing.EaseIn}");
                if (AnimeTimeline.EffectiveEase(el, el.Keys[0]) != ((int)Easing.EaseIn, false)) bad.Add("easing: the timeline does not see the key's own easing");
                var kid = el.Children.FirstOrDefault(c => c.Keys.Any(k => k.Lerp == 0 && k.Frame >= el.Keys[0].Frame && k.Frame < el.Keys[1].Frame));
                if (kid != null)
                {
                    var kk = kid.Keys.First(k => k.Lerp == 0 && k.Frame >= el.Keys[0].Frame && k.Frame < el.Keys[1].Frame);
                    if (AnimeTimeline.EffectiveEase(kid, kk) != ((int)Easing.EaseIn, true)) bad.Add($"easing: a child key does not inherit its parent's ({AnimeTimeline.EffectiveEase(kid, kk)})");
                }
            }
        }
        // an empty key's layer: a cross when selected, and the cross picks it
        if (canvas.EmptyNodesShown.FirstOrDefault(n => n >= 0 && n < nodeOrder.Count && nodeOrder[n].Keys.Count > 0, -1) is var en && en >= 0)
        {
            var el2 = nodeOrder[en];
            if (seq.Layers.Contains(el2))
            {
                Sel(el2); SyncCanvasSelection(); canvas.Refresh();
                if (canvas.ScreenOrigin(en) is { } o && o.X >= 0 && o.Y >= 0 && o.X < canvas.Width && o.Y < canvas.Height && !canvas.HitsAt(o).Solid.Contains(en))
                    bad.Add($"pick: the cross of the selected empty layer {en} does not pick it");
            }
        }
        // effects: every effect marker of the frame shown is a layer of this anime
        foreach (var mk in canvas.Markers)
            if (mk.Node < 0 || mk.Node >= nodeOrder.Count) bad.Add($"marker for node {mk.Node} that is not a layer");
        Step("duplicate sequence", () =>
        {
            int no = doc.Anime.Seqs.Max(q => q.No) + 1;
            var c = FairyAnime.CloneSeq(seq, no); doc.Anime.Seqs.Add(c); seq = c; timeline.SetSeq(c); Commit("Duplicate sequence");
        });
        Step("delete sequence", () => { doc.Anime.Seqs.Remove(seq); seq = doc.Anime.Seqs.OrderBy(q => q.No).First(); timeline.SetSeq(seq); Commit("Delete sequence"); });
        var end = committed;
        for (int i = 0; i < steps; i++) Undo();
        if (!committed.AsSpan().SequenceEqual(start)) bad.Add($"undoing all {steps} steps does not give the original back ({start.Length / 1024} KB anime, {history[doc].Count} snapshots kept)");
        for (int i = 0; i < steps; i++) Redo();
        if (!committed.AsSpan().SequenceEqual(end)) bad.Add("redoing them all does not give the edited anime back");
        if (steps < 15) bad.Add($"only {steps} steps changed anything");
        smokeErrors = null;
        return bad;
    }

    /// <summary>
    /// Undo history of one anime: whole snapshots, oldest dropped past a memory budget. Large ones are compressed
    /// in the background (a big anime is mostly mesh data that an edit leaves alone, and compresses well).
    /// </summary>
    sealed class Snapshots
    {
        const long Budget = 192L << 20;
        const int CompressFrom = 1 << 20;

        sealed class State
        {
            public string Name = "";
            public byte[] Data = Array.Empty<byte>();
            public int Length = -1;     // >= 0: Data is compressed, this is the size unpacked

            public byte[] Bytes()
            {
                byte[] d; int n;
                lock (this) { d = Data; n = Length; }
                if (n < 0) return d;
                var b = new byte[n];
                using var z = new System.IO.Compression.ZLibStream(new MemoryStream(d), System.IO.Compression.CompressionMode.Decompress);
                z.ReadExactly(b);
                return b;
            }

            public long Stored { get { lock (this) return Data.Length; } }
        }

        readonly List<State> states = new();
        int at;

        public Snapshots(byte[] initial) { states.Add(Store("", initial)); }

        static State Store(string name, byte[] b)
        {
            var s = new State { Name = name, Data = b };
            if (b.Length >= CompressFrom)
                Task.Run(() =>
                {
                    using var ms = new MemoryStream(b.Length / 4);
                    using (var z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.Fastest, true)) z.Write(b);
                    var packed = ms.ToArray();
                    lock (s) { s.Data = packed; s.Length = b.Length; }
                });
            return s;
        }

        public void Push(string name, byte[] state)
        {
            states.RemoveRange(at + 1, states.Count - at - 1);
            states.Add(Store(name, state));
            at = states.Count - 1;
            while (states.Count > 2 && states.Sum(s => s.Stored) > Budget) { states.RemoveAt(0); at--; }
        }

        public int Count => states.Count;
        public string? UndoName => at > 0 ? states[at].Name : null;
        public string? RedoName => at + 1 < states.Count ? states[at + 1].Name : null;
        public (string Name, byte[] Bytes)? Undo() { if (at == 0) return null; var n = states[at].Name; at--; return (n, states[at].Bytes()); }
        public (string Name, byte[] Bytes)? Redo() { if (at + 1 >= states.Count) return null; at++; return (states[at].Name, states[at].Bytes()); }
    }
}
