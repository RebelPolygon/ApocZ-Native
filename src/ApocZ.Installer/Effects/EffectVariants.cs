using System.Buffers.Binary;

namespace ApocZ.Installer.Effects;

/// <summary>
/// Extra copies of a few passes whose draw distance is a constant inside the shader, for the draw-distance presets
/// (ApocZ.Compat.DrawDistance). Each copy is the translated pass with one fade slope divided by a scale, appended to
/// the same technique and named "&lt;pass&gt;@&lt;scale&gt;" (e.g. "P5@1.5"); the game keeps applying the original pass
/// unless a preset asks for a scale, in which case the patched draw code picks the copy by name. The original
/// passes are untouched, so the console preset draws exactly what it did.
///
/// - Grass (ShaderTerrain T_Terrain/P5, pixel shader): alpha = saturate(4 - 0.001 d), fully gone at 4000 units.
/// - Mesh trees (PropModel T_Basic/P5_Tree_LOD_1, pixel shader): alpha = saturate(5.5 - 0.001 d), dissolved at
///   5500 units, where the billboards (ShaderTerrain P6, fading in at nearFadeDist) take over.
/// Dividing the 0.001 slope by s moves the whole fade out by s and leaves everything nearer unchanged.
/// </summary>
static class EffectVariants
{
    /// <summary>The scales the presets use (DrawDistance.GrassScale / TreeScale); any other scale falls back to the original pass.</summary>
    public static readonly float[] Scales = [1.5f, 2f];

    sealed record Variant(string EffectPrefix, string Pass, int Register, int Component, float Slope);

    static readonly Variant[] Variants =
    [
        new("ShaderTerrain", "P5", 220, 1, 0.001f),
        new("PropModel", "P5_Tree_LOD_1", 220, 3, 0.001f),
    ];

    public static void Add(string effectName, D3DEffect fx, Action<string> log)
    {
        foreach (var v in Variants.Where(v => effectName.StartsWith(v.EffectPrefix)))
            foreach (var tech in fx.Techniques)
            {
                var pass = tech.Passes.FirstOrDefault(p => p.Name == v.Pass);
                if (pass == null || tech.Passes.Any(p => p.Name?.StartsWith(v.Pass + "@") == true)) continue;
                int ps = pass.States.FindIndex(s => s.Type == D3DEffect.StatePixelShader);
                var code = ps < 0 ? null : fx.Objects.FirstOrDefault(o => o.Large && o.Technique == fx.Techniques.IndexOf(tech)
                    && o.Pass == (uint)tech.Passes.IndexOf(pass) && o.State == (uint)ps)?.Data;
                if (code == null || FindDef(code, v.Register, v.Component, v.Slope) < 0)
                {
                    log($"  ! {effectName} {tech.Name}/{v.Pass}: fade constant not found; no draw-distance variants");
                    continue;
                }
                foreach (float scale in Scales)
                {
                    var copy = new EffectPass { Name = $"{v.Pass}@{scale.ToString(System.Globalization.CultureInfo.InvariantCulture)}", Annotations = pass.Annotations };
                    int t = fx.Techniques.IndexOf(tech), p = tech.Passes.Count;
                    for (int si = 0; si < pass.States.Count; si++)
                    {
                        var s = pass.States[si];
                        var state = new EffectState { Type = s.Type, Unknown = s.Unknown, Value = CopyValue(s.Value) };
                        if (s.Type is D3DEffect.StateVertexShader or D3DEffect.StatePixelShader)
                        {
                            var original = fx.Objects.First(o => o.Large && o.Technique == t && o.Pass == (uint)tech.Passes.IndexOf(pass) && o.State == (uint)si);
                            var data = (byte[])original.Data.Clone();
                            if (s.Type == D3DEffect.StatePixelShader)
                                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(FindDef(data, v.Register, v.Component, v.Slope)), v.Slope / scale);
                            uint index = fx.ObjectCount++;
                            state.Value.ObjectIndices = [index];
                            fx.Objects.Add(new EffectObjectData
                            {
                                Large = true, Technique = t, Pass = (uint)p, Unknown = original.Unknown, State = (uint)si, Kind = original.Kind, Data = data,
                            });
                        }
                        copy.States.Add(state);
                    }
                    tech.Passes.Add(copy);
                }
                log($"  {effectName} {tech.Name}/{v.Pass}: draw-distance variants {string.Join(", ", Scales.Select(s => $"x{s}"))}");
            }
    }

    static EffectValue CopyValue(EffectValue v) => new()
    {
        Type = v.Type, Class = v.Class, Name = v.Name, Semantic = v.Semantic, Elements = v.Elements, Columns = v.Columns, Rows = v.Rows,
        Members = v.Members, Data = (byte[])v.Data.Clone(), ObjectIndices = (uint[])v.ObjectIndices.Clone(), SamplerStates = v.SamplerStates,
    };

    /// <summary>Byte offset of component <paramref name="component"/> of `def c<paramref name="register"/>` in SM3 bytecode, if
    /// that component holds <paramref name="value"/>; otherwise -1.</summary>
    static int FindDef(byte[] code, int register, int component, float value)
    {
        int p = 4;   // after the version token
        while (p + 4 <= code.Length)
        {
            uint tok = BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(p));
            uint op = tok & 0xFFFF;
            if (op == 0xFFFF) break;                                   // end
            if (op == 0xFFFE) { p += 4 + (int)(tok >> 16) * 4; continue; }   // comment (constant table)
            int length = (int)((tok >> 24) & 0xF);
            if (op == 0x51 && length == 5)                             // def
            {
                uint dst = BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(p + 4));
                uint type = ((dst >> 28) & 7) | ((dst >> 8) & 0x18);
                if (type == 2 && (dst & 0x7FF) == register)            // D3DSPR_CONST
                {
                    int at = p + 8 + component * 4;
                    return Math.Abs(BinaryPrimitives.ReadSingleLittleEndian(code.AsSpan(at)) - value) < value * 1e-4f ? at : -1;
                }
            }
            p += 4 + length * 4;
        }
        return -1;
    }
}
