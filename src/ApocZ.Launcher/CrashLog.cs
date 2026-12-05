using System.Reflection;

namespace ApocZ.Launcher;

/// <summary>
/// Writes crash.log next to the executable when the process dies from an unhandled exception.
/// The engine catches its own errors, stores them in EndGameEngine.ThreadExceptionArgument and tears
/// the game down to show an error screen; a background thread that is still running then often dies
/// on the torn-down game first, hiding the real error. The log records both.
/// </summary>
static class CrashLog
{
    public static void Install(Assembly engine, string baseDir)
    {
        var original = engine.GetType("EGEngine.EndGameEngine")?.GetField("ThreadExceptionArgument", BindingFlags.Public | BindingFlags.Static);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var report = $"{ApocZ.Compat.Release.Name} crash, {DateTimeOffset.Now:u}\n\n" +
                         $"Engine's original error (EndGameEngine.ThreadExceptionArgument):\n{original?.GetValue(null) ?? "(none recorded)"}\n\n" +
                         $"Unhandled exception that ended the process:\n{e.ExceptionObject}\n" +
                         (e.ExceptionObject is Exception ex ? ApocZ.Compat.GameHooks.IlOffsets(ex) : "");
            try { File.WriteAllText(Path.Combine(baseDir, "crash.log"), report); } catch { }
            Console.Error.WriteLine("\n" + report);
        };
    }
}
