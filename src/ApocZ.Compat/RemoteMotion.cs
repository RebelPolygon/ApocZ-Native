using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;

namespace ApocZ.Compat;

/// <summary>
/// Smoother movement for other players, with no extra network traffic.
///
/// Between position updates (about 1.25 a second) the game moves a remote player's target along their facing at their
/// "Speed", which it sends as a whole number: 3.6 units a tick is predicted as 3. Each position update then snaps the
/// target forward, and the drawn player lurches (about 14 units in one tick instead of 3).
///
/// Instead, each player's real velocity is measured from consecutive position updates. Between updates the target runs
/// ahead from the last known position at that velocity, turned by however much the player has turned since (so a
/// player walking a curve is predicted on the curve). When their state says they stopped, the target stops with them.
/// The game's own follower then moves the drawn player smoothly towards the target, as before.
/// </summary>
public static class RemoteMotion
{
    sealed class Track
    {
        public Vector3 Known;          // last position received
        public long KnownTick;         // this player's tick count when it arrived
        public float KnownYaw;         // their facing then
        public Vector2 Velocity;       // units per tick, X/Z
        public bool HasKnown, HasVelocity;
        public long Ticks;             // ticks this player has been updated
        public Vector2 LastTarget;     // the target this tick, before an update replaces it
        public Vector2 Residual;       // what an update corrected, faded out over the following ticks
    }

    static readonly ConditionalWeakTable<object, Track> Tracks = [];
    static readonly bool Off = Environment.GetEnvironmentVariable("APOCZ_NET_PLAIN") == "1";
    const BindingFlags I = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    static FieldInfo? _target, _angles, _speed, _side;

    static void Fields(Type t)
    {
        if (_target != null) return;
        _target = t.GetField("vecTargetPosition", I);
        _angles = t.GetField("Angles", I);
        _speed = t.GetField("Speed", I);
        _side = t.GetField("SideStep", I);
    }

    static float Yaw(object player) => _angles?.GetValue(player) is Vector3 a ? MathHelper.ToRadians(a.X) : 0;

    /// <summary>A position update for a remote player was just stored in its vecTargetPosition (update thread).</summary>
    public static void OnPosition(object player)
    {
        if (Off) return;
        Fields(player.GetType());
        if (_target?.GetValue(player) is not Vector3 known) return;
        var t = Tracks.GetOrCreateValue(player);
        if (t.HasKnown)
        {
            long dt = t.Ticks - t.KnownTick;
            var moved = new Vector2(known.X - t.Known.X, known.Z - t.Known.Z);
            if (dt >= 4 && dt <= 90 && moved.LengthSquared() < 1500f * 1500f)
            {
                // The average velocity points along the chord of the last interval, half a turn behind their heading now.
                float halfTurn = WrapAngle(Yaw(player) - t.KnownYaw) / 2;
                var chord = Vector3.Transform(new Vector3(moved.X / dt, 0, moved.Y / dt), Matrix.CreateRotationY(halfTurn));
                var v = new Vector2(chord.X, chord.Z);
                t.Velocity = t.HasVelocity ? Vector2.Lerp(t.Velocity, v, 0.7f) : v;
                t.HasVelocity = true;
            }
            else t.HasVelocity = false;   // a gap, a respawn or a teleport: start over
            // Rather than jump from where it was heading to the new position, keep the difference and fade it out.
            var jump = t.LastTarget - new Vector2(known.X, known.Z);
            t.Residual = t.HasVelocity && jump.LengthSquared() < 400f * 400f ? jump : Vector2.Zero;
        }
        t.Known = known;
        t.KnownTick = t.Ticks;
        t.KnownYaw = Yaw(player);
        t.HasKnown = true;
    }

    /// <summary>Each tick, after the game has advanced the remote player's target (update thread).</summary>
    public static void Predict(object player)
    {
        if (Off) return;
        Fields(player.GetType());
        var t = Tracks.GetOrCreateValue(player);
        t.Ticks++;
        if (_target?.GetValue(player) is not Vector3 target) return;
        t.LastTarget = new Vector2(target.X, target.Z);
        if (!t.HasKnown || !t.HasVelocity) return;
        float speed = _speed?.GetValue(player) is float s ? s : 0, side = _side?.GetValue(player) is float d ? d : 0;
        if (speed == 0 && side == 0) { t.Residual = Vector2.Zero; return; }   // stopped: the target stays put (the next update corrects it)
        long ahead = Math.Min(t.Ticks - t.KnownTick, 36);   // no further than ~1.2 s past the last update
        var next = new Vector3(t.Known.X, target.Y, t.Known.Z);
        // Turn the measured velocity by how far they've turned since, spread over the time ahead (an arc).
        float turn = WrapAngle(Yaw(player) - t.KnownYaw);
        for (long i = 1; i <= ahead; i++)
        {
            var step = Vector3.Transform(new Vector3(t.Velocity.X, 0, t.Velocity.Y), Matrix.CreateRotationY(turn * i / ahead));
            next.X += step.X;
            next.Z += step.Z;
        }
        t.Residual *= 0.85f;   // mostly gone within ~15 ticks (half a second)
        next.X += t.Residual.X;
        next.Z += t.Residual.Y;
        t.LastTarget = new Vector2(next.X, next.Z);
        _target!.SetValue(player, next);
    }

    static float WrapAngle(float a)
    {
        while (a > MathF.PI) a -= MathF.Tau;
        while (a < -MathF.PI) a += MathF.Tau;
        return a;
    }
}
