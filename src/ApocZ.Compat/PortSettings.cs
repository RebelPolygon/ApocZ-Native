using System.Text.Json;
using System.Text.Json.Serialization;

namespace ApocZ.Compat;

/// <summary>
/// Settings this port adds on top of the game. Stored as JSON in the user's config folder:
/// ~/.config/ApocZ-Native/settings.json (Linux), %APPDATA%\ApocZ-Native\settings.json (Windows).
/// Missing keys get defaults; the file is written back so new keys show up for editing.
/// </summary>
public sealed class PortSettings
{
    [JsonIgnore]
    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "ApocZ-Native", "settings.json");

    public ControlSettings Controls { get; set; } = new();
    public DetailSettings Detail { get; set; } = new();
    public GraphicsSettings Graphics { get; set; } = new();
    public NetworkSettings Network { get; set; } = new();
    public AudioSettings Audio { get; set; } = new();

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    static PortSettings? _current;

    public static PortSettings Current => _current ??= Load();

    static PortSettings Load()
    {
        PortSettings s;
        try { s = File.Exists(FilePath) ? JsonSerializer.Deserialize<PortSettings>(File.ReadAllText(FilePath), Json) ?? new() : new(); }
        catch (Exception e) { Console.Error.WriteLine($"[apocz] {FilePath} could not be read ({e.Message}); using defaults"); s = new(); }
        s.Save();
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception e) { Console.Error.WriteLine($"[apocz] could not write {FilePath}: {e.Message}"); }
    }
}

public sealed class NetworkSettings
{
    /// <summary>Hosts to look for sessions at, beyond the local network: "host" or "host:port" (added from the
    /// Multiplayer menu's "Add Address", or by hand).</summary>
    public List<string> Addresses { get; set; } = [];
}

public sealed class ControlSettings
{
    public bool KeyboardAndMouse { get; set; } = true;
    /// <summary>Degrees of turn per mouse count (before the game's aiming/scope slow-down).</summary>
    public float MouseSensitivity { get; set; } = 0.12f;
    public bool InvertMouseY { get; set; }
    /// <summary>Shift toggles sprint (like clicking the left stick) instead of sprinting while held.</summary>
    public bool ToggleSprint { get; set; }
    /// <summary>Let controllers play the game while its window isn't focused (XNA's behaviour). Off by default.</summary>
    public bool ControllerInBackground { get; set; }
}

public sealed class AudioSettings
{
    /// <summary>Volumes in percent (0-100); 100 is the game as it was. See AudioVolume.</summary>
    public int Master { get; set; } = 100;
    public int Music { get; set; } = 100;
    public int Effects { get; set; } = 100;

    /// <summary>Vicinity voice chat (see VoiceChat): how you talk, what you send, and how loud others are.</summary>
    public VoiceChat.Mode VoiceChat { get; set; } = Compat.VoiceChat.Mode.PushToTalk;
    public VoiceChat.Quality VoiceQuality { get; set; } = Compat.VoiceChat.Quality.Modern;
    public int VoiceVolume { get; set; } = 100;
}
