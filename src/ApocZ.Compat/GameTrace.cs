using System.Reflection;

namespace ApocZ.Compat;

/// <summary>
/// Developer traces for chasing the original game's bugs. APOCZ_TRACE_AMMO=1 logs the local player's weapon and ammo
/// state whenever it changes: the weapon, rounds in the magazine (and its size), the reload "total", whether a reload
/// is running, whether the player is in a vehicle, and the ammo items for that weapon in the inventory (how many, and
/// the rounds left in them). Used to see where rounds appear from in the community's infinite-ammo reports.
/// </summary>
public static class GameTrace
{
    static readonly bool Ammo = Environment.GetEnvironmentVariable("APOCZ_TRACE_AMMO") == "1";
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    static string? _last;

    static object? Get(object? o, string name) =>
        o == null ? null : o.GetType().GetField(name, Any)?.GetValue(o) ?? o.GetType().GetProperty(name, Any)?.GetValue(o);

    static readonly bool Vehicles = Environment.GetEnvironmentVariable("APOCZ_TRACE_VEHICLES") == "1";
    static double _nextVehicles;

    /// <summary>APOCZ_TRACE_VEHICLES=1: twice a second, vehicle 0 (position, speed, who is in which seat), this
    /// player, and every other player (position, in a vehicle or not).</summary>
    static void TraceVehicles()
    {
        double now = Clock.Elapsed.TotalSeconds;
        if (now < _nextVehicles) return;
        _nextVehicles = now + 0.5;
        try
        {
            var engine = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "EGEngine");
            if (engine?.GetType("EGEngine.EGENetWorkNext")?.GetField("networkSession", Any)?.GetValue(null) == null) return;
            string P(object? p) => p == null ? "-" : $"{Get(p, "gamerTag")}@{Pos(Get(p, "vecPosition"))}{(Get(p, "IsAttached0") is true ? "[in]" : "")}";
            static string Pos(object? v) => v is Microsoft.Xna.Framework.Vector3 x ? $"({x.X:0},{x.Z:0})" : "?";
            var car = (engine.GetType("EGEngine.AIBase")?.GetField("AllVehicles", Any)?.GetValue(null) as Array)?.GetValue(0);
            string seats = Get(car, "AttachedPlayer") is Array s ? string.Join(",", s.Cast<object?>().Select((x, i) => x == null ? null : $"{i}:{Get(x, "gamerTag")}").Where(x => x != null)) : "";
            var players = engine.GetType("EGEngine.LevelBaseMenu")?.GetField("Players", Any)?.GetValue(null) as Array;
            int index = engine.GetType("EGEngine.EndGameEngine")?.GetField("controllingPlayer", Any)?.GetValue(null) is Microsoft.Xna.Framework.PlayerIndex pi ? (int)pi : 0;
            var others = (engine.GetType("EGEngine.EGENetWorkNext")?.GetField("NetPlayers", Any)?.GetValue(null) as Array)?.Cast<object?>()
                .Where(p => p != null && Get(p, "NetGamerRef") != null).Select(P) ?? [];
            Console.Error.WriteLine($"[veh] {now,7:0.0}s car0 {Pos(Get(car, "Position"))} speed {Get(car, "Speed"):0.0} seats [{seats}] | me {P(players?.GetValue(index))} | others {string.Join(" ", others)}");
        }
        catch (Exception e) { Console.Error.WriteLine("[veh] trace failed: " + e.Message); _nextVehicles = now + 10; }
    }

    /// <summary>Called once a frame (main thread).</summary>
    public static void Frame()
    {
        if (Vehicles) TraceVehicles();
        if (!Ammo) return;
        try
        {
            var engine = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "EGEngine");
            if (engine == null) return;
            var players = engine.GetType("EGEngine.LevelBaseMenu")?.GetField("Players", Any)?.GetValue(null) as Array;
            int index = engine.GetType("EGEngine.EndGameEngine")?.GetField("controllingPlayer", Any)?.GetValue(null) is Microsoft.Xna.Framework.PlayerIndex p ? (int)p : 0;
            var player = players?.GetValue(index);
            var fps = Get(player, "fpsWeapon");
            var weapon = Get(fps, "CurrentWeapon");
            if (weapon == null) return;
            var type = Get(weapon, "WepType");
            string state = $"{type} mag {Get(weapon, "BulletsInMag")}/{Get(weapon, "BulletsMagMax")} total {Get(weapon, "BulletsTotal")}" +
                           $" reloading {Get(fps, "ReloadingWeapon")} inVehicle {Get(player, "IsAttached0")}";

            // Ammo items for this weapon: inventory items in the equipment category (1024) of the weapon's ammo type.
            object? ammoType = engine.GetType("EGEngine.WeaponsCls")?.GetMethod("GetAmmoType", Any)?.Invoke(null, [type]);
            int items = 0, rounds = 0;
            if (ammoType != null && engine.GetType("EGEngine.AIBase")?.GetField("PlayerInventory", Any)?.GetValue(null) is { } inventory
                && Get(inventory, "InventoryArray") is Array pockets)
            {
                ushort wanted = Convert.ToUInt16(ammoType);
                foreach (var pocket in pockets)
                {
                    if (Get(pocket, "list") is not Array list || Get(pocket, "slotCount") is not int slots) continue;
                    for (int i = 0; i < slots && i < list.Length; i++)
                    {
                        var entry = list.GetValue(i);
                        if (Get(entry, "desc") is not ushort desc || (desc & 1024) == 0 || Convert.ToUInt16(Get(entry, "ItemType")) != wanted) continue;
                        items++;
                        rounds += Convert.ToInt32(Get(Get(entry, "item"), "reserved0") ?? 0);
                    }
                }
            }
            state += $" | ammo items {items}, rounds in them {rounds}";
            if (state == _last) return;
            _last = state;
            Console.Error.WriteLine($"[ammo] {Clock.Elapsed.TotalSeconds,8:0.00}s {state}");
        }
        catch (Exception e)
        {
            if (_last != "failed") Console.Error.WriteLine("[ammo] trace failed: " + e.Message);
            _last = "failed";
        }
    }
}
