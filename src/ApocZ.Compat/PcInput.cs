using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

namespace ApocZ.Compat;

/// <summary>
/// Keyboard and mouse. The game only reads an Xbox controller, so most keys become controller buttons on
/// player one (merged with a real controller if one is connected). Things a controller can't express
/// well are done directly on the player, from a hook the relinker puts after PlayerBase.UpdateInput:
/// mouse look (turning by the mouse's movement rather than a stick's turn rate), hold-to-sprint and
/// choosing a weapon by number or scroll wheel.
///
/// Keyboard and mouse are read once per frame on the main thread (Frame, called from GameHooks.EndDraw);
/// the game polls the controller and updates the player on its own threads, which read that snapshot.
/// </summary>
public static partial class PcInput
{
    // In the world.
    const Buttons Jump = Buttons.A, Crouch = Buttons.B, Reload = Buttons.X, NextWeapon = Buttons.Y,
        Inventory = Buttons.Back, Pause = Buttons.Start, Light = Buttons.DPadRight, ThirdPerson = Buttons.DPadDown,
        ZoomIn = Buttons.DPadUp, ZoomOut = Buttons.DPadDown, Knife = Buttons.DPadLeft, Grenade = Buttons.RightShoulder,
        Launcher = Buttons.LeftShoulder, RightStickClick = Buttons.RightStick, SprintToggle = Buttons.LeftStick;

    static readonly (Keys Key, Buttons Button)[] WorldKeys =
    [
        (Keys.Space, Jump), (Keys.C, Crouch), (Keys.LeftControl, Crouch), (Keys.R, Reload), (Keys.Q, NextWeapon),
        (Keys.Tab, Inventory), (Keys.F, Light), (Keys.F5, ThirdPerson), (Keys.G, Grenade),
        (Keys.X, Launcher), (Keys.T, Knife), (Keys.Z, ZoomIn), (Keys.V, RightStickClick),
    ];

    static readonly (Keys Key, Buttons Button)[] MenuKeys =
    [
        (Keys.Up, Buttons.DPadUp), (Keys.Down, Buttons.DPadDown), (Keys.Left, Buttons.DPadLeft), (Keys.Right, Buttons.DPadRight),
        (Keys.W, Buttons.DPadUp), (Keys.S, Buttons.DPadDown), (Keys.A, Buttons.DPadLeft), (Keys.D, Buttons.DPadRight),
        (Keys.Enter, Buttons.A), (Keys.Space, Buttons.A), (Keys.Back, Buttons.B),
        (Keys.X, Buttons.X), (Keys.Y, Buttons.Y), (Keys.PageUp, Buttons.LeftShoulder), (Keys.PageDown, Buttons.RightShoulder),
    ];

    /// <summary>What the main thread last saw, for the game's threads.</summary>
    sealed record Snapshot(bool Active, Buttons Buttons, Vector2 LeftStick, float LeftTrigger, float RightTrigger, Vector2 RightStick = default);
    static volatile Snapshot _snapshot = new(false, 0, Vector2.Zero, 0, 0);

    static readonly object Lock = new();
    static Vector2 _mouseDelta;          // pixels, drained by the player hook
    static int _weaponRequest;           // 1-9 = slot, -1 = previous; drained by the player hook
    static bool _sprintHeld;

    static KeyboardState _lastKeys;
    static Mode _lastMode = Mode.Title;
    static int _deviceSeenSeq;
    static KeyboardState _hotkeysLast;
    /// <summary>Keys that don't count as "press any key" on the title (window hotkeys and modifiers).</summary>
    static readonly HashSet<Keys> NotStart = [Keys.F11, Keys.LeftAlt, Keys.RightAlt, Keys.LeftControl, Keys.RightControl,
        Keys.LeftShift, Keys.RightShift, Keys.LeftWindows, Keys.RightWindows];
    static bool _wasFocused;
    static double _titleStart = double.MinValue;
    static readonly HashSet<Keys> _held = [];
    static int _lastWheel;
    static bool _captured;
    static readonly List<(Buttons Button, double At)> _pulses = [];
    static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    const double PulseOn = 0.08, PulseGap = 0.08;   // a tap must last at least two of the game's 30 Hz polls

    public static bool Enabled => PortSettings.Current.Controls.KeyboardAndMouse;

