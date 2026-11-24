namespace MrdLevelEditor.Formats;

/// <summary>Locates the game_data folder (the one containing romfs/) and the helper tools.</summary>
public static class GamePaths
{
    public static string Root { get; private set; } = "";

    public static string AnimeDat => Path.Combine(Root, "romfs", "Data", "Anime", "Anime_EN.dat");
    public static string MapDir => Path.Combine(Root, "romfs", "Data", "Map");
    public static string TextureCache => Path.Combine(Root, "extracted", "textures");
    public static string ScriptDir => Path.Combine(Root, "extracted", "script");
    public static string Ykcmp => Path.Combine(Root, "tools", "ykcmp.exe");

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
        !string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "romfs", "Data", "Anime", "Anime_EN.dat"));

    public static void Set(string dir)
    {
        Root = dir;
        try { File.WriteAllText(SettingsFile, dir); } catch { /* read-only install dir: ignore */ }
    }
}
