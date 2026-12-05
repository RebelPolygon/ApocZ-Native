using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace ApocZ.Compat;

/// <summary>
/// Joining by address or code, and private sessions. The Multiplayer menu gets two entries under "Create Session":
/// - "Create Private Session": creates the session the same way, but private (ApocZ.Net.Privacy): hidden from
///   everyone's list, joined with its code.
/// - "Add Address": a line to type a host ("192.168.1.20", "friend.example.org" or "1.2.3.4:31416"), or a private
///   session's code ("ZK4-91P"). Enter saves an address (settings.json, Network.Addresses; codes are kept for this run
///   only) and looks for sessions there at once; they then show in the session list and join the same way.
/// Escape or the right mouse button cancels. APOCZ_JOIN="host[:port],..." adds addresses for one run.
/// </summary>
public static class AddressPrompt
{
    static volatile bool _active, _requested;
    static string _buffer = "", _error = "";
    static readonly System.Collections.Concurrent.ConcurrentQueue<char> Typed = new();
    static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    static object? _menu;
    static double _refreshAt1 = -1, _refreshAt2 = -1;
    const BindingFlags Inst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    const BindingFlags Stat = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    public static bool Active => _active;

    static AddressPrompt()
    {
        TextInputEXT.TextInput += c => { if (_active) Typed.Enqueue(c); };
    }

