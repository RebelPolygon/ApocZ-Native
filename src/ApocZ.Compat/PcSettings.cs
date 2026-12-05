using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace ApocZ.Compat;

/// <summary>
/// The port's Settings screen, opened from a "Settings" entry the relinker adds to the main menu (under Set
/// Character) and the pause menu (under Controller). It is drawn over the frame in the pause menu's style (dark
/// background, faded title art, the game's font and button prompts), takes all input while it's open, applies
/// changes immediately and saves settings.json when it closes. No option goes below the Xbox 360's own settings.
/// </summary>
public static partial class PcInput
{
    static volatile bool _settingsRequested;
    static volatile bool _settingsOpen, _settingsSuppressPad;

    /// <summary>The game's controller input is held neutral while Settings or the name editor is open.</summary>
    public static bool BlocksGameInput => NameEditor.BlocksGameInput || ChatBox.Active || AddressPrompt.Active || _settingsOpen || _settingsSuppressPad;
    public static bool SettingsOpen => _settingsOpen;

    // ---- Rows -----------------------------------------------------------------------------------

    sealed record Row(string Label, Func<string>? Value = null, Action<int>? Change = null, Func<bool>? Enabled = null, string? Note = null, string? Hint = null)
    {
        public bool IsHeader => Value == null;
        public bool IsEnabled => Enabled?.Invoke() ?? true;
    }

    static GraphicsSettings G => PortSettings.Current.Graphics;
    static ControlSettings C => PortSettings.Current.Controls;
    static DetailSettings D => PortSettings.Current.Detail;
    static AudioSettings AU => PortSettings.Current.Audio;

    static readonly Row[] Rows =
    [
        new("Display"),
        new("Display Mode", () => G.Fullscreen ? "Fullscreen" : "Windowed", d => G.Fullscreen = !G.Fullscreen),
        new("Resolution", () => PickLabel(Resolutions.Output(), G.Width, G.Height),
            d => (G.Width, G.Height) = Step(Resolutions.Output(), G.Width, G.Height, d)),
        new("3D Resolution", () => PickLabel(Resolutions.Scene(), G.SceneWidth, G.SceneHeight),
            d => (G.SceneWidth, G.SceneHeight) = Step(Resolutions.Scene(), G.SceneWidth, G.SceneHeight, d)),
        new("Frame Rate", () => FrameRates.Label(G.FrameRate), d => G.FrameRate = StepValue(FrameRates.Choices.Select(c => c.Value).ToArray(), G.FrameRate, d)),
        new("Vertical Sync", () => G.VSync ? "On" : "Off", d => G.VSync = !G.VSync, () => G.FrameRate == FrameRates.MatchDisplay, "With Match display only"),
        new("HUD", () => G.ShowHud ? "Shown" : "Hidden", d => G.ShowHud = !G.ShowHud, Hint: "F1 toggles it while playing"),
        new("Graphics"),
        new("Draw Distance", () => D.DrawDistance.ToString(), d => D.DrawDistance = StepValue(Enum.GetValues<DrawDistancePreset>(), D.DrawDistance, d)),
        new("Shadow Quality", () => D.ShadowQuality.ToString(), d => D.ShadowQuality = StepValue(Enum.GetValues<ShadowQualityPreset>(), D.ShadowQuality, d)),
        new("Anisotropic Filtering", () => TextureFiltering.Label(D.AnisotropicFiltering),
            d => D.AnisotropicFiltering = StepValue(TextureFiltering.Levels, TextureFiltering.Level(D.AnisotropicFiltering), d)),
        new("Field of View", () => FieldOfView.Label(D.FieldOfView),
            d => D.FieldOfView = StepValue(FieldOfView.Choices, FieldOfView.Choices.Contains(D.FieldOfView) ? D.FieldOfView : 0, d)),
        new("Brightness", () => Brightness.Label(D.Brightness), d => D.Brightness = Math.Clamp(D.Brightness + d, Brightness.Min, Brightness.Max)),
        new("Audio"),
        new("Master Volume", () => $"{AU.Master}%", d => AU.Master = Math.Clamp(AU.Master + d * 10, 0, 100)),
        new("Music Volume", () => $"{AU.Music}%", d => AU.Music = Math.Clamp(AU.Music + d * 10, 0, 100)),
        new("Effects Volume", () => $"{AU.Effects}%", d => AU.Effects = Math.Clamp(AU.Effects + d * 10, 0, 100)),
        new("Voice Chat", () => VoiceChat.Label(AU.VoiceChat), d => AU.VoiceChat = StepValue(Enum.GetValues<VoiceChat.Mode>(), AU.VoiceChat, d),
            Hint: "Push to talk: hold B or the mouse's side button"),
        new("Voice Quality", () => AU.VoiceQuality.ToString(), d => AU.VoiceQuality = StepValue(Enum.GetValues<VoiceChat.Quality>(), AU.VoiceQuality, d),
            Hint: "What you send: Uncompressed (LAN), Modern, Classic"),
        new("Voice Volume", () => $"{AU.VoiceVolume}%", d => AU.VoiceVolume = Math.Clamp(AU.VoiceVolume + d * 10, 0, 100)),
        new("Controls"),
        new("Mouse Sensitivity", () => Math.Round(C.MouseSensitivity * 100).ToString("0"),
            d => C.MouseSensitivity = Math.Clamp(MathF.Round(C.MouseSensitivity * 100) + d, 1, 50) / 100f),
        new("Invert Mouse", () => C.InvertMouseY ? "On" : "Off", d => C.InvertMouseY = !C.InvertMouseY),
        new("Sprint", () => C.ToggleSprint ? "Toggle" : "Hold", d => C.ToggleSprint = !C.ToggleSprint),
        new("Controller In Background", () => C.ControllerInBackground ? "On" : "Off", d => C.ControllerInBackground = !C.ControllerInBackground),
    ];

