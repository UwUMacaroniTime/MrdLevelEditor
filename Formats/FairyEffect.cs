using System.Numerics;

namespace MrdLevelEditor.Formats;

/// <summary>
/// A particle effect bank entry (resource type 3), read for previewing only. After the 0x20 resource header comes
/// FairyEffectHeader { u64 id, u16 emitters, u16 volumes, u16[2], u32 emitterOffset, u32 volumeOffset, f32 lifeTime }
/// and then FairyEffectEmitter records of 0x380 bytes (layout from the game's DWARF). How the game moves particles is
/// approximated: emission times, random ranges and colour/size curves follow the data, the finer physics do not.
/// </summary>
public sealed class FairyEffect
{
    public sealed class Emitter
    {
        public long TexRes;
        public byte ParticleType, Shape, Blend, DivX, DivY, DivCount;
        public float TexTime, CircleRadius, CircleAngle, BoxX, BoxY, Rotate, LifeTime, Rate, Delay;
        public Vector2 Offset;
        public bool ShapeAngle, XYScale;
        public uint SplineEnable;
        // CRandF4 pairs: a value and a random range
        public Vector4 LifeSize, LifeSizeRnd, Motion, MotionRnd, Color, ColorRnd, Accel, AccelRnd;
        /// <summary>R, G, B, A, size X, size Y, rotation speed, speed: four control values each.</summary>
        public Vector4[] Splines = new Vector4[8];
    }

    public string Name = "";
    public float LifeTime;
    public List<Emitter> Emitters { get; } = new();

    public const int EmitterSize = 0x380;

    public static FairyEffect? Read(byte[] b, string name)
    {
        if (b.Length < 0x40 || BitConverter.ToInt32(b, 0xc) != 3) return null;
        const int h = 0x20;
        int count = BitConverter.ToUInt16(b, h + 8), off = h + BitConverter.ToInt32(b, h + 0x10);
        if (count > 256 || off < h || off + (long)count * EmitterSize > b.Length) return null;
        var fx = new FairyEffect { Name = name, LifeTime = BitConverter.ToSingle(b, h + 0x18) };
        for (int i = 0; i < count; i++)
        {
            int a = off + i * EmitterSize;
            float F(int o) => BitConverter.ToSingle(b, a + o);
            Vector4 V(int o) => new(F(o), F(o + 4), F(o + 8), F(o + 12));
            var e = new Emitter
            {
                TexRes = BitConverter.ToInt64(b, a + 8), ParticleType = b[a + 0x10], Shape = b[a + 0x11], Blend = b[a + 0x12],
                DivX = Math.Max((byte)1, b[a + 0x13]), DivY = Math.Max((byte)1, b[a + 0x14]), DivCount = Math.Max((byte)1, b[a + 0x15]),
                TexTime = F(0x18), CircleRadius = F(0x1c), CircleAngle = F(0x20), BoxX = F(0x24), BoxY = F(0x28),
                Offset = new Vector2(F(0x2c), F(0x30)), Rotate = F(0x34), LifeTime = F(0x38), Rate = F(0x3c), Delay = F(0x40),
                ShapeAngle = b[a + 0x45] != 0, XYScale = b[a + 0x49] != 0, SplineEnable = BitConverter.ToUInt32(b, a + 0x50),
                LifeSize = V(0x60), LifeSizeRnd = V(0x70), Motion = V(0x80), MotionRnd = V(0x90),
                Color = V(0xa0), ColorRnd = V(0xb0), Accel = V(0xc0), AccelRnd = V(0xd0),
            };
            for (int s = 0; s < 8; s++) e.Splines[s] = V(0x100 + s * 0x50 + 0x10);
            fx.Emitters.Add(e);
        }
        return fx;
    }

    public readonly record struct Particle(int Emitter, Vector2 Pos, Vector2 Size, float Rot, Vector4 Color, int Cell);

