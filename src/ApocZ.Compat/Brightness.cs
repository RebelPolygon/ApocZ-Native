using Microsoft.Xna.Framework.Graphics;

namespace ApocZ.Compat;

/// <summary>
/// Brightness (settings.json "Detail": { "Brightness": 0 }; 0 is Console, 1 to 5 brighter, -1 to -3 darker).
///
/// The game has its own brightness, LevelOutside.VideoBrightness: a multiplier on the sun, ambient and point lights in
/// the lighting pass, from 0.5 to 2 on a slider in a menu ApocZ never shows. This sets it: 1 at Console, 0.2 more per
/// step up to 2.0, 0.15 less per step down to 0.55. Lighting scales, so black stays black and the HUD is untouched.
/// </summary>
public static class Brightness
{
    public const int Min = -3, Max = 5;
    static Action<object?, float>? _set;

    public static string Label(int setting) => setting == 0 ? "Console" : setting > 0 ? $"+{setting}" : $"{setting}";

    public static float Value(int setting) => setting >= 0 ? 1 + 0.2f * Math.Min(setting, Max) : 1 + 0.15f * Math.Max(setting, Min);

    /// <summary>Main thread, once a frame (FrameSync.EndFrame). Set every frame (a static field), so nothing the game
    /// does to the value can stick.</summary>
    public static void Frame(GraphicsDevice device)
    {
        int level = Math.Clamp(PortSettings.Current.Detail.Brightness, Min, Max);
        try
        {
            if (_set == null)
            {
                if (EngineFields.Type("EGEngine.LevelOutside") is not { } t) return;
                _set = EngineFields.Setter<float>(t, "VideoBrightness");
            }
            _set(null, Value(level));
        }
        catch (Exception e) { Console.Error.WriteLine("[apocz] brightness: " + e.Message); PortSettings.Current.Detail.Brightness = 0; }
    }
}