    /// <summary>Merges keyboard and mouse into player one's controller state.</summary>
    public static GamePadState Merge(PlayerIndex player, GamePadState real)
    {
        var s = _snapshot;
        if (player != PlayerIndex.One || !s.Active) return real;
        var buttons = s.Buttons | ButtonsOf(real);
        var left = s.LeftStick != Vector2.Zero ? s.LeftStick : real.ThumbSticks.Left;
        var dpad = new GamePadDPad(
            (buttons & Buttons.DPadUp) != 0 ? ButtonState.Pressed : ButtonState.Released,
            (buttons & Buttons.DPadDown) != 0 ? ButtonState.Pressed : ButtonState.Released,
            (buttons & Buttons.DPadLeft) != 0 ? ButtonState.Pressed : ButtonState.Released,
            (buttons & Buttons.DPadRight) != 0 ? ButtonState.Pressed : ButtonState.Released);
        var right = s.RightStick != Vector2.Zero ? s.RightStick : real.ThumbSticks.Right;
        return new GamePadState(new GamePadThumbSticks(left, right),
            new GamePadTriggers(Math.Max(s.LeftTrigger, real.Triggers.Left), Math.Max(s.RightTrigger, real.Triggers.Right)),
            new GamePadButtons(buttons), dpad);
    }

    static Buttons ButtonsOf(GamePadState g)
    {
        Buttons b = 0;
        foreach (var button in AllButtons) if (g.IsButtonDown(button)) b |= button;
        return b;
    }

    static readonly Buttons[] AllButtons =
    [
        Buttons.A, Buttons.B, Buttons.X, Buttons.Y, Buttons.Start, Buttons.Back, Buttons.LeftShoulder, Buttons.RightShoulder,
        Buttons.LeftStick, Buttons.RightStick, Buttons.DPadUp, Buttons.DPadDown, Buttons.DPadLeft, Buttons.DPadRight, Buttons.BigButton,
    ];

