using System.Runtime.InteropServices;
using ApocZ.Installer;
using static SDL3.SDL;

namespace ApocZ.Launcher;

/// <summary>
/// The first-run screen: shown when the game isn't installed yet. It asks for the player's copy of the game (dropped
/// on the window, or picked in the system's file dialog), installs it with progress, and then starts the game.
///
/// It runs before any game content exists, so it uses plain SDL (a renderer and SDL's built-in text) rather than FNA
/// or the game's fonts. The game itself starts in a fresh process afterwards.
/// </summary>
static class SetupScreen
{
    const int W = 640, H = 360;   // logical size, scaled to the window
    enum State { Waiting, Installing, Failed, Done }

    static volatile State _state = State.Waiting;
    static volatile string? _picked;
    static readonly object Lock = new();
    static readonly List<string> Log = [];
    static string _error = "";
    static SDL_DialogFileCallback? _callback;   // kept alive while the dialog is open

    public enum Result { Installed, Closed, NoWindow }

    /// <summary>Runs the screen until the game is installed or the player closes it.</summary>
    public static Result Run(string runtimeDir)
    {
        if (!SDL_Init(SDL_InitFlags.SDL_INIT_VIDEO)) return Result.NoWindow;
        IntPtr window = SDL_CreateWindow("ApocZ Native", 1280, 720, SDL_WindowFlags.SDL_WINDOW_RESIZABLE);
        IntPtr renderer = window == IntPtr.Zero ? IntPtr.Zero : SDL_CreateRenderer(window, null!);
        if (renderer == IntPtr.Zero) { SDL_Quit(); return Result.NoWindow; }
        SDL_SetRenderLogicalPresentation(renderer, W, H, SDL_RendererLogicalPresentation.SDL_LOGICAL_PRESENTATION_LETTERBOX);
        SDL_SetRenderVSync(renderer, 1);

        bool quit = false;
        double doneAt = 0;
        // Developer aid: APOCZ_SETUP_DROP=<path> acts as if that file were dropped on the window (after 2 s).
        string? scripted = Environment.GetEnvironmentVariable("APOCZ_SETUP_DROP");
        long scriptAt = Environment.TickCount64 + 2000;
        while (!quit)
        {
            while (SDL_PollEvent(out var e))
            {
                switch ((SDL_EventType)e.type)
                {
                    case SDL_EventType.SDL_EVENT_QUIT:
                    case SDL_EventType.SDL_EVENT_WINDOW_CLOSE_REQUESTED:
                        quit = true;
                        break;
                    case SDL_EventType.SDL_EVENT_DROP_FILE:
                        unsafe { if (e.drop.data != null) Start(Marshal.PtrToStringUTF8((IntPtr)e.drop.data)!, runtimeDir); }
                        break;
                    case SDL_EventType.SDL_EVENT_KEY_DOWN:
                        if (e.key.scancode == SDL_Scancode.SDL_SCANCODE_ESCAPE) quit = true;
                        else if (e.key.scancode is SDL_Scancode.SDL_SCANCODE_RETURN or SDL_Scancode.SDL_SCANCODE_KP_ENTER or SDL_Scancode.SDL_SCANCODE_SPACE)
                            Choose(window);
                        break;
                    case SDL_EventType.SDL_EVENT_MOUSE_BUTTON_DOWN:
                        Choose(window);
                        break;
                }
            }
            if (_picked is { } path) { _picked = null; Start(path, runtimeDir); }
            if (scripted != null && Environment.TickCount64 > scriptAt) { Start(scripted, runtimeDir); scripted = null; }
            if (_state == State.Done)
            {
                if (doneAt == 0) doneAt = Environment.TickCount64;
                else if (Environment.TickCount64 - doneAt > 1500) break;   // let "Installed" show for a moment
            }
            Draw(renderer);
            SDL_Delay(16);
        }

        SDL_DestroyRenderer(renderer);
        SDL_DestroyWindow(window);
        SDL_Quit();
        return _state == State.Done ? Result.Installed : Result.Closed;
    }

    /// <summary>Opens the system's file dialog (when nothing is being installed).</summary>
    static void Choose(IntPtr window)
    {
        if (_state is State.Installing or State.Done) return;
        _callback ??= (_, list, _) =>
        {
            if (list == IntPtr.Zero) return;   // an error
            IntPtr first = Marshal.ReadIntPtr(list);
            if (first != IntPtr.Zero) _picked = Marshal.PtrToStringUTF8(first);   // null: cancelled
        };
        SDL_ShowOpenFileDialog(_callback, IntPtr.Zero, window, null!, 0, null!, false);
    }

