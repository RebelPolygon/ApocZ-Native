using Microsoft.Xna.Framework;

namespace ApocZ.Compat;

/// <summary>
/// Set Character's character model. The game advances its animation on the update thread
/// (SetCharacterMenu.Update calls cPlayer.Update, which rewrites the skin matrices in place) and draws it on the
/// main thread (PlayerBase.DrawMenuPlayer reads cPlayer.GetSkinTransforms(0)). At 30 fps the two rarely
/// overlapped; at higher frame rates the draw often caught a half-updated skeleton, and the model flickered.
/// The relinker makes the update publish a copy when it has finished (Publish), and the draw read that copy (Read).
/// </summary>
public static class MenuPose
{
    static readonly object Lock = new();
    static Matrix[]? _published, _drawn;
    static bool _fresh;

    /// <summary>Update thread, right after cPlayer.Update in SetCharacterMenu.Update.</summary>
    public static void Publish(Matrix[] skin)
    {
        if (skin == null) return;
        lock (Lock)
        {
            if (_published == null || _published.Length != skin.Length) _published = new Matrix[skin.Length];
            Array.Copy(skin, _published, skin.Length);
            _fresh = true;
        }
    }

    /// <summary>Main thread, in place of cPlayer.GetSkinTransforms(0) in DrawMenuPlayer.</summary>
    public static Matrix[] Read(Matrix[] live)
    {
        lock (Lock)
        {
            if (live == null || _published == null || _published.Length != live.Length) return live!;
            if (_drawn == null || _drawn.Length != _published.Length) _drawn = new Matrix[_published.Length];
            if (_fresh) { Array.Copy(_published, _drawn, _published.Length); _fresh = false; }
            return _drawn;
        }
    }

    // ---- Changing character vs drawing it ---------------------------------------------------------
    // Set Character changes the character (PlayerBase.SetCharacter, which swaps the model, its effects and its
    // animation player) on the update thread while the main thread may be drawing it (PlayerBase.DrawMenuPlayer).
    // At 30 fps the two took turns; at higher frame rates the draw could catch a half-swapped model and crash.
    // The relinker routes both calls through here, so they never overlap.

    static readonly object SwapLock = new();
    static System.Reflection.MethodInfo? _setCharacter, _drawMenuPlayer;

    public static void SetCharacter(object player, byte e, float si, float pi)
    {
        _setCharacter ??= player.GetType().GetMethod("SetCharacter", [typeof(byte), typeof(float), typeof(float)]);
        lock (SwapLock) Call(_setCharacter!, player, [e, si, pi]);
    }

    public static void DrawPlayer(object player, float yaw)
    {
        _drawMenuPlayer ??= player.GetType().GetMethod("DrawMenuPlayer", [typeof(float)]);
        lock (SwapLock) Call(_drawMenuPlayer!, player, [yaw]);
    }

    static void Call(System.Reflection.MethodInfo method, object target, object[] args)
    {
        try { method.Invoke(target, args); }
        catch (System.Reflection.TargetInvocationException e) when (e.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
        }
    }
}
