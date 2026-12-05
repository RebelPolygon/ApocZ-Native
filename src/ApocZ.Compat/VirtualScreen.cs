using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace ApocZ.Compat;

/// <summary>
/// Output resolution and 3D resolution (see docs/rendering.md).
///
/// Output: the game lays out every menu and HUD element in 1280x720 back-buffer pixels and reads the viewport to
/// size things. The back buffer is now the output resolution (the window, the display, or a chosen size), but the
/// game keeps seeing a 1280x720 "logical" screen: while the back buffer is bound, the relinker routes the game's
/// viewport reads and writes, render-target switches and SpriteBatch.Begin calls through here, which map logical
/// pixels to the 16:9 area in the middle of the back buffer (black bars outside it). Draws to render targets are
/// untouched. At 1280x720 everything passes straight through.
///
/// 3D resolution: the scene's G-buffer, composite and full-size bloom target are sized from GameSettingsXML's
/// GBufferSize (and BackBufferSize, which the post passes use for texel offsets; on the Xbox both were 1040x600).
/// They're set here and the render targets are recreated when the setting changes. The HUD's scale and the loading
/// screen, which also read BackBufferSize, keep the console values; the Set Character screen, which draws text into
/// the G-buffer, gets its own console-sized target.
/// </summary>
public static class VirtualScreen
{
    // ---- Logical <-> physical ----------------------------------------------------------------------------------

    /// <summary>The screen the game lays itself out on (GameSettingsXML RenderTargetSize).</summary>
    public static int LogicalWidth { get; private set; } = 1280;
    public static int LogicalHeight { get; private set; } = 720;

    static int _pw = 1280, _ph = 720;          // back buffer size the mapping below was computed for
    static float _scale = 1;
    static int _ox, _oy, _bw = 1280, _bh = 720;  // the logical screen's place in the back buffer
    static Viewport _lastLogical, _lastPhysical;

    /// <summary>True when the back buffer isn't 1280x720, i.e. the redirects actually do something.</summary>
    public static bool Active => _pw != LogicalWidth || _ph != LogicalHeight;

    /// <summary>Scale from logical to back-buffer pixels.</summary>
    public static float Scale => _scale;

    /// <summary>The logical screen's rectangle in the back buffer.</summary>
    public static Rectangle Area => new(_ox, _oy, _bw, _bh);

    /// <summary>Transform for SpriteBatch drawing in logical pixels on the back buffer (with <see cref="UiViewport"/>).</summary>
    public static Matrix UiTransform => Matrix.CreateScale(_scale, _scale, 1);

    /// <summary>The whole logical screen as a back-buffer viewport.</summary>
    public static Viewport UiViewport(GraphicsDevice device)
    {
        Update(device);
        return new Viewport(_ox, _oy, _bw, _bh);
    }

    static void Update(GraphicsDevice device)
    {
        var pp = device.PresentationParameters;
        if (pp.BackBufferWidth == _pw && pp.BackBufferHeight == _ph) return;
        _pw = pp.BackBufferWidth; _ph = pp.BackBufferHeight;
        _scale = Math.Min((float)_pw / LogicalWidth, (float)_ph / LogicalHeight);
        _bw = Math.Max(1, (int)MathF.Round(LogicalWidth * _scale));
        _bh = Math.Max(1, (int)MathF.Round(LogicalHeight * _scale));
        _ox = (_pw - _bw) / 2; _oy = (_ph - _bh) / 2;
        _lastLogical = _lastPhysical = default;
    }

    static bool OnBackBuffer(GraphicsDevice device) => device.GetRenderTargetsNoAllocEXT(null) == 0;

    /// <summary>Back-buffer pixel -> logical pixel (for the mouse pointer).</summary>
    public static Vector2 ToLogical(Vector2 backBuffer) => new((backBuffer.X - _ox) / _scale, (backBuffer.Y - _oy) / _scale);