    /// <summary>At game start: the saved addresses, plus any in APOCZ_JOIN.</summary>
    public static void LoadAddresses()
    {
        var addresses = PortSettings.Current.Network.Addresses.ToList();
        if (Environment.GetEnvironmentVariable("APOCZ_JOIN") is { Length: > 0 } join)
            addresses.AddRange(join.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        ApocZ.Net.Direct.Set(addresses);
        // Developer aid: APOCZ_PRIVATE=<code>: with APOCZ_NET_AUTO=host, host a private session with that code;
        // otherwise know the code, as if it had been typed into Add Address.
        if (Environment.GetEnvironmentVariable("APOCZ_PRIVATE") is { Length: > 0 } code)
        {
            if (Environment.GetEnvironmentVariable("APOCZ_NET_AUTO") == "host") { ApocZ.Net.Privacy.TestCode = code; ApocZ.Net.Privacy.CreateNextPrivate = true; }
            else ApocZ.Net.Privacy.Add(code);
        }
        if (ApocZ.Net.Direct.Addresses.Count > 0) Console.Error.WriteLine("[apocz] looking for sessions at " + string.Join(", ", ApocZ.Net.Direct.Addresses));
    }

    // ---- The menu entry (update thread, from the end of XBoxLiveMenu.SetupMenuEntries) --------------------------

    public static void AddEntry(object menu)
    {
        try
        {
            if (menu.GetType().GetField("menuEntryList", Inst)?.GetValue(menu) is not System.Collections.IList list || list.Count == 0) return;
            var create = list[0]!;   // "Create Session"
            Insert(menu, list, 1, "Create Private Session", Expression.Call(typeof(AddressPrompt).GetMethod(nameof(CreatePrivate), Stat)!,
                Expression.Constant(create, typeof(object))));
            Insert(menu, list, 2, "Add Address", Expression.Call(typeof(AddressPrompt).GetMethod(nameof(Open), Stat)!,
                Expression.Constant(menu, typeof(object))));
        }
        catch (Exception e) { Console.Error.WriteLine("[apocz] could not add the Multiplayer entries: " + (e.InnerException?.Message ?? e.Message)); }
    }

    /// <summary>Inserts a menu entry like the game's own at <paramref name="index"/>, moving the ones below down.</summary>
    static void Insert(object menu, System.Collections.IList list, int index, string text, Expression action)
    {
        var t = list[0]!.GetType();
        if (list.Cast<object>().Any(e => t.GetField("text", Inst)?.GetValue(e) as string == text)) return;
        var set = t.GetMethods(Inst).Single(m => m.Name == "Set" && m.GetParameters() is { Length: 5 } p && p[0].ParameterType == typeof(string) && p[1].ParameterType.IsEnum);
        var ps = set.GetParameters();
        var position = t.GetField("position", Inst)!;
        var first = (Vector2)position.GetValue(list[0])!;
        float step = Convert.ToSingle(t.GetField("textHeight", Inst)!.GetValue(list[0])) * 0.9f;
        var content = AppDomain.CurrentDomain.GetAssemblies().First(a => a.GetName().Name == "EGEngine").GetType("EGEngine.EndGameEngine")!.GetField("GameAssetMgr", Stat)!.GetValue(null);
        var handler = Expression.Lambda(ps[3].ParameterType, action, Expression.Parameter(typeof(object)), Expression.Parameter(t)).Compile();
        var entry = Activator.CreateInstance(t)!;
        set.Invoke(entry, [text, Enum.Parse(ps[1].ParameterType, "Left"), first + new Vector2(0, step * index), handler, content]);
        t.GetField("isSelected", Inst)!.SetValue(entry, false);
        list.Insert(index, entry);
        for (int i = index + 1; i < list.Count; i++) position.SetValue(list[i], (Vector2)position.GetValue(list[i])! + new Vector2(0, step));
    }

    /// <summary>"Create Private Session": the game's own "Create Session", with the session made private.</summary>
    static void CreatePrivate(object createEntry)
    {
        ApocZ.Net.Privacy.CreateNextPrivate = true;
        try { createEntry.GetType().GetMethod("TrySelected", Inst)!.Invoke(createEntry, null); }
        catch (Exception e) { ApocZ.Net.Privacy.CreateNextPrivate = false; Console.Error.WriteLine("[apocz] couldn't create a private session: " + (e.InnerException?.Message ?? e.Message)); }
    }

    static void Open(object menu)
    {
        _menu = menu;
        _requested = true;
    }

    // ---- Input (main thread, from PcInput.Frame) ------------------------------------------------------------------

    /// <summary>True while the prompt has the input.</summary>
    public static bool Frame(KeyboardState keys, KeyboardState last, bool rightClick)
    {
        double now = Clock.Elapsed.TotalSeconds;
        if (_refreshAt1 > 0 && now > _refreshAt1) { _refreshAt1 = -1; RefreshList(); }
        if (_refreshAt2 > 0 && now > _refreshAt2) { _refreshAt2 = -1; RefreshList(); }
        if (!_active)
        {
            if (!_requested) return false;
            _requested = false;
            _buffer = "";
            _error = "";
            Typed.Clear();
            _active = true;
            TextInputEXT.StartTextInput();
            return true;
        }
        while (Typed.TryDequeue(out char c))
        {
            if (c == '\b') { if (_buffer.Length > 0) _buffer = _buffer[..^1]; }
            else if (c == '\r') { Submit(); return true; }
            else if (c > ' ' && c < 127 && _buffer.Length < 80) _buffer += c;
        }
        if ((keys.IsKeyDown(Keys.Escape) && !last.IsKeyDown(Keys.Escape)) || rightClick) Close();
        return true;
    }

    static void Submit()
    {
        string address = _buffer.Trim();
        if (address.Length == 0) { Close(); return; }
        if (ApocZ.Net.Privacy.Add(address))
        {
            Console.Error.WriteLine($"[apocz] looking for the private session {ApocZ.Net.Privacy.Format(ApocZ.Net.Privacy.Normalize(address)!)}");
            RefreshSoon();
            Close();
            return;
        }
        if (!ApocZ.Net.Direct.Add(address)) { _error = "That isn't an address (a host or IP, optionally :port) or a code"; return; }
        var saved = PortSettings.Current.Network.Addresses;
        if (!saved.Contains(address, StringComparer.OrdinalIgnoreCase)) { saved.Add(address); PortSettings.Current.Save(); }
        Console.Error.WriteLine($"[apocz] added address {address}");
        ApocZ.Net.Direct.QueryNow();
        RefreshSoon();
        Close();
    }

    static void RefreshSoon()
    {
        double now = Clock.Elapsed.TotalSeconds;
        _refreshAt1 = now + 0.4;   // the list re-reads what was found shortly after asking
        _refreshAt2 = now + 1.5;
    }

    static void Close()
    {
        _active = false;
        TextInputEXT.StopTextInput();
        Typed.Clear();
    }

    /// <summary>Makes the Multiplayer menu fetch its session list on its next update.</summary>
    static void RefreshList()
    {
        if (_menu?.GetType().GetField("AvailableNetworkUpdate", Inst) is { } f) f.SetValue(_menu, 10.5f);
    }

    // ---- Drawing (main thread) --------------------------------------------------------------------------------

    static SpriteBatch? _batch;
    static Texture2D? _pixel;

    public static void Draw(Game game)
    {
        if (!_active) return;
        var engine = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "EGEngine");
        if (engine?.GetType("EGEngine.Menu")?.GetField("defaultFont", Stat)?.GetValue(null) is not SpriteFont font) return;
        var device = game.GraphicsDevice;
        _batch ??= new SpriteBatch(device);
        if (_pixel == null) { _pixel = new Texture2D(device, 1, 1); _pixel.SetData([Color.White]); }
        var viewport = device.Viewport;
        device.Viewport = VirtualScreen.UiViewport(device);
        _batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, null, null, null, null, VirtualScreen.UiTransform);
        var box = new Rectangle(240, 270, 800, 170);
        _batch.Draw(_pixel, new Rectangle(0, 0, 1280, 720), new Color(0, 0, 0, 150));
        _batch.Draw(_pixel, box, new Color(0, 0, 0, 230));
        void Text(string s, float x, float y, Color c, float scale) => _batch.DrawString(font, s, new Vector2(x, y), c, 0, Vector2.Zero, scale, SpriteEffects.None, 0);
        Text("Add an address or a private code", box.X + 24, box.Y + 16, Color.White, 1.1f);
        Text("An IP or host name (with :port if it isn't 31416), or a code like ZK4-91P", box.X + 24, box.Y + 52, Color.LightGray, 0.8f);
        _batch.Draw(_pixel, new Rectangle(box.X + 24, box.Y + 82, box.Width - 48, 34), new Color(60, 60, 60, 255));
        string caret = Clock.Elapsed.TotalSeconds % 1 < 0.5 ? "_" : " ";
        Text(_buffer + caret, box.X + 32, box.Y + 86, Color.White, 0.95f);
        Text(_error.Length > 0 ? _error : "Enter to add  -  Esc to cancel", box.X + 24, box.Y + 128, _error.Length > 0 ? Color.OrangeRed : Color.Gray, 0.8f);
        _batch.End();
        device.Viewport = viewport;
    }
}
