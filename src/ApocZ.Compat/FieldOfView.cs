using Microsoft.Xna.Framework;

namespace ApocZ.Compat;

/// <summary>
/// Field of View (settings.json, "Detail": { "FieldOfView": 0 | 95 | 100 | ... }: horizontal degrees at 16:9; 0 is
/// Console, 60 degrees vertical, about 91 horizontal).
///
/// The game builds each gameplay view from the player's Zoom, a vertical angle that it sets per state (hip 60 degrees,
/// iron sights 45, scopes down to about 9, third person about 51, vehicles 45) and eases between. The relinker sends
/// those projections here (Relinker.FieldOfView.cs), and each angle is widened by the same factor on its tangent:
/// tan(new / 2) = k * tan(old / 2). That keeps every zoom level's magnification relative to the hip view, and the game's
/// own state stays in console units. The gun in the player's hands keeps its own projection (and the scope overlay its
/// thresholds), as do menus and Set Character. Frustum culling and the lighting follow the drawn projection.
/// </summary>
public static class FieldOfView
{
    public static readonly int[] Choices = [0, 95, 100, 105, 110, 115, 120];
    const float ConsoleVertical = MathF.PI / 3;
    static readonly float ConsoleHorizontal = 2 * MathF.Atan(MathF.Tan(ConsoleVertical / 2) * 16 / 9);   // ~91.5 degrees

    public static string Label(int setting) => setting <= 0 ? "Console" : $"{setting}°";

    /// <summary>The widening factor on tan(angle / 2) for the current setting (1 for Console).</summary>
    public static float Scale
    {
        get
        {
            int degrees = PortSettings.Current.Detail.FieldOfView;
            if (degrees <= 0) return 1;
            float h = Math.Clamp(degrees, 80, 130) * MathF.PI / 180;
            return MathF.Tan(h / 2) / MathF.Tan(ConsoleHorizontal / 2);
        }
    }

    /// <summary>In place of Matrix.CreatePerspectiveFieldOfView in PlayerBase.Update (simulation thread).</summary>
    public static Matrix GameplayProjection(float fieldOfView, float aspectRatio, float nearPlane, float farPlane)
    {
        float k = Scale;
        if (k != 1 && fieldOfView > 0 && fieldOfView < MathF.PI)
            fieldOfView = MathF.Min(2 * MathF.Atan(k * MathF.Tan(fieldOfView / 2)), 3.0f);
        return Matrix.CreatePerspectiveFieldOfView(fieldOfView, aspectRatio, nearPlane, farPlane);
    }
}
