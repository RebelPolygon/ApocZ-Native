namespace ApocZ.Installer.Effects;

/// <summary>
/// Shadow Quality (ApocZ.Compat.Shadows) needs to change numbers the lighting pass has as shader literals: the
/// sun shadow maps' sizes (texel offsets of the filter taps and the scale its bilinear weights come from) and the
/// distance at which it switches from the near to the far map. DirectLight's pixel shaders get those literals as
/// uniforms instead of defs, each bound to an effect parameter whose default is the literal, so the original
/// values stay in place until the game (through compat) sets others. Each literal is matched by all four of its
/// values; one that doesn't occur is simply not promoted, and its preset values then have no effect.
/// </summary>
static class ShadowConstants
{
    // Name, literal (x, y, z, w). Comments: the component Shadows sets; the others keep their values.
    static readonly (string Name, float[] Values)[] Literals =
    [
        ("ApocZShadowNear", [512f, 5e-5f, 0.01f, 0.001f]),                     // x: near map size
        ("ApocZShadowNearTaps", [-1f / 512, 1f / 512, 1f, 0f]),                // x, y: -/+ one near-map texel
        ("ApocZShadowFar", [1024f, 4.99e-5f, 3.3333334e-5f, 0.2f]),            // x: far map size
        ("ApocZShadowFarTaps", [-3.5e-4f, -4000f, -1f / 1024, 1f / 1024]),     // z, w: -/+ one far-map texel
        ("ApocZShadowSplit", [2f, 500f, -1e-5f, 0f]),                          // y: near map within this distance
    ];

    public const string Effect = "DirectLight";

    /// <summary>For DirectLight, a promote function for the translator; null for other effects.</summary>
    public static Func<uint[], string?>? Promote(string effectName) => effectName != Effect ? null : values =>
    {
        foreach (var (name, v) in Literals)
            if (Enumerable.Range(0, 4).All(i => values[i] == BitConverter.SingleToUInt32Bits(v[i]))) return name;
        return null;
    };

    /// <summary>Adds the parameters (float4, default = the literal) to DirectLight, cloning the shape of one of its
    /// own float4 parameters.</summary>
    public static void AddParameters(string effectName, D3DEffect fx)
    {
        if (effectName != Effect) return;
        var template = fx.Parameters.FirstOrDefault(p => p.Value is { Class: SymbolClass.Vector, Type: SymbolType.Float, Columns: 4, Rows: 1, Elements: 0 });
        if (template == null) return;
        foreach (var (name, v) in Literals)
        {
            if (fx.Parameters.Any(p => p.Value.Name == name)) continue;
            var data = new byte[16];
            for (int i = 0; i < 4; i++) BitConverter.TryWriteBytes(data.AsSpan(i * 4), v[i]);
            fx.Parameters.Add(new EffectAnnotatedValue
            {
                Flags = template.Flags,
                Value = new EffectValue { Type = SymbolType.Float, Class = SymbolClass.Vector, Name = name, Columns = 4, Rows = 1, Data = data },
            });
        }
    }
}
