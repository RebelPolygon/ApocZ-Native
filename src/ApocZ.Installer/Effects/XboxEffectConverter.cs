using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace ApocZ.Installer.Effects;

/// <summary>
/// Converts an Xbox 360 effect into a PC effect FNA can load. The effect's interface (parameters,
/// defaults, techniques, passes, render/sampler states) is taken from the user's copy and translated
/// to PC numbering; only the shaders are replaced, with this project's own SM3 shaders.
/// </summary>
public sealed class XboxEffectConverter
{
    readonly ShaderLibrary _shaders;
    readonly Action<string> _log;

    public XboxEffectConverter(ShaderLibrary shaders, Action<string> log)
    {
        _shaders = shaders;
        _log = log;
    }

    // Xbox 360 effect state table index -> PC (MojoShader) index. Only states the game uses are listed;
    // the Xbox numbering was identified from how each state is used across the game's effects.
    static readonly Dictionary<uint, uint> RenderStateMap = new()
    {
        [0] = 0,     // ZEnable
        [2] = 3,     // ZWriteEnable (always set together with ZEnable, to the same value)
        [42] = 73,   // ColorWriteEnable (always 15 = RGBA)
        [92] = D3DEffect.StateVertexShader,
        [93] = D3DEffect.StatePixelShader,
    };

    const uint XboxSamplerTexture = 110;   // Texture, AddressU/V/W, BorderColor, Mag/Min/MipFilter follow in PC order

    public D3DEffect Convert(string effectName, D3DEffect fx)
    {
        foreach (var p in fx.Parameters.Where(p => p.Value.IsSampler))
            p.Value.SamplerStates = p.Value.SamplerStates.Select(ConvertSamplerState).Where(s => s != null).ToList()!;

        // The Xbox shaders, by the object slot the pass states refer to. A shader shared by several
        // passes is stored once, attached to the first (technique, pass, state) that uses it.
        var xboxShaders = new Dictionary<uint, byte[]>();
        foreach (var o in fx.Objects.Where(o => o.Large && o.Technique >= 0))
            xboxShaders[fx.Techniques[o.Technique].Passes[(int)o.Pass].States[(int)o.State].Value.ObjectIndices[0]] = o.Data;
        var translated = new Dictionary<uint, byte[]?>();

        // Every pass gets its own fresh shader objects so passes that shared an Xbox shader can
        // still get different replacements.
        var templateLarge = fx.Objects.FirstOrDefault(o => o.Large && o.Technique >= 0);
        fx.Objects.RemoveAll(o => o.Large && o.Technique >= 0);
        var effectShaders = _shaders.ForEffect(effectName);
        ShadowConstants.AddParameters(effectName, fx);   // Shadow Quality: lighting-pass literals as parameters
        var paramNames = fx.Parameters.Select(p => p.Value.Name).Where(n => n != null).ToHashSet();
        int overrides = 0, translations = 0, placeholders = 0;

        for (int t = 0; t < fx.Techniques.Count; t++)
        {
            var tech = fx.Techniques[t];
            for (int pi = 0; pi < tech.Passes.Count; pi++)
            {
                var pass = tech.Passes[pi];
                var states = new List<EffectState>();
                foreach (var s in pass.States)
                {
                    if (!RenderStateMap.TryGetValue(s.Type, out uint pcType))
                    {
                        _log($"  ! {effectName} {tech.Name}/{pass.Name}: unknown Xbox render state {s.Type}, dropped");
                        continue;
                    }
                    s.Type = pcType;
                    states.Add(s);
                }
                pass.States = states;

                string key = $"{tech.Name}/{pass.Name}";
                var entry = effectShaders?.Passes.GetValueOrDefault(key);
                uint pixelOutputs = 0xF;   // colour targets the pass's pixel shader writes (bits 0-3)
                foreach (var (stateType, stage) in new[] { (D3DEffect.StateVertexShader, "vs"), (D3DEffect.StatePixelShader, "ps") })
                {
                    int stateIndex = pass.States.FindIndex(s => s.Type == stateType);
                    if (stateIndex < 0) continue;
                    // Priority: a hand-written override from shaders/, then the translated Xbox shader,
                    // then the placeholder (draws nothing).
                    byte[]? code = null;
                    if (entry != null) { code = _shaders.Load(effectName, stage == "vs" ? entry.Vs : entry.Ps, stage); overrides++; }
                    else if ((Environment.GetEnvironmentVariable("APOCZ_DEBUG_PLACEHOLDER") ?? "").Split(',').Contains(effectName))
                    { code = _shaders.Placeholder(stage); placeholders++; }   // developer aid: switch an effect off
                    else
                    {
                        uint xboxObject = pass.States[stateIndex].Value.ObjectIndices[0];
                        if (!translated.TryGetValue(xboxObject, out code))
                        {
                            code = null;
                            if (xboxShaders.TryGetValue(xboxObject, out var xbox) && ApocZ.Installer.Xenos.XenosShader.IsContainer(xbox))
                            {
                                try { code = ApocZ.Installer.Xenos.XenosTranslator.Translate(ApocZ.Installer.Xenos.XenosShader.Read(xbox), DebugTint(effectName), ShadowConstants.Promote(effectName)); }
                                catch (Exception e) when (e is ApocZ.Installer.Xenos.XenosTranslationException or InvalidDataException or IndexOutOfRangeException or ArgumentOutOfRangeException)
                                { _log($"  ! {effectName} {key} {stage}: not translated ({e.Message}); using the placeholder"); }
                            }
                            translated[xboxObject] = code;
                        }
                        if (code != null) AddScreenTexelParameters(fx, code, paramNames);
                        var missing = code == null ? [] : ShaderConstants(code).Where(n => !paramNames.Contains(n)).ToList();
                        if (missing.Count > 0)
                        {
                            _log($"  ! {effectName} {key} {stage}: uses {string.Join(", ", missing)}, which the effect does not declare; using the placeholder");
                            code = null;
                        }
                        if (code != null)
                        {
                            translations++;
                            if (stage == "ps") pixelOutputs = ApocZ.Installer.Xenos.XenosShader.Read(xboxShaders[xboxObject]).PixelOutputs & 0xF;
                        }
                        else { code = _shaders.Placeholder(stage); placeholders++; }
                    }
                    foreach (var name in ShaderConstants(code).Where(n => !paramNames.Contains(n)))
                        throw new InvalidDataException($"{effectName} {key}: shader uses '{name}', which the effect does not declare");
                    uint objectIndex = fx.ObjectCount++;
                    pass.States[stateIndex].Value.ObjectIndices = [objectIndex];
                    fx.Objects.Add(new EffectObjectData
                    {
                        Large = true, Technique = t, Pass = (uint)pi, Unknown = templateLarge?.Unknown ?? 0,
                        State = (uint)stateIndex, Kind = 0, Data = code,
                    });
                }
                AddColorWriteMasks(pass, pixelOutputs);
            }
        }
        _log($"  {effectName}: {translations} shaders translated, {overrides} overridden, {placeholders} placeholders");
        EffectVariants.Add(effectName, fx, _log);   // draw-distance copies of a few passes (EffectVariants.cs)
        return fx;
    }