    /// <summary>Particles alive <paramref name="t"/> seconds after the effect started, in the effect's own space.</summary>
    public List<Particle> At(float t, int max = 3000)
    {
        var o = new List<Particle>();
        if (t < 0) return o;
        for (int ei = 0; ei < Emitters.Count; ei++)
        {
            var e = Emitters[ei];
            float span = e.LifeTime > 0 ? e.LifeTime : LifeTime > 0 ? LifeTime : 0;
            int n = e.Rate > 0 ? Math.Max(1, (int)MathF.Ceiling(span * e.Rate)) : 1;
            n = Math.Min(n, max);
            for (int i = 0; i < n && o.Count < max; i++)
            {
                float born = e.Delay + (e.Rate > 0 ? i / e.Rate : 0), age = t - born;
                if (age < 0) break;
                float R(int ch) => Rand(ei, i, ch) * 2 - 1;         // -1..1
                float life = Math.Max(0.02f, e.LifeSize.X + e.LifeSizeRnd.X * R(0));
                if (age >= life) continue;
                float u = age / life;
                // where on the emitter it starts
                Vector2 p; float radial = 0;
                if (e.Shape == 1)
                {
                    float ang = Rand(ei, i, 1) * (e.CircleAngle > 0 ? e.CircleAngle : MathF.Tau);
                    float r = e.CircleRadius * MathF.Sqrt(Rand(ei, i, 2));
                    radial = ang;
                    p = new Vector2(MathF.Sin(ang), -MathF.Cos(ang)) * r;
                }
                else p = new Vector2(R(1) * e.BoxX / 2, R(2) * e.BoxY / 2);
                if (e.Rotate != 0) p = Vector2.Transform(p, Matrix3x2.CreateRotation(e.Rotate));
                p += e.Offset;
                // how it moves: direction 0 is up, angles clockwise
                float speed = e.Motion.Z + e.MotionRnd.Z * R(3);
                float dir = (e.ShapeAngle && e.Shape == 1 ? radial : e.Motion.W) + e.MotionRnd.W * R(4) + e.Rotate;
                var v = new Vector2(MathF.Sin(dir), -MathF.Cos(dir)) * speed * Curve(e, 7, u, 1);
                var acc = new Vector2(e.Accel.X + e.AccelRnd.X * R(5), e.Accel.Y + e.AccelRnd.Y * R(6));
                p += v * age + acc * (age * age / 2);
                float rot = e.Motion.X + e.MotionRnd.X * R(7) + (e.Motion.Y + e.MotionRnd.Y * R(8)) * Curve(e, 6, u, 1) * age;
                float sx = e.LifeSize.Y + e.LifeSizeRnd.Y * R(9);
                float sy = e.XYScale ? e.LifeSize.Z + e.LifeSizeRnd.Z * R(10) : sx;
                var size = new Vector2(Math.Max(0, sx * Curve(e, 4, u, 1)), Math.Max(0, sy * Curve(e, e.XYScale ? 5 : 4, u, 1)));
                var col = Vector4.Lerp(e.Color, e.ColorRnd, Rand(ei, i, 11));
                col = new Vector4(col.X * Curve(e, 0, u, 1), col.Y * Curve(e, 1, u, 1), col.Z * Curve(e, 2, u, 1), col.W * Curve(e, 3, u, 1));
                col = Vector4.Clamp(col, Vector4.Zero, Vector4.One);
                int cells = Math.Min(e.DivCount, e.DivX * e.DivY);
                int cell = cells <= 1 ? 0 : e.TexTime > 0 ? (int)(age / e.TexTime) % cells : (int)(Rand(ei, i, 12) * cells) % cells;
                if (size.X > 0 && size.Y > 0 && col.W > 0.002f) o.Add(new Particle(ei, p, size, rot, col, cell));
            }
        }
        return o;
    }

    /// <summary>The emitter's curve for a channel at 0..1 of a particle's life (a cubic Bezier through its four values).</summary>
    static float Curve(Emitter e, int ch, float u, float none)
    {
        if ((e.SplineEnable >> ch & 1) == 0) return none;
        var v = e.Splines[ch];
        float w = 1 - u;
        return w * w * w * v.X + 3 * w * w * u * v.Y + 3 * w * u * u * v.Z + u * u * u * v.W;
    }

    static float Rand(int e, int i, int ch)
    {
        uint h = (uint)(e * 73856093) ^ (uint)(i * 19349663) ^ (uint)(ch * 83492791) ^ 0x9e3779b9;
        h ^= h >> 16; h *= 0x7feb352d; h ^= h >> 15; h *= 0x846ca68b; h ^= h >> 16;
        return (h & 0xffffff) / 16777216f;
    }

    /// <summary>How long (seconds) the effect has particles: emission plus the longest life.</summary>
    public float Duration => Emitters.Count == 0 ? 0 : Emitters.Max(e => e.Delay + Math.Max(e.LifeTime, LifeTime) + e.LifeSize.X + Math.Abs(e.LifeSizeRnd.X));
}
