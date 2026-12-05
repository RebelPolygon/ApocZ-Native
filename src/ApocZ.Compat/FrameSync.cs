using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;

namespace ApocZ.Compat;

/// <summary>
/// Frame rate above 30 without changing the game's speed (see docs/rendering.md).
///
/// The simulation thread (LevelBaseMenu.UpdateThreadNew) computes one tick into a free slot of a two-slot queue
/// and then waits; the original draw (LevelBaseMenu.DrawLevel) drew the full slot and freed it, so the game ran
/// exactly one tick per frame. The relinker makes DrawLevel ask <see cref="BeginLevelFrame"/> instead: the slot
/// being shown is kept, and a real-time accumulator frees it (letting the simulation run its next tick) once per
/// 1/30 s of display time. Every frame in between draws the kept slot with the camera interpolated from the
/// previous tick's camera (<see cref="BeforeDrawGameLevel"/>), so motion is smooth while the simulation, its
/// time step and everything it computes stay exactly as on the Xbox.
///
/// The time values the simulation reads from the main loop are pinned to one tick (<see cref="PinTimeStep"/>,
/// <see cref="PinGameTime"/>), draw-side timers are scaled to the time shown (<see cref="PerDraw(float)"/>) or
/// stepped once per tick (<see cref="PerTick(float)"/>), and <see cref="EndFrame"/> paces frames, never faster
/// than <see cref="FrameRates.HardCap"/>.
/// </summary>
public static class FrameSync
{
    // ---- Clock -------------------------------------------------------------------------------------------------

    static readonly long Origin = Stopwatch.GetTimestamp();
    static double Now => (Stopwatch.GetTimestamp() - Origin) / (double)Stopwatch.Frequency;

    /// <summary>The game's simulation step (GameSettingsXML TimeStepMilliseconds, in 100 ns units: 333334).</summary>
    static long _stepTicks = 333334;
    static double Step => _stepTicks * 1e-7;

    static GraphicsSettings Settings => PortSettings.Current.Graphics;

    /// <summary>"30 (Console)": the original pacing, one tick per frame and nothing interpolated.</summary>
    static bool Lockstep => Settings.FrameRate == FrameRates.Console;

    // ---- Per-frame values the patched draw code reads ------------------------------------------------------------

    /// <summary>Simulation time shown by this frame, in ticks (1 at 30 fps, about 0.21 at 144). Draw-side timers
    /// that the game stepped once per frame are multiplied by this.</summary>
    public static float DrawScale { get; private set; } = 1f;

    /// <summary>True on the first frame that shows a new tick. Draw code with per-tick side effects runs only then.</summary>
    public static bool FirstFrameOfTick { get; private set; } = true;

    /// <summary>How far between the previous tick (0) and the shown one (1) this frame is.</summary>
    public static float Alpha { get; private set; } = 1f;

    /// <summary>A per-frame step of a draw-side timer, scaled to the time this frame shows.</summary>
    public static float PerDraw(float step) => step * DrawScale;
    public static Vector4 PerDraw(Vector4 step) => step * DrawScale;

    /// <summary>A per-frame step that has to stay per tick (it gates gameplay or spawns things): the full step on
    /// the first frame of each tick, nothing on the others.</summary>
    public static float PerTick(float step) => FirstFrameOfTick ? step : 0f;
    public static int PerTick(int step) => FirstFrameOfTick ? step : 0;
    public static bool PerTick(bool flag) => flag && FirstFrameOfTick;

    // ---- Time the simulation reads ------------------------------------------------------------------------------

    static GameTime _simTime = new(TimeSpan.Zero, TimeSpan.FromTicks(333334));
    static double _realElapsed;

    /// <summary>GameEngine.Update stores the main loop's GameTime in EndGameEngine.currentEleapsedTime for the
    /// simulation thread. While that thread runs, it gets a GameTime of exactly one tick instead.</summary>
    public static GameTime PinGameTime(GameTime real)
    {
        EnsureEngine();
        // Every main-loop pass runs this; if the previous pass drew nothing (so EndFrame didn't pace it), pace here.
        if (!_pacedSinceUpdate) Pace();
        _pacedSinceUpdate = false;
        _realElapsed = real.ElapsedGameTime.TotalSeconds;
        return SimRunning ? _simTime : real;
    }

    /// <summary>Same for EndGameEngine.currentTimeStep: 0.033 while the simulation runs (the original's whole
    /// milliseconds of a 30 Hz frame), the real frame time otherwise (menus before the level is loaded).</summary>
    public static float PinTimeStep(float original) =>
        SimRunning ? (float)Math.Floor(Step * 1000) * 0.001f : (float)Math.Clamp(_realElapsed, 0, 0.1);