    /// <summary>Declares the uniforms the translator made of hard-coded G-buffer texel sizes (Xenos/ScreenTexel.cs),
    /// with the original values as defaults.</summary>
    static void AddScreenTexelParameters(D3DEffect fx, byte[] code, HashSet<string?> paramNames)
    {
        foreach (var name in ShaderConstants(code).Where(n => !paramNames.Contains(n)).ToList())
        {
            if (!ApocZ.Installer.Xenos.ScreenTexel.TryDefault(name, out var value)) continue;
            var data = new byte[16];
            for (int i = 0; i < 4; i++) BitConverter.TryWriteBytes(data.AsSpan(i * 4), value[i]);
            fx.Parameters.Add(new EffectAnnotatedValue
            {
                Value = new EffectValue { Type = SymbolType.Float, Class = SymbolClass.Vector, Name = name, Rows = 1, Columns = 4, Data = data },
            });
            paramNames.Add(name);
        }
    }

    // Developer aid (APOCZ_DEBUG_TINT=1 at install): geometry effects draw in flat identifying colours.
    static float[]? DebugTint(string effect) => Environment.GetEnvironmentVariable("APOCZ_DEBUG_TINT") != "1" ? null : effect switch
    {
        "LevelModel_0" => [1, 0, 0, 1],                  // red
        "LevelModelBasic_0" => [1, 0.5f, 0, 1],          // orange
        "PropModel_0" => [0, 1, 0, 1],                   // green
        "ShaderTerrain" => [0, 1, 1, 1],                 // cyan
        "SkinnedModel_0" => [1, 1, 0, 1],                // yellow
        "SkinnedAnimationInstance_0" => [1, 0, 1, 1],    // magenta
        "Weapons_0" => [0, 0, 1, 1],                     // blue
        _ => null,
    };

    const uint StateColorWriteEnable = 73, StateColorWriteEnable1 = 93;   // MojoShader render state numbers

