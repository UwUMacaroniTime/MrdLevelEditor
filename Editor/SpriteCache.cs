using System.Collections.Concurrent;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

/// <summary>Renders (anime, seq) sprites on a background thread; the UI polls <see cref="TryGet"/>.</summary>
public sealed class SpriteCache : IDisposable
{
    readonly AssetLibrary lib;
    readonly ConcurrentDictionary<(string, int), SpriteImage?> done = new();
    readonly BlockingCollection<(string, int)> queue = new();
    readonly HashSet<(string, int)> queued = new();
    readonly Thread worker;
    public event Action? SpriteReady;
    public int Pending => queue.Count;
    public long Bytes => done.Values.Sum(s => s?.Surface.Bytes ?? 0);

    public SpriteCache(AssetLibrary lib)
    {
        this.lib = lib;
        worker = new Thread(Run) { IsBackground = true, Name = "sprite loader" };
        worker.Start();
    }

    /// <summary>Returns true when the sprite has been resolved (img may still be null = nothing drawable).</summary>
    public bool TryGet(string anime, int seq, out SpriteImage? img)
    {
        var key = (anime, seq);
        if (done.TryGetValue(key, out img)) return true;
        lock (queued) if (queued.Add(key)) queue.Add(key);
        return false;
    }

    /// <summary>Forget every sprite not in <paramref name="keep"/> and all outstanding requests (UI thread, picker closed).</summary>
    public void Retain(HashSet<(string, int)> keep)
    {
        lock (queued)
        {
            while (queue.TryTake(out _)) { }
            foreach (var key in done.Keys)
                if (!keep.Contains(key) && done.TryRemove(key, out var img)) img?.ReleasePreview();
            queued.Clear();
            queued.UnionWith(done.Keys);
        }
    }

    void Run()
    {
        foreach (var key in queue.GetConsumingEnumerable())
        {
            // skip requests dropped by Retain, and duplicates of one that has finished
            lock (queued) if (!queued.Contains(key) || done.ContainsKey(key)) continue;
            SpriteImage? img = null;
            try { img = lib.Render(key.Item1, key.Item2); } catch { img = null; }
            lock (queued) if (queued.Contains(key)) done[key] = img;
            SpriteReady?.Invoke();
        }
    }

    public void Dispose() => queue.CompleteAdding();
}
