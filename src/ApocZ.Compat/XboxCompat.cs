using System.Buffers.Binary;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace ApocZ.Compat;

/// <summary>Stand-ins for .NET Compact Framework (Xbox 360) members that desktop .NET lacks.
/// The installer's relinker rewrites calls in the game's assemblies to point here.</summary>
public static class XboxThread
{
    /// <summary>Replaces Thread.SetProcessorAffinity (Xbox-only). Desktop schedulers do this better; no-op.</summary>
    public static void SetProcessorAffinity(Thread thread, int[] hardwareThreads) { }

    // The game's simulation and ragdoll threads busy-wait (on the Xbox each had a hardware thread to itself),
    // keeping two cores at 100%. The relinker makes their "nothing to do yet" branches wait here instead:
    // the simulation until a frame has been drawn (which frees a slot in its queue), the ragdoll thread until
    // the simulation has stepped. The timeout only bounds a missed signal; it doesn't pace anything.
    static readonly AutoResetEvent FrameDrawn = new(false), SimStepped = new(false);
    const int IdleTimeoutMs = 5;

    public static void IdleUntilFrameDrawn() => FrameDrawn.WaitOne(IdleTimeoutMs);
    public static void IdleUntilSimStepped() => SimStepped.WaitOne(IdleTimeoutMs);
    public static void SignalFrameDrawn() => FrameDrawn.Set();
    public static void SignalSimStepped() => SimStepped.Set();
}

/// <summary>File access for paths written for the Xbox: backslash separators and a case-insensitive file system.</summary>
public static class XboxFile
{
    public static FileStream OpenRead(string path) => File.OpenRead(Resolve(path));

    public static string Resolve(string path)
    {
        string normalized = path.Replace('\\', Path.DirectorySeparatorChar);
        if (File.Exists(normalized) || OperatingSystem.IsWindows())
            return normalized;

        string current = Path.IsPathRooted(normalized) ? Path.GetPathRoot(normalized)! : ".";
        foreach (string part in normalized[(Path.IsPathRooted(normalized) ? current.Length : 0)..]
                     .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(current, part);
            if (!Path.Exists(candidate) && Directory.Exists(current))
            {
                candidate = Directory.EnumerateFileSystemEntries(current)
                    .FirstOrDefault(e => string.Equals(Path.GetFileName(e), part, StringComparison.OrdinalIgnoreCase))
                    ?? candidate;
            }
            current = candidate;
        }
        return current;
    }
}

/// <summary>
/// Byte-order helpers. Some of the game's own data files were written in the Xbox 360's
/// big-endian order and read by copying bytes straight into memory, which only works on a
/// big-endian CPU. The relinker swaps those readers' bodies for these.
/// Signatures mirror the game's helpers: copy from <c>data</c> into <c>value</c>, return the advanced pointer.
/// </summary>
public static unsafe class BigEndian
{
    public static byte* ReadShort(byte* data, short* value)
    {
        *value = BinaryPrimitives.ReadInt16BigEndian(new ReadOnlySpan<byte>(data, 2));
        return data + 2;
    }

    public static byte* ReadUShort(byte* data, ushort* value)
    {
        *value = BinaryPrimitives.ReadUInt16BigEndian(new ReadOnlySpan<byte>(data, 2));
        return data + 2;
    }

    public static byte* ReadInt(byte* data, int* value)
    {
        *value = BinaryPrimitives.ReadInt32BigEndian(new ReadOnlySpan<byte>(data, 4));
        return data + 4;
    }

    public static byte* ReadUInt(byte* data, uint* value)
    {
        *value = BinaryPrimitives.ReadUInt32BigEndian(new ReadOnlySpan<byte>(data, 4));
        return data + 4;
    }

    public static byte* ReadFloat(byte* data, float* value)
    {
        *value = BinaryPrimitives.ReadSingleBigEndian(new ReadOnlySpan<byte>(data, 4));
        return data + 4;
    }
}

