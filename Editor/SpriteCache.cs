using MrdLevelEditor.Formats;

namespace MrdLevelEditor.Editor;

/// <summary>
/// Renders (anime, seq) sprites on a background thread; the UI polls <see cref="TryGet"/>.
/// Every sprite has a base picture, capped at a modest size, that is kept while its stage is open. A sprite seen
/// magnified gets a full-resolution detail picture as well (<see cref="TryGetDetail"/>): those are large, so only
/// a budget's worth is kept, the ones drawn least recently going first.
/// </summary>
public sealed class SpriteCache : IDisposable
{
    readonly record struct Key(string Anime, int Seq, bool Detail);

    const long DetailBudget = 256L << 20;
    const long KeepDrawnMs = 2000;      // a detail picture drawn this recently stays even over budget (no re-render loops)

    readonly AssetLibrary lib;
    readonly float baseSize;
    readonly Dictionary<Key, SpriteImage?> done = new();
    readonly Dictionary<Key, long> drawn = new();      // detail pictures: Environment.TickCount64 of the last request
    readonly Queue<Key> baseQueue = new(), detailQueue = new();
    readonly HashSet<Key> queued = new();               // requested and not dropped since; the lock for all of the above
    long detailBytes;
    bool closed;
    // Forget stamps: a render that started before its anime was forgotten is out of date when it finishes
    long epoch, forgotAllAt;
    readonly Dictionary<string, long> forgotAt = new();
    public event Action? SpriteReady;

    /// <param name="baseSize">longest side of a base picture in pixels (small for thumbnails)</param>
    public SpriteCache(AssetLibrary lib, float baseSize = 1024)
    {
        this.lib = lib; this.baseSize = baseSize;
        new Thread(Run) { IsBackground = true, Name = "sprite loader" }.Start();
    }

    public int Pending { get { lock (queued) return baseQueue.Count + detailQueue.Count; } }
    public long Bytes { get { lock (queued) return done.Values.Sum(s => s?.Surface.Bytes ?? 0); } }
    public long DetailBytes { get { lock (queued) return detailBytes; } }
    public int Count { get { lock (queued) return done.Count; } }

    /// <summary>For the memory test: what is held, largest first.</summary>
    public IEnumerable<string> Largest(int n)
    {
        lock (queued)
            return done.Where(kv => kv.Value != null).OrderByDescending(kv => kv.Value!.Surface.Bytes).Take(n)
                .Select(kv => $"{kv.Key.Anime}:{kv.Key.Seq}{(kv.Key.Detail ? " detail" : "")} {kv.Value!.Surface.Width}x{kv.Value.Surface.Height} res {kv.Value.Resolution:0.###} {kv.Value.Surface.Bytes / 1048576.0:0.0} MB")
                .ToList();
    }

    /// <summary>Returns true when the sprite has been resolved (img may still be null = nothing drawable).</summary>
    public bool TryGet(string anime, int seq, out SpriteImage? img) => Get(new Key(anime, seq, false), out img);

    /// <summary>The full-resolution picture, for a sprite whose base picture is shown magnified.</summary>
    public bool TryGetDetail(string anime, int seq, out SpriteImage? img) => Get(new Key(anime, seq, true), out img);

    bool Get(Key key, out SpriteImage? img)
    {
        lock (queued)
        {
            if (key.Detail) drawn[key] = Environment.TickCount64;
            if (done.TryGetValue(key, out img)) return true;
            if (!closed && queued.Add(key))
            {
                (key.Detail ? detailQueue : baseQueue).Enqueue(key);
                Monitor.PulseAll(queued);
            }
            return false;
        }
    }

    /// <summary>Forget every sprite not in <paramref name="keep"/> and all outstanding requests (UI thread).</summary>
    public void Retain(HashSet<(string, int)> keep)
    {
        lock (queued)
        {
            baseQueue.Clear(); detailQueue.Clear();
            foreach (var key in done.Keys.Where(k => !keep.Contains((k.Anime, k.Seq))).ToList()) Drop(key);
            queued.Clear();
            queued.UnionWith(done.Keys);
        }
    }

    /// <summary>Render these animes again when next asked for (they were edited); null = all of them.</summary>
    public void Forget(ICollection<string>? animes)
    {
        lock (queued)
        {
            epoch++;
            if (animes == null) forgotAllAt = epoch;
            else foreach (var a in animes) forgotAt[a] = epoch;
            foreach (var key in done.Keys.Where(k => animes == null || animes.Contains(k.Anime)).ToList()) { Drop(key); queued.Remove(key); }
        }
    }

    void Drop(Key key)
    {
        if (!done.Remove(key, out var img)) return;
        drawn.Remove(key);
        if (key.Detail) detailBytes -= img?.Surface.Bytes ?? 0;
        img?.ReleasePreview();
    }

    /// <summary>Over budget: drop the detail pictures drawn longest ago (caller holds the lock).</summary>
    void TrimDetail()
    {
        long recent = Environment.TickCount64 - KeepDrawnMs;
        while (detailBytes > DetailBudget)
        {
            var victim = done.Keys.Where(k => k.Detail && drawn.GetValueOrDefault(k) < recent)
                                  .OrderBy(k => drawn.GetValueOrDefault(k)).Cast<Key?>().FirstOrDefault();
            if (victim is not { } v) break;
            Drop(v);
            queued.Remove(v);
        }
    }

    void Run()
    {
        while (true)
        {
            Key key;
            long started;
            lock (queued)
            {
                bool idle = false;
                while (!closed && baseQueue.Count == 0 && detailQueue.Count == 0 && !idle)
                    idle = !Monitor.Wait(queued, 5000);
                if (closed) return;
                if (idle) key = default;
                else
                {
                    // everything gets its base picture before anything gets detail
                    key = baseQueue.Count > 0 ? baseQueue.Dequeue() : detailQueue.Dequeue();
                    // skip requests dropped by Retain, and duplicates of one that has finished
                    if (!queued.Contains(key) || done.ContainsKey(key)) continue;
                }
                started = epoch;
            }
            if (key.Anime == null)
            {
                // nothing to render for a while: the decoded textures can go (the anime preview keeps its own in use)
                lib.TrimTextures(TimeSpan.FromSeconds(5));
                continue;
            }
            SpriteImage? img = null;
            try { img = lib.Render(key.Anime, key.Seq, key.Detail ? AssetLibrary.MaxRender : baseSize); } catch { img = null; }
            lock (queued)
            {
                if (!queued.Contains(key)) { img?.ReleasePreview(); continue; }
                if (forgotAllAt > started || forgotAt.GetValueOrDefault(key.Anime) > started)
                {
                    // the anime changed while this was drawn: ask again (the map will) rather than keep it
                    img?.ReleasePreview();
                    queued.Remove(key);
                    SpriteReady?.Invoke();
                    continue;
                }
                done[key] = img;
                // counts as just drawn: it was wanted when asked for, and the map has not had a chance to draw it yet
                if (key.Detail) { drawn[key] = Environment.TickCount64; detailBytes += img?.Surface.Bytes ?? 0; TrimDetail(); }
            }
            SpriteReady?.Invoke();
        }
    }

    public void Dispose()
    {
        lock (queued) { closed = true; Monitor.PulseAll(queued); }
    }
}
