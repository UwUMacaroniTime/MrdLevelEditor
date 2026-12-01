namespace MrdLevelEditor.Formats;

/// <summary>
/// Locates the game's root folder (the one containing game_data/) and the helper tools.
/// Expected install: the editor and ykcmp.exe in ROOT/modtools, game files in ROOT/game_data/romfs.
/// </summary>
public static class GamePaths
{
    public static string Root { get; private set; } = "";

    static string GameData => Path.Combine(Root, "game_data");
    static string RomData => Path.Combine(GameData, "romfs", "Data");
    public static string AnimeDat => AnimeDatIn(Root);
    public static string MapDir => Path.Combine(RomData, "Map");
    public static string MapDatabase => Path.Combine(RomData, "Database", "Map.dat");
    public static string DemoDatabase => Path.Combine(RomData, "Database", "Demo.dat");
    /// <summary>Things the editor works out from the game files and keeps to save time, beside the editor itself.</summary>
    public static string Cache => Path.Combine(AppContext.BaseDirectory, "cache");
    public static string TextureCache => Path.Combine(Cache, "textures");
    public static string Ykcmp => Path.Combine(Root, "modtools", "ykcmp.exe");

    static string SettingsFile => Path.Combine(AppContext.BaseDirectory, "gameroot.txt");

    public static bool TryInit()
    {
        var candidates = new List<string>();
        if (File.Exists(SettingsFile)) candidates.Add(File.ReadAllText(SettingsFile).Trim());
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null) { candidates.Add(d.FullName); d = d.Parent; }
        d = new DirectoryInfo(Environment.CurrentDirectory);
        while (d != null) { candidates.Add(d.FullName); d = d.Parent; }
        foreach (var c in candidates)
            if (IsRoot(c)) { Root = c; return true; }
        return false;
    }

    public static bool IsRoot(string dir) =>
        !string.IsNullOrEmpty(dir) && File.Exists(AnimeDatIn(dir));

    static string AnimeDatIn(string root) => Path.Combine(root, "game_data", "romfs", "Data", "Anime", "Anime_EN.dat");

    public static void Set(string dir)
    {
        Root = dir;
        try { File.WriteAllText(SettingsFile, dir); } catch { /* read-only install dir: ignore */ }
    }
}
