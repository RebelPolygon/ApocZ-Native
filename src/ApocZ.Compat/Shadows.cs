using System.Linq.Expressions;
using System.Text.Json.Serialization;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace ApocZ.Compat;

/// <summary>Sun shadow presets (settings.json, "Detail": { "ShadowQuality": "Console" | "High" | "Ultra" }).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ShadowQualityPreset>))]
public enum ShadowQualityPreset { Console, High, Ultra }

/// <summary>
/// The values behind the Shadow Quality presets. The game lights the world from the sun with two orthographic
/// shadow maps (PlayerBase.CalculateLightMatrices): a near one centred on the player, used by the lighting pass
/// within a fixed distance of the camera, and a far one centred ahead of the player and turned with the view.
/// Shadow casters store their distance to the light / 20000 (a float target cleared to 1.0); the lighting pass
/// compares with a bilinear 3-tap filter whose texel size is a shader literal.
///
/// The relinker points the game's sizes and extents at the getters below (Relinker.Shadows.cs), the installer
/// turns the lighting pass's literals into effect parameters (ShadowConstants.cs), and <see cref="Frame"/>
/// recreates the two shadow targets and sets those parameters when the preset changes, between frames.
/// <code>
///                          Console          High             Ultra
///   near map               512²,  ±512      2048², ±1024     4096², ±1024
///     texel                2 units          1 unit           0.5 unit
///     used within          500              950              950        (distance from the camera)
///   far map                1024², ±2560     4096², ±4096     8192², ±6144
///     texel                5 units          2 units          1.5 units
///     centred ahead        2600             4000             6000
///   depth range past the   3125             12500            12500      (casters further away are clipped)
///     player (away from the sun)
///   far map depth offset   ~27 units        2 units          2 units    (at the sun's 12500-unit distance)
///   empty texels           1.0              1e6              1e6
///   tree billboard outlines  point-sampled  bilinear         bilinear
/// </code>
/// Console is the original game (with the near-plane fix every preset has, Relinker.PatchShadowFrustum). In
/// Console an empty texel reads as "in shadow" for receivers more than 20000 from the light; the larger far map
/// can reach those, so High and Ultra clear to a value no receiver reaches. Trees cast shadows only as billboards
/// (all of them, near ones too); their outlines come from a small atlas, so above Console it is read filtered.
/// The far map's lighting divides a receiver's distance by ~20040 where casters stored it divided by 20000, on top of
/// a 2-unit offset: about 27 units in all, enough to clear the console's 5-unit texels but enough to lift the shadows
/// of distant characters off their feet. High and Ultra (2- and 1.5-unit texels) divide by 20000 and keep only the
/// 2 units.
/// Cost (RX 7900 XTX, 1280x720, 144 fps cap): High adds under 0.4 ms of GPU time per frame, Ultra 0.4-0.7 ms; shadow
/// targets use 160 MB (High) and 640 MB (Ultra) of video memory against 10 MB for Console.
/// </summary>
public static class Shadows
{
    public sealed record Values(int NearSize, float NearHalf, float Split, int FarSize, float FarHalf, float FarAhead,
        float FarPlaneFactor, float EmptyValue, float NearBias, float FarScaleExtra);

    public static readonly Values Console = new(512, 512, 500, 1024, 2560, 2600, 1.25f, 1f, 7f, 40f);
    public static readonly Values High = new(2048, 1024, 950, 4096, 4096, 4000, 2f, 1e6f, 7f, 0f);
    public static readonly Values Ultra = new(4096, 1024, 950, 8192, 6144, 6000, 2f, 1e6f, 7f, 0f);

    /// <summary>Developer aid: APOCZ_SHADOW_FAR_EXTRA=n overrides <see cref="Values.FarScaleExtra"/> above Console.</summary>
    static readonly float? FarExtraOverride = float.TryParse(Environment.GetEnvironmentVariable("APOCZ_SHADOW_FAR_EXTRA"),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var e) ? e : null;

    /// <summary>Developer aid: APOCZ_SHADOW_BIAS=n overrides the near map's depth bias (world units) above Console.</summary>
    static readonly float? BiasOverride = float.TryParse(Environment.GetEnvironmentVariable("APOCZ_SHADOW_BIAS"),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var b) ? b : null;

