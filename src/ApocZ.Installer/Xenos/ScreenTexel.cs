using System.Globalization;

namespace ApocZ.Installer.Xenos;

/// <summary>
/// Some Xbox pixel shaders turn the pixel position (vPos) into a texture coordinate with a hard-coded texel size:
/// 1 / (1040, 600), the console's G-buffer (the soft particles read the depth buffer that way), or 1 / (1280, 720),
/// its back buffer (the screen-space "post" particles read the scene and depth that way). At any other 3D or output
/// resolution the coordinate runs past 1, so particles showed a shrunken copy of the picture and were cut off along
/// box-shaped edges. Such a literal is emitted as a uniform instead of a `def`, named
/// <c>ApocZ_GBufferTexel_ZZZZZZZZ_WWWWWWWW</c> or <c>ApocZ_BackBufferTexel_...</c> (its z and w, which the shader also
/// uses, in hex); a shader with the back-buffer kind also offsets vPos by <c>ApocZ_PixelOrigin</c> (where the
/// game's 1280x720 picture starts in a larger back buffer). The converter adds matching effect parameters whose
/// defaults are the original values, so nothing changes unless ApocZ.Compat.VirtualScreen sets them.
/// </summary>
public static class ScreenTexel
{
    public const string GBufferPrefix = "ApocZ_GBufferTexel_", BackBufferPrefix = "ApocZ_BackBufferTexel_", Origin = "ApocZ_PixelOrigin";
    static readonly (uint X, uint Y, string Prefix)[] Kinds =
    [
        (Bits(1f / 1040f), Bits(1f / 600f), GBufferPrefix),
        (Bits(1f / 1280f), Bits(1f / 720f), BackBufferPrefix),
    ];

    static uint Bits(float f) => BitConverter.SingleToUInt32Bits(f);

    /// <summary>Float4 vector type for the constant table (D3DXPC_VECTOR, D3DXPT_FLOAT, 1x4).</summary>
    public static readonly XenosType Type = new(1, 3, 1, 4, 1, []);

    public static bool Matches(uint[] values) => Prefix(values) != null;

    public static bool IsBackBuffer(uint[] values) => Prefix(values) == BackBufferPrefix;

    static string? Prefix(uint[] values) =>
        values.Length == 4 ? Kinds.FirstOrDefault(k => k.X == values[0] && k.Y == values[1]).Prefix : null;

    public static string Name(uint[] values) => $"{Prefix(values)}{values[2]:X8}_{values[3]:X8}";

    /// <summary>A uniform's default value, from its name: the literal it replaced, or (0, 0, 0, 0) for the origin.</summary>
    public static bool TryDefault(string name, out float[] value)
    {
        value = [];
        if (name == Origin) { value = [0, 0, 0, 0]; return true; }
        var kind = Kinds.FirstOrDefault(k => name.StartsWith(k.Prefix));
        if (kind.Prefix == null) return false;
        var parts = name[kind.Prefix.Length..].Split('_');
        if (parts.Length != 2 || !uint.TryParse(parts[0], NumberStyles.HexNumber, null, out uint z) || !uint.TryParse(parts[1], NumberStyles.HexNumber, null, out uint w)) return false;
        value = [BitConverter.UInt32BitsToSingle(kind.X), BitConverter.UInt32BitsToSingle(kind.Y), BitConverter.UInt32BitsToSingle(z), BitConverter.UInt32BitsToSingle(w)];
        return true;
    }
}
