using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace ApocZ.Compat;

/// <summary>
/// The game's EffectParameter.SetValue calls for float data are routed here by the relinker. The engine
/// sometimes computes NaN vectors (e.g. normalising a zero vector when the sun is straight overhead) and
/// uploads them. The Xbox 360 GPU followed the Direct3D 9 rule that 0 × anything = 0, so a NaN scaled by
/// zero vanished; modern GPUs propagate it, which made geometry disappear for whole frames. Replacing NaN
/// with 0 before upload restores the original outcome for the cases the game relied on.
/// APOCZ_TRACE_NAN=1 logs the first occurrences per parameter.
///
/// It also converts the deferred lighting pass's half-pixel correction (see <see cref="PixelCentres"/>).
/// </summary>
public static class EffectParameterHooks
{
    static readonly bool Trace = Environment.GetEnvironmentVariable("APOCZ_TRACE_NAN") == "1";
    static readonly Dictionary<string, int> Counts = [];

    static float F(float v, EffectParameter p) { if (!float.IsNaN(v)) return v; Report(p); return 0f; }

    static void Report(EffectParameter p)
    {
        if (!Trace) return;
        lock (Counts)
        {
            string name = p.Name ?? "?";
            int n = Counts[name] = Counts.GetValueOrDefault(name) + 1;
            if (n <= 3 || n % 1000 == 0) Console.Error.WriteLine($"[nan] {name}: NaN replaced ({n} times)");
        }
    }

    static readonly RenderTargetBinding[] Bound = new RenderTargetBinding[4];

    /// <summary>The directional-light pass (DirectLight.fx, the deferred lighting of the whole scene) moves
    /// its full-screen quad by texelSpaceAdjust = (-1/1280, +1/720) in clip space: the classic Direct3D 9
    /// half-pixel correction. The Xbox 360 rasterised like Direct3D 9, with pixel centres on whole
    /// coordinates, so this put each pixel's G-buffer read within a tenth of a texel of the texel centre
    /// (the G-buffer is 1040x600, not 1280x720). FNA (Vulkan/D3D11/Metal) samples pixels at their centres
    /// (+0.5) and does not emulate the Direct3D 9 rule, so the same correction pushed the reads about
    /// 0.9 texel right and down: the bilinear normal and diffuse reads then took ~40-65% of the
    /// neighbouring texel while the depth read (point filtered) didn't. Sky pixels just left of or above
    /// foliage took the leaves' unlit diffuse colour (the sky is drawn unlit), a bright speckled fringe
    /// that shows at night. Adding the half pixel back (geometry +0.5 px right and down, in the bound
    /// target's pixels) samples where the Xbox did.</summary>
    static Vector2 PixelCentres(Vector2 v, EffectParameter p)
    {
        if (p.Name != "texelSpaceAdjust" || GameHooks.Current?.GraphicsDevice is not { } device) return v;
        int w, h;
        if (device.GetRenderTargetsNoAllocEXT(Bound) > 0 && Bound[0].RenderTarget is Texture2D target)
            (w, h) = (target.Width, target.Height);
        else
            (w, h) = (device.Viewport.Width, device.Viewport.Height);
        Array.Clear(Bound);
        return w > 0 && h > 0 ? new Vector2(v.X + 1f / w, v.Y - 1f / h) : v;
    }

    static Vector2 V(Vector2 v, EffectParameter p) => new(F(v.X, p), F(v.Y, p));
    static Vector3 V(Vector3 v, EffectParameter p) => new(F(v.X, p), F(v.Y, p), F(v.Z, p));
    static Vector4 V(Vector4 v, EffectParameter p) => new(F(v.X, p), F(v.Y, p), F(v.Z, p), F(v.W, p));
    static Quaternion Q(Quaternion v, EffectParameter p) => new(F(v.X, p), F(v.Y, p), F(v.Z, p), F(v.W, p));
    static Matrix M(Matrix m, EffectParameter p) => new(
        F(m.M11, p), F(m.M12, p), F(m.M13, p), F(m.M14, p), F(m.M21, p), F(m.M22, p), F(m.M23, p), F(m.M24, p),
        F(m.M31, p), F(m.M32, p), F(m.M33, p), F(m.M34, p), F(m.M41, p), F(m.M42, p), F(m.M43, p), F(m.M44, p));

    public static void SetValue(EffectParameter p, float v) => p.SetValue(F(v, p));
    public static void SetValue(EffectParameter p, Vector2 v) => p.SetValue(PixelCentres(V(v, p), p));
    public static void SetValue(EffectParameter p, Vector3 v) => p.SetValue(V(v, p));
    public static void SetValue(EffectParameter p, Vector4 v) => p.SetValue(V(v, p));
    public static void SetValue(EffectParameter p, Quaternion v) => p.SetValue(Q(v, p));
    public static void SetValue(EffectParameter p, Matrix v) => p.SetValue(M(v, p));
    // Arrays (bone palettes, light lists) are passed through untouched unless they hold a NaN, so the common
    // case allocates nothing; only an array that needs fixing is copied.
    public static void SetValue(EffectParameter p, float[] v) => p.SetValue(HasNaN(v) ? Fixed(v, p) : v);
    public static void SetValue(EffectParameter p, Vector2[] v) => p.SetValue(HasNaN(v) ? Fixed(v, p) : v);
    public static void SetValue(EffectParameter p, Vector3[] v) => p.SetValue(HasNaN(v) ? Fixed(v, p) : v);
    public static void SetValue(EffectParameter p, Vector4[] v) => p.SetValue(HasNaN(v) ? Fixed(v, p) : v);
    public static void SetValue(EffectParameter p, Matrix[] v) => p.SetValue(HasNaN(v) ? Fixed(v, p) : v);

    // Copies with NaNs replaced. Separate methods so the lambdas' closures are only allocated when needed.
    static float[] Fixed(float[] v, EffectParameter p) => Array.ConvertAll(v, x => F(x, p));
    static Vector2[] Fixed(Vector2[] v, EffectParameter p) => Array.ConvertAll(v, x => V(x, p));
    static Vector3[] Fixed(Vector3[] v, EffectParameter p) => Array.ConvertAll(v, x => V(x, p));
    static Vector4[] Fixed(Vector4[] v, EffectParameter p) => Array.ConvertAll(v, x => V(x, p));
    static Matrix[] Fixed(Matrix[] v, EffectParameter p) => Array.ConvertAll(v, x => M(x, p));

    /// <summary>Whether any float in the array is NaN (NaN is the only value not equal to itself).</summary>
    static bool HasNaN<T>(T[]? v) where T : unmanaged
    {
        if (v == null) return false;
        foreach (float x in System.Runtime.InteropServices.MemoryMarshal.Cast<T, float>(v.AsSpan()))
            if (float.IsNaN(x)) return true;
        return false;
    }
}
