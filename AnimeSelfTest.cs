using System.Buffers.Binary;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor;

/// <summary>`MrdLevelEditor.exe --animetest OUTDIR [--quick]`: anime writing checks, results in OUTDIR\animetest.log.</summary>
static class AnimeSelfTest
{
    public static int Run(string outDir, bool quick)
    {
        Directory.CreateDirectory(outDir);
        var log = new StringBuilder();
        int bad = 0;
        void L(string s) { log.AppendLine(s); Console.WriteLine(s); }
        void Check(string what, bool ok) { L($"{what}: {(ok ? "OK" : "FAIL")}"); if (!ok) bad++; }
        try
        {
            var lib = new AssetLibrary(GamePaths.AnimeDat);

            // 1. every anime rebuilds byte for byte
            int n = 0, same = 0, unsupported = 0;
            foreach (var bank in AssetLibrary.AnimeBanks)
            {
                var f = lib.Bank(bank);
                foreach (var e in f.Animes)
                {
                    var blob = f.Blob(e);
                    if (FairyAnime.Unsupported(blob) != null) { unsupported++; continue; }
                    n++;
                    var a = FairyAnime.Parse(blob);
                    var back = a.Build();
                    if (back.AsSpan().SequenceEqual(blob)) same++;
                    else if (n - same <= 5) L($"  {bank}/{e.Name}: rebuilt {back.Length} bytes vs {blob.Length}, first difference at 0x{FirstDiff(back, blob):x}");
                }
            }
            Check($"anime round trip ({same}/{n} identical, {unsupported} not editable)", same == n && n > 100);

            // 2. an unchanged archive rebuilds byte for byte
            if (!quick)
            {
                var path = Path.Combine(outDir, "rebuilt.dat");
                var all = lib.Container.Entries.ToDictionary(e => e.Name, e => (Action<Stream>)new FadWriter(new Fad(lib.Container, e.Name)).Write);
                PsFsWriter.Write(lib.Container, path, all);
                long diff = FirstFileDiff(path, lib.ArchivePath);
                Check($"unchanged archive rebuilds identically{(diff >= 0 ? $" (first difference at 0x{diff:x})" : "")}", diff < 0);
                if (diff < 0) File.Delete(path);
            }

            // 3. add an anime, edit another, save, reload
            var before = new Dictionary<string, byte[]?>();
            string[] probes = { "mt0400:150", "gi1030:0", "0000:0", "gi3010:10", "mt0100:3000", "gi0040:10", "ui0120:0" };
            foreach (var p in probes) before[p] = Pixels(lib, p);
            var ws = new AnimeWorkspace(lib);
            var copy = ws.AddCopy("mt0400", "zz0400");
            var empty = ws.AddEmpty("zzempty");
            var edited = ws.Open("gi1030");
            var k = edited.Anime.Seqs.First(s => s.No == 0).Layers.SelectMany(l => l.Keys).First(k => k.ResId != -1);
            k.PosX += 100;
            ws.Touch(edited);
            var editedPx = Pixels(lib, "gi1030:0");
            Check("an edit shows before saving", editedPx != null && !editedPx.AsSpan().SequenceEqual(before["gi1030:0"]));
            int baseBefore = new FadWriter(lib.Bank("anime.fad")).IdBase;
            var animeBank = lib.Bank("anime.fad");
            var groupsBefore = animeBank.Entries.Where(e => e.Type == 1).ToDictionary(e => e.Index, e => GroupIds(animeBank.Blob(e)));
            var fxBefore = animeBank.Entries.Where(e => e.Type == 3 && e.Index < baseBefore).ToDictionary(e => e.Name + e.Index, e => EmitterTex(animeBank.Blob(e)));

            var originalEntries = lib.Container.Entries.ToList();
            var saved = Path.Combine(outDir, "Anime_EN.dat");
            ws.Save(saved);
            var lib2 = lib;      // Save reloads the library from the new archive
            Check("library now reads the saved archive", lib2.ArchivePath == saved && GamePaths.ActiveAnimeDat == saved);
            GamePaths.ActiveAnimeDat = GamePaths.AnimeDat;      // a test must not change what the editor opens
            var nb = lib2.Bank("anime.fad");
            Check("bank has two more animes", nb.Animes.Count == animeBank.Animes.Count + 2 && nb.IdBase == baseBefore + 2);
            Check("added animes are found", lib2.Locate("zz0400") != null && lib2.Locate("zzempty") != null);
            foreach (var p in probes)
            {
                var px = Pixels(lib2, p);
                bool expectSame = !p.StartsWith("gi1030");
                Check($"  {p} renders {(expectSame ? "as before" : "with the edit")}",
                    px != null && (expectSame ? px.AsSpan().SequenceEqual(before[p]) : px.AsSpan().SequenceEqual(editedPx)));
            }
            Check("the copy renders like its original", Pixels(lib2, "zz0400:150") is { } c && c.AsSpan().SequenceEqual(before["mt0400:150"]));
            var groupsAfter = nb.Entries.Where(e => e.Type == 1).Select(e => GroupIds(nb.Blob(e))).ToList();
            bool groupsRight = groupsAfter.Count == groupsBefore.Count && groupsBefore.Values.Zip(groupsAfter).All(p =>
                p.First.Zip(p.Second).All(q => q.Second == (q.First >= baseBefore ? q.First + 2 : q.First)));
            Check($"group texture IDs moved ({groupsBefore.Values.Sum(g => g.Count(i => i >= baseBefore))} of them)", groupsRight);
            var fxAfter = nb.Entries.Where(e => e.Type == 3 && e.Index < nb.IdBase).ToDictionary(e => e.Name + e.Index, e => EmitterTex(nb.Blob(e)));
            bool fxRight = fxBefore.Count == fxAfter.Count && fxBefore.Values.Zip(fxAfter.Values).All(p =>
                p.First.Zip(p.Second).All(q => q.Second == (q.First >= baseBefore ? q.First + 2 : q.First)));
            Check($"effect emitter texture IDs moved ({fxBefore.Values.Sum(v => v.Count(i => i >= baseBefore))} of them)", fxRight);
            Check("every other bank is unchanged", lib2.Container.Entries.Where(e => e.Name is not "anime.fad" and not "resident.fad")
                .All(e => SameRange(lib2.ArchivePath, e.Offset, GamePaths.AnimeDat, originalEntries.First(x => x.Name == e.Name).Offset, e.Size)));
            using (var sheet = Editor.AnimePreview.Sheet(lib2, "zz0400", 150, 4, 200)) sheet.Save(Path.Combine(outDir, "zz0400_150.png"), ImageFormat.Png);

            // a second round, written over the archive being read (the usual case once a mod archive exists)
            var ws2 = new AnimeWorkspace(lib2);
            var again = ws2.Open("zz0400");
            again.Anime.Seqs.First(s => s.No == 150).Layers.SelectMany(l => l.Keys).First(k => k.ResId != -1).PosY += 50;
            ws2.Touch(again);
            var againPx = Pixels(lib2, "zz0400:150");
            ws2.AddEmpty("zzthird");
            ws2.Save(saved);
            GamePaths.ActiveAnimeDat = GamePaths.AnimeDat;
            Check("saving over the archive in use works", lib2.ArchivePath == saved && lib2.Locate("zzthird") != null
                && lib2.Bank("anime.fad").IdBase == baseBefore + 3);
            Check("  and keeps the earlier additions and edits", Pixels(lib2, "gi1030:0") is { } g && g.AsSpan().SequenceEqual(editedPx)
                && Pixels(lib2, "zz0400:150") is { } z && againPx != null && z.AsSpan().SequenceEqual(againPx));
            Check("  textures still right", probes.Where(p => !p.StartsWith("gi1030")).All(p => Pixels(lib2, p) is { } q && q.AsSpan().SequenceEqual(before[p])));
        }
        catch (Exception ex) { L("EXCEPTION " + ex); bad++; }
        L(bad == 0 ? "ALL OK" : $"{bad} FAILURE(S)");
        File.WriteAllText(Path.Combine(outDir, "animetest.log"), log.ToString());
        return bad == 0 ? 0 : 1;
    }

