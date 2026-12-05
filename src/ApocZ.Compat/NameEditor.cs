using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace ApocZ.Compat;

/// <summary>
/// Editing the player's name on the Set Character screen, whose title shows the name instead of
/// "Set Character" (a deliberate change from the original). Click the name, or press Y, to edit it:
/// type on the keyboard, or use the on-screen keyboard with the mouse or a controller.
///
/// Saves are named after the player, so renaming carries the current survivor's saves to the new name (anything the
/// new name had, and the old files, are kept in Backups/; see SaveFiles.CarryToName).
/// Everything here runs on the main thread (Frame and Draw from GameHooks.EndDraw), except RequestBegin
/// and MarkScreenVisible, which the Set Character hook calls from the game's thread.
/// </summary>
public static class NameEditor
{
    public const int MaxLength = 15;   // Xbox gamertags were at most 15 characters

    static volatile bool _active, _beginRequested, _suppressPad;
    static string _buffer = "";
    static bool _caps = true;
    static (int Row, int Col) _cursor = (1, 0);
    static readonly ConcurrentQueue<char> Typed = new();
    static GamePadState _lastPad;
    static Vector2 _lastStick;
    static double _screenSeen = double.MinValue;
    static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

    public static bool Active => _active;
    /// <summary>The game's input is held neutral while editing, and after it until the controller's
    /// buttons are released (so the A/Start that finished editing doesn't also act in the menu).</summary>
    public static bool BlocksGameInput => _active || _suppressPad;

    static NameEditor()
    {
        TextInputEXT.TextInput += c => { if (_active) Typed.Enqueue(c); };
    }

    public static void RequestBegin() => _beginRequested = true;
    public static void MarkScreenVisible() => Volatile.Write(ref _screenSeen, Clock.Elapsed.TotalSeconds);
    static bool ScreenVisible => Clock.Elapsed.TotalSeconds - Volatile.Read(ref _screenSeen) < 0.25;

    /// <summary>The Set Character title (the relinker swaps the game's "Set Character" for this).</summary>
    public static string Title()
    {
        if (!_active) return PlayerProfile.Current.Name;
        bool caret = Clock.Elapsed.TotalSeconds % 1.0 < 0.5;
        return _buffer + (caret ? "_" : " ");
    }

    // ---- Keys ------------------------------------------------------------------------------------

    sealed record Key(Rectangle Bounds, string Label, string Kind);
    static readonly List<List<Key>> Rows = BuildKeys();
    const int PanelTop = 262, KeyW = 54, KeyH = 46, Gap = 6;
    // Keys, then a row of controller prompts, all above the game's own Back / Navigate prompts.
    static readonly Rectangle Panel = new(640 - 345, PanelTop, 690, 16 + 5 * (KeyH + Gap) + 50);

    static List<List<Key>> BuildKeys()
    {
        var rows = new List<List<Key>>();
        string[] chars = ["1234567890", "QWERTYUIOP", "ASDFGHJKL-", "ZXCVBNM_."];
        for (int r = 0; r < chars.Length; r++)
        {
            int width = chars[r].Length * KeyW + (chars[r].Length - 1) * Gap, x = 640 - width / 2, y = PanelTop + 16 + r * (KeyH + Gap);
            rows.Add(chars[r].Select((c, i) => new Key(new Rectangle(x + i * (KeyW + Gap), y, KeyW, KeyH), c.ToString(), "char")).ToList());
        }
        (string Label, string Kind, int W)[] special = [("Caps", "caps", 130), ("Space", "space", 220), ("Delete", "del", 130), ("Done", "done", 130)];
        int total = special.Sum(s => s.W) + Gap * (special.Length - 1), sx = 640 - total / 2, sy = PanelTop + 16 + 4 * (KeyH + Gap);
        var last = new List<Key>();
        foreach (var (label, kind, w) in special) { last.Add(new Key(new Rectangle(sx, sy, w, KeyH), label, kind)); sx += w + Gap; }
        rows.Add(last);
        return rows;
    }

    // ---- Input (main thread) ---------------------------------------------------------------------

