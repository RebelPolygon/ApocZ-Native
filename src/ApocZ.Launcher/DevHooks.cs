using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace ApocZ.Launcher;

/// <summary>
/// Developer aids, enabled by environment variables:
///   APOCZ_TRACE_DISPOSE=1      log a stack trace whenever an Effect is disposed
///   APOCZ_SCREENSHOT_DIR=path  save the last presented frame to path/frame-NNN-<time>.png every 3 seconds
///                              (APOCZ_SCREENSHOT_EVERY=seconds to change the interval)
///   APOCZ_TRACE_EXCEPTIONS=1   print every exception when it is thrown (including ones the game catches)
///   APOCZ_TELEPORT="45:Prosetin00"  after 45 s, move player one above the centre of that world area
///                              ("45:x,y,z" for a position; ":yaw:pitch" after either sets the view;
///                              several separated by ";")
///   APOCZ_SUN_ANGLE="40:4.71"  from 40 s on, hold LevelOutside.SunAngle (radians) at that value
///                              (sin < 0 is night; 4.71 is midnight, 1.57 midday)
/// Both attach to the engine's static Game/GraphicsDeviceManager once they exist.
/// </summary>
static class DevHooks
{
    public static void Start(Assembly engine)
    {
        if (Environment.GetEnvironmentVariable("APOCZ_TRACE_EXCEPTIONS") == "1")
            AppDomain.CurrentDomain.FirstChanceException += (_, e) => Console.Error.WriteLine(
                $"[exception] {e.Exception.GetType().FullName}: {e.Exception.Message} (thread {Environment.CurrentManagedThreadId})\n{Environment.StackTrace}");

        if (Environment.GetEnvironmentVariable("APOCZ_TELEPORT") is { } teleport) foreach (var t in teleport.Split(';')) StartTeleport(engine, t);
        if (Environment.GetEnvironmentVariable("APOCZ_SUN_ANGLE") is { } sun) StartSunHold(engine, sun);

        bool traceDispose = Environment.GetEnvironmentVariable("APOCZ_TRACE_DISPOSE") == "1";
        string? shotDir = Environment.GetEnvironmentVariable("APOCZ_SCREENSHOT_DIR");
        if (!traceDispose && shotDir == null) return;

        var engineType = engine.GetType("EGEngine.EndGameEngine")!;
        var graphicsField = engineType.GetField("GraphicMgr", BindingFlags.Public | BindingFlags.Static)!;
        var gameField = engineType.GetField("EGEGame", BindingFlags.Public | BindingFlags.Static)!;

        new Thread(() =>
        {
            GraphicsDevice? device = null;
            while (device == null)
            {
                Thread.Sleep(5);
                device = (graphicsField.GetValue(null) as GraphicsDeviceManager)?.GraphicsDevice;
            }
            if (traceDispose)
            {
                device.ResourceCreated += (_, e) =>
                {
                    if (e.Resource is Effect fx)
                        fx.Disposing += (_, _) => Console.Error.WriteLine(
                            $"[trace] Effect disposed (thread {Environment.CurrentManagedThreadId}):\n{Environment.StackTrace}");
                };
                Console.Error.WriteLine("[trace] watching effect disposal");
            }
            if (shotDir != null)
            {
                Game? game = null;
                while (game == null) { Thread.Sleep(5); game = gameField.GetValue(null) as Game; }
                Directory.CreateDirectory(shotDir);
                var capture = new FrameCapture(shotDir);
                ApocZ.Compat.GameHooks.BeforePresent += capture.Capture;
                Console.Error.WriteLine($"[dev] capturing frames to {shotDir}");
            }
        }) { IsBackground = true }.Start();
    }

