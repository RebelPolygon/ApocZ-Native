using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace ApocZ.Compat;

/// <summary>
/// Text chat on PC, in multiplayer. In the world, Enter or / opens a line at the bottom left; typing goes into it, Enter
/// sends it (if it isn't empty), Escape closes it. While it's open the game gets no input. Lines from everyone,
/// including your own, appear in the game's message list at the top left ("Name: text"), sent by ApocZ.Net.Chat.
/// T isn't used: in the world it throws a knife and accepts team invitations.
/// </summary>
public static class ChatBox
{
    static volatile bool _active;
    static string _buffer = "";
    static readonly ConcurrentQueue<char> Typed = new();
    static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    public static bool Active => _active;

    static ChatBox()
    {
        TextInputEXT.TextInput += c => { if (_active) Typed.Enqueue(c); };
        ApocZ.Net.Chat.Received += Show;
    }

    /// <summary>Makes sure incoming lines are shown even before the chat box is first opened.</summary>
    public static void Init() { }

    /// <summary>Called by PcInput.Frame (main thread) in the world. True while chat has the input.</summary>
    public static bool Frame(KeyboardState keys, KeyboardState last, bool inWorld)
    {
        bool Edge(Keys k) => keys.IsKeyDown(k) && !last.IsKeyDown(k);
        if (!_active)
        {
            if (!inWorld || !ApocZ.Net.Chat.Available) return false;
            if (!Edge(Keys.Enter) && !Edge(Keys.OemQuestion) && !Edge(Keys.Divide)) return false;
            _buffer = "";
            Typed.Clear();
            _active = true;
            TextInputEXT.StartTextInput();
            return true;   // the key that opened chat doesn't also act in the game
        }
        if (!inWorld || !ApocZ.Net.Chat.Available) { Close(); return false; }   // died, paused by the game, left the session

        while (Typed.TryDequeue(out char c))
        {
            if (c == '\b') { if (_buffer.Length > 0) _buffer = _buffer[..^1]; }
            else if (c == '\r') { ApocZ.Net.Chat.Send(_buffer); Close(); return true; }
            else if (c >= ' ' && c != 127 && _buffer.Length < ApocZ.Net.Chat.MaxLength && Printable(c)) _buffer += c;
        }
        if (Edge(Keys.Escape)) { Close(); return true; }
        return true;
    }

    static void Close()
    {
        _active = false;
        TextInputEXT.StopTextInput();
        Typed.Clear();
    }

    // ---- Showing lines (update thread, from NetworkSession.Update) ---------------------------------------------

    static SpriteFont? Font => GameState("EGEngine.Menu")?.GetField("defaultFont", S)?.GetValue(null) as SpriteFont;

    static Type? GameState(string name) =>
        AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "EGEngine")?.GetType(name);

    /// <summary>The game's font has no glyphs beyond its own character set (and would throw on them).</summary>
    static bool Printable(char c) => Font is not { } font || font.Characters.Contains(c);

    static string Clean(string text) => new([.. text.Select(c => Printable(c) ? c : '?')]);

    // ---- The private session's code (main thread, FrameSync.EndFrame) -------------------------------------------

    static string? _shownCode;
    static bool _shownAsHost;

    /// <summary>Tells the player a private session's code when it starts, and again when they become its host (to
    /// invite others).</summary>
    public static void Tick()
    {
        string? code = ApocZ.Net.Privacy.CurrentCode;
        bool host = code != null && ApocZ.Net.Privacy.IsHost;
        if (code != _shownCode || (host && !_shownAsHost))
        {
            if (code != null) Show("Private session", $"code {code}" + (host ? " (share it to invite players)" : ""));
            _shownCode = code;
            _shownAsHost = host;
        }
    }

    static void Show(string sender, string text)
    {
        Console.Error.WriteLine($"[chat] {sender}: {text}");
        try
        {
            GameState("EGEngine.MessagePump")?.GetMethod("AddGamerMessage", S)?
                .Invoke(null, [Clean(sender) + ": ", Clean(text), "", Color.Gold, Color.LightGray]);
        }
        catch (Exception e) { Console.Error.WriteLine("[chat] couldn't show a line: " + e.Message); }
    }

    // ---- Drawing the input line (main thread) ------------------------------------------------------------------

    static SpriteBatch? _batch;
    static Texture2D? _pixel;

    public static void Draw(Game game)
    {
        if (!_active || Font is not { } font) return;
        var device = game.GraphicsDevice;
        _batch ??= new SpriteBatch(device);
        if (_pixel == null) { _pixel = new Texture2D(device, 1, 1); _pixel.SetData([Color.White]); }
        var viewport = device.Viewport;
        device.Viewport = VirtualScreen.UiViewport(device);   // 1280x720 layout, scaled to the back buffer
        _batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, null, null, null, null, VirtualScreen.UiTransform);

        const float scale = 0.9f;
        var box = new Rectangle(118, 512, 760, 34);
        _batch.Draw(_pixel, box, new Color(0, 0, 0, 170));
        string caret = Clock.Elapsed.TotalSeconds % 1 < 0.5 ? "_" : " ";
        string shown = _buffer;
        // Keep the end of a long line in view.
        while (shown.Length > 0 && font.MeasureString("Say: " + shown + "_").X * scale > box.Width - 20) shown = shown[1..];
        var at = new Vector2(box.X + 10, box.Y + 4);
        _batch.DrawString(font, "Say: ", at, Color.Gold, 0, Vector2.Zero, scale, SpriteEffects.None, 0);
        at.X += font.MeasureString("Say: ").X * scale;
        _batch.DrawString(font, shown + caret, at, Color.White, 0, Vector2.Zero, scale, SpriteEffects.None, 0);
        if (ApocZ.Net.Privacy.CurrentCode is { } code)
            _batch.DrawString(font, $"Private session: code {code}", new Vector2(box.X + 10, box.Y - 26), Color.Gray, 0, Vector2.Zero, 0.75f, SpriteEffects.None, 0);
        _batch.End();
        device.Viewport = viewport;
    }
}
