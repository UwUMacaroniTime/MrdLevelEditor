using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

public sealed class MainForm : Form
{
    readonly AssetLibrary assets;
    readonly SpriteCache sprites;
    readonly MapView map = new() { Dock = DockStyle.Fill };
    readonly PropertyGrid props = new() { Dock = DockStyle.Fill, PropertySort = PropertySort.Categorized, ToolbarVisible = false };
    readonly ScriptEditor scripts = new() { Dock = DockStyle.Fill };
    readonly ListView list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, VirtualMode = true };
    readonly TextBox filter = new() { Dock = DockStyle.Top, PlaceholderText = "filter (id, anime, script)..." };
    readonly ToolStripStatusLabel stCursor = new(), stSel = new(), stMode = new() { ForeColor = Color.DarkOrange }, stLoad = new() { Spring = true, TextAlign = ContentAlignment.MiddleRight };
    readonly PrefabLibrary prefabs = new(AppContext.BaseDirectory);
    readonly PrefabPanel prefabPanel;
    readonly LayerPanel layers;
    Companion meta = new();
    readonly ToolStripStatusLabel stLayer = new(), stMsg = new();
    readonly TabControl leftTabs = new() { Dock = DockStyle.Fill };
    readonly Dictionary<GizmoMode, ToolStripButton> modeButtons = new();
    readonly UndoStack undo = new();
    readonly System.Windows.Forms.Timer refreshTimer = new() { Interval = 150 };
    StageFile? stage;
    List<StageRecord?> listItems = new();                       // null = group header row
    /// <summary>Header rows of the object list. Key: hit kind (int), a group, or "" for ungrouped.</summary>
    sealed record Header(object Key, string Text, int Depth, ObjectGroup? Group, int HitKind = -1);
    readonly Dictionary<int, Header> headers = new();
    readonly HashSet<object> collapsed = new();
    readonly ComboBox groupBy = new() { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
    const string ParallaxText = "PARALLAX";
    bool syncing, spriteDirty, bestCompression;
    ToolStripMenuItem miUndo = null!, miRedo = null!, miParallax = null!;

    public MainForm(AssetLibrary assets)
    {
        this.assets = assets;
        EditorContext.Assets = assets;
        sprites = new SpriteCache(assets);
        map.Sprites = sprites;
        EditorContext.Sprites = sprites;
        // deferred so the picker (and its props.Refresh) runs after the PropertyGrid has finished its own edit call
        EditorContext.BrowseAnime = () => BeginInvoke(ChangeAnime);
        prefabPanel = new PrefabPanel(prefabs, sprites) { Dock = DockStyle.Fill };
        layers = new LayerPanel(map) { Dock = DockStyle.Bottom };
        Text = "Mad Rat Dead Level Editor";
        Width = 1600; Height = 950;
        KeyPreview = true;

        BuildMenu();
        BuildLayout();

        sprites.SpriteReady += () => spriteDirty = true;
        refreshTimer.Tick += (_, _) =>
        {
            if (spriteDirty) { spriteDirty = false; map.Invalidate(); }
            stLoad.Text = sprites.Pending > 0 ? $"loading sprites... {sprites.Pending} queued" : "";
        };
        refreshTimer.Start();

        map.SelectionChanged += OnMapSelection;
        map.MoveCommitted += OnMoveCommitted;
        map.EditCommitted += (edits, what) => PushEdits(what, edits);
        map.PrefabDropped += (name, at) => { if (prefabs.Find(name) is { } p) PlacePrefab(p, at); };
        map.MenuRequested += at => BuildMapMenu().Show(map, at);
        map.Message += Say;
        layers.Changed += () => { SyncCompanion(); map.LayersChanged(); ShowLayer(); };
        layers.ActiveChanged += () => { SyncCompanion(); ShowLayer(); };
        prefabPanel.Place += p => PlacePrefab(p, map.SnapWorld(map.ViewCenterWorld));
        if (prefabs.Warning != null) Shown += (_, _) => MessageBox.Show(this, prefabs.Warning, "Prefabs");
        map.CursorWorld += p => stCursor.Text = $"x {p.X:0}  y {p.Y:0}   zoom {map.Zoom:0.###}   {map.LastSpriteMs:0} ms";
        scripts.EditCallback = EditRecord;
        scripts.FindRecord = map.ById;
        scripts.GoTo = id => { if (map.ById(id) is { } r) SelectAndFrame(new[] { r }); };
        scripts.PickRecord = done =>
        {
            map.ShowRuntime = true;         // created objects are usually runtime-only, and must be visible to be clicked
            stMode.Text = "PICK AN OBJECT (Esc cancels)";
            map.BeginPick(r => { stMode.Text = map.Parallax ? ParallaxText : ""; done(r); });
        };
        if (ScriptDefs.Current.Warning is { } defWarning) Shown += (_, _) => MessageBox.Show(this, defWarning, "Script definitions");
        undo.Changed += () =>
        {
            miUndo.Enabled = undo.CanUndo; miUndo.Text = undo.CanUndo ? $"&Undo {undo.UndoName}" : "&Undo";
            miRedo.Enabled = undo.CanRedo; miRedo.Text = undo.CanRedo ? $"&Redo {undo.RedoName}" : "&Redo";
            UpdateTitle();
        };
        FormClosing += (_, e) =>
        {
            if (!ConfirmDiscard() || !ConfirmAnimeDiscard()) e.Cancel = true;
            else if (!noQuietSave) SaveQuietly();
        };
    }

    // ------------------------------------------------------------------ layout

    void BuildMenu()
    {
        var ms = new MenuStrip();
        var file = new ToolStripMenuItem("&File");
        file.DropDownItems.Add(new ToolStripMenuItem("&Open stage...", null, (_, _) => OpenStage(), Keys.Control | Keys.O));
        file.DropDownItems.Add(new ToolStripMenuItem("&Save", null, (_, _) => Save(false), Keys.Control | Keys.S));
        file.DropDownItems.Add(new ToolStripMenuItem("Save &as...", null, (_, _) => Save(true), Keys.Control | Keys.Shift | Keys.S));
        file.DropDownItems.Add(new ToolStripSeparator());
        var best = new ToolStripMenuItem("&Best compression (slower saves)") { CheckOnClick = true, Checked = bestCompression,
            ToolTipText = "Level 2: about the same size as the game's own files, but ~20 s to save a large stage. Off = level 1: fast, ~2.5x larger." };
        best.CheckedChanged += (_, _) => bestCompression = best.Checked;
        file.DropDownItems.Add(best);
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add(new ToolStripMenuItem("E&xit", null, (_, _) => Close()));

        var edit = new ToolStripMenuItem("&Edit");
        miUndo = new ToolStripMenuItem("&Undo", null, (_, _) => { undo.Undo(); AfterStructuralChange(); }, Keys.Control | Keys.Z) { Enabled = false };
        miRedo = new ToolStripMenuItem("&Redo", null, (_, _) => { undo.Redo(); AfterStructuralChange(); }, Keys.Control | Keys.Y) { Enabled = false };
        edit.DropDownItems.AddRange(new ToolStripItem[]
        {
            miUndo, miRedo, new ToolStripSeparator(),
            new ToolStripMenuItem("&New object at view centre", null, (_, _) => NewObject(), Keys.Control | Keys.N),
            new ToolStripMenuItem("&Place new object from anime...", null, (_, _) => PlaceFromPicker(), Keys.Control | Keys.Shift | Keys.N),
            new ToolStripMenuItem("Change anime / s&eq of selection...", null, (_, _) => ChangeAnime(), Keys.Control | Keys.E),
            new ToolStripMenuItem("Cu&t", null, (_, _) => CutSelection()) { ShortcutKeyDisplayString = "Ctrl+X" },
            new ToolStripMenuItem("&Copy", null, (_, _) => CopySelection()) { ShortcutKeyDisplayString = "Ctrl+C" },
            new ToolStripMenuItem("Paste", null, (_, _) => Paste(map.SnapWorld(map.ViewCenterWorld))) { ShortcutKeyDisplayString = "Ctrl+V" },
            new ToolStripMenuItem("Save selection as prefa&b...", null, (_, _) => SavePrefab()),
            new ToolStripMenuItem("&Duplicate selection", null, (_, _) => Duplicate(), Keys.Control | Keys.D),
            new ToolStripSeparator(),
            new ToolStripMenuItem("&Group", null, (_, _) => GroupSelection(), Keys.Control | Keys.G),
            new ToolStripMenuItem("&Ungroup", null, (_, _) => UngroupSelection(), Keys.Control | Keys.Shift | Keys.G),
            new ToolStripMenuItem("Remove from group", null, (_, _) => RemoveFromGroup()),
            new ToolStripMenuItem("Rena&me...", null, (_, _) => RenameSelection()) { ShortcutKeyDisplayString = "F2" },
            new ToolStripMenuItem("Move selection to active la&yer", null, (_, _) => MoveToActiveLayer()),
            new ToolStripSeparator(),
            new ToolStripMenuItem("De&lete selection", null, (_, _) => DeleteSelection()) { ShortcutKeyDisplayString = "Del" },
            new ToolStripSeparator(),
            new ToolStripMenuItem("&Find by ID...", null, (_, _) => FindById(), Keys.Control | Keys.F),
            new ToolStripMenuItem("Select &all visible", null, (_, _) => { map.Selection.Clear(); if (stage != null) foreach (var r in stage.Records.Where(map.Editable)) map.Selection.Add(r); OnMapSelection(); map.Invalidate(); }, Keys.Control | Keys.A),
        });

        var view = new ToolStripMenuItem("&View");
        view.DropDownItems.Add(new ToolStripMenuItem("Frame &all", null, (_, _) => map.FrameAll()) { ShortcutKeyDisplayString = "Home" });
        view.DropDownItems.Add(new ToolStripMenuItem("Frame &selection", null, (_, _) => map.FrameSelection()) { ShortcutKeyDisplayString = "F" });
        view.DropDownItems.Add(new ToolStripSeparator());
        view.DropDownItems.Add(Toggle("Sprites", () => map.ShowSprites, v => map.ShowSprites = v));
        view.DropDownItems.Add(Toggle("Tiles (kind 6)", () => map.ShowTiles, v => map.ShowTiles = v));
        view.DropDownItems.Add(Toggle("Actors (kind 1)", () => map.ShowActors, v => map.ShowActors = v));
        view.DropDownItems.Add(Toggle("Collision / trigger areas", () => map.ShowAreas, v => map.ShowAreas = v));
        view.DropDownItems.Add(Toggle("Runtime-only objects (spawn on load = off)", () => map.ShowRuntime, v => map.ShowRuntime = v));
        miParallax = Toggle("&Parallax preview", () => map.Parallax, v => { map.Parallax = v; stMode.Text = v ? ParallaxText : ""; });
        miParallax.ShortcutKeyDisplayString = "P";
        view.DropDownItems.Add(miParallax);
        view.DropDownItems.Add(new ToolStripMenuItem("&Game zoom", null, (_, _) => map.GameZoom()) { ShortcutKeyDisplayString = "G" });
        view.DropDownItems.Add(Toggle("Script references", () => map.ShowScriptRefs, v => map.ShowScriptRefs = v));
        view.DropDownItems.Add(Toggle("Script gizmos", () => map.ShowScriptGizmos, v => map.ShowScriptGizmos = v));
        view.DropDownItems.Add(Toggle("ID and name labels", () => map.ShowLabels, v => map.ShowLabels = v));
        var hitKinds = new ToolStripMenuItem("Hit kinds");
        for (int k = 0; k < StageRecord.HitKindNames.Length; k++)
        {
            int ki = k;
            hitKinds.DropDownItems.Add(Toggle(StageRecord.HitKindNames[k], () => map.HitKindVisible[ki], v => map.HitKindVisible[ki] = v));
        }
        view.DropDownItems.Add(hitKinds);
        var pick = new ToolStripMenuItem("Pick opacity") { ToolTipText = "How opaque a sprite must be under the cursor to be clicked ahead of what is below it." };
        foreach (var pc in new[] { 10, 25, 50, 75, 95 })
        {
            int a = pc * 255 / 100;
            var it = new ToolStripMenuItem($"{pc}%") { Checked = a == map.PickAlpha };
            it.Click += (_, _) => { map.PickAlpha = a; foreach (ToolStripMenuItem x in pick.DropDownItems) x.Checked = x == it; };
            pick.DropDownItems.Add(it);
        }
        view.DropDownItems.Add(pick);
        var snap = new ToolStripMenuItem("Snap");
        foreach (var s in new[] { 1, 8, 16, 32, 64, 128, 256 })
        {
            int sv = s;
            var it = new ToolStripMenuItem(sv == 1 ? "Off" : $"{sv} units") { Checked = sv == map.Snap };
            it.Click += (_, _) => { map.Snap = sv; foreach (ToolStripMenuItem x in snap.DropDownItems) x.Checked = x == it; };
            snap.DropDownItems.Add(it);
        }
        view.DropDownItems.Add(snap);

        var help = new ToolStripMenuItem("&Help");
        help.DropDownItems.Add(new ToolStripMenuItem("Controls", null, (_, _) => MessageBox.Show(
            "Left click: select (Ctrl toggles, Alt cycles through overlapping objects)\n" +
            "    What is already selected is checked first, so it stays selected even if it is covered\n" +
            "    Faint sprites (shadows, glows) are passed over for solid ones: View > Pick opacity\n" +
            "Left drag: move selection (snapped; hold Shift for 1-unit moves) or rubber-band select\n" +
            "Right / middle drag: pan     Wheel: zoom\n" +
            "Arrows: nudge by snap (Shift = x8)\n" +
            "Gizmo: Q select, W move, E rotate (15 deg, Shift 1), R scale (5%, Shift 1%). Esc cancels a drag\n" +
            "Area handles: drag to resize (Alt = about the centre, Shift = 1 unit)\n" +
            "Script arguments: red arrows lead to referenced objects, dashed ones come from objects referring here\n" +
            "    Drag the round cyan knobs to change offsets, points, speeds and turns (Shift = fine)\n" +
            "Ctrl+C / X / V copy, cut, paste at the cursor. Right click: menu\n" +
            "Prefabs tab: drag onto the map or double-click to place\n" +
            "Layers: 0-9 choose the layer new objects go on; lock, hide or solo them at the lower left\n" +
            "Groups: Ctrl+G, Ctrl+Shift+G. Click selects the group, double click goes inside, Esc comes out, F2 renames\n" +
            "Ctrl+N new, Ctrl+D duplicate, Del delete, Ctrl+Z / Ctrl+Y undo/redo\n" +
            "Home: frame all, F: frame selection, Ctrl+F: find ID\n" +
            "P: parallax preview\n" +
            "Save to a .dat writes a game-ready compressed stage (via ykcmp.exe); .dec writes raw records.",
            "Controls")));

        var tools = new ToolStripMenuItem("&Tools");
        tools.DropDownItems.Add(new ToolStripMenuItem("&Anime editor...", null, (_, _) => OpenAnimeEditor(), Keys.Control | Keys.Shift | Keys.E));
        tools.DropDownItems.Add(new ToolStripMenuItem("Edit anime of selection", null, (_, _) => EditSelectedAnime(), Keys.Control | Keys.Alt | Keys.E));

        ms.Items.AddRange(new ToolStripItem[] { file, edit, view, tools, help });
        MainMenuStrip = ms;
        var bar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden };
        foreach (var (mode, text) in new[] { (GizmoMode.Select, "Select (Q)"), (GizmoMode.Move, "Move (W)"), (GizmoMode.Rotate, "Rotate (E)"), (GizmoMode.Scale, "Scale (R)") })
        {
            var b = new ToolStripButton(text) { DisplayStyle = ToolStripItemDisplayStyle.Text };
            b.Click += (_, _) => SetGizmo(mode);
            modeButtons[mode] = b;
            bar.Items.Add(b);
        }
        bar.Items.Add(new ToolStripSeparator());
        var gameZoom = new ToolStripButton("Game zoom (G)") { DisplayStyle = ToolStripItemDisplayStyle.Text, ToolTipText = "Zoom so that exactly what the game's camera shows fits the view" };
        gameZoom.Click += (_, _) => map.GameZoom();
        bar.Items.Add(gameZoom);
        Controls.Add(bar);
        SetGizmo(map.GizmoMode);
        Controls.Add(ms);
    }

    ToolStripMenuItem Toggle(string text, Func<bool> get, Action<bool> set)
    {
        var it = new ToolStripMenuItem(text) { Checked = get(), CheckOnClick = true };
        it.CheckedChanged += (_, _) => { set(it.Checked); map.Invalidate(); };
        return it;
    }

    void BuildLayout()
    {
        list.Columns.Add("ID", 70);
        list.Columns.Add("Object", 190);
        list.Columns.Add("L/Z", 50);
        list.RetrieveVirtualItem += (_, e) =>
        {
            var r = listItems[e.ItemIndex];
            if (r == null)
            {
                var h = headers[e.ItemIndex];
                e.Item = new ListViewItem(new[] { collapsed.Contains(h.Key) ? "\u25B6" : "\u25BC", new string(' ', h.Depth * 3) + h.Text, "" })
                { BackColor = h.Group != null ? Tinted(h.Group.Color) : SystemColors.ControlLight, Font = headerFont };
                return;
            }
            int depth = groupBy.SelectedIndex == 1 ? meta.GroupOf(r)?.Chain().Count() ?? 0 : 0;
            e.Item = new ListViewItem(new[] { r.Id.ToString(), new string(' ', depth * 3) + meta.LabelOf(r), $"{r.Layer}/{r.ZOffset}" })
            { ForeColor = r.SpawnOnLoad && !map.IsLocked(r) ? SystemColors.WindowText : Color.Gray };
        };
        list.SelectedIndexChanged += (_, _) => OnListSelection();
        list.MouseUp += (_, e) =>
        {
            if (list.HitTest(e.Location).Item is not { } it || !headers.TryGetValue(it.Index, out var h)) return;
            if (e.Button == MouseButtons.Right && h.Group != null) { ShowGroupMenu(h.Group, e.Location); return; }
            if (e.Button != MouseButtons.Left) return;
            if (h.Group != null && e.X > list.Columns[0].Width) SelectGroup(h.Group); else ToggleGroup(h.Key);
        };
        list.DoubleClick += (_, _) => { if (list.HitTest(list.PointToClient(MousePosition)).Item is { } it && !headers.ContainsKey(it.Index)) map.FrameSelection(); };
        groupBy.Items.AddRange(new object[] { "By hit kind", "By group", "Plain list" });
        groupBy.SelectedIndex = 0;
        groupBy.SelectedIndexChanged += (_, _) => RebuildAndResync();
        filter.TextChanged += (_, _) => RebuildList();

        var left = leftTabs;
        var objects = new TabPage("Objects");
        objects.Controls.Add(list);
        objects.Controls.Add(groupBy);
        objects.Controls.Add(filter);
        var prefabPage = new TabPage("Prefabs");
        prefabPage.Controls.Add(prefabPanel);
        left.TabPages.AddRange(new[] { objects, prefabPage });

        var right = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 520 };
        right.Panel1.Controls.Add(props);
        right.Panel2.Controls.Add(scripts);

        var inner = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel2 };
        inner.Panel1.Controls.Add(map);
        inner.Panel2.Controls.Add(right);

        var outer = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1 };
        outer.Panel1.Controls.Add(left);
        outer.Panel1.Controls.Add(layers);
        outer.Panel2.Controls.Add(inner);

        var status = new StatusStrip();
        status.Items.AddRange(new ToolStripItem[] { stCursor, stLayer, stSel, stMode, stMsg, stLoad });

        Controls.Add(outer);
        Controls.Add(status);
        outer.BringToFront();

        Load += (_, _) =>
        {
            outer.SplitterDistance = 330;
            inner.SplitterDistance = Math.Max(200, inner.Width - 420);
            right.SplitterDistance = (int)(right.Height * 0.6);
        };
    }

    // ------------------------------------------------------------------ file ops

    void OpenStage()
    {
        if (!ConfirmDiscard()) return;
        using var dlg = new OpenFileDialog
        {
            Filter = "Stage files (*.dat;*.dec)|*.dat;*.dec|All files|*.*",
            InitialDirectory = Directory.Exists(GamePaths.MapDir) ? GamePaths.MapDir : GamePaths.Root,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        LoadStage(dlg.FileName);
    }

    public void LoadStage(string path)
    {
        try
        {
            UseWaitCursor = true;
            var loaded = StageFile.Load(path);
            if (stage != null) SaveQuietly();
            stage = loaded;
            meta = Companion.Load(path, stage);
            undo.Clear();
            // rendered sprites are large (~1 GB for a big stage): drop the ones this stage doesn't use
            sprites.Retain(stage.Records.Select(r => (r.AnimeName, r.Seq)).ToHashSet());
            map.SetStage(stage, meta);
            if (meta.View is { } v) map.SetView(v.X, v.Y, v.Zoom);
            layers.ResetSolo(); layers.SetCounts(stage);
            ShowLayer();
            RebuildList();
            UpdateTitle();
            Say("");
            if (meta.Warning != null && !noQuietSave) BeginInvoke(() => MessageBox.Show(this, meta.Warning, "Names and groups"));
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);   // hand the dropped surfaces back to Windows now
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Open failed", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally { UseWaitCursor = false; }
    }

    public void SetView(bool parallax, float x, float y, float zoom) { miParallax.Checked = parallax; map.SetView(x, y, zoom); }

    // ---- used by the headless leak test
    public StageFile? CurrentStage => stage;
    public long SpriteBytes => sprites.Bytes;
    internal SpriteCache Sprites => sprites;
    internal string ViewText => FormattableString.Invariant($"view {map.ViewCenterWorld.X:0} {map.ViewCenterWorld.Y:0} {map.Zoom:0.###}");
    public void LeakTestInteract()
    {
        if (stage == null) return;
        map.Selection.Clear();
        foreach (var r in stage.Records.Where(r => r.Id > 2).Take(3)) map.Selection.Add(r);
        OnMapSelection();
        list.EnsureVisible(list.VirtualListSize - 1);
        map.Refresh(); list.Refresh(); props.Refresh();
    }

    void Save(bool saveAs)
    {
        if (stage == null) return;
        string? path = stage.Path;
        bool toGameDir = path != null && Path.GetFullPath(path).StartsWith(Path.GetFullPath(GamePaths.MapDir), StringComparison.OrdinalIgnoreCase);
        if (saveAs || path == null)
        {
            using var dlg = new SaveFileDialog
            {
                Filter = "Game stage (*.dat)|*.dat|Decompressed records (*.dec)|*.dec",
                FileName = path != null ? Path.GetFileName(path) : $"Stage{stage.StageNumber:0000}.dat",
                InitialDirectory = path != null ? Path.GetDirectoryName(path) : GamePaths.MapDir,
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            path = dlg.FileName;
            toGameDir = false;
        }
        var dups = stage.Records.GroupBy(r => r.Id).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (dups.Count > 0 && MessageBox.Show(this,
                $"{dups.Count} IDs are used more than once (e.g. {string.Join(", ", dups.Take(8))}).\n" +
                "GimmickCreate uses the first record with an ID, MapGetGimmick returns the oldest live instance.\n\nSave anyway?",
                "Duplicate IDs", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        if (File.Exists(path) && !File.Exists(path + ".bak") && (toGameDir || path == stage.Path))
        {
            if (MessageBox.Show(this, $"Keep a backup of the current file as {Path.GetFileName(path)}.bak?", "Backup",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                File.Copy(path, path + ".bak");
        }
        try
        {
            UseWaitCursor = true;
            bool other = stage.Path == null || Path.GetFullPath(path) != Path.GetFullPath(stage.Path);
            stage.Save(path, bestCompression ? 2 : 1);
            undo.Dirty = false;
            UpdateTitle();
            try
            {
                SyncCompanion();
                meta.View = map.CurrentView;
                if (other) meta.Detach();
                meta.Save(path, stage);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                undo.Dirty = true;
                UpdateTitle();
                MessageBox.Show(this, $"The stage was saved, but its names and groups were not:\n{ex.Message}", "Save", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Save failed", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally { UseWaitCursor = false; }
    }

    bool ConfirmDiscard()
    {
        if (stage == null || !undo.Dirty) return true;
        return MessageBox.Show(this, "Discard unsaved changes?", "Unsaved changes", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
    }

    void UpdateTitle() =>
        Text = stage == null ? "Mad Rat Dead Level Editor"
            : $"{(undo.Dirty ? "*" : "")}{Path.GetFileName(stage.Path)} ({stage.Records.Count} objects) - Mad Rat Dead Level Editor";

    // ---- the companion file

    bool noQuietSave;

    /// <summary>Layer locks, the active layer and so on live in the map view while editing.</summary>
    void SyncCompanion()
    {
        map.LockedLayers.CopyTo(meta.Locked, 0);
        meta.ActiveLayer = map.ActiveLayer;
    }

    /// <summary>View, locks and active layer, when nothing else changed and the file is there already.</summary>
    void SaveQuietly()
    {
        if (stage?.Path == null || undo.Dirty || noQuietSave || !Companion.Exists(stage.Path)) return;
        SyncCompanion();
        meta.View = map.CurrentView;
        try { meta.Save(stage.Path, stage); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    void Say(string s) => stMsg.Text = s;
    void ShowLayer()
    {
        int l = map.ActiveLayer;
        stLayer.Text = $"layer {l} {LayerPanel.NameOf(l)}" + (map.LockedLayers[l] ? " (locked)" : !map.LayerVisible[l] ? " (hidden)" : "");
        list.Invalidate();
    }

    static Color Tinted(int rgb) { var c = Color.FromArgb(rgb); return Color.FromArgb(255, (c.R + 510) / 3, (c.G + 510) / 3, (c.B + 510) / 3); }

    // ---- names and groups

    void EditMeta(string what, Action change)
    {
        if (stage == null) return;
        var st = stage; var m = meta;
        var before = GroupOps.Capture(m, st);
        change();
        var after = GroupOps.Capture(m, st);
        undo.Push(what, () => { before(); AfterMetaChange(); }, () => { after(); AfterMetaChange(); });
        AfterMetaChange();
    }

    void AfterMetaChange()
    {
        map.RefreshOrder();
        RebuildAndResync();
        if (!props.ContainsFocus) props.Refresh();
        UpdateTitle();
    }

    void GroupSelection()
    {
        if (stage == null) return;
        var sel = map.Selection.Where(r => r.Id > 2).ToList();
        if (sel.Count == 0) { Say("Select some objects to group"); return; }
        ObjectGroup? g = null;
        EditMeta("Group", () => g = GroupOps.Group(meta, stage, sel, map.Entered));
        if (g != null) Say($"Made \"{g.Name}\" ({sel.Count} objects). F2 renames it.");
    }

    void UngroupSelection()
    {
        if (stage == null) return;
        if (!map.Selection.Any(r => map.UnitGroup(r) != null)) { Say("The selection has no group to dissolve here"); return; }
        var sel = map.Selection.ToList();
        EditMeta("Ungroup", () => GroupOps.Ungroup(meta, stage, sel, map.Entered));
    }

    void RemoveFromGroup()
    {
        if (!map.Selection.Any(r => meta.GroupOf(r) != null)) { Say("Nothing selected is in a group"); return; }
        EditMeta("Remove from group", () => GroupOps.RemoveFromGroup(meta, map.Selection));
    }

    void RenameRecord(StageRecord r, string name)
    {
        if ((meta.NameOf(r) ?? "") == name.Trim()) return;
        EditMeta("Rename", () => meta.SetName(r, name));
    }

    /// <summary>F2: the group if one is selected as a whole, else the objects.</summary>
    void RenameSelection()
    {
        if (stage == null || map.Selection.Count == 0) return;
        var sel = map.Selection.ToList();
        var groups = sel.Select(map.UnitGroup).Distinct().ToList();
        if (groups.Count == 1 && groups[0] is { } g) { RenameGroup(g); return; }
        var s = Ask(sel.Count == 1 ? "Name of this object:" : $"Name for all {sel.Count} objects:", meta.NameOf(sel[0]) ?? "");
        if (s != null) EditMeta("Rename", () => { foreach (var r in sel) meta.SetName(r, s); });
    }

    void RenameGroup(ObjectGroup g)
    {
        var s = Ask("Name of the group:", g.Name);
        if (!string.IsNullOrWhiteSpace(s) && s != g.Name) EditMeta("Rename group", () => g.Name = s.Trim());
    }

    /// <summary>One line of text, or null if cancelled (an empty answer is an answer).</summary>
    string? Ask(string prompt, string initial)
    {
        using var f = new Form { Text = "Rename", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, ClientSize = new Size(360, 92) };
        var box = new TextBox { Left = 12, Top = 30, Width = 336, Text = initial };
        var ok = new Button { Text = "OK", Left = 188, Top = 60, Width = 76, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", Left = 272, Top = 60, Width = 76, DialogResult = DialogResult.Cancel };
        f.Controls.AddRange(new Control[] { new Label { Left = 12, Top = 8, AutoSize = true, Text = prompt }, box, ok, cancel });
        f.AcceptButton = ok; f.CancelButton = cancel;
        return f.ShowDialog(this) == DialogResult.OK ? box.Text : null;
    }

    void SelectRecords(IEnumerable<StageRecord> recs)
    {
        map.Selection.Clear();
        foreach (var r in recs) map.Selection.Add(r);
        if (map.Selection.Any(r => !r.SpawnOnLoad)) map.ShowRuntime = true;
        OnMapSelection();
    }

    void SelectGroup(ObjectGroup g)
    {
        if (stage == null) return;
        map.EnterGroup(g.Parent);
        SelectRecords(meta.Members(stage, g));
    }

    void ShowGroupMenu(ObjectGroup g, Point at)
    {
        var m = new ContextMenuStrip();
        m.Items.Add("Select", null, (_, _) => SelectGroup(g));
        m.Items.Add("Rename...", null, (_, _) => RenameGroup(g));
        m.Items.Add("Colour...", null, (_, _) =>
        {
            using var dlg = new ColorDialog { Color = Color.FromArgb(255, Color.FromArgb(g.Color)), FullOpen = true };
            if (dlg.ShowDialog(this) == DialogResult.OK) EditMeta("Group colour", () => g.Color = dlg.Color.ToArgb() & 0xFFFFFF);
        });
        m.Items.Add("Ungroup", null, (_, _) => { if (stage != null) EditMeta("Ungroup", () => GroupOps.Dissolve(meta, stage, g)); });
        m.Closed += (_, _) => BeginInvoke(m.Dispose);
        m.Show(list, at);
    }

    // ---- layers

    void MoveToActiveLayer()
    {
        int l = map.ActiveLayer;
        var sel = map.Selection.Where(r => map.Editable(r) && r.Id > 2 && r.Layer != l).ToList();
        if (sel.Count == 0) { Say("Nothing to move to this layer"); return; }
        if (map.LockedLayers[l]) { Say($"Layer {l} is locked"); return; }
        var edits = sel.Select(r => (r, (byte[])r.Data.Clone())).ToList();
        foreach (var r in sel) r.Layer = l;
        PushEdits($"Move {sel.Count} to layer {l}", edits);
        layers.SetCounts(stage);
    }

    // ------------------------------------------------------------------ editing (all undoable)

    /// <summary>Apply an edit to one record with undo (byte snapshot before/after).</summary>
    void EditRecord(StageRecord r, string what, Action<StageRecord> action)
    {
        if (map.IsLocked(r))
        {
            Say($"Layer {r.Layer} is locked: unlock it to change this object");
            if (IsHandleCreated) BeginInvoke(() => { props.Refresh(); scripts.Bind(map.Selection.Count == 1 ? map.Selection.First() : null); });
            return;
        }
        var before = (byte[])r.Data.Clone();
        action(r);
        var after = (byte[])r.Data.Clone();
        if (before.AsSpan().SequenceEqual(after)) return;
        undo.Push(what, () => { after.CopyTo(r.Data, 0); before.CopyTo(r.Data, 0); AfterRecordChange(); },
                        () => { after.CopyTo(r.Data, 0); AfterRecordChange(); });
        AfterRecordChange();
    }

    /// <summary>Records already changed in place: make that one undo step.</summary>
    void PushEdits(string what, List<(StageRecord R, byte[] Before)> edits)
    {
        var after = edits.Select(e => (byte[])e.R.Data.Clone()).ToList();
        undo.Push(what,
            () => { foreach (var e in edits) e.Before.CopyTo(e.R.Data, 0); AfterRecordChange(); },
            () => { for (int i = 0; i < edits.Count; i++) after[i].CopyTo(edits[i].R.Data, 0); AfterRecordChange(); });
        AfterRecordChange();
    }

    // ---- copy / paste / prefabs

    void CopySelection()
    {
        if (stage == null) return;
        var recs = RecordOps.Copyable(map.Selection.OrderBy(stage.Records.IndexOf));
        if (recs.Count == 0) return;
        try { RecordClipboard.Set(recs, meta.Export(stage, recs)); }
        catch (System.Runtime.InteropServices.ExternalException ex) { MessageBox.Show(this, ex.Message, "Copy failed"); }
    }

    void CutSelection()
    {
        if (stage == null) return;
        foreach (var r in map.Selection.Where(r => r.Id <= 2 || map.IsLocked(r)).ToList()) map.Selection.Remove(r);   // would not be deleted
        if (map.Selection.Count == 0) return;
        var cut = map.Selection.OrderBy(stage.Records.IndexOf).ToList();
        try { RecordClipboard.Set(cut, meta.Export(stage, cut)); }
        catch (System.Runtime.InteropServices.ExternalException ex) { MessageBox.Show(this, ex.Message, "Cut failed"); return; }
        DeleteRecords();
    }

    void Paste(PointF at)
    {
        if (stage == null) return;
        var (src, block) = RecordClipboard.Get();
        if (src.Count == 0) return;
        int s = Math.Max(1, map.Snap);      // shift by whole snap steps so the copies keep their alignment
        int Off(float target, double mid) => (int)Math.Round((target - mid) / s) * s;
        int dx = Off(at.X, (src.Min(r => (long)r.X) + src.Max(r => (long)r.X)) / 2.0), dy = Off(at.Y, (src.Min(r => (long)r.Y) + src.Max(r => (long)r.Y)) / 2.0);
        var copies = RecordOps.Instantiate(stage, src, dx, dy);
        meta.Import(block, copies, map.Entered);
        InsertRecords(copies, src.Count == 1 ? "Paste" : $"Paste {src.Count} objects");
    }

    void PlacePrefab(Prefab p, PointF at)
    {
        if (stage == null) return;
        var copies = RecordOps.Instantiate(stage, p.Load(), (int)at.X, (int)at.Y);
        var parent = map.Entered;
        meta.Import(p.Meta, copies, parent);
        InsertRecords(copies, $"Place {p.Name}");
    }

    void SavePrefab()
    {
        if (stage == null) return;
        var recs = RecordOps.Copyable(map.Selection.OrderBy(stage.Records.IndexOf));
        if (recs.Count == 0) { MessageBox.Show(this, "Select one or more objects first."); return; }
        using var dlg = new PrefabDialog("Save as prefab", prefabs, recs[0].Label, "My prefabs", "", null);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try { prefabs.Put(Prefab.From(dlg.PrefabName, dlg.Category, dlg.Note, recs, PrefabMeta(recs))); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Prefabs", MessageBoxButtons.OK, MessageBoxIcon.Error); return; }
        leftTabs.SelectedIndex = 1;
        prefabPanel.SelectPrefab(dlg.PrefabName);
    }

    /// <summary>A prefab that is exactly one group doesn't need that group: placing it makes one.</summary>
    MetaBlock? PrefabMeta(List<StageRecord> recs)
    {
        var b = meta.Export(stage!, recs);
        if (b == null || recs.Count < 2 || b.Groups.Count == 0 || b.Group.Any(g => g < 0) || b.Groups.Count(g => g.Parent < 0) != 1) return b;
        for (int i = 0; i < b.Group.Count; i++) b.Group[i]--;       // the outer group is first
        b.Groups.RemoveAt(0);
        foreach (var g in b.Groups) g.Parent--;
        return b.Groups.Count == 0 && b.Names.All(n => n == null) ? null : b;
    }

    ContextMenuStrip? mapMenu;
    ContextMenuStrip BuildMapMenu()
    {
        mapMenu?.Dispose();
        bool any = map.Selection.Count > 0;
        var at = map.PasteTarget;
        mapMenu = new ContextMenuStrip();
        mapMenu.Items.Add("Cut", null, (_, _) => CutSelection()).Enabled = any;
        mapMenu.Items.Add("Copy", null, (_, _) => CopySelection()).Enabled = any;
        mapMenu.Items.Add("Paste here", null, (_, _) => Paste(at)).Enabled = stage != null;
        mapMenu.Items.Add("Duplicate", null, (_, _) => Duplicate()).Enabled = any;
        mapMenu.Items.Add("Delete", null, (_, _) => DeleteSelection()).Enabled = any;
        mapMenu.Items.Add(new ToolStripSeparator());
        mapMenu.Items.Add("Group", null, (_, _) => GroupSelection()).Enabled = any;
        mapMenu.Items.Add("Ungroup", null, (_, _) => UngroupSelection()).Enabled = map.Selection.Any(r => map.UnitGroup(r) != null);
        mapMenu.Items.Add("Remove from group", null, (_, _) => RemoveFromGroup()).Enabled = map.Selection.Any(r => meta.GroupOf(r) != null);
        mapMenu.Items.Add("Rename...", null, (_, _) => RenameSelection()).Enabled = any;
        mapMenu.Items.Add($"Move to active layer ({map.ActiveLayer})", null, (_, _) => MoveToActiveLayer()).Enabled = any;
        mapMenu.Items.Add("Save selection as prefab...", null, (_, _) => SavePrefab()).Enabled = any;
        mapMenu.Items.Add(new ToolStripSeparator());
        var first = map.Selection.FirstOrDefault(r => r.AnimeName.Length > 0);
        mapMenu.Items.Add(first == null ? "Edit anime in anime editor" : $"Edit anime {first.AnimeName}:{first.Seq} in anime editor", null,
            (_, _) => EditSelectedAnime()).Enabled = first != null;
        return mapMenu;
    }

    public void SetGizmo(GizmoMode mode)
    {
        map.GizmoMode = mode;
        foreach (var (m, b) in modeButtons) b.Checked = m == map.GizmoMode;
    }

    public void ShowPrefabTab(string name) { leftTabs.SelectedIndex = 1; prefabPanel.SelectPrefab(name); }

    /// <summary>True while a text field, property or script grid has the keyboard.</summary>
    bool Typing()
    {
        Control? c = ActiveControl;
        while (c is ContainerControl { ActiveControl: { } inner }) c = inner;
        return c is TextBoxBase or ComboBox || props.ContainsFocus || scripts.ContainsFocus;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keys)
    {
        if (keys is (Keys.Control | Keys.C) or (Keys.Control | Keys.X) or (Keys.Control | Keys.V) && !Typing())
        {
            switch (keys & Keys.KeyCode)
            {
                case Keys.C: CopySelection(); break;
                case Keys.X: CutSelection(); break;
                default: Paste(map.PasteTarget); break;
            }
            return true;
        }
        return base.ProcessCmdKey(ref msg, keys);
    }

    void OnMoveCommitted(List<(StageRecord R, int OldX, int OldY, int NewX, int NewY)> moves)
    {
        undo.Push(moves.Count == 1 ? "Move" : $"Move {moves.Count} objects",
            () => { foreach (var m in moves) { m.R.X = m.OldX; m.R.Y = m.OldY; } AfterRecordChange(); },
            () => { foreach (var m in moves) { m.R.X = m.NewX; m.R.Y = m.NewY; } AfterRecordChange(); });
        AfterRecordChange();
    }

    void NewObject()
    {
        if (stage == null) return;
        var c = map.ViewCenterWorld;
        var r = StageRecord.NewBlank(stage.NextFreeId(), stage.StageNumber);
        r.X = (int)c.X; r.Y = (int)c.Y; r.Layer = map.ActiveLayer;
        if (map.IsLocked(r)) { Say($"Layer {r.Layer} is locked"); return; }
        meta.SetGroup(r, map.Entered);
        InsertRecords(new List<StageRecord> { r }, "New object");
    }

    /// <summary>Pick an anime/seq and apply it to every selected object (one undo step).</summary>
    // ---- the anime editor

    AnimeWorkspace? animeWs;
    AnimeEditorForm? animeEditor;

    /// <summary>Anime edits live here (and show on the map) whether or not the editor window is open.</summary>
    AnimeWorkspace AnimeWs
    {
        get
        {
            if (animeWs != null) return animeWs;
            animeWs = new AnimeWorkspace(assets);
            animeWs.Changed += OnAnimeEdited;
            return animeWs;
        }
    }

    void OnAnimeEdited(string name)
    {
        // "" = everything (the archive was saved or swapped)
        sprites.Forget(name.Length == 0 ? null : new[] { name });
        spriteDirty = true;
        if (name.Length == 0) prefabPanel.Invalidate(true);
    }

    void OpenAnimeEditor(string? anime = null, int? seq = null)
    {
        if (animeEditor == null || animeEditor.IsDisposed)
        {
            animeEditor = new AnimeEditorForm(AnimeWs);
            animeEditor.Show();
        }
        else
        {
            if (animeEditor.WindowState == FormWindowState.Minimized) animeEditor.WindowState = FormWindowState.Normal;
            animeEditor.Activate();
        }
        if (anime != null) animeEditor.OpenAnime(anime, seq);
    }

    void EditSelectedAnime()
    {
        var r = map.Selection.FirstOrDefault(r => r.AnimeName.Length > 0);
        if (r == null) { Say("Select an object with an anime first"); return; }
        OpenAnimeEditor(r.AnimeName, r.Seq);
    }

    /// <summary>Unsaved anime edits: offer to save them to the archive before the editor closes.</summary>
    bool ConfirmAnimeDiscard()
    {
        if (animeWs == null || !animeWs.Dirty) return true;
        var names = string.Join(", ", animeWs.DirtyDocs.Select(d => d.Name).Take(8)) + (animeWs.DirtyDocs.Count() > 8 ? ", ..." : "");
        var answer = MessageBox.Show(this, $"Save the anime edits ({names}) to the anime archive?", "Unsaved anime edits",
            MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning);
        if (answer == DialogResult.Cancel) return false;
        if (answer == DialogResult.No) return true;
        OpenAnimeEditor();
        return animeEditor!.Save(false);
    }

    void ChangeAnime()
    {
        if (stage == null || map.Selection.Count == 0) return;
        var first = map.Selection.First();
        using var dlg = new AnimePicker(assets, first.AnimeName, first.Seq);
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.SelectedAnime == null) return;
        var targets = map.Selection.Where(r => !map.IsLocked(r)).ToList();
        if (targets.Count == 0) { Say("The selection is on a locked layer"); return; }
        var before = targets.Select(r => (byte[])r.Data.Clone()).ToList();
        foreach (var r in targets) { r.AnimeName = dlg.SelectedAnime; r.Seq = dlg.SelectedSeq; }
        var after = targets.Select(r => (byte[])r.Data.Clone()).ToList();
        undo.Push(targets.Count == 1 ? "Change anime" : $"Change anime of {targets.Count} objects",
            () => { for (int i = 0; i < targets.Count; i++) before[i].CopyTo(targets[i].Data, 0); AfterRecordChange(); },
            () => { for (int i = 0; i < targets.Count; i++) after[i].CopyTo(targets[i].Data, 0); AfterRecordChange(); });
        AfterRecordChange();
        props.Refresh();
    }

    /// <summary>Pick an anime/seq and create a new object using it at the view centre.</summary>
    void PlaceFromPicker()
    {
        if (stage == null) return;
        string? lastAnime = map.Selection.FirstOrDefault(r => r.AnimeName.Length > 0)?.AnimeName;
        int lastSeq = map.Selection.FirstOrDefault(r => r.AnimeName.Length > 0)?.Seq ?? 0;
        using var dlg = new AnimePicker(assets, lastAnime, lastSeq);
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.SelectedAnime == null) return;
        var c = map.ViewCenterWorld;
        var r = StageRecord.NewBlank(stage.NextFreeId(), stage.StageNumber);
        bool tile = dlg.SelectedAnime.StartsWith("mt");
        r.AnimeName = dlg.SelectedAnime; r.Seq = dlg.SelectedSeq;
        r.Kind = tile ? 6 : 1;
        r.HitKind = tile ? 0 : 3;
        for (int i = 0; i < 4; i++) r.SetCorner(i, 0, 0);   // no hit quad for visual objects
        r.X = (int)c.X; r.Y = (int)c.Y; r.Layer = map.ActiveLayer;
        if (map.IsLocked(r)) { Say($"Layer {r.Layer} is locked"); return; }
        meta.SetGroup(r, map.Entered);
        InsertRecords(new List<StageRecord> { r }, $"Place {dlg.SelectedAnime}:{dlg.SelectedSeq}");
    }

    void Duplicate()
    {
        if (stage == null || map.Selection.Count == 0) return;
        var src = RecordOps.Copyable(map.Selection.OrderBy(stage.Records.IndexOf));
        if (src.Count == 0) return;
        var copies = RecordOps.Instantiate(stage, src, 128, 128);
        meta.Import(meta.Export(stage, src), copies, map.Entered);
        InsertRecords(copies, copies.Count == 1 ? "Duplicate" : $"Duplicate {copies.Count} objects");
    }

    void InsertRecords(List<StageRecord> recs, string what)
    {
        if (stage == null) return;
        var st = stage;
        undo.Push(what, () => { foreach (var r in recs) st.Records.Remove(r); AfterStructuralChange(); },
                        () => { st.Records.AddRange(recs); AfterStructuralChange(); });
        st.Records.AddRange(recs);
        map.Selection.Clear();
        foreach (var r in recs) map.Selection.Add(r);
        AfterStructuralChange();
        OnMapSelection();
    }

    void DeleteSelection()
    {
        if (stage == null || map.Selection.Count == 0) return;
        if (Typing()) return;
        DeleteRecords();
    }

    void DeleteRecords()
    {
        if (stage == null) return;
        var st = stage;
        int kept = map.Selection.RemoveWhere(map.IsLocked);
        if (kept > 0) Say($"{kept} object(s) on locked layers were not deleted");
        if (map.Selection.Count == 0) { OnMapSelection(); return; }
        var removed = map.Selection.Select(r => (Index: st.Records.IndexOf(r), R: r)).OrderBy(x => x.Index).ToList();
        if (removed.Any(x => x.R.Id is 1 or 2) &&
            MessageBox.Show(this, "The selection includes the boss camera view area (id 1) or player start (id 2). Delete anyway?",
                "Delete", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        undo.Push(removed.Count == 1 ? "Delete" : $"Delete {removed.Count} objects",
            () => { foreach (var x in removed) st.Records.Insert(Math.Min(x.Index, st.Records.Count), x.R); AfterStructuralChange(); },
            () => { foreach (var x in removed) st.Records.Remove(x.R); AfterStructuralChange(); });
        foreach (var x in removed) st.Records.Remove(x.R);
        map.Selection.Clear();
        AfterStructuralChange();
        OnMapSelection();
    }

    void FindById()
    {
        if (stage == null) return;
        var s = Microsoft.VisualBasic.Interaction.InputBox("Record ID:", "Find");
        if (!uint.TryParse(s.Trim(), out var id)) return;
        var hits = stage.Records.Where(r => r.Id == id).ToList();
        if (hits.Count == 0) { MessageBox.Show(this, $"No record with ID {id}."); return; }
        SelectAndFrame(hits);
    }

    void SelectAndFrame(IReadOnlyList<StageRecord> recs)
    {
        map.ShowRuntime = map.ShowRuntime || recs.Any(r => !r.SpawnOnLoad);
        map.Selection.Clear();
        foreach (var r in recs) map.Selection.Add(r);
        OnMapSelection();
        map.FrameSelection();
    }

    void AfterRecordChange()
    {
        map.RefreshOrder();
        if (GroupsStale()) RebuildAndResync(); else list.Invalidate();
        layers.SetCounts(stage);
        if (!props.ContainsFocus) props.Refresh();
        if (!scripts.Typing) scripts.Bind(map.Selection.Count == 1 ? map.Selection.First() : null);
        UpdateTitle();
    }

    void AfterStructuralChange()
    {
        map.RefreshOrder();
        RebuildList();
        layers.SetCounts(stage);
        OnMapSelection();
        UpdateTitle();
    }

    // ------------------------------------------------------------------ selection sync

    void OnMapSelection()
    {
        if (syncing) return;
        map.CancelPick();
        syncing = true;
        try
        {
            var sel = map.Selection.ToList();
            props.SelectedObjects = sel.Select(r => (object)new RecordProxy(r, EditRecord, meta, RenameRecord)).ToArray();
            scripts.Bind(sel.Count == 1 ? sel[0] : null);
            stSel.Text = sel.Count switch { 0 => "", 1 => $"selected: {sel[0].Id} {meta.LabelOf(sel[0])}", _ => $"{sel.Count} selected" };
            if (sel.Count == 1)
            {
                // unfold whatever hides it
                var keys = groupBy.SelectedIndex switch
                {
                    0 => new object[] { sel[0].HitKind },
                    1 => meta.GroupOf(sel[0])?.Chain().Cast<object>().ToArray() ?? new object[] { "" },
                    _ => Array.Empty<object>(),
                };
                if (keys.Count(collapsed.Remove) > 0) RebuildList();
            }
            list.SelectedIndices.Clear();
            if (sel.Count <= 200)
                foreach (var r in sel)
                {
                    int i = listItems.IndexOf(r);
                    if (i >= 0) list.SelectedIndices.Add(i);
                }
            if (sel.Count == 1) { int i = listItems.IndexOf(sel[0]); if (i >= 0) list.EnsureVisible(i); }
        }
        finally { syncing = false; }
        map.Invalidate();
    }

    void OnListSelection()
    {
        if (syncing) return;
        var picked = list.SelectedIndices.Cast<int>().Where(i => i < listItems.Count).ToList();
        if (picked.Count > 0 && picked.All(headers.ContainsKey)) return;     // a header: MouseUp folds it, the selection stays
        syncing = true;
        try
        {
            map.Selection.Clear();
            foreach (int i in picked) if (listItems[i] is { } r) map.Selection.Add(r);
            if (map.Selection.Any(r => !r.SpawnOnLoad)) map.ShowRuntime = true;
        }
        finally { syncing = false; }
        OnMapSelection();
    }

    readonly Font headerFont = new(SystemFonts.DefaultFont, FontStyle.Bold);

    void ToggleGroup(object key)
    {
        if (!collapsed.Remove(key)) collapsed.Add(key);
        RebuildAndResync();
    }

    /// <summary>Rebuild the rows, then highlight the map's selection again (row numbers have changed).</summary>
    void RebuildAndResync()
    {
        bool was = syncing;
        syncing = true;
        try
        {
            list.SelectedIndices.Clear();
            RebuildList();
            if (map.Selection.Count <= 200)
                foreach (var r in map.Selection)
                {
                    int i = listItems.IndexOf(r);
                    if (i >= 0) list.SelectedIndices.Add(i);
                }
        }
        finally { syncing = was; }
    }

    bool GroupsStale()
    {
        if (groupBy.SelectedIndex != 0) return false;
        int kind = 0;
        for (int i = 0; i < listItems.Count; i++)
            if (listItems[i] is { } r) { if (r.HitKind != kind) return true; }
            else kind = headers[i].HitKind;
        return false;
    }

    void RebuildList()
    {
        headers.Clear();
        if (stage == null) { listItems = new(); list.VirtualListSize = 0; return; }
        var f = filter.Text.Trim();
        var shown = string.IsNullOrEmpty(f) ? stage.Records
            : stage.Records.Where(r => r.Id.ToString().Contains(f) || r.Label.Contains(f, StringComparison.OrdinalIgnoreCase)
                || meta.NameOf(r)?.Contains(f, StringComparison.OrdinalIgnoreCase) == true
                || meta.GroupOf(r)?.Chain().Any(g => g.Name.Contains(f, StringComparison.OrdinalIgnoreCase)) == true).ToList();
        if (groupBy.SelectedIndex == 1)
        {
            listItems = new();
            var live = meta.LiveGroups(stage);
            var direct = shown.ToLookup(r => meta.GroupOf(r));
            void Add(ObjectGroup g, int depth)
            {
                int n = shown.Count(r => meta.IsIn(r, g));
                if (n == 0) return;
                headers[listItems.Count] = new(g, $"{g.Name} ({n})", depth, g);
                listItems.Add(null);
                if (collapsed.Contains(g)) return;
                foreach (var x in live.Where(x => x.Parent == g)) Add(x, depth + 1);
                listItems.AddRange(direct[g]);
            }
            foreach (var g in live.Where(g => g.Parent == null)) Add(g, 0);
            headers[listItems.Count] = new("", $"Not in a group ({direct[null].Count()})", 0, null);
            listItems.Add(null);
            if (!collapsed.Contains("")) listItems.AddRange(direct[null]);
        }
        else if (groupBy.SelectedIndex != 0) listItems = new(shown);
        else
        {
            listItems = new();
            foreach (var g in shown.GroupBy(r => r.HitKind).OrderBy(g => g.Key))
            {
                headers[listItems.Count] = new(g.Key, $"{StageRecord.HitKindName(g.Key)} ({g.Count()})", 0, null, g.Key);
                listItems.Add(null);
                if (!collapsed.Contains(g.Key)) listItems.AddRange(g);
            }
        }
        list.VirtualListSize = listItems.Count;
        list.Invalidate();
    }

    /// <summary>Bare-key shortcuts (not allowed as menu ShortcutKeys); ignored while typing in a field.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        bool typing = Typing() || prefabPanel.ContainsFocus;
        if (typing || e.Modifiers != Keys.None) return;
        if (map.Focused && e.KeyCode is >= Keys.D0 and <= Keys.D9) { layers.SetActive(e.KeyCode - Keys.D0); e.Handled = true; return; }
        switch (e.KeyCode)
        {
            case Keys.F2: RenameSelection(); e.Handled = true; break;
            case Keys.Delete: DeleteSelection(); e.Handled = true; break;
            case Keys.Home: map.FrameAll(); e.Handled = true; break;
            case Keys.F: map.FrameSelection(); e.Handled = true; break;
            case Keys.Q: SetGizmo(GizmoMode.Select); e.Handled = true; break;
            case Keys.W: SetGizmo(GizmoMode.Move); e.Handled = true; break;
            case Keys.E: SetGizmo(GizmoMode.Rotate); e.Handled = true; break;
            case Keys.R: SetGizmo(GizmoMode.Scale); e.Handled = true; break;
            case Keys.G: map.GameZoom(); e.Handled = true; break;
            case Keys.P: miParallax.Checked = !miParallax.Checked; e.Handled = true; break;
        }
    }

    public void SelectId(uint id)
    {
        if (stage == null) return;
        map.Selection.Clear();
        foreach (var r in stage.Records.Where(r => r.Id == id)) map.Selection.Add(r);
        if (map.Selection.Any(r => !r.SpawnOnLoad)) map.ShowRuntime = true;
        OnMapSelection();
        map.FrameSelection();
    }

    public int PendingSprites => sprites.Pending;
    public double LastSpriteMs => map.LastSpriteMs;
    public void ForceClose() { undo.Dirty = false; noQuietSave = true; Close(); }

    // ---- used by the headless screenshots
    public void Headless() => noQuietSave = true;
    public void GameZoom() => map.GameZoom();
    public void ShowGroups() { leftTabs.SelectedIndex = 0; groupBy.SelectedIndex = 1; }
    public void EnterGroupOf(uint id)
    {
        if (stage?.Records.FirstOrDefault(r => r.Id == id) is not { } r) return;
        map.EnterGroup(meta.GroupOf(r));
        SelectRecords(new[] { r });
    }
    public void SelectGroupOf(uint id) { if (stage?.Records.FirstOrDefault(r => r.Id == id) is { } r && meta.GroupOf(r) is { } g) SelectGroup(g.Chain().Last()); }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { sprites.Dispose(); refreshTimer.Dispose(); }
        base.Dispose(disposing);
    }
}