    // ---- The draw: pacing --------------------------------------------------------------------------------------

    static double _acc, _lastLevelFrame = -1, _lastShown;
    static long _released, _frameNumber;

    /// <summary>The simulation's time step as the game uses it (currentTimeStep while it runs: 0.033 s).</summary>
    public static float TickSeconds => (float)Math.Floor(Step * 1000) * 0.001f;

    /// <summary>The tick on screen (counts up by one per simulation tick shown).</summary>
    public static long ShownTick => _released;

    /// <summary>Counts level frames (draw-side caches use it).</summary>
    public static long FrameNumber => _frameNumber;

    /// <summary>Frames between ticks are being interpolated (not "30 (Console)").</summary>
    public static bool Interpolating => !Lockstep && E.Ready;
    static bool _levelFrame;

    /// <summary>Replaces DrawLevel's "is the render slot full?" test. Decides which slot this frame shows, frees
    /// the previous one when a tick's worth of time has been shown, and returns false when no slot is ready.</summary>
    public static bool BeginLevelFrame(int[] status, ref int render)
    {
        EnsureEngine();
        RestoreCamera();
        double now = Now;
        double dt = _lastLevelFrame < 0 ? 0 : Math.Clamp(now - _lastLevelFrame, 0, 0.25);
        _lastLevelFrame = now;
        _levelFrame = true;
        _frameNumber++;
        if ((_frameNumber & 511) == 0) Interpolation.Prune();
        int r = render, next = r == 0 ? 1 : 0;
        bool released = false;
        if (status[r] != 1)
        {
            // Nothing shown yet (start, or a level load reset the queue): take whichever slot is ready.
            if (status[next] != 1) { DrawScale = 0; FirstFrameOfTick = false; Alpha = 1; return false; }
            render = r = next;
            _acc = 0;
            _released++;
            _lastShown = _released;
            Array.Clear(Snaps);
            released = true;
        }
        else if (Lockstep)
        {
            _acc = 0;
            if (status[next] == 1) { Release(status, ref render, r, next); released = true; }
        }
        else
        {
            _acc += dt;
            if (_acc >= Step && status[next] == 1)
            {
                SnapshotCameras(r);
                Release(status, ref render, r, next);
                _acc -= Step;
                released = true;
            }
            // If the simulation falls behind, hold the newest tick; don't build up time to rush through later.
            if (_acc > 2 * Step) _acc = 2 * Step;
        }
        double alpha = Lockstep ? 1 : Math.Min(1, _acc / Step);
        double shown = _released + alpha;
        DrawScale = Lockstep ? 1f : (float)Math.Clamp(shown - _lastShown, 0, 3);
        _lastShown = shown;
        Alpha = (float)alpha;
        FirstFrameOfTick = released;
        Stats.LevelFrame(released);
        return true;
    }

    static void Release(int[] status, ref int render, int r, int next)
    {
        status[r] = 0;
        render = next;
        _released++;
        _simTime = new GameTime(TimeSpan.FromTicks(_released * _stepTicks), TimeSpan.FromTicks(_stepTicks));
        XboxThread.SignalFrameDrawn();
    }

    // ---- The draw: camera interpolation ------------------------------------------------------------------------

    struct CameraSnap
    {
        public bool Valid;
        public Vector3 Eye, EyePosition, CameraPos;
        public Quaternion Rotation;
        public Matrix Projection;
    }

    static readonly CameraSnap[] Snaps = new CameraSnap[4];
    static readonly object?[] Shadow = new object?[4], Original = new object?[4];
    static readonly BoundingFrustum?[] ShadowFrustum = new BoundingFrustum?[4], OriginalFrustum = new BoundingFrustum?[4];
    static readonly Matrix[] TickViews = new Matrix[4];
    static readonly Matrix[] TickWorldViews = new Matrix[4], ShownWorldViews = new Matrix[4];
    static readonly long[] WorldViewFrame = [-1, -1, -1, -1], OriginFrame = [-1, -1, -1, -1];
    static readonly Vector3[] Origins = new Vector3[4];
    static readonly object?[] PlayerObjects = new object?[4];
    static int _swappedSlot = -1;
    static Vector3 _eyeRel;   // player one's shown eye relative to the render origin (measurements)

    /// <summary>A camera that moves further than this in one tick is not interpolated (spawn, teleport).</summary>
    const float SnapDistance = 400f;

