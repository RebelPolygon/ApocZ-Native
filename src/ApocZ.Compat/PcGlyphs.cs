using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace ApocZ.Compat;

/// <summary>
/// Button prompts for keyboard and mouse. Every prompt the game draws (HUD hints, menus, the inventory, vehicles)
/// uses the button textures in EGEngine.Menu's static fields (aButton, bButton, dPad, ...), either through
/// Menu.DrawButton or directly. While the keyboard and mouse are in use those fields hold keycap (or mouse) glyphs
/// for the key that does that action here; touching the controller puts the Xbox buttons back. The key depends on
/// where you are (A is Space when walking, Enter in a menu), so the glyphs follow the input mode.
/// </summary>
public static partial class PcInput
{
    // ---- Which device is in use -----------------------------------------------------------------

    static bool _usingKeyboard = true;
    static GamePadState _glyphLastPad;

    /// <summary>Main thread, each frame: the last device touched decides which prompts are shown.</summary>
    static void TrackDevice(KeyboardState keys, MouseState mouse, int wheel, bool clicked, bool pointerMoved)
    {
        var pad = GamePad.GetState(PlayerIndex.One);
        bool padUsed = pad.IsConnected && (ButtonsOf(pad) != ButtonsOf(_glyphLastPad) ||
            pad.ThumbSticks.Left.Length() > 0.4f || pad.ThumbSticks.Right.Length() > 0.4f || pad.Triggers.Left > 0.3f || pad.Triggers.Right > 0.3f);
        _glyphLastPad = pad;
        bool keyboardUsed = keys.GetPressedKeys().Length > 0 || clicked || wheel != 0 || pointerMoved
            || mouse.LeftButton == ButtonState.Pressed || mouse.RightButton == ButtonState.Pressed || (_captured && (mouse.X != 0 || mouse.Y != 0));
        if (padUsed) _usingKeyboard = false;
        else if (keyboardUsed) _usingKeyboard = true;
    }

    // ---- What each button means here, per mode --------------------------------------------------

    enum GlyphSet { Xbox, World, Driving, Passenger, VehicleMenu, Menu, Inventory }

    static readonly string[] ButtonFields =
    [
        "aButton", "bButton", "xButton", "yButton", "dpUp", "dpDown", "dpLeft", "dpRight", "dPad",
        "startButton", "backButton", "leftStick", "rightStick", "leftTrigger", "rightTrigger", "leftShoulder", "rightShoulder",
    ];

    /// <summary>Key labels for each set, in <see cref="ButtonFields"/> order. "LMB"/"RMB"/"MMB" draw a mouse.</summary>
    static readonly Dictionary<GlyphSet, string[]> Labels = new()
    {
        [GlyphSet.World] = ["Space", "C", "R", "Q", "E", "F5", "T", "F", "F", "Esc", "Tab", "Shift", "V", "RMB", "LMB", "X", "G"],
        [GlyphSet.Driving] = ["Space", "C", "E", "Q", "E", "F5", "T", "F", "F", "Esc", "Tab", "A D", "Mouse", "S", "W", "X", "G"],
        [GlyphSet.Passenger] = ["Space", "C", "E", "Q", "E", "F5", "T", "F", "F", "Esc", "Tab", "Shift", "V", "RMB", "LMB", "X", "G"],
        [GlyphSet.VehicleMenu] = ["Enter", "C", "E", "Q", "Esc", "F5", "T", "F", "F", "Esc", "Tab", "Shift", "V", "RMB", "LMB", "X", "G"],
        [GlyphSet.Menu] = ["Enter", "Esc", "X", "Y", "Up", "Down", "<", ">", "Arrows", "Esc", "Tab", "Shift", "V", "RMB", "LMB", "PgUp", "PgDn"],
        [GlyphSet.Inventory] = ["RMB", "Tab", "LMB", "Y", "Up", "Down", "<", ">", "Arrows", "Esc", "Tab", "Shift", "V", "RMB", "LMB", "PgUp", "PgDn"],
    };

    static GlyphSet CurrentGlyphSet(Mode mode)
    {
        if (!_usingKeyboard) return GlyphSet.Xbox;
        return mode switch
        {
            Mode.Inventory => GlyphSet.Inventory,
            Mode.Vehicle => GlyphSet.VehicleMenu,
            Mode.World => Vehicles.Driving ? GlyphSet.Driving : Vehicles.Attached ? GlyphSet.Passenger : GlyphSet.World,
            _ => GlyphSet.Menu,
        };
    }

    // ---- Swapping the game's textures -----------------------------------------------------------

    static Texture2D?[]? _xboxButtons;
    static readonly Dictionary<string, Texture2D> _glyphs = [];
    static GlyphSet _shownSet = GlyphSet.Xbox;

