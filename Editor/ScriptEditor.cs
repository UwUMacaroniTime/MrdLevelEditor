using System.Globalization;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

/// <summary>Edits the 3 script slots (name + 20 named f64 args) of one record, as the script definitions describe them.</summary>
public sealed class ScriptEditor : UserControl
{
    const int CName = 0, CValue = 1, CInfo = 2, CAct1 = 3, CAct2 = 4;
    readonly TabControl tabs = new() { Dock = DockStyle.Fill };
    readonly ComboBox[] names = new ComboBox[StageRecord.ScriptCount];
    readonly DataGridView[] grids = new DataGridView[StageRecord.ScriptCount];
    readonly Label[] notes = new Label[StageRecord.ScriptCount];
    readonly int[][] rowArg = new int[StageRecord.ScriptCount][];       // grid row -> stored argument
    StageRecord? rec;
    bool loading, committing;
    public Action<StageRecord, string, Action<StageRecord>>? EditCallback;
    public Func<uint, StageRecord?> FindRecord = _ => null;
    public Action<Action<StageRecord?>>? PickRecord;
    public Action<uint>? GoTo;

    public ScriptEditor()
    {
        Controls.Add(tabs);
        for (int s = 0; s < StageRecord.ScriptCount; s++)
        {
            int slot = s;
            var page = new TabPage($"Script {s + 1}");
            var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 32, WrapContents = false };
            var cb = new ComboBox { Width = 220, DropDownStyle = ComboBoxStyle.DropDown, AutoCompleteMode = AutoCompleteMode.SuggestAppend, AutoCompleteSource = AutoCompleteSource.ListItems };
            cb.Items.AddRange(ScriptDefs.Current.Names.Cast<object>().ToArray());
            cb.Validated += (_, _) => CommitName(slot);
            cb.SelectionChangeCommitted += (_, _) => BeginInvoke(() => CommitName(slot));
            var fill = new Button { Text = "Add known args", AutoSize = true };
            fill.Click += (_, _) => FillKnownArgs(slot);
            var clear = new Button { Text = "Clear slot", AutoSize = true };
            clear.Click += (_, _) => ClearSlot(slot);
            top.Controls.AddRange(new Control[] { new Label { Text = "Script:", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, cb, fill, clear });
            var note = new Label { Dock = DockStyle.Top, Height = 20, AutoEllipsis = true, ForeColor = SystemColors.GrayText, Visible = false };
            var grid = new DataGridView
            {
                Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false, EditMode = DataGridViewEditMode.EditOnEnter,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.CellSelect,
            };
            grid.Columns.Add("name", "Arg name");
            grid.Columns.Add("value", "Value");
            grid.Columns.Add("info", "");
            grid.Columns.Add("act1", "");
            grid.Columns.Add("act2", "");
            grid.Columns[CInfo].ReadOnly = true;
            grid.Columns[CInfo].FillWeight = 150;
            foreach (int c in new[] { CAct1, CAct2 })
            {
                grid.Columns[c].ReadOnly = true;
                grid.Columns[c].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
                grid.Columns[c].Width = 40;
            }
            foreach (DataGridViewColumn c in grid.Columns) c.SortMode = DataGridViewColumnSortMode.NotSortable;     // rows map to stored args
            for (int i = 0; i < StageRecord.ArgCount; i++) grid.Rows.Add("", "", "", "", "");
            rowArg[s] = Enumerable.Range(0, StageRecord.ArgCount).ToArray();
            grid.DataError += (_, e) => e.ThrowException = false;
            grid.CurrentCellDirtyStateChanged += (_, _) =>
            {
                // a tick or a choice counts at once, without leaving the cell
                if (grid.IsCurrentCellDirty && grid.CurrentCell is DataGridViewCheckBoxCell or DataGridViewComboBoxCell) grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            grid.CellValueChanged += (_, e) => { if (e.RowIndex >= 0 && e.ColumnIndex is CName or CValue) CommitArg(slot, e.RowIndex); };
            grid.CellContentClick += (_, e) => { if (e.RowIndex >= 0 && e.ColumnIndex is CAct1 or CAct2) Act(slot, e.RowIndex, e.ColumnIndex); };
            page.Controls.Add(grid);
            page.Controls.Add(note);
            page.Controls.Add(top);
            tabs.TabPages.Add(page);
            names[s] = cb; grids[s] = grid; notes[s] = note;
        }
        Enabled = false;
    }

    /// <summary>Text is being typed, which a refresh would throw away (or a cell is being stored, which refreshes itself).</summary>
    public bool Typing => committing || names.Any(n => n.ContainsFocus && n.Text.Trim() != (rec?.ScriptName(Array.IndexOf(names, n)) ?? ""))
        || grids.Any(g => g.EditingControl != null && g.IsCurrentCellDirty);

    public void Bind(StageRecord? r)
    {
        rec = r;
        loading = true;
        try
        {
            Enabled = r != null;
            for (int s = 0; s < StageRecord.ScriptCount; s++) BindSlot(s);
        }
        finally { loading = false; }
    }

    void BindSlot(int s)
    {
        var script = rec?.ScriptName(s) ?? "";
        var def = ScriptDefs.Current.Find(script);
        names[s].Text = script;
        tabs.TabPages[s].Text = script.Length == 0 ? $"Script {s + 1}" : script;
        notes[s].Text = def?.Note ?? "";
        notes[s].Visible = notes[s].Text.Length > 0;
        rowArg[s] = RowOrder(rec, s, def);
        var grid = grids[s];
        for (int row = 0; row < StageRecord.ArgCount; row++)
        {
            var (n, v) = rec != null ? rec.Arg(s, rowArg[s][row]) : ("", 0.0);
            var d = n.Length > 0 ? ScriptDefs.Current.Arg(script, n) : null;
            var cells = grid.Rows[row].Cells;
            Set(cells[CName], n);
            BindValue(s, row, n, v, d);
            var (info, bad) = n.Length == 0 ? ("", false) : Info(s, d, def, v);
            Set(cells[CInfo], info);
            cells[CInfo].Style.ForeColor = bad ? Color.Firebrick : SystemColors.GrayText;
            cells[CName].ToolTipText = cells[CValue].ToolTipText = cells[CInfo].ToolTipText = d?.Note ?? "";
            string a1 = d?.Unit switch { "ref" => "Pick", "seq" => SeqAnime(s, d).Length > 0 ? "..." : "", "demo" => DemoDatabase.Names.Count > 0 ? "..." : "", "degrees" => "...", _ => "" };
            BindButton(grid, row, CAct1, a1);
            BindButton(grid, row, CAct2, d?.RefId(v) is { } id && FindRecord(id) != null ? "Go" : "");
        }
    }

    /// <summary>Defined arguments in their defined order, then the record's others, then free slots. Storage order is left alone.</summary>
    public static int[] RowOrder(StageRecord? r, int s, ScriptDef? def)
    {
        int Rank(int i)
        {
            var n = r?.Arg(s, i).Name ?? "";
            if (n.Length == 0) return 2000;
            int k = def?.Args.FindIndex(a => a.Name == n) ?? -1;
            return k >= 0 ? k : 1000;
        }
        return Enumerable.Range(0, StageRecord.ArgCount).OrderBy(Rank).ToArray();      // stable
    }

    static void Set(DataGridViewCell c, object v) { if (!Equals(c.Value, v)) c.Value = v; }
    static string Num(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    void BindValue(int s, int row, string name, double v, ArgDef? d)
    {
        var grid = grids[s];
        var choices = new List<string>();
        bool tick = d is { Type: "bool" } && v is 0 or 1;
        if (d is { Type: "enum" }) choices = d.Options.Select(o => $"{Num(o.Value)} - {o.Label}").ToList();
        else if (d is { Unit: "seq" } && EditorContext.Assets is { } assets && SeqAnime(s, d) is { Length: > 0 } anime)
            choices = assets.SeqIds(anime).Select(q => q.ToString()).Concat(d.Allow.Select(a => $"{Num(a.Value)} - {a.Label}")).ToList();
        object shown = name.Length == 0 ? "" : tick ? v == 1 : Num(v);
        if (choices.Count > 0)
        {
            // a value outside the list is shown and kept
            var match = choices.FirstOrDefault(c => Parse(c) == v);
            if (match == null) choices.Insert(0, match = Num(v));
            shown = match;
        }
        var cell = grid.Rows[row].Cells[CValue];
        if (choices.Count > 0)
        {
            if (cell is not DataGridViewComboBoxCell cb || !cb.Items.Cast<string>().SequenceEqual(choices))
            {
                var fresh = new DataGridViewComboBoxCell { DisplayStyle = DataGridViewComboBoxDisplayStyle.ComboBox, FlatStyle = FlatStyle.Flat };
                fresh.Items.AddRange(choices.Cast<object>().ToArray());
                fresh.Value = shown;
                grid[CValue, row] = fresh;
                return;
            }
        }
        else if (tick != cell is DataGridViewCheckBoxCell || cell is DataGridViewComboBoxCell)
            grid[CValue, row] = cell = tick ? new DataGridViewCheckBoxCell() : new DataGridViewTextBoxCell();
        Set(cell, shown);
    }

    static void BindButton(DataGridView grid, int row, int col, string text)
    {
        var cell = grid[col, row];
        if (text.Length > 0 != cell is DataGridViewButtonCell)
            grid[col, row] = cell = text.Length > 0 ? new DataGridViewButtonCell() : new DataGridViewTextBoxCell();
        Set(cell, text);
    }

    (string Text, bool Bad) Info(int s, ArgDef? d, ScriptDef? script, double v)
    {
        if (d == null) return (script != null ? "not used by this script" : "", false);
        if (d.Special(v) is { } special) return (special, false);
        if (d.Problem(v) is { } problem) return (problem, true);
        switch (d.Unit)
        {
            case "ref":
                if (d.RefId(v) is not { } id) return ("no object", true);
                return FindRecord(id) is { } r ? (r.Label, false) : ($"no object {id} in this stage", true);
            case "demo":
                if (DemoDatabase.Names.Count == 0) return ("demo", false);
                return DemoDatabase.Names.TryGetValue((int)Math.Clamp(v, int.MinValue, int.MaxValue), out var demo) ? (demo, false) : ("unknown demo", true);
            case "seq":
                var anime = SeqAnime(s, d);
                if (anime.Length == 0) return ("sequence", false);
                return EditorContext.Assets is { } a && !a.SeqIds(anime).Contains((int)Math.Clamp(v, int.MinValue, int.MaxValue)) ? ($"{anime} has no such sequence", true) : ($"of {anime}", false);
            case "percent": return ("%", false);
            case "world": return ("units", false);
            default: return (d.Unit, false);
        }
    }

    /// <summary>The anime a sequence argument plays on; "" if the object is missing or has none.</summary>
    string SeqAnime(int s, ArgDef d) => rec != null ? ScriptGizmos.Target(rec, s, d.Of, FindRecord)?.AnimeName ?? "" : "";

    void Edit(string what, Action<StageRecord> a) { if (rec != null && EditCallback != null) EditCallback(rec, what, a); }

    /// <summary>Grid cells can't be replaced while the grid is still handling its own event.</summary>
    void Rebind()
    {
        if (IsHandleCreated) BeginInvoke(() => { if (!IsDisposed) Bind(rec); });
        else Bind(rec);
    }

    void CommitName(int s)
    {
        if (loading || rec == null) return;
        var v = names[s].Text.Trim();
        if (v == rec.ScriptName(s)) return;
        bool empty = rec.ScriptName(s).Length == 0 && Enumerable.Range(0, StageRecord.ArgCount).All(i => rec.Arg(s, i).Name.Length == 0);
        try { Edit($"Script {s + 1} name", x => { x.SetScriptName(s, v); if (empty) AddArgs(x, s); }); }
        catch (Exception ex) { MessageBox.Show(ex.Message); }
        Bind(rec);
    }

    static double? Parse(string s)
    {
        int cut = s.IndexOf(" - ", StringComparison.Ordinal);
        return double.TryParse(cut >= 0 ? s[..cut] : s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
    }

    void CommitArg(int s, int row)
    {
        if (loading || rec == null) return;
        int i = rowArg[s][row];
        var n = (grids[s][CName, row].Value as string ?? "").Trim();
        var raw = grids[s][CValue, row].Value;
        var text = raw is bool b ? (b ? "1" : "0") : (raw as string ?? "").Trim();
        double v = 0;
        if (n.Length > 0 && text.Length > 0)
        {
            if (Parse(text) is not { } parsed) { MessageBox.Show($"'{text}' is not a number"); Rebind(); return; }
            v = parsed;
        }
        var cur = rec.Arg(s, i);
        if (cur.Name != n || n.Length > 0 && cur.Value != v)
        {
            committing = true;
            try { Edit($"Script {s + 1} arg {n}", x => x.SetArg(s, i, n, v)); }
            catch (Exception ex) { MessageBox.Show(ex.Message); }
            finally { committing = false; }
        }
        Rebind();
    }

    void Act(int s, int row, int col)
    {
        if (rec == null) return;
        var r = rec;
        int i = rowArg[s][row];
        var (name, v) = r.Arg(s, i);
        if (name.Length == 0 || ScriptDefs.Current.Arg(r.ScriptName(s), name) is not { } d) return;
        void Put(double value)
        {
            if (r.Arg(s, i).Name == name) EditCallback?.Invoke(r, $"Script {s + 1} arg {name}", x => x.SetArg(s, i, name, value));
            if (rec == r) Rebind();
        }
        if (col == CAct2) { if (d.RefId(v) is { } id) GoTo?.Invoke(id); return; }
        switch (d.Unit)
        {
            case "ref": PickRecord?.Invoke(target => { if (target != null) Put(target.Id); }); break;
            case "demo": if (DemoDialog.Choose(this, (int)v) is { } demo) Put(demo); break;
            case "degrees": if (AngleDialog.Choose(this, v, r, ScriptDefs.Current.Find(r.ScriptName(s))?.Gizmos.FirstOrDefault(g => g.Type == "rotation" && g.Angle == name)) is { } angle) Put(angle); break;
            case "seq":
                if (EditorContext.Assets is not { } assets || EditorContext.Sprites is not { } sprites || SeqAnime(s, d) is not { Length: > 0 } anime) break;
                using (var dlg = new AnimePicker(assets, sprites, anime, (int)v, lockAnime: true))
                    if (dlg.ShowDialog(this) == DialogResult.OK && dlg.SelectedAnime != null) Put(dlg.SelectedSeq);
                break;
        }
    }

    /// <summary>Add the arguments the script's definition lists and the slot lacks.</summary>
    public static void AddArgs(StageRecord x, int s)
    {
        if (ScriptDefs.Current.Find(x.ScriptName(s)) is not { } def) return;
        var existing = Enumerable.Range(0, StageRecord.ArgCount).Select(i => x.Arg(s, i).Name).ToHashSet();
        int slot = 0;
        foreach (var a in def.Args.Where(a => !existing.Contains(a.Name)))
        {
            while (slot < StageRecord.ArgCount && x.Arg(s, slot).Name.Length > 0) slot++;
            if (slot >= StageRecord.ArgCount) break;
            x.SetArg(s, slot, a.Name, a.Default);
        }
    }

    void FillKnownArgs(int s)
    {
        if (rec == null) return;
        var name = names[s].Text.Trim();
        if (ScriptDefs.Current.Find(name) is not { Args.Count: > 0 }) { MessageBox.Show($"No arguments known for '{name}'."); return; }
        Edit($"Script {s + 1} add args", x =>
        {
            if (x.ScriptName(s) != name) x.SetScriptName(s, name);
            AddArgs(x, s);
        });
        Bind(rec);
    }

    void ClearSlot(int s)
    {
        if (rec == null) return;
        Edit($"Clear script {s + 1}", x =>
        {
            x.SetScriptName(s, "");
            for (int i = 0; i < StageRecord.ArgCount; i++) x.SetArg(s, i, "", 0);
        });
        Bind(rec);
    }
}

/// <summary>Searchable list of the game's demos.</summary>
static class DemoDialog
{
    public static int? Choose(IWin32Window owner, int current)
    {
        using var f = new Form { Text = "Choose a demo", Width = 340, Height = 480, StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, ShowIcon = false };
        var search = new TextBox { Dock = DockStyle.Top, PlaceholderText = "search..." };
        var list = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false };
        var ok = new Button { Text = "OK", Dock = DockStyle.Bottom, DialogResult = DialogResult.OK };
        var all = DemoDatabase.Names.OrderBy(d => d.Key).Select(d => (d.Key, Text: $"{d.Key} - {d.Value}")).ToList();
        var shown = all;
        void Fill()
        {
            shown = all.Where(d => d.Text.Contains(search.Text.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            list.BeginUpdate();
            list.Items.Clear();
            list.Items.AddRange(shown.Select(d => (object)d.Text).ToArray());
            list.SelectedIndex = shown.FindIndex(d => d.Key == current);
            list.EndUpdate();
        }
        search.TextChanged += (_, _) => Fill();
        list.DoubleClick += (_, _) => { if (list.SelectedIndex >= 0) f.DialogResult = DialogResult.OK; };
        f.Controls.Add(list); f.Controls.Add(search); f.Controls.Add(ok);
        f.AcceptButton = ok;
        Fill();
        return f.ShowDialog(owner) == DialogResult.OK && list.SelectedIndex >= 0 ? shown[list.SelectedIndex].Key : null;
    }
}

/// <summary>A dial and a number.</summary>
static class AngleDialog
{
    /// <param name="g">says where 0 points and which way is positive; null = right, clockwise</param>
    public static double? Choose(IWin32Window owner, double current, StageRecord r, GizmoDef? g)
    {
        double zero = g != null ? ScriptGizmos.ZeroAngle(r, g) : 0, scale = g?.Scale ?? 1;
        using var f = new Form { Text = "Angle", ClientSize = new Size(200, 250), FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, ShowIcon = false };
        var number = new NumericUpDown { Dock = DockStyle.Bottom, Minimum = -100000, Maximum = 100000, DecimalPlaces = current == Math.Floor(current) ? 0 : 2 };
        number.Value = (decimal)Math.Clamp(current, -100000, 100000);
        var ok = new Button { Text = "OK", Dock = DockStyle.Bottom, DialogResult = DialogResult.OK };
        var dial = new PictureBox { Dock = DockStyle.Fill, BackColor = Color.White };
        dial.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float cx = dial.Width / 2f, cy = dial.Height / 2f, rad = Math.Min(cx, cy) - 10;
            e.Graphics.DrawEllipse(Pens.Gray, cx - rad, cy - rad, rad * 2, rad * 2);
            double a = (zero + (double)number.Value * scale) * Math.PI / 180;
            using var pen = new Pen(Color.Firebrick, 3);
            e.Graphics.DrawLine(pen, cx, cy, cx + (float)Math.Cos(a) * rad, cy + (float)Math.Sin(a) * rad);
        };
        void Turn(object? _, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            double deg = Math.Atan2(e.Y - dial.Height / 2.0, e.X - dial.Width / 2.0) * 180 / Math.PI;
            int step = (Control.ModifierKeys & Keys.Shift) != 0 ? 1 : 15;
            double now = zero + (double)number.Value * scale;
            double near = (now + Math.IEEERemainder(deg - now, 360) - zero) / scale;        // keeps full turns
            number.Value = (decimal)Math.Clamp(Math.Round(near / step) * step, -100000, 100000);
        }
        dial.MouseDown += Turn; dial.MouseMove += Turn;
        number.ValueChanged += (_, _) => dial.Invalidate();
        f.Controls.Add(dial); f.Controls.Add(number); f.Controls.Add(ok);
        f.AcceptButton = ok;
        return f.ShowDialog(owner) == DialogResult.OK ? (double)number.Value : null;
    }
}