    static void StartSunHold(Assembly engine, string spec)
    {
        var parts = spec.Split(':');
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        double at = double.Parse(parts[0], inv);
        float angle = float.Parse(parts[1], inv);
        var field = engine.GetType("EGEngine.LevelOutside")!.GetField("SunAngle", BindingFlags.Public | BindingFlags.Static)!;
        new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromSeconds(at));
            Console.Error.WriteLine($"[dev] holding sun angle at {angle} (was {field.GetValue(null)})");
            while (true) { field.SetValue(null, angle); Thread.Sleep(20); }
        }) { IsBackground = true }.Start();
    }

    /// <summary>APOCZ_TELEPORT="45:Prosetin00" moves player one above the centre of that world area after 45 s;
    /// "45:31500,8000,1100" to a position. An optional ":yaw:pitch" (degrees) after either sets where the
    /// player looks, for repeatable views (e.g. comparing frames).</summary>
    static void StartTeleport(Assembly engine, string spec)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var parts = spec.Split(':');
        double at = double.Parse(parts[0], inv);
        string where = parts[1];
        float? yaw = parts.Length > 2 ? float.Parse(parts[2], inv) : null, pitch = parts.Length > 3 ? float.Parse(parts[3], inv) : null;
        new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromSeconds(at));
            const BindingFlags S = BindingFlags.Public | BindingFlags.Static, I = BindingFlags.Public | BindingFlags.Instance;
            Vector3 target;
            if (where.Split(',') is { Length: 3 } xyz)
                target = new Vector3(float.Parse(xyz[0], inv), float.Parse(xyz[1], inv), float.Parse(xyz[2], inv));
            else
            {
                var game = AppDomain.CurrentDomain.GetAssemblies().First(a => a.GetName().Name == "ApocZ");
                var areas = game.GetType("GameEngine.SimpleZombieAI")!.GetField("MobileHomeParks", S)!.GetValue(null) as System.Collections.IEnumerable;
                object? area = areas?.Cast<object>().FirstOrDefault(a => (string?)a.GetType().GetField("Name", I)!.GetValue(a) == where);
                if (area == null)
                {
                    Console.Error.WriteLine($"[dev] teleport: area {where} not found; known: " +
                        string.Join(", ", areas?.Cast<object>().Select(a => a.GetType().GetField("Name", I)!.GetValue(a)) ?? []));
                    return;
                }
                var min = (Vector3)area.GetType().GetField("Min", I)!.GetValue(area)!;
                var max = (Vector3)area.GetType().GetField("Max", I)!.GetValue(area)!;
                target = new Vector3((min.X + max.X) / 2, max.Y + 10, (min.Z + max.Z) / 2);
                Console.Error.WriteLine($"[dev] {where} bounds {min} - {max}");
            }
            var players = (Array)engine.GetType("EGEngine.LevelBaseMenu")!.GetField("Players", S)!.GetValue(null)!;
            var ctrl = engine.GetType("EGEngine.EndGameEngine")!.GetField("controllingPlayer", S)!.GetValue(null);
            int index = ctrl is PlayerIndex p ? (int)p : 0;
            var player = players.GetValue(index)!;
            player.GetType().GetField("vecPosition", I)!.SetValue(player, target);
            if (yaw != null) player.GetType().GetField("Angles", I)!.SetValue(player, new Vector3(yaw.Value, pitch ?? 0, 0));
            Console.Error.WriteLine($"[dev] teleported to {where} ({target}){(yaw != null ? $", looking {yaw}/{pitch ?? 0}" : "")}");
        }) { IsBackground = true }.Start();
    }

    // Captures inside Draw: the engine calls base.Draw (which draws components) last in its frame,
    // so the back buffer holds the finished frame. After Present its contents are undefined.
    /// <summary>Saves the finished frame (including the port's overlays) every APOCZ_SCREENSHOT_EVERY seconds.</summary>
    sealed class FrameCapture(string dir)
    {
        readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        static readonly TimeSpan Every = TimeSpan.FromSeconds(double.TryParse(Environment.GetEnvironmentVariable("APOCZ_SCREENSHOT_EVERY"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double s) ? s : 3);
        // APOCZ_SCREENSHOT_FROM=s: first capture at s seconds (with a tiny EVERY, consecutive frames from there on).
        TimeSpan _next = double.TryParse(Environment.GetEnvironmentVariable("APOCZ_SCREENSHOT_FROM"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double from) ? TimeSpan.FromSeconds(from) : Every;
        int _count;

        public void Capture(Game game)
        {
            var now = _clock.Elapsed;
            if (now < _next) return;
            _next = now + Every;
            var device = game.GraphicsDevice;
            int w = device.PresentationParameters.BackBufferWidth, h = device.PresentationParameters.BackBufferHeight;
            var pixels = new Color[w * h];
            var format = device.PresentationParameters.BackBufferFormat;
            if (format is SurfaceFormat.HdrBlendable or SurfaceFormat.HalfVector4)
            {
                // The engine asks for an HDR back buffer; on PC that is RGBA16F.
                var half = new Microsoft.Xna.Framework.Graphics.PackedVector.HalfVector4[w * h];
                device.GetBackBufferData(half);
                for (int i = 0; i < half.Length; i++) pixels[i] = new Color(half[i].ToVector4());
            }
            else
            {
                device.GetBackBufferData(pixels);
            }
            for (int i = 0; i < pixels.Length; i++) pixels[i].A = 255;
            using var tex = new Texture2D(device, w, h);
            tex.SetData(pixels);
            string name = $"frame-{_count++:000}-{now.TotalSeconds:000.0}s";
            using (var file = File.Create(Path.Combine(dir, name + ".png"))) tex.SaveAsPng(file, w, h);
            if (Environment.GetEnvironmentVariable("APOCZ_GBUFFER") == "1") SaveGBuffer(device, Path.Combine(dir, name));
        }

        // Developer aid (APOCZ_GBUFFER=1 with APOCZ_SCREENSHOT_DIR): also save the deferred G-buffer
        // (normal, diffuse, composite as PNG; depth as raw little-endian floats).
        static void SaveGBuffer(GraphicsDevice device, string prefix)
        {
            var lbm = AppDomain.CurrentDomain.GetAssemblies().First(a => a.GetName().Name == "EGEngine").GetType("EGEngine.LevelBaseMenu")!;
            foreach (var field in new[] { "NormalRenderTarget", "DiffuseRenderTarget", "compositeRenderTarget", "DepthRenderTarget", "MaterialRenderTarget" })
            {
                if (lbm.GetField(field, BindingFlags.Public | BindingFlags.Static)?.GetValue(null) is not RenderTarget2D rt) continue;
                if (rt.Format == SurfaceFormat.Single)
                {
                    var f = new float[rt.Width * rt.Height];
                    rt.GetData(f);
                    var bytes = new byte[f.Length * 4];
                    Buffer.BlockCopy(f, 0, bytes, 0, bytes.Length);
                    File.WriteAllBytes($"{prefix}-{field}-{rt.Width}x{rt.Height}.f32", bytes);
                }
                else if (rt.Format == SurfaceFormat.Color)
                {
                    var c = new Color[rt.Width * rt.Height];
                    rt.GetData(c);
                    // keep alpha in a separate image so it can be inspected
                    var a = new Color[c.Length];
                    for (int i = 0; i < c.Length; i++) { a[i] = new Color(c[i].A, c[i].A, c[i].A, (byte)255); c[i].A = 255; }
                    using var t = new Texture2D(device, rt.Width, rt.Height);
                    t.SetData(c);
                    using (var file = File.Create($"{prefix}-{field}.png")) t.SaveAsPng(file, rt.Width, rt.Height);
                    t.SetData(a);
                    using (var file = File.Create($"{prefix}-{field}-alpha.png")) t.SaveAsPng(file, rt.Width, rt.Height);
                }
            }
        }
    }
}
