using System.Reflection;
using Microsoft.Xna.Framework;

namespace ApocZ.Compat;

/// <summary>
/// Getting out of a vehicle. The original puts the player 200 units (about 5 m) to the left of the vehicle's centre,
/// checked only by a ray against buildings: you could land ~17 ft away, on top of a dumpster, or wedged against a
/// prop, and the other side was never tried.
///
/// After the game has placed the player, this picks the first clear spot of: the left side, the right side (about
/// 2.5 m from the centre), behind and in front (about 4.5 m). A spot is clear if a ray from the vehicle to it hits
/// nothing in the level's collision (buildings and props, the test bullets use), nothing stands on it above the
/// ground (a dumpster, a wall top), and it isn't a steep drop or climb from the vehicle. If none is clear, the
/// game's own placement stays.
///
/// A vehicle still rolling when you get out keeps coasting (its speed only decays by 2% a tick), so the spot ahead of
/// its travel is never used, and the side spots move back towards where it came from (further the faster it goes) and a
/// little further out: it rolls away from you, not over you.
/// </summary>
public static class VehicleExit
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    const float Side = 100, Ends = 180, Chest = 50, EyeHeight = 64, MaxStep = 110;
    static readonly bool Off = Environment.GetEnvironmentVariable("APOCZ_ORIGINAL_VEHICLE_EXIT") == "1";
    static MethodInfo? _ray, _height;

    /// <summary>End of VehicleCls.GetOutOfTruck(qIndex, player) (update thread).</summary>
    public static void Place(object vehicle, int qIndex, object player)
    {
        if (Off) return;
        try
        {
            var v = vehicle.GetType();
            if (v.GetField("vposition", Any)?.GetValue(vehicle) is not Vector3 centre || v.GetField("vdirection", Any)?.GetValue(vehicle) is not Vector3 heading) return;
            var engine = v.Assembly;
            _ray ??= engine.GetType("EGEngine.LevelOutside")?.GetMethods(Any).FirstOrDefault(m => m.Name == "RayCast" && m.GetParameters().Length == 5);
            _height ??= engine.GetType("EGEngine.HeightMapPhysics")?.GetMethods(Any).FirstOrDefault(m => m.Name == "GetHeight" && m.GetParameters().Length == 1);
            if (_ray == null || _height == null) return;

            var forward = new Vector3(heading.X, 0, heading.Z);
            if (forward.LengthSquared() < 1e-4f) forward = Vector3.UnitZ;
            forward.Normalize();
            var right = Vector3.Cross(forward, Vector3.UnitY);   // the original exits towards -right (the left)
            float groundHere = Height(centre);

            // Where it's heading: forward or backward (inReverse is -1 when reversing), and how fast (units a tick).
            float speed = v.GetField("speed", Any)?.GetValue(vehicle) is float sp ? Math.Abs(sp) : 0;
            float sign = v.GetField("inReverse", Any)?.GetValue(vehicle) is float r && r < 0 ? -1 : 1;
            bool rolling = speed > 1;   // a player walks at about 3-4 units a tick
            var travel = forward * sign;
            var back = rolling ? -travel * Math.Min(speed * 15, 140) : Vector3.Zero;   // side spots move towards where it came from
            float side = rolling ? Side + 30 : Side;

            var spots = new List<(string Name, Vector3 Offset)>
            {
                ("left", -right * side + back),
                ("right", right * side + back),
                (sign > 0 ? "behind" : "in front", -travel * Ends),
            };
            if (!rolling) spots.Add(("in front", forward * Ends));
            foreach (var (name, offset) in spots)
            {
                float distance = offset.Length();
                var direction = offset / distance;
                var target = centre + offset;
                float ground = Height(target);
                if (Math.Abs(ground - groundHere) > MaxStep) continue;   // a drop or a bank
                // Nothing between the vehicle and the spot (at chest height, with a little room past it)...
                var from = new Vector3(centre.X, Math.Max(groundHere, ground) + Chest, centre.Z);
                if (Hit(from, direction, out var hit) && Vector3.Distance(from, hit) < distance + 30) continue;
                // ...and nothing standing on the spot (looking down from above head height).
                var above = new Vector3(target.X, ground + 160, target.Z);
                if (Hit(above, -Vector3.UnitY, out hit) && hit.Y > ground + 25 && hit.Y < ground + 160) continue;

                var spot = new Vector3(target.X, ground + EyeHeight, target.Z);
                var p = player.GetType();
                p.GetField("vecPosition", Any)?.SetValue(player, spot);
                p.GetField("tmpPrevPosition", Any)?.SetValue(player, spot);
                if (p.GetField("vecHeadPosition", Any)?.GetValue(player) is Vector3[] head && qIndex >= 0 && qIndex < head.Length) head[qIndex] = spot;
                Console.Error.WriteLine($"[vehicle] got out {name} of the vehicle{(rolling ? $" (it was rolling at {speed:0.0}, so away from its path)" : "")}");
                return;
            }
            Console.Error.WriteLine("[vehicle] no clear spot around the vehicle; using the game's own");
        }
        catch (Exception e) { Console.Error.WriteLine("[vehicle] exit placement failed: " + e.Message); }
    }

    static float Height(Vector3 at)
    {
        object[] args = [at];
        return Convert.ToSingle(_height!.Invoke(null, args));
    }

    static bool Hit(Vector3 origin, Vector3 direction, out Vector3 hitPos)
    {
        object[] args = [0, origin, direction, Vector3.Zero, Vector3.UnitY];
        var material = _ray!.Invoke(null, args);
        hitPos = (Vector3)args[3];
        return material?.ToString() != "Undefined";
    }
}