    static string PickLabel(IReadOnlyList<(int W, int H, string Label)> list, int w, int h) =>
        list.FirstOrDefault(c => c.W == w && c.H == h).Label ?? $"{w}x{h}";

    static (int, int) Step(IReadOnlyList<(int W, int H, string Label)> list, int w, int h, int d)
    {
        int i = list.ToList().FindIndex(c => c.W == w && c.H == h);
        if (i < 0) i = 0;
        var next = list[(i + d % list.Count + list.Count) % list.Count];
        return (next.W, next.H);
    }

    static T StepValue<T>(T[] values, T current, int d)
    {
        int i = Array.IndexOf(values, current);
        if (i < 0) i = 0;
        return values[(i + d % values.Length + values.Length) % values.Length];
    }

    // ---- Opening, from the game's menus --------------------------------------------------------

    /// <summary>The "Settings" menu entry's action (the game's update thread). Opens on the next frame.</summary>
    public static void OpenSettings() => _settingsRequested = true;

    /// <summary>Called by the relinker at the end of MainMenu.SetupMenuEntries and ExploreMapMenu.SetupMenus:
    /// adds "Settings" under Set Character (main menu, keeping the list's bottom in place) or under Controller
    /// (pause menu), built the same way the game builds its own entries.</summary>
    /// <summary>"Invite Friend" opened the Xbox guide's friend list, which has no PC equivalent: it stays in the
    /// pause menu, dimmed, and can't be chosen (the game ignores entries with strikeOutText set).</summary>
    static void DisableUnsupported(System.Collections.IList entries)
    {
        foreach (var entry in entries)
        {
            if (entry == null || Field(entry, "text") as string != "Invite Friend") continue;
            var t = entry.GetType();
            t.GetField("strikeOutText", Inst)?.SetValue(entry, "");
            t.GetField("isAvailable", Inst)?.SetValue(entry, false);
            if (t.GetField("transitionDiffuse", Inst) is { } colour && colour.GetValue(entry) is Vector4 c)
                colour.SetValue(entry, new Vector4(c.X * 0.85f, c.Y * 0.85f, c.Z * 0.85f, c.W));
        }
    }

