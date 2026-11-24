using System.Drawing;
using System.Drawing.Imaging;
using System.Text;
using MrdLevelEditor.Editor;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor;

/// <summary>`MrdLevelEditor.exe --selftest STAGE OUTDIR` : non-interactive checks, results in OUTDIR\selftest.log.</summary>
static class SelfTest
{
    public static int Run(string stagePath, string outDir)
    {
        Directory.CreateDirectory(outDir);
        var log = new StringBuilder();
        void L(string s) { log.AppendLine(s); }
        int failures = 0;
        try
        {
            // 1. stage round trip
            var st = StageFile.Load(stagePath);
            L($"loaded {stagePath}: {st.Records.Count} records, stage {st.StageNumber}");
            var raw = st.Raw();
            foreach (var ext in new[] { ".dat", ".dec" })
            {
                var p = Path.Combine(outDir, "roundtrip" + ext);
                st.Save(p);
                var back = StageFile.Load(p).Raw();
                bool ok = back.AsSpan().SequenceEqual(raw);
                L($"round trip {ext}: {(ok ? "OK" : "MISMATCH")} ({new FileInfo(p).Length} bytes)");
                if (!ok) failures++;
            }
            // edit + save + reload keeps the edit and nothing else
            var copy = StageFile.Load(stagePath);
            var target = copy.Records.First(r => r.Id > 2);
            target.X += 1234; target.SetScriptName(2, "Spring"); target.SetArg(2, 0, "power", 3.5);
            var ep = Path.Combine(outDir, "edited.dat");
            copy.Save(ep);
            var re = StageFile.Load(ep);
            int diffs = 0;
            for (int i = 0; i < re.Records.Count; i++)
                if (!re.Records[i].Data.AsSpan().SequenceEqual(i == copy.Records.IndexOf(target) ? target.Data : st.Records[i].Data)) diffs++;
            var t2 = re.Records[copy.Records.IndexOf(target)];
            bool editOk = diffs == 0 && t2.ScriptName(2) == "Spring" && t2.Arg(2, 0) == ("power", 3.5);
            L($"edit/save/reload: {(editOk ? "OK" : "FAIL")} (records differing unexpectedly: {diffs})");
            if (!editOk) failures++;

            failures += TestView(L);
            failures += TestPicking(L, new AssetLibrary());
            failures += TestAnimation(L, new AssetLibrary(), outDir);
            failures += TestEditing(L, lib: new AssetLibrary(), outDir);

            // 2. texture decode vs Python-decoded cache
            var ps = new PsFs(GamePaths.AnimeDat);
            var fad = new Fad(ps, "anime.fad");
            var seen = new HashSet<(int, int)>();
            foreach (var (e, idx) in fad.Textures.Select((e, i) => (e, i)))
            {
                var head = fad.Read(e.Offset, 0x100);
                int p = Encoding.ASCII.GetString(head).IndexOf("NMPLTEX1", StringComparison.Ordinal);
                if (p < 0) continue;
                var key = (BitConverter.ToUInt16(head, p + 0x14), BitConverter.ToUInt16(head, p + 0x16));
                if (!seen.Add(key)) continue;
                string stem = e.Name.Contains('.') ? e.Name[..e.Name.LastIndexOf('.')] : e.Name;
                string cached = Path.Combine(GamePaths.TextureCache, $"anime_{idx:0000}_{stem}.png");
                using var bmp = Nltx.Decode(fad.Blob(e));
                bmp.Save(Path.Combine(outDir, $"tex_fmt{key.Item1}_{key.Item2:x}.png"), ImageFormat.Png);
                if (File.Exists(cached))
                {
                    using var refb = new Bitmap(cached);
                    double err = MeanAbsDiff(bmp, refb);
                    L($"texture {e.Name} fmt {key.Item1}/0x{key.Item2:x} {bmp.Width}x{bmp.Height}: mean abs diff vs python = {err:0.###}");
                    if (err > 2.0) failures++;
                }
                else L($"texture {e.Name} fmt {key.Item1}/0x{key.Item2:x}: decoded (no python reference)");
            }

            // 3. sprite rendering
            var lib = new AssetLibrary();
            foreach (var (name, seq) in new[] { ("mt0400", 150), ("gi1030", 0), ("0000", 0), ("gi3010", 10), ("mt0100", 3000) })
            {
                var si = lib.Render(name, seq);
                if (si == null) { L($"render {name}:{seq}: nothing"); failures++; continue; }
                using (var b = si.Surface.ToBitmap(SpriteImage.PreviewBack, 4096)) b.Save(Path.Combine(outDir, $"sprite_{name}_{seq}.png"), ImageFormat.Png);
                L($"render {name}:{seq}: {si.Width:0}x{si.Height:0} (res {si.Resolution:0.###}) origin ({si.OriginX:0},{si.OriginY:0}) mips {si.Surface.Levels.Count}");
            }
        }
        catch (Exception ex) { L("EXCEPTION " + ex); failures++; }
        L(failures == 0 ? "ALL OK" : $"{failures} FAILURE(S)");
        File.WriteAllText(Path.Combine(outDir, "selftest.log"), log.ToString());
        return failures == 0 ? 0 : 1;
    }

