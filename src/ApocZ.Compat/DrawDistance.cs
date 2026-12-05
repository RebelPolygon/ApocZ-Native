using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.Xna.Framework.Graphics;

namespace ApocZ.Compat;

/// <summary>Draw-distance presets (settings.json, "Detail": { "DrawDistance": "Console" | "High" | "Ultra" }).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DrawDistancePreset>))]
public enum DrawDistancePreset { Console, High, Ultra }

public sealed class DetailSettings
{
    /// <summary>How far the world is drawn. Console is the original game. Can be changed while playing
    /// (set it, then the next frame picks it up); nothing near the player changes.</summary>
    public DrawDistancePreset DrawDistance { get; set; } = DrawDistancePreset.Console;

    /// <summary>Sun shadow map sizes and reach (see Shadows). Console is the original game; can be changed while playing.</summary>
    public ShadowQualityPreset ShadowQuality { get; set; } = ShadowQualityPreset.Console;

    /// <summary>Anisotropic filtering level: 1 (Console: the game's trilinear filtering), 2, 4, 8 or 16 (see
    /// TextureFiltering). Can be changed while playing.</summary>
    public int AnisotropicFiltering { get; set; } = 1;

    /// <summary>Field of view: horizontal degrees at 16:9, or 0 for Console (see FieldOfView).</summary>
    public int FieldOfView { get; set; }

    /// <summary>Brightness: 0 is Console; 1 to 5 brighten, -1 to -3 darken (see Brightness).</summary>
    public int Brightness { get; set; }
}

/// <summary>
/// The values behind the draw-distance presets. The game has its distances as literals in method bodies; the
/// relinker replaces the visual ones with calls to the getters below (see Relinker.DrawDistance.cs), so they
/// follow the preset while the game runs. Arrays whose size bounds a distance are allocated at install time for
/// the largest preset (<see cref="Max"/>), so switching presets never needs a reload.
///
/// What each preset changes (Console = the Xbox game; distances in world units, the player is ~180 tall):
/// <code>
///                              Console      High         Ultra
///   fog start / end            1500 / 32000 1500 / 36000 1500 / 40000
///   terrain rings              3 (±32768)   3            3
///   tree billboards: cells     5x5          7x7          7x7
///   tree billboards: fade out  32768        36000        40000
///   towns and props            22000        30000        36000
///   instanced props per model  128          238          342
///   vehicles                   20000        30000        36000
///   zombie billboards          10000        15000        20000
///   zombie billboard cap       512          1024         2048
///   grass fades out            3000-4000    4500-6000    6000-8000   (tile radius 6000 x the same)
///   mesh trees dissolve        4500-5500    6750-8250    9000-11000  (queue 128 / 288 / 512 trees)
///   tree billboards fade in    ~4500        ~7000        ~9500       (nearFadeDist 5000 x the same)
///   full-detail buildings      2000         4000         6000        (level geometry's LOD mesh; shadow LOD too)
///   full-detail props          6000         12000        18000       (props' LOD mesh)
///   small props, full model    1000         2000         3000        (then the instanced LOD model)
///   instanced prop shadows     5000         10000        15000
/// </code>
/// Grass and tree fades are shader constants: the installer adds copies of those two passes with the fade scaled
/// (Effects/EffectVariants.cs), and the draw code picks the copy for the preset, so the console draws the original.
/// Nothing may be drawn further than 48000: the deferred light pass (DirectLight, "DirectLightWithWater") treats
/// any pixel whose depth is at least 0.8 x fFarZPlane (0.8 x 60000) as sky and leaves it unlit, which at night
/// shows as a pale, fullbright band on distant hills. The sky dome itself sits at 0.95 x the far plane and its
/// G-buffer depth spans roughly 51000-57000, so the threshold can't be moved past the terrain without losing
/// the sky, and the far plane can't change without changing the sky. The console stays under it (its terrain
/// ends at ±32768, 46341 at the corners); so do the presets: terrain stays at 3 rings (a 4th reaches 65536), and
/// fog, billboards and props stay inside the console's terrain and fog design.
/// Unchanged in every preset: loot, particles, and everything the simulation uses (zombie simulation and promotion
/// ranges, tree collision, pickups).
/// </summary>
public static class DrawDistance
{
    public sealed record Values(float FogStart, float FogEnd, int TerrainRings,
        int TreeCellRadius, float TreeFadeOut, float PropDistance, float VehicleDistance,
        float ZombieBillboardDistance, int ZombieBillboardCap)
    {
        /// <summary>Grass: its fade (3000-4000 units, in the shader) and tile radius (6000) are multiplied by this.</summary>
        public float GrassScale { get; init; } = 1;
        /// <summary>Mesh trees: their dissolve (4500-5500, in the shader), the 6000-unit candidate radius, the billboards'
        /// fade-in (nearFadeDist 5000) and the 128-tree queue (by area) follow this.</summary>
        public float TreeScale { get; init; } = 1;
        /// <summary>Full-detail distances of buildings and props: level geometry's LOD mesh (2000), props' LOD mesh (6000),
        /// small props' instanced LOD model (1000), building shadow LOD (2000), instanced prop shadows (5000).</summary>
        public float LodScale { get; init; } = 1;
    }

