using System.Numerics;

namespace MrdLevelEditor.Formats;

/// <summary>
/// A particle effect (FAD type-3 entry whose header type is 3; type 4 are the shaders that draw them).
/// 0x20 FairyEffectHeader { u64 id, u16 emitters, u16 volumes (never used), u32[1], u32 +0x10 emitters, u32 +0x14 volumes, f32 +0x18 life time },
/// then the emitters, 0x380 bytes each; layout from the exe's DWARF.
/// Emission is CFairyEfctPlayer::calc (exe 0x1cf5c0). Everything after a particle's birth happens in the effect's vertex
/// shader, which is a closed formula of its age, so any moment can be worked out without simulating up to it:
/// <see cref="Pose"/> is that shader, and <see cref="Birth"/> the vertex that calc hands it.
/// </summary>
public sealed class FairyEffect
{
    /// <summary>How a curve runs through its four values. From the shader type, so one for all curves of an emitter.</summary>
    public enum CurveKind { Bezier = 0, Linear = 1, Step = 2, Mix = 3 }

    /// <param name="Types">weights of Bezier, linear and step (only <see cref="CurveKind.Mix"/> reads them)</param>
    public readonly record struct Curve(Vector4 Types, Vector4 Values, Vector4 Times, Vector4 Slopes, Vector4 Lengths);

    public sealed class Emitter
    {
        public uint Texture = 0xffffffff;       // resource ID, if textured
        public bool Textured, Round;            // Round: cut to a disc
        public Blend Blend;
        public int DivX, DivY, DivCount; public float TexTime;
        public bool Circle, Edge;               // emits from a circle (else a box); only from its edge
        public float CircleRadius, CircleAngle, BoxX, BoxY, Rotate, LifeTime, Rate, Delay;
        public Vector2 Offset;
        public bool AimByShape, AimByRotate, FaceAim, FaceMotion, OwnHeight;
        public CurveKind Kind; public uint Curved;
        // a value and how far a particle may be off it, either way (the colour is a mix of the two instead)
        public Vector4 LifeSize, LifeSizeRnd, Motion, MotionRnd, Color, Color2, Accel, AccelRnd, Sweep, SweepRnd;
        /// <summary>R, G, B, A, width, height, rotation speed, distance.</summary>
        public Curve[] Curves = new Curve[8];
        public float LongestLife => LifeSize.X + Math.Abs(LifeSizeRnd.X);
    }

    public float LifeTime;
    /// <summary>Seconds until a looping effect starts over.</summary>
    public double PassTime => Math.Max(LifeTime, 1 / 60.0);
    public List<Emitter> Emitters { get; } = new();
    public float LongestLife => Emitters.Count == 0 ? 0 : Emitters.Max(e => e.LongestLife);

    public const int EmitterSize = 0x380;

    public static FairyEffect? Read(byte[] b)
    {
        if (b.Length < 0x40 || BitConverter.ToInt32(b, 0xc) != 3) return null;
        const int h = 0x20;
        int count = BitConverter.ToUInt16(b, h + 8), off = h + BitConverter.ToInt32(b, h + 0x10);
        if (count > 256 || off < h || off + (long)count * EmitterSize > b.Length) return null;
        var fx = new FairyEffect { LifeTime = BitConverter.ToSingle(b, h + 0x18) };
        for (int i = 0; i < count; i++)
        {
            int a = off + i * EmitterSize;
            float F(int o) => BitConverter.ToSingle(b, a + o);
            Vector4 V(int o) => new(F(o), F(o + 4), F(o + 8), F(o + 12));
            int shader = BitConverter.ToInt32(b, a + 0x4c);
            var e = new Emitter
            {
                Texture = BitConverter.ToUInt32(b, a + 8), Round = (shader & 8) != 0, Textured = (shader & 16) != 0, Kind = (CurveKind)(shader >> 5 & 3),
                FaceMotion = (shader & 128) != 0, Blend = (shader & 7) switch { 1 => Blend.Additive, 2 => Blend.Subtract, 3 => Blend.Multiply, 4 => Blend.Screen, _ => Blend.Alpha },
                Circle = b[a + 0x11] == 1, DivX = Math.Max((byte)1, b[a + 0x13]), DivY = Math.Max((byte)1, b[a + 0x14]), DivCount = Math.Max((byte)1, b[a + 0x15]),
                TexTime = F(0x18), CircleRadius = F(0x1c), CircleAngle = F(0x20), BoxX = F(0x24), BoxY = F(0x28),
                Offset = new Vector2(F(0x2c), F(0x30)), Rotate = F(0x34), LifeTime = F(0x38), Rate = F(0x3c), Delay = F(0x40),
                // +0x47, "ignore the effect's angle", has no effect: calc clears it before reading it
                Edge = b[a + 0x44] != 0, AimByShape = b[a + 0x45] != 0, AimByRotate = b[a + 0x46] != 0, FaceAim = b[a + 0x48] != 0, OwnHeight = b[a + 0x49] != 0,
                Curved = BitConverter.ToUInt32(b, a + 0x50),
                LifeSize = V(0x60), LifeSizeRnd = V(0x70), Motion = V(0x80), MotionRnd = V(0x90), Color = V(0xa0), Color2 = V(0xb0),
                Accel = V(0xc0), AccelRnd = V(0xd0), Sweep = V(0xe0), SweepRnd = V(0xf0),
            };
            for (int s = 0; s < 8; s++)
            {
                int o = 0x100 + s * 0x50;
                e.Curves[s] = new Curve(V(o), V(o + 0x10), V(o + 0x20), V(o + 0x30), V(o + 0x40));
            }
            fx.Emitters.Add(e);
        }
        return fx;
    }

