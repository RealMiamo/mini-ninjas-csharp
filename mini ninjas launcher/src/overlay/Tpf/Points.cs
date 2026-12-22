namespace MiniNinjas.Overlay.Tpf;

/// <summary>Three numbers: a point, a direction or a color. <see cref="F4"/>: with a fourth.</summary>
/// <remarks>
/// ⚠ OUR OWN, NOT System.Numerics: for 32-bit the compiler (ILC 10.0.3) makes broken code of Vector3. Seen in the test of
/// the snow pile (2026-12-17): an access violation where one was set, and after a small change "Code generation failed".
/// </remarks>
internal struct F3(float x, float y, float z)
{
    public float X = x, Y = y, Z = z;

    public F3(float all) : this(all, all, all) { }

    public static F3 Zero => new(0, 0, 0);
    public static F3 One => new(1, 1, 1);
    public static F3 Up => new(0, 1, 0);

    public static F3 operator +(F3 a, F3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static F3 operator -(F3 a, F3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static F3 operator -(F3 a) => new(-a.X, -a.Y, -a.Z);
    public static F3 operator *(F3 a, float k) => new(a.X * k, a.Y * k, a.Z * k);
    public static F3 operator *(float k, F3 a) => a * k;
    public static F3 operator /(F3 a, float k) => new(a.X / k, a.Y / k, a.Z / k);

    public readonly float Length() => MathF.Sqrt(X * X + Y * Y + Z * Z);

    public static float Dot(F3 a, F3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    public static F3 Cross(F3 a, F3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    public static F3 Normalize(F3 a) => a / a.Length();
    public static F3 Min(F3 a, F3 b) => new(MathF.Min(a.X, b.X), MathF.Min(a.Y, b.Y), MathF.Min(a.Z, b.Z));
    public static F3 Max(F3 a, F3 b) => new(MathF.Max(a.X, b.X), MathF.Max(a.Y, b.Y), MathF.Max(a.Z, b.Z));
    public static F3 Abs(F3 a) => new(MathF.Abs(a.X), MathF.Abs(a.Y), MathF.Abs(a.Z));
    public static F3 Lerp(F3 a, F3 b, float k) => a + (b - a) * k;
}

internal struct F4(float x, float y, float z, float w)
{
    public float X = x, Y = y, Z = z, W = w;

    public F4(F3 v, float w) : this(v.X, v.Y, v.Z, w) { }

    public static F4 operator +(F4 a, F4 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z, a.W + b.W);
    public static F4 operator *(F4 a, float k) => new(a.X * k, a.Y * k, a.Z * k, a.W * k);
    public static F4 operator *(float k, F4 a) => a * k;
    public static F4 operator /(F4 a, float k) => a * (1 / k);
}