    /// <summary>Where the camera is in world space, and which way it looks. Draws work relative to the slot's
    /// render origin (vecHeadPosition with its height dropped), so the view's eye is relative to that too.</summary>
    static void Camera(object dq, Vector3 head, out Vector3 eye, out Quaternion rotation, out Matrix view)
    {
        view = E.View(dq);
        eye = E.CameraEyePos(dq) + new Vector3(head.X, 0, head.Z);
        var r = view;
        r.Translation = Vector3.Zero;
        rotation = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(r));
    }

    static void SnapshotCameras(int slot)
    {
        var players = E.Players(null);
        for (int i = 0; i < Snaps.Length; i++)
        {
            Snaps[i].Valid = false;
            if (players == null || i >= players.Length || players[i] is not { } p || !E.IsValid(p)) continue;
            var dq = E.DataQueue(p)[slot];
            if (dq == null) continue;
            Camera(dq, E.HeadPosition(p)[slot], out var eye, out var rot, out _);
            if (!Finite(eye) || !float.IsFinite(rot.W) || !float.IsFinite(rot.X)) continue;   // no camera yet (spawning)
            Snaps[i] = new CameraSnap
            {
                Valid = true, Eye = eye, Rotation = rot, Projection = E.Projection(dq),
                EyePosition = E.EyePosition(dq), CameraPos = E.CameraPos(dq),
            };
        }
    }

    /// <summary>Every camera is interpolated (on foot, third person, vehicles; Interpolation blends the vehicle and
    /// the bodies to match) except the OverridePosition-only one, whose view isn't relative to the render origin.
    /// In a vehicle both flags are set and PlayerBase takes the OverrideCamera path (the vehicle's chase camera).</summary>
    static bool Interpolates(object player) => E.OverrideCamera(player) || !E.OverridePosition(player);

    /// <summary>Called by DrawLevel just before DrawGameLevel(slot); returns the slot. For each local player it
    /// puts an interpolated copy of the slot's camera data (view, projection, frustum) in place of the original
    /// until <see cref="AfterDrawGameLevel"/>. The simulation never writes the shown slot, so it isn't disturbed.</summary>
    public static int BeforeDrawGameLevel(int slot)
    {
        VirtualScreen.ApplyShaderTexels();
        if (!E.Ready) return slot;
        var players = E.Players(null);
        if (players == null) return slot;
        for (int i = 0; i < Math.Min(4, players.Length); i++)
        {
            PlayerObjects[i] = players[i];
            if (players[i] is { } q && E.IsValid(q))
            {
                var h = E.HeadPosition(q)[slot];
                Origins[i] = new Vector3(h.X, 0, h.Z);
                OriginFrame[i] = _frameNumber;
                if (E.DataQueue(q)[slot] is { } tq)
                {
                    Camera(tq, h, out var te, out var tr, out _);
                    if (i == 0) _eyeRel = E.CameraEyePos(tq);
                    TickWorldViews[i] = Matrix.CreateTranslation(-te) * Matrix.CreateFromQuaternion(tr);
                }
            }
        }
        if (Lockstep) return slot;
        float a = Alpha;
        for (int i = 0; i < Math.Min(4, players.Length); i++)
        {
            if (!Snaps[i].Valid || players[i] is not { } p || !E.IsValid(p) || !Interpolates(p)) continue;
            var queue = E.DataQueue(p);
            var frustums = E.Frustum(p);
            var dq = queue[slot];
            if (dq == null) continue;
            var head = E.HeadPosition(p)[slot];
            Camera(dq, head, out var eye, out var rot, out var view);
            ref var s = ref Snaps[i];
            if (!Finite(eye) || !float.IsFinite(rot.W) || Vector3.DistanceSquared(eye, s.Eye) > SnapDistance * SnapDistance) continue;

            var eyeShown = Vector3.Lerp(s.Eye, eye, a);
            var rotShown = Quaternion.Slerp(s.Rotation, rot, a);
            var eyeRelative = eyeShown - new Vector3(head.X, 0, head.Z);
            var viewShown = Matrix.CreateTranslation(-eyeRelative) * Matrix.CreateFromQuaternion(rotShown);
            var projShown = Matrix.Lerp(s.Projection, E.Projection(dq), a);
            var viewProj = viewShown * projShown;

            var copy = Shadow[i] ??= E.NewDataQueue();
            E.CopyDataQueue(dq, copy);
            E.SetView(copy, viewShown);
            E.SetProjection(copy, projShown);
            E.SetViewProj(copy, viewProj);
            E.SetInvViewProj(copy, Matrix.Invert(viewProj));
            E.SetCameraEyePos(copy, eyeRelative);
            E.SetEyePosition(copy, Vector3.Lerp(s.EyePosition, E.EyePosition(dq), a));
            E.SetCameraPos(copy, Vector3.Lerp(s.CameraPos, E.CameraPos(dq), a));
            var frustum = ShadowFrustum[i] ??= new BoundingFrustum(viewProj);
            frustum.Matrix = viewProj;

            TickViews[i] = view;
            ShownWorldViews[i] = Matrix.CreateTranslation(-eyeShown) * Matrix.CreateFromQuaternion(rotShown);
            WorldViewFrame[i] = _frameNumber;
            Original[i] = dq;
            OriginalFrustum[i] = frustums[slot];
            queue[slot] = copy;
            frustums[slot] = frustum;
            _swappedSlot = slot;
            if (i == 0) { Stats.ShownCamera(eyeShown, rotShown); _eyeRel = eyeRelative; }
        }
        return slot;
    }

    static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    /// <summary>Which local player (0-3) this is, or -1.</summary>
    public static int PlayerSlot(object player)
    {
        for (int i = 0; i < PlayerObjects.Length; i++) if (ReferenceEquals(PlayerObjects[i], player)) return i;
        return -1;
    }

    /// <summary>This frame's world-space views of local player <paramref name="i"/>: the shown tick's and the
    /// interpolated one. False when that camera isn't interpolated this frame.</summary>
    public static bool CameraViews(int i, out Matrix tick, out Matrix shown)
    {
        tick = shown = Matrix.Identity;
        if (i < 0 || i >= 4 || WorldViewFrame[i] != _frameNumber || Original[i] == null) return false;
        tick = TickWorldViews[i]; shown = ShownWorldViews[i];
        return true;
    }

    /// <summary>The shown tick's world-space view of local player <paramref name="i"/> (this frame).</summary>
    public static bool TickWorldView(int i, out Matrix view)
    {
        view = i >= 0 && i < 4 ? TickWorldViews[i] : Matrix.Identity;
        return i >= 0 && i < 4 && OriginFrame[i] == _frameNumber;
    }

    /// <summary>The shown slot's render origin (player one's vecHeadPosition, height dropped): world draws subtract it.</summary>
    public static bool RenderOrigin(out Vector3 origin)
    {
        origin = Origins[0];
        return OriginFrame[0] == _frameNumber;
    }

    /// <summary>A local player's position in the shown slot (interpolated when its camera is): where its body goes.</summary>
    public static bool ShownCameraPos(object player, int slot, out Vector3 position)
    {
        position = default;
        int i = PlayerSlot(player);
        if (i < 0 || !E.Ready) return false;
        var dq = E.DataQueue(player)[slot];
        if (dq == null) return false;
        position = E.CameraPos(dq);
        return true;
    }

    /// <summary>Called by DrawLevel right after DrawGameLevel: puts the slot's own camera data back.</summary>
    public static void AfterDrawGameLevel() => RestoreCamera();

    static void RestoreCamera()
    {
        if (_swappedSlot < 0) return;
        var players = E.Players(null);
        for (int i = 0; i < Original.Length; i++)
        {
            if (Original[i] == null) continue;
            if (players != null && i < players.Length && players[i] is { } p)
            {
                var queue = E.DataQueue(p);
                if (ReferenceEquals(queue[_swappedSlot], Shadow[i])) queue[_swappedSlot] = Original[i];
                var frustums = E.Frustum(p);
                if (ReferenceEquals(frustums[_swappedSlot], ShadowFrustum[i])) frustums[_swappedSlot] = OriginalFrustum[i]!;
            }
            Original[i] = null;
            OriginalFrustum[i] = null;
        }
        _swappedSlot = -1;
    }

    /// <summary>The first-person weapon (and its scope, holographic sight and muzzle flash) is placed relative to
    /// the tick's camera, so it is drawn with the tick's view: it stays put on screen instead of swimming against
    /// the interpolated camera. The relinker routes the view reads in those draw methods here.</summary>
    public static Matrix TickView(object dataQueue)
    {
        if (!Interpolation.WeaponUsesTickView) return E.View(dataQueue);   // its pose is blended relative to the shown camera
        for (int i = 0; i < Shadow.Length; i++)
            if (ReferenceEquals(dataQueue, Shadow[i]) && Original[i] != null) return TickViews[i];
        return E.View(dataQueue);
    }

    static readonly Matrix[] RefScratch = new Matrix[8];
    static int _refNext;

    /// <summary><see cref="TickView"/> for code that takes the view by reference (it only reads it).</summary>
    public static ref Matrix TickViewRef(object dataQueue)
    {
        int i = _refNext = (_refNext + 1) & 7;
        RefScratch[i] = TickView(dataQueue);
        return ref RefScratch[i];
    }

    // ---- End of frame: pacing, vertical sync ------------------------------------------------------------------

    static Game? _game;
    static double _deadline, _lastFrameEnd = -1, _sleepMargin = 0.0005;
    static bool? _vsyncApplied;
    static float _refresh = 60;
    static double _refreshCheckedAt = -10;

    /// <summary>The frame-rate ceiling in effect: the setting, or the display's refresh rate, never above
    /// <see cref="FrameRates.HardCap"/> and never below 30.</summary>
    public static double TargetFps
    {
        get
        {
            int setting = Settings.FrameRate;
            double fps = setting switch
            {
                FrameRates.MatchDisplay => Settings.VSync ? _refresh * 1.1 + 2 : _refresh,   // vsync paces; this is a backstop
                FrameRates.Console => 1 / Step,
                < 0 => FrameRates.HardCap,
                _ => Math.Max(setting, 30),
            };
            return Math.Min(fps, FrameRates.HardCap);
        }
    }

    /// <summary>The display's refresh rate (60 if it can't be read).</summary>
    public static float DisplayRefreshRate => _refresh;

    /// <summary>GameHooks.EndDraw, after Present: waits until it's time for the next frame and applies setting
    /// changes that need the device (vertical sync, back buffer size).</summary>
    public static void EndFrame(Game game)
    {
        _game = game;
        TextureFiltering.Frame(game.GraphicsDevice);
        AudioVolume.Frame();
        Brightness.Frame(game.GraphicsDevice);
        ChatBox.Tick();
        VoiceChat.Frame(game);
        double now = Now;
        if (!_levelFrame)
        {
            // Outside a level (title, menus before loading): draw-side timers follow real time.
            DrawScale = _lastFrameEnd < 0 ? 1 : (float)Math.Clamp((now - _lastFrameEnd) / Step, 0, 3);
            FirstFrameOfTick = true;
        }
        _levelFrame = false;

        if (game.IsFixedTimeStep) game.IsFixedTimeStep = false;   // EndGameEngine.LoadContent turns it on
        SettingsScript.Apply();
        VehicleTeleport.Apply();
        if (now - _refreshCheckedAt > 2) { _refreshCheckedAt = now; _refresh = ReadRefreshRate(game); }
        ApplyVSync(game);
        VirtualScreen.EndFrame(game);
        Stats.Frame(now, game);

        Pace();
    }

    static bool _pacedSinceUpdate = true;

    /// <summary>Waits for the next frame's deadline: sleeps most of the way, then spins the last fraction of a
    /// millisecond. The period is never shorter than 1 / <see cref="FrameRates.HardCap"/>.</summary>
    static void Pace()
    {
        _pacedSinceUpdate = true;
        double now = Now;
        double period = Math.Max(1 / TargetFps, 1.0 / FrameRates.HardCap);
        _deadline += period;
        if (_deadline < now - period) _deadline = now;   // fell behind (a hitch): don't try to catch up
        double remaining = _deadline - now;
        if (remaining > _sleepMargin)
        {
            double before = Now;
            SDL3.SDL.SDL_DelayNS((ulong)((remaining - _sleepMargin) * 1e9));
            double overshoot = Now - before - (remaining - _sleepMargin);
            _sleepMargin = Math.Clamp(_sleepMargin * 0.95 + Math.Max(overshoot, 0) * 1.5 * 0.05, 0.0001, 0.002);
        }
        while (Now < _deadline) Thread.SpinWait(20);
        _lastFrameEnd = Now;
    }

    static void ApplyVSync(Game game)
    {
        bool want = Settings.FrameRate == FrameRates.MatchDisplay && Settings.VSync;
        if (_vsyncApplied == want) return;
        if (game.Services.GetService(typeof(IGraphicsDeviceManager)) is not GraphicsDeviceManager gdm) return;
        _vsyncApplied = want;
        if (gdm.SynchronizeWithVerticalRetrace == want && game.GraphicsDevice.PresentationParameters.PresentationInterval ==
            (want ? Microsoft.Xna.Framework.Graphics.PresentInterval.One : Microsoft.Xna.Framework.Graphics.PresentInterval.Immediate)) return;
        gdm.SynchronizeWithVerticalRetrace = want;
        gdm.ApplyChanges();
        Console.Error.WriteLine($"[apocz] vertical sync {(want ? "on" : "off")}");
    }

    static unsafe float ReadRefreshRate(Game game)
    {
        try
        {
            uint display = SDL3.SDL.SDL_GetDisplayForWindow(game.Window.Handle);
            var mode = (SDL3.SDL.SDL_DisplayMode*)SDL3.SDL.SDL_GetCurrentDisplayMode(display);
            if (mode != null && mode->refresh_rate >= 20) return mode->refresh_rate;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        return 60;
    }

    // ---- Engine state ------------------------------------------------------------------------------------------

    static bool SimRunning => E.Ready && E.UpdateThreadRunning(null);

    static void EnsureEngine()
    {
        if (E.Ready || E.Failed) return;
        E.Init();
        if (E.Ready) _stepTicks = Math.Max(1, E.FixedTimeStep(null));
    }

    /// <summary>The engine fields this class uses, resolved once.</summary>
    static class E
    {
        public static bool Ready, Failed;
        public static Func<object?, object?[]?> Players = null!;
        public static Func<object?, bool> UpdateThreadRunning = _ => false, IsValid = null!, ThirdPerson = null!, OverrideCamera = null!,
            OverridePosition = null!, Attached = null!;
        public static Func<object?, int> FixedTimeStep = null!;
        public static Func<object?, object?[]> DataQueue = null!;
        public static Func<object?, BoundingFrustum[]> Frustum = null!;
        public static Func<object?, Vector3[]> HeadPosition = null!;
        public static Func<object?, Matrix> View = null!, Projection = null!;
        public static Func<object?, Vector3> CameraEyePos = null!, EyePosition = null!, CameraPos = null!;
        public static Action<object?, Matrix> SetView = null!, SetProjection = null!, SetViewProj = null!, SetInvViewProj = null!;
        public static Action<object?, Vector3> SetCameraEyePos = null!, SetEyePosition = null!, SetCameraPos = null!;
        public static Action<object, object> CopyDataQueue = null!;
        public static Func<object> NewDataQueue = null!;

        public static void Init()
        {
            try
            {
                var level = EngineFields.Type("EGEngine.LevelBaseMenu");
                var player = EngineFields.Type("EGEngine.PlayerBase");
                var queue = EngineFields.Type("EGEngine.DataQueue");
                var engine = EngineFields.Type("EGEngine.EndGameEngine");
                if (level == null || player == null || queue == null || engine == null) return;
                Players = EngineFields.Getter<object?[]?>(level, "Players");
                UpdateThreadRunning = EngineFields.Getter<bool>(level, "UpdateThreadRunning");
                FixedTimeStep = EngineFields.Getter<int>(engine, "FIXED_TIME_STEP");
                IsValid = EngineFields.Getter<bool>(player, "IsValid");
                ThirdPerson = EngineFields.Getter<bool>(player, "ThirdPersonCamera");
                OverrideCamera = EngineFields.Getter<bool>(player, "OverrideCamera");
                OverridePosition = EngineFields.Getter<bool>(player, "OverridePosition");
                Attached = EngineFields.Getter<bool>(player, "IsAttached0");
                DataQueue = EngineFields.Getter<object?[]>(player, "mDataQueue");
                Frustum = EngineFields.Getter<BoundingFrustum[]>(player, "bFrustum");
                HeadPosition = EngineFields.Getter<Vector3[]>(player, "vecHeadPosition");
                View = EngineFields.Getter<Matrix>(queue, "view");
                Projection = EngineFields.Getter<Matrix>(queue, "projection");
                CameraEyePos = EngineFields.Getter<Vector3>(queue, "cameraEyePos");
                EyePosition = EngineFields.Getter<Vector3>(queue, "eyePosition");
                CameraPos = EngineFields.Getter<Vector3>(queue, "cameraPos");
                SetView = EngineFields.Setter<Matrix>(queue, "view");
                SetProjection = EngineFields.Setter<Matrix>(queue, "projection");
                SetViewProj = EngineFields.Setter<Matrix>(queue, "viewProj");
                SetInvViewProj = EngineFields.Setter<Matrix>(queue, "invViewProj");
                SetCameraEyePos = EngineFields.Setter<Vector3>(queue, "cameraEyePos");
                SetEyePosition = EngineFields.Setter<Vector3>(queue, "eyePosition");
                SetCameraPos = EngineFields.Setter<Vector3>(queue, "cameraPos");
                CopyDataQueue = EngineFields.CopyAll(queue);
                NewDataQueue = () => System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(queue);
                Ready = true;
            }
            catch (Exception e)
            {
                Failed = true;
                Console.Error.WriteLine($"[apocz] frame interpolation unavailable: {e.Message}");
            }
        }
    }

    // ---- Developer aid: change graphics settings during a run (APOCZ_GRAPHICS="40:FrameRate=60,50:Width=1920;Height=1080") --

    static class SettingsScript
    {
        static readonly List<(double At, string Assignments)>? Steps = Parse(Environment.GetEnvironmentVariable("APOCZ_GRAPHICS"));
        static readonly double Start = Now;

        static List<(double, string)>? Parse(string? spec) => string.IsNullOrWhiteSpace(spec) ? null
            : spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                  .Select(e => (double.Parse(e[..e.IndexOf(':')], System.Globalization.CultureInfo.InvariantCulture), e[(e.IndexOf(':') + 1)..])).ToList();

        public static void Apply()
        {
            if (Steps == null || Steps.Count == 0 || Now - Start < Steps[0].At) return;
            var (_, assignments) = Steps[0];
            Steps.RemoveAt(0);
            foreach (var a in assignments.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var (name, value) = (a[..a.IndexOf('=')].Trim(), a[(a.IndexOf('=') + 1)..].Trim());
                var prop = typeof(GraphicsSettings).GetProperty(name);
                if (prop == null) { Console.Error.WriteLine($"[dev] no graphics setting {name}"); continue; }
                prop.SetValue(Settings, Convert.ChangeType(value, prop.PropertyType, System.Globalization.CultureInfo.InvariantCulture));
                Console.Error.WriteLine($"[dev] {Now - Start:0.0}s Graphics.{name} = {value}");
            }
        }
    }

    // ---- Developer aid: stand next to a vehicle (APOCZ_TELEPORT_VEHICLE=<seconds>) -------------------------------

    static class VehicleTeleport
    {
        static readonly double At = double.TryParse(Environment.GetEnvironmentVariable("APOCZ_TELEPORT_VEHICLE"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double s) ? s : -1;
        static readonly double Start = Now;
        static bool _done;

        public static void Apply()
        {
            if (At < 0 || _done || Now - Start < At || !E.Ready) return;
            _done = true;
            var ai = EngineFields.Type("EGEngine.AIBase");
            var vehicleType = EngineFields.Type("EGEngine.VehicleCls");
            if (ai == null || vehicleType == null || E.Players(null) is not { } players || players[0] is not { } p) return;
            var vehicles = EngineFields.Getter<object?[]>(ai, "AllVehicles")(null);
            var pos = EngineFields.Getter<Vector3>(vehicleType, "vposition");
            var setPos = EngineFields.Setter<Vector3>(EngineFields.Type("EGEngine.PlayerBase")!, "vecPosition");
            foreach (var v in vehicles ?? [])
            {
                if (v == null) continue;
                var at = pos(v) + new Vector3(120, 60, 0);
                setPos(p, at);
                Console.Error.WriteLine($"[dev] teleported next to a vehicle at {pos(v)}");
                return;
            }
            Console.Error.WriteLine("[dev] no vehicle to teleport to");
        }
    }

    // ---- Measurements (APOCZ_TRACE_FRAMES=<file>) ------------------------------------------------------------------

    /// <summary>Per-frame log for measuring pacing and motion: time, frame time, whether a tick was released, the
    /// shown camera, the player's yaw and the sun's angle. A one-line summary per second goes to stderr.</summary>
    static class Stats
    {
        static readonly string? Path = Environment.GetEnvironmentVariable("APOCZ_TRACE_FRAMES");
        static StreamWriter? _out;
        static double _last = -1, _secondStart = -1;
        static readonly List<double> Times = [];
        static int _ticks;
        static TimeSpan _cpuStart;
        static Vector3 _eye;
        static Quaternion _rot;
        static bool _tickThisFrame;
        static Func<object?, float>? _sunAngle;

        public static void LevelFrame(bool released) { if (released) { _ticks++; _tickThisFrame = true; } }

        public static void ShownCamera(Vector3 eye, Quaternion rotation) { _eye = eye; _rot = rotation; _shown = true; }

        public static void Frame(double now, Game game)
        {
            if (Path == null) return;
            if (_out == null)
            {
                _out = new StreamWriter(Path) { AutoFlush = false };
                _out.WriteLine("t,dt_ms,tick,alpha,eye_x,eye_y,eye_z,yaw_deg,pitch_deg,sun,zombie_x,zombie_z,zombie_frame,arm_x,arm_y,arm_z,light_x,light_z,body_x,body_z,veh_rel_x,veh_rel_y,veh_rel_z,attached,ragdoll_x,ragdoll_y,ragdoll_z,particle_x,particle_y,particle_z");
                _cpuStart = Environment.CpuUsage.TotalTime;
                _secondStart = now;
                if (EngineFields.Type("EGEngine.LevelOutside") is { } outside) _sunAngle = EngineFields.Getter<float>(outside, "SunAngle");
            }
            if (!_shown) ReadTickCamera();
            _shown = false;
            double dt = _last < 0 ? 0 : now - _last;
            _last = now;
            Times.Add(dt * 1000);
            var fwd = Vector3.Transform(Vector3.Forward, Quaternion.Inverse(_rot));
            double yaw = Math.Atan2(fwd.X, -fwd.Z) * 180 / Math.PI, pitch = Math.Asin(Math.Clamp(fwd.Y, -1, 1)) * 180 / Math.PI;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            _out.WriteLine(string.Create(inv, $"{now:0.00000},{dt * 1000:0.000},{(_tickThisFrame ? 1 : 0)},{Alpha:0.000},{_eye.X:0.00},{_eye.Y:0.00},{_eye.Z:0.00},{yaw:0.000},{pitch:0.000},{_sunAngle?.Invoke(null) ?? 0:0.000000},{Interpolation.ProbeZombie.X:0.000},{Interpolation.ProbeZombie.Z:0.000},{Interpolation.ProbeZombieFrame:0.0000},{(Interpolation.ProbeArmFrame == _frameNumber ? Interpolation.ProbeArm.X : float.NaN):0.0000},{Interpolation.ProbeArm.Y:0.0000},{Interpolation.ProbeArm.Z:0.0000},{Interpolation.ProbeLight.X:0.000},{Interpolation.ProbeLight.Z:0.000},{(Interpolation.ProbeBodyFrame == _frameNumber ? Interpolation.ProbeBody.X : float.NaN):0.000},{Interpolation.ProbeBody.Z:0.000},{(Interpolation.ProbeVehicleFrame == _frameNumber ? Interpolation.ProbeVehicle.X - _eyeRel.X : float.NaN):0.000},{Interpolation.ProbeVehicle.Y - _eyeRel.Y:0.000},{Interpolation.ProbeVehicle.Z - _eyeRel.Z:0.000},{(E.Ready && E.Players(null) is { } pl && pl[0] is { } p0 && E.Attached(p0) ? 1 : 0)},{(Interpolation.ProbeRagdollFrame == _frameNumber ? Interpolation.ProbeRagdoll.X : float.NaN):0.000},{Interpolation.ProbeRagdoll.Y:0.000},{Interpolation.ProbeRagdoll.Z:0.000},{(Interpolation.ProbeParticleFrame == _frameNumber ? Interpolation.ProbeParticle.X : float.NaN):0.000},{Interpolation.ProbeParticle.Y:0.000},{Interpolation.ProbeParticle.Z:0.000}"));
            _tickThisFrame = false;
            if (now - _secondStart >= 1)
            {
                var cpu = Environment.CpuUsage.TotalTime;
                Times.Sort();
                double P(double q) => Times.Count == 0 ? 0 : Times[Math.Min(Times.Count - 1, (int)(q * Times.Count))];
                Console.Error.WriteLine(string.Create(inv,
                    $"[frames] {Times.Count / (now - _secondStart):0.0} fps, {_ticks / (now - _secondStart):0.0} ticks/s, frame ms p50 {P(0.5):0.00} p95 {P(0.95):0.00} p99 {P(0.99):0.00} max {P(1):0.00}, cpu {(cpu - _cpuStart).TotalSeconds / (now - _secondStart) * 100:0}%"));
                _out.Flush();
                Times.Clear();
                _ticks = 0;
                _cpuStart = cpu;
                _secondStart = now;
            }
        }

        static bool _shown;

        /// <summary>When nothing is interpolated, the shown camera is the tick's.</summary>
        static void ReadTickCamera()
        {
            if (!E.Ready || E.Players(null) is not { } players || players.Length == 0 || players[0] is not { } p || !E.IsValid(p)) return;
            if (LevelSlot is not int slot) return;
            var dq = E.DataQueue(p)[slot];
            if (dq == null) return;
            Camera(dq, E.HeadPosition(p)[slot], out _eye, out _rot, out _);
        }

        static int? LevelSlot => (_renderSlot ??= EngineFields.Type("EGEngine.LevelBaseMenu") is { } t ? EngineFields.Getter<int>(t, "DataQueueRender") : null)?.Invoke(null);
        static Func<object?, int>? _renderSlot;
    }
}
