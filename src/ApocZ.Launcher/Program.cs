using System.Reflection;
using System.Runtime.Loader;
using ApocZ.Installer;

namespace ApocZ.Launcher;

static class Program
{
    static int Main(string[] args)
    {
        string baseDir = AppContext.BaseDirectory;
        if (args.Length == 0) WindowsConsole.DetachIfOwn();

        if (args.Length >= 1 && args[0] == "install")
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("Usage: ApocZ-Native install <path to your ApocZ XBLIG package or extracted folder>");
                return 2;
            }
            if (RunningGame(baseDir) is int pid)
            {
                Console.Error.WriteLine($"The game is running from this folder (process {pid}); close it before installing.");
                return 1;
            }
            GameInstaller.Install(args[1], baseDir, Console.WriteLine);
            return 0;
        }

        if (args.Length >= 2 && args[0] == "dev-xnb-survey")
        {
            // Developer aid: summarize which XNB content readers a content folder uses.
            var byReader = new SortedDictionary<string, List<string>>();
            foreach (var f in Directory.EnumerateFiles(args[1], "*.xnb", SearchOption.AllDirectories))
            {
                string key;
                try { var x = XnbFile.Read(f); key = $"{x.PrimaryReader} [{x.Platform}]"; }
                catch (Exception e) { key = $"ERROR {e.GetType().Name}: {e.Message}"; }
                if (!byReader.TryGetValue(key, out var list)) byReader[key] = list = [];
                list.Add(Path.GetRelativePath(args[1], f));
            }
            foreach (var (k, v) in byReader)
                Console.WriteLine($"{v.Count,5}  {k}   e.g. {string.Join(", ", v.Take(3))}");
            return 0;
        }

        if (args.Length >= 3 && args[0] == "dev-xnb-unpack")
        {
            // Developer aid: write an XNB's decompressed payload to a file for inspection.
            File.WriteAllBytes(args[2], XnbFile.Read(args[1]).Payload);
            return 0;
        }

        if (args.Length >= 2 && args[0] == "dev-fx-dump")
        {
            // Developer aid: print an effect's parameters, techniques and states (XNB or raw effect file).
            var fx = ApocZ.Installer.Effects.EffectXnb.ReadEffect(args[1]);
            Console.Write(fx.Describe());
            var roundTrip = ApocZ.Installer.Effects.D3DEffect.Read(fx.Write());
            Console.WriteLine(roundTrip.Describe() == fx.Describe() ? "round-trip: OK" : "round-trip: MISMATCH");
            return 0;
        }

        if (args.Length >= 3 && args[0] == "dev-fx-objects")
        {
            // Developer aid: write each data object of an effect (shader bytecode, names) to files.
            var fx = ApocZ.Installer.Effects.EffectXnb.ReadEffect(args[1]);
            Directory.CreateDirectory(args[2]);
            int n = 0;
            foreach (var o in fx.Objects)
            {
                string name = o.Large ? $"t{o.Technique}_p{o.Pass}_s{o.State}_k{o.Kind}" : $"obj{o.Index}";
                File.WriteAllBytes(Path.Combine(args[2], $"{n++:000}_{name}.bin"), o.Data);
            }
            Console.WriteLine($"{n} objects written");
            return 0;
        }

        if (args.Length >= 2 && args[0] == "dev-xenos-survey")
        {
            // Developer aid: what the game's Xbox shaders use (run on an extracted title folder).
            ApocZ.Installer.Xenos.XenosSurvey.Run(args[1], Console.WriteLine);
            return 0;
        }

        if (args.Length >= 3 && args[0] == "dev-xenos-translate")
        {
            // Developer aid: translate all of a title's shaders to files (e.g. to disassemble with vkd3d-compiler).
            ApocZ.Installer.Xenos.XenosTranslateAll.Run(args[1], args[2], Console.WriteLine);
            return 0;
        }

        if (args.Length >= 3 && args[0] == "dev-xenos-cf")
        {
            ApocZ.Installer.Xenos.XenosDump.DumpControlFlow(args[1], args[2], Console.WriteLine);
            return 0;
        }

        if (args.Length >= 1 && args[0] == "dev-net-selftest")
            return ApocZ.Net.SelfTest.Run(Console.WriteLine) == 0 ? 0 : 1;

        if (args.Length >= 1 && args[0] == "dev-fx-test")
        {
            using var test = new EffectSmokeTest(baseDir);
            test.Run();
            return test.Failures == 0 ? 0 : 1;
        }

        if (args.Length >= 1 && args[0] == "dev-content-test")
        {
            UseGameAssemblies(Path.Combine(baseDir, GameInstaller.GameAssemblyDir)); // models use the game's content readers
            using var test = new ContentSmokeTest(baseDir);
            test.Run();
            return test.Failures == 0 ? 0 : 1;
        }

        if (!GameInstaller.IsInstalled(baseDir))
        {
            // First run: ask for the game file in a window, install it, then start the game in a fresh process.
            switch (SetupScreen.Run(baseDir))
            {
                case SetupScreen.Result.Installed:
                    using (var next = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, args) { UseShellExecute = false }))
                        return 0;
                case SetupScreen.Result.Closed:
                    return 0;
            }
            Console.Error.WriteLine("""
                ApocZ is not installed yet.
                This runtime contains no game data; it needs your own copy of the Xbox 360 XBLIG package.
                Run:  ApocZ-Native install <path to the ApocZ package>
                """);
            return 1;
        }

        return RunGame(baseDir, args);
    }

    /// <summary>The game's assemblies live in game/; resolve them from there.</summary>
    static void UseGameAssemblies(string gameDir)
    {
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            foreach (var ext in new[] { ".dll", ".exe" })
            {
                string candidate = Path.Combine(gameDir, name.Name + ext);
                if (File.Exists(candidate)) return context.LoadFromAssemblyPath(candidate);
            }
            return null;
        };
    }

    static int RunGame(string baseDir, string[] args)
    {
        string gameDir = Path.Combine(baseDir, GameInstaller.GameAssemblyDir);

        UseGameAssemblies(gameDir);

        // Xbox titles open some files with paths relative to the title root.
        Environment.CurrentDirectory = baseDir;

        var game = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(gameDir, GameInstaller.EntryAssembly));
        SaveMigration.CopyStubGamerSaves(ApocZ.Compat.PlayerProfile.Current.Name);
        var engine = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(gameDir, "EGEngine.dll"));
        CrashLog.Install(engine, baseDir);
        DevHooks.Start(engine);
        var entry = game.EntryPoint ?? throw new InvalidOperationException("Game assembly has no entry point.");
        try
        {
            object? result = entry.Invoke(null, entry.GetParameters().Length == 0 ? null : [args]);
            // The engine's worker threads (audio, physics, loading) are foreground threads that never
            // stop, so returning would leave the process running (and playing sound) after the window
            // closes. On the Xbox, leaving the game ended the title; do the same here.
            Environment.Exit(result is int code ? code : 0);
            return 0;
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            Console.Error.WriteLine(e.InnerException);
            return 1;
        }
    }

    /// <summary>Another copy of the game running from <paramref name="dir"/> (installing would replace its files).</summary>
    static int? RunningGame(string dir)
    {
        string self = Path.GetFullPath(dir).TrimEnd('/', '\\');
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("ApocZ-Native"))
        {
            if (p.Id == Environment.ProcessId) continue;
            try
            {
                string? exe = p.MainModule?.FileName;
                if (exe != null && Path.GetDirectoryName(Path.GetFullPath(exe))?.TrimEnd('/', '\\') == self) return p.Id;
            }
            catch (Exception) { }   // no access to that process: not ours
        }
        return null;
    }
}