    /// <summary>Returns true while editing (the caller then sends nothing to the game).</summary>
    public static bool Frame(KeyboardState keys, KeyboardState lastKeys, Vector2? pointer, bool leftClick, bool rightClick)
    {
        var pad = GamePad.GetState(PlayerIndex.One);
        bool Edge(Buttons b) => pad.IsButtonDown(b) && !_lastPad.IsButtonDown(b);

        if (!_active)
        {
            if (_suppressPad && !AnyButton(pad)) _suppressPad = false;
            if (_beginRequested || (ScreenVisible && (Edge(Buttons.Y) || KeyEdge(keys, lastKeys, Keys.Y) || KeyEdge(keys, lastKeys, Keys.F2))))
                Begin();
            _beginRequested = false;
            _lastPad = pad;
            if (!_active) return false;
            Typed.Clear();
            return true;   // this frame's Y/F2 started editing; it shouldn't also act
        }
        if (!ScreenVisible) { Console.Error.WriteLine("[apocz] name editor closed: screen left"); End(commit: false); return false; }

        while (Typed.TryDequeue(out char c))
        {
            if (c == '\b') Backspace();
            else if (c == '\r') { End(commit: true); return true; }
            else if (c >= ' ' && c != 127) Add(c);
        }
        if (keys.IsKeyDown(Keys.Escape) && !lastKeys.IsKeyDown(Keys.Escape)) { End(commit: false); return true; }

        // Mouse: hover moves the cursor, left click presses, right click deletes.
        if (pointer is { } p)
        {
            for (int r = 0; r < Rows.Count; r++)
                for (int k = 0; k < Rows[r].Count; k++)
                    if (Rows[r][k].Bounds.Contains((int)p.X, (int)p.Y))
                    {
                        _cursor = (r, k);
                        if (leftClick) Press(Rows[r][k]);
                    }
            if (rightClick) Backspace();
        }

        // Controller: D-pad / left stick move, A press, B delete, X space, Y caps, Start done, Back cancel.
        var stick = pad.ThumbSticks.Left;
        var dir = new Vector2(Math.Abs(stick.X) > 0.5f ? Math.Sign(stick.X) : 0, Math.Abs(stick.Y) > 0.5f ? Math.Sign(stick.Y) : 0);
        int dx = (Edge(Buttons.DPadRight) ? 1 : 0) - (Edge(Buttons.DPadLeft) ? 1 : 0) + (dir.X != _lastStick.X ? (int)dir.X : 0);
        int dy = (Edge(Buttons.DPadDown) ? 1 : 0) - (Edge(Buttons.DPadUp) ? 1 : 0) - (dir.Y != _lastStick.Y ? (int)dir.Y : 0);
        _lastStick = dir;
        if (dx != 0 || dy != 0) Move(dx, dy);
        if (Edge(Buttons.A)) Press(Rows[_cursor.Row][_cursor.Col]);
        if (Edge(Buttons.B)) Backspace();
        if (Edge(Buttons.X)) Add(' ');
        if (Edge(Buttons.Y)) _caps = !_caps;
        if (Edge(Buttons.Start)) { _lastPad = pad; End(commit: true); return true; }
        if (Edge(Buttons.Back)) { _lastPad = pad; End(commit: false); return true; }
        _lastPad = pad;
        return true;
    }

    static bool KeyEdge(KeyboardState keys, KeyboardState last, Keys k) => keys.IsKeyDown(k) && !last.IsKeyDown(k);

    static bool AnyButton(GamePadState pad) =>
        new[] { Buttons.A, Buttons.B, Buttons.X, Buttons.Y, Buttons.Start, Buttons.Back }.Any(pad.IsButtonDown);

    static void Move(int dx, int dy)
    {
        var (row, col) = _cursor;
        if (dy != 0)
        {
            int target = Math.Clamp(row + dy, 0, Rows.Count - 1);
            if (target != row)
            {
                // Nearest key by horizontal position in the new row.
                int x = Rows[row][col].Bounds.Center.X;
                col = Rows[target].Select((k, i) => (Dist: Math.Abs(k.Bounds.Center.X - x), i)).Min().i;
                row = target;
            }
        }
        if (dx != 0) col = (col + dx + Rows[row].Count) % Rows[row].Count;
        _cursor = (row, col);
    }

