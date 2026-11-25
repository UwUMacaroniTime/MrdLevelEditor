using System.Buffers.Binary;

namespace MrdLevelEditor.Formats;

/// <summary>
/// Per-stage camera data from romfs/Data/Database/Map.dat: u32 stride (232), u32 count, u32 1, then rows.
/// Row: +0x00 stage number, +0x20 camera distance, +0x24/+0x28 probable camera offset, +0x2C i32[10] layer depths.
/// </summary>
public sealed class MapDatabase
{
    public float CameraDistance { get; private init; } = 1800;
    public int[] LayerDepth { get; private init; } = { -30000, -10000, -6000, -3000, -1500, 0, 0, 500, 1000, 1400 };

    public static MapDatabase ForStage(uint stage)
    {
        try
        {
            var d = File.ReadAllBytes(GamePaths.MapDatabase);
            int I(int o) => BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(o));
            int stride = I(0), count = I(4);
            for (int i = 0, o = 12; i < count && stride >= 0x54 && o + stride <= d.Length; i++, o += stride)
                if (I(o) == stage && I(o + 0x20) > 0)
                    return new MapDatabase { CameraDistance = I(o + 0x20), LayerDepth = Enumerable.Range(0, 10).Select(l => I(o + 0x2C + l * 4)).ToArray() };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return new MapDatabase();
    }

    /// <summary>Vertical field of view of the game's camera, degrees (clsCamera constructor).</summary>
    public const float FieldOfView = 45;
    /// <summary>Screen-space objects (record "flat" set) are placed in pixels of this screen, from its centre.</summary>
    public const float ScreenWidth = 1920, ScreenHeight = 1080;
    /// <summary>World units the game's screen is high, at gameplay depth and the normal camera distance.</summary>
    public float ViewHeight => 2 * CameraDistance * MathF.Tan(FieldOfView / 2 * MathF.PI / 180);
    public float ViewWidth => ViewHeight * ScreenWidth / ScreenHeight;

    /// <summary>How much of the camera's movement an object on this layer follows: 0 = fixed in the world, near 1 = stuck to the screen.</summary>
    public float Factor(int layer)
    {
        if (layer < 0 || layer >= LayerDepth.Length) return 0;
        float z = -LayerDepth[layer];
        return z + CameraDistance > 1 ? z / (z + CameraDistance) : 0;
    }
}
