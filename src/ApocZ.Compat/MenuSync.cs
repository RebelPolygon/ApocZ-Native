using System.Linq.Expressions;

namespace ApocZ.Compat;

/// <summary>
/// The game's menus are updated on its update thread (MenuMgr.Update, from the simulation loop) and drawn on the
/// main thread (MenuMgr.Draw). Menus keep drawing state in fields the update rewrites: transition colours, entry
/// colours, the Set Character model. At 30 fps the two took turns; at higher frame rates a draw could catch a
/// half-done update (Set Character's whole screen dimmed for a frame: its fade colour mid-update). The relinker
/// routes both calls here so they take turns again. Updates always take the lock; a draw waits at most 50 ms for
/// it, so a slow update can delay a menu frame but never freeze the screen.
/// </summary>
public static class MenuSync
{
    static readonly object Lock = new();
    static Action<object, float>? _update;
    static Action<object>? _draw;

    public static void Update(object manager, float eTime)
    {
        _update ??= Build<Action<object, float>>(manager.GetType(), "Update", typeof(float));
        lock (Lock) _update(manager, eTime);
    }

    public static void Draw(object manager)
    {
        _draw ??= Build<Action<object>>(manager.GetType(), "Draw");
        bool taken = false;
        try
        {
            Monitor.TryEnter(Lock, 50, ref taken);
            _draw(manager);
        }
        finally
        {
            if (taken) Monitor.Exit(Lock);
        }
    }

    /// <summary>(object target, args...) => ((T)target).Method(args...), compiled once.</summary>
    static TDelegate Build<TDelegate>(Type type, string name, params Type[] args) where TDelegate : Delegate
    {
        var method = type.GetMethod(name, args) ?? throw new MissingMethodException(type.FullName, name);
        var target = Expression.Parameter(typeof(object));
        var parameters = args.Select(Expression.Parameter).ToArray();
        var call = Expression.Call(Expression.Convert(target, type), method, parameters);
        return Expression.Lambda<TDelegate>(call, [target, .. parameters]).Compile();
    }
}