    static void Press(Key key)
    {
        switch (key.Kind)
        {
            case "char": Add(_caps ? key.Label[0] : char.ToLowerInvariant(key.Label[0])); break;
            case "space": Add(' '); break;
            case "del": Backspace(); break;
            case "caps": _caps = !_caps; break;
            case "done": End(commit: true); break;
        }
    }

    /// <summary>Letters, digits, space and - _ . only: the name is used in save file names.</summary>
    static void Add(char c)
    {
        if (_buffer.Length >= MaxLength) return;
        if (!(char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_' or '.')) return;
        if (c == ' ' && (_buffer.Length == 0 || _buffer.EndsWith(' '))) return;
        _buffer += c;
    }

    static void Backspace() { if (_buffer.Length > 0) _buffer = _buffer[..^1]; }

    static void Begin()
    {
        Console.Error.WriteLine("[apocz] editing player name");
        _buffer = PlayerProfile.Current.Name;
        _caps = true;
        _cursor = (1, 0);
        _active = true;
        TextInputEXT.StartTextInput();
    }

    static void End(bool commit)
    {
        _active = false;
        _suppressPad = true;
        TextInputEXT.StopTextInput();
        string name = _buffer.Trim().TrimEnd('.');
        if (commit && name.Length > 0 && name != PlayerProfile.Current.Name) Rename(PlayerProfile.Current.Name, name);
    }

    /// <summary>Applies a new name: profile, the signed-in gamer, the local player, and save copies.</summary>
    static void Rename(string oldName, string newName)
    {
        PlayerProfile.Current.Name = newName;
        PlayerProfile.Current.Save();
        SaveFiles.CarryToName(oldName, newName);
        var setter = typeof(Microsoft.Xna.Framework.GamerServices.Gamer).GetProperty("Gamertag")!.GetSetMethod(nonPublic: true)!;
        foreach (var gamer in Microsoft.Xna.Framework.GamerServices.Gamer.SignedInGamers)
            if (gamer.Gamertag == oldName || gamer.Gamertag.StartsWith(oldName + " (")) setter.Invoke(gamer, [newName + gamer.Gamertag[oldName.Length..]]);
        if (ProfileHooks.LocalPlayerObject() is { } player)
            player.GetType().GetProperty("gamerTag", BindingFlags.Public | BindingFlags.Instance)?.SetValue(player, newName);
        Console.Error.WriteLine($"[apocz] renamed player {oldName} -> {newName}");
    }

    // ---- Drawing (main thread, on the back buffer before Present) --------------------------------

    static SpriteBatch? _batch;
    static Texture2D? _pixel;

    public static void Draw(Game game)
    {
        if (!_active && !ScreenVisible && !PcInput.HasOverlay) return;
        var engine = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "EGEngine");
        var menu = engine?.GetType("EGEngine.Menu");
        if (menu == null || menu.GetField("defaultFont", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) is not SpriteFont font) return;
        var device = game.GraphicsDevice;
        _batch ??= new SpriteBatch(device);
        if (_pixel == null) { _pixel = new Texture2D(device, 1, 1); _pixel.SetData([Color.White]); }
        var viewport = device.Viewport;
        device.Viewport = VirtualScreen.UiViewport(device);   // 1280x720 layout, scaled to the back buffer
        _batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, null, null, null, null, VirtualScreen.UiTransform);

        Texture2D? Button(string name) => menu.GetField(name, BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as Texture2D;
        void Text(string s, Vector2 at, Color c, float scale) => _batch.DrawString(font, s, at, c, 0, Vector2.Zero, scale, SpriteEffects.None, 0);
        void Hint(string button, string label, ref float x, float y)
        {
            if (Button(button) is { } tex) _batch.Draw(tex, new Rectangle((int)x, (int)y, 38, 38), Color.White);
            Text(label, new Vector2(x + 44, y + 4), Color.LightGray, 1.1f);
            x += 44 + font.MeasureString(label).X * 1.1f + 36;
        }

        PcInput.DrawOverlay(_batch, _pixel);
        if (!_active && !ScreenVisible) { }
        else if (!_active)
        {
            // Next to the game's own Back / Navigate prompts.
            float x = 560, y = 634;
            Hint("yButton", "Rename", ref x, y);
        }
        else
        {
            _batch.Draw(_pixel, Panel, new Color(0, 0, 0, 215));
            for (int r = 0; r < Rows.Count; r++)
                for (int k = 0; k < Rows[r].Count; k++)
                {
                    var key = Rows[r][k];
                    bool on = _cursor == (r, k);
                    bool lit = key.Kind == "caps" && _caps;
                    _batch.Draw(_pixel, key.Bounds, on ? new Color(205, 205, 205, 240) : lit ? new Color(90, 90, 90, 230) : new Color(45, 45, 45, 230));
                    string label = key.Kind == "char" && !_caps ? key.Label.ToLowerInvariant() : key.Label;
                    var size = font.MeasureString(label) * 1.1f;
                    Text(label, new Vector2(key.Bounds.Center.X - size.X / 2, key.Bounds.Center.Y - size.Y / 2), on ? Color.Black : Color.LightGray, 1.1f);
                }
            float x = Panel.X + 40, y = Panel.Bottom - 46;
            Hint("aButton", "Type", ref x, y);
            Hint("bButton", "Delete", ref x, y);
            Hint("startButton", "Done", ref x, y);
            Hint("backButton", "Cancel", ref x, y);
        }
        _batch.End();
        device.Viewport = viewport;
    }
}

/// <summary>Save files are named "&lt;player name&gt;_&lt;kind&gt;" (e.g. "Player_LocalStatis").</summary>
public static class SaveFiles
{
    /// <summary>Copies every save of one name to another, skipping any the new name already has.
    /// The originals are left in place. (Used once, for saves made under the old "Stub Gamer" name.)</summary>
    public static void CopyForName(string from, string to)
    {
        string folder = PortPaths.GameSaves;
        if (!Directory.Exists(folder) || from == to) return;
        foreach (var old in Directory.EnumerateFiles(folder, from + "_*"))
        {
            string name = Path.GetFileName(old);
            string target = Path.Combine(folder, to + name[from.Length..]);
            if (File.Exists(target)) continue;
            File.Copy(old, target);
            Console.Error.WriteLine($"[apocz] copied save {name} -> {Path.GetFileName(target)}");
        }
    }

