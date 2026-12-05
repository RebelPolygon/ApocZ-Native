using System.Reflection;
using Microsoft.Xna.Framework.Storage;

namespace ApocZ.Compat;

/// <summary>
/// Saves that survive damage. The game keeps each character in two files: Player_*Statis, a 4096-byte encoded block
/// with the player's status (position, blood, water, food, day) and their tents; and Player_*Inventory, plain bytes
/// listing the items carried.
///
/// The original lost a character whenever either file was damaged, silently: a save cut short (the game empties the
/// file before writing it, so a crash or power cut at that moment leaves it short), or garbled, loaded as a fresh
/// character at a new spawn point, and one unknown item in the inventory stopped the load there, dropping every item
/// after it. The relinker routes the game's save calls here:
/// - Writing: each save goes to a temporary file that replaces the real one only once it is complete. The previous
///   save is kept as a backup (.bak), if it was sound.
/// - Loading: a save that is cut short, or whose status is garbled, is replaced by its backup when that one is sound,
///   and the player is told. Damaged items (an unknown kind or type) are removed one by one, so everything else in the
///   inventory and the tents still loads.
/// A player's death is not damage: the game itself resets a dead character, and that save loads as it is.
/// </summary>
public static class SaveRecovery
{
    const int BlockSize = 4096, ItemSize = 17;
    const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    static readonly FieldInfo? StoragePath = typeof(StorageContainer).GetField("storagePath", BindingFlags.NonPublic | BindingFlags.Instance);

    // Developer aid: APOCZ_TRACE_SAVES=1 logs every save written and loaded, and what was repaired.
    static readonly bool Trace = Environment.GetEnvironmentVariable("APOCZ_TRACE_SAVES") == "1";
    static void Log(string s) { if (Trace) Console.Error.WriteLine("[saves] " + s); }
    // Developer aid: APOCZ_TEST_DAMAGE_TENT=1 garbles the first saved tent as it loads, to test the repair.
    static readonly bool TestDamageTent = Environment.GetEnvironmentVariable("APOCZ_TEST_DAMAGE_TENT") == "1";

    /// <summary>Saves found damaged when loaded: never kept as a backup.</summary>
    static readonly HashSet<string> Damaged = [];
    static void MarkDamaged(string path) { lock (Damaged) Damaged.Add(path); }

    static bool IsStatus(string name) => name.EndsWith("Statis", StringComparison.Ordinal);
    static bool IsInventory(string name) => name.EndsWith("Inventory", StringComparison.Ordinal);

    static string? PathOf(StorageContainer container, string name) =>
        StoragePath?.GetValue(container) is string dir ? Path.Combine(dir, name) : null;

    // ---- Writing -------------------------------------------------------------------------------------------------

    /// <summary>StorageContainer.CreateFile, for every file the game creates.</summary>
    public static Stream CreateFile(StorageContainer container, string file) =>
        Guarded(file) && PathOf(container, file) is { } path ? new SafeWrite(path) : container.CreateFile(file);

    /// <summary>StorageContainer.OpenFile, for every file the game opens.</summary>
    public static Stream OpenFile(StorageContainer container, string file, FileMode mode)
    {
        if (!Guarded(file) || PathOf(container, file) is not { } path) return container.OpenFile(file, mode);
        if (mode is FileMode.Truncate or FileMode.Create) return new SafeWrite(path);
        if (mode != FileMode.Open) return container.OpenFile(file, mode);
        return IsStatus(file) ? OpenStatus(path) : OpenInventory(path);
    }

    static bool Guarded(string file) => IsStatus(file) || IsInventory(file);