    static Viewport ToPhysical(Viewport v)
    {
        int x0 = _ox + (int)MathF.Round(v.X * _scale), y0 = _oy + (int)MathF.Round(v.Y * _scale);
        int x1 = _ox + (int)MathF.Round((v.X + v.Width) * _scale), y1 = _oy + (int)MathF.Round((v.Y + v.Height) * _scale);
        x0 = Math.Clamp(x0, 0, _pw - 1); y0 = Math.Clamp(y0, 0, _ph - 1);
        return new Viewport(x0, y0, Math.Clamp(x1 - x0, 1, _pw - x0), Math.Clamp(y1 - y0, 1, _ph - y0)) { MinDepth = v.MinDepth, MaxDepth = v.MaxDepth };
    }

    static Viewport ToLogical(Viewport v)
    {
        int x0 = (int)MathF.Round((v.X - _ox) / _scale), y0 = (int)MathF.Round((v.Y - _oy) / _scale);
        int x1 = (int)MathF.Round((v.X + v.Width - _ox) / _scale), y1 = (int)MathF.Round((v.Y + v.Height - _oy) / _scale);
        return new Viewport(Math.Max(0, x0), Math.Max(0, y0), Math.Max(1, x1 - x0), Math.Max(1, y1 - y0)) { MinDepth = v.MinDepth, MaxDepth = v.MaxDepth };
    }

    // ---- Redirect targets (the relinker points the game's calls here) --------------------------------------------

    /// <summary>GraphicsDevice.Viewport setter.</summary>
    public static void SetViewport(GraphicsDevice device, Viewport value)
    {
        Update(device);
        if (!Active || !OnBackBuffer(device)) { device.Viewport = value; return; }
        var physical = ToPhysical(value);
        _lastLogical = value; _lastPhysical = physical;
        device.Viewport = physical;
    }

    /// <summary>GraphicsDevice.Viewport getter.</summary>
    public static Viewport GetViewport(GraphicsDevice device)
    {
        var v = device.Viewport;
        Update(device);
        if (!Active || !OnBackBuffer(device)) return v;
        return Same(v, _lastPhysical) ? _lastLogical : ToLogical(v);
    }

    static bool Same(Viewport a, Viewport b) => a.X == b.X && a.Y == b.Y && a.Width == b.Width && a.Height == b.Height;

    /// <summary>GraphicsDevice.SetRenderTarget(RenderTarget2D). Switching to the back buffer resets the viewport to
    /// the whole logical screen (XNA always reset it; FNA skips a redundant switch).</summary>
    public static void SetRenderTarget(GraphicsDevice device, RenderTarget2D? target)
    {
        device.SetRenderTarget(target);
        if (target == null) ResetViewport(device);
    }

    /// <summary>GraphicsDevice.SetRenderTargets(params RenderTargetBinding[]).</summary>
    public static void SetRenderTargets(GraphicsDevice device, RenderTargetBinding[]? targets)
    {
        device.SetRenderTargets(targets);
        if (targets == null || targets.Length == 0) ResetViewport(device);
    }

    static void ResetViewport(GraphicsDevice device)
    {
        Update(device);
        if (!Active) return;
        var full = new Viewport(0, 0, LogicalWidth, LogicalHeight);
        SetViewport(device, full);
    }

