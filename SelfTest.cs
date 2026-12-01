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
            failures += TestGif(L, new AssetLibrary(), outDir);
            failures += TestEditing(L, lib: new AssetLibrary(), outDir);
            failures += TestCompanion(L, outDir);
            failures += TestGroupsAndLayers(L);
            failures += TestScripts(L, outDir);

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

    /// <summary>GIF encoder round trip through GDI+, and exported sequences.</summary>
    static int TestGif(Action<string> L, AssetLibrary lib, string outDir)
    {
        int bad = 0;
        void Check(string what, bool ok) { L($"gif: {what}: {(ok ? "OK" : "FAIL")}"); if (!ok) bad++; }

        // noise fills the LZW table many times over; every length near the code-width steps is tried too
        var pal = new byte[768];
        for (int i = 0; i < 256; i++) { pal[i * 3] = (byte)i; pal[i * 3 + 1] = (byte)(255 - i); pal[i * 3 + 2] = (byte)(i * 7); }
        bool Same(int w, int h, List<byte[]> frames, bool transparent)
        {
            var ms = new MemoryStream();
            using var gif = new GifWriter(ms, w, h, pal, transparent);
            foreach (var f in frames) gif.Add(f, 2);
            gif.Finish();
            ms.Position = 0;
            using var img = new Bitmap(ms);
            if (img.GetFrameCount(FrameDimension.Time) != frames.Count) return false;
            for (int n = 0; n < frames.Count; n++)
            {
                img.SelectActiveFrame(FrameDimension.Time, n);
                using var copy = new Bitmap(img);
                for (int i = 0; i < w * h; i++)
                {
                    var c = copy.GetPixel(i % w, i / w); int v = frames[n][i];
                    if (v == 0 ? c.A != 0 : c.A != 255 || c.R != pal[v * 3] || c.G != pal[v * 3 + 1] || c.B != pal[v * 3 + 2]) return false;
                }
            }
            return true;
        }
        var rnd = new Random(1);
        byte[] Noise(int n, int lo) => Enumerable.Range(0, n).Select(_ => (byte)rnd.Next(lo, 256)).ToArray();
        var f0 = Noise(150 * 101, 1); var f1 = (byte[])f0.Clone();
        for (int i = 2000; i < 4000; i++) f1[i] = (byte)(1 + i % 5);
        Check("noise and partial frames", Same(150, 101, new() { f0, f1, f0 }, false));
        Check("every short length", Enumerable.Range(1, 800).All(n => Same(n, 1, new() { Noise(n, 1) }, false)));
        Check("transparent frames", Same(40, 30, new() { Noise(1200, 0).Select((b, i) => i % 40 < 9 ? (byte)0 : b).ToArray(), new byte[1200], Noise(1200, 0) }, true));

        var sp = lib.GetAnime("gi3010")!;
        var x = new GifExporter(lib, sp, 9000);
        Check($"loop found (every {x.Period} from {x.LoopStart})", x.Repeats && x.Seamless && x.Period == 20);
        int short_ = 0;
        foreach (int d in new[] { 2, 3, 5, 10 })
        {
            var s = x.Schedule(new GifOptions { Delay = d });
            if (s.Sum(q => q.Delay) != 33 || s.Any(q => q.Delay < d)) short_++;
        }
        Check("duration matches the game at every rate", short_ == 0);
        foreach (var o in new[] { new GifOptions { LongestSide = 200 }, new GifOptions { LongestSide = 200, Background = null } })
        {
            var path = Path.Combine(outDir, $"gi3010_9000{(o.Background == null ? "_t" : "")}.gif");
            x.Export(path, o);
            using var img = new Bitmap(path);
            Check($"export{(o.Background == null ? ", transparent" : "")}", img.Size == x.OutputSize(o) && Math.Max(img.Width, img.Height) == 200
                && img.GetFrameCount(FrameDimension.Time) > 1 && !File.Exists(path + ".part"));
        }
        using (var stop = new CancellationTokenSource())
        {
            stop.Cancel();
            var path = Path.Combine(outDir, "cancelled.gif");
            bool thrown = false;
            try { x.Export(path, new GifOptions(), null, stop.Token); } catch (OperationCanceledException) { thrown = true; }
            Check("cancelling leaves nothing behind", thrown && !File.Exists(path) && !File.Exists(path + ".part"));
        }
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
        Check("entering parallax keeps other layers", Sel(far, below, back));
        // cancel layer 4's and 6's shift by anchoring at the view centre, so they sit under the click
        var atCentre = Add(100, 5, 5000, 5000); atCentre.ZOffset = -1; back.AnchorId = front.AnchorId = 100; v.RefreshOrder();
        Only(); v.Press(c, false, false); Check("parallax picks other layers", Sel(front));
        v.DragTo(new Point(c.X + 32, c.Y), true, false); v.Release(); Check("parallax drags other layers", front.X == 5032 && front.Y == 5000);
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

    /// <summary>Script definitions, references, gizmos and the argument editor.</summary>
    static int TestScripts(Action<string> L, string outDir)
    {
        int bad = 0;
        void Check(string what, bool ok) { L($"script: {what}: {(ok ? "OK" : "FAIL")}"); if (!ok) bad++; }
        var dir = Path.Combine(outDir, "scriptdefs");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "script_defs.json");
        ScriptDefs Load(string json) { File.WriteAllText(file, json); return new ScriptDefs(dir); }

        var plain = new ScriptDefs(dir);
        Check($"defaults load without a warning ({plain.Names.Count()})", plain.Warning == null && plain.Names.Count() > 100);
        Check("no demo or library scripts offered", !plain.Names.Any(n => n.StartsWith("Demo_") || n.Contains('/') || n.EndsWith("Common")));
        var u = Load("""{ /* c */ "scripts": { "Mine": { "args": [ { "name": "a", "unit": "ref" }, ] }, "Goal": { "hidden": true }, "Spring": { "note": "x" } } }""");
        Check("user file adds, hides and replaces", u.Warning == null && u.Find("Mine")!.Arg("a")!.IsRef && !u.Names.Contains("Goal") && u.Find("Spring")!.Args.Count == 0 && u.Find("MoveFloor")!.Args.Count == 4);
        u = Load("{ broken");
        Check("broken user file warns and falls back", u.Warning != null && u.Names.Count() == plain.Names.Count());
        u = Load("""{ "scripts": { "A": { "args": 5 }, "B": { "args": [ { "name": "x", "unit": "future" }, { "name": "y", "type": "what" } ], "gizmos": [ { "type": "offset", "x": "nope" } ] }, "C": null } }""");
        Check("bad entries are skipped, the rest kept", u.Warning != null && u.Find("A") == null && u.Find("C") == null && u.Find("B") is { Args.Count: 1, Gizmos.Count: 0 } && u.Find("B")!.Args[0].Unit == "");

        // references
        var st = new StageFile();
        StageRecord Add(uint id, int x, int y, string script = "", params (string N, double V)[] args)
        {
            var r = StageRecord.NewBlank(id, 501);
            r.Kind = 1; r.X = x; r.Y = y;
            for (int i = 0; i < 4; i++) r.SetCorner(i, 0, 0);
            r.SetScriptName(0, script);
            for (int i = 0; i < args.Length; i++) r.SetArg(0, i, args[i].N, args[i].V);
            st.Records.Add(r); return r;
        }
        var target = Add(10, 500, 0);
        var maker = Add(20, 0, 0, "GimmickMaker", ("GimmickID", 10));
        var sensor = Add(30, 0, 0, "StateChangeSensor", ("gimmickId", 10), ("odd", 7));
        var ghost = Add(40, 0, 0, "Boss_Ghost", ("dataId", 10));
        var unknown = Add(50, 0, 0, "NotDefined", ("GIMMICKID", 10), ("other", 10));
        var none = Add(60, 0, 0, "AnimeChangeSensor", ("gimmick_1_id", 0), ("gimmick_2_id", 10), ("gimmick_2_seq", 3));
        IEnumerable<string> Refs(StageRecord r) => RecordOps.RefsOf(r).Select(x => x.Def.Name);
        Check("references by script and name", Refs(maker).SequenceEqual(new[] { "GimmickID" }) && Refs(sensor).SequenceEqual(new[] { "gimmickId" }) && !Refs(ghost).Any());
        Check("undefined scripts go by argument name", RecordOps.RefsOf(unknown).Count() == 1);
        Check("'none' is not a reference", Refs(none).SequenceEqual(new[] { "gimmick_2_id" }));
        RecordOps.ForEachRef(maker, _ => 99); RecordOps.ForEachRef(ghost, _ => 99);
        Check("replacing touches references only", maker.Arg(0, 0) == ("GimmickID", 99) && ghost.Arg(0, 0) == ("dataId", 10));
        maker.SetArg(0, 0, "GimmickID", 10);
        Check("sequence of another object", ScriptGizmos.Target(none, 0, "gimmick_2_id", id => id == 10 ? target : null) == target && ScriptGizmos.Target(none, 0, "gimmick_1_id", _ => target) == null && ScriptGizmos.Target(none, 0, "self", _ => null) == none);

        using var v = new MapView { Size = new Size(800, 600), Snap = 16 };
        v.SetStage(st);
        Check("incoming references", v.IncomingRefs(10).Select(x => x.From).ToHashSet().SetEquals(new[] { maker, sensor, unknown, none }));
        maker.SetArg(0, 0, "GimmickID", 30); v.RefreshOrder();
        Check("incoming follow an edit", !v.IncomingRefs(10).Any(x => x.From == maker) && v.IncomingRefs(30).Count == 1);
        maker.SetArg(0, 0, "GimmickID", 10); v.RefreshOrder();
        Check("and its undo", v.IncomingRefs(10).Any(x => x.From == maker));
        st.Records.Remove(sensor); v.RefreshOrder();
        Check("and deletion", !v.IncomingRefs(10).Any(x => x.From == sensor));

        // gizmos
        var water = Add(70, 1000, 200, "");
        var floor = Add(100, 0, 0, "MoveFloor", ("moveX", 320), ("moveY", 0), ("moveNotes", 4));
        var frog = Add(110, 0, 0, "Enemy_004", ("maxY", 128));
        var pump = Add(120, 0, 0, "WaterControl", ("waterId", 70), ("upValue", 64));
        var runner = Add(130, 40, 50, "Enemy_012", ("movePosX", 640));
        var wind = Add(140, 0, 0, "WindBlow", ("speed", 100), ("speedX", 0));
        var cannon = Add(150, 0, 0, "Cannon", ("rotate", 45)); cannon.Rotation = 90;
        ScriptHandle H(StageRecord r) => ScriptGizmos.For(r, id => st.Records.FirstOrDefault(x => x.Id == id), r => new(r.X, r.Y), 1).Single();
        void To(StageRecord r, float x, float y, int snap = 16) => ScriptGizmos.Drag(r, H(r), new(x, y), snap, 1);
        double Val(StageRecord r, string n) => Enumerable.Range(0, 20).Select(i => r.Arg(0, i)).First(a => a.Name == n).Value;
        Check("offset tip", H(floor).Tip == new System.Numerics.Vector2(320, 0));
        To(floor, 101, -60);
        Check("offset drag snaps both axes", Val(floor, "moveX") == 96 && Val(floor, "moveY") == -64 && Val(floor, "moveNotes") == 4);
        Check("negative scale", H(frog).Tip.Y == -128);
        To(frog, 500, -256);
        Check("locked axis and negative scale", Val(frog, "maxY") == 256 && H(frog).Tip.X == 0);
        Check("offset from a referenced object", H(pump).Tip == new System.Numerics.Vector2(1000, 264));
        To(pump, 0, 100);
        Check("and its drag", Val(pump, "upValue") == -96 && Val(pump, "waterId") == 70);
        pump.SetArg(0, 0, "waterId", 9999);
        Check("no gizmo when that object is missing", ScriptGizmos.For(pump, _ => null, r => default, 1).Count == 0);
        Check("absolute point", H(runner).Tip == new System.Numerics.Vector2(640, 50));
        To(runner, 1003, 900, 1);
        Check("and its drag", Val(runner, "movePosX") == 1003);
        Check("vector", H(wind).Tip == new System.Numerics.Vector2(0, -25));
        To(wind, 16, -32);
        Check("and its drag", Val(wind, "speedX") == 64 && Val(wind, "speed") == 128);
        Check("rotation is relative to the object", H(cannon).Angle == 45);
        To(cannon, -100, 0);
        Check("and its drag", Math.Abs(Val(cannon, "rotate")) == 180);
        cannon.SetArg(0, 0, "rotate", 370);
        To(cannon, 0, 100, 1);
        Check("full turns are kept", Val(cannon, "rotate") == 450);

        var hurt = Add(160, 100, 100, "DamageOnTouch", ("damage", 1), ("angle", 90));
        hurt.Kind = 2; hurt.SetCorner(1, 0, 200); hurt.SetCorner(2, 200, 0); hurt.SetCorner(3, 200, 200);
        Check("knockback: 90 is up, from the middle of the area", H(hurt).Origin == new System.Numerics.Vector2(200, 200) && System.Numerics.Vector2.Distance(H(hurt).Tip, new(200, 110)) < .01f);
        To(hurt, 100, 200);
        Check("knockback: 0 is left", Val(hurt, "angle") == 0);
        To(hurt, 200 - 50, 200 - 86.6f);
        Check("knockback: 60 is up and left", Val(hurt, "angle") == 60);

        // the same through the map
        int commits = 0; v.EditCommitted += (_, _) => commits++;
        floor.SetArg(0, 0, "moveX", 320); floor.SetArg(0, 1, "moveY", 160);
        v.SetStage(st); v.Selection.Add(floor); v.GizmoMode = GizmoMode.Move; v.SetView(0, 0, 1);
        v.Press(new(720, 460), false, false); v.DragTo(new(752, 460), false, false); v.Release();
        Check("map drag is one edit and keeps the object still", commits == 1 && Val(floor, "moveX") == 352 && floor.X == 0);
        v.Press(new(752, 460), false, false); v.DragTo(new(600, 400), false, false);
        Check("Esc restores", v.CancelDrag() && Val(floor, "moveX") == 352 && commits == 1);
        floor.SetArg(0, 0, "moveX", 333);
        v.Press(new(733, 460), false, false); v.Release();
        Check("a click doesn't snap", Val(floor, "moveX") == 333 && commits == 1);
        StageRecord? got = null; int done = 0;
        v.BeginPick(r => { got = r; done++; });
        v.SetView(1000, 200, 1);
        v.Press(new(400, 300), false, false); v.Release();
        Check("pick returns the object, selection unchanged", got == water && done == 1 && !v.Picking && v.Selection.Single() == floor);
        v.BeginPick(r => { got = r; done++; });
        Check("Esc cancels a pick", v.CancelDrag() && got == null && done == 2 && !v.Picking);

        // argument editor
        var blank = StageRecord.NewBlank(200, 501);
        blank.SetScriptName(0, "Barrel"); blank.SetArg(0, 0, "custom", 5);
        ScriptEditor.AddArgs(blank, 0);
        Check("known args are added with defaults, others untouched", blank.Arg(0, 0) == ("custom", 5) && blank.Arg(0, 1) == ("termNotes", -1));
        Check("rows: defined first, then others", ScriptEditor.RowOrder(blank, 0, ScriptDefs.Current.Find("Barrel")).Take(2).SequenceEqual(new[] { 1, 0 }));
        using (var ed = new ScriptEditor { FindRecord = id => st.Records.FirstOrDefault(x => x.Id == id) })
        {
            int edits = 0;
            ed.EditCallback = (r, _, a) => { edits++; a(r); };
            var kinds = new[] { floor, none, unknown, wind, pump, cannon, blank, Add(210, 0, 0, "OnOffGround", ("initState", 9)), Add(220, 0, 0, "CallDemoOnTouch", ("demoId", 101011)), Add(230, 0, 0, "Switch", ("seqId", 1)) };
            kinds[^1].AnimeName = "gi3010";
            var before = kinds.Select(r => (byte[])r.Data.Clone()).ToList();
            foreach (var r in kinds.Concat(kinds.Reverse())) ed.Bind(r);
            ed.Bind(null);
            Check("showing a record never changes it", edits == 0 && kinds.Select((r, i) => r.Data.AsSpan().SequenceEqual(before[i])).All(x => x));
        }

        // edits made through the grid, in a live window
        using (var form = new Form { StartPosition = FormStartPosition.Manual, Location = new(-3000, -3000), Size = new(500, 500), ShowInTaskbar = false })
        using (var ed = new ScriptEditor { Dock = DockStyle.Fill, FindRecord = id => st.Records.FirstOrDefault(x => x.Id == id) })
        {
            form.Controls.Add(ed);
            form.Show();
            ed.EditCallback = (r, _, a) => a(r);
            static T? Child<T>(Control c) where T : Control => c.Controls.OfType<T>().FirstOrDefault() ?? c.Controls.Cast<Control>().Select(Child<T>).FirstOrDefault(x => x != null);
            var grid = Child<DataGridView>(ed)!;
            void Put(StageRecord r, string arg, object value)
            {
                ed.Bind(r); Application.DoEvents();
                int row = Enumerable.Range(0, 20).First(i => (string?)grid[0, i].Value == arg);
                grid.CurrentCell = grid[1, row];
                grid[1, row].Value = value;
                Application.DoEvents(); Application.DoEvents();
            }
            Put(floor, "moveY", "-96");
            Check("typed number", Val(floor, "moveY") == -96);
            var blow = Add(240, 0, 0, "WindBlow", ("speed", 1), ("active", 1));
            Put(blow, "active", false);
            Check("ticked box", Val(blow, "active") == 0 && Val(blow, "speed") == 1);
            var onOff = Add(250, 0, 0, "OnOffGround", ("onNotes", 4), ("initState", 0));
            Put(onOff, "initState", "1 - disappears first");
            Check("choice", Val(onOff, "initState") == 1 && Val(onOff, "onNotes") == 4);
            Put(unknown, "other", "12.5");
            Check("undefined argument", Val(unknown, "other") == 12.5 && Val(unknown, "GIMMICKID") == 10);
            // rows are sorted by definition, storage isn't
            Put(blank, "custom", "6"); Put(blank, "termNotes", "3");
            Check("stored order survives edits", blank.Arg(0, 0) == ("custom", 6) && blank.Arg(0, 1) == ("termNotes", 3));
            form.Close();
        }

        // the game's own stages
        int refs = 0, dangling = 0, unknownArgs = 0, demos = 0, badDemos = 0;
        foreach (var f in Directory.GetFiles(GamePaths.MapDir, "Stage*.dat"))
        {
            if (f.Contains("Stage0102")) continue;      // commonly modified
            var s = StageFile.Load(f);
            var ids = s.Records.Select(r => r.Id).ToHashSet();
            foreach (var r in s.Records)
            {
                foreach (var x in RecordOps.RefsOf(r)) { refs++; if (!ids.Contains(x.Id)) dangling++; }
                for (int k = 0; k < StageRecord.ScriptCount; k++)
                    for (int i = 0; i < StageRecord.ArgCount; i++)
                    {
                        var (n, val) = r.Arg(k, i);
                        if (n.Length == 0 || r.ScriptName(k).Length == 0) continue;
                        if (ScriptDefs.Current.Arg(r.ScriptName(k), n) is not { } d) { unknownArgs++; continue; }
                        if (d.Unit == "demo") { demos++; if (!DemoDatabase.Names.ContainsKey((int)val)) badDemos++; }
                    }
            }
        }
        L($"script: {refs} references ({dangling} dangling), {demos} demos");
        Check("every argument in the stages is defined", unknownArgs == 0);
        Check("every demo in the stages is known", badDemos == 0);
        Check("references resolve", refs == 0 || dangling * 100 < refs);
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
        area.ScaleX = -100;     // mirrored about its position: local right edge is now at world x 2600
        Only(area); Drag(GizmoMode.Select, 2800, 200, 1, -200, 0, -264, 0); Check("mirrored area, local right edge", Quad(area, 0, 0, 464, 400)); Undo();
        area.ScaleX = 50;       // seen 200 wide
        Only(area); Drag(GizmoMode.Select, 3100, 200, 1, 100, 0, 132, 0); Check("half-scale area", Quad(area, 0, 0, 464, 400)); Undo();
        area.ScaleX = 100;
        // stage 101, record 49400: corners (0,0)..(1024,-256), scale (100,-100), rotation 10, and 50210: scale (-100,100), rotation -20
        bool Lands(int cx, int cy, int sx, int sy, int rot, float wx, float wy)
        {
            var q = StageRecord.NewBlank(60, 101); q.ScaleX = sx; q.ScaleY = sy; q.Rotation = rot;
            return System.Numerics.Vector2.Distance(System.Numerics.Vector2.Transform(new System.Numerics.Vector2(cx, cy), QuadEdit.Matrix(q)), new(wx, wy)) < 1;
        }
        Check("corners are scaled, then rotated", Lands(1024, -256, 100, -100, 10, 964, 429.9f) && Lands(1024, 0, -100, 100, -20, -962.2f, 350.2f));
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

    static StageRecord Box(uint id, int layer, int x, int y, int w = 100, int h = 100)
    {
        var r = StageRecord.NewBlank(id, 501);
        r.Layer = layer; r.X = x; r.Y = y;
        r.SetCorner(0, 0, 0); r.SetCorner(1, 0, h); r.SetCorner(2, w, 0); r.SetCorner(3, w, h);
        return r;
    }

    static int TestCompanion(Action<string> L, string outDir)
    {
        int bad = 0;
        void Check(string what, bool ok) { L($"companion: {what}: {(ok ? "OK" : "FAIL")}"); if (!ok) bad++; }
        var dir = Path.Combine(outDir, "companion");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "Stage0501.dec");
        var file = Companion.PathFor(path);
        StageFile Fresh() { var s = new StageFile(); s.Records.AddRange(new[] { Box(10, 5, 0, 0), Box(20, 5, 0, 0), Box(20, 5, 9, 9), Box(30, 5, 0, 0) }); return s; }
        var st = Fresh(); st.Save(path);
        var c = new Companion();
        c.Save(path, st);
        Check("nothing to keep makes no file", !File.Exists(file));
        var outer = c.NewGroup(st, "Outer", null); var inner = c.NewGroup(st, "Inner", outer);
        c.SetName(st.Records[0], "Door"); c.SetName(st.Records[2], "Second 20"); c.SetGroup(st.Records[1], inner); c.SetGroup(st.Records[2], outer);
        c.Locked[3] = true; c.ActiveLayer = 7; c.View = (12.5f, -3, .25f);
        c.Save(path, st);
        st = StageFile.Load(path);
        var d = Companion.Load(path, st);
        var r = st.Records;
        Check("names, and the right one of two equal IDs", d.NameOf(r[0]) == "Door" && d.NameOf(r[1]) == null && d.NameOf(r[2]) == "Second 20");
        Check("nested groups", d.GroupOf(r[1]) is { Name: "Inner", Parent.Name: "Outer" } && d.GroupOf(r[2]) == d.GroupOf(r[1])!.Parent && d.GroupOf(r[3]) == null);
        Check("locks, active layer, view", d.Locked[3] && !d.Locked[4] && d.ActiveLayer == 7 && d.View == (12.5f, -3, .25f));
        var t0 = File.ReadAllText(file); d.Save(path, st);
        Check("saving unchanged writes the same", File.ReadAllText(file) == t0);
        Check("the stage itself is unaffected", StageFile.Load(path).Raw().AsSpan().SequenceEqual(Fresh().Raw()));
        r[0].Id = 99; d.Save(path, st); st.Save(path);
        st = StageFile.Load(path); d = Companion.Load(path, st);
        Check("a changed ID keeps its name", d.NameOf(st.Records[0]) == "Door" && st.Records[0].Id == 99);
        st.Records.RemoveAt(0); st.Save(path); d = Companion.Load(path, st);
        bool warned = d.Warning != null;
        d.Save(path, st);
        st.Records.Insert(0, Box(99, 5, 0, 0)); d = Companion.Load(path, st);
        Check("a missing object's name is kept and comes back", warned && d.NameOf(st.Records[0]) == "Door" && d.Warning == null);
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"Version\": 1", "\"Version\": 1, \"FutureThing\": {\"a\": 5}"));
        d = Companion.Load(path, st); d.SetName(st.Records[0], "Renamed"); d.Save(path, st);
        Check("unknown fields survive", File.ReadAllText(file).Contains("FutureThing") && File.ReadAllText(file).Contains("Renamed"));
        var newer = File.ReadAllText(file).Replace("\"Version\": 1", "\"Version\": 2");
        File.WriteAllText(file, newer);
        d = Companion.Load(path, st); d.SetName(st.Records[0], "X"); d.Save(path, st);
        Check("a newer file is not overwritten", d.ReadOnly && d.Warning != null && File.ReadAllText(file) == newer);
        File.WriteAllText(file, "{ broken");
        d = Companion.Load(path, st);
        Check("a corrupt file is kept aside", d.Warning != null && !File.Exists(file) && Directory.GetFiles(dir, "*.bad").Length == 1);
        return bad;
    }

    static int TestGroupsAndLayers(Action<string> L)
    {
        int bad = 0;
        void Check(string what, bool ok) { L($"groups: {what}: {(ok ? "OK" : "FAIL")}"); if (!ok) bad++; }
        var st = new StageFile();
        StageRecord a = Box(10, 5, 0, 0), b = Box(20, 5, 200, 0), c = Box(30, 5, 400, 0), d = Box(40, 6, 600, 0), e = Box(50, 5, 800, 0);
        st.Records.AddRange(new[] { a, b, c, d, e });
        var m = new Companion();
        using var v = new MapView { Width = 1000, Height = 600, GizmoMode = GizmoMode.Select };
        v.SetStage(st, m); v.SetView(450, 50, 1);
        Point At(StageRecord r, int dx = 50) => new(r.X + dx - 450 + 500, r.Y + 50 - 50 + 300);
        void Click(Point p, bool ctrl = false, bool alt = false) { v.Press(p, ctrl, alt); v.Release(); }
        bool Sel(params StageRecord[] want) => v.Selection.SetEquals(want);
        var empty = new Point(5, 590);

        v.LockedLayers[6] = true;
        Click(At(d)); Check("a locked object can't be clicked", Sel());
        v.Press(new Point(5, 5), false, false); v.DragTo(new Point(995, 595), false, false); v.Release();
        Check("or box-selected", Sel(a, b, c, e));
        v.Selection.Clear(); v.Selection.Add(d); v.GizmoMode = GizmoMode.Move;
        v.Press(At(d, 0), false, false); v.DragTo(new Point(At(d, 0).X + 64, At(d, 0).Y), false, false); v.Release();
        Check("or moved by the gizmo when selected from the list", d.X == 600);
        v.GizmoMode = GizmoMode.Select; v.Selection.Clear(); v.Selection.Add(d); v.Selection.Add(a);
        v.LayersChanged(); Check("locking drops it from the selection", Sel(a));
        v.LockedLayers[6] = false; Click(At(d)); Check("unlocked again", Sel(d));
        v.LayerVisible[6] = false; v.LayersChanged(); Check("hiding drops it too", Sel()); v.LayerVisible[6] = true;

        // group a+b, then (ab)+c
        var undo0 = GroupOps.Capture(m, st);
        var g1 = GroupOps.Group(m, st, new[] { a, b }, null, "G1")!;
        Click(empty); Click(At(a)); Check("a click selects the group", Sel(a, b));
        Click(At(c), ctrl: true); Check("Ctrl adds", Sel(a, b, c));
        Click(At(b), ctrl: true); Check("Ctrl takes the whole group away", Sel(c));
        Click(At(b), alt: true); Check("Alt reaches one member", Sel(b));
        Click(At(b)); Check("which stays selected on its own", Sel(b));
        Click(empty);
        var undo1 = GroupOps.Capture(m, st);
        var g2 = GroupOps.Group(m, st, new[] { a, b, c }, null, "G2")!;
        Check("grouping a whole group nests it", g1.Parent == g2 && m.GroupOf(c) == g2 && m.GroupOf(a) == g1);
        Click(At(a)); Check("the outermost is selected", Sel(a, b, c));
        Check("double click goes in", v.Open(At(a)) && v.Entered == g2 && Sel(a, b));
        Check("and further in", v.Open(At(a)) && v.Entered == g1 && Sel(a));
        Click(At(b)); Check("members one by one inside", Sel(b));
        Click(At(e)); Check("clicking outside leaves", v.Entered == null && Sel(e));
        Check("a single object has nothing to enter", !v.Open(At(e)));
        v.Press(new Point(5, 200), false, false); v.DragTo(new Point(400, 450), false, false); v.Release();
        Check("box-select takes the whole group", Sel(a, b, c));
        d.Layer = 6; m.SetGroup(d, g2); v.LockedLayers[6] = true;
        Click(empty); Click(At(a)); Check("locked members are left out", Sel(a, b, c));
        v.LockedLayers[6] = false; m.SetGroup(d, null);

        // copies
        var src = new[] { a, b, c };
        m.SetName(a, "Alpha");
        var copies = RecordOps.Instantiate(st, src, 0, 300);
        m.Import(m.Export(st, src), copies, null);
        st.Records.AddRange(copies);
        Check("copies get their own nested groups and the names", m.GroupOf(copies[0]) is { Name: "G1", Parent.Name: "G2" } x && x != g1 && x.Parent != g2 && m.GroupOf(copies[2]) == x.Parent && m.NameOf(copies[0]) == "Alpha");
        Check("part of a group is copied without it", m.Export(st, new[] { c }) == null && m.Export(st, new[] { a })!.Groups.Count == 0);
        var packed = RecordClipboard.Pack(src, m.Export(st, src)).Concat(new byte[5]).ToArray();
        Check("clipboard keeps them, and plain reading still works", RecordClipboard.Unpack(packed).Count == 3 && RecordClipboard.UnpackMeta(packed) is { Groups.Count: 2 } mb && mb.Names[0] == "Alpha" && RecordClipboard.UnpackMeta(RecordClipboard.Pack(src)) == null);
        var pf = System.Text.Json.JsonSerializer.Deserialize<Prefab>(System.Text.Json.JsonSerializer.Serialize(Prefab.From("p", "", "", src, m.Export(st, src)), PrefabLibrary.Json), PrefabLibrary.Json)!;
        Check("prefabs keep them, old ones have none", pf.Meta is { Groups.Count: 2 } && !System.Text.Json.JsonSerializer.Serialize(Prefab.From("p", "", "", src), PrefabLibrary.Json).Contains("Meta"));
        foreach (var r in copies) st.Records.Remove(r);

        Check("ungroup moves members one out", GroupOps.Ungroup(m, st, src, null) == 1 && g1.Parent == null && m.GroupOf(c) == null && m.GroupOf(a) == g1);
        undo1(); Check("undo restores", m.GroupOf(a) == g1 && m.GroupOf(c) == null && g1.Parent == null);
        GroupOps.Group(m, st, new[] { b, c }, null, "G3");
        Check("part of a group changes group", m.GroupOf(b)!.Name == "G3" && m.GroupOf(a) == g1);
        st.Records.Remove(a); v.RefreshOrder();
        Check("an empty group is gone", !m.LiveGroups(st).Contains(g1));
        st.Records.Insert(0, a); v.RefreshOrder();
        Check("and returns with its member", m.LiveGroups(st).Contains(g1));
        GroupOps.RemoveFromGroup(m, new[] { a }); Check("remove from group", m.GroupOf(a) == null);
        v.LockedLayers[6] = true;
        StageRecord? picked = null; v.Selection.Clear();
        v.BeginPick(x => picked = x); v.Press(At(d), false, false); v.Release();
        Check("a script reference can be picked on a locked layer", picked == d && Sel()); v.LockedLayers[6] = false;
        undo0(); Check("undo to the start", st.Records.All(r => m.GroupOf(r) == null));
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
