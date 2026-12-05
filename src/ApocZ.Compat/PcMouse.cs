using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

namespace ApocZ.Compat;

/// <summary>
/// Mouse in menus. Hovering moves the game's own selection to what's under the pointer; clicking presses
/// the controller button for that action, so the game's own code does the rest (sounds, rules, saving).
///
/// The relinker calls MenuMouse at the start of Menu.HandleInput (every list menu: main menu, pause menu,
/// their sub-menus) and InventoryMouse at the start of InventoryCls.Update. Both run on the game's threads
/// and read the pointer that Frame records on the main thread.
/// </summary>
public static partial class PcInput
{
    /// <summary>Pointer in back-buffer pixels (1280x720), or null when outside the picture or captured.</summary>
    static volatile Box<Vector2>? _pointer;
    static int _pointerSeq, _hoverSeen;          // _pointerSeq changes when the pointer moves
    static int _clickSeq, _clickSeen;            // _clickSeq changes on each left/right click
    static volatile bool _clickRight, _leftHeld;
    static double _clickTime;
    const double ClickExpiry = 1.0;   // a click no screen handled by then (a custom screen, or a long hitch) is dropped
    static readonly object PulseLock = new();

    sealed record Box<T>(T Value);

    /// <summary>Main thread: where the pointer is over the scaled, letterboxed frame.</summary>
    static void TrackPointer(Game game, MouseState mouse)
    {
        if (_captured || !game.IsActive) { _pointer = null; return; }
        SDL3.SDL.SDL_GetMouseState(out float x, out float y);    // window coordinates (points)
        if (ToBackBuffer(game, x, y) is not { } p) return;
        if (KeyScript.Pointer is { } scripted) p = scripted;
        if (_pointer is not { } old || old.Value != p) Interlocked.Increment(ref _pointerSeq);
        _pointer = new(p);
        _leftHeld = mouse.LeftButton == ButtonState.Pressed;
        if (_frameLeft || _frameRight)
        {
            // Where the button went down, which matters when the mouse is moving fast.
            var at = KeyScript.Pointer ?? (_frameClickAt is { } w ? ToBackBuffer(game, w.X, w.Y) : null) ?? p;
            if (Trace) Console.Error.WriteLine($"[input] click at {at} (right: {_frameRight && !_frameLeft})");
            _clickPos = at;
            _clickRight = _frameRight && !_frameLeft;
            Volatile.Write(ref _clickTime, Clock.Elapsed.TotalSeconds);
            Interlocked.Increment(ref _clickSeq);
        }
    }

    /// <summary>Window coordinates (points) to the 1280x720 back buffer, through the scaled, letterboxed present.</summary>
    static Vector2? ToBackBuffer(Game game, float x, float y)
    {
        var pp = game.GraphicsDevice.PresentationParameters;
        var cb = game.Window.ClientBounds;
        float scale = Math.Min((float)cb.Width / pp.BackBufferWidth, (float)cb.Height / pp.BackBufferHeight);
        if (scale <= 0) return null;
        // Back-buffer pixels, then the game's 1280x720 layout inside it (VirtualScreen).
        return VirtualScreen.ToLogical(new Vector2((x - (cb.Width - pp.BackBufferWidth * scale) / 2) / scale,
                                                   (y - (cb.Height - pp.BackBufferHeight * scale) / 2) / scale));
    }

    // ---- Button presses as events ---------------------------------------------------------------
    // FNA only offers the mouse's current state, polled once a frame, so a quick click that starts and ends
    // between two frames (a hitch, a low frame rate) would be lost. An SDL event watch sees every press.

    static readonly System.Collections.Concurrent.ConcurrentQueue<(byte Button, float X, float Y)> Presses = new();
    static SDL3.SDL.SDL_EventFilter? _watch;   // kept referenced: SDL holds a pointer to it
    static bool _frameLeft, _frameRight;
    static Vector2? _frameClickAt;
    static Vector2 _clickPos;

