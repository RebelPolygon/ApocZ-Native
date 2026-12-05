using System.Diagnostics;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

namespace ApocZ.Compat;

/// <summary>
/// Developer aid for multiplayer tests: APOCZ_NET_AUTO=host, join or bot walks this copy from the title to a session on
/// its own, pressing buttons according to the menu that is actually showing (timed scripts drift when several copies
/// load at once). host: Multiplayer, then Create Session. join: Multiplayer, wait until a session is listed, then join
/// the first one. bot: hosts, then walks in a circle, and comes over to each player who joins (about 5 m away) so they
/// can see it.
/// </summary>
static class NetAuto
{
    static readonly string? Mode = Environment.GetEnvironmentVariable("APOCZ_NET_AUTO")?.ToLowerInvariant() switch
    {
        "host" => "host",
        "join" => "join",
        "bot" => "bot",
        "spectate" => "spectate",   // hosts, then stands near each player who joins, watching them
        "browse" => "browse",   // stops in the Multiplayer menu (for mouse tests)
        _ => null,
    };

    public static bool Enabled => Mode != null;

    static readonly Stopwatch Clock = Stopwatch.StartNew();
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    static Type? _network;
    static Type? Network => _network ??= AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "EGEngine")?.GetType("EGEngine.EGENetWorkNext");
    static Buttons _button;
    static double _pressedAt = double.MinValue, _nextPress, _menuSince;
    static string? _menu;
    static bool _done;

    static NetAuto()
    {
        if (Mode == "bot")
            ApocZ.Net.Chat.Received += (who, text) =>
            {
                if (who != "Bot" && !text.StartsWith("I heard")) ApocZ.Net.Chat.Send($"I heard \"{text}\"");
            };
    }

    /// <summary>APOCZ_CHAT_SAY="seconds:text;seconds:text": says each line that many seconds after joining a session.</summary>
    static readonly List<(double At, string Text)> Say = [.. (Environment.GetEnvironmentVariable("APOCZ_CHAT_SAY") ?? "")
        .Split(';', StringSplitOptions.RemoveEmptyEntries).Select(e => (double.Parse(e[..e.IndexOf(':')], System.Globalization.CultureInfo.InvariantCulture), e[(e.IndexOf(':') + 1)..]))];

    /// <summary>Start of every menu's input handling (update thread).</summary>
    public static void OnMenu(object menu)
    {
        if (Mode == null || _done) return;
        string name = menu.GetType().Name;
        double now = Clock.Elapsed.TotalSeconds;
        if (name != _menu)
        {
            Console.Error.WriteLine($"[auto] {name}");
            _menu = name;
            _menuSince = now;
            _nextPress = now + 1.5;   // let it settle before pressing
        }
        if (now < _nextPress) return;

        switch (name)
        {
            case "MainMenu":
                Press(Buttons.A, now);
                break;
            case "XBoxLiveMenu" when Mode == "browse":
                return;
            case "XBoxLiveMenu" when Mode is "host" or "bot" or "spectate":
                Press(Buttons.A, now);   // Create Session (selected when the menu opens)
                break;
            case "XBoxLiveMenu":
                var sessions = Network?.GetMethod("GetAvailableSessions", Any)?.Invoke(null, null) as System.Collections.ICollection;
                if (sessions is not { Count: > 0 }) return;
                bool listActive = menu.GetType().GetField("AvailableSessionListActive", Any)?.GetValue(menu) is true;
                Press(listActive ? Buttons.A : Buttons.DPadRight, now);
                break;
            default:
                if (now - _menuSince > 1.5) Press(Buttons.Start, now);   // title and other screens on the way
                break;
        }
    }

    static void Press(Buttons button, double now)
    {
        _button = button;
        _pressedAt = now;
        _nextPress = now + 3;   // if nothing happened, press again
        Console.Error.WriteLine($"[auto] press {button} in {_menu}");
    }

    /// <summary>The button being pressed now (a short tap), for InputHooks.</summary>
    public static Buttons Held()
    {
        if (KillTimes.Count > 0) KillOnCue();
        if (Mode == null) return 0;
        if (PlaceTentAfter > 0 && _done && !_placedTent && Clock.Elapsed.TotalSeconds - _inWorldSince > PlaceTentAfter) PlaceTent();
        if (!_done && Network?.GetField("networkSession", Any)?.GetValue(null) != null)
        {
            _done = true;
            _inWorldSince = Clock.Elapsed.TotalSeconds;
            Console.Error.WriteLine("[auto] in a session" + (Mode == "bot" ? "; walking in circles, waiting for players" : "; done"));
        }
        if (Mode is "bot" or "spectate" && _done) Bot();
        if (Mode == "join" && _done && GoToZombie) ApproachZombie();
        if (Mode == "join" && _done && VehicleRole != null) VehicleScript();
        if (Mode == "join" && _done && DieAfter > 0) DieOnCue();
        if (TraceRemote && _done) Trace();
        if (_done) foreach (var line in Say.Where(l => Clock.Elapsed.TotalSeconds - _inWorldSince >= l.At).ToList()) { Say.Remove(line); ApocZ.Net.Chat.Send(line.Text); }
        return Clock.Elapsed.TotalSeconds - _pressedAt < 0.2 ? _button : 0;
    }

    // ---- APOCZ_TRACE_REMOTE=1: the first remote player's simulated position each tick ------------------------------

    static readonly bool TraceRemote = Environment.GetEnvironmentVariable("APOCZ_TRACE_REMOTE") == "1";
    static long _traceTick = -1;

    static void Trace()
    {
        long tick = FrameSync.ShownTick;
        if (tick == _traceTick) return;
        _traceTick = tick;
        if (Network?.GetField("NetPlayers", Any)?.GetValue(null) is not Array remote) return;
        foreach (var p in remote)
        {
            if (p == null || p.GetType().GetField("NetGamerRef", Any)?.GetValue(p) == null) continue;
            var t = p.GetType();
            var pos = (Vector3)t.GetField("vecPosition", Any)!.GetValue(p)!;
            var target = (Vector3)t.GetField("vecTargetPosition", Any)!.GetValue(p)!;
            var angles = (Vector3)t.GetField("Angles", Any)!.GetValue(p)!;
            Console.Error.WriteLine($"[remote] {tick} {Clock.Elapsed.TotalMilliseconds:0} {pos.X:0.0} {pos.Z:0.0} {target.X:0.0} {target.Z:0.0} {angles.X:0.0}");
            return;
        }
    }

    // ---- APOCZ_VEHICLE_ROLE=driver|passenger (join): two copies share vehicle 0 ---------------------------------
    //
    // Both go to vehicle 0 (the same car on every machine) once their download is done. The driver gets in first, and
    // once the passenger is in, it drives forward for a few seconds, waits a few more, then leaves the session
    // (APOCZ_DRIVER_GONE=quit) or stops sending anything (=lag; the others time it out after 10 s). The passenger gets
    // in once the driver is seated and gets out APOCZ_PASSENGER_EXIT_AFTER seconds later (default 20).

    static readonly string? VehicleRole = Environment.GetEnvironmentVariable("APOCZ_VEHICLE_ROLE")?.ToLowerInvariant();
    static readonly string DriverGone = Environment.GetEnvironmentVariable("APOCZ_DRIVER_GONE")?.ToLowerInvariant() ?? "quit";
    static readonly double PassengerExitAfter = double.TryParse(Environment.GetEnvironmentVariable("APOCZ_PASSENGER_EXIT_AFTER"),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double e) ? e : 20;
    static int _vehicleStep;
    static double _vehicleAt = -1, _stepAt;
    static float _rightTrigger;

    /// <summary>The right trigger (accelerate) the vehicle script holds.</summary>
    public static float RightTrigger() => _rightTrigger;

    static void VehicleScript()
    {
        var engine = Network?.Assembly;
        if (engine?.GetType("EGEngine.ApocZSaveDataCls")?.GetField("SyncingToServer", Any)?.GetValue(null) is not false) return;
        double now = Clock.Elapsed.TotalSeconds;
        if (_vehicleAt < 0) { _vehicleAt = now; _stepAt = now + 4; return; }
        if (now < _stepAt) return;
        var vehicles = engine!.GetType("EGEngine.AIBase")!.GetField("AllVehicles", Any)!.GetValue(null) as Array;
        var car = vehicles?.GetValue(0);
        if (car == null) return;
        var seats = (Array)car.GetType().GetField("AttachedPlayer", Any)!.GetValue(car)!;
        bool driverIn = seats.GetValue(0) != null, passengerIn = seats.GetValue(1) != null;
        var me = LocalPlayer(engine);
        void Step(string what, double wait) { Console.Error.WriteLine($"[auto] {VehicleRole}: {what}"); _vehicleStep++; _stepAt = now + wait; }
        bool driver = VehicleRole == "driver";
        switch (_vehicleStep)
        {
            case 0:
            {
                var at = (Vector3)car.GetType().GetProperty("Position", Any)!.GetValue(car)!;
                var spot = at + new Vector3(driver ? 160 : -160, 60, 0);
                me.GetType().GetField("vecPosition", Any)!.SetValue(me, spot);
                Face(me, at - spot);
                Step($"went to vehicle 0 at {at}", 3);
                break;
            }
            case 1:
                if (!driver && !driverIn) { _stepAt = now + 1; return; }   // the passenger waits for the driver
                Press(Buttons.DPadUp, now); Step("opened the vehicle menu", 2);
                break;
            case 2:
                Press(Buttons.X, now); Step("pressed X to get in", 3);
                break;
            case 3 when !Seated(seats, me):
                _vehicleStep = 1; _stepAt = now + 1;   // didn't get in: open the menu and try again
                Console.Error.WriteLine($"[auto] {VehicleRole}: not seated yet; trying again");
                break;
            case 3 when driver:
                if (!passengerIn) { _stepAt = now + 1; return; }
                _rightTrigger = 1; Step("passenger is in; driving", 5);
                break;
            case 4 when driver:
                _rightTrigger = 0; Step("let go of the accelerator", 4);
                break;
            case 5 when driver:
                if (DriverGone == "lag") { ApocZ.Net.NetDebug.Frozen = true; Step("lagging out (sending nothing)", 9999); }
                else { Console.Error.WriteLine("[auto] driver: quitting"); Environment.Exit(0); }
                break;
            case 3:
                Step($"seated; getting out in {PassengerExitAfter:0} s", PassengerExitAfter);
                break;
            case 4:
                Press(Buttons.X, now); Step("pressed X to get out", 9999);
                break;
        }
    }

    static bool Seated(Array seats, object me) => seats.Cast<object?>().Any(s => s == me);

    // ---- APOCZ_DIE_AFTER=seconds (join): die that long after the download is done, through the game's own death ----

    static readonly double DieAfter = double.TryParse(Environment.GetEnvironmentVariable("APOCZ_DIE_AFTER"),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d) ? d : 0;
    static bool _died;
    static double _syncedForDeath = -1;

    static void DieOnCue()
    {
        if (_died) return;
        var engine = Network?.Assembly;
        if (engine?.GetType("EGEngine.ApocZSaveDataCls")?.GetField("SyncingToServer", Any)?.GetValue(null) is not false) return;
        double now = Clock.Elapsed.TotalSeconds;
        if (_syncedForDeath < 0) { _syncedForDeath = now; return; }
        if (now - _syncedForDeath < DieAfter) return;
        _died = true;
        var me = LocalPlayer(engine!);
        var death = me.GetType().GetMethods(Any).First(m => m.Name == "ProcessDeath" && m.GetParameters().Length == 2);
        var type = Enum.ToObject(death.GetParameters()[0].ParameterType, 1);   // Body
        object[] args = [type, Vector3.UnitZ];
        death.Invoke(me, args);
        Console.Error.WriteLine($"[auto] died on cue at {me.GetType().GetField("vecPosition", Any)!.GetValue(me)}");
    }

    // ---- APOCZ_KILL_ZOMBIES_AT="50,60": at those times (seconds after start), kill every zombie within 2000 units ----
    // through the game's own path (as its knife does: the zombie grid, then KillZombie), so each becomes a ragdoll.

    static readonly List<double> KillTimes = (Environment.GetEnvironmentVariable("APOCZ_KILL_ZOMBIES_AT") ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(t => double.Parse(t, System.Globalization.CultureInfo.InvariantCulture)).OrderBy(t => t).ToList();

    static void KillOnCue()
    {
        if (Clock.Elapsed.TotalSeconds < KillTimes[0]) return;
        KillTimes.RemoveAt(0);
        try
        {
            var engine = AppDomain.CurrentDomain.GetAssemblies().First(a => a.GetName().Name == "EGEngine");
            var ai = engine.GetType("EGEngine.AIBase")!;
            if (ai.GetField("AllZombies", Any)?.GetValue(null) is not System.Collections.IList zombies) return;
            var mine = (Vector3)LocalPlayer(engine).GetType().GetField("vecPosition", Any)!.GetValue(LocalPlayer(engine))!;
            var gridKill = engine.GetType("EGEngine.ZombiePositionGrid")?.GetMethods(Any).FirstOrDefault(m => m.Name == "Kill" && m.GetParameters().Length == 5);
            int killed = 0;
            foreach (var z in zombies)
            {
                if (z == null) continue;
                var t = z.GetType();
                if (Convert.ToSingle(t.GetField("Health", Any)?.GetValue(z) ?? t.GetProperty("Health", Any)?.GetValue(z) ?? 0) <= 0) continue;
                if ((t.GetProperty("Position", Any)?.GetValue(z) ?? t.GetField("Position", Any)?.GetValue(z)) is not Vector3 at) continue;
                var dir = at - mine;
                if (dir.LengthSquared() > 2000f * 2000f) continue;
                dir.Normalize();
                var horde = t.GetField("BotHordeRef", Any)?.GetValue(z);
                if (horde != null && gridKill != null)
                {
                    var p = gridKill.GetParameters();
                    gridKill.Invoke(null, [horde, dir, Convert.ChangeType(0, p[2].ParameterType), Enum.ToObject(p[3].ParameterType, 1), true]);
                }
                t.GetMethods(Any).FirstOrDefault(m => m.Name == "KillZombie" && m.DeclaringType == t)?.Invoke(z, [dir]);
                killed++;
            }
            Console.Error.WriteLine($"[auto] killed {killed} zombies near the player");
        }
        catch (Exception e) { Console.Error.WriteLine("[auto] kill failed: " + (e.InnerException ?? e).Message); }
    }

    // ---- APOCZ_PLACE_TENT=seconds (with APOCZ_NET_AUTO): put up a tent where the player stands, as the game does with
    // a tent kit (InventoryCls.UseItem): into the player's tent save, then dropped into the world through the host. ----

    static readonly double PlaceTentAfter = double.TryParse(Environment.GetEnvironmentVariable("APOCZ_PLACE_TENT"),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double pt) ? pt : 0;
    static bool _placedTent;

    static void PlaceTent()
    {
        _placedTent = true;
        try
        {
            var engine = AppDomain.CurrentDomain.GetAssemblies().First(a => a.GetName().Name == "EGEngine");
            var me = LocalPlayer(engine);
            var item = Activator.CreateInstance(engine.GetType("EGEngine.ItemCls")!)!;
            var it = item.GetType();
            it.GetField("uid", Any)!.SetValue(item, (ushort)engine.GetType("EGEngine.WorldItemsCls")!.GetProperty("UniqueId", Any)!.GetValue(null)!);
            it.GetField("desc", Any)!.SetValue(item, (ushort)1025);
            var pos = (Vector3)me.GetType().GetField("vecPosition", Any)!.GetValue(me)! - new Vector3(0, 66, 0);
            it.GetField("pos", Any)!.SetValue(item, pos);
            var session = engine.GetType("EGEngine.EGENetWorkNext")!.GetField("networkSession", Any)!.GetValue(null)!;
            var local = ((System.Collections.IList)session.GetType().GetProperty("LocalGamers")!.GetValue(session)!)[0]!;
            it.GetField("ownerNetId", Any)!.SetValue(item, (byte)local.GetType().GetProperty("Id")!.GetValue(local)!);
            engine.GetType("EGEngine.ApocZSaveDataCls")!.GetMethod("AddTentOrContents", Any)!.Invoke(null, [item]);
            var world = engine.GetType("EGEngine.AIBase")!.GetField("AllWorldItems", Any)!.GetValue(null)!;
            world.GetType().GetMethod("DropItemInworld", Any)!.Invoke(world, [pos, item]);
            Console.Error.WriteLine($"[auto] put up a tent at {pos}");
        }
        catch (Exception e) { Console.Error.WriteLine("[auto] couldn't put up a tent: " + (e.InnerException ?? e).Message); }
    }

    // ---- APOCZ_GO_TO_ZOMBIE=1 (join): once the download is done, stand next to the nearest zombie, facing it ---------

    static readonly bool GoToZombie = Environment.GetEnvironmentVariable("APOCZ_GO_TO_ZOMBIE") == "1";
    static bool _wentToZombie;
    static double _syncedAt = -1;

    static void ApproachZombie()
    {
        if (_wentToZombie) return;
        var engine = Network?.Assembly;
        if (engine?.GetType("EGEngine.ApocZSaveDataCls")?.GetField("SyncingToServer", Any)?.GetValue(null) is not false) return;
        double now = Clock.Elapsed.TotalSeconds;
        if (_syncedAt < 0) { _syncedAt = now; return; }
        if (now - _syncedAt < 4) return;   // let the world settle
        _wentToZombie = true;
        var me = LocalPlayer(engine!);
        var position = me.GetType().GetField("vecPosition", Any)!;
        var mine = (Vector3)position.GetValue(me)!;
        var grid = engine!.GetType("EGEngine.ZombiePositionGrid");
        if ((grid?.GetProperty("AllZombiesInWorld", Any)?.GetValue(null) ?? grid?.GetField("AllZombiesInWorld", Any)?.GetValue(null)) is not Array zombies)
        {
            Console.Error.WriteLine("[auto] no zombie list");
            return;
        }
        object? best = null; Vector3 bestPos = default; float bestD = float.MaxValue;
        foreach (var z in zombies)
        {
            if (z == null || z.GetType().GetField("pos", Any)?.GetValue(z) is not Vector3 p || p.LengthSquared() < 1) continue;
            float d = Vector3.DistanceSquared(p, mine);
            if (d < bestD) { bestD = d; best = z; bestPos = p; }
        }
        if (best == null) { Console.Error.WriteLine("[auto] no zombies found"); return; }
        var at = bestPos + new Vector3(0, 60, 300);   // ~8 m away
        position.SetValue(me, at);
        Face(me, bestPos - at);
        Console.Error.WriteLine($"[auto] went to zombie {best.GetType().GetField("_uid", Any)?.GetValue(best)} at {bestPos} (it was {MathF.Sqrt(bestD):0} units away)");
    }

    static object LocalPlayer(System.Reflection.Assembly engine)
    {
        var players = (Array)engine.GetType("EGEngine.LevelBaseMenu")!.GetField("Players", Any)!.GetValue(null)!;
        int index = engine.GetType("EGEngine.EndGameEngine")!.GetField("controllingPlayer", Any)!.GetValue(null) is PlayerIndex p ? (int)p : 0;
        return players.GetValue(index)!;
    }

    /// <summary>Turns a player to look along <paramref name="direction"/> (level).</summary>
    static void Face(object player, Vector3 direction)
    {
        float yaw = MathHelper.ToDegrees(MathF.Atan2(direction.X, direction.Z));
        if (yaw < 0) yaw += 360;
        player.GetType().GetField("Angles", Any)?.SetValue(player, new Vector3(yaw, 0, 0));
    }

    // ---- bot ----------------------------------------------------------------------------------------------------

    static double _inWorldSince, _nextLook;
    // APOCZ_BOT_RETURN=units: how far a player can get before the bot comes back to them (default 4000, about 40 m).
    static readonly float BotReturn = float.TryParse(Environment.GetEnvironmentVariable("APOCZ_BOT_RETURN"),
        System.Globalization.CultureInfo.InvariantCulture, out var units) ? units : 4000;
    static readonly HashSet<string> Visited = [];

    /// <summary>The bot's sticks: forward and turning right, so it walks in a circle (once it has been in the world a
    /// few seconds).</summary>
    public static (Vector2 Left, Vector2 Right) Sticks() =>
        Mode == "bot" && _done && Clock.Elapsed.TotalSeconds - _inWorldSince > 8 ? (new Vector2(0, 0.6f), new Vector2(0.3f, 0)) : default;

    /// <summary>Goes over to each player the first time they show up in the world, or when they're far away.</summary>
    static void Bot()
    {
        double now = Clock.Elapsed.TotalSeconds;
        if (now < _nextLook) return;
        _nextLook = now + 1;
        try
        {
            if (Network?.GetField("NetPlayers", Any)?.GetValue(null) is not Array remote) return;
            var engine = Network.Assembly;
            var players = (Array)engine.GetType("EGEngine.LevelBaseMenu")!.GetField("Players", Any)!.GetValue(null)!;
            int index = engine.GetType("EGEngine.EndGameEngine")!.GetField("controllingPlayer", Any)!.GetValue(null) is PlayerIndex p ? (int)p : 0;
            var me = players.GetValue(index)!;
            var position = me.GetType().GetField("vecPosition", Any)!;
            foreach (var other in remote)
            {
                if (other == null || other.GetType().GetField("NetGamerRef", Any)?.GetValue(other) is not Microsoft.Xna.Framework.GamerServices.Gamer gamer) continue;
                var them = (Vector3)position.GetValue(other)!;
                if (them.X * them.X + them.Z * them.Z < 1) continue;   // not spawned yet (still at the origin)
                var mine = (Vector3)position.GetValue(me)!;
                bool first = Visited.Add(gamer.Gamertag);
                if (!first && Vector3.DistanceSquared(them, mine) < BotReturn * BotReturn) continue;
                if (Mode == "spectate")
                {
                    // Stand ~12 m off to the side, looking at them.
                    var at = them + new Vector3(450, 60, 0);
                    position.SetValue(me, at);
                    Face(me, them - at);
                }
                else position.SetValue(me, them + new Vector3(200, 60, 0));
                Console.Error.WriteLine($"[auto] went over to {gamer.Gamertag} at {them}");
            }
        }
        catch (Exception e) { Console.Error.WriteLine("[auto] bot: " + e.Message); _nextLook = now + 10; }
    }
}