    /// <summary>Main thread, in EndDraw (between frames, so a frame never mixes sets).</summary>
    public static void UpdateGlyphs(Game game)
    {
        if (!Enabled) return;
        var menu = GameState.EngineType("EGEngine.Menu");
        if (menu?.GetField("aButton", Stat)?.GetValue(null) is not Texture2D) return;   // not loaded yet
        _xboxButtons ??= ButtonFields.Select(f => menu.GetField(f, Stat)?.GetValue(null) as Texture2D).ToArray();
        var want = CurrentGlyphSet(_lastMode == Mode.Editing ? Mode.Menu : _lastMode);
        if (want == _shownSet) return;
        if (menu.GetField("defaultFont", Stat)?.GetValue(null) is not SpriteFont font) return;
        for (int i = 0; i < ButtonFields.Length; i++)
        {
            var field = menu.GetField(ButtonFields[i], Stat);
            if (field == null) continue;
            field.SetValue(null, want == GlyphSet.Xbox ? _xboxButtons[i] : Glyph(game.GraphicsDevice, font, Labels[want][i]) ?? _xboxButtons[i]);
        }
        _shownSet = want;
    }

    // ---- Drawing a glyph (once per label) -------------------------------------------------------

    const int GlyphSize = 128;

    static Texture2D? Glyph(GraphicsDevice device, SpriteFont font, string label)
    {
        if (_glyphs.TryGetValue(label, out var cached)) return cached;
        try
        {
            bool mouse = label is "LMB" or "RMB" or "MMB" or "Mouse";
            var background = new Texture2D(device, GlyphSize, GlyphSize);
            background.SetData(mouse ? MousePixels(label) : KeycapPixels());
            if (mouse) { _glyphs[label] = background; return background; }

            // The label in the game's own font, rendered onto the keycap.
            var target = new RenderTarget2D(device, GlyphSize, GlyphSize, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
            var previous = device.GetRenderTargets();
            var viewport = device.Viewport;
            device.SetRenderTarget(target);
            device.Clear(Color.Transparent);
            using (var batch = new SpriteBatch(device))
            {
                batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend);
                batch.Draw(background, Vector2.Zero, Color.White);
                var size = font.MeasureString(label);
                float scale = Math.Min(3.2f, Math.Min((GlyphSize - 34) / size.X, (GlyphSize - 44) / size.Y));
                var at = new Vector2(GlyphSize / 2f, GlyphSize / 2f + 2) - size * scale / 2;
                batch.DrawString(font, label, at + new Vector2(3, 3), new Color(0, 0, 0, 160), 0, Vector2.Zero, scale, SpriteEffects.None, 0);
                batch.DrawString(font, label, at, new Color(225, 225, 225), 0, Vector2.Zero, scale, SpriteEffects.None, 0);
                batch.End();
            }
            device.SetRenderTargets(previous);
            device.Viewport = viewport;
            background.Dispose();
            _glyphs[label] = target;
            return target;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[apocz] could not make the '{label}' key prompt: {e.Message}");
            return null;
        }
    }

    /// <summary>A worn, dark keycap: rounded square, top-lit bevel, light rim, transparent corners.</summary>
    static Color[] KeycapPixels()
    {
        var px = new Color[GlyphSize * GlyphSize];
        const float inset = 8, radius = 22, rim = 5;
        for (int y = 0; y < GlyphSize; y++)
            for (int x = 0; x < GlyphSize; x++)
            {
                float d = RoundedRectDistance(x + 0.5f, y + 0.5f, inset, inset, GlyphSize - inset, GlyphSize - inset, radius);
                if (d > 1) continue;
                float alpha = Math.Clamp(1 - d, 0, 1);
                float t = y / (float)GlyphSize;
                Color c = d > -rim
                    ? Color.Lerp(new Color(205, 205, 205), new Color(120, 120, 120), t)              // rim
                    : Color.Lerp(new Color(64, 64, 64), new Color(22, 22, 22), t);                   // face
                if (d <= -rim && d > -rim - 3) c = Color.Lerp(c, Color.Black, 0.5f);                // inner shadow
                px[y * GlyphSize + x] = c * alpha;
            }
        return px;
    }

    /// <summary>A mouse: rounded body, split buttons, the pressed one lit.</summary>
    static Color[] MousePixels(string which)
    {
        var px = new Color[GlyphSize * GlyphSize];
        float left = 30, right = 98, top = 10, bottom = 118, radius = 32, split = 52, mid = 64;
        for (int y = 0; y < GlyphSize; y++)
            for (int x = 0; x < GlyphSize; x++)
            {
                float fx = x + 0.5f, fy = y + 0.5f;
                float d = RoundedRectDistance(fx, fy, left, top, right, bottom, radius);
                if (d > 1) continue;
                float alpha = Math.Clamp(1 - d, 0, 1);
                Color c = d > -5 ? new Color(200, 200, 200) : new Color(30, 30, 30);
                bool inButtons = fy < split && d <= -5;
                bool lit = inButtons && ((which == "LMB" && fx < mid - 2) || (which == "RMB" && fx > mid + 2) || (which == "MMB" && Math.Abs(fx - mid) < 7 && fy > 22 && fy < split - 6));
                if (lit) c = new Color(200, 40, 40);                                                   // the game's red
                if (d <= -5 && (Math.Abs(fy - split) < 2 || (fy < split && Math.Abs(fx - mid) < 2))) c = new Color(200, 200, 200);
                px[y * GlyphSize + x] = c * alpha;
            }
        return px;
    }

