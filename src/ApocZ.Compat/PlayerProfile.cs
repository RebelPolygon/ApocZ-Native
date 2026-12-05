using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ApocZ.Compat;

/// <summary>Where this port keeps per-player data: next to the game's own saves.
/// FNA's save root is XDG_DATA_HOME (or ~/.local/share) on Linux and Documents/SavedGames on Windows,
/// then the executable's name and the game's container ("ApocalypseZ").</summary>
public static class PortPaths
{
    public static string SaveRoot { get; } = Path.Combine(
        OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify), "SavedGames")
            : Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } xdg ? xdg
            : Path.Combine(Environment.GetEnvironmentVariable("HOME") ?? ".", ".local", "share"),
        "ApocZ-Native", "ApocalypseZ");

    public static string GameSaves => Path.Combine(SaveRoot, "AllPlayers");
}

/// <summary>
/// The player's profile, saved by this port in its own file (profile.json beside the game's saves):
/// gamertag and character customisation. The game kept the character choice only in memory (its
/// unreleased 1.3 update was to fix that), so it reset every session.
/// </summary>
public sealed class PlayerProfile
{
    public int Version { get; set; } = 1;
    public string Name { get; set; } = "Player";
    public int Character { get; set; } = 1;     // the game's default character model
    public float Shirt { get; set; }
    public float Pants { get; set; }

    [JsonIgnore] public static string FilePath => Path.Combine(PortPaths.SaveRoot, "profile.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    static PlayerProfile? _current;
    public static PlayerProfile Current => _current ??= Load();

    static PlayerProfile Load()
    {
        PlayerProfile p;
        try { p = File.Exists(FilePath) ? JsonSerializer.Deserialize<PlayerProfile>(File.ReadAllText(FilePath), Json) ?? new() : new(); }
        catch (Exception e) { Console.Error.WriteLine($"[apocz] {FilePath} could not be read ({e.Message}); using defaults"); p = new(); }
        if (string.IsNullOrWhiteSpace(p.Name)) p.Name = "Player";
        p.Save();
        return p;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception e) { Console.Error.WriteLine($"[apocz] could not write {FilePath}: {e.Message}"); }
    }
}

/// <summary>Hooks that make the character choice persist. The relinker redirects the game's
/// Storage.SavePlayerInfo / LoadPlayerInfo (which only touched an in-memory buffer) here, and calls
/// OnPlayerLoaded at the end of PlayerBase.LoadContent so the saved character is applied at startup.</summary>
public static class ProfileHooks
{
    const BindingFlags S = BindingFlags.Public | BindingFlags.Static, I = BindingFlags.Public | BindingFlags.Instance;

    public static object? LocalPlayerObject() => LocalPlayer();

    static object? LocalPlayer()
    {
        var engine = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "EGEngine");
        var players = engine?.GetType("EGEngine.LevelBaseMenu")?.GetField("Players", S)?.GetValue(null) as Array;
        object? ctrl = engine?.GetType("EGEngine.EndGameEngine")?.GetField("controllingPlayer", S)?.GetValue(null);
        int index = ctrl is Microsoft.Xna.Framework.PlayerIndex p ? (int)p : 0;
        return players?.GetValue(index);
    }

    public static void SaveCharacter()
    {
        var player = LocalPlayer();
        if (player == null) return;
        var t = player.GetType();
        var profile = PlayerProfile.Current;
        profile.Character = Convert.ToInt32(t.GetField("CharacterIndex", I)!.GetValue(player));
        profile.Shirt = Convert.ToSingle(t.GetField("ShirtIndex", I)!.GetValue(player));
        profile.Pants = Convert.ToSingle(t.GetField("PantstIndex", I)!.GetValue(player));
        profile.Save();
    }

    public static void LoadCharacter()
    {
        if (LocalPlayer() is { } player) Apply(player);
    }

    /// <summary>Called at the end of PlayerBase.LoadContent(index); index 0 is the local player.</summary>
    public static void OnPlayerLoaded(object player, int index)
    {
        if (index == 0) Apply(player);
    }

    static void Apply(object player)
    {
        var p = PlayerProfile.Current;
        try { MenuPose.SetCharacter(player, (byte)Math.Clamp(p.Character, 0, 255), p.Shirt, p.Pants); }
        catch (Exception e) { Console.Error.WriteLine($"[apocz] could not apply saved character: {e.Message}"); }
    }
}