    static unsafe void WatchPresses()
    {
        if (_watch != null) return;
        _watch = (_, e) =>
        {
            if (e->type == (uint)SDL3.SDL.SDL_EventType.SDL_EVENT_MOUSE_BUTTON_DOWN)
                Presses.Enqueue((e->button.button, e->button.x, e->button.y));
            return true;
        };
        SDL3.SDL.SDL_AddEventWatch(_watch, IntPtr.Zero);
    }

    /// <summary>Main thread, once a frame: this frame's left/right presses (events, plus scripted state changes).</summary>
    static void CollectPresses(MouseState mouse)
    {
        WatchPresses();
        _frameLeft = _frameRight = false;
        _frameClickAt = null;
        while (Presses.TryDequeue(out var press))
        {
            if (press.Button == 1) _frameLeft = true;
            else if (press.Button == 3) _frameRight = true;
            else continue;
            _frameClickAt = new Vector2(press.X, press.Y);
        }
        if (KeyScript.Active)
        {
            _frameLeft |= mouse.LeftButton == ButtonState.Pressed && _lastLeft == ButtonState.Released;
            _frameRight |= mouse.RightButton == ButtonState.Pressed && _lastRight == ButtonState.Released;
        }
    }

    /// <summary>A hover to act on: the pointer, if it moved since the last hover was handled.</summary>
    static bool TakeHover(out Vector2 p) => PeekHover(out p, consume: true);

    /// <summary>Looks at the pending hover without handling it (consume: false), so a screen underneath
    /// the visible one (the main menu stays active behind Set Character) leaves it for the screen it's on.</summary>
    static bool PeekHover(out Vector2 p, bool consume)
    {
        p = default;
        if (_settingsOpen) return false;   // the Settings screen has the pointer
        int seq = Volatile.Read(ref _pointerSeq);
        if (seq == _hoverSeen || _pointer is not { } box) return false;
        if (consume) _hoverSeen = seq;
        p = box.Value;
        return true;
    }

    static void ConsumeHover() => _hoverSeen = Volatile.Read(ref _pointerSeq);

    /// <summary>A click to act on, if one happened since the last was handled.</summary>
    static bool TakeClick(out Vector2 p, out bool right) => PeekClick(out p, out right, consume: true);

    static bool PeekClick(out Vector2 p, out bool right, bool consume)
    {
        p = default; right = _clickRight;
        if (_settingsOpen) return false;
        int seq = Volatile.Read(ref _clickSeq);
        if (seq == _clickSeen) return false;
        if (Clock.Elapsed.TotalSeconds - Volatile.Read(ref _clickTime) >= ClickExpiry) { _clickSeen = seq; return false; }
        if (consume) _clickSeen = seq;
        p = _clickPos;
        return true;
    }

    static void ConsumeClick() => _clickSeen = Volatile.Read(ref _clickSeq);

    static int _menuWheel;
    static double _menuWheelTime;

    /// <summary>Main thread: scroll wheel notches while in a menu, for the menu hooks to use.</summary>
    static void AddMenuWheel(int steps)
    {
        lock (PulseLock) { _menuWheel += steps; _menuWheelTime = Clock.Elapsed.TotalSeconds; }
    }

    static int TakeWheel()
    {
        lock (PulseLock)
        {
            int steps = Clock.Elapsed.TotalSeconds - _menuWheelTime < ClickExpiry ? _menuWheel : 0;
            _menuWheel = 0;
            return steps;
        }
    }

    // ---- List menus -----------------------------------------------------------------------------