    /// <summary>Main thread, once per frame.</summary>
    public static void Frame(Game game)
    {
        if (!Enabled)
        {
            // Keyboard and mouse are off for the game, but the port's own screens (Settings, renaming, Add Address)
            // still run: they read the controller themselves, and typing a name or an address needs the keyboard.
            if (game.IsActive)
            {
                var typed = Keyboard.GetState();
                _ = SettingsFrame(typed, null, false, false, 0) || NameEditor.Frame(typed, _lastKeys, null, false, false)
                    || AddressPrompt.Frame(typed, _lastKeys, false);
                _lastKeys = typed;
            }
            return;
        }
        var state = GameState.Read();
        bool focused = game.IsActive;
        if (Trace && focused != _wasFocused) { Console.Error.WriteLine($"[input] {Clock.Elapsed.TotalSeconds:0.00}s focused {focused}"); _wasFocused = focused; }
        bool wantCapture = focused && state == Mode.World;
        if (wantCapture != _captured)
        {
            Mouse.IsRelativeMouseModeEXT = wantCapture;
            game.IsMouseVisible = !wantCapture;
            _captured = wantCapture;
            Mouse.GetState();   // discard the movement accumulated before capture
            lock (Lock) _mouseDelta = Vector2.Zero;
        }
        if (!focused)
        {
            _snapshot = new(false, 0, Vector2.Zero, 0, 0);
            _lastKeys = default;
            Presses.Clear();   // clicks elsewhere aren't the game's
            return;
        }

        var keys = Keyboard.GetState();
        var mouse = Mouse.GetState();
        int wheelSteps = (mouse.ScrollWheelValue - _lastWheel) / 120;
        if (wheelSteps != 0) _lastWheel += wheelSteps * 120;
        if (KeyScript.Active) (keys, mouse, wheelSteps) = KeyScript.Apply(keys, mouse, wheelSteps);
        CollectPresses(mouse);

        // F11 or Alt+Enter: full screen / windowed, anywhere. The Enter of Alt+Enter isn't also a menu "select".
        bool alt = keys.IsKeyDown(Keys.LeftAlt) || keys.IsKeyDown(Keys.RightAlt);
        if ((keys.IsKeyDown(Keys.F11) && !_hotkeysLast.IsKeyDown(Keys.F11)) || (alt && keys.IsKeyDown(Keys.Enter) && !_hotkeysLast.IsKeyDown(Keys.Enter)))
        {
            PortSettings.Current.Graphics.Fullscreen = !PortSettings.Current.Graphics.Fullscreen;
            PortSettings.Current.Save();
        }
        // F1: show or hide the HUD, anywhere.
        if (keys.IsKeyDown(Keys.F1) && !_hotkeysLast.IsKeyDown(Keys.F1)) Hud.Toggle();
        _hotkeysLast = keys;   // unfiltered, so a held key never looks newly pressed
        if (alt && keys.IsKeyDown(Keys.Enter)) keys = new KeyboardState([.. keys.GetPressedKeys().Where(k => k != Keys.Enter)]);
        int pointerSeq = Volatile.Read(ref _pointerSeq);
        TrackDevice(keys, mouse, wheelSteps, _frameLeft || _frameRight, pointerSeq != _deviceSeenSeq);
        _deviceSeenSeq = pointerSeq;
        if (Trace && mouse.LeftButton != _lastLeft) Console.Error.WriteLine($"[input] {Clock.Elapsed.TotalSeconds:0.00}s left {mouse.LeftButton} (captured {_captured}, mode {state})");
        TrackPointer(game, mouse);
        UpdateLink();

        // The Settings screen and name editing (Set Character) take all keyboard, mouse and controller input while open.
        if (SettingsFrame(keys, _pointer?.Value, _frameLeft, _frameRight, wheelSteps))
        {
            _clickSeen = Volatile.Read(ref _clickSeq);
            _snapshot = new(true, 0, Vector2.Zero, 0, 0);
            _lastKeys = keys; _lastLeft = mouse.LeftButton; _lastRight = mouse.RightButton;
            _lastMode = Mode.Editing;
            _held.Clear(); _held.UnionWith(keys.GetPressedKeys());
            return;
        }

        if (NameEditor.Frame(keys, _lastKeys, _pointer?.Value, _frameLeft, _frameRight))
        {
            _clickSeen = Volatile.Read(ref _clickSeq);   // the editor used this click
            _snapshot = new(true, 0, Vector2.Zero, 0, 0);
            _lastKeys = keys; _lastLeft = mouse.LeftButton; _lastRight = mouse.RightButton;
            _lastMode = Mode.Editing;
            _held.Clear(); _held.UnionWith(keys.GetPressedKeys());
            return;
        }

        if (AddressPrompt.Frame(keys, _lastKeys, _frameRight) || ChatBox.Frame(keys, _lastKeys, state == Mode.World))
        {
            _clickSeen = Volatile.Read(ref _clickSeq);
            _snapshot = new(true, 0, Vector2.Zero, 0, 0);
            _lastKeys = keys; _lastLeft = mouse.LeftButton; _lastRight = mouse.RightButton;
            _lastMode = Mode.Editing;
            _held.Clear(); _held.UnionWith(keys.GetPressedKeys());
            return;
        }

        // A key that's down when the mode changes (Esc opening the pause menu, Tab closing the inventory)
        // belongs to the old mode: ignore it until it's released, so it doesn't also act in the new one.
        if (state != _lastMode)
        {
            if (Trace) Console.Error.WriteLine($"[input] {Clock.Elapsed.TotalSeconds:0.00}s mode {_lastMode} -> {state}");
            _held.Clear();
            _held.UnionWith(keys.GetPressedKeys());
            _lastMode = state;
        }
        _held.RemoveWhere(k => !keys.IsKeyDown(k));
        if (_held.Count > 0) keys = new KeyboardState([.. keys.GetPressedKeys().Where(k => !_held.Contains(k))]);
        bool Pressed(Keys k) => keys.IsKeyDown(k) && !_lastKeys.IsKeyDown(k);

        Buttons buttons = 0;
        Vector2 left = Vector2.Zero, rightStick = Vector2.Zero;
        float lt = 0, rt = 0;
        var controls = PortSettings.Current.Controls;

        switch (state)
        {
            case Mode.Title:   // "Press Start": any key or mouse button
                // One Start per press, and none again for a few seconds: the title takes a moment to leave,
                // and a second Start would land on the main menu (where it starts Local Survival).
                if ((keys.GetPressedKeys().Any(k => !_lastKeys.IsKeyDown(k) && !NotStart.Contains(k)) || Clicked(mouse)) && Clock.Elapsed.TotalSeconds - _titleStart > 5)
                {
                    _titleStart = Clock.Elapsed.TotalSeconds;
                    Pulse(Buttons.Start);
                }
                break;

            case Mode.World:
                foreach (var (key, button) in WorldKeys) if (keys.IsKeyDown(key)) buttons |= button;
                bool driving = Vehicles.Driving;
                if (driving)
                {
                    // The game drives with the triggers (RT accelerate, LT brake then reverse) and steers with the left
                    // stick; on a keyboard that's W / S and A / D.
                    if (keys.IsKeyDown(Keys.W)) rt = 1;
                    if (keys.IsKeyDown(Keys.S)) lt = 1;
                }
                else
                {
                    if (keys.IsKeyDown(Keys.W)) left.Y += 1;
                    if (keys.IsKeyDown(Keys.S)) left.Y -= 1;
                }
                if (keys.IsKeyDown(Keys.A)) left.X -= 1;
                if (keys.IsKeyDown(Keys.D)) left.X += 1;
                if (left.LengthSquared() > 1) left.Normalize();
                if (Pressed(Keys.Escape)) Pulse(Pause);
                WorldE(keys, Pressed);
                if (mouse.LeftButton == ButtonState.Pressed) rt = 1;
                if (mouse.RightButton == ButtonState.Pressed) lt = 1;
                if (mouse.MiddleButton == ButtonState.Pressed) buttons |= RightStickClick;

                bool shift = keys.IsKeyDown(Keys.LeftShift) || keys.IsKeyDown(Keys.RightShift);
                if (controls.ToggleSprint) { if (Pressed(Keys.LeftShift) || Pressed(Keys.RightShift)) Pulse(SprintToggle); }
                else _sprintHeld = shift;

                // Scroll: while aiming down a scope it zooms (as the D-pad does), otherwise it changes weapon.
                for (int i = 0; i < Math.Abs(wheelSteps); i++)
                {
                    bool up = wheelSteps > 0;
                    if (lt > 0) Pulse(up ? ZoomIn : ZoomOut);
                    else if (up) RequestWeapon(-1);
                    else Pulse(NextWeapon);
                }
                for (int n = 1; n <= 9; n++)
                    if (Pressed(Keys.D0 + n) || Pressed(Keys.NumPad0 + n)) RequestWeapon(n);

                if (_captured && driving)
                    rightStick = Vector2.Clamp(new Vector2(-mouse.X, -mouse.Y) * 0.05f, -Vector2.One, Vector2.One);   // the chase camera (its yaw turns opposite to the stick's X)
                else if (_captured)
                    lock (Lock) _mouseDelta += new Vector2(mouse.X, mouse.Y);
                Vehicles.SyncLights();
                break;

            case Mode.Vehicle:   // the vehicle menu: E enter, C refuel, Q repair tire, Esc close
                if (keys.IsKeyDown(Keys.W)) left.Y += 1;
                if (keys.IsKeyDown(Keys.S)) left.Y -= 1;
                if (keys.IsKeyDown(Keys.A)) left.X -= 1;
                if (keys.IsKeyDown(Keys.D)) left.X += 1;
                if (Pressed(Keys.E) || Pressed(Keys.Enter)) Pulse(Buttons.X);
                if (Pressed(Keys.C)) Pulse(Buttons.B);
                if (Pressed(Keys.Q)) Pulse(Buttons.Y);
                if (Pressed(Keys.Escape) || Pressed(Keys.Z)) Pulse(ZoomIn);
                break;

            case Mode.Inventory:
                foreach (var (key, button) in MenuKeys) if (keys.IsKeyDown(key)) buttons |= button;
                if (keys.IsKeyDown(Keys.Tab) || keys.IsKeyDown(Keys.E) || keys.IsKeyDown(Keys.Escape)) buttons |= Inventory;
                break;

            case Mode.Menu:
                foreach (var (key, button) in MenuKeys) if (keys.IsKeyDown(key)) buttons |= button;
                if (keys.IsKeyDown(Keys.Escape)) buttons |= Buttons.B;
                if (wheelSteps != 0) AddMenuWheel(wheelSteps);
                break;
        }
        if (state != Mode.World) _sprintHeld = false;

        buttons |= ActivePulses();
        _lastKeys = keys;
        _lastLeft = mouse.LeftButton;
        _lastRight = mouse.RightButton;
        _snapshot = new(true, buttons, left, lt, rt, rightStick);
    }

