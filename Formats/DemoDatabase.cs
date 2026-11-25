using System.Buffers.Binary;
using System.Text;

namespace MrdLevelEditor.Formats;

/// <summary>Demo IDs and script names from Database/Demo.dat: u32 stride, u32 count, u32 1, then rows (ID at 0, name at 8).</summary>
public static class DemoDatabase
{
    static IReadOnlyDictionary<int, string>? names;

    /// <summary>Empty if the file is missing or unreadable.</summary>
    public static IReadOnlyDictionary<int, string> Names => names ??= Read();

    static Dictionary<int, string> Read()
    {
        var result = new Dictionary<int, string>();
        try
        {
            var d = File.ReadAllBytes(GamePaths.DemoDatabase);
            if (d.Length < 12) return result;
            int I(int o) => BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(o));
            int stride = I(0), count = I(4);
            for (int i = 0, o = 12; i < count && stride >= 24 && o <= d.Length - stride; i++, o += stride)
                result.TryAdd(I(o), Encoding.Latin1.GetString(d, o + 8, 16).Split('\0')[0]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return result;
    }
}