    const BindingFlags Inst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    const BindingFlags Stat = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    /// <summary>Start of XBoxLiveMenu.Update. The Multiplayer menu handles its own input (not through HandleInput):
    /// "Create Session" and "Exit" on the left, the session list on the right (Host / Players / Ping, 28 units a row
    /// below the header). Hovering picks an entry or a session, clicking chooses it, the wheel scrolls the list and the
    /// right button goes back.</summary>
    public static void MultiplayerMenu(object menu)
    {
        bool active = Field(menu, "state")?.ToString() == "Active";
        if (NetAuto.Enabled && active) NetAuto.OnMenu(menu);
        if (!Enabled || _settingsOpen || !active) return;
        if (GameState.Static("EGEngine.ConfirmMessage", "valid") is true) return;
        if (GameState.Static("EGEngine.MainMenu", "SpawningPlayerIntoWorld") is true) return;   // joining or creating
        bool hovered = PeekHover(out var hover, consume: false);
        bool clicked = PeekClick(out var click, out bool right, consume: false);
        if (!hovered && !clicked) return;
        var at = clicked ? click : hover;
        var t = menu.GetType();

        int over = -1;
        var entries = Field(menu, "menuEntryList") as System.Collections.IList;
        for (int i = 0; entries != null && i < entries.Count; i++)
            if (entries[i] is { } e && EntryBounds(e).Contains((int)at.X, (int)at.Y)) { over = i; break; }

        int row = -1, sessions = 0;
        var listBox = Rectangle.Empty;
        if (GameState.EngineType("EGEngine.Menu")?.GetField("titleSafeArea", Stat)?.GetValue(null) is Rectangle safe &&
            Field(menu, "TextTop") is int top)
        {
            sessions = (GameState.EngineType("EGEngine.EGENetWorkNext")?.GetMethod("GetAvailableSessions", Stat)?.Invoke(null, null) as System.Collections.ICollection)?.Count ?? 0;
            int start = t.GetField("startIndex", Stat)?.GetValue(null) is int s0 ? s0 : 0;
            listBox = new Rectangle(safe.Right - 690, top + 28, 690, Math.Max(0, safe.Bottom - top - 28));
            if (listBox.Contains((int)at.X, (int)at.Y))
            {
                int index = start + (int)((at.Y - listBox.Y) / 28);
                if (index < sessions) row = index;
            }
        }

        if (clicked && right && (over >= 0 || listBox.Contains((int)at.X, (int)at.Y) || entries != null))
        {
            ConsumeClick();
            Pulse(Buttons.B);
            return;
        }
        if (listBox.Contains((int)at.X, (int)at.Y) && sessions > 0)
        {
            int wheel = TakeWheel();
            for (int i = 0; i < Math.Abs(wheel); i++) Pulse(wheel > 0 ? Buttons.DPadUp : Buttons.DPadDown);
        }

        var listActive = t.GetField("AvailableSessionListActive", Inst);
        if (over >= 0 && entries != null)
        {
            ConsumeHover();
            if (clicked) ConsumeClick();
            var selected = t.GetField("SelectedEntry", Inst)!;
            if (listActive?.GetValue(menu) is true || (int)selected.GetValue(menu)! != over)
            {
                listActive?.SetValue(menu, false);
                selected.SetValue(menu, over);
                for (int i = 0; i < entries.Count; i++) entries[i]!.GetType().GetField("isSelected", Inst)!.SetValue(entries[i], i == over);
                PlaySound("PlayQuickSelect");
            }
            if (clicked) Pulse(Buttons.A);
            return;
        }
        if (row < 0 || listActive == null) return;
        ConsumeHover();
        if (clicked) ConsumeClick();
        var sessionIndex = t.GetField("AvailableSessionIndex", Inst)!;
        if (listActive.GetValue(menu) is not true || (int)sessionIndex.GetValue(menu)! != row)
        {
            listActive.SetValue(menu, true);
            sessionIndex.SetValue(menu, row);
            for (int i = 0; entries != null && i < entries.Count; i++) entries[i]!.GetType().GetField("isSelected", Inst)!.SetValue(entries[i], false);
            PlaySound("PlayQuickSelect");
        }
        if (clicked) Pulse(Buttons.A);   // joins the session under the pointer
    }