    /// <summary>SpriteBatch.Begin(): on the back buffer, scaled from logical pixels.</summary>
    public static void Begin(SpriteBatch batch)
    {
        if (!Scaled(batch)) { batch.Begin(); return; }
        batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.LinearClamp, DepthStencilState.None,
            RasterizerState.CullCounterClockwise, null, UiTransform);
    }

    /// <summary>SpriteBatch.Begin(sortMode, blendState, samplerState, depthStencilState, rasterizerState).</summary>
    public static void Begin(SpriteBatch batch, SpriteSortMode sortMode, BlendState blendState, SamplerState samplerState,
        DepthStencilState depthStencilState, RasterizerState rasterizerState)
    {
        if (!Scaled(batch)) { batch.Begin(sortMode, blendState, samplerState, depthStencilState, rasterizerState); return; }
        batch.Begin(sortMode, blendState, samplerState, depthStencilState, rasterizerState, null, UiTransform);
    }

    static bool Scaled(SpriteBatch batch)
    {
        var device = batch.GraphicsDevice;
        Update(device);
        return Active && OnBackBuffer(device);
    }

    // ---- Back buffer size, full screen -------------------------------------------------------------------------

    static GraphicsSettings Settings => PortSettings.Current.Graphics;

    /// <summary>Whether full screen is in effect.</summary>
    public static bool Fullscreen { get; private set; }

    /// <summary>The display's size in pixels (0 x 0 if unknown).</summary>
    public static (int Width, int Height) DisplaySize { get; private set; }

    /// <summary>The 3D resolution "Match resolution" stands for: the logical screen's size on the back buffer.</summary>
    public static (int Width, int Height) SceneMatchSize => (_bw, _bh);

    /// <summary>The 3D resolution in effect.</summary>
    public static (int Width, int Height) SceneSize => (_sceneW, _sceneH);

    /// <summary>GameHooks.OnGameCreated: the engine has read GameSettingsXML but created nothing yet.</summary>
    public static void OnGameCreated(Game game)
    {
        if (GameSettingsObject() is not { } gs) { Console.Error.WriteLine("[apocz] GameSettings not found; resolution settings are off"); return; }
        var t = gs.GetType();
        int Get(string f) => (int)t.GetField(f)!.GetValue(gs)!;
        _console = (Get("GBufferSizeX"), Get("GBufferSizeY"), Get("BackBufferSizeX"), Get("BackBufferSizeY"));
        LogicalWidth = Get("RenderTargetSizeX");
        LogicalHeight = Get("RenderTargetSizeY");
        _pw = LogicalWidth; _ph = LogicalHeight; _bw = _pw; _bh = _ph;
        _settings = gs;
        ApplySceneSize(SceneTarget(), recreate: false);
    }

    /// <summary>FrameSync.EndFrame, after Present: applies output and 3D resolution changes.</summary>
    public static void EndFrame(Game game)
    {
        if (game.Services.GetService(typeof(IGraphicsDeviceManager)) is not GraphicsDeviceManager gdm) return;
        var device = game.GraphicsDevice;
        ReadDisplaySize(game);

        bool changed = false;
        if (gdm.IsFullScreen != Settings.Fullscreen) { gdm.IsFullScreen = Settings.Fullscreen; changed = true; }
        Fullscreen = Settings.Fullscreen;
        var (w, h) = Settings.Width > 0 && Settings.Height > 0 ? (Settings.Width, Settings.Height) : GameHooks.WindowPixels;
        if (Fullscreen && (Settings.Width <= 0 || Settings.Height <= 0) && DisplaySize.Width > 0) (w, h) = DisplaySize;
        if (w > 0 && h > 0)
        {
            w = Math.Clamp(w, 320, 16384); h = Math.Clamp(h, 180, 16384);
            var pp = device.PresentationParameters;
            if (pp.BackBufferWidth != w || pp.BackBufferHeight != h)
            {
                gdm.PreferredBackBufferWidth = w; gdm.PreferredBackBufferHeight = h;
                changed = true;
            }
        }
        if (changed)
        {
            gdm.ApplyChanges();
            Console.Error.WriteLine($"[apocz] output {device.PresentationParameters.BackBufferWidth}x{device.PresentationParameters.BackBufferHeight}{(Fullscreen ? " full screen" : "")}");
        }
        Update(device);
        if (Active && OnBackBuffer(device)) device.Viewport = new Viewport(_ox, _oy, _bw, _bh);

        // 3D resolution: wait until it has been the same for a moment (a window being dragged larger), then apply.
        var scene = SceneTarget();
        if (scene != (_sceneW, _sceneH))
        {
            if (scene != _pendingScene) { _pendingScene = scene; _pendingSince = Environment.TickCount64; }
            else if (Environment.TickCount64 - _pendingSince > 300) ApplySceneSize(scene, recreate: true);
        }
    }

    static void ReadDisplaySize(Game game)
    {
        if (Environment.TickCount64 - _displayCheckedAt < 2000) return;
        _displayCheckedAt = Environment.TickCount64;
        try
        {
            var mode = game.GraphicsDevice.Adapter.CurrentDisplayMode;
            DisplaySize = (mode.Width, mode.Height);
        }
        catch (Exception) { }
    }

    static long _displayCheckedAt = -10000;

    // ---- 3D resolution -----------------------------------------------------------------------------------------

    static object? _settings;
    static (int GX, int GY, int BX, int BY) _console = (Resolutions.ConsoleSceneWidth, Resolutions.ConsoleSceneHeight, Resolutions.ConsoleSceneWidth, Resolutions.ConsoleSceneHeight);
    static int _sceneW, _sceneH;
    static (int, int) _pendingScene;
    static long _pendingSince;

    /// <summary>The console's BackBufferSize, for the HUD scale and the loading screen (the relinker filters their
    /// reads of GameSettings.BackBufferSizeX/Y through these).</summary>
    public static int ConsoleBackBufferWidth(int current) => _console.BX;
    public static int ConsoleBackBufferHeight(int current) => _console.BY;

    static (int, int) SceneTarget()
    {
        int w = Settings.SceneWidth, h = Settings.SceneHeight;
        if (w <= 0 || h <= 0) (w, h) = (_bw, _bh);
        return (Math.Clamp(w, _console.GX, Resolutions.MaxSceneWidth), Math.Clamp(h, _console.GY, Resolutions.MaxSceneHeight));
    }

    static object? GameSettingsObject() =>
        EngineFields.Type("EGEngine.EndGameEngine")?.GetField("GameSettings", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);

    static void ApplySceneSize((int W, int H) size, bool recreate)
    {
        if (_settings == null) return;
        var level = EngineFields.Type("EGEngine.LevelBaseMenu");
        if (recreate && level != null && !CanRecreate(level)) return;   // a level is loading: try again next frame
        var t = _settings.GetType();
        t.GetField("GBufferSizeX")!.SetValue(_settings, size.W);
        t.GetField("GBufferSizeY")!.SetValue(_settings, size.H);
        t.GetField("BackBufferSizeX")!.SetValue(_settings, size.W);
        t.GetField("BackBufferSizeY")!.SetValue(_settings, size.H);
        (_sceneW, _sceneH) = size;
        Console.Error.WriteLine($"[apocz] 3D resolution {size.W}x{size.H}");
        if (recreate && level != null) RecreateTargets(level);
    }

    const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    static bool CanRecreate(Type level)
    {
        var state = level.GetField("LoadState", S)?.GetValue(null)?.ToString();
        return state != "Loading";
    }

    static readonly string[] TargetFields = ["compositeRenderTarget", "NormalRenderTarget", "MaterialRenderTarget", "DiffuseRenderTarget", "DepthRenderTarget"];

    /// <summary>Recreates the level's render targets at the new size (LevelBaseMenu.LoadRenderTargets, which also
    /// rebuilds the G-buffer bindings) and frees the old ones. Main thread, between frames.</summary>
    static void RecreateTargets(Type level)
    {
        if (level.GetField("compositeRenderTarget", S)?.GetValue(null) == null) return;   // no level loaded yet
        var old = new List<GraphicsResource>();
        foreach (var f in TargetFields) if (level.GetField(f, S)?.GetValue(null) is GraphicsResource r) old.Add(r);
        foreach (var f in new[] { "bloomRenderTarget", "shadowRenderTarget2" })
            if (level.GetField(f, S)?.GetValue(null) is Array a) foreach (var r in a) if (r is GraphicsResource g) old.Add(g);
        var load = level.GetMethod("LoadRenderTargets", S, Type.EmptyTypes);
        if (load == null) { Console.Error.WriteLine("[apocz] LoadRenderTargets not found; 3D resolution applies at the next level load"); return; }
        load.Invoke(null, null);
        var device = (old.FirstOrDefault()?.GraphicsDevice);
        if (device != null)
        {
            for (int i = 0; i < 16; i++) device.Textures[i] = null;
            for (int i = 0; i < 4; i++) device.VertexTextures[i] = null;
        }
        var current = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var f in TargetFields) if (level.GetField(f, S)?.GetValue(null) is { } r) current.Add(r);
        foreach (var f in new[] { "bloomRenderTarget", "shadowRenderTarget2" })
            if (level.GetField(f, S)?.GetValue(null) is Array a) foreach (var r in a) if (r != null) current.Add(r);
        foreach (var r in old) if (!current.Contains(r)) r.Dispose();
    }

    // ---- Shader constants that assumed the console's G-buffer size ----------------------------------------------

    static Func<object?, Effect?>? _materialEffect;
    static Effect? _texelEffect;
    static readonly List<(EffectParameter Param, float Z, float W, bool BackBuffer)> TexelParams = [];
    static EffectParameter? _originParam;

    /// <summary>Each level frame: the particle shaders' screen texel sizes (the installer turned the Xbox shaders'
    /// hard-coded 1 / (1040, 600) and 1 / (1280, 720) into parameters; Installer/Xenos/ScreenTexel.cs).</summary>
    static readonly bool KeepConsoleTexels = Environment.GetEnvironmentVariable("APOCZ_CONSOLE_TEXELS") == "1";   // A/B check

    public static void ApplyShaderTexels()
    {
        if (KeepConsoleTexels) return;
        if (_materialEffect == null)
        {
            if (EngineFields.Type("EGEngine.EndGameEngine") is not { } engine) return;
            _materialEffect = EngineFields.Getter<Effect?>(engine, "MaterialEffect");
        }
        var fx = _materialEffect(null);
        if (fx == null) return;
        if (!ReferenceEquals(fx, _texelEffect))
        {
            _texelEffect = fx;
            TexelParams.Clear();
            _originParam = fx.Parameters["ApocZ_PixelOrigin"];
            foreach (var p in fx.Parameters)
            {
                bool g = p.Name?.StartsWith("ApocZ_GBufferTexel_") == true, b = p.Name?.StartsWith("ApocZ_BackBufferTexel_") == true;
                if (g || b) { var v = p.GetValueVector4(); TexelParams.Add((p, v.Z, v.W, b)); }
            }
        }
        if (TexelParams.Count == 0 || _sceneW <= 0 || _sceneH <= 0) return;
        // The soft particles draw into the scene (G-buffer size); the screen-space particles draw on the back buffer,
        // into the 1280x720 picture's place there (origin and size in back-buffer pixels).
        foreach (var (param, z, w, backBuffer) in TexelParams)
            param.SetValue(backBuffer ? new Vector4(1f / _bw, 1f / _bh, z, w) : new Vector4(1f / _sceneW, 1f / _sceneH, z, w));
        _originParam?.SetValue(new Vector4(-_ox, -_oy, 0, 0));
    }

    // ---- Set Character -----------------------------------------------------------------------------------------

    static RenderTarget2D? _menuTarget;

    /// <summary>Set Character draws the character and its text into LevelBaseMenu.DiffuseRenderTarget and then scales
    /// that into the screen, so text sizes depend on that target's size. Its reads of the target are filtered
    /// through here: it gets a target of the console's G-buffer size, as on the Xbox.</summary>
    public static RenderTarget2D SetCharacterTarget(RenderTarget2D gbuffer)
    {
        if (gbuffer == null || (gbuffer.Width == _console.GX && gbuffer.Height == _console.GY)) return gbuffer!;
        if (_menuTarget == null || _menuTarget.IsDisposed || _menuTarget.GraphicsDevice != gbuffer.GraphicsDevice)
        {
            _menuTarget?.Dispose();
            _menuTarget = new RenderTarget2D(gbuffer.GraphicsDevice, _console.GX, _console.GY, false, gbuffer.Format, gbuffer.DepthStencilFormat);
        }
        return _menuTarget;
    }

    /// <summary>Size of the target Set Character draws into (for mouse hit-testing).</summary>
    public static (int Width, int Height) SetCharacterSize => (_console.GX, _console.GY);
}