    /// <summary>Developer aid for testing without a real keyboard, like APOCZ_INPUT for the controller:
    /// APOCZ_KEYS="10:Enter,20-24:W,22-23:MouseX=15,25:LMB,26:Wheel=-1" holds a key or mouse button for
    /// 0.25 s (or from start to end), moves the mouse by n counts per frame, or scrolls n notches once.
    /// "30-40:PointerX=640,30-40:PointerY=500" holds the menu pointer at a back-buffer position.</summary>
    static class KeyScript
    {
        sealed record Entry(double At, double Until, string What, int Amount) { public bool Fired; }
        static readonly List<Entry>? Entries = Parse(Environment.GetEnvironmentVariable("APOCZ_KEYS"));
        static readonly System.Diagnostics.Stopwatch Since = new();
        public static bool Active => Entries != null;
        /// <summary>Scripted pointer in back-buffer pixels (PointerX=n / PointerY=n hold it there).</summary>
        public static Vector2? Pointer;

        public static (KeyboardState, MouseState, int) Apply(KeyboardState keys, MouseState mouse, int wheel)
        {
            if (!Since.IsRunning) Since.Start();
            double t = Since.Elapsed.TotalSeconds;
            var down = new List<Keys>(keys.GetPressedKeys());
            int dx = mouse.X, dy = mouse.Y;
            var lmb = mouse.LeftButton; var rmb = mouse.RightButton;
            Vector2? pointer = null;
            foreach (var e in Entries!)
            {
                if (t < e.At || t >= e.Until) continue;
                switch (e.What)
                {
                    case "MouseX": dx += e.Amount; break;
                    case "MouseY": dy += e.Amount; break;
                    case "LMB": lmb = ButtonState.Pressed; if (Trace) Console.Error.WriteLine($"[input] script LMB at {t:0.00}"); break;
                    case "RMB": rmb = ButtonState.Pressed; break;
                    case "Wheel": if (!e.Fired) { wheel += e.Amount; e.Fired = true; } break;
                    case "PointerX": pointer = new Vector2(e.Amount, pointer?.Y ?? 0); break;
                    case "PointerY": pointer = new Vector2(pointer?.X ?? 0, e.Amount); break;
                    default: down.Add(Enum.Parse<Keys>(e.What)); break;
                }
            }
            Pointer = pointer;
            return (new KeyboardState([.. down]), new MouseState(dx, dy, mouse.ScrollWheelValue, lmb, mouse.MiddleButton, rmb, mouse.XButton1, mouse.XButton2), wheel);
        }