    /// <summary>Start of Menu.HandleInput(menu).</summary>
    public static void MenuMouse(object menu)
    {
        if (NetAuto.Enabled && Field(menu, "state")?.ToString() == "Active") NetAuto.OnMenu(menu);
        if (!Enabled || _settingsOpen) return;
        var t = menu.GetType();
        if (Field(menu, "state")?.ToString() != "Active") return;
        if (GameState.Static("EGEngine.ConfirmMessage", "valid") is true) return;   // a confirmation box is up
        if (SiteLink(menu)) return;
        if (Field(menu, "menuEntryList") is not System.Collections.IList entries || entries.Count == 0) return;
        // Only hovers and clicks on this menu's own entries are taken: another screen may be showing on top
        // of a menu that is still active (Set Character over the main menu).
        int over = -1;
        bool hovered = PeekHover(out var hover, consume: false);
        bool clicked = PeekClick(out var click, out bool right, consume: false);
        if (!hovered && !clicked) return;
        var at = clicked ? click : hover;
        int count = Field(menu, "menuListCountOverride") is int o && o > 0 ? Math.Min(o, entries.Count) : entries.Count;
        var area = Rectangle.Empty;
        for (int i = 0; i < count; i++)
        {
            if (entries[i] is not { } e) continue;
            var bounds = EntryBounds(e);
            area = area.IsEmpty ? bounds : Rectangle.Union(area, bounds);
            if (over < 0 && bounds.Contains((int)at.X, (int)at.Y)) over = i;
        }
        area.Inflate(60, 30);
        if (area.Contains((int)at.X, (int)at.Y))
        {
            int wheel = TakeWheel();   // the wheel moves the selection while the pointer is over the list
            for (int i = 0; i < Math.Abs(wheel); i++) Pulse(wheel > 0 ? Buttons.DPadUp : Buttons.DPadDown);
            if (clicked && right) { ConsumeClick(); Pulse(Buttons.B); return; }
        }
        if (over < 0) return;
        ConsumeHover();
        if (clicked) ConsumeClick();

        var selectedField = t.GetField("SelectedEntry", Inst)!;
        if ((int)selectedField.GetValue(menu)! != over)
        {
            selectedField.SetValue(menu, over);
            for (int i = 0; i < count; i++) entries[i]!.GetType().GetField("isSelected", Inst)!.SetValue(entries[i], i == over);
            PlaySound("PlayQuickSelect");
        }
        if (clicked) Pulse(Buttons.A);
    }

    static Rectangle EntryBounds(object entry)
    {
        var t = entry.GetType();
        var position = (Vector2)t.GetField("position", Inst)!.GetValue(entry)!;
        string type = t.GetField("entryType", Inst)!.GetValue(entry)!.ToString()!;
        var bounds = Rectangle.Empty;
        if (type != "Button" && t.GetField("text", Inst)!.GetValue(entry) is string { Length: > 0 } text &&
            t.GetField("gameFont", Stat)!.GetValue(null) is Microsoft.Xna.Framework.Graphics.SpriteFont font)
        {
            var size = font.MeasureString(text) * 1.12f;   // drawn 12% larger when selected
            bounds = new Rectangle((int)position.X, (int)position.Y, (int)size.X, (int)size.Y);
        }
        if (type != "Text" && t.GetField("buttonRec", Inst)!.GetValue(entry) is Rectangle button && !button.IsEmpty)
            bounds = bounds.IsEmpty ? button : Rectangle.Union(bounds, button);
        return bounds;
    }

    // ---- Inventory ------------------------------------------------------------------------------

    // The inventory screen's layout, in the 1280x720 units it's drawn in (scaled into the title-safe
    // area). Cells are hit-tested with the size of their selection frame, so neighbours abut.
    static readonly float[] PocketX = [28, 131, 234], PocketY = [86, 183, 280, 377];
    static readonly float[] PackX = [608, 711, 814, 917], PackY = [86, 183, 280, 377, 474];
    static readonly float[] WeaponY = [104, 176, 248, 320];
    static readonly float[] NearbyY = [86, 183, 280, 377, 474];