    /// <summary>Collects a save in memory; closing it replaces the file in one step, keeping the old one as .bak.</summary>
    sealed class SafeWrite(string path) : MemoryStream
    {
        bool _done;

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_done)
            {
                _done = true;
                Commit(path, ToArray());
            }
            base.Dispose(disposing);
        }
    }

    static void Commit(string path, byte[] data)
    {
        string temp = path + ".new", backup = path + ".bak";
        using (var f = new FileStream(temp, FileMode.Create, FileAccess.Write))
        {
            f.Write(data);
            f.Flush(flushToDisk: true);
        }
        // The save being replaced becomes the backup, unless it was found damaged when it was loaded.
        bool keep;
        lock (Damaged) { keep = !Damaged.Remove(path) && File.Exists(path) && Sound(path, File.ReadAllBytes(path)); }
        if (keep) File.Replace(temp, path, backup);
        else File.Move(temp, path, overwrite: true);
        Log($"wrote {Path.GetFileName(path)} ({data.Length} bytes){(keep ? ", previous kept as .bak" : "")}");
    }

    /// <summary>Whether a save file is whole: a status block of the full size, or an inventory with its header.</summary>
    static bool Sound(string path, byte[] data) =>
        IsStatus(Path.GetFileName(path)) ? data.Length == BlockSize : InventoryItems(data) != null;

    // ---- Loading the status block ---------------------------------------------------------------------------------

    /// <summary>The status file to decode: the save, or its backup when the save is cut short. The stream remembers
    /// the backup, in case the save turns out garbled once decoded.</summary>
    static Stream OpenStatus(string path)
    {
        byte[]? main = File.Exists(path) ? File.ReadAllBytes(path) : null;
        byte[]? backup = File.Exists(path + ".bak") ? File.ReadAllBytes(path + ".bak") : null;
        if (main is { Length: BlockSize }) return new StatusRead(main, path, backup is { Length: BlockSize } ? backup : null);
        if (main != null) MarkDamaged(path);
        if (backup is { Length: BlockSize })
        {
            Recovered($"{Path.GetFileName(path)} is {main?.Length ?? 0} bytes, not {BlockSize}");
            return new StatusRead(backup, path, null);
        }
        return new MemoryStream(main ?? [], writable: false);
    }

    sealed class StatusRead(byte[] data, string path, byte[]? backup) : MemoryStream(data, writable: false)
    {
        public string Path => path;
        public byte[]? Backup => backup;
    }

    /// <summary>DataEncoder.LoadData, where the game decodes the status block into DataEncoder.DataBuffer. A garbled
    /// status is swapped for the backup's, and damaged tent items are removed.</summary>
    public static void Decode(Stream stream)
    {
        var encoder = EngineFields.Type("EGEngine.DataEncoder");
        var load = encoder?.GetMethod("LoadData", S, [typeof(Stream)]);
        if (load == null || encoder!.GetField("DataBuffer", S)?.GetValue(null) is not byte[] buffer) return;
        load.Invoke(null, [stream]);
        try
        {
            string? problem = StatusProblem(buffer);
            // A whole block with neither section recognisable is garbage too, when the backup has something.
            if (problem == null && !Recognised(buffer)) problem = "nothing in it is recognisable";
            if (stream is StatusRead read && problem != null)
            {
                MarkDamaged(read.Path);
                if (read.Backup != null)
                {
                    load.Invoke(null, [new MemoryStream(read.Backup, writable: false)]);
                    if (StatusProblem(buffer) == null && Recognised(buffer)) Recovered($"{System.IO.Path.GetFileName(read.Path)}: {problem}");
                    else { stream.Position = 0; load.Invoke(null, [stream]); Log($"status garbled ({problem}), and so is the backup"); }
                }
                else Log($"status garbled ({problem}), no backup");
            }
            RepairTents(buffer);
        }
        catch (Exception e) { Console.Error.WriteLine("[saves] checking the status failed: " + e.Message); }
    }

    /// <summary>What is wrong with the decoded status section, or null. Checks the parts the game always writes the
    /// same (its marker, length and filler bytes) and values no living or dead character can have.</summary>
    static string? StatusProblem(byte[] buffer)
    {
        var helper = EngineFields.Type("EGEngine.StorageHelper");
        if (helper?.GetField("StatusVersion", S)?.GetValue(null) is not byte[] marker) return null;
        int at = helper.GetField("StatusDataOffset", S)?.GetValue(null) is int o ? o : 0;
        if (at + marker.Length + 26 * 4 > buffer.Length) return null;
        int same = 0;
        for (int i = 0; i < marker.Length; i++) if (buffer[at + i] == marker[i]) same++;
        if (same < marker.Length) return same >= 4 ? "its marker is garbled" : null;   // nothing like it: no status saved yet
        at += marker.Length;
        int Int(int i) => BitConverter.ToInt32(buffer, at + i * 4);
        if (Int(0) != 70) return "its length field is wrong";
        ReadOnlySpan<byte> filler = [128, 74, 45, 88, 108, 16, 47, 96, 12, 189];
        if (!buffer.AsSpan(at + 14 * 4, filler.Length).SequenceEqual(filler)) return "its check bytes are wrong";
        int blood = Int(10), water = Int(12), food = Int(13);
        if (blood > 100 || blood < -1000) return $"blood is {blood}";
        if (water is < -100 or > 200 || food is < -100 or > 200) return $"water {water}, food {food}";
        for (int i = 4; i <= 6; i++) if (Math.Abs(Int(i)) > 4096) return "its facing direction is garbled";
        return null;
    }

    /// <summary>Whether the decoded block holds a status or tents section (a character that has been saved).</summary>
    static bool Recognised(byte[] buffer)
    {
        var helper = EngineFields.Type("EGEngine.StorageHelper");
        bool Has(string marker, string offset) =>
            helper?.GetField(marker, S)?.GetValue(null) is byte[] m && helper.GetField(offset, S)?.GetValue(null) is int at
            && at >= 0 && at + m.Length <= buffer.Length && buffer.AsSpan(at, m.Length).SequenceEqual(m);
        return Has("StatusVersion", "StatusDataOffset") || Has("ItemsVersion", "WorldItemsDataOffset");
    }

    /// <summary>Removes damaged items from the tents section in place, so the game reads only whole, known items.</summary>
    static void RepairTents(byte[] buffer)
    {
        var helper = EngineFields.Type("EGEngine.StorageHelper");
        if (helper?.GetField("ItemsVersion", S)?.GetValue(null) is not byte[] marker) return;
        int start = helper.GetField("WorldItemsDataOffset", S)?.GetValue(null) is int o ? o : 0;
        if (start <= 0 || start + marker.Length + 8 > buffer.Length || !buffer.AsSpan(start, marker.Length).SequenceEqual(marker))
        {
            if (Trace)
            {
                int Find(string field) => helper.GetField(field, S)?.GetValue(null) is byte[] m ? buffer.AsSpan().IndexOf(m) : -2;
                Log($"tents: none saved (section at {start}; markers found: status {Find("StatusVersion")}, character {Find("CharacterVersion")}, items {Find("ItemsVersion")})");
            }
            return;
        }

        int at = start + marker.Length, removed = 0;
        List<byte[]> ReadList(int max)
        {
            var list = new List<byte[]>();
            if (at + 4 > buffer.Length) return list;
            int count = Math.Clamp(BitConverter.ToInt32(buffer, at), 0, max);
            at += 4;
            for (int i = 0; i < count && at + ItemSize <= buffer.Length; i++, at += ItemSize)
            {
                var item = buffer.AsSpan(at, ItemSize).ToArray();
                if (KnownItem((ushort)(item[0] | item[1] << 8))) list.Add(item);
                else removed++;
            }
            return list;
        }
        if (TestDamageTent && at + 4 + ItemSize <= buffer.Length && BitConverter.ToInt32(buffer, at) > 0)
        {
            buffer[at + 4] = 0xF0; buffer[at + 5] = 0x04;   // the first tent becomes equipment type 240
            Log("test: damaged the first tent");
        }
        var tents = ReadList(TentLimits.MaxTents);
        var contents = ReadList(TentLimits.MaxContents);
        Log($"tents: {tents.Count} tents and {contents.Count} items kept, {removed} removed");
        if (removed == 0) return;

        at = start + marker.Length;
        void WriteList(List<byte[]> list)
        {
            BitConverter.TryWriteBytes(buffer.AsSpan(at), list.Count);
            at += 4;
            foreach (var item in list) { item.CopyTo(buffer, at); at += ItemSize; }
        }
        WriteList(tents);
        WriteList(contents);
        Repaired(removed, "tents");
    }

    // ---- Loading the inventory ------------------------------------------------------------------------------------

    /// <summary>The inventory to read: the save with damaged items removed, or its backup when the save's header is
    /// gone.</summary>
    static Stream OpenInventory(string path)
    {
        byte[]? main = File.Exists(path) ? File.ReadAllBytes(path) : null;
        if (main != null && InventoryItems(main) is { } items) return new MemoryStream(Clean(main, items, path), writable: false);
        string backup = path + ".bak";
        if (File.Exists(backup) && File.ReadAllBytes(backup) is var old && InventoryItems(old) is { } oldItems)
        {
            MarkDamaged(path);
            Recovered($"{Path.GetFileName(path)}'s header is damaged");
            return new MemoryStream(Clean(old, oldItems, path), writable: false);
        }
        return new MemoryStream(main ?? [], writable: false);
    }

    const string InventoryHeader = "APOCZ_32E4CQAB86C4RLJX";

    /// <summary>The inventory's backpack and item records, or null when its header is missing, and how many records
    /// the file promises but doesn't hold (cut short).</summary>
    static (ushort? Backpack, List<(ushort Desc, byte Reserved)> Items, int Missing)? InventoryItems(byte[] data)
    {
        int at = InventoryHeader.Length;
        if (data.Length < at + 2 || !data.AsSpan(0, at).SequenceEqual(System.Text.Encoding.ASCII.GetBytes(InventoryHeader))) return null;
        ushort? backpack = null;
        if (data[at++] == 1)
        {
            if (at + 2 > data.Length) return (null, [], 1);
            backpack = (ushort)(data[at] | data[at + 1] << 8);
            at += 2;
        }
        if (at >= data.Length) return (backpack, [], 0);
        int count = data[at++];
        var items = new List<(ushort, byte)>();
        for (int i = 0; i < count && at + 3 <= data.Length; i++, at += 3) items.Add(((ushort)(data[at] | data[at + 1] << 8), data[at + 2]));
        return (backpack, items, count - items.Count);
    }

    /// <summary>The inventory file again, with only known items.</summary>
    static byte[] Clean(byte[] data, (ushort? Backpack, List<(ushort Desc, byte Reserved)> Items, int Missing) inventory, string path)
    {
        var known = inventory.Items.Where(i => KnownItem(i.Desc)).ToList();
        bool backpack = inventory.Backpack is { } b && KnownItem(b);
        int removed = inventory.Items.Count - known.Count + (inventory.Backpack != null && !backpack ? 1 : 0) + inventory.Missing;
        if (removed == 0 && data.Length == InventoryHeader.Length + (backpack ? 3 : 1) + 1 + known.Count * 3) return data;

        var clean = new List<byte>(System.Text.Encoding.ASCII.GetBytes(InventoryHeader));
        if (backpack) { clean.Add(1); clean.Add((byte)inventory.Backpack!.Value); clean.Add((byte)(inventory.Backpack.Value >> 8)); }
        else clean.Add(0);
        clean.Add((byte)known.Count);
        foreach (var (desc, reserved) in known) { clean.Add((byte)desc); clean.Add((byte)(desc >> 8)); clean.Add(reserved); }
        if (removed > 0) Repaired(removed, "inventory");
        else Log($"{Path.GetFileName(path)}: extra bytes at the end left out");
        return [.. clean];
    }

    // ---- Items ------------------------------------------------------------------------------------------------------

    /// <summary>Whether an item description names an item the game has: a consumable, equipment or weapon (checked in
    /// the game's order) whose type is in that kind's table. Anything else makes the game index past a table.</summary>
    static bool KnownItem(ushort desc)
    {
        int type = desc & 0xFF;
        string? table = (desc & 0x100) != 0 ? "EGEngine.ConsumableCls.ConsumableItemsDesc"
            : (desc & 0x400) != 0 ? "EGEngine.EquipmentCls.EquipmentItemDesc"
            : (desc & 0x200) != 0 ? "EGEngine.WeaponsCls.WeaponsItemsDesc"
            : null;
        if (table == null || type == 0) return false;
        int dot = table.LastIndexOf('.');
        if (EngineFields.Type(table[..dot])?.GetField(table[(dot + 1)..], S)?.GetValue(null) is not string[] names) return true;
        if (type >= names.Length || string.IsNullOrEmpty(names[type])) return false;
        // Weapons are also looked up by model.
        return !table.EndsWith("WeaponsItemsDesc", StringComparison.Ordinal)
            || EngineFields.Type("EGEngine.WeaponsCls")?.GetField("itemsModels", S)?.GetValue(null) is not Array models || type < models.Length;
    }

    // ---- Telling the player ----------------------------------------------------------------------------------------

    static void Recovered(string why)
    {
        Log("loaded the backup: " + why);
        Tell("Your save was damaged; loaded its backup");
    }

    /// <summary>A line in the game's message list.</summary>
    static void Tell(string message)
    {
        try { EngineFields.Type("EGEngine.MessagePump")?.GetMethod("AddMessage", S, [typeof(string)])?.Invoke(null, [message]); }
        catch (Exception) { }
    }

    static void Repaired(int removed, string where)
    {
        Log($"removed {removed} damaged item{(removed == 1 ? "" : "s")} from the {where}");
        Tell($"Removed {removed} damaged item{(removed == 1 ? "" : "s")} from your save");
    }
}