/// <summary>
/// Viewport.TitleSafeArea as the game saw it on the Xbox 360. On a TV the edges of the picture can be
/// hidden by overscan, so the Xbox reported an inset "title safe" rectangle; on PC, XNA and FNA return
/// the whole viewport. The game lays out all of its UI from this value (text at the bottom of the
/// title screen sat 24px above it), so without the inset parts of the UI fall off the screen.
/// </summary>
public static class XboxViewport
{
    /// <summary>Fraction of the viewport kept as the border on each side. Microsoft's Xbox 360 guidance
    /// is to keep important text inside the inner 80% of the screen.</summary>
    public static float Border = 0.1f;

    public static Rectangle TitleSafeArea(ref Viewport viewport)
    {
        int dx = (int)(viewport.Width * Border), dy = (int)(viewport.Height * Border);
        return new Rectangle(viewport.X + dx, viewport.Y + dy, viewport.Width - 2 * dx, viewport.Height - 2 * dy);
    }

    /// <summary>The whole viewport. The pause menus' darkened backgrounds use this instead of the title-safe
    /// box (which only mattered for TVs that cropped the picture); their text stays in the safe area.</summary>
    public static Rectangle FullArea(ref Viewport viewport) => viewport.Bounds;
}

/// <summary>Runtime behaviour this port adds on top of the original game. The relinker calls OnGameCreated
/// at the end of the engine's Game constructor (EGEngine.EndGameEngine), on the main thread.</summary>
public static class GameHooks
{
    public static event Action<Game>? GameCreated;
    /// <summary>The engine's Game, once constructed.</summary>
    public static Game? Current { get; private set; }
    /// <summary>Each frame just before it's presented, after this port's overlays (developer frame capture).</summary>
    public static event Action<Game>? BeforePresent;

    /// <summary>Replaces Game.EndDraw (the relinker adds an EndDraw override to the engine that calls this).
    /// FNA's default presents the back buffer 1:1, so a larger window shows the frame in its top-left corner.
    /// This scales it to the window instead, keeping its aspect ratio (black bars where shapes differ).</summary>
    public static void EndDraw(Game game)
    {
        PcInput.Frame(game);
        PcInput.UpdateGlyphs(game);
        NameEditor.Draw(game);
        ChatBox.Draw(game);
        VoiceChat.Draw(game);
        AddressPrompt.Draw(game);
        GameTrace.Frame();
        PcInput.DrawSettings(game);
        BeforePresent?.Invoke(game);
        PerfStats.Frame(game);
        DrawDistance.Frame();
        Shadows.Frame();
        XboxThread.SignalFrameDrawn();
        var device = game.GraphicsDevice;
        var pp = device.PresentationParameters;
        var (ww, wh) = _windowPixels;
        if (ww <= 0 || wh <= 0 || (ww == pp.BackBufferWidth && wh == pp.BackBufferHeight))
        {
            device.Present();
            FrameSync.EndFrame(game);
            return;
        }
        float scale = Math.Min((float)ww / pp.BackBufferWidth, (float)wh / pp.BackBufferHeight);
        int w = (int)(pp.BackBufferWidth * scale), h = (int)(pp.BackBufferHeight * scale);
        var source = new Rectangle(0, 0, pp.BackBufferWidth, pp.BackBufferHeight);
        var destination = new Rectangle((ww - w) / 2, (wh - h) / 2, w, h);
        device.Present(source, destination, IntPtr.Zero);
        FrameSync.EndFrame(game);   // frame pacing; output/3D resolution and vsync changes
    }

    static (int W, int H) _windowPixels;

    /// <summary>The window's client size in pixels.</summary>
    internal static (int W, int H) WindowPixels => _windowPixels;