    /// <summary>Start of InventoryCls.Update(inventory, qIndex).</summary>
    public static void InventoryMouse(object inventory, int qIndex)
    {
        if (!Enabled || GameState.Static("EGEngine.InventoryCls", "InventoryOpen") is not true) return;
        bool hovered = TakeHover(out var hover);
        bool clicked = TakeClick(out var click, out bool right);
        if (!hovered && !clicked) return;

        var safe = XboxViewport.TitleSafeArea(ref Unsafe.Viewport1280);
        var at = clicked ? click : hover;
        float x = (at.X - safe.X) / (safe.Width / 1280f), y = (at.Y - safe.Y) / (safe.Height / 720f);
        if (HitInventory(inventory, qIndex, x, y) is not var (slot, h, v)) return;

        var t = inventory.GetType();
        int oldSlot = (int)t.GetField("selectedSlot", Inst)!.GetValue(inventory)!;
        int oldH = (int)t.GetField("selectedHorizontal", Inst)!.GetValue(inventory)!;
        int oldV = (int)t.GetField("selectedVertical", Inst)!.GetValue(inventory)!;
        if ((slot, h, v) != (oldSlot, oldH, oldV))
        {
            t.GetField("selectedSlot", Inst)!.SetValue(inventory, slot);
            t.GetField("selectedHorizontal", Inst)!.SetValue(inventory, h);
            t.GetField("selectedVertical", Inst)!.SetValue(inventory, v);
            PlaySound("PlayQuickSelect");
        }
        if (!clicked) return;
        // Nearby items: A picks up. Your own items: left click equips/uses (X), right click drops (A).
        if (slot == 3) Pulse(Buttons.A);
        else Pulse(right ? Buttons.A : Buttons.X);
    }

    static (int Slot, int H, int V)? HitInventory(object inventory, int qIndex, float x, float y)
    {
        static int Cell(float[] starts, float at, float size) =>
            Array.FindIndex(starts, s => at >= s - 9 && at < s - 9 + size);

        // Pockets: 3 x 4.
        if (Cell(PocketX, x, 103) is var c and >= 0 && Cell(PocketY, y, 97) is var r and >= 0) return (0, c, r);

        // Weapons: one column of 4 (pistol-sized rows are narrower, but the column is clear of others).
        if (x >= 327 && x < 336 + 254 && Cell(WeaponY, y, 72) is var w and >= 0) return (1, 0, w);

        // Backpack: 4 wide, 2/3/5 rows depending on the backpack.
        int packRows = BackpackRows(inventory);
        if (packRows > 0 && Cell(PackX, x, 103) is var pc and >= 0 && Cell(PackY, y, 97) is var pr and >= 0 && pr < packRows)
            return (2, pc, pr);

        // Nearby (vicinity) list: 5 visible rows starting at VacItemStartIndex.
        if (x >= 1078 && x < 1087 + 186 && Cell(NearbyY, y, 97) is var n and >= 0)
        {
            var lists = GameState.Static("EGEngine.InventoryCls", "VacinityItemList") as Array;
            var starts = GameState.Static("EGEngine.InventoryCls", "VacItemStartIndex") as int[];
            int count = (lists?.GetValue(qIndex) as System.Collections.IList)?.Count ?? 0;
            int index = (starts?[qIndex] ?? 0) + n;
            if (index < count) return (3, 0, index);
        }
        return null;
    }

    static int BackpackRows(object inventory)
    {
        var pack = inventory.GetType().GetField("CurrentBackPack", Inst)!.GetValue(inventory);
        if (pack == null) return 0;
        int type = Convert.ToInt32(pack.GetType().GetProperty("ItemType", Inst)?.GetValue(pack) ?? pack.GetType().GetField("ItemType", Inst)?.GetValue(pack));
        return type switch { 4 => 5, 5 => 3, 6 => 2, _ => 3 };
    }

    // ---- Set Character ----------------------------------------------------------------------------

    static Vector2? _dragFrom;

