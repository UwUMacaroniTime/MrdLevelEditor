namespace MrdLevelEditor.Formats;

/// <summary>
/// The anime editor's unsaved state: animes being edited (from the archive) and animes added. Edits are shown in the
/// rest of the editor through <see cref="AssetLibrary.SetOverride"/>; <see cref="Save"/> writes a whole new archive.
/// </summary>
public sealed class AnimeWorkspace
{
    /// <summary>New animes go into this bank: it is the one stage objects are looked up in.</summary>
    public const string NewAnimeBank = "anime.fad";

    public sealed class Doc
    {
        public required string Bank;
        /// <summary>Entry index in the bank as loaded; null for an added anime.</summary>
        public int? Index;
        public required FairyAnime Anime;
        /// <summary>Changed since the archive was loaded (or added).</summary>
        public bool Dirty;
        public string Name => Anime.Name;
        public bool IsNew => Index == null;
    }

    readonly AssetLibrary assets;
    readonly Dictionary<string, Doc> docs = new();
    public event Action<string>? Changed;

    public AnimeWorkspace(AssetLibrary assets) { this.assets = assets; }

    public AssetLibrary Assets => assets;
    public IEnumerable<Doc> Docs => docs.Values;
    public bool Dirty => docs.Values.Any(d => d.Dirty);
    public IEnumerable<Doc> DirtyDocs => docs.Values.Where(d => d.Dirty);

    /// <summary>Every anime name: the archive's and the added ones.</summary>
    public IEnumerable<string> Names => assets.AnimeNames;

    public bool Exists(string name) => docs.ContainsKey(name) || assets.Locate(name) != null;

    /// <summary>Why this anime cannot be edited, or null.</summary>
    public string? Unsupported(string name)
    {
        if (docs.ContainsKey(name)) return null;
        if (assets.Locate(name) is not { } fe) return "not found";
        return FairyAnime.Unsupported(fe.Fad.Blob(fe.Entry));
    }

    public Doc Open(string name)
    {
        if (docs.TryGetValue(name, out var d)) return d;
        if (assets.Locate(name) is not { } fe) throw new KeyNotFoundException(name);
        var a = FairyAnime.Parse(fe.Fad.Blob(fe.Entry));
        return docs[name] = new Doc { Bank = fe.Fad.Name, Index = fe.Entry.Index, Anime = a };
    }

    /// <summary>Add a copy of <paramref name="source"/> (its current, possibly unsaved, state) under a new name.</summary>
    public Doc AddCopy(string source, string newName)
    {
        CheckNewName(newName);
        var src = Open(source);
        if (src.Bank != NewAnimeBank)
            throw new NotSupportedException($"{source} lives in {src.Bank}; only animes from {NewAnimeBank} can be copied (texture IDs differ between banks).");
        var d = new Doc { Bank = NewAnimeBank, Anime = src.Anime.CloneAs(newName), Dirty = true };
        docs[newName] = d;
        Publish(d);
        return d;
    }

    public Doc AddEmpty(string newName)
    {
        CheckNewName(newName);
        // a resource header to start from: any anime of the bank's (only its type, name and size matter)
        var bank = assets.Bank(NewAnimeBank);
        var any = bank.Animes.First();
        var d = new Doc { Bank = NewAnimeBank, Anime = FairyAnime.CreateEmpty(newName, bank.Read(any.Offset, 0x20)), Dirty = true };
        docs[newName] = d;
        Publish(d);
        return d;
    }

    /// <summary>Forget an added anime.</summary>
    public void Remove(Doc d)
    {
        if (!d.IsNew) throw new InvalidOperationException("Only added animes can be removed.");
        docs.Remove(d.Name);
        assets.SetOverride(d.Name, null);
        assets.ClearOverride(d.Name);
        Changed?.Invoke(d.Name);
    }

    /// <summary>Rename an added anime.</summary>
    public void Rename(Doc d, string newName)
    {
        if (!d.IsNew) throw new InvalidOperationException("Animes of the game cannot be renamed: stages refer to them by name.");
        if (newName == d.Name) return;
        CheckNewName(newName);
        string old = d.Name;
        docs.Remove(old);
        assets.ClearOverride(old);
        d.Anime.Name = newName;
        docs[newName] = d;
        Publish(d);
        Changed?.Invoke(old);
    }

    /// <summary>Drop the unsaved edits of an anime from the archive.</summary>
    public void Revert(Doc d)
    {
        if (d.IsNew) throw new InvalidOperationException("An added anime has nothing to go back to; remove it instead.");
        docs.Remove(d.Name);
        assets.ClearOverride(d.Name);
        Changed?.Invoke(d.Name);
    }

    /// <summary>The asset library was pointed at another archive: forget every open document and tell everyone.</summary>
    public void NotifyReloaded()
    {
        docs.Clear();
        Changed?.Invoke("");
    }

    void CheckNewName(string n)
    {
        if (!FairyAnime.ValidName(n)) throw new ArgumentException("A name is 1 to 8 printable characters (no spaces).");
        if (Exists(n)) throw new ArgumentException($"There is already an anime called {n}.");
    }

    /// <summary>The anime has been edited: mark it and show it everywhere.</summary>
    /// <param name="built">the document already built (saves building a big anime twice)</param>
    /// <returns>the renderable anime now shown for it</returns>
    public Anime Touch(Doc d, byte[]? built = null)
    {
        d.Dirty = true;
        return Publish(d, built);
    }

    Anime Publish(Doc d, byte[]? built = null)
    {
        var a = new Anime(built ?? d.Anime.Build(), d.Name, assets.Bank(d.Bank));
        assets.SetOverride(d.Name, a);
        Changed?.Invoke(d.Name);
        return a;
    }

    /// <summary>A renderable view of the document as it stands (texture IDs as in the loaded archive).</summary>
    public Anime Preview(Doc d) => new(d.Anime.Build(), d.Name, assets.Bank(d.Bank));

    /// <summary>
    /// Write the archive with every edit and addition to <paramref name="path"/> (may be the archive being read: it is
    /// written beside it first). Afterwards the asset library shows the new archive.
    /// </summary>
    public void Save(string path, IProgress<string>? progress = null)
    {
        var banks = new Dictionary<string, FadWriter>();
        FadWriter W(string bank) => banks.TryGetValue(bank, out var w) ? w : banks[bank] = new FadWriter(assets.Bank(bank));
        foreach (var d in docs.Values.Where(d => d.Dirty && !d.IsNew)) W(d.Bank).Replace(d.Index!.Value, d.Anime.Build());
        foreach (var d in docs.Values.Where(d => d.IsNew).OrderBy(d => d.Name, StringComparer.Ordinal)) W(d.Bank).AddAnime(d.Anime.Build());
        var replace = banks.ToDictionary(kv => kv.Key, kv => (Action<Stream>)kv.Value.Write);
        PsFsWriter.Write(assets.Container, path, replace, progress);
        progress?.Report("reloading...");
        docs.Clear();
        assets.Reload(path);
        GamePaths.ActiveAnimeDat = path;
        Changed?.Invoke("");
    }
}
