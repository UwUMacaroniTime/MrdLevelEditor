using System.Diagnostics;

namespace MrdLevelEditor.Formats;

/// <summary>Thin wrapper around the user's ykcmp.exe (NIS YKCMP_V1 (de)compressor).</summary>
public static class Ykcmp
{
    /// <param name="data">buffer containing a YKCMP_V1 blob</param>
    /// <param name="offset">byte offset of the "YKCMP_V1" magic inside <paramref name="data"/></param>
    public static byte[] Decompress(byte[] data, int offset)
    {
        var dir = Directory.CreateTempSubdirectory("mrdle_");
        try
        {
            string src = Path.Combine(dir.FullName, "in.bin"), dst = Path.Combine(dir.FullName, "out.bin");
            File.WriteAllBytes(src, data);
            Run($"-q -a {offset} \"{src}\" \"{dst}\"");
            return File.ReadAllBytes(dst);
        }
        finally { try { dir.Delete(true); } catch { } }
    }

    public static byte[] Compress(byte[] data, int level = 1)
    {
        var dir = Directory.CreateTempSubdirectory("mrdle_");
        try
        {
            string src = Path.Combine(dir.FullName, "in.bin"), dst = Path.Combine(dir.FullName, "out.bin");
            File.WriteAllBytes(src, data);
            Run($"-q -c -l {level} \"{src}\" \"{dst}\"");
            return File.ReadAllBytes(dst);
        }
        finally { try { dir.Delete(true); } catch { } }
    }

    static void Run(string args)
    {
        if (!File.Exists(GamePaths.Ykcmp)) throw new FileNotFoundException("ykcmp.exe not found", GamePaths.Ykcmp);
        var psi = new ProcessStartInfo(GamePaths.Ykcmp, args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true,
        };
        using var p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new IOException($"ykcmp.exe {args} failed ({p.ExitCode}): {err}");
    }
}