    /// <summary>Start of SetCharacterMenu.Update(menu). The screen is drawn into a render target (the size
    /// of the 3D view) that is then scaled into the title-safe area; hit-testing undoes that.</summary>
    public static void SetCharacterMouse(object menu)
    {
        if (!Enabled || Field(menu, "state")?.ToString() != "Active") return;
        NameEditor.MarkScreenVisible();
        bool hovered = TakeHover(out var hover);
        bool clicked = TakeClick(out var click, out bool right);
        int wheel = TakeWheel();
        if (Trace && clicked) Console.Error.WriteLine($"[input] Set Character got click at {click}");
        if (NameEditor.Active) { _dragFrom = null; return; }
        if (GameState.Static("EGEngine.LevelBaseMenu", "DiffuseRenderTarget") is not Microsoft.Xna.Framework.Graphics.Texture2D) return;
        var target = VirtualScreen.SetCharacterSize;   // the screen draws into a console-sized target
        if (GameState.EngineType("EGEngine.Menu")?.GetField("defaultFont", Stat)?.GetValue(null) is not Microsoft.Xna.Framework.Graphics.SpriteFont font) return;

        var screen = XboxViewport.TitleSafeArea(ref Unsafe.Viewport1280);
        var rtView = new Microsoft.Xna.Framework.Graphics.Viewport(0, 0, target.Width, target.Height);
        var rtSafe = XboxViewport.TitleSafeArea(ref rtView);
        Vector2 ToTarget(Vector2 p) => new((p.X - screen.X) * target.Width / screen.Width, (p.Y - screen.Y) * target.Height / screen.Height);
        int rowStep = rtSafe.Height / 4;
        int RowAt(Vector2 t) =>
            t.X < rtSafe.X - 20 || t.X > rtSafe.X + rtSafe.Width * 0.33f ? -1
            : Enumerable.Range(0, 3).FirstOrDefault(k => t.Y >= rtSafe.Y + rowStep * (k + 1) - 12 && t.Y < rtSafe.Y + rowStep * (k + 2) - 12, -1);
        bool OnTitle(Vector2 t)
        {
            float w = Math.Max(font.MeasureString(PlayerProfile.Current.Name).X * 1.5f, 200);
            return Math.Abs(t.X - rtSafe.Center.X) < w / 2 + 20 && t.Y < font.LineSpacing * 1.5f + 10;
        }

        // Drag on the character to turn it (the game turns it with the right stick).
        if (_leftHeld && _pointer is { } now)
        {
            var t = ToTarget(now.Value);
            if (_dragFrom is { } from)
            {
                var yaw = menu.GetType().GetField("menuPlayerYaw", Inst)!;
                yaw.SetValue(menu, Math.Clamp((float)yaw.GetValue(menu)! + (t.X - from.X) * 0.005f, -0.6f, 0.6f));
                _dragFrom = t;
            }
            else if (t.X > rtSafe.X + rtSafe.Width * 0.33f && t.X < rtSafe.Right - rtSafe.Width * 0.2f && !OnTitle(t)) _dragFrom = t;
        }
        else _dragFrom = null;

        var selection = menu.GetType().GetField("VerticalSelection", Inst)!;
        void Select(int row)
        {
            if ((int)selection.GetValue(menu)! == row) return;
            selection.SetValue(menu, row);
            PlaySound("PlayQuickSelect");
        }
        if (hovered && RowAt(ToTarget(hover)) is var hoverRow and >= 0) Select(hoverRow);
        if (wheel != 0)
            for (int i = 0; i < Math.Abs(wheel); i++) Pulse(wheel > 0 ? Buttons.DPadLeft : Buttons.DPadRight);
        if (!clicked) return;
        if (right) { Pulse(Buttons.B); return; }
        var at = ToTarget(click);
        if (Trace) Console.Error.WriteLine($"[input] Set Character click at {click} -> target {at}, title {OnTitle(at)}, row {RowAt(at)}");
        if (OnTitle(at)) NameEditor.RequestBegin();
        else if (RowAt(at) is var row and >= 0) { Select(row); Pulse(Buttons.DPadRight); }   // click = next option
    }

    // ---- Text pages -----------------------------------------------------------------------------