    public static Values Of(ShadowQualityPreset p) => p switch { ShadowQualityPreset.High => High, ShadowQualityPreset.Ultra => Ultra, _ => Console };

    static volatile Values _v = Console;
    static ShadowQualityPreset? _applied;

    static Values Current
    {
        get
        {
            var p = PortSettings.Current.Detail.ShadowQuality;
            if (p != _applied) { _v = Of(p); _applied = p; }
            return _v;
        }
    }

    // --- Getters the patched game code calls (any thread). Filters take the game's own value. ---

    /// <summary>PlayerBase.shadowScale (the near map's half-size / 256; 2 in the game).</summary>
    public static float NearScale() => Current.NearHalf / 256f;
    /// <summary>PlayerBase.scaleX / scaleY (the far map's half-size / 256; 10 in the game).</summary>
    public static float FarScale(float console) => console * (Current.FarHalf / Console.FarHalf);
    /// <summary>PlayerBase.lookAtDis2: how far ahead of the player the far map is centred (2600 in the game).</summary>
    public static float FarAhead(float console) => console * (Current.FarAhead / Console.FarAhead);
    /// <summary>The far plane, as a multiple of the light's distance (1.25 in the game).</summary>
    public static float FarPlaneFactor() => Current.FarPlaneFactor;
    /// <summary>The near map's size (GameSettings.ShadowTextureSize, 512) when LoadRenderTargets makes it.</summary>
    public static int NearMapSize(int console) => ReferenceEquals(Current, Console) ? console : Current.NearSize;
    /// <summary>The far map's size (1024 in LoadRenderTargets).</summary>
    public static int FarMapSize() => Current.FarSize;

    /// <summary>Replaces the clear in LevelGame.DrawShadowMap (white, i.e. 1.0 in the float targets).</summary>
    public static void ClearShadowMap(GraphicsDevice device, ClearOptions options, Color color, float depth, int stencil)
    {
        var v = Current;
        if (ReferenceEquals(v, Console)) device.Clear(options, color, depth, stencil);
        else device.Clear(options, new Vector4(v.EmptyValue), depth, stencil);
    }

    static GraphicsDevice? _device;

    /// <summary>Called after TerrainVegetation.DrawShadowMap applies the tree-billboard shadow pass: above Console,
    /// the billboard atlas (sampler 15) is read with bilinear filtering, so the alpha test cuts smooth outlines
    /// instead of the atlas's texel staircase. The pass's next Apply restores the effect's own sampler state.</summary>
    public static void TreeShadowSampling()
    {
        if (_device != null && !ReferenceEquals(Current, Console)) _device.SamplerStates[15] = SamplerState.LinearWrap;
    }

    // --- Main thread, once per frame ---

    static Func<RenderTarget2D[]?>? _targets;
    static Func<Effect?>? _lightEffect;
    static Func<Matrix>? _getTexProj;
    static Action<Matrix>? _setTexProj;
    static Func<bool>? _inWorld;
    static bool _init, _ok;
    static Values? _pushed;
    static Effect? _pushedEffect;

