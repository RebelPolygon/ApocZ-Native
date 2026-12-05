using System.Reflection;

namespace ApocZ.Compat;

/// <summary>
/// Tents, as the unreleased 1.3 promised: at most 8 tents and 192 items in them, and going over does nothing (the
/// item stays in your inventory) instead of crashing.
///
/// The crash ("Code 4", the Xbox's message for an unhandled exception) came from the save: tents and their contents
/// are packed into the fixed save buffer with a count byte. The writer stored the real count but wrote at most 8 tents
/// and 192 items (and the byte wraps past 255); the reader trusted the count, read a 9th "tent" out of the contents
/// section and went on reading garbage. The relinker makes the writer store the count it writes, makes the reader
/// never read more than the limits (which also rescues saves written by the old code), and asks here before a tent is
/// deployed or an item is dropped into a tent.
/// </summary>
public static class TentLimits
{
    public const int MaxTents = 8, MaxContents = 192;
    const BindingFlags S = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
    const BindingFlags I = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;

    static Type? Engine(string name) =>
        AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "EGEngine")?.GetType(name);

    static int Count(string field) =>
        Engine("EGEngine.ApocZSaveDataCls")?.GetField(field, S)?.GetValue(null) is System.Collections.ICollection c ? c.Count : 0;

    public static int Tents => Count("LocalPlayerTents");
    public static int Contents => Count("LocalTentContents");

    /// <summary>Start of InventoryCls.UseItem(item, player): true = refuse (UseItem returns false, the item stays).
    /// Only a tent kit (equipment type 11) is affected, and only when 8 tents are already up.</summary>
    public static bool RefuseUse(object item)
    {
        try
        {
            var t = item.GetType();
            int desc = Convert.ToInt32(t.GetField("desc", I)?.GetValue(item));
            int type = Convert.ToInt32(t.GetProperty("ItemType", I)?.GetValue(item) ?? t.GetField("ItemType", I)?.GetValue(item));
            if ((desc & 0x400) == 0 || type != 11 || Tents < MaxTents) return false;
            Tell($"You can't put up more than {MaxTents} tents");
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>In InventoryCls.Update, the "can't drop while syncing" test before dropping an item (A): also refuse a
    /// drop into an open tent once the tents hold 192 items.</summary>
    public static bool RefuseDrop(bool syncing)
    {
        if (syncing) return true;
        try
        {
            if (Engine("EGEngine.WorldItemsCls")?.GetField("TentMenuOpen", S)?.GetValue(null) is not true || Contents < MaxContents) return false;
            Tell($"Your tents are full ({MaxContents} items)");
            return true;
        }
        catch (Exception) { return false; }
    }

    static MethodInfo? _drop;

    /// <summary>Deploying your saved tents and tent items into the session (ApocZSaveDataCls.Update, one every other
    /// tick): items the host has already confirmed (uid set) aren't sent again. Another player's item dropped into
    /// your tent joins your list already confirmed; the original skipped it by advancing the deploy counter, which
    /// skipped one of your own items instead (it was never sent, vanished from the tent, and left "Deploying Tents"
    /// on screen for good).</summary>
    public static void Deploy(object worldItems, Microsoft.Xna.Framework.Vector3 pos, object item)
    {
        if (Convert.ToInt32(item.GetType().GetField("uid", I)?.GetValue(item) ?? 0) != 0) return;
        _drop ??= worldItems.GetType().GetMethod("DropItemInworld", I);
        _drop?.Invoke(worldItems, [pos, item]);
    }

    static double _lastMessage = double.MinValue;

    static void Tell(string message)
    {
        // The game's own message line; not repeated more than every few seconds.
        double now = Environment.TickCount64 / 1000.0;
        if (now - _lastMessage < 4) return;
        _lastMessage = now;
        try { Engine("EGEngine.MessagePump")?.GetMethod("AddMessage", S, [typeof(string)])?.Invoke(null, [message]); }
        catch (Exception) { }
    }
}
