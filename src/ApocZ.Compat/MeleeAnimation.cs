using System.Linq.Expressions;
using System.Reflection;

namespace ApocZ.Compat;

/// <summary>
/// A game bug (on the Xbox too): swinging the axe or punching right after starting to sprint showed no swing.
/// PlayerBase.Update starts the first-person swing with fpsAmin.PlayAnimation(swing, force: false), and the
/// animation system refuses an unforced clip while two clips are already crossfading (numberAnimations == 2, as
/// during the walk-to-run blend). The hit, the sound and the third-person swing still happened. The relinker sends
/// those two calls here: when the only reason for the refusal is that crossfade, the swing is started anyway
/// (the system's forced path, which blends from the newer clip). A one-off clip that is playing (reload,
/// weapon change) still wins, as before. Hit timing is untouched (ScheduleMeleeAttack doesn't depend on this).
/// </summary>
public static class MeleeAnimation
{
    const BindingFlags Inst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    static Func<object, int, bool, int, bool>? _play;
    static FieldInfo? _count, _players;
    static readonly bool Trace = Environment.GetEnvironmentVariable("APOCZ_TRACE_INPUT") == "1";
    static readonly bool Original = Environment.GetEnvironmentVariable("APOCZ_ORIGINAL_MELEE") == "1";   // A/B check

    public static bool PlayAnimation(object animation, int clip, bool force, int timeStep)
    {
        var type = animation.GetType();
        if (_play == null)
        {
            var m = type.GetMethods(Inst).Single(m => m.Name == "PlayAnimation" && m.GetParameters().Length == 3);
            var a = Expression.Parameter(typeof(object)); var c = Expression.Parameter(typeof(int));
            var f = Expression.Parameter(typeof(bool)); var t = Expression.Parameter(typeof(int));
            _play = Expression.Lambda<Func<object, int, bool, int, bool>>(Expression.Call(Expression.Convert(a, type), m,
                Expression.Convert(c, m.GetParameters()[0].ParameterType), f, t), a, c, f, t).Compile();
            _count = type.GetField("numberAnimations", Inst);
            _players = type.GetField("animationPlayer", Inst);
        }
        int before = _count?.GetValue(animation) is int c0 ? c0 : -1;
        bool played = _play(animation, clip, force, timeStep);
        if (Trace) Console.Error.WriteLine($"[melee] swing clip {clip}: {(played ? "started" : "refused")} (clips blending: {before})");
        if (played || force || Original) return played;
        try
        {
            if (_count?.GetValue(animation) is not int n || n < 2 || TopIsOneOff(animation, n)) return false;
        }
        catch (Exception) { return false; }
        bool forced = _play(animation, clip, true, timeStep);
        if (Trace) Console.Error.WriteLine($"[melee] swing forced: {forced}");
        return forced;
    }

    /// <summary>Is the newest clip a one-off (AnimFlag.AF_ONEOFF), which an unforced clip must not interrupt?</summary>
    static bool TopIsOneOff(object animation, int n)
    {
        if (_players?.GetValue(animation) is not Array players || players.GetValue(n) is not { } player) return true;
        var clip = player.GetType().GetProperty("CurrentClip", Inst)?.GetValue(player);
        if (clip == null) return true;
        var flag = clip.GetType().GetField("AnimFlag", Inst)?.GetValue(clip) ?? clip.GetType().GetProperty("AnimFlag", Inst)?.GetValue(clip);
        if (flag == null) return true;
        var oneOff = Enum.Parse(flag.GetType(), "AF_ONEOFF");
        return (Convert.ToInt64(flag) & Convert.ToInt64(oneOff)) != 0;
    }
}