    public static readonly Values Console = new(1500, 32000, 3, 2, 32768, 22000, 20000, 10000, 512);
    public static readonly Values High = new(1500, 36000, 3, 3, 36000, 30000, 30000, 15000, 1024) { GrassScale = 1.5f, TreeScale = 1.5f, LodScale = 2 };
    public static readonly Values Ultra = new(1500, 40000, 3, 3, 40000, 36000, 36000, 20000, 2048) { GrassScale = 2, TreeScale = 2, LodScale = 3 };

    /// <summary>The largest values any preset uses; arrays are sized for these at install time.</summary>
    public const int MaxTreeCellRadius = 3, MaxZombieBillboards = 2048;
    public static int MaxTreeTiles => (2 * MaxTreeCellRadius + 1) * (2 * MaxTreeCellRadius + 1);
    public static int MaxZombieBillboardVertices => MaxZombieBillboards * 6;

    static volatile Values _v = Console;   // a reference, so other threads never see half of a switch
    static DrawDistancePreset? _applied;

    public static Values Of(DrawDistancePreset p) => p switch { DrawDistancePreset.High => High, DrawDistancePreset.Ultra => Ultra, _ => Console };

    /// <summary>Picks up the preset from the settings (cheap; called every frame and at level load).</summary>
    static Values Current
    {
        get
        {
            var p = PortSettings.Current.Detail.DrawDistance;
            if (p != _applied) { _v = Of(p); _applied = p; }
            return _v;
        }
    }

    // --- Getters the patched game code calls (any thread) ---

    public static float FogStart() => Current.FogStart;
    public static float FogEnd() => Current.FogEnd;
    /// <summary>Terrain.Draw's ring count (replaces its HM_TEST_NUM field; the instance is ignored).</summary>
    public static int TerrainRings(object terrain) => Current.TerrainRings;
    public static int TreeCellRadius() => Current.TreeCellRadius;
    /// <summary>Cells in the tree-billboard window, the radius on each side plus the player's cell.</summary>
    public static int TreeCellSpan() => 2 * Current.TreeCellRadius + 1;
    // These take the game's own squared literal and scale it by the preset (the patch leaves the literal in place).
    public static float PropDistanceSq(float consoleSq) => consoleSq * Sq(Current.PropDistance / Console.PropDistance);
    public static float VehicleDistanceSq(float consoleSq) => consoleSq * Sq(Current.VehicleDistance / Console.VehicleDistance);
    public static float ZombieBillboardDistanceSq(float consoleSq) => consoleSq * Sq(Current.ZombieBillboardDistance / Console.ZombieBillboardDistance);
    public static int ZombieBillboardCap() => Current.ZombieBillboardCap;
    /// <summary>How many instances of one prop model are drawn instanced (PropInstanceDrawCls.MaxInstances, 128 in
    /// the game): the buffers are made for the largest preset, the count follows the prop distance's area.</summary>
    public static int PropInstanceCap(int allocated) => Math.Min(allocated, (int)(ConsolePropInstances * Sq(Current.PropDistance / Console.PropDistance)));
    public const int ConsolePropInstances = 128, MaxPropInstances = 512;

    public static float GrassDistanceSq(float consoleSq) => consoleSq * Sq(Current.GrassScale);
    public static float TreeDistanceSq(float consoleSq) => consoleSq * Sq(Current.TreeScale);
    /// <summary>TerrainVegetation's mesh-tree queue length (numTreeModel, 128 in the game, allocated for <see cref="MaxTrees"/>).</summary>
    public static int TreeCap(int allocated) => Math.Min(allocated, (int)(ConsoleTrees * Sq(Current.TreeScale)));
    public const int ConsoleTrees = 128, MaxTrees = 512;
    public static float LodDistanceSq(float consoleSq) => consoleSq * Sq(Current.LodScale);

    /// <summary>Grass and mesh-tree passes: the installer adds copies of these passes with their shader fade scaled
    /// (named "&lt;pass&gt;@&lt;scale&gt;", see the installer's EffectVariants); these pick the copy for the preset, or the original.</summary>
    public static int GrassPass(EffectPassCollection passes, int index) => ScaledPass(passes, index, Current.GrassScale);
    public static int TreePass(EffectPassCollection passes, int index) => ScaledPass(passes, index, Current.TreeScale);

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<EffectPassCollection, Dictionary<(int, float), int>> PassCache = new();

