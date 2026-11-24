namespace MrdLevelEditor.Editor;

/// <summary>Prefab browser: drag onto the map, or double-click to place at the view centre.</summary>
public sealed class PrefabPanel : UserControl
{
    readonly PrefabLibrary lib;
    readonly SpriteCache sprites;
    readonly TextBox search = new() { Dock = DockStyle.Top, PlaceholderText = "search prefabs..." };
    readonly TreeView tree = new() { Dock = DockStyle.Fill, HideSelection = false };
    readonly PictureBox preview = new() { Dock = DockStyle.Bottom, Height = 150, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Formats.SpriteImage.PreviewBack };
    readonly Label note = new() { Dock = DockStyle.Bottom, Height = 62, Padding = new Padding(4) };
    readonly System.Windows.Forms.Timer poll = new() { Interval = 200 };
    (string, int)? wanted;
    public event Action<Prefab>? Place;

    public PrefabPanel(PrefabLibrary lib, SpriteCache sprites)
    {
        this.lib = lib; this.sprites = sprites;
        Controls.Add(tree); Controls.Add(search); Controls.Add(note); Controls.Add(preview);
        var menu = new ContextMenuStrip();
        menu.Items.Add("Place at view centre", null, (_, _) => { if (Current is { } p) Place?.Invoke(p); });
        menu.Items.Add("Rename / edit...", null, (_, _) => EditCurrent());
        menu.Items.Add("Delete", null, (_, _) => DeleteCurrent());
        menu.Items.Add(new ToolStripSeparator());
        var restore = menu.Items.Add("Restore deleted defaults", null, (_, _) => Try(lib.RestoreDefaults));
        menu.Opening += (_, _) =>
        {
            for (int i = 0; i < 3; i++) menu.Items[i].Enabled = Current != null;
            restore.Enabled = lib.HiddenCount > 0;
        };
        tree.ContextMenuStrip = menu;
        tree.NodeMouseClick += (_, e) => tree.SelectedNode = e.Node ?? tree.SelectedNode;
        tree.AfterSelect += (_, _) => ShowCurrent();
        tree.NodeMouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left && e.Node?.Tag is Prefab p) Place?.Invoke(p); };
        tree.ItemDrag += (_, e) => { if ((e.Item as TreeNode)?.Tag is Prefab p) tree.DoDragDrop(new DataObject(MapView.PrefabFormat, p.Name), DragDropEffects.Copy); };
        search.TextChanged += (_, _) => Rebuild();
        lib.Changed += Rebuild;
        poll.Tick += (_, _) => TryPreview();
        poll.Start();
        Disposed += (_, _) => { poll.Dispose(); lib.Changed -= Rebuild; preview.Image?.Dispose(); };
        Rebuild();
    }

    Prefab? Current => tree.SelectedNode?.Tag as Prefab;

    void Rebuild()
    {
        var f = search.Text.Trim();
        var open = tree.Nodes.Cast<TreeNode>().Where(n => n.IsExpanded).Select(n => n.Text).ToHashSet();
        var sel = Current?.Name;
        tree.BeginUpdate();
        tree.Nodes.Clear();
        foreach (var g in lib.All.Where(p => f.Length == 0 || p.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || p.Category.Contains(f, StringComparison.OrdinalIgnoreCase))
                                 .GroupBy(p => p.Category).OrderBy(g => g.Key))
        {
            var gn = new TreeNode(g.Key.Length > 0 ? g.Key : "(no category)");
            foreach (var p in g.OrderBy(p => p.Name))
                gn.Nodes.Add(new TreeNode(p.Name) { Tag = p });
            tree.Nodes.Add(gn);
            if (f.Length > 0 || open.Contains(gn.Text)) gn.Expand();
            foreach (TreeNode n in gn.Nodes) if (n.Text == sel) tree.SelectedNode = n;
        }
        tree.EndUpdate();
        ShowCurrent();
    }

    public void SelectPrefab(string name)
    {
        foreach (TreeNode g in tree.Nodes)
            foreach (TreeNode n in g.Nodes)
                if (n.Text == name) { g.Expand(); tree.SelectedNode = n; n.EnsureVisible(); return; }
    }

    void ShowCurrent()
    {
        var p = Current;
        var recs = p?.Load();
        note.Text = p == null ? "Drag onto the map, or double-click to place." : p.Note + (recs!.Count > 1 ? $"  ({recs.Count} objects)" : "");
        var old = preview.Image; preview.Image = null; old?.Dispose();
        var r = recs?.FirstOrDefault(x => x.AnimeName.Length > 0);
        wanted = r == null ? null : (r.AnimeName, r.Seq);
        TryPreview();
    }

    void TryPreview()
    {
        if (wanted is not { } w || !sprites.TryGet(w.Item1, w.Item2, out var img)) return;
        wanted = null;
        if (img != null) preview.Image = new Bitmap(img.Preview);   // a copy: the cache disposes its own on stage load
    }

    void EditCurrent()
    {
        if (Current is not { } p) return;
        using var dlg = new PrefabDialog("Edit prefab", lib, p.Name, p.Category, p.Note, p.Name);
        if (dlg.ShowDialog(this) == DialogResult.OK) Try(() => { lib.Edit(p, dlg.PrefabName, dlg.Category, dlg.Note); SelectPrefab(dlg.PrefabName); });
    }

    void DeleteCurrent()
    {
        if (Current is not { } p) return;
        if (MessageBox.Show(this, $"Delete the prefab '{p.Name}'? Objects already placed are not affected.", "Delete prefab",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) Try(() => lib.Delete(p));
    }

    void Try(Action a)
    {
        try { a(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Prefabs", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
}

public sealed class PrefabDialog : Form
{
    readonly TextBox name = new() { Left = 90, Top = 12, Width = 300 };
    readonly ComboBox category = new() { Left = 90, Top = 44, Width = 300 };
    readonly TextBox note = new() { Left = 90, Top = 76, Width = 300, Height = 70, Multiline = true };
    public string PrefabName => name.Text.Trim();
    public string Category => category.Text.Trim();
    public string Note => note.Text.Trim();

    /// <param name="currentName">name that may be reused without asking (editing that prefab), or null</param>
    public PrefabDialog(string title, PrefabLibrary lib, string initialName, string initialCategory, string initialNote, string? currentName)
    {
        Text = title;
        ClientSize = new Size(406, 196);
        FormBorderStyle = FormBorderStyle.FixedDialog; StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = ShowInTaskbar = false;
        name.Text = initialName; note.Text = initialNote;
        category.Items.AddRange(lib.Categories.Cast<object>().ToArray());
        category.Text = initialCategory;
        var ok = new Button { Text = "OK", Left = 224, Top = 158, Width = 80 };
        var cancel = new Button { Text = "Cancel", Left = 310, Top = 158, Width = 80, DialogResult = DialogResult.Cancel };
        ok.Click += (_, _) =>
        {
            if (PrefabName.Length == 0) { MessageBox.Show(this, "Enter a name."); return; }
            bool same = currentName != null && string.Equals(currentName, PrefabName, StringComparison.OrdinalIgnoreCase);
            if (!same && lib.Find(PrefabName) != null && MessageBox.Show(this, $"Replace the existing prefab '{PrefabName}'?", title,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            DialogResult = DialogResult.OK;
        };
        Label L(string t, int top) => new() { Text = t, Left = 12, Top = top + 3, Width = 74 };
        Controls.AddRange(new Control[] { L("Name", 12), name, L("Category", 44), category, L("Note", 76), note, ok, cancel });
        CancelButton = cancel;
        AcceptButton = ok;
    }
}
