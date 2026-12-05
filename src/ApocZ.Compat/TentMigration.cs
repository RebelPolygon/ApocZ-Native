using System.Collections;
using System.Reflection;
using Microsoft.Xna.Framework;

namespace ApocZ.Compat;

/// <summary>
/// Tents through host changes (a v1.3 promise). In the original, a host change could lose tents for good:
/// - The new host gave out world-item ids from its own counter, which only counted its own items, so new items took
///   ids that existing ones already had. Removing a saved tent matched by id alone, so picking up any new item could
///   delete someone's saved tent ("Tent Has Been Looted"), and new tents were never confirmed.
/// - When the new host rebuilt the world, every player's tent lists were cleared and re-deployed after the download,
///   and in between the empty lists could be saved over the real ones.
/// - Deploy requests on their way to the old host were lost, and the leaving player's tent cleanup also swept away
///   other players' items stored next to them.
///
/// So (Relinker.TentMigration.cs):
/// - every world item received raises the id counter to at least its id, and a machine that becomes host adds a margin
///   for ids still on their way;
/// - "reset your world" (104) marks the player as syncing, as joining does, and the tent save is refused until the
///   lists are loaded again;
/// - removing a saved tent or item also needs its type and place to match, not just its id;
/// - after a player leaves (the host or not), once the migration overlay is over, each machine checks its own saved
///   tents and contents against the world: present ones keep their ids, late confirmations are claimed, and missing
///   ones are deployed again (a second pass follows 5 s later);
/// - a player's download that starts again removes the tents of theirs the host already has, so they aren't doubled.
/// </summary>
public static class TentMigration
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    const float Near = 16;   // the game's own reach for "in this tent"
    static bool _unloaded, _warned, _secondPass;
    static long _reconcileAt = -1;
    static ushort _maxSeen;

    static Type? _save, _world, _net;
    static FieldInfo? _uidCounter;
    static Type Save => _save ??= EngineFields.Type("EGEngine.ApocZSaveDataCls")!;
    static Type Net => _net ??= EngineFields.Type("EGEngine.EGENetWorkNext")!;
    static object? Static(Type t, string name) => t.GetField(name, Any)?.GetValue(null);
    static void SetStatic(Type t, string name, object value) => t.GetField(name, Any)?.SetValue(null, value);
    static T Get<T>(object o, string name) => (T)o.GetType().GetField(name, Any)!.GetValue(o)!;
    static void Set(object o, string name, object value) => o.GetType().GetField(name, Any)!.SetValue(o, value);

    static ushort Counter
    {
        get { _uidCounter ??= (_world ??= EngineFields.Type("EGEngine.WorldItemsCls")!).GetField("_uid", Any); return (ushort)_uidCounter!.GetValue(null)!; }
        set { _uidCounter ??= (_world ??= EngineFields.Type("EGEngine.WorldItemsCls")!).GetField("_uid", Any); _uidCounter!.SetValue(null, value); }
    }

    /// <summary>Start of ApocZSaveDataCls.NetworkTestTentOrContentsDropped: every world item received from the host.</summary>
    public static void Seen(object item)
    {
        try
        {
            ushort uid = Get<ushort>(item, "uid");
            if (uid > _maxSeen) _maxSeen = uid;
            if (uid > Counter) Counter = uid;
        }
        catch (Exception) { }
    }

    /// <summary>After ApocZSaveDataCls.Reset() in the "reset your world" handler: this player's lists are empty
    /// until the download's "deploy your tents" loads them again.</summary>
    public static void WorldReset()
    {
        _unloaded = true;
        SetStatic(Save, "SyncingToServer", true);
    }

    /// <summary>End of ApocZSaveDataCls.Load().</summary>
    public static bool AfterLoad(bool loaded)
    {
        if (loaded) _unloaded = false;
        return loaded;
    }

    /// <summary>The lists were cleared by a world reset and the saved ones haven't been loaded back yet. Only when
    /// there is a saved file to load (DataEncoder.DataBufferIsLoaded): without one, the lists in memory are all
    /// there is, and the game's load keeps waiting for a file that doesn't exist.</summary>
    static bool LoadPending => _unloaded && Static(EngineFields.Type("EGEngine.DataEncoder")!, "DataBufferIsLoaded") is true;

    /// <summary>Start of Storage.SavePlayerWorldItems: false (don't save) while the lists are empty after a reset.</summary>
    public static bool AllowTentSave()
    {
        bool pending = LoadPending;
        if (pending && !_warned) { _warned = true; Console.Error.WriteLine("[tents] not saving the tents while the world is being sent again"); }
        return !pending;
    }

    /// <summary>Start of ApocZSaveDataCls.RemoveLocalPlayerTent(item): only if a saved entry has its id, its type and
    /// its place (ids alone could belong to another item after a host change).</summary>
    public static bool AllowRemove(object item)
    {
        try
        {
            ushort uid = Get<ushort>(item, "uid");
            foreach (var entry in Entries())
                if (Get<ushort>(entry, "uid") == uid) return SameType(entry, item) && Close(entry, item);
            return true;   // not ours: the game's own code finds nothing to remove
        }
        catch (Exception) { return true; }
    }

    /// <summary>Start of EGENetWorkNext.SessionHostChanged.</summary>
    public static void HostChanged()
    {
        try
        {
            if (Static(Net, "networkSession") is { } session && session.GetType().GetProperty("IsHost")?.GetValue(session) is true)
            {
                Counter = (ushort)Math.Min(ushort.MaxValue - 1, Math.Max(Counter, _maxSeen) + 512);
                Console.Error.WriteLine($"[tents] now host: new world items start at id {Counter + 1}");
            }
        }
        catch (Exception e) { Console.Error.WriteLine("[tents] " + e.Message); }
        Schedule();
    }

    /// <summary>Start of EGENetWorkNext.GamerLeftEventHandler.</summary>
    public static void PlayerLeft() => Schedule();

    static void Schedule() { _reconcileAt = Environment.TickCount64 + 1000; _secondPass = false; }

    /// <summary>Start of ApocZSaveDataCls.Update (simulation thread, every tick).</summary>
    static readonly bool Trace = Environment.GetEnvironmentVariable("APOCZ_TRACE_TENTS") == "1";
    static long _traceAt;

    public static void Tick()
    {
        if (Trace && Environment.TickCount64 > _traceAt)
        {
            _traceAt = Environment.TickCount64 + 3000;
            Console.Error.WriteLine($"[tents] load pending {LoadPending}, check at {_reconcileAt - Environment.TickCount64} ms, migrate {Static(Net, "HostMigrateTimer")}, syncing {Static(Save, "SyncingToServer")}, load pending {Static(Save, "scheduleWorldItemLoad")}, deploying {Static(Save, "DeployingTentsToServer")}, entries {Entries().Count()}");
        }
        if (_reconcileAt < 0 || Environment.TickCount64 < _reconcileAt || LoadPending) return;
        try
        {
            if (Static(Net, "networkSession") == null) { _reconcileAt = -1; return; }
            if (Static(Net, "HostMigrateTimer") is float t && t > 0) return;
            if (Static(Save, "SyncingToServer") is true) return;
            Reconcile();
        }
        catch (Exception e) { Console.Error.WriteLine("[tents] check failed: " + e.Message); }
        if (_secondPass) _reconcileAt = -1;
        else { _secondPass = true; _reconcileAt = Environment.TickCount64 + 5000; }
    }

    static IEnumerable<object> Entries()
    {
        if (Static(Save, "LocalPlayerTents") is IList tents) foreach (var e in tents) if (e != null) yield return e;
        if (Static(Save, "LocalTentContents") is IList contents) foreach (var e in contents) if (e != null) yield return e;
    }

    static List<object> WorldItems()
    {
        var items = new List<object>();
        var world = Static(EngineFields.Type("EGEngine.AIBase")!, "AllWorldItems");
        if (world?.GetType().GetField("WorldItemsList", Any)?.GetValue(world) is IList cells)
            foreach (var cell in cells)
                if (cell?.GetType().GetField("items", Any)?.GetValue(cell) is IList list)
                    foreach (var i in list) if (i != null) items.Add(i);
        return items;
    }

    // Developer aid: APOCZ_TEST_LOSE_TENT=1 deletes this player's own tents from its world just before the first check
    // after becoming host, as if their deploy had been lost with the old host: they should be deployed again.
    static bool _loseTent = Environment.GetEnvironmentVariable("APOCZ_TEST_LOSE_TENT") == "1";

    /// <summary>Checks this player's saved tents and contents against the world and re-deploys the missing ones.</summary>
    static void Reconcile()
    {
        if (_loseTent && Static(Net, "networkSession") is { } s && s.GetType().GetProperty("IsHost")?.GetValue(s) is true)
        {
            _loseTent = false;
            var items = Static(EngineFields.Type("EGEngine.AIBase")!, "AllWorldItems")!;
            byte id = LocalId();
            foreach (var w in WorldItems().Where(w => Get<byte>(w, "ownerNetId") == id && (Get<ushort>(w, "desc") & 0xFF) == 1).ToList())
                items.GetType().GetMethod("DirectDeleteItem", Any)!.Invoke(items, [w]);
            Console.Error.WriteLine("[tents] test: deleted this player's own tents from its world");
        }
        var entries = Entries().ToList();
        if (entries.Count == 0) return;
        var world = WorldItems().Where(w => Get<ushort>(w, "desc") != 0).ToList();
        var claimed = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var known = entries.Select(e => Get<ushort>(e, "uid")).Where(u => u != 0).ToHashSet();
        byte me = LocalId();
        int present = 0, claimedLate = 0, missing = 0;
        foreach (var entry in entries)
        {
            ushort uid = Get<ushort>(entry, "uid");
            if (uid != 0 && world.FirstOrDefault(w => !claimed.Contains(w) && Get<ushort>(w, "uid") == uid && SameType(w, entry) && Close(w, entry)) is { } found)
            { claimed.Add(found); present++; continue; }
            // A deploy whose confirmation arrived late (or never matched): an item of ours, the same kind, in its place.
            var late = world.FirstOrDefault(w => !claimed.Contains(w) && !known.Contains(Get<ushort>(w, "uid")) && Get<byte>(w, "ownerNetId") == me
                && Get<ushort>(w, "desc") == Get<ushort>(entry, "desc") && Get<byte>(w, "reserved0") == Get<byte>(entry, "reserved0") && Close(w, entry));
            if (late != null) { Set(entry, "uid", Get<ushort>(late, "uid")); claimed.Add(late); claimedLate++; continue; }
            Set(entry, "uid", (ushort)0);
            missing++;
        }
        Console.Error.WriteLine($"[tents] after a player left: {present} in place, {claimedLate} confirmed late, {missing} to deploy again");
        if (missing == 0) return;
        SetStatic(Save, "LoadTentIndex", 0);     // the deploy loop goes through the lists again;
        SetStatic(Save, "LoadContentsIndex", 0); // TentLimits.Deploy sends only the entries without an id
        SetStatic(Save, "DeployingTentsToServer", true);
    }

    /// <summary>Start of SimpleZombieAI.OwnerGamerJoinedSession(gamer), on the host: a download that starts again
    /// (after a host change) would deploy the player's tents a second time, so remove the ones already here.</summary>
    public static void BeforeDownload(object gamer)
    {
        try
        {
            if (Static(Net, "networkSession") is not { } session || session.GetType().GetProperty("IsHost")?.GetValue(session) is not true) return;
            if (gamer.GetType().GetProperty("IsLocal")?.GetValue(gamer) is true) return;
            Save.GetMethod("DeletePlayerTents", Any)?.Invoke(null, [gamer]);
        }
        catch (Exception e) { Console.Error.WriteLine("[tents] " + (e.InnerException ?? e).Message); }
    }

    static byte LocalId()
    {
        var session = Static(Net, "networkSession");
        if (session?.GetType().GetProperty("LocalGamers")?.GetValue(session) is IList { Count: > 0 } locals && locals[0] is { } local)
            return (byte)local.GetType().GetProperty("Id")!.GetValue(local)!;
        return 0;
    }

    /// <summary>Same kind of item: the low byte of desc, with a tent kit (11) and a put-up tent (1) the same.</summary>
    static bool SameType(object a, object b)
    {
        static int Kind(object o) { int k = Get<ushort>(o, "desc") & 0xFF; return k == 11 ? 1 : k; }
        return Kind(a) == Kind(b);
    }

    static bool Close(object a, object b) => Vector3.DistanceSquared(Get<Vector3>(a, "pos"), Get<Vector3>(b, "pos")) <= Near * Near;
}