    static int FirstDiff(byte[] a, byte[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++) if (a[i] != b[i]) return i;
        return n;
    }

    static byte[]? Pixels(AssetLibrary lib, string probe)
    {
        var p = probe.Split(':');
        var r = lib.Render(p[0], int.Parse(p[1]), 512);
        return r?.Surface.Levels[0].Px;
    }

    static List<int> GroupIds(byte[] b)
    {
        var ids = new List<int>();
        int n = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(0x20));
        for (int k = 0; k < n && 0x28 + k * 16 + 12 <= b.Length; k++) ids.Add(BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(0x28 + k * 16 + 8)));
        return ids;
    }

    static List<long> EmitterTex(byte[] b)
    {
        var ids = new List<long>();
        int n = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(0x28)), first = 0x20 + BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(0x30));
        for (int k = 0; k < n && first + k * 0x380 + 16 <= b.Length; k++) ids.Add(BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(first + k * 0x380 + 8)));
        return ids;
    }

    /// <summary>-1 if the files are identical.</summary>
    static long FirstFileDiff(string a, string b)
    {
        using var fa = File.OpenRead(a); using var fb = File.OpenRead(b);
        var x = new byte[1 << 20]; var y = new byte[1 << 20];
        for (long at = 0; ; at += x.Length)
        {
            int na = fa.ReadAtLeast(x, x.Length, false), nb = fb.ReadAtLeast(y, y.Length, false);
            int n = Math.Min(na, nb);
            for (int i = 0; i < n; i++) if (x[i] != y[i]) return at + i;
            if (na != nb) return at + n;
            if (na == 0) return -1;
        }
    }

    static bool SameRange(string a, long ao, string b, long bo, long n)
    {
        using var fa = File.OpenRead(a); using var fb = File.OpenRead(b);
        fa.Position = ao; fb.Position = bo;
        var x = new byte[1 << 20]; var y = new byte[1 << 20];
        while (n > 0)
        {
            int want = (int)Math.Min(x.Length, n);
            fa.ReadExactly(x, 0, want); fb.ReadExactly(y, 0, want);
            if (!x.AsSpan(0, want).SequenceEqual(y.AsSpan(0, want))) return false;
            n -= want;
        }
        return true;
    }
}
