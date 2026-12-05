using Microsoft.Xna.Framework.Graphics.PackedVector;

namespace ApocZ.Compat;

/// <summary>
/// NormalizedByte4 packs each component as a signed byte. FNA packs with (uint)Math.Round(value * 127), which wrapped
/// negative values into the right byte on older runtimes; since .NET 9 a negative double converts to uint as 0, so
/// every negative component was sent as 0. The game packs vehicle directions this way (the join download and every
/// driving update), so a car facing a negative X or Z arrived with a zero or wrong direction, and normalising a zero
/// direction made its position NaN. The relinker sends the game's NormalizedByte4 constructions here instead; FNA
/// itself stays unmodified, and unpacking (ToVector4) was always right.
/// </summary>
public static class PackedFix
{
    static uint Signed(float v) => (byte)(sbyte)Math.Round(Math.Clamp(v, -1f, 1f) * 127f);

    static uint Pack(float x, float y, float z, float w) => Signed(x) | Signed(y) << 8 | Signed(z) << 16 | Signed(w) << 24;

    /// <summary>For "newobj NormalizedByte4(x, y, z, w)".</summary>
    public static NormalizedByte4 NewNormalizedByte4(float x, float y, float z, float w) => new() { PackedValue = Pack(x, y, z, w) };

    /// <summary>For "call NormalizedByte4::.ctor(x, y, z, w)" on a local.</summary>
    public static void InitNormalizedByte4(ref NormalizedByte4 target, float x, float y, float z, float w) =>
        target = new NormalizedByte4 { PackedValue = Pack(x, y, z, w) };
}
