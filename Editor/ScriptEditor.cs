using System.Globalization;
using System.Text.RegularExpressions;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

/// <summary>Edits the 3 script slots (name + 20 named f64 args) of one record.</summary>
public sealed class ScriptEditor : UserControl
{
    readonly TabControl tabs = new() { Dock = DockStyle.Fill };
    readonly ComboBox[] names = new ComboBox[StageRecord.ScriptCount];
    readonly DataGridView[] grids = new DataGridView[StageRecord.ScriptCount];
    StageRecord? rec;
    bool loading;
    public Action<StageRecord, string, Action<StageRecord>>? EditCallback;

    static Dictionary<string, List<string>>? knownScripts;
    public static Dictionary<string, List<string>> KnownScripts => knownScripts ??= ScanScripts();

    public ScriptEditor()
    {
        Controls.Add(tabs);
        for (int s = 0; s < StageRecord.ScriptCount; s++)
        {
            int slot = s;
            var page = new TabPage($"Script {s + 1}");
            var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 32, WrapContents = false };
            var cb = new ComboBox { Width = 220, DropDownStyle = ComboBoxStyle.DropDown, AutoCompleteMode = AutoCompleteMode.SuggestAppend, AutoCompleteSource = AutoCompleteSource.ListItems };
            cb.Items.AddRange(KnownScripts.Keys.OrderBy(k => k).Cast<object>().ToArray());
            cb.Validated += (_, _) => CommitName(slot);
            cb.SelectionChangeCommitted += (_, _) => BeginInvoke(() => CommitName(slot));
            var fill = new Button { Text = "Add known args", AutoSize = true };
            fill.Click += (_, _) => FillKnownArgs(slot);
            var clear = new Button { Text = "Clear slot", AutoSize = true };
            clear.Click += (_, _) => ClearSlot(slot);
            top.Controls.AddRange(new Control[] { new Label { Text = "Script:", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, cb, fill, clear });
            var grid = new DataGridView
            {
                Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersWidth = 40,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.CellSelect,
            };
            grid.Columns.Add("name", "Arg name");
            grid.Columns.Add("value", "Value");
            for (int i = 0; i < StageRecord.ArgCount; i++) { grid.Rows.Add("", ""); grid.Rows[i].HeaderCell.Value = i.ToString(); }
            grid.CellEndEdit += (_, e) => CommitArg(slot, e.RowIndex);
            page.Controls.Add(grid);
            page.Controls.Add(top);
            tabs.TabPages.Add(page);
            names[s] = cb; grids[s] = grid;
        }
        Enabled = false;
    }

    public void Bind(StageRecord? r)
    {
        rec = r;
        loading = true;
        Enabled = r != null;
        for (int s = 0; s < StageRecord.ScriptCount; s++)
        {
            names[s].Text = r?.ScriptName(s) ?? "";
            for (int i = 0; i < StageRecord.ArgCount; i++)
            {
                var (n, v) = r != null ? r.Arg(s, i) : ("", 0.0);
                grids[s].Rows[i].Cells[0].Value = n;
                grids[s].Rows[i].Cells[1].Value = n.Length > 0 ? v.ToString("R", CultureInfo.InvariantCulture) : "";
            }
            tabs.TabPages[s].Text = string.IsNullOrEmpty(names[s].Text) ? $"Script {s + 1}" : names[s].Text;
        }
        loading = false;
    }

    void Edit(string what, Action<StageRecord> a) { if (rec != null && EditCallback != null) EditCallback(rec, what, a); }

    void CommitName(int s)
    {
        if (loading || rec == null) return;
        var v = names[s].Text.Trim();
        if (v == rec.ScriptName(s)) return;
        try { Edit($"Script {s + 1} name", x => x.SetScriptName(s, v)); }
        catch (Exception ex) { MessageBox.Show(ex.Message); }
        Bind(rec);
    }

    void CommitArg(int s, int i)
    {
        if (loading || rec == null) return;
        var n = (grids[s].Rows[i].Cells[0].Value as string ?? "").Trim();
        var vs = (grids[s].Rows[i].Cells[1].Value as string ?? "").Trim();
        double v = 0;
        if (n.Length > 0 && vs.Length > 0 && !double.TryParse(vs, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
        {
            MessageBox.Show($"'{vs}' is not a number"); Bind(rec); return;
        }
        var cur = rec.Arg(s, i);
        if (cur.Name == n && (n.Length == 0 || cur.Value == v)) return;
        try { Edit($"Script {s + 1} arg {n}", x => x.SetArg(s, i, n, v)); }
        catch (Exception ex) { MessageBox.Show(ex.Message); }
        Bind(rec);
    }

    void FillKnownArgs(int s)
    {
        if (rec == null) return;
        var name = names[s].Text.Trim();
        if (!KnownScripts.TryGetValue(name, out var args) || args.Count == 0) { MessageBox.Show($"No arguments found for '{name}'."); return; }
        var existing = Enumerable.Range(0, StageRecord.ArgCount).Select(i => rec.Arg(s, i).Name).ToHashSet();
        var missing = args.Where(a => !existing.Contains(a)).ToList();
        Edit($"Script {s + 1} add args", x =>
        {
            if (x.ScriptName(s) != name) x.SetScriptName(s, name);
            int slot = 0;
            foreach (var a in missing)
            {
                while (slot < StageRecord.ArgCount && x.Arg(s, slot).Name.Length > 0) slot++;
                if (slot >= StageRecord.ArgCount) break;
                x.SetArg(s, slot, a, 0);
            }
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

    /// <summary>Gimmick script names (top-level .lua files) and the arg.X fields each one reads.</summary>
    static Dictionary<string, List<string>> ScanScripts()
    {
        var d = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        try
        {
            if (!Directory.Exists(GamePaths.ScriptDir)) return d;
            var rx = new Regex(@"\barg\.([A-Za-z_]\w*)");
            foreach (var f in Directory.GetFiles(GamePaths.ScriptDir, "*.lua"))
            {
                var text = File.ReadAllText(f);
                var args = rx.Matches(text).Select(m => m.Groups[1].Value).Distinct().ToList();
                d[Path.GetFileNameWithoutExtension(f)] = args;
            }
        }
        catch { }
        return d;
    }
}