    static float RoundedRectDistance(float x, float y, float x0, float y0, float x1, float y1, float r)
    {
        float cx = Math.Clamp(x, x0 + r, x1 - r), cy = Math.Clamp(y, y0 + r, y1 - r);
        return MathF.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) - r;
    }

    // ---- Vehicles: E to get in and out ----------------------------------------------------------

    /// <summary>The vehicle state E needs, read through reflection on the main thread.</summary>
    static class Vehicles
    {
        const BindingFlags I = BindingFlags.Public | BindingFlags.Instance, S = BindingFlags.Public | BindingFlags.Static;

        /// <summary>The local player is in a vehicle (driver or passenger).</summary>
        public static bool Attached =>
            LocalPlayer() is { } p && p.GetType().GetField("IsAttached0", I)?.GetValue(p) is true;

        /// <summary>The local player is driving (seat 0).</summary>
        public static bool Driving =>
            Attached && LocalPlayer() is { } p && p.GetType().GetField("vehicleSeat", I)?.GetValue(p) is 0;

        static object? _car;
        static bool _wasAttached;

        /// <summary>Main thread, World mode, each frame. Getting into the driver's seat switches the headlights to
        /// match your flashlight; getting out leaves your flashlight matching the headlights (if you have one).</summary>
        public static void SyncLights()
        {
            try
            {
                bool attached = Attached;
                if (attached == _wasAttached) return;
                _wasAttached = attached;
                var player = LocalPlayer();
                if (player == null) return;
                var flashlight = player.GetType().GetField("FlashLightOn", I);
                if (attached)
                {
                    _car = CarOf(player);
                    if (_car != null && Driving) _car.GetType().GetField("HeadLightOn", I)?.SetValue(_car, flashlight?.GetValue(player) is true);
                }
                else if (_car != null)
                {
                    bool lights = _car.GetType().GetField("HeadLightOn", I)?.GetValue(_car) is true;
                    var inventory = GameState.Static("EGEngine.AIBase", "PlayerInventory");
                    var have = inventory?.GetType().GetMethod("HaveItem", I, [typeof(ushort), typeof(ushort)]);
                    bool hasFlashlight = have?.Invoke(inventory, [(ushort)1024, (ushort)7]) is true;
                    flashlight?.SetValue(player, lights && hasFlashlight);
                    GameState.EngineType("EGEngine.PlayerBase")?.GetField("NetworkUpdateFrameCount", S)?.SetValue(null, -1);
                    _car = null;
                }
            }
            catch (Exception e) { Console.Error.WriteLine($"[apocz] headlight sync: {e.Message}"); }
        }

        static object? CarOf(object player) =>
            (GameState.Static("EGEngine.AIBase", "AllVehicles") as Array)?.Cast<object?>().FirstOrDefault(v =>
                v?.GetType().GetField("AttachedPlayer", I)?.GetValue(v) is Array seats && seats.Cast<object?>().Contains(player));

        /// <summary>A vehicle is close enough to get in (its "vehicle menu" prompt is showing).</summary>
        public static bool InReach =>
            GameState.Static("EGEngine.AIBase", "AllVehicles") is Array all &&
            all.Cast<object?>().Any(v => v != null && v.GetType().GetField("DisplayCanAttachText", I)?.GetValue(v) is true);

        static object? LocalPlayer()
        {
            var players = GameState.Static("EGEngine.LevelBaseMenu", "Players") as Array;
            int index = GameState.Static("EGEngine.EndGameEngine", "controllingPlayer") is PlayerIndex i ? (int)i : 0;
            return players?.GetValue(index);
        }
    }

    /// <summary>World mode, keyboard E: in a vehicle, get out; next to one, open its vehicle menu (then E again gets
    /// in, C refuels, Q repairs a tire, Esc closes); otherwise open the inventory.</summary>
    static void WorldE(KeyboardState keys, Func<Keys, bool> pressed)
    {
        if (!pressed(Keys.E)) return;
        if (Vehicles.Attached) Pulse(Buttons.X);
        else if (Vehicles.InReach) Pulse(ZoomIn);   // D-pad Up: the vehicle menu
        else Pulse(Inventory);
    }
}