    public static void AddSettingsEntry(object menu)
    {
        try
        {
            if (Field(menu, "menuEntryList") is not System.Collections.IList list || list.Count == 0) return;
            DisableUnsupported(list);
            bool main = menu.GetType().Name == "MainMenu";
            string anchorText = main ? "Set Character" : "Controller";
            int at = -1;
            for (int i = 0; i < list.Count; i++)
            {
                string? text = Field(list[i]!, "text") as string;
                if (text == "Settings") return;
                if (text == anchorText) at = i;
            }
            if (at < 0) return;
            var anchor = list[at]!;
            var entryType = anchor.GetType();
            float height = Convert.ToSingle(Field(anchor, "textHeight"));
            float step = main ? height * 0.875f : height;
            var position = (Vector2)Field(anchor, "position")!;

            var set = entryType.GetMethods(Inst).Single(m => m.Name == "Set" && m.GetParameters() is { Length: 5 } p && p[0].ParameterType == typeof(string) && p[1].ParameterType.IsEnum);
            var ps = set.GetParameters();
            var justify = Enum.Parse(ps[1].ParameterType, main ? "Center" : "Left");
            var menuType = GameState.EngineType("EGEngine.Menu")!;
            var safe = (Rectangle)menuType.GetField("titleSafeArea", Stat)!.GetValue(null)!;
            var where = new Vector2(main ? safe.Center.X : position.X, position.Y + step);
            var content = GameState.Static("EGEngine.EndGameEngine", "GameAssetMgr");
            var sender = Expression.Parameter(typeof(object));
            var entryParam = Expression.Parameter(entryType);
            var handler = Expression.Lambda(ps[3].ParameterType, Expression.Call(typeof(PcInput).GetMethod(nameof(OpenSettings))!), sender, entryParam).Compile();

            var entry = Activator.CreateInstance(entryType)!;
            set.Invoke(entry, ["Settings", justify, where, handler, content]);
            entryType.GetField("isSelected", Inst)!.SetValue(entry, false);
            list.Insert(at + 1, entry);

            var positionField = entryType.GetField("position", Inst)!;
            void Shift(object e, float dy) => positionField.SetValue(e, (Vector2)positionField.GetValue(e)! + new Vector2(0, dy));
            for (int i = at + 2; i < list.Count; i++) Shift(list[i]!, step);
            if (main) foreach (var e in list) Shift(e!, -step);   // the main menu grows upward, keeping its bottom
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[apocz] could not add the Settings menu entry: {e.InnerException?.Message ?? e.Message}");
        }
    }

    // ---- Input (main thread) --------------------------------------------------------------------

    static int _settingsRow = 1;
    static GamePadState _settingsLastPad;
    static readonly HashSet<Keys> _settingsHeld = [];
    static double _repeatAt;
    static int _repeatDir;
    static Vector2? _settingsLastPointer;

    static bool SettingsFrame(KeyboardState keys, Vector2? pointer, bool leftClick, bool rightClick, int wheel)
    {
        var pad = GamePad.GetState(PlayerIndex.One);
        if (!_settingsOpen)
        {
            if (_settingsSuppressPad && !PadBusy(pad)) _settingsSuppressPad = false;
            if (!_settingsRequested) return false;
            _settingsRequested = false;
            _settingsOpen = true;
            _settingsRow = FirstRow();   // reopens on the last tab used
            _settingsHeld.Clear();
            _settingsHeld.UnionWith(keys.GetPressedKeys());
            _settingsLastPad = pad;
            _settingsLastPointer = pointer;
            return true;
        }

        _settingsHeld.RemoveWhere(k => !keys.IsKeyDown(k));
        bool Key(Keys k) => keys.IsKeyDown(k) && !_settingsHeld.Contains(k);
        bool KeyEdge(Keys k) => Key(k) && !_settingsKeysLast.IsKeyDown(k);
        bool Pad(Buttons b) => pad.IsButtonDown(b) && !_settingsLastPad.IsButtonDown(b);

        // Directions, with repeat while held (keyboard, D-pad, left stick).
        var stick = pad.ThumbSticks.Left;
        int vertical = (Key(Keys.Down) || Key(Keys.S) || pad.IsButtonDown(Buttons.DPadDown) || stick.Y < -0.5f ? 1 : 0)
                     - (Key(Keys.Up) || Key(Keys.W) || pad.IsButtonDown(Buttons.DPadUp) || stick.Y > 0.5f ? 1 : 0);
        int horizontal = (Key(Keys.Right) || Key(Keys.D) || pad.IsButtonDown(Buttons.DPadRight) || stick.X > 0.5f ? 1 : 0)
                       - (Key(Keys.Left) || Key(Keys.A) || pad.IsButtonDown(Buttons.DPadLeft) || stick.X < -0.5f ? 1 : 0);
        int dir = vertical != 0 ? vertical * 10 : horizontal;
        double now = Clock.Elapsed.TotalSeconds;
        bool fire = false;
        if (dir != _repeatDir) { _repeatDir = dir; fire = dir != 0; _repeatAt = now + 0.4; }
        else if (dir != 0 && now >= _repeatAt) { fire = true; _repeatAt = now + 0.12; }
        if (fire)
        {
            if (vertical != 0) MoveRow(vertical);
            else Change(horizontal);
        }

        if (KeyEdge(Keys.Enter) || KeyEdge(Keys.Space) || Pad(Buttons.A)) Change(1);
        if (KeyEdge(Keys.E) || KeyEdge(Keys.PageDown) || KeyEdge(Keys.Tab) || Pad(Buttons.RightShoulder)) SwitchTab(_settingsTab + 1);
        if (KeyEdge(Keys.Q) || KeyEdge(Keys.PageUp) || Pad(Buttons.LeftShoulder)) SwitchTab(_settingsTab - 1);
        bool close = KeyEdge(Keys.Escape) || KeyEdge(Keys.Back) || Pad(Buttons.B) || Pad(Buttons.Start) || Pad(Buttons.Back) || rightClick;

        // Mouse: hovering a row selects it; clicking its left arrow steps back, anywhere else on it forward.
        if (pointer is { } p)
        {
            if (leftClick && TabAt(p) is var tab and >= 0) { SwitchTab(tab); leftClick = false; }
            int over = RowAt(p);
            if (over >= 0 && Rows[over].IsEnabled && (_settingsLastPointer != p || leftClick || wheel != 0) && over != _settingsRow)
            {
                _settingsRow = over;
                PlaySound("PlayQuickSelect");
            }
            if (over >= 0 && over == _settingsRow)
            {
                if (leftClick) Change(p.X < ArrowLeftX + 40 ? -1 : 1);
                if (wheel != 0) Change(wheel > 0 ? 1 : -1);
            }
            _settingsLastPointer = p;
        }

        _settingsKeysLast = keys;
        _settingsLastPad = pad;
        if (close)
        {
            _settingsOpen = false;
            _settingsSuppressPad = true;
            PortSettings.Current.Save();
            PlaySound("PlayQuickSelect");
        }
        return true;
    }