        static List<Entry>? Parse(string? spec)
        {
            if (string.IsNullOrWhiteSpace(spec)) return null;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            return spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(entry =>
            {
                var (when, what) = (entry[..entry.IndexOf(':')], entry[(entry.IndexOf(':') + 1)..]);
                var times = when.Split('-');
                double at = double.Parse(times[0], inv), until = times.Length > 1 ? double.Parse(times[1], inv) : at + 0.25;
                var parts = what.Split('=');
                return new Entry(at, until, parts[0], parts.Length > 1 ? int.Parse(parts[1], inv) : 0);
            }).ToList();
        }
    }

    static ButtonState _lastLeft = ButtonState.Released, _lastRight = ButtonState.Released;

    static bool Clicked(MouseState m) => _frameLeft || _frameRight;

    /// <summary>Presses a button briefly (any thread; mouse hooks call this from the game's threads).</summary>
    static void Pulse(Buttons b, double delay = 0)
    {
        if (Trace) Console.Error.WriteLine($"[input] {Clock.Elapsed.TotalSeconds:0.00}s pulse {b}{(delay > 0 ? $" in {delay:0.00}s" : "")}");
        lock (PulseLock)
        {
            double now = Clock.Elapsed.TotalSeconds + delay;
            double last = _pulses.Where(p => p.Button == b).Select(p => p.At).DefaultIfEmpty(double.MinValue).Max();
            _pulses.Add((b, Math.Max(now, last + PulseOn + PulseGap)));
        }
    }

    static Buttons ActivePulses()
    {
        lock (PulseLock)
        {
            double now = Clock.Elapsed.TotalSeconds;
            _pulses.RemoveAll(p => p.At + PulseOn < now);
            Buttons b = 0;
            foreach (var p in _pulses) if (now >= p.At) b |= p.Button;
            return b;
        }
    }

