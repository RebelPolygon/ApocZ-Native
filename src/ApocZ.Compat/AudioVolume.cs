using Microsoft.Xna.Framework.Audio;

namespace ApocZ.Compat;

/// <summary>
/// The Audio settings (Master, Music, Effects). All of the game's sound is XACT, through one AudioEngine
/// (EndGameEngine.AudioEng). Its sounds are in the "Default" category except the theme song, which the installer moves
/// to "Music" (Installer/Audio/MusicCategory.cs); this sets those two categories' volumes. The game never sets category
/// volumes itself (it fades music and distant sounds per cue), so these multiply with what it does.
///
/// FAudio applies only a sound's own category, so "Global" is left alone (setting it doesn't reach its children).
/// A percentage is applied squared, so 50% sounds roughly half as loud.
/// </summary>
public static class AudioVolume
{
    static Func<object?, AudioEngine?>? _engineField;
    static AudioEngine? _engine;
    static AudioCategory? _effects, _music;
    static (int, int, int) _applied = (-1, -1, -1);

    /// <summary>Main thread, once a frame: picks up the game's audio engine once it exists, and applies changes.</summary>
    public static void Frame()
    {
        var a = PortSettings.Current.Audio;
        var wanted = (Clamp(a.Master), Clamp(a.Music), Clamp(a.Effects));
        if (_engine == null && !Attach()) return;
        if (wanted == _applied) return;
        _applied = wanted;
        try
        {
            float master = Gain(wanted.Item1);
            _effects?.SetVolume(master * Gain(wanted.Item3));
            _music?.SetVolume(master * Gain(wanted.Item2));
            Console.Error.WriteLine($"[audio] volume: master {wanted.Item1}%, music {wanted.Item2}%{(_music == null ? " (no Music category)" : "")}, effects {wanted.Item3}%");
        }
        catch (Exception e) { Console.Error.WriteLine("[audio] couldn't set the volume: " + e.Message); _engine = null; }
    }

    static bool Attach()
    {
        try
        {
            if (_engineField == null)
            {
                var type = EngineFields.Type("EGEngine.EndGameEngine");
                if (type == null) return false;
                _engineField = EngineFields.Getter<AudioEngine?>(type, "AudioEng");
            }
            var engine = _engineField(null);
            if (engine == null || engine.IsDisposed) return false;
            _effects = engine.GetCategory("Default");
            try { _music = engine.GetCategory("Music"); } catch (InvalidOperationException) { _music = null; }
            _engine = engine;
            _applied = (-1, -1, -1);
            return true;
        }
        catch (Exception e) { Console.Error.WriteLine("[audio] no audio engine: " + e.Message); _engineField = null; return false; }
    }

    static int Clamp(int percent) => Math.Clamp(percent, 0, 100);
    static float Gain(int percent) => percent / 100f * (percent / 100f);
}