    /// <summary>Start of UpdateNotesMenu.Update / SurvivalGuideMenu.Update: the wheel scrolls the notes
    /// (3 lines a notch) or turns the guide's pages; right click goes back.</summary>
    public static void TextPageMouse(object page)
    {
        if (!Enabled || Field(page, "state")?.ToString() is not ("Active" or "TransitionOn")) return;
        int wheel = TakeWheel();
        var t = page.GetType();
        if (t.GetField("lineIndexStart", Inst) is { } start && Field(page, "updatenotes") is System.Collections.IList lines)
        {
            // This page has no menu entries, so the list-menu hook won't see clicks: right click goes back here.
            if (TakeClick(out _, out bool right) && right) Pulse(Buttons.B);
            if (wheel != 0) start.SetValue(page, Math.Clamp((int)start.GetValue(page)! - wheel * 3, 0, Math.Max(0, lines.Count - 8)));
        }
        else if (t.GetField("currentPage", Inst) is { } current && Field(page, "NumPages") is int pages)
        {
            if (PeekClick(out _, out bool right, consume: false) && right) { ConsumeClick(); Pulse(Buttons.B); }
            if (wheel == 0) return;
            int next = Math.Clamp((int)current.GetValue(page)! - Math.Sign(wheel), 0, pages - 1);
            if (next != (int)current.GetValue(page)!) { current.SetValue(page, next); PlaySound("PlayQuickSelect"); }
        }
    }

    // ---- Other Games ----------------------------------------------------------------------------

    /// <summary>Start of OtherGamesMenu.Update: the wheel rolls the title carousel (or flips screenshots once
    /// a game is open); left click selects / next screenshot, right click goes back.</summary>
    public static void OtherGamesMouse(object menu)
    {
        if (!Enabled || Field(menu, "state")?.ToString() != "Active") return;
        int wheel = TakeWheel();
        if (TakeClick(out _, out bool right)) Pulse(right ? Buttons.B : Buttons.A);
        if (wheel == 0) return;
        var t = menu.GetType();
        if (Field(menu, "drawGameScreenShots") is true)
        {
            var shot = t.GetField("screenshotIndex", Inst)!;
            shot.SetValue(menu, ((int)shot.GetValue(menu)! - Math.Sign(wheel) + 4) % 4);
            PlaySound("PlayQuickSelect");
        }
        else if (t.GetField("yRoll", Inst) is { } roll && (int)roll.GetValue(menu)! == 0)
            roll.SetValue(menu, wheel > 0 ? 1 : -1);   // starts the game's own roll animation: up = previous, down = next
    }

    // ---- Confirmation box ("Exit The Apocalypse?") ----------------------------------------------

    /// <summary>Start of ConfirmMessage.Update. The box is modal: any click is its. It's drawn 512x128 at the
    /// centre of the title-safe area, with A Yes at +64,+80 and B No at +364,+80 (38-pixel buttons).</summary>
    public static void ConfirmMouse()
    {
        if (!Enabled || GameState.Static("EGEngine.ConfirmMessage", "valid") is not true) return;
        if (!TakeClick(out var at, out bool right)) return;
        // Answer the box directly, as its own A/B handling does. A pressed B would also reach the pause menu
        // behind it (which reads the player's input, not the one the box clears) and close that too.
        var box = GameState.EngineType("EGEngine.ConfirmMessage")!;
        if (right) { box.GetField("valid", Stat)!.SetValue(null, false); return; }
        var safe = XboxViewport.TitleSafeArea(ref Unsafe.Viewport1280);
        int x = safe.Center.X - 256, y = safe.Center.Y - 64;
        var yes = new Rectangle(x + 40, y + 70, 200, 58);
        var no = new Rectangle(x + 340, y + 70, 160, 58);
        if (yes.Contains((int)at.X, (int)at.Y))
        {
            PlaySound("PlaySelect");
            box.GetField("valid", Stat)!.SetValue(null, false);
            box.GetMethod("ExecuteBackDelegate", Stat)!.Invoke(null, null);
        }
        else if (no.Contains((int)at.X, (int)at.Y))
        {
            PlaySound("PlayQuickSelect");
            box.GetField("valid", Stat)!.SetValue(null, false);
        }
    }

