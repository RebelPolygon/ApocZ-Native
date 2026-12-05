using System.Linq.Expressions;
using System.Reflection;

namespace ApocZ.Compat;

/// <summary>
/// Compiled accessors for the engine's fields. ApocZ.Compat can't reference the game's assemblies (they only exist
/// after install), so code here that reads engine state per frame resolves the fields once, by name, and compiles
/// a getter or setter (no per-call reflection or boxing).
/// </summary>
static class EngineFields
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;

    static Assembly? _engine, _game;

    public static Type? Type(string fullName)
    {
        _engine ??= AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "EGEngine");
        _game ??= AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "ApocZ");
        return _engine?.GetType(fullName) ?? _game?.GetType(fullName);
    }

    public static FieldInfo Field(Type type, string name) =>
        type.GetField(name, Any) ?? throw new MissingFieldException(type.FullName, name);

    /// <summary>Getter for an instance field (pass the object) or a static one (pass null).</summary>
    public static Func<object?, T> Getter<T>(Type type, string name)
    {
        var f = Field(type, name);
        var obj = Expression.Parameter(typeof(object));
        Expression target = f.IsStatic ? Expression.Field(null, f) : Expression.Field(Expression.Convert(obj, f.DeclaringType!), f);
        if (target.Type != typeof(T)) target = Expression.Convert(target, typeof(T));
        return Expression.Lambda<Func<object?, T>>(target, obj).Compile();
    }

    public static Action<object?, T> Setter<T>(Type type, string name)
    {
        var f = Field(type, name);
        var obj = Expression.Parameter(typeof(object));
        var value = Expression.Parameter(typeof(T));
        Expression target = f.IsStatic ? Expression.Field(null, f) : Expression.Field(Expression.Convert(obj, f.DeclaringType!), f);
        Expression v = f.FieldType == typeof(T) ? value : Expression.Convert(value, f.FieldType);
        return Expression.Lambda<Action<object?, T>>(Expression.Assign(target, v), obj, value).Compile();
    }

    /// <summary>Copies every instance field of <paramref name="type"/> from one object to another.</summary>
    public static Action<object, object> CopyAll(Type type)
    {
        var src = Expression.Parameter(typeof(object));
        var dst = Expression.Parameter(typeof(object));
        var s = Expression.Variable(type);
        var d = Expression.Variable(type);
        var body = new List<Expression> { Expression.Assign(s, Expression.Convert(src, type)), Expression.Assign(d, Expression.Convert(dst, type)) };
        for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (!f.IsInitOnly) body.Add(Expression.Assign(Expression.Field(d, f), Expression.Field(s, f)));
        return Expression.Lambda<Action<object, object>>(Expression.Block([s, d], body), src, dst).Compile();
    }
}