    /// <summary>
    /// Renaming moves the current survivor to the new name: their saves become the new name's saves. Nothing is
    /// deleted: whatever the new name already had, and the old name's files, are moved into
    /// Backups/&lt;time&gt; rename &lt;old&gt; to &lt;new&gt;/ beside the saves folder (outside it, so the game doesn't see them).
    /// </summary>
    public static void CarryToName(string from, string to)
    {
        string folder = PortPaths.GameSaves;
        if (!Directory.Exists(folder) || from == to) return;
        var mine = Directory.GetFiles(folder, from + "_*");
        var theirs = Directory.GetFiles(folder, to + "_*");
        if (mine.Length == 0 && theirs.Length == 0) return;
        string backup = Path.Combine(PortPaths.SaveRoot, "Backups", $"{DateTime.Now:yyyy-MM-dd HH.mm.ss} rename {from} to {to}");
        Directory.CreateDirectory(backup);
        foreach (var file in theirs)
        {
            File.Move(file, Path.Combine(backup, Path.GetFileName(file)));
            Console.Error.WriteLine($"[apocz] backed up {Path.GetFileName(file)} (the name's previous save)");
        }
        foreach (var file in mine)
        {
            string name = Path.GetFileName(file);
            File.Copy(file, Path.Combine(folder, to + name[from.Length..]));
            File.Move(file, Path.Combine(backup, name));
            Console.Error.WriteLine($"[apocz] save {name} -> {to + name[from.Length..]}");
        }
    }
}