    // ---- www.ApocZ.com ---------------------------------------------------------------------------

    public const string SiteUrl = "https://web.archive.org/web/20160422064046/http://www.apocz.com/";
    static double _linkHoverTime = double.MinValue;
    static volatile Box<Rectangle>? _linkBounds;
    static volatile bool _openSite;

    /// <summary>The main menu's "www.ApocZ.com" (drawn at the safe area's bottom left, 0.85 scale) opens the
    /// site's archived copy; the site itself is long gone.</summary>
    static bool SiteLink(object menu)
    {
        if (menu.GetType().Name != "MainMenu") return false;
        var menuType = GameState.EngineType("EGEngine.Menu");
        if (menuType?.GetField("titleSafeArea", Stat)?.GetValue(null) is not Rectangle safe ||
            menuType.GetField("defaultFont", Stat)?.GetValue(null) is not Microsoft.Xna.Framework.Graphics.SpriteFont font) return false;
        var size = font.MeasureString("www.ApocZ.com") * 0.85f;
        var link = new Rectangle(safe.Left, safe.Bottom - 24, (int)size.X, (int)size.Y);
        _linkBounds = new(link);
        if (_pointer is not { } p || !link.Contains((int)p.Value.X, (int)p.Value.Y)) return false;
        Volatile.Write(ref _linkHoverTime, Clock.Elapsed.TotalSeconds);
        ConsumeHover();
        if (PeekClick(out _, out bool right, consume: false) && !right) { ConsumeClick(); _openSite = true; }
        return true;
    }

    static IntPtr _handCursor, _arrowCursor;
    static bool _handShown;

    /// <summary>Main thread: pointer cursor over the link, and opening the site.</summary>
    static void UpdateLink()
    {
        bool hover = Clock.Elapsed.TotalSeconds - Volatile.Read(ref _linkHoverTime) < 0.2 && _pointer != null;
        if (hover != _handShown)
        {
            if (_handCursor == IntPtr.Zero)
            {
                _handCursor = SDL3.SDL.SDL_CreateSystemCursor(SDL3.SDL.SDL_SystemCursor.SDL_SYSTEM_CURSOR_POINTER);
                _arrowCursor = SDL3.SDL.SDL_CreateSystemCursor(SDL3.SDL.SDL_SystemCursor.SDL_SYSTEM_CURSOR_DEFAULT);
            }
            SDL3.SDL.SDL_SetCursor(hover ? _handCursor : _arrowCursor);
            _handShown = hover;
        }
        if (_openSite)
        {
            _openSite = false;
            PlaySound("PlaySelect");
            if (!SDL3.SDL.SDL_OpenURL(SiteUrl)) Console.Error.WriteLine($"[apocz] could not open {SiteUrl}");
        }
    }

    public static bool HasOverlay => _handShown;

    /// <summary>Underline under the link while it's hovered (drawn over the finished frame).</summary>
    public static void DrawOverlay(Microsoft.Xna.Framework.Graphics.SpriteBatch batch, Microsoft.Xna.Framework.Graphics.Texture2D pixel)
    {
        if (!_handShown || _linkBounds is not { } link) return;
        var r = link.Value;
        batch.Draw(pixel, new Rectangle(r.X, r.Bottom - 4, r.Width, 2), Color.LightGray);
    }

    static readonly bool Trace = Environment.GetEnvironmentVariable("APOCZ_TRACE_INPUT") == "1";

    static object? Field(object o, string name) => o.GetType().GetField(name, Inst)?.GetValue(o);

    static void PlaySound(string method)
    {
        try { GameState.EngineType("EGEngine.Menu")?.GetMethod(method, Stat, Type.EmptyTypes)?.Invoke(null, null); }
        catch (TargetInvocationException) { }
    }

    static class Unsafe
    {
        // The game's menus and inventory are laid out on the 1280x720 back buffer.
        public static Microsoft.Xna.Framework.Graphics.Viewport Viewport1280 = new(0, 0, 1280, 720);
    }
}
