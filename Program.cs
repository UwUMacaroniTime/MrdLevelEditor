using MrdLevelEditor.Editor;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Length == 3 && args[0] == "--selftest")
        {
            if (!GamePaths.TryInit()) { Environment.ExitCode = 2; return; }
            Environment.ExitCode = SelfTest.Run(args[1], args[2]);
            return;
        }
        if (args.Length >= 2 && args[0] == "--animetest")
        {
            if (!GamePaths.TryInit()) { Environment.ExitCode = 2; return; }
            Environment.ExitCode = AnimeSelfTest.Run(args[1], args.Contains("--quick"));
            return;
        }
        if (!GamePaths.TryInit())
        {
            using var dlg = new FolderBrowserDialog { Description = "Select the game's root folder (the one containing game_data\\)" };
            while (true)
            {
                if (dlg.ShowDialog() != DialogResult.OK) return;
                if (GamePaths.IsRoot(dlg.SelectedPath)) { GamePaths.Set(dlg.SelectedPath); break; }
                MessageBox.Show("That folder does not contain game_data\\romfs\\Data\\Anime\\Anime_EN.dat.");
            }
        }
        AssetLibrary assets;
        try { assets = new AssetLibrary(); }
        catch (Exception ex) { MessageBox.Show($"Could not read game assets:\n{ex.Message}", "Mad Rat Dead Level Editor"); return; }

        if (args.Length >= 3 && args[0] == "--anim-sheet")
        {
            // --anim-sheet OUTDIR ANIME:SEQ... : eight frames of each sequence side by side
            foreach (var a in args[2..])
            {
                var p = a.Split(':');
                using var sheet = AnimePreview.Sheet(assets, p[0], int.Parse(p[1]), 8, 240);
                sheet.Save(Path.Combine(args[1], $"{p[0]}_{p[1]}.png"));
            }
            return;
        }
        if (args.Length >= 3 && args[0] == "--export-gif")
        {
            // --export-gif OUTDIR ANIME:SEQ... [--transparent] [--intro] : GIF of each sequence, game size up to 512 px
            var o = new GifOptions { Intro = args.Contains("--intro") };
            if (args.Contains("--transparent")) o.Background = null;
            Directory.CreateDirectory(args[1]);
            foreach (var a in args[2..].Where(x => !x.StartsWith("--")))
            {
                var p = a.Split(':');
                if (p.Length != 2 || !int.TryParse(p[1], out int seq) || assets.GetAnime(p[0]) is not { } an || !an.Seqs.ContainsKey(seq)) { Environment.ExitCode = 1; continue; }
                var x = new GifExporter(assets, an, seq);
                if (x.NaturalSize(o) is not { } n) { Environment.ExitCode = 1; continue; }
                x.Export(Path.Combine(args[1], $"{p[0]}_{seq}.gif"), o with { LongestSide = Math.Clamp(Math.Max(n.Width, n.Height), 16, 512) });
            }
            return;
        }
        if (args.Length == 3 && args[0] == "--pickertest")
        {
            LeakTest.RunPicker(assets, args[1], int.Parse(args[2]));
            return;
        }
        if (args.Length == 4 && args[0] == "--picker-shot")
        {
            // open the anime picker on ANIME/SEQ, wait for thumbnails, capture it, exit
            using var sc = new SpriteCache(assets);
            EditorContext.Assets = assets; EditorContext.Sprites = sc;
            var dlg = new AnimePicker(assets, args[1], int.Parse(args[2]));
            dlg.Shown += async (_, _) =>
            {
                for (int i = 0; i < 240 && (dlg.ThumbsPending || !dlg.PreviewReady || i < 12); i++) await Task.Delay(250);
                await Task.Delay(600);
                using var bmp = new System.Drawing.Bitmap(dlg.Width, dlg.Height);
                dlg.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, dlg.Width, dlg.Height));
                bmp.Save(args[3]);
                dlg.Close();
            };
            Application.Run(dlg);
            return;
        }
        if (args.Length >= 3 && args[0] == "--anime-editor-smoke")
        {
            // --anime-editor-smoke ANIME:SEQ...: run the editor's commands on each, report, exit (nothing is saved)
            var ed = new AnimeEditorForm(new AnimeWorkspace(assets));
            AnimeEditorForm.SmokeLog = args[1] + ".progress";
            ed.Shown += (_, _) =>
            {
                var report = new System.Text.StringBuilder();
                int failures = 0;
                foreach (var a in args[2..])
                {
                    var p = a.Split(':');
                    ed.OpenAnime(p[0], int.Parse(p[1]));
                    File.AppendAllText(args[1] + ".progress", a + "\n");
                    List<string> bad;
                    try { bad = ed.Smoke(); } catch (Exception ex) { bad = new() { "EXCEPTION " + ex }; }
                    failures += bad.Count;
                    report.AppendLine($"{a}: {(bad.Count == 0 ? "OK" : string.Join("; ", bad))}");
                }
                report.AppendLine(failures == 0 ? "ALL OK" : $"{failures} FAILURE(S)");
                File.WriteAllText(args[1], report.ToString());
                Environment.ExitCode = failures == 0 ? 0 : 1;
                ed.Close();
            };
            Application.Run(ed);
            return;
        }
        if (args.Length >= 3 && args[0] == "--anime-editor-profile")
        {
            // --anime-editor-profile REPORT ANIME...: time the editor's operations, exit (nothing is saved)
            var ed = new AnimeEditorForm(new AnimeWorkspace(assets));
            ed.Shown += (_, _) =>
            {
                var lines = new List<string>();
                foreach (var a in args[2..])
                {
                    lines.Add($"== {a}");
                    try { lines.AddRange(ed.Profile(a)); } catch (Exception ex) { lines.Add("EXCEPTION " + ex); }
                }
                File.WriteAllLines(args[1], lines);
                ed.Close();
            };
            Application.Run(ed);
            return;
        }
        if (args.Length >= 4 && args[0] == "--anime-editor-shot")
        {
            // --anime-editor-shot OUT.png ANIME SEQ [FRAME] [LAYER] [TOOL]: open the anime editor there, capture it, exit (nothing is saved)
            var ed = new AnimeEditorForm(new AnimeWorkspace(assets));
            ed.Shown += async (_, _) =>
            {
                ed.OpenAnime(args[2], int.Parse(args[3]));
                if (args.Length > 4) ed.SetTime(float.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture));
                if (args.Length > 5) ed.SelectFirstKeyOf(args[5]);
                if (args.Length > 6) ed.SetToolForShot(Enum.Parse<AnimeTool>(args[6], true));
                await Task.Delay(1500);
                using var bmp = new System.Drawing.Bitmap(ed.Width, ed.Height);
                ed.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, ed.Width, ed.Height));
                bmp.Save(args[1]);
                ed.Close();
            };
            Application.Run(ed);
            return;
        }
        var form = new MainForm(assets);
        if (args.Length > 0 && args[0].StartsWith("--")) form.Headless();     // never writes beside the stage
        if (args.Length >= 3 && args[0] == "--leaktest")
        {
            form.Shown += async (_, _) => await LeakTest.Run(form, assets, args[1], args[2..]);
            Application.Run(form);
            return;
        }
        // --screenshot STAGE OUT [ID] [--view X Y ZOOM] [--parallax] [--gizmo MODE] [--prefab NAME]
        bool wantParallax = args.Contains("--parallax");
        int vi = Array.IndexOf(args, "--view");
        float V(int i) => float.Parse(args[vi + i], System.Globalization.CultureInfo.InvariantCulture);
        if (args.Length >= 3 && args[0] == "--screenshot")
        {
            // load a stage, optionally select an ID, wait for sprites, save a picture of the whole window, exit
            form.Shown += async (_, _) =>
            {
                form.LoadStage(args[1]);
                if (args.Length >= 4 && uint.TryParse(args[3], out var sel)) form.SelectId(sel);
                int gi = Array.IndexOf(args, "--gizmo"), pi = Array.IndexOf(args, "--prefab");
                if (gi > 0) form.SetGizmo(Enum.Parse<GizmoMode>(args[gi + 1], true));
                if (pi > 0) form.ShowPrefabTab(args[pi + 1]);
                if (vi > 0) form.SetView(wantParallax, V(1), V(2), V(3));
                string? Opt(string n) => Array.IndexOf(args, n) is > 0 and var o ? args[o + 1] : null;
                if (args.Contains("--groups")) form.ShowGroups();
                if (Opt("--group-of") is { } go) form.SelectGroupOf(uint.Parse(go));
                if (Opt("--enter-group-of") is { } eg) form.EnterGroupOf(uint.Parse(eg));
                for (int i = 0; i < 1200 && form.PendingSprites > 0 || i < 20; i++) await Task.Delay(250);
                await Task.Delay(500);
                using var bmp = new System.Drawing.Bitmap(form.Width, form.Height);
                form.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, form.Width, form.Height));
                bmp.Save(args[2]);
                File.WriteAllText(args[2] + ".txt", $"sprite pass {form.LastSpriteMs:0.0} ms, {form.ViewText}, sprites {form.SpriteBytes / 1048576.0:0.0} MB");
                form.ForceClose();
            };
            Application.Run(form);
            return;
        }
        if (args.Length > 0 && File.Exists(args[0])) form.Shown += (_, _) => form.LoadStage(args[0]);
        Application.Run(form);
    }
}