/// <summary>
/// The v1.3 "vehicle teleport". A local player in a passenger seat (not the driver) never had their own position moved
/// with the vehicle: it stayed where they got in. Their machine kept reporting that spot, so to everyone else they
/// snapped back to it at every position update and then jumped to the car when they got out ("pressing X teleports
/// you back to the vehicle"). This was most visible after the driver left and the car came to rest far from where they
/// boarded. Now, every tick, a local passenger's position follows the vehicle they're in, as the driver's does.
/// </summary>
public static class VehicleSeats
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    static readonly bool Off = Environment.GetEnvironmentVariable("APOCZ_ORIGINAL_PASSENGERS") == "1";
    static FieldInfo? _attached, _seat, _position, _vehicles, _players, _controlling;

    /// <summary>End of PlayerBase.Update (update thread).</summary>
    public static void FollowVehicle(object player)
    {
        if (Off) return;
        var t = player.GetType();
        _attached ??= t.GetField("IsAttached0", Any);
        _seat ??= t.GetField("vehicleSeat", Any);
        if (_attached?.GetValue(player) is not true || _seat?.GetValue(player) is not int seat || seat <= 0) return;
        var engine = t.Assembly;
        _players ??= engine.GetType("EGEngine.LevelBaseMenu")?.GetField("Players", Any);
        _controlling ??= engine.GetType("EGEngine.EndGameEngine")?.GetField("controllingPlayer", Any);
        int index = _controlling?.GetValue(null) is PlayerIndex p ? (int)p : 0;
        if ((_players?.GetValue(null) as Array)?.GetValue(index) != player) return;   // the local player only
        _vehicles ??= engine.GetType("EGEngine.AIBase")?.GetField("AllVehicles", Any);
        if (_vehicles?.GetValue(null) is not Array vehicles) return;
        foreach (var vehicle in vehicles)
        {
            if (vehicle == null || vehicle.GetType().GetField("AttachedPlayer", Any)?.GetValue(vehicle) is not Array seats
                || seat >= seats.Length || seats.GetValue(seat) != player) continue;
            if (vehicle.GetType().GetProperty("Position", Any)?.GetValue(vehicle) is Vector3 at && float.IsFinite(at.X) && float.IsFinite(at.Z))
            {
                _position ??= t.GetField("vecPosition", Any);
                _position?.SetValue(player, at);
            }
            return;
        }
    }
}