    /// <summary>Window size in pixels (not points, which differ under display scaling), updated on resize.
    /// Uses FNA's own conversion, FNAPlatform.ScaleForWindow, which is public on an internal class.</summary>
    static void TrackWindowPixels(Game game)
    {
        var scaleField = typeof(Game).Assembly.GetType("Microsoft.Xna.Framework.FNAPlatform")
            ?.GetField("ScaleForWindow", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        void Update()
        {
            var b = game.Window.ClientBounds;
            object?[] args = [game.Window.Handle, true, b.Width, b.Height];
            try { if (scaleField?.GetValue(null) is Delegate scale) scale.DynamicInvoke(args); }
            catch (Exception e) { Console.Error.WriteLine($"[apocz] window pixel size: {e.InnerException?.Message ?? e.Message}"); }
            _windowPixels = ((int)args[2]!, (int)args[3]!);
        }
        Update();
        game.Window.ClientSizeChanged += (_, _) => Update();
    }

    /// <summary>FNA's GraphicsDeviceManager resizes the back buffer to match the window whenever the window
    /// is resized. The engine assumes its startup resolution (render targets, cached viewports), so a resize
    /// broke its layout. Detach that handler; EndDraw scales the fixed-size frame to the window instead.</summary>
    static void KeepBackBufferSizeOnResize(Game game)
    {
        if (game.Services.GetService(typeof(IGraphicsDeviceManager)) is not GraphicsDeviceManager gdm) return;
        var handler = typeof(GraphicsDeviceManager).GetMethod("INTERNAL_OnClientSizeChanged",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        if (handler == null) { Console.Error.WriteLine("[apocz] FNA resize handler not found; window resizing may misbehave"); return; }
        game.Window.ClientSizeChanged -= (EventHandler<EventArgs>)Delegate.CreateDelegate(typeof(EventHandler<EventArgs>), gdm, handler);
    }

    /// <summary>Gamer services sign in one local profile; give it the player's chosen name (profile.json). The game
    /// uses the gamertag on screen, in save file names and as the name other players see.</summary>
    static void UsePlayerName()
    {
        var setter = typeof(Microsoft.Xna.Framework.GamerServices.Gamer).GetProperty("Gamertag")!.GetSetMethod(nonPublic: true)!;
        Microsoft.Xna.Framework.GamerServices.SignedInGamer.SignedIn += (_, e) =>
        {
            var gamer = e.Gamer;
            string name = PlayerProfile.Current.Name;
            setter.Invoke(gamer, [gamer.PlayerIndex == PlayerIndex.One ? name : $"{name} ({(int)gamer.PlayerIndex})"]);
        };
    }

    /// <summary>Start of the game's error screen (ErrorReporting.ExceptionGame): writes the error to stderr and
    /// crash.log, which the error screen alone wouldn't.</summary>
    /// <summary>The game's assemblies have no debug symbols, so their stack frames carry no line numbers; the IL offset
    /// of each frame still pinpoints the instruction (look it up in an IL dump of the relinked dll).</summary>
    public static string IlOffsets(Exception e)
    {
        var sb = new System.Text.StringBuilder("IL offsets:\n");
        for (var x = e; x != null; x = x.InnerException)
            foreach (var f in new System.Diagnostics.StackTrace(x, false).GetFrames())
                if (f.GetMethod() is { } m) sb.Append($"   {m.DeclaringType?.FullName}.{m.Name} IL_{f.GetILOffset():X4}\n");
        return sb.ToString();
    }

    public static void OnErrorScreen(Exception? error)
    {
        string report = $"ApocZ-Native error screen, {DateTimeOffset.Now:u}\n\nThe game stopped with this error:\n{error?.ToString() ?? "(none recorded)"}\n" +
                        (error != null ? IlOffsets(error) : "");
        Console.Error.WriteLine("\n[apocz] " + report);
        try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "crash.log"), report); } catch (Exception) { }
    }

    public static void OnGameCreated(Game game)
    {
        Current = game;
        ChatBox.Init();
        AddressPrompt.LoadAddresses();
        // Let the window be resized and maximised. The game keeps rendering at its own resolution;
        // EndDraw (below) scales the finished frame to the window.
        game.Window.AllowUserResizing = true;
        KeepBackBufferSizeOnResize(game);
        TrackWindowPixels(game);
        VirtualScreen.OnGameCreated(game);
        UsePlayerName();
        InputHooks.Attach(game);
        GameCreated?.Invoke(game);
    }
}