    static void RequestWeapon(int slot) { lock (Lock) _weaponRequest = slot; }

    /// <summary>Called by the game (relinker hook) right after PlayerBase.UpdateInput, on the thread that
    /// updates players. Adds mouse look to this step's turn and applies sprint and weapon requests.</summary>
    public static void AfterPlayerInput(object player, ref float yaw, ref float pitch)
    {
        if (!Enabled || !GameState.IsLocalPlayer(player)) return;
        Vector2 delta;
        int weapon;
        lock (Lock)
        {
            delta = _mouseDelta;
            weapon = _weaponRequest;
            _mouseDelta = Vector2.Zero;
            _weaponRequest = 0;
        }
        var p = new Player(player);
        if (p.OverrideInput) return;

        var controls = PortSettings.Current.Controls;
        if (delta != Vector2.Zero)
        {
            // Degrees per mouse count, scaled like the game scales the stick when aiming / scoped.
            var (yawScale, pitchScale) = p.AimScale;
            yaw += delta.X * controls.MouseSensitivity * yawScale;
            pitch += -delta.Y * controls.MouseSensitivity * pitchScale * (controls.InvertMouseY ? -1 : 1);
        }
        if (_sprintHeld && !controls.ToggleSprint) p.RunToggled = true;
        if (weapon != 0) p.SelectWeapon(weapon);
    }

    enum Mode { Title, Menu, World, Inventory, Editing, Vehicle }

    /// <summary>The game's state, read through reflection (this assembly can't reference the game). The members
    /// are looked up once and read through compiled delegates: Read runs every frame and IsLocalPlayer every
    /// simulation step, and reflection's Invoke/GetValue box every result.</summary>
    static class GameState
    {
        const BindingFlags S = BindingFlags.Public | BindingFlags.Static;
        static Assembly? _engine;
        static Func<bool>? _hasController, _isPaused, _inventoryOpen, _vehicleMenu, _inMenuMode;
        static Func<int>? _controllingIndex;
        static Func<Array?>? _players;
        static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Type, string Field), FieldInfo?> StaticFields = new();