    /// <summary>Evaluate every sequence of every anime at several times, plus known values.</summary>
    static int TestAnimation(Action<string> L, AssetLibrary lib, string outDir)
    {
        int bad = 0;
        void Check(string what, bool ok) { L($"anime: {what}: {(ok ? "OK" : "FAIL")}"); if (!ok) bad++; }
        static bool Near(float a, float b) => Math.Abs(a - b) < 0.001f;
        Check("easing", Near(Anime.Ease(2, 0, .25f), .25f) && Near(Anime.Ease(3, 10, .5f), .75f) && Near(Anime.Ease(4, 10, .5f), .25f) && Anime.Ease(1, 0, .9f) == 0
            && Near(Anime.Ease(5, 3, 0), 0) && Near(Anime.Ease(5, 3, 1), 1) && Near(Anime.Ease(6, 3, 0), 0) && Near(Anime.Ease(6, 3, 1), 1));
        var intro = new Anime.Seq(0, 50, new Anime.Segment[] { new(10, 1, 0), new(30, 2, 0), new(50, 8, 0) });
        Check("loop with intro", intro.Loop == (10, 30) && Near(intro.At(5), 5) && Near(intro.At(31), 11) && Near(intro.At(50), 10));
        Check("one-shot holds", Near(new Anime.Seq(0, 20, new Anime.Segment[] { new(20, 8, 0) }).At(99), 20));
        var sp = lib.GetAnime("gi3010")!;
        Check("nested anime (gi3010:10 shows its seq 9000)", lib.Evaluate(sp, 10, 5).Count > 0);
        float Tri(float t) { var m = lib.Evaluate(sp, 9000, t)[0].M; return m.M11; }
        Check("it moves and loops", !Near(Tri(0), Tri(10)) && Near(Tri(3), Tri(23)));

        // stills show the loop start: find a looping sequence with an intro whose size differs there
        int intros = 0, moved = 0, wrong = 0;
        foreach (var name in lib.AnimeNames)
            foreach (var (id, q) in lib.GetAnime(name)?.Seqs ?? new())
            {
                if (q.Loop is not { Start: > 0 } l) continue;
                intros++;
                var shown = lib.Evaluate(lib.GetAnime(name)!, id, l.Start).Where(i => (i.MeshColors ?? i.Colors).Any(c => c.W > 0)).ToList();
                var first = lib.Evaluate(lib.GetAnime(name)!, id, 0).Where(i => (i.MeshColors ?? i.Colors).Any(c => c.W > 0)).ToList();
                if (!AssetLibrary.Bounds(shown, out var lo, out var hi)) continue;
                if (AssetLibrary.Bounds(first, out var lo0, out _) && Near(lo.X, lo0.X) && Near(lo.Y, lo0.Y)) continue;
                if (moved++ >= 12) continue;
                var still = lib.Render(name, id);
                if (still == null || !Near(still.OriginX, -lo.X) || !Near(still.OriginY, -lo.Y)) wrong++;
            }
        Check($"stills show the loop start ({intros} loops with an intro, {moved} look different there)", moved > 0 && wrong == 0);
        int seqs = 0, moving = 0, empty = 0, wild = 0, missing = 0; var report = new List<string>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var name in lib.AnimeNames.OrderBy(n => n))
        {
            var a = lib.GetAnime(name);
            if (a == null) { Check($"{name} parses", false); continue; }
            foreach (var (id, q) in a.Seqs)
            {
                seqs++;
                string? first = null; bool changes = false, any = false;
                foreach (var t in new[] { 0f, q.Length * .3f, q.Length * .7f, q.Length + 7.5f, 500f })
                {
                    var items = lib.Evaluate(a, id, t);
                    if (AssetLibrary.Bounds(items, out var lo, out var hi))
                    {
                        any = true;
                        if (hi.X - lo.X > 20000 || hi.Y - lo.Y > 20000) { wild++; report.Add($"large {name}:{id} t={t}: {hi.X - lo.X:0} x {hi.Y - lo.Y:0}"); }
                        if (items.Any(i => !float.IsFinite(i.M.M11 + i.M.M12 + i.M.M31 + i.M.M32))) { missing++; report.Add($"bad number {name}:{id} t={t}"); }
                    }
                    var key = string.Join(";", items.Select(i => $"{i.Texture} {i.M} {i.Src} {i.Colors[0]} {i.MeshPoints?[0]}"));
                    if (first == null) first = key; else changes |= key != first;
                }
                if (changes) moving++;
                if (!any) { empty++; report.Add($"empty {name}:{id}"); }
            }
        }
        File.WriteAllLines(Path.Combine(outDir, "anime_survey.txt"), report);
        L($"anime: {seqs} sequences, {moving} animated, {empty} draw nothing, {wild} samples over 20000 units, {sw.ElapsedMilliseconds} ms");
        Check("all numbers finite", missing == 0);
        return bad;
    }

    /// <summary>Parallax maths and click selection on synthetic records.</summary>
    static int TestView(Action<string> L)
    {
        int bad = 0;
        void Check(string what, bool ok) { L($"view: {what}: {(ok ? "OK" : "FAIL")}"); if (!ok) bad++; }
        static bool Near(System.Numerics.Vector2 a, float x, float y) => Math.Abs(a.X - x) < 0.5f && Math.Abs(a.Y - y) < 0.5f;
        var db = MapDatabase.ForStage(501);
        Check("Map.dat row 501", db.CameraDistance == 1800 && db.LayerDepth.SequenceEqual(new[] { -30000, -10000, -6000, -3000, -1500, 0, 0, 500, 1000, 1400 }));

        var st = new StageFile();
        StageRecord Add(uint id, int layer, int x, int y)
        {
            var r = StageRecord.NewBlank(id, 501);
            r.Kind = 1; r.Layer = layer; r.X = x; r.Y = y;
            for (int i = 0; i < 4; i++) r.SetCorner(i, 0, 0);
            st.Records.Add(r); return r;
        }
        var anchor = Add(10, 5, 100, 200);
        var far = Add(20, 0, 0, 0); far.AnchorId = 10;
        var near = Add(30, 9, 0, 0); near.AnchorId = 10;
        var flat = Add(40, 0, 0, 0); flat.Flat = 1; flat.AnchorId = 10;
        var orphan = Add(50, 3, 0, 0); orphan.AnchorId = 999;
        var below = Add(60, 5, 5000, 5000);
        var above = Add(70, 5, 5000, 5000); above.ZOffset = 1;
        var other = Add(80, 5, 5300, 5000);
        var back = Add(90, 4, 5000, 5000); back.ZOffset = 5;
        var front = Add(95, 6, 5000, 5000);
        using var v = new Editor.MapView { Size = new Size(800, 600) };
        v.SetStage(st);
        v.SetView(1100, 1200, 1);
        Check("no shift in flat mode", v.ShiftOf(far) == default && v.ShiftOf(near) == default);
        v.Parallax = true;
        Check("layer 0", Near(v.ShiftOf(far), 1000 * 30000f / 31800, 1000 * 30000f / 31800));
        Check("layer 9", Near(v.ShiftOf(near), -3500, -3500));
        Check("layer 5 and flat stay", v.ShiftOf(anchor) == default && v.ShiftOf(flat) == default);
        Check("missing anchor = origin", Near(v.ShiftOf(orphan), 1100 * .625f, 1200 * .625f));
        v.Parallax = false;

        v.SetView(5000, 5000, 1);
        var c = new Point(400, 300);
        bool Sel(params StageRecord[] rs) => v.Selection.SetEquals(rs);
        void Only(params StageRecord[] rs) { v.Selection.Clear(); v.Selection.UnionWith(rs); }
        Only(); v.Press(c, false, false); Check("plain click picks topmost", Sel(front));
        Only(below); v.Press(c, false, false); Check("covered selection kept", Sel(below));
        Only(below, other); v.Press(c, false, false); Check("multi-selection kept", Sel(below, other));
        v.Release(); v.GizmoMode = GizmoMode.Select;
        Only(below); v.Press(c, false, false); Check("covered selection kept without gizmo", Sel(below));
        Only(below, other); v.Press(c, false, false); Check("multi-selection kept without gizmo", Sel(below, other));
        Only(above); v.Press(c, false, false); v.Press(c, false, true); Check("alt cycles without gizmo", Sel(below));
        v.Release(); v.GizmoMode = GizmoMode.Move;
        Only(other); v.Press(c, false, false); Check("click elsewhere picks topmost", Sel(front));
        Only(below); v.Press(c, true, false); Check("ctrl adds topmost", Sel(below, front));
        Only(above); v.Press(c, false, false); v.Press(c, false, true); Check("alt cycles on from the kept object", Sel(below));
        Only(far, below, back); v.Parallax = true;
        Check("entering parallax drops other layers", Sel(below));
        // cancel layer 4's and 6's shift by anchoring at the view centre, so they would be hit if pickable
        var atCentre = Add(100, 5, 5000, 5000); atCentre.ZOffset = -1; back.AnchorId = front.AnchorId = 100; v.RefreshOrder();
        Only(); v.Press(c, false, false); Check("parallax picks layer 5 only", Sel(above));
        return bad;
    }

    /// <summary>Click priority with faint sprites, and the hit kind filter.</summary>
    static int TestPicking(Action<string> L, AssetLibrary lib)
    {
        int bad = 0;
        void Check(string what, bool ok) { L($"pick: {what}: {(ok ? "OK" : "FAIL")}"); if (!ok) bad++; }
        var st = new StageFile();
        StageRecord Add(uint id, string anime, int seq, int z)
        {
            var r = StageRecord.NewBlank(id, 501);
            r.Kind = 6; r.HitKind = 0; r.AnimeName = anime; r.Seq = seq; r.ZOffset = z;
            for (int i = 0; i < 4; i++) r.SetCorner(i, 0, 0);
            st.Records.Add(r); return r;
        }
        var solid = Add(10, "mt0400", 150, 0);
        var shadow = Add(20, "mt0400", 150, 1); shadow.ColorA = 120;       // same picture on top, 47% opaque
        using var cache = new SpriteCache(lib);
        using var v = new MapView { Size = new Size(800, 600), Sprites = cache };
        v.SetStage(st);
        for (int i = 0; i < 200 && !cache.TryGet("mt0400", 150, out _); i++) Thread.Sleep(50);
        cache.TryGet("mt0400", 150, out var img);
        // a fully opaque pixel away from the position marker and the gizmo
        int px = -1, py = -1;
        for (int y = img!.Surface.Height / 2; y < img.Surface.Height && px < 0; y++)
            for (int x = img.Surface.Width / 2; x < img.Surface.Width; x++)
                if (img.Surface.Coverage(x, y) == 255) { px = x; py = y; break; }
        Check("test sprite has an opaque pixel", px >= 0);
        v.GizmoMode = GizmoMode.Select;
        v.SetView(px - img.OriginX + .5f, py - img.OriginY + .5f, 1);
        var c = new Point(400, 300);
        StageRecord? Click(StageRecord? selected, bool alt = false)
        {
            v.Selection.Clear(); if (selected != null) v.Selection.Add(selected);
            v.Press(c, false, alt); v.Release();
            return v.Selection.Count == 1 ? v.Selection.First() : null;
        }
        Check("solid under a faint sprite is picked", Click(null) == solid);
        Check("a selected faint sprite doesn't block it", Click(shadow) == solid);
        Check("a selected solid one stays", Click(solid) == solid);
        Check("alt still reaches the faint one", Click(solid, alt: true) == shadow);
        shadow.ColorA = 255;
        Check("opaque again: topmost", Click(null) == shadow);
        Check("covered selection is checked first", Click(solid) == solid);
        shadow.ColorA = 120;
        v.PickAlpha = 25;
        Check("lower pick opacity restores it", Click(null) == shadow);
        v.PickAlpha = 191;
        solid.HitKind = 3; v.HitKindVisible[3] = false;
        Check("hidden hit kind isn't picked; faint alone still is", Click(null) == shadow);
        return bad;
    }

    /// <summary>Gizmo, area handles, copying and prefabs.</summary>
    static int TestEditing(Action<string> L, AssetLibrary lib, string outDir)
    {
        int bad = 0;
        void Check(string what, bool ok) { L($"edit: {what}: {(ok ? "OK" : "FAIL")}"); if (!ok) bad++; }
        var st = new StageFile();
        StageRecord Add(uint id, int kind, int x, int y, int w = 0, int h = 0)
        {
            var r = StageRecord.NewBlank(id, 501);
            r.Kind = kind; r.X = x; r.Y = y;
            r.SetCorner(0, 0, 0); r.SetCorner(1, 0, h); r.SetCorner(2, w, 0); r.SetCorner(3, w, h);
            st.Records.Add(r); return r;
        }
        var a = Add(10, 1, 0, 0); var b = Add(20, 1, 200, 0);
        var area = Add(30, 2, 3000, 0, 400, 400);
        var cam = Add(1, 0, 6000, 0, 400, 400); cam.Rotation = 90;
        using var v = new MapView { Size = new Size(800, 600), Snap = 16 };
        v.SetStage(st);
        List<(StageRecord R, byte[] Before)>? commit = null;
        v.EditCommitted += (e, _) => commit = e;
        void Only(params StageRecord[] rs) { v.Selection.Clear(); v.Selection.UnionWith(rs); }
        bool Drag(GizmoMode m, float cx, float cy, float z, int x0, int y0, int x1, int y1, bool shift = false, bool alt = false)
        {
            commit = null;
            v.GizmoMode = m; v.SetView(cx, cy, z);
            v.Press(new Point(400 + x0, 300 + y0), false, false);
            v.DragTo(new Point(400 + x1, 300 + y1), shift, alt);
            v.Release();
            return commit != null;
        }
        void Undo() { if (commit != null) foreach (var (r, before) in commit) before.CopyTo(r.Data, 0); }
        (int, int) Pos(StageRecord r) => (r.X, r.Y);
        bool Quad(StageRecord r, int l, int t, int rr, int bb) =>
            r.Corner(0) == (l, t) && r.Corner(1) == (l, bb) && r.Corner(2) == (rr, t) && r.Corner(3) == (rr, bb);

        var orig = (byte[])a.Data.Clone();
        foreach (var z in new[] { .05f, .5f, 2f })
        {
            Only(a); bool ok = Drag(GizmoMode.Move, 0, 0, z, 40, 0, 140, 55);
            int want = (int)MathF.Round(100 / z / 16) * 16;
            Check($"move X only, zoom {z}", ok && Pos(a) == (want, 0));
            Undo(); Check("undo restores bytes", a.Data.AsSpan().SequenceEqual(orig));
        }
        Only(a); Drag(GizmoMode.Move, 0, 0, 1, 0, 40, 70, 140); Check("move Y only", Pos(a) == (0, 96)); Undo();
        Only(a); Drag(GizmoMode.Move, 0, 0, 1, 0, 0, 33, 33, shift: true); Check("move both, shift", Pos(a) == (33, 33)); Undo();
        Only(a); Drag(GizmoMode.Rotate, 0, 0, 1, 62, 0, 5, 62); Check("rotate clockwise, 15 step", a.Rotation == 90 && Pos(a) == (0, 0)); Undo();
        Only(a, b); Drag(GizmoMode.Rotate, 100, 0, 1, 62, 0, 0, 62);
        Check("rotate group about its centre", Pos(a) == (100, -100) && Pos(b) == (100, 100) && a.Rotation == 90 && b.Rotation == 90); Undo();
        Only(a); Drag(GizmoMode.Scale, 0, 0, 1, 60, 0, 120, 0); Check("scale X", a.ScaleX == 200 && a.ScaleY == 100); Undo();
        Only(a); Drag(GizmoMode.Scale, 0, 0, 1, 60, 0, -60, 0); Check("scale flips", a.ScaleX == -100); Undo();
        Only(a); Drag(GizmoMode.Scale, 0, 0, 1, 60, 0, 0, 0); Check("scale never 0", a.ScaleX != 0); Undo();
        a.Rotation = 90;
        Only(a); Drag(GizmoMode.Scale, 0, 0, 1, 0, 60, 0, 120); Check("scale along own rotated X", a.ScaleX == 200 && a.ScaleY == 100); Undo();
        a.Rotation = 0;
        Only(a, b); Drag(GizmoMode.Scale, 100, 0, 1, 60, 0, 120, 0); Check("scale group", Pos(a) == (-100, 0) && Pos(b) == (300, 0) && a.ScaleX == 200 && b.ScaleX == 200); Undo();
        Only(a); Check("click beside the gizmo is not an edit", !Drag(GizmoMode.Move, 0, 0, 1, -60, -60, -20, -20));
        Only(a); v.SetView(0, 0, 1); v.GizmoMode = GizmoMode.Move;
        v.Press(new Point(440, 300), false, false); v.DragTo(new Point(540, 300), false, false); v.CancelDrag();
        Check("Esc restores", a.Data.AsSpan().SequenceEqual(orig));

        // area (3000,0) 400x400 seen at zoom 1 from its centre: edges at +-200
        Only(area); Drag(GizmoMode.Select, 3200, 200, 1, 200, 0, 264, 90); Check("drag right edge", Quad(area, 0, 0, 464, 400) && Pos(area) == (3000, 0)); Undo();
        Only(area); Drag(GizmoMode.Select, 3200, 200, 1, -200, -200, -232, -168); Check("drag top-left corner", Quad(area, -32, 32, 400, 400)); Undo();
        Only(area); Drag(GizmoMode.Select, 3200, 200, 1, 200, 0, 232, 0, alt: true); Check("alt resizes both sides", Quad(area, -32, 0, 432, 400)); Undo();
        Only(area); Drag(GizmoMode.Select, 3200, 200, 1, 200, 0, -390, 0); Check("clamped, never inverted", Quad(area, 0, 0, 16, 400)); Undo();
        Only(area); Drag(GizmoMode.Scale, 3200, 200, 1, 60, 0, 120, 0); Check("scale area about its centre", Quad(area, -200, 0, 600, 400) && area.ScaleX == 100); Undo();
        area.Rotation = 90;     // local +x now points down: local right edge is at world (3000..2600, 400)
        Only(area); Drag(GizmoMode.Select, 2800, 200, 1, 0, 200, 0, 264); Check("rotated area, local right edge", Quad(area, 0, 0, 464, 400)); Undo();
        area.Rotation = 0;
        area.SetCorner(3, 500, 450);
        Only(area); Drag(GizmoMode.Select, 3500, 450, 1, 0, 0, 32, 16); Check("free quad moves one corner", area.Corner(3) == (532, 466) && area.Corner(2) == (400, 0)); Undo();
        Only(cam); Drag(GizmoMode.Rotate, 6200, 200, 1, 62, 0, 0, 62); Check("camera area only moves", cam.Rotation == 90 && Pos(cam) == (6000 - 64, 0)); Undo();
        Only(cam); Drag(GizmoMode.Select, 6200, 200, 1, 200, 0, 232, 0); Check("camera area resizes unrotated", Quad(cam, 0, 0, 432, 400)); Undo();

        // copying
        var sensor = Add(40, 2, 100, 0, 10, 10);
        a.SetScriptName(0, "Enemy_010"); a.SetArg(0, 0, "sensorId", 40); a.SetArg(0, 1, "demoId", 40); a.SetArg(0, 2, "posID", 20); a.AnchorId = 40;
        var other = new StageFile(); other.Records.Add(StageRecord.NewBlank(100000, 777));
        var packed = RecordClipboard.Unpack(RecordClipboard.Pack(new[] { a, sensor }).Concat(new byte[3]).ToArray());
        var cp = RecordOps.Instantiate(other, packed, 5, 7);
        Check("copies get new unique IDs and the stage number", cp.Count == 2 && cp[0].Id != cp[1].Id && cp.All(r => r.Id != 100000 && r.Stage == 777));
        Check("inside references follow, outside ones stay", cp[0].Arg(0, 0).Value == cp[1].Id && cp[0].AnchorId == cp[1].Id && cp[0].Arg(0, 1).Value == 40 && cp[0].Arg(0, 2).Value == 20);
        Check("copies are offset, source unchanged", Pos(cp[0]) == (5, 7) && a.Id == 10 && Pos(a) == (0, 0));
        Check("id 1 and 2 are not copyable", RecordOps.Copyable(new[] { cam, a }).Count == 1);
        Check("truncated clipboard data is ignored", RecordClipboard.Unpack(new byte[] { 9, 0, 0, 0, 1 }).Count == 0);

        // prefabs
        var shipped = new PrefabLibrary(AppContext.BaseDirectory);
        // the defaults are embedded in the exe
        Check($"default prefabs load ({shipped.All.Count()})", shipped.All.Count() > 40);
        var target = new StageFile(); target.Records.Add(StageRecord.NewBlank(3, 501));
        foreach (var p in shipped.All)
        {
            var recs = RecordOps.Instantiate(target, p.Load(), 640, 320);
            target.Records.AddRange(recs);
            foreach (var r in recs)
                if (r.AnimeName.Length > 0 && lib.GetAnime(r.AnimeName) == null) Check($"{p.Name}: anime {r.AnimeName}", false);
                else if (r.AnimeName.Length > 0 && lib.Render(r.AnimeName, r.Seq) == null) L($"edit: note: {p.Name} ({r.AnimeName}:{r.Seq}) has no drawable sprite");
            if (!recs.All(r => r.SpawnOnLoad) || recs[0].X != 640 || recs[0].Y != 320) Check($"{p.Name}: placement", false);
        }
        var saved = Path.Combine(outDir, "prefabs.dat"); target.Save(saved);
        Check("placed prefabs survive save and reload", StageFile.Load(saved).Raw().AsSpan().SequenceEqual(target.Raw()));

        var dir = Path.Combine(outDir, "prefablib");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        var pl = new PrefabLibrary(dir);
        int n = pl.All.Count();
        a.X = 500;
        pl.Put(Prefab.From("Mine", "My prefabs", "", new[] { a, sensor }));
        var again = new PrefabLibrary(dir);
        var back = again.Find("mine")!.Load();
        Check("user prefab saved, relative to its first record", back.Count == 2 && Pos(back[0]) == (0, 0) && back[1].X == -400 && back[0].Arg(0, 0).Value == 40);
        again.Put(Prefab.From("Baseball", "X", "", new[] { a }));
        Check("user prefab overrides a default", again.All.Count() == n + 1 && again.Find("Baseball")!.Category == "X");
        again.Delete(again.Find("Goal")!);
        Check("default can be hidden", new PrefabLibrary(dir).Find("Goal") == null);
        again.RestoreDefaults();
        Check("and restored", new PrefabLibrary(dir).Find("Goal") != null);
        again.Edit(again.Find("Goal")!, "Finish", "X", "");
        Check("default can be renamed", new PrefabLibrary(dir) is var q && q.Find("Finish") != null && q.Find("Goal") == null);
        File.WriteAllText(Path.Combine(dir, "prefabs.json"), "{ broken");
        var broken = new PrefabLibrary(dir);
        Check("corrupt file is kept aside", broken.Warning != null && broken.All.Count() == n && Directory.GetFiles(dir, "*.bad").Length == 1);
        return bad;
    }

    static double MeanAbsDiff(Bitmap a, Bitmap b)
    {
        if (a.Width != b.Width || a.Height != b.Height) return 999;
        long sum = 0; int n = 0;
        for (int y = 0; y < a.Height; y += 7)
            for (int x = 0; x < a.Width; x += 7)
            {
                var p = a.GetPixel(x, y); var q = b.GetPixel(x, y);
                if (p.A < 8 && q.A < 8) { n++; continue; }
                sum += Math.Abs(p.R - q.R) + Math.Abs(p.G - q.G) + Math.Abs(p.B - q.B) + Math.Abs(p.A - q.A);
                n++;
            }
        return n == 0 ? 0 : sum / (double)n / 4;
    }
}
