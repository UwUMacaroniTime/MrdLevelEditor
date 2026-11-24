using System.Text;

namespace MrdLevelEditor.Formats;

/// <summary>PS_FS_V1 container: "PS_FS_V1", u64 count, then count x { char name[0x30]; u64 size; u64 offset; }.</summary>
public sealed class PsFs
{
    public record Entry(string Name, long Size, long Offset);

    public string Path { get; }
    public List<Entry> Entries { get; } = new();

    public PsFs(string path)
    {
        Path = path;
        using var f = File.OpenRead(path);
        using var br = new BinaryReader(f);
        var magic = Encoding.ASCII.GetString(br.ReadBytes(8));
        if (magic != "PS_FS_V1") throw new InvalidDataException($"{path}: not a PS_FS_V1 container");
        long n = br.ReadInt64();
        for (long i = 0; i < n; i++)
        {
            var nameBytes = br.ReadBytes(0x30);
            int z = Array.IndexOf(nameBytes, (byte)0);
            var name = Encoding.UTF8.GetString(nameBytes, 0, z < 0 ? nameBytes.Length : z);
            long size = br.ReadInt64(), off = br.ReadInt64();
            Entries.Add(new Entry(name, size, off));
        }
    }

    public Entry Get(string name) => Entries.First(e => e.Name == name);
}