        static bool Init()
        {
            if (_engine != null) return true;
            var engine = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "EGEngine");
            if (engine == null) return false;
            var level = engine.GetType("EGEngine.LevelBaseMenu")!;
            var gameMode = level.GetField("gameMode", S)!;
            var controlling = engine.GetType("EGEngine.EndGameEngine")!.GetField("controllingPlayer", S)!;   // PlayerIndex?
            var control = Expression.Field(null, controlling);
            _hasController = Expression.Lambda<Func<bool>>(Expression.Property(control, "HasValue")).Compile();
            _controllingIndex = Expression.Lambda<Func<int>>(Expression.Condition(Expression.Property(control, "HasValue"),
                Expression.Convert(Expression.Property(control, "Value"), typeof(int)), Expression.Constant(0))).Compile();
            _inMenuMode = Expression.Lambda<Func<bool>>(Expression.Equal(Expression.Field(null, gameMode),
                Expression.Constant(Enum.Parse(gameMode.FieldType, "Menu"), gameMode.FieldType))).Compile();
            _players = Expression.Lambda<Func<Array?>>(Expression.Convert(Expression.Field(null, level.GetField("Players", S)!), typeof(Array))).Compile();
            _isPaused = level.GetMethod("IsPaused", S, Type.EmptyTypes)!.CreateDelegate<Func<bool>>();
            _inventoryOpen = Expression.Lambda<Func<bool>>(Expression.Field(null, engine.GetType("EGEngine.InventoryCls")!.GetField("InventoryOpen", S)!)).Compile();
            _vehicleMenu = engine.GetType("EGEngine.AIBase")!.GetMethod("IsVehicleMenuOpen", S, Type.EmptyTypes)!.CreateDelegate<Func<bool>>();
            _engine = engine;
            return true;
        }

        public static Mode Read()
        {
            if (!Init()) return Mode.Title;
            if (!_hasController!()) return Mode.Title;
            if (_inMenuMode!()) return Mode.Menu;
            try
            {
                if (_isPaused!()) return Mode.Menu;
                if (_inventoryOpen!()) return Mode.Inventory;
                if (_vehicleMenu!()) return Mode.Vehicle;
            }
            catch (Exception) { return Mode.Menu; }   // read mid-change on another thread
            return Mode.World;
        }

        public static bool IsLocalPlayer(object player)
        {
            if (!Init()) return false;
            var players = _players!();
            int index = _controllingIndex!();
            return players != null && index < players.Length && players.GetValue(index) == player;
        }

        /// <summary>A static field of the game's (the lookup is cached; hooks call this every simulation step).</summary>
        public static object? Static(string type, string field) =>
            !Init() ? null : StaticFields.GetOrAdd((type, field), k => _engine!.GetType(k.Type)?.GetField(k.Field, S))?.GetValue(null);
        public static Type? EngineType(string name) => Init() ? _engine!.GetType(name) : null;
    }

    /// <summary>The members of the game's PlayerBase that the hook uses.</summary>
    readonly struct Player(object p)
    {
        const BindingFlags I = BindingFlags.Public | BindingFlags.Instance;
        static readonly System.Collections.Concurrent.ConcurrentDictionary<(Type, string), Func<object, object?>> Getters = new();
        static object? Get(object o, string name) => Getters.GetOrAdd((o.GetType(), name), static k =>
        {
            var (type, member) = k;
            if (type.GetField(member, I) is { } f) return f.GetValue;
            if (type.GetProperty(member, I) is { } p) return p.GetValue;
            return static _ => null;
        })(o);


        public bool OverrideInput => (bool)Get(p, "OverrideInput")!;
        public bool RunToggled { set => p.GetType().GetField("RunToggled", I)!.SetValue(p, value); }

        /// <summary>(yaw, pitch) multipliers. The game turns slower while aiming and with each scope level
        /// (relative to 6.5 degrees per step at full stick); match it. The third person camera turns at half
        /// the yaw it's given, so that's doubled to keep the mouse's feel the same.</summary>
        public (float Yaw, float Pitch) AimScale
        {
            get
            {
                bool third = (bool)Get(p, "ThirdPersonCamera")!;
                float aim = 1f;
                if ((bool)Get(p, "Sighted")!)
                    aim = third ? 4f / 6.5f : Convert.ToInt32(Get(Get(p, "fpsWeapon")!, "ScopeMagnificationLevel")) switch
                    { 0 => 2f, 1 => 1.5f, 2 => 0.5f, _ => 0.25f } / 6.5f;
                return (third ? aim * 2f : aim, aim);
            }
        }

        /// <summary>slot 1-9: the n-th weapon in the player's weapon slots; -1: the previous weapon, the way the
        /// controller's Y button cycles forward (through empty hands after the last).</summary>
        public void SelectWeapon(int slot)
        {
            var inventory = GameState.Static("EGEngine.AIBase", "PlayerInventory");
            if (inventory == null) return;
            var storage = ((Array)Get(inventory, "InventoryArray")!).GetValue(1)!;
            var items = ((System.Collections.IList)Get(storage, "list")!).Cast<object>()
                .Where(i => Convert.ToInt32(Get(i, "desc")) != 0).ToList();
            var weapons = Get(p, "fpsWeapon")!;
            var current = Get(Get(weapons, "CurrentWeapon")!, "WepType")!;
            var getType = GameState.EngineType("EGEngine.WeaponsCls")!.GetMethod("GetWeaponType", BindingFlags.Public | BindingFlags.Static)!;
            object TypeOf(object item) => getType.Invoke(null, [Convert.ToInt32(Get(item, "ItemType"))])!;
            int at = items.FindIndex(i => TypeOf(i).Equals(current));

            object? target;
            if (slot > 0) target = slot <= items.Count && slot - 1 != at ? items[slot - 1] : null;
            else if (at < 0) target = items.LastOrDefault();
            else if (at == 0) { SetEmptyHands(weapons); return; }
            else target = items[at - 1];
            if (target == null) return;
            inventory.GetType().GetMethod("UseItem", I)!.Invoke(inventory, [target, p]);
        }

        static void SetEmptyHands(object weapons)
        {
            var set = weapons.GetType().GetMethod("SetWeapon", I)!;
            set.Invoke(weapons, [Enum.Parse(set.GetParameters()[0].ParameterType, "EmptyHands")]);
        }
    }
}
