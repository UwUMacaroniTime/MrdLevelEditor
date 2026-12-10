using System.Diagnostics;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using MrdLevelEditor.Editor;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor;

/// <summary>`MrdLevelEditor.exe --leaktest OUT.txt STAGE...` : opens each stage in turn in the real window and logs memory.</summary>
static class LeakTest
{
    [DllImport("user32.dll")] static extern int GetGuiResources(IntPtr process, int what);

    public static async Task Run(MainForm form, AssetLibrary assets, string outFile, string[] stages)
    {
        var log = new StringBuilder();
        var old = new List<WeakReference>();
        try
        {
            foreach (var s in stages)
            {
                Open(form, s, old);
                for (int i = 0; i < 8 || form.PendingSprites > 0 && i < 2400; i++) await Task.Delay(100);
                Interact(form);
                await Task.Delay(500);
                log.AppendLine($"{Path.GetFileName(s),-14} idle   {Line(form, assets)}");
                for (int i = 0; i < 3; i++)
                {
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Aggressive, true, true);
                    GC.WaitForPendingFinalizers();
                }
                log.AppendLine($"{"",-14} GC'd   {Line(form, assets)}  stages alive {old.Count(w => w.IsAlive)}/{old.Count} (1 expected)");
                log.AppendLine($"{"",-14} {form.Sprites.Count} sprites ({form.Sprites.DetailBytes / 1048576.0:0.0} MB detail), largest: " + string.Join("; ", form.Sprites.Largest(8)));
            }
        }
        catch (Exception ex) { log.AppendLine("EXCEPTION " + ex); }
        File.WriteAllText(outFile, log.ToString());
        form.ForceClose();
    }

    /// <summary>`--pickertest OUT.txt COUNT` : opens the anime picker, browses COUNT animes spread over the list, logs memory.</summary>
    public static void RunPicker(AssetLibrary assets, string outFile, int count)
    {
        var log = new StringBuilder();
        using var sc = new SpriteCache(assets);
        EditorContext.Assets = assets; EditorContext.Sprites = sc;
        log.AppendLine($"{"start",-14} {Line(null, sc, assets)}");
        var names = assets.AnimeNames.OrderBy(n => n).ToList();
        var pick = Enumerable.Range(0, count).Select(i => names[(int)((long)i * names.Count / count)]).ToList();
        var dlg = new AnimePicker(assets, null, 0);
        dlg.Shown += async (_, _) =>
        {
            try
            {
                await Task.Delay(500);
                log.AppendLine($"{"opened",-14} {Line(null, sc, assets)}");
                var peak = 0L;
                foreach (var a in pick)
                {
                    dlg.Browse(a);
                    for (int i = 0; i < 200 && (dlg.ThumbsPending || !dlg.PreviewReady); i++) await Task.Delay(50);
                    await Task.Delay(1500);     // let the preview play
                    using var p = Process.GetCurrentProcess();
                    peak = Math.Max(peak, p.PrivateMemorySize64);
                    log.AppendLine($"{a,-14} {Line(null, sc, assets)}");
                }
                log.AppendLine($"{"peak private",-14} {peak / 1048576.0:0.0}");
            }
            catch (Exception ex) { log.AppendLine("EXCEPTION " + ex); }
            dlg.Close();
        };
        Application.Run(dlg);
        dlg.Dispose();
        sc.Retain(new());
        for (int i = 0; i < 3; i++)
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);
            GC.WaitForPendingFinalizers();
        }
        log.AppendLine($"{"closed, GC'd",-14} {Line(null, sc, assets)}");
        File.WriteAllText(outFile, log.ToString());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Open(MainForm form, string path, List<WeakReference> old)
    {
        form.LoadStage(path);
        old.Add(new WeakReference(form.CurrentStage));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Interact(MainForm form) => form.LeakTestInteract();

    static string Line(MainForm form, AssetLibrary assets) => Line(form, null, assets);

    static string Line(MainForm? form, SpriteCache? sc, AssetLibrary assets)
    {
        using var p = Process.GetCurrentProcess();
        static string MB(long b) => $"{b / 1048576.0,7:0.0}";
        return $"private {MB(p.PrivateMemorySize64)}  working {MB(p.WorkingSet64)}  managed {MB(GC.GetTotalMemory(false))}  committed {MB(GC.GetGCMemoryInfo().TotalCommittedBytes)}"
             + $"  sprites {MB(form?.SpriteBytes ?? sc?.Bytes ?? 0)}  textures {MB(assets.TextureBytes)}  gdi {GetGuiResources(p.Handle, 0)} user {GetGuiResources(p.Handle, 1)}";
    }
}