    /// <summary>GameHooks.EndDraw, between frames. In the world: makes the two shadow targets the preset's size (the
    /// game draws into whatever LevelBaseMenu.shadowRenderTarget2 holds and binds it again every frame), sets the
    /// lighting pass's shadow parameters, and keeps the shadow texture matrix's half-texel offset in step.</summary>
    public static void Frame()
    {
        Script();
        if (!_init) { _init = true; _ok = Bind(); }
        if (!_ok || !_inWorld!()) return;
        var v = Current;

        var targets = _targets!();
        _device ??= targets?[0]?.GraphicsDevice;
        if (targets is { Length: >= 2 } && targets[0] != null && targets[1] != null &&
            (targets[0].Width != (ReferenceEquals(v, Console) ? GameNearSize() : v.NearSize) || targets[1].Width != v.FarSize))
            Recreate(targets, v);

        if (DumpDir != null) Dump(targets);

        var texProj = _getTexProj!();
        float offset = 0.5f + 0.5f / (ReferenceEquals(v, Console) ? GameNearSize() : v.NearSize);
        if (texProj.M41 != offset || texProj.M42 != offset)
        {
            texProj.M41 = texProj.M42 = offset;
            _setTexProj!(texProj);
        }

        var fx = _lightEffect!();
        if (fx == null || (ReferenceEquals(_pushed, v) && ReferenceEquals(_pushedEffect, fx))) return;
        Set(fx, "ApocZShadowNear", 0, v.NearSize);
        Set(fx, "ApocZShadowNearTaps", 0, -1f / v.NearSize, 1f / v.NearSize);
        Set(fx, "ApocZShadowFar", 0, v.FarSize);
        // The far map's receivers use distance / (20000 + extra): the console's 4.99e-5 is 1 / ~20040.
        float extra = FarExtraOverride is { } fe && !ReferenceEquals(v, Console) ? fe : v.FarScaleExtra;
        Set(fx, "ApocZShadowFar", 1, ReferenceEquals(v, Console) ? 4.99e-5f : 1f / (DepthScale + extra));
        float bias = BiasOverride is { } o && !ReferenceEquals(v, Console) ? o : v.NearBias;
        Set(fx, "ApocZShadowFarTaps", 0, -bias / DepthScale);
        Set(fx, "ApocZShadowFarTaps", 2, -1f / v.FarSize, 1f / v.FarSize);
        Set(fx, "ApocZShadowSplit", 1, v.Split);
        _pushed = v;
        _pushedEffect = fx;
    }

    /// <summary>Sets some components of a float4 parameter, keeping the others (the literal's other values).</summary>
    /// <summary>Shadow casters store their distance to the light divided by this.</summary>
    const float DepthScale = 20000f;

    static void Set(Effect fx, string name, int first, params float[] values)
    {
        var p = fx.Parameters[name];
        if (p == null) return;
        var v = p.GetValueVector4();
        for (int i = 0; i < values.Length; i++)
            switch (first + i) { case 0: v.X = values[i]; break; case 1: v.Y = values[i]; break; case 2: v.Z = values[i]; break; default: v.W = values[i]; break; }
        p.SetValue(v);
    }

    static Func<int>? _gameNearSize;
    static int GameNearSize() => _gameNearSize?.Invoke() ?? Console.NearSize;

    static void Recreate(RenderTarget2D[] targets, Values v)
    {
        var device = targets[0].GraphicsDevice;
        var old = new[] { targets[0], targets[1] };
        int near = ReferenceEquals(v, Console) ? GameNearSize() : v.NearSize;
        // As LoadRenderTargets makes them: single-channel float, 24-bit depth with stencil.
        targets[0] = new RenderTarget2D(device, near, near, false, SurfaceFormat.Single, DepthFormat.Depth24Stencil8);
        targets[1] = new RenderTarget2D(device, v.FarSize, v.FarSize, false, SurfaceFormat.Single, DepthFormat.Depth24Stencil8);
        for (int i = 0; i < 16; i++) device.Textures[i] = null;
        for (int i = 0; i < 4; i++) device.VertexTextures[i] = null;
        foreach (var t in old) t.Dispose();
        System.Console.Error.WriteLine($"[apocz] shadow maps {near}² / {v.FarSize}²");
    }

    /// <summary>Developer aid: APOCZ_SHADOW_DUMP=dir saves both shadow maps as grey PNGs (empty texels white) every
    /// APOCZ_SCREENSHOT_EVERY seconds (default 3).</summary>
    static readonly string? DumpDir = Environment.GetEnvironmentVariable("APOCZ_SHADOW_DUMP");
    static readonly System.Diagnostics.Stopwatch DumpClock = System.Diagnostics.Stopwatch.StartNew();
    static double _nextDump;
    static int _dumps;