    /// <summary>On the Xbox a pixel shader that doesn't export to a bound colour target leaves that
    /// target unchanged; on PC (Vulkan) the target becomes undefined. The game's G-buffer pass for props
    /// writes normal and colour but not depth, which then turned to garbage and made the lighting pass
    /// draw water/fog in their place. Give every pass explicit write masks: unwritten targets get 0.</summary>
    static void AddColorWriteMasks(EffectPass pass, uint outputs)
    {
        for (int target = 0; target < 4; target++)
        {
            uint type = target == 0 ? StateColorWriteEnable : StateColorWriteEnable1 + (uint)(target - 1);
            var existing = pass.States.FirstOrDefault(st => st.Type == type);
            uint mask = (outputs & (1u << target)) != 0 ? 0xFu : 0u;
            if (existing != null)
            {
                uint current = BinaryPrimitives.ReadUInt32LittleEndian(existing.Value.Data);
                BinaryPrimitives.WriteUInt32LittleEndian(existing.Value.Data, current & mask);
                continue;
            }
            var data = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(data, mask);
            pass.States.Add(new EffectState
            {
                Type = type,
                Value = new EffectValue { Type = SymbolType.Int, Class = SymbolClass.Scalar, Rows = 1, Columns = 1, Data = data },
            });
        }
    }

    static EffectSamplerState? ConvertSamplerState(EffectSamplerState s)
    {
        uint t = s.Type;
        if (t < XboxSamplerTexture || t > XboxSamplerTexture + 7) return null;
        uint pc = t - XboxSamplerTexture + 4;            // MOJOSHADER_SAMP_TEXTURE == 4
        s.Type = 0xA0 | pc;
        if (pc is >= 5 and <= 7) MapEnum(s.Value, AddressMap);     // AddressU/V/W
        if (pc is >= 9 and <= 11) MapEnum(s.Value, FilterMap);     // Mag/Min/MipFilter
        return s;
    }

    // Xbox 360: WRAP=0 MIRROR=1 CLAMP=2 MIRRORONCE=3 BORDER=6.  PC: WRAP=1 MIRROR=2 CLAMP=3 BORDER=4 MIRRORONCE=5
    static readonly Dictionary<uint, uint> AddressMap = new() { [0] = 1, [1] = 2, [2] = 3, [3] = 5, [6] = 4 };
    // Xbox 360: POINT=0 LINEAR=1 NONE=2 ANISOTROPIC=4.  PC: NONE=0 POINT=1 LINEAR=2 ANISOTROPIC=3
    static readonly Dictionary<uint, uint> FilterMap = new() { [0] = 1, [1] = 2, [2] = 0, [4] = 3 };

    static void MapEnum(EffectValue v, Dictionary<uint, uint> map)
    {
        if (v.Data.Length < 4) return;
        uint x = BinaryPrimitives.ReadUInt32LittleEndian(v.Data);
        if (map.TryGetValue(x, out uint y)) BinaryPrimitives.WriteUInt32LittleEndian(v.Data, y);
    }

    /// <summary>Names in a D3D9 shader's constant table (CTAB comment block).</summary>
    public static IEnumerable<string> ShaderConstants(byte[] code)
    {
        int p = 4; // skip version token
        while (p + 4 <= code.Length)
        {
            uint token = BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(p));
            if ((token & 0xFFFF) != 0xFFFE) break; // comments come first
            int words = (int)(token >> 16);
            if (p + 8 <= code.Length && Encoding.ASCII.GetString(code, p + 4, 4) == "CTAB")
            {
                var ctab = code.AsSpan(p + 8, words * 4 - 4);
                int count = BinaryPrimitives.ReadInt32LittleEndian(ctab[12..]);
                int info = BinaryPrimitives.ReadInt32LittleEndian(ctab[16..]);
                var names = new List<string>();
                for (int i = 0; i < count; i++)
                {
                    int nameOff = BinaryPrimitives.ReadInt32LittleEndian(ctab[(info + i * 20)..]);
                    int end = ctab[nameOff..].IndexOf((byte)0);
                    names.Add(Encoding.ASCII.GetString(ctab.Slice(nameOff, end)));
                }
                return names;
            }
            p += 4 + words * 4;
        }
        return [];
    }
}

/// <summary>This project's compiled replacement shaders (built by tools/ApocZ.ShaderBuild into &lt;runtime&gt;/shaders).</summary>
public sealed class ShaderLibrary(string dir)
{
    public sealed record PassShaders(string Vs, string Ps);
    public sealed record EffectShaders(Dictionary<string, PassShaders> Passes);

    readonly Dictionary<string, EffectShaders?> _cache = [];

    public EffectShaders? ForEffect(string effect)
    {
        if (_cache.TryGetValue(effect, out var cached)) return cached;
        string manifest = Path.Combine(dir, effect + ".json");
        return _cache[effect] = File.Exists(manifest)
            ? JsonSerializer.Deserialize<EffectShaders>(File.ReadAllText(manifest), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            : null;
    }

    public byte[] Load(string effect, string entry, string stage) =>
        File.ReadAllBytes(Path.Combine(dir, effect, $"{entry}.{stage}"));

    public byte[] Placeholder(string stage) =>
        File.ReadAllBytes(Path.Combine(dir, "_placeholder", $"main.{stage}"));
}
