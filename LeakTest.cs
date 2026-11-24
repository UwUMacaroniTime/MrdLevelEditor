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
            }
        }
        catch (Exception ex) { log.AppendLine("EXCEPTION " + ex); }
        File.WriteAllText(outFile, log.ToString());
        form.ForceClose();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Open(MainForm form, string path, List<WeakReference> old)
    {
        form.LoadStage(path);
        old.Add(new WeakReference(form.CurrentStage));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Interact(MainForm form) => form.LeakTestInteract();

    static string Line(MainForm form, AssetLibrary assets)
    {
        using var p = Process.GetCurrentProcess();
        static string MB(long b) => $"{b / 1048576.0,7:0.0}";
        return $"private {MB(p.PrivateMemorySize64)}  working {MB(p.WorkingSet64)}  managed {MB(GC.GetTotalMemory(false))}  committed {MB(GC.GetGCMemoryInfo().TotalCommittedBytes)}"
             + $"  sprites {MB(form.SpriteBytes)}  textures {MB(assets.TextureBytes)}  gdi {GetGuiResources(p.Handle, 0)} user {GetGuiResources(p.Handle, 1)}";
    }
}