    static void Dump(RenderTarget2D[]? targets)
    {
        if (targets is not { Length: >= 2 } || DumpClock.Elapsed.TotalSeconds < _nextDump) return;
        _nextDump = DumpClock.Elapsed.TotalSeconds + (double.TryParse(Environment.GetEnvironmentVariable("APOCZ_SCREENSHOT_EVERY"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double s) ? s : 3);
        Directory.CreateDirectory(DumpDir!);
        for (int m = 0; m < 2; m++)
        {
            var rt = targets[m];
            var data = new float[rt.Width * rt.Height];
            rt.GetData(data);
            int step = Math.Max(1, rt.Width / 1024), w = rt.Width / step;   // at most 1024² in the file
            var px = new Color[w * w];
            for (int y = 0; y < w; y++)
                for (int x = 0; x < w; x++)
                {
                    float v = data[y * step * rt.Width + x * step];
                    px[y * w + x] = v >= 0.9999f ? Color.White : new Color(new Vector3(Math.Clamp((v - 0.3f) * 2.5f, 0, 0.9f)));
                }
            using var tex = new Texture2D(rt.GraphicsDevice, w, w);
            tex.SetData(px);
            using var file = File.Create(Path.Combine(DumpDir!, $"shadow{m}-{_dumps:000}-{DumpClock.Elapsed.TotalSeconds:000}s-{rt.Width}.png"));
            tex.SaveAsPng(file, w, w);
        }
        _dumps++;
    }

    /// <summary>Developer aid: APOCZ_SHADOWS_AT="60:High,80:Ultra" sets the preset at those times (seconds after the
    /// first frame), as the settings menu would.</summary>
    static readonly List<(double At, ShadowQualityPreset Preset)>? Switches = Environment.GetEnvironmentVariable("APOCZ_SHADOWS_AT")?
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(e => (double.Parse(e[..e.IndexOf(':')], System.Globalization.CultureInfo.InvariantCulture), Enum.Parse<ShadowQualityPreset>(e[(e.IndexOf(':') + 1)..], true)))
        .OrderBy(e => e.Item1).ToList();
    static readonly System.Diagnostics.Stopwatch ScriptClock = new();

    static void Script()
    {
        if (Switches is not { Count: > 0 }) return;
        if (!ScriptClock.IsRunning) ScriptClock.Start();
        if (ScriptClock.Elapsed.TotalSeconds < Switches[0].At) return;
        PortSettings.Current.Detail.ShadowQuality = Switches[0].Preset;
        System.Console.Error.WriteLine($"[dev] shadow quality: {Switches[0].Preset}");
        Switches.RemoveAt(0);
    }

    static bool Bind()
    {
        try
        {
            var level = EngineFields.Type("EGEngine.LevelBaseMenu");
            var engine = EngineFields.Type("EGEngine.EndGameEngine");
            if (level == null || engine == null) { _init = false; return false; }   // try again next frame
            var targets = EngineFields.Getter<RenderTarget2D[]?>(level, "shadowRenderTarget2");
            _targets = () => targets(null);
            var effect = EngineFields.Getter<Effect?>(level, "EffectDirectionalLight");
            _lightEffect = () => effect(null);
            var getTex = EngineFields.Getter<Matrix>(level, "matTextureProj");
            var setTex = EngineFields.Setter<Matrix>(level, "matTextureProj");
            _getTexProj = () => getTex(null);
            _setTexProj = m => setTex(null, m);
            var settingsField = EngineFields.Field(engine, "GameSettings");
            var settings = Expression.Field(null, settingsField);
            var size = Expression.Field(settings, settingsField.FieldType.GetField("ShadowTextureSize")!);
            _gameNearSize = Expression.Lambda<Func<int>>(size).Compile();
            var running = EngineFields.Field(level, "UpdateThreadRunning");
            var loadState = EngineFields.Field(level, "LoadState");
            var loaded = Enum.Parse(loadState.FieldType, "Loaded");
            _inWorld = Expression.Lambda<Func<bool>>(Expression.AndAlso(Expression.Field(null, running),
                Expression.Equal(Expression.Field(null, loadState), Expression.Constant(loaded, loadState.FieldType)))).Compile();
            return true;
        }
        catch (Exception e)
        {
            System.Console.Error.WriteLine($"[apocz] shadow quality: game state not found ({e.Message}); presets apply at level load only");
            return false;
        }
    }
}