    static KeyboardState _settingsKeysLast;

    static bool PadBusy(GamePadState pad) =>
        new[] { Buttons.A, Buttons.B, Buttons.Start, Buttons.Back, Buttons.DPadUp, Buttons.DPadDown, Buttons.DPadLeft, Buttons.DPadRight }.Any(pad.IsButtonDown);

    // ---- Tabs: each heading in Rows starts one ---------------------------------------------------

    static int _settingsTab;
    static readonly int[] TabStarts = Enumerable.Range(0, Rows.Length).Where(i => Rows[i].IsHeader).ToArray();
    static int TabCount => TabStarts.Length;
    static int TabEnd(int tab) => tab + 1 < TabCount ? TabStarts[tab + 1] : Rows.Length;
    static IEnumerable<int> TabRows(int tab) => Enumerable.Range(TabStarts[tab] + 1, TabEnd(tab) - TabStarts[tab] - 1);
    static int TabOf(int row) => Array.FindLastIndex(TabStarts, s => s <= row);

    static void SwitchTab(int tab)
    {
        tab = (tab + TabCount) % TabCount;
        if (tab == _settingsTab) return;
        _settingsTab = tab;
        _settingsRow = FirstRow();
        PlaySound("PlayQuickSelect");
    }

    static int FirstRow() => TabRows(_settingsTab).First();

    static void MoveRow(int d)
    {
        var rows = TabRows(_settingsTab).ToArray();
        int at = Array.IndexOf(rows, _settingsRow), i = _settingsRow;
        for (int n = 0; n < rows.Length; n++)
        {
            at = (at + d + rows.Length) % rows.Length;
            i = rows[at];
            if (Rows[i].IsEnabled) break;
        }
        if (i != _settingsRow) { _settingsRow = i; PlaySound("PlayQuickSelect"); }
    }

    static void Change(int d)
    {
        var row = Rows[_settingsRow];
        if (row.IsHeader || !row.IsEnabled || row.Change == null) return;
        row.Change(d);
        PlaySound("PlayQuickSelect");
    }

    // ---- Layout (1280x720 units, like the game's menus) -----------------------------------------

    const float TabY = 150, RowTop = 230, RowHeight = 54, LabelX = 250, ArrowLeftX = 690, ValueCenterX = 860, ArrowRightX = 1030;
    const float TabWidth = 230;
    const float CaptionY = 590;   // below the rows (the longest tab ends near 540), above the button prompts (640)

    static float RowY(int i) => RowTop + (i - TabStarts[TabOf(i)] - 1) * RowHeight;

    static int RowAt(Vector2 p)
    {
        foreach (int i in TabRows(_settingsTab))
            if (p.Y >= RowY(i) - 8 && p.Y < RowY(i) + RowHeight - 8 && p.X >= LabelX - 30 && p.X < ArrowRightX + 60) return i;
        return -1;
    }

    static float TabCenterX(int tab) => 640 + (tab - (TabCount - 1) / 2f) * TabWidth;

    static int TabAt(Vector2 p)
    {
        for (int t = 0; t < TabCount; t++)
            if (Math.Abs(p.X - TabCenterX(t)) < TabWidth / 2 && p.Y >= TabY - 6 && p.Y < TabY + 44) return t;
        return -1;
    }

    // ---- Drawing (main thread, on the finished frame) --------------------------------------------

    static SpriteBatch? _settingsBatch;
    static Texture2D? _settingsPixel;

