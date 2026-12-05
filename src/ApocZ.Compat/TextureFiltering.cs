using System.Collections.Concurrent;
using Microsoft.Xna.Framework.Graphics;

namespace ApocZ.Compat;

/// <summary>
/// Anisotropic filtering (settings.json, "Detail": { "AnisotropicFiltering": 1 | 2 | 4 | 8 | 16 }; 1 is Console).
///
/// The game's effects ask for linear filtering almost everywhere, and the terrain's ground textures ask for
/// anisotropic minification without a level; FNA maps both to trilinear, which is what the game looks like at
/// Console. Ground and walls seen at a glancing angle then blur within a few metres.
///
/// The relinker puts a call to <see cref="BeforeDraw"/> in front of each of the game's draw calls. Above Console it
/// looks at every pixel sampler: one that reads a mipmapped texture with linear (or anisotropic) filtering gets a
/// copy of its state with anisotropic filtering at the chosen level. Everything else is left alone: render targets
/// (the G-buffer, shadow maps, bloom) have no mipmaps, and point-filtered lookups stay point-filtered. The copies
/// are cached per state object, so after the first frame a draw costs a few array reads per sampler.
/// </summary>
public static class TextureFiltering
{
    public static readonly int[] Levels = [1, 2, 4, 8, 16];
    static readonly ConcurrentDictionary<SamplerState, SamplerState> Copies = new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<SamplerState, SamplerState> Originals = new(ReferenceEqualityComparer.Instance);   // copy -> the state it was made from
    static GraphicsDevice? _device;
    static int _slots = -1, _level = 1;

    /// <summary>The setting, rounded to a supported level (a hand-edited value in between goes down).</summary>
    public static int Level(int setting) => Levels.LastOrDefault(l => l <= setting, 1);

    public static string Label(int setting) => Level(setting) is 1 ? "Console" : $"{Level(setting)}x";

    /// <summary>Main thread, after each Present (see FrameSync.EndFrame).</summary>
    public static void Frame(GraphicsDevice device)
    {
        _device ??= device;
        Script();
        int level = Level(PortSettings.Current.Detail.AnisotropicFiltering);
        if (level != _level)
        {
            _level = level;
            Copies.Clear();   // copies made for the old level; the slots refresh at their next draw
            Console.Error.WriteLine($"[graphics] anisotropic filtering {Label(level)}");
        }
    }

    /// <summary>In front of each of the game's draw calls (relinker: PatchTextureFiltering).</summary>
    public static void BeforeDraw()
    {
        var device = _device;
        if (device == null) return;
        int level = _level;
        if (_slots < 0) _slots = CountSlots(device);
        var textures = device.Textures;
        var samplers = device.SamplerStates;
        for (int i = 0; i < _slots; i++)
        {
            if (textures[i] is not { LevelCount: > 1 }) continue;
            var state = samplers[i];
            if (level == 1)
            {
                // Back to Console: undo a copy still bound from before the switch.
                if (state.Filter == TextureFilter.Anisotropic && IsCopy(state)) samplers[i] = Original(state);
                continue;
            }
            if (state.Filter is not (TextureFilter.Linear or TextureFilter.LinearMipPoint or TextureFilter.Anisotropic)) continue;
            if (state.Filter == TextureFilter.Anisotropic && state.MaxAnisotropy == level) continue;
            samplers[i] = Copies.GetOrAdd(state, Make);
        }
    }

    static SamplerState Make(SamplerState s)
    {
        var copy = new SamplerState
        {
            Name = s.Name,
            AddressU = s.AddressU, AddressV = s.AddressV, AddressW = s.AddressW,
            Filter = TextureFilter.Anisotropic,
            MaxAnisotropy = _level,
            MaxMipLevel = s.MaxMipLevel,
            MipMapLevelOfDetailBias = s.MipMapLevelOfDetailBias,
        };
        lock (Originals) Originals[copy] = s;
        return copy;
    }

    static bool IsCopy(SamplerState s) { lock (Originals) return Originals.ContainsKey(s); }
    static SamplerState Original(SamplerState s) { lock (Originals) return Originals.TryGetValue(s, out var o) ? o : SamplerState.LinearWrap; }

    /// <summary>Developer aid: APOCZ_ANISO_AT="60:16,66:1" sets the level at those times (seconds after the first
    /// frame), as the Settings screen would.</summary>
    static readonly List<(double At, int Level)>? Switches = Environment.GetEnvironmentVariable("APOCZ_ANISO_AT")?
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(e => (double.Parse(e[..e.IndexOf(':')], System.Globalization.CultureInfo.InvariantCulture), int.Parse(e[(e.IndexOf(':') + 1)..])))
        .OrderBy(e => e.Item1).ToList();
    static readonly System.Diagnostics.Stopwatch ScriptClock = new();

    static void Script()
    {
        if (Switches is not { Count: > 0 }) return;
        if (!ScriptClock.IsRunning) ScriptClock.Start();
        if (ScriptClock.Elapsed.TotalSeconds < Switches[0].At) return;
        PortSettings.Current.Detail.AnisotropicFiltering = Switches[0].Level;
        Switches.RemoveAt(0);
    }

    static int CountSlots(GraphicsDevice device)
    {
        int n = 0;
        try { for (; n < 16; n++) _ = device.SamplerStates[n]; }
        catch (ArgumentOutOfRangeException) { }
        return n;
    }
}
