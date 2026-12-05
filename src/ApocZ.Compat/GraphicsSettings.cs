namespace ApocZ.Compat;

/// <summary>
/// Frame rate and resolution (settings.json, "Graphics"). Every field can be changed while the game runs:
/// FrameSync and VirtualScreen read them each frame and apply changes between frames, on the main thread.
/// After changing a field from code, nothing else needs calling; call PortSettings.Current.Save() to keep it.
/// See docs/rendering.md.
/// </summary>
public sealed class GraphicsSettings
{
    /// <summary>Frames per second. <see cref="FrameRates.MatchDisplay"/> (0, the default) draws at the monitor's
    /// refresh rate; <see cref="FrameRates.Console"/> (30) is the original: one frame per simulation tick, nothing
    /// interpolated; <see cref="FrameRates.Unlimited"/> (-1) draws as fast as it can, but never above
    /// <see cref="FrameRates.HardCap"/>. Any other value is a cap (60, 120, 144, ...). The simulation always runs
    /// at the game's 30 ticks per second; frames between ticks are interpolated.</summary>
    public int FrameRate { get; set; } = FrameRates.MatchDisplay;

    /// <summary>With "Match display", wait for the display's vertical blank (no tearing). Off: cap at the refresh
    /// rate without waiting for it (a little less latency; may tear). Fixed caps never use vertical sync.</summary>
    public bool VSync { get; set; } = true;

    /// <summary>Show the in-game HUD (stats, prompts, crosshair, messages). F1 toggles it while playing (see Hud).</summary>
    public bool ShowHud { get; set; } = true;

    /// <summary>Borderless full screen on the window's display.</summary>
    public bool Fullscreen { get; set; }

    /// <summary>Output resolution (the back buffer), e.g. 1920 x 1080. 0 x 0 (the default) follows the window, or
    /// the display in full screen. Menus and HUD keep their 1280x720 layout, scaled to this size; a size of another
    /// shape gets black bars. A size other than the window's is scaled to fit it.</summary>
    public int Width { get; set; }
    public int Height { get; set; }

    /// <summary>"3D Resolution": the size the 3D scene (the G-buffer) is rendered at, before it is scaled into the
    /// output. 0 x 0 (the default) matches the output pixel for pixel; 1040 x 600 is the Xbox 360's.
    /// Smallest: 1040 x 600; largest: <see cref="Resolutions.MaxSceneWidth"/> x <see cref="Resolutions.MaxSceneHeight"/>.</summary>
    public int SceneWidth { get; set; }
    public int SceneHeight { get; set; }
}

/// <summary>Frame-rate choices for a settings menu, and the hard ceiling.</summary>
public static class FrameRates
{
    public const int MatchDisplay = 0, Unlimited = -1, Console = 30;

    /// <summary>The frame rate never goes above this, whatever the setting (FrameSync enforces it).</summary>
    public const int HardCap = 1000;

    /// <summary>The menu's choices, in order: value and label.</summary>
    public static readonly (int Value, string Label)[] Choices =
    [
        (Console, "30 (Console)"), (60, "60"), (120, "120"), (144, "144"), (MatchDisplay, "Match display"), (Unlimited, "Unlimited"),
    ];

    public static string Label(int value) =>
        Choices.FirstOrDefault(c => c.Value == value).Label ?? (value > 0 ? value.ToString() : "Match display");
}

/// <summary>Resolution choices for a settings menu.</summary>
public static class Resolutions
{
    /// <summary>The Xbox 360 rendered the 3D scene at this size (GameSettingsXML's GBufferSize).</summary>
    public const int ConsoleSceneWidth = 1040, ConsoleSceneHeight = 600;
    /// <summary>Largest 3D resolution (the G-buffer's six targets take 48 bytes a pixel: about 0.7 GB at this size).</summary>
    public const int MaxSceneWidth = 5120, MaxSceneHeight = 2880;

    static readonly (int W, int H)[] Common =
    [
        (1280, 720), (1366, 768), (1600, 900), (1920, 1080), (2560, 1440), (3200, 1800), (3840, 2160), (5120, 2880),
    ];

    /// <summary>Output choices: (0, 0) = window/display size first, then common 16:9 sizes up to the display's size.</summary>
    public static IReadOnlyList<(int Width, int Height, string Label)> Output()
    {
        var list = new List<(int, int, string)> { (0, 0, VirtualScreen.Fullscreen ? "Display" : "Window") };
        var (dw, dh) = VirtualScreen.DisplaySize;
        foreach (var (w, h) in Common)
            if (dw <= 0 || (w <= dw && h <= dh)) list.Add((w, h, $"{w}x{h}"));
        return list;
    }

    /// <summary>3D resolution choices: console size, (0, 0) = match the output, then common sizes up to 2x the output.</summary>
    public static IReadOnlyList<(int Width, int Height, string Label)> Scene()
    {
        var (ow, oh) = VirtualScreen.SceneMatchSize;
        var list = new List<(int, int, string)>
        {
            (ConsoleSceneWidth, ConsoleSceneHeight, $"{ConsoleSceneWidth}x{ConsoleSceneHeight} (Console)"),
            (0, 0, $"Match resolution ({ow}x{oh})"),
        };
        foreach (var (w, h) in Common)
            if (w <= Math.Max(ow * 2, 1280) && w <= MaxSceneWidth && h <= MaxSceneHeight) list.Add((w, h, $"{w}x{h}"));
        return list;
    }
}