    static int ScaledPass(EffectPassCollection passes, int index, float scale)
    {
        if (scale == 1) return index;
        var cache = PassCache.GetOrCreateValue(passes);
        if (cache.TryGetValue((index, scale), out int found)) return found;
        string name = passes[index].Name + "@" + scale.ToString(System.Globalization.CultureInfo.InvariantCulture);
        found = index;
        for (int i = 0; i < passes.Count; i++) if (passes[i].Name == name) { found = i; break; }
        cache[(index, scale)] = found;
        return found;
    }

    static float Sq(float d) => d * d;

    // --- Values the game keeps in statics and effect parameters, pushed from the main thread ---

    static Values? _pushed;
    static Effect? _terrainEffect;
    static Action<float>? _setFogStart, _setFogEnd;
    static Func<Effect?>? _getTerrainEffect;
    static Func<bool>? _inWorld;
    static bool _init, _ok;

    /// <summary>Main thread, once per frame (GameHooks.EndDraw). In the world, applies a preset change to the fog
    /// the game set at level load, and sets the terrain effect's tree-billboard fade-out distance (a parameter the
    /// game never sets; the effect's default is the console value).</summary>
    public static void Frame()
    {
        Script();
        if (!_init) { _init = true; _ok = Bind(); }
        if (!_ok || !_inWorld!()) { _pushed = null; return; }
        var v = Current;
        var fx = _getTerrainEffect!();
        if (ReferenceEquals(_pushed, v) && ReferenceEquals(fx, _terrainEffect)) return;
        if (!ReferenceEquals(_pushed, v))   // the patched literals set these at load; this covers a change since
        {
            _setFogStart!(v.FogStart);
            _setFogEnd!(v.FogEnd);
        }
        fx?.Parameters["farFadeDist"]?.SetValue(v.TreeFadeOut);
        fx?.Parameters["nearFadeDist"]?.SetValue(5000 * v.TreeScale);   // billboards take over where the mesh trees dissolve
        _terrainEffect = fx;
        _pushed = v;
    }

    /// <summary>Developer aid for testing live switching: APOCZ_DRAWDIST_AT="60:High,80:Ultra,100:Console" sets the
    /// preset at those times (seconds after the first frame), as a settings menu would.</summary>
    static readonly List<(double At, DrawDistancePreset Preset)>? Switches = Environment.GetEnvironmentVariable("APOCZ_DRAWDIST_AT")?
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(e => (double.Parse(e[..e.IndexOf(':')], System.Globalization.CultureInfo.InvariantCulture), Enum.Parse<DrawDistancePreset>(e[(e.IndexOf(':') + 1)..], true)))
        .OrderBy(e => e.Item1).ToList();
    static readonly System.Diagnostics.Stopwatch ScriptClock = new();

    static void Script()
    {
        if (Switches is not { Count: > 0 }) return;
        if (!ScriptClock.IsRunning) ScriptClock.Start();
        if (ScriptClock.Elapsed.TotalSeconds < Switches[0].At) return;
        PortSettings.Current.Detail.DrawDistance = Switches[0].Preset;
        System.Console.Error.WriteLine($"[dev] draw distance: {Switches[0].Preset}");
        Switches.RemoveAt(0);
    }

    static bool Bind()
    {
        try
        {
            var engine = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "EGEngine");
            if (engine == null) { _init = false; return false; }   // try again next frame
            const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            var player = engine.GetType("EGEngine.PlayerBase")!;
            Action<float> Setter(string name)
            {
                var value = Expression.Parameter(typeof(float));
                return Expression.Lambda<Action<float>>(Expression.Assign(Expression.Field(null, player.GetField(name, S)!), value), value).Compile();
            }
            _setFogStart = Setter("FogStart");
            _setFogEnd = Setter("FogEnd");
            var terrainEffect = engine.GetType("EGEngine.Terrain")!.GetField("TerrainEffect", S)!;
            _getTerrainEffect = Expression.Lambda<Func<Effect?>>(Expression.Field(null, terrainEffect)).Compile();
            var level = engine.GetType("EGEngine.LevelBaseMenu")!;
            var running = level.GetField("UpdateThreadRunning", S)!;
            var loadState = level.GetField("LoadState", S)!;
            var loaded = Enum.Parse(loadState.FieldType, "Loaded");
            _inWorld = Expression.Lambda<Func<bool>>(Expression.AndAlso(Expression.Field(null, running),
                Expression.Equal(Expression.Field(null, loadState), Expression.Constant(loaded, loadState.FieldType)))).Compile();
            return true;
        }
        catch (Exception e)
        {
            System.Console.Error.WriteLine($"[apocz] draw distance: game state not found ({e.Message}); presets apply at level load only");
            return false;
        }
    }
}