    /// <summary>What stays the same for a particle's whole life (the shader's vertex input, minus the age).</summary>
    public struct Birth
    {
        public Vector2 At;                      // in the effect's space
        public float Life; public Vector2 Size;
        public Vector4 Color;
        public Vector2 Velocity, Accel;
        public float Rot, Spin;                 // radians, and per second
        public float Wobble, Orbit;             // "radial" and "tangential" acceleration
        public Vector2 Sweep; public float SweepWeight;
    }

    /// <summary>Where the effect is: for a particle both at its birth and now.</summary>
    public readonly record struct Place(Vector2 Pos, float Rot);

    /// <param name="Axis">half diagonals: from the centre to the bottom right and to the bottom left corner</param>
    public readonly record struct Quad(Vector2 Centre, Vector2 Right, Vector2 Left, Vector4 Color, int Cell);

    /// <summary>A new particle. <paramref name="id"/> picks its random numbers, so the same one always looks the same.</summary>
    public static Birth Spawn(Emitter e, uint id)
    {
        uint n = 0;
        float R() => Rand(id, n++);
        Vector4 R4() => new(R(), R(), R(), R());
        static Vector4 Spread(Vector4 v, Vector4 rnd, Vector4 r) => v + rnd * (r * 2 - Vector4.One);

        Vector2 at; float shapeAim = 0;
        if (e.Circle)
        {
            float angle = e.Rotate - e.CircleAngle / 2 + e.CircleAngle * R();
            float r = e.CircleRadius * (e.Edge ? 1 : R());      // not area-uniform: denser in the middle
            at = Heading(angle) * r;
            shapeAim = angle - e.Rotate;
        }
        else
        {
            if (!e.Edge) at = new Vector2((R() - .5f) * e.BoxX, (R() - .5f) * e.BoxY);
            else
            {
                float s = R(), side = s < .5f ? -1 : 1;
                // as in the exe: top and bottom have width and height swapped, and the aim is in degrees though it is used as radians
                if (R() < .5f) { at = new Vector2(side * e.BoxY / 2, (R() - .5f) * e.BoxX); shapeAim = s < .5f ? 0 : 180; }
                else { at = new Vector2(side * e.BoxX / 2, (R() - .5f) * e.BoxY); shapeAim = s < .5f ? -90 : 90; }
            }
            at = Turn(at, e.Rotate);
        }
        float aim = e.AimByShape ? shapeAim : 0;
        if (e.AimByRotate) aim += e.Rotate;

        Vector4 size = Spread(e.LifeSize, e.LifeSizeRnd, R4()), motion = Spread(e.Motion, e.MotionRnd, R4());
        Vector4 accel = Spread(e.Accel, e.AccelRnd, R4()), sweep = Spread(e.Sweep, e.SweepRnd, R4());
        Vector4 rgb = Vector4.Lerp(e.Color2, e.Color, R()), alpha = Vector4.Lerp(e.Color2, e.Color, R());
        var v = Heading(aim + motion.W) * motion.Z;
        return new Birth
        {
            At = at + e.Offset, Life = size.X, Size = new Vector2(size.Y, e.OwnHeight ? size.Z : size.Y),
            Color = new Vector4(rgb.X, rgb.Y, rgb.Z, alpha.W), Velocity = v, Accel = new Vector2(accel.X, accel.Y),
            Rot = e.FaceAim ? -MathF.Atan2(v.X, v.Y) : motion.X, Spin = motion.Y, Wobble = accel.Z, Orbit = accel.W,
            Sweep = new Vector2(sweep.X, sweep.Y) - at, SweepWeight = sweep.Z,
        };
    }

