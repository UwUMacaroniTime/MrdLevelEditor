using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

/// <summary>Changes to names and groups. Each can be undone with <see cref="Capture"/>.</summary>
public static class GroupOps
{
    /// <summary>Remembers all names and groups now; calling the result puts them back.</summary>
    public static Action Capture(Companion c, StageFile st)
    {
        var recs = st.Records.Select(r => (r, Name: c.NameOf(r), Group: c.GroupOf(r))).ToList();
        var groups = c.LiveGroups(st).Select(g => (g, g.Name, g.Color, g.Parent)).ToList();
        return () =>
        {
            foreach (var (g, name, color, parent) in groups) { g.Name = name; g.Color = color; g.Parent = parent; }
            foreach (var (r, name, group) in recs) { c.SetName(r, name); c.SetGroup(r, group); }
        };
    }

    /// <summary>The group an object belongs to as seen from inside <paramref name="within"/> (null = from outside every group).</summary>
    static ObjectGroup? Unit(Companion c, StageRecord r, ObjectGroup? within)
    {
        ObjectGroup? best = null;
        foreach (var g in c.GroupOf(r)?.Chain() ?? Enumerable.Empty<ObjectGroup>()) { if (g == within) break; best = g; }
        return best;
    }

    /// <summary>Put objects in a new group. Groups that are wholly included are nested in it; others lose the chosen members.</summary>
    public static ObjectGroup? Group(Companion c, StageFile st, IReadOnlyCollection<StageRecord> sel, ObjectGroup? within, string? name = null)
    {
        var recs = sel.Where(r => r.Id > 2).ToHashSet();
        if (recs.Count == 0) return null;
        if (within != null && recs.Any(r => !c.IsIn(r, within))) within = null;
        var g = c.NewGroup(st, name, within);
        var units = recs.Select(r => Unit(c, r, within)).Where(u => u != null).Distinct().ToList();
        var whole = units.Where(u => c.Members(st, u!).All(recs.Contains)).ToHashSet();
        foreach (var r in recs)
            if (Unit(c, r, within) is not { } u || !whole.Contains(u)) c.SetGroup(r, g);
        foreach (var u in whole) u!.Parent = g;
        return g;
    }

    /// <summary>Dissolve the groups these objects are selected as; what was inside moves one level out.</summary>
    public static int Ungroup(Companion c, StageFile st, IReadOnlyCollection<StageRecord> sel, ObjectGroup? within)
    {
        var gone = sel.Select(r => Unit(c, r, within)).Where(u => u != null).Select(u => u!).ToHashSet();
        foreach (var g in gone) Dissolve(c, st, g);
        return gone.Count;
    }

    public static void Dissolve(Companion c, StageFile st, ObjectGroup g)
    {
        var inner = c.LiveGroups(st).Where(x => x.Parent == g).ToList();
        foreach (var r in st.Records) if (c.GroupOf(r) == g) c.SetGroup(r, g.Parent);
        foreach (var x in inner) x.Parent = g.Parent;
    }

    /// <summary>Move objects out of their innermost group.</summary>
    public static int RemoveFromGroup(Companion c, IEnumerable<StageRecord> sel)
    {
        int n = 0;
        foreach (var r in sel) if (c.GroupOf(r) is { } g) { c.SetGroup(r, g.Parent); n++; }
        return n;
    }
}
