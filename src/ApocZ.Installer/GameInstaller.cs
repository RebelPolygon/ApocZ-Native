using System.Security.Cryptography;
using System.Text.Json;

namespace ApocZ.Installer;

/// <summary>
/// Installs the game from the user's own XBLIG package into the runtime folder:
///   &lt;runtime&gt;/game/          relinked game assemblies
///   &lt;runtime&gt;/EngineContent/ etc. converted content (FNA loads content relative to the executable)
/// </summary>
public static class GameInstaller
{
    public const string GameAssemblyDir = "game";
    public const string EntryAssembly = "ApocZ.exe";
    public const string Marker = "install.json";
    /// <summary>The window icon FNA picks up (the window title is the executable's name).</summary>
    public const string IconFile = "ApocZ-Native.png";

    public static bool IsInstalled(string runtimeDir) =>
        File.Exists(Path.Combine(runtimeDir, GameAssemblyDir, Marker));

    /// <param name="source">The STFS package file (as downloaded from the console), or a folder
    /// that already contains its extracted files.</param>
    public static void Install(string source, string runtimeDir, Action<string> log)
    {
        string tempDir = Path.Combine(runtimeDir, ".install-tmp");
        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);

        string? packageHash = null;
        string extracted;
        if (Directory.Exists(source))
        {
            extracted = source;
        }
        else
        {
            log($"Reading package {source}");
            using (var stream = File.OpenRead(source))
                packageHash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            using var package = new StfsPackage(source);
            package.ExtractTo(tempDir, log);
            extracted = tempDir;
            // FNA uses "<window title>.png" beside the executable as the window icon.
            if (StfsPackage.ReadThumbnail(source) is { } icon)
            {
                File.WriteAllBytes(Path.Combine(runtimeDir, IconFile), icon);
                log("Window icon: the package's thumbnail");
            }
        }

        string titleDir = FindTitleDir(extracted)
            ?? throw new InvalidDataException($"{EntryAssembly} not found; is this the ApocZ package?");

        string gameDir = Path.Combine(runtimeDir, GameAssemblyDir);
        if (Directory.Exists(gameDir)) Directory.Delete(gameDir, recursive: true);

        int unresolved = new Relinker(runtimeDir, log).RelinkAll(titleDir, gameDir);
        if (unresolved > 0)
            log($"WARNING: {unresolved} references did not resolve; the game may fail when it reaches them.");

        ContentInstaller.Install(titleDir, runtimeDir, log);

        File.WriteAllText(Path.Combine(gameDir, Marker), JsonSerializer.Serialize(new
        {
            installedAt = DateTimeOffset.UtcNow,
            packageSha256 = packageHash,
            unresolvedReferences = unresolved,
        }, new JsonSerializerOptions { WriteIndented = true }));

        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        log("Install complete.");
    }

    static string? FindTitleDir(string root) =>
        Directory.EnumerateFiles(root, EntryAssembly, SearchOption.AllDirectories)
                 .Select(Path.GetDirectoryName).FirstOrDefault();
}