    /// <summary>The particle at an age in seconds; null once it is dead.</summary>
    public static Quad? Pose(Emitter e, in Birth p, float age, Place born, Place now, Vector2 scale)
    {
        float u = age * (1 / p.Life);
        if (!(u <= 1)) return null;

        Vector2 Travel(in Birth p, float t)
        {
            float u = t * (1 / p.Life);
            var d = (p.Velocity * t + p.Accel * (t * t / 2)) * MathF.Cos(age * p.Wobble);
            d = Turn(d, age * p.Orbit) * At(e, 7, u);
            return d + (p.Sweep - d) * (u * p.SweepWeight);
        }
        var d = Travel(p, age);
        float delta = now.Rot - born.Rot, rot = delta;
        if (e.FaceMotion)
        {
            var step = d - Travel(p, age - 0.005f);     // the picture's down points where it is going
            rot -= MathF.Atan2(step.X, step.Y);
        }
        else rot += p.Rot + p.Spin * age * At(e, 6, u);

        var centre = Turn((p.At + d) * scale, born.Rot + delta) + now.Pos;
        float w = p.Size.X * At(e, 4, u) / 2, h = p.Size.Y * At(e, 5, u) / 2;
        var (sin, cos) = MathF.SinCos(rot);
        var c = p.Color * new Vector4(At(e, 0, u), At(e, 1, u), At(e, 2, u), At(e, 3, u));
        float time = e.TexTime == 0 ? u : age * (1 / e.TexTime);
        int cell = (int)((time - MathF.Floor(time)) * e.DivCount) % e.DivCount;
        return new Quad(centre, Turn(new Vector2(cos * w - sin * h, sin * w + cos * h) * scale, born.Rot),
                        Turn(new Vector2(-cos * w - sin * h, -sin * w + cos * h) * scale, born.Rot), c, cell);
    }

    static float At(Emitter e, int channel, float t)
    {
        if ((e.Curved >> channel & 1) == 0) return 1;
        ref var c = ref e.Curves[channel];
        Vector4 v = c.Values, at = c.Times, s = c.Slopes, len = c.Lengths;
        float linear = Sat(t / len.X) * s.X + Sat((t - at.X) / len.Y) * s.Y + Sat((t - at.Y) / len.Z) * s.Z;
        float Bezier()
        {
            float u = linear, w = 1 - u;        // the lines give the progress along it
            return w * w * w * v.X + 3 * u * w * w * v.Y + 3 * u * u * w * v.Z + u * u * u * v.W;
        }
        float Step() => v.X + Sat((t - at.Z) / len.X) * s.X + Sat((t - at.W) / len.Z) * s.Z;
        return e.Kind switch
        {
            CurveKind.Bezier => Bezier(),
            CurveKind.Linear => v.X + linear,
            CurveKind.Step => Step(),
            _ => c.Types.X * Bezier() + c.Types.Y * (v.X + linear) + c.Types.Z * Step(),
        };
    }

    /// <summary>0..1; as on the GPU, not-a-number (0/0 in unused parts of a curve) is 0.</summary>
    static float Sat(float v) => v > 0 ? Math.Min(v, 1) : 0;
    /// <summary>0 is up, growing clockwise.</summary>
    static Vector2 Heading(float a) => new(MathF.Sin(a), -MathF.Cos(a));
    static Vector2 Turn(Vector2 v, float a)
    {
        var (s, c) = MathF.SinCos(a);
        return new Vector2(v.X * c - v.Y * s, v.X * s + v.Y * c);
    }

    /// <summary>When an emitter has made a particle, in effect seconds. Id: which pass over the effect, and which one of that pass.</summary>
    public readonly record struct Emission(double At, int Pass, int Index);

    /// <summary>Particles born after <paramref name="from"/> and up to <paramref name="to"/>, oldest first.</summary>
    /// <param name="passes">how often the effect runs through its life time before it stops emitting</param>
    public IEnumerable<Emission> Emissions(Emitter e, double from, double to, float rateScale, int passes)
    {
        double step = 1 / ((double)e.Rate * rateScale), life = PassTime;
        if (!(step > 0)) yield break;
        double late = 0;        // a long gap between two particles carries on into the next pass
        for (int pass = 0; pass < passes && pass * life <= to; pass++)
        {
            double t = Math.Max(late, e.Delay), end = Math.Min(life, (double)e.Delay + e.LifeTime), began = pass * life;
            int n = t < end ? (int)Math.Min(Math.Ceiling((end - t) / step), 1e6) : 0;
            int k = began + t > from || double.IsInfinity(step) ? 0 : (int)Math.Min(n, Math.Floor((from - began - t) / step));
            for (; k < n; k++)
            {
                double at = k == 0 ? began + t : began + t + k * step;
                if (at > to) break;
                if (at > from) yield return new Emission(at, pass, k);
            }
            late = (n == 0 ? t : t + n * step) - life;
        }
    }

    static float Rand(uint id, uint n)
    {
        uint h = id * 0x9e3779b1 ^ (n + 1) * 0x85ebca77;
        h ^= h >> 15; h *= 0x2c1b3c6d; h ^= h >> 12; h *= 0x297a2d39; h ^= h >> 15;
        return (h & 0xffffff) / 16777216f;
    }

    public static uint Mix(uint seed, int value)
    {
        uint h = (seed ^ seed >> 16) * 0x7feb352d + (uint)value;
        h = (h ^ h >> 15) * 0x846ca68b;
        return h ^ h >> 13;
    }
}