    public static void DrawSettings(Game game)
    {
        if (!_settingsOpen) return;
        var menu = GameState.EngineType("EGEngine.Menu");
        if (menu?.GetField("defaultFont", Stat)?.GetValue(null) is not SpriteFont font) return;
        var device = game.GraphicsDevice;
        _settingsBatch ??= new SpriteBatch(device);
        if (_settingsPixel == null) { _settingsPixel = new Texture2D(device, 1, 1); _settingsPixel.SetData([Color.White]); }
        var batch = _settingsBatch;
        var viewport = device.Viewport;
        device.Viewport = VirtualScreen.UiViewport(device);
        batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, null, null, null, null, VirtualScreen.UiTransform);

        Texture2D? Tex(string name) => menu.GetField(name, Stat)?.GetValue(null) as Texture2D;
        void Text(string s, float x, float y, Color c, float scale) => batch.DrawString(font, s, new Vector2(x, y), c, 0, Vector2.Zero, scale, SpriteEffects.None, 0);
        float Width(string s, float scale) => font.MeasureString(s).X * scale;

        // The pause menu's look: darkened screen with the title art faintly over it.
        batch.Draw(_settingsPixel, new Rectangle(0, 0, 1280, 720), new Color(0, 0, 0, 252));
        if (Tex("titleTexture") is { } title)
            batch.Draw(title, new Rectangle(0, 0, 1280, 720), new Rectangle(4, 4, title.Width - 8, title.Height - 8), new Color(40, 40, 40, 40));

        Text("Settings", 640 - Width("Settings", 1.5f) / 2, 72, Color.LightGray, 1.5f);
        // Tabs: the current one in the game's red, underlined; LB / RB on either side as in the inventory.
        for (int t = 0; t < TabCount; t++)
        {
            string name = Rows[TabStarts[t]].Label;
            bool current = t == _settingsTab;
            float w = Width(name, 1.15f), x = TabCenterX(t) - w / 2;
            Text(name, x, TabY, current ? new Color(190, 45, 45) : Color.Gray, 1.15f);
            if (current) batch.Draw(_settingsPixel, new Rectangle((int)x, (int)TabY + 40, (int)w, 3), new Color(190, 45, 45));
        }
        float tabLeft = TabCenterX(0) - TabWidth / 2 - 30, tabRight = TabCenterX(TabCount - 1) + TabWidth / 2 - 8;
        if (Tex("leftShoulder") is { } lb) batch.Draw(lb, new Rectangle((int)tabLeft, (int)TabY + 2, 38, 38), Color.White);
        if (Tex("rightShoulder") is { } rb) batch.Draw(rb, new Rectangle((int)tabRight, (int)TabY + 2, 38, 38), Color.White);
        batch.Draw(_settingsPixel, new Rectangle((int)LabelX - 30, (int)TabY + 52, (int)(ArrowRightX + 90 - LabelX), 1), new Color(80, 80, 80));

        foreach (int i in TabRows(_settingsTab))
        {
            var row = Rows[i];
            float y = RowY(i);
            bool selected = i == _settingsRow;
            var color = !row.IsEnabled ? new Color(90, 90, 90) : selected ? Color.White : Color.Gray;
            float scale = selected ? 1.12f : 1f;
            Text(row.Label, LabelX, y, color, scale);
            string value = row.Value!();
            Text(value, ValueCenterX - Width(value, scale) / 2, y, color, scale);
            if (selected && row.IsEnabled)
            {
                Text("<", ArrowLeftX, y, Color.LightGray, scale);
                Text(">", ArrowRightX, y, Color.LightGray, scale);
            }
            // The selected row's note (why it's greyed out) or hint: on its own line, centred below all the rows.
            if (selected && (!row.IsEnabled ? row.Note : row.Hint) is { } caption)
                Text(caption, 640 - Width(caption, 0.8f) / 2, CaptionY, new Color(150, 150, 150), 0.8f);
        }

        // Button prompts, as the game draws them.
        float px = 200, py = 640;
        void Prompt(string tex, string label)
        {
            if (Tex(tex) is { } t) batch.Draw(t, new Rectangle((int)px, (int)py, 38, 38), Color.White);
            Text(label, px + 44, py + 4, Color.LightGray, 1.1f);
            px += 44 + Width(label, 1.1f) + 48;
        }
        Prompt("aButton", "Change");
        Prompt("bButton", "Back");
        Prompt("dPad", "Navigate");
        Text(Release.Name, 1240 - Width(Release.Name, 0.6f), 688, new Color(90, 90, 90), 0.6f);

        batch.End();
        device.Viewport = viewport;
    }
}