    /// <summary>Installs <paramref name="source"/> on a worker thread.</summary>
    static void Start(string source, string runtimeDir)
    {
        if (_state is State.Installing or State.Done) return;
        lock (Lock) { Log.Clear(); _error = ""; }
        _state = State.Installing;
        new Thread(() =>
        {
            using var file = OpenLog(runtimeDir);
            void Write(string line)
            {
                lock (Lock) { Log.Add(line); if (Log.Count > 200) Log.RemoveAt(0); }
                file?.WriteLine(line);
                Console.WriteLine(line);
            }
            try
            {
                if (!File.Exists(source) && !Directory.Exists(source)) throw new FileNotFoundException("That file doesn't exist.");
                GameInstaller.Install(source, runtimeDir, Write);
                _state = State.Done;
            }
            catch (Exception ex)
            {
                Write("Failed: " + ex);
                lock (Lock) _error = Friendly(ex);
                _state = State.Failed;
            }
        }) { IsBackground = true, Name = "Install" }.Start();
    }

    static StreamWriter? OpenLog(string runtimeDir)
    {
        try { return new StreamWriter(Path.Combine(runtimeDir, "install.log")) { AutoFlush = true }; }
        catch (Exception) { return null; }
    }

    static string Friendly(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "This folder can't be written to. Move ApocZ Native to a folder you own (not Program Files) and try again.",
        EndOfStreamException or InvalidDataException when ex is EndOfStreamException || ex.Message.Contains("STFS") =>
            "That isn't an Xbox 360 game package. Choose the file from the 584E07D2 folder on your USB drive.",
        InvalidDataException when ex.Message.Contains("ApocZ") => "That package isn't ApocZ. Choose the ApocZ file (about 160 MB) from the 584E07D2 folder.",
        FileNotFoundException => ex.Message,
        _ => ex.Message,
    };

    // ---- Drawing --------------------------------------------------------------------------------------------------

    static void Draw(IntPtr r)
    {
        SDL_SetRenderDrawColor(r, 0, 0, 0, 255);
        SDL_RenderClear(r);
        Text(r, 2, "ApocZ Native", 40, 230, 230, 230);

        switch (_state)
        {
            case State.Waiting:
            case State.Failed:
                Lines(r, 80, 200, 200, 200,
                    "ApocZ isn't installed yet. ApocZ Native contains no game data:",
                    "it needs your own copy of the game, copied off your Xbox 360",
                    "to a USB drive (see the Quick start in README.md).");
                Lines(r, 150, 255, 255, 255,
                    "Drop the game file onto this window,",
                    "or press Enter or click to choose it.");
                if (_state == State.Failed)
                {
                    string error; lock (Lock) error = _error;
                    Lines(r, 210, 235, 90, 90, Wrap(error, 70));
                    Lines(r, 300, 140, 140, 140, "Details are in install.log, next to ApocZ Native.");
                }
                Lines(r, 330, 110, 110, 110, "Esc quits.");
                string version = "v" + ApocZ.Compat.Release.Version;
                SDL_SetRenderDrawColor(r, 80, 80, 80, 255);
                SDL_RenderDebugText(r, W - 8 - version.Length * 8, H - 14, version);
                break;
            case State.Installing:
                Lines(r, 80, 255, 255, 255, "Installing" + new string('.', (int)(Environment.TickCount64 / 400 % 4)));
                string[] tail; lock (Lock) tail = Log.TakeLast(14).Select(l => l.Length > 76 ? l[..73] + "..." : l).ToArray();
                float y = 110;
                foreach (var line in tail) { SDL_SetRenderDrawColor(r, 150, 150, 150, 255); SDL_RenderDebugText(r, 16, y, line); y += 14; }
                break;
            case State.Done:
                Lines(r, 80, 120, 220, 120, "Installed. Starting the game...");
                break;
        }
        SDL_RenderPresent(r);
    }

    /// <summary>Lines of text (SDL's 8x8 font) from <paramref name="y"/>, 14 pixels apart, centred.</summary>
    static void Lines(IntPtr r, float y, byte red, byte green, byte blue, params string[] lines)
    {
        foreach (var line in lines) { Text(r, 1, line, y, red, green, blue); y += 14; }
    }

    static void Text(IntPtr r, float scale, string text, float y, byte red, byte green, byte blue)
    {
        SDL_SetRenderDrawColor(r, red, green, blue, 255);
        SDL_SetRenderScale(r, scale, scale);
        float x = (W / scale - text.Length * 8) / 2;
        SDL_RenderDebugText(r, x, y / scale, text);
        SDL_SetRenderScale(r, 1, 1);
    }

    static string[] Wrap(string text, int width)
    {
        var lines = new List<string>();
        var line = "";
        foreach (var word in text.Split(' '))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > width) { lines.Add(line); line = ""; }
            line = line.Length == 0 ? word : line + " " + word;
        }
        if (line.Length > 0) lines.Add(line);
        return [.. lines.Take(5)];
    }
}
