using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ApocZ.Installer;

partial class Relinker
{
    /// <summary>Joining: the host sends the world to a new player at Xbox Live rates, 2 items a tick and then 33 zombies
    /// once a second, so "Syncing With Server" stayed up for a minute or more. On a LAN it can go much faster: 8 items a
    /// tick and a zombie batch every other tick (about 240 items and 500 zombies a second), a few seconds in all.</summary>
    void PatchJoinDownload(ModuleDefinition module)
    {
        var items = module.GetType("EGEngine.WorldItemsCls")?.Methods.SingleOrDefault(m => m.Name == "UpdateWorldToClient");
        if (items != null)
        {
            // "if (++sent > 1) send and stop for this tick": compare against 7 instead.
            var limit = items.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Ldc_I4_1 && i.Previous?.OpCode.Code is Code.Ldloc_1
                && i.Next?.OpCode.Code is Code.Ble or Code.Ble_S && i.Previous.Previous?.OpCode == OpCodes.Stloc_1);
            if (limit != null) { limit.OpCode = OpCodes.Ldc_I4; limit.Operand = 7; _log("  joining: world items sent 8 a tick (was 2)"); }
            else _log("  WARNING: WorldItemsCls.UpdateWorldToClient has changed shape; item download not sped up");
        }

        var zombies = module.GetType("GameEngine.SimpleZombieAI")?.Methods.SingleOrDefault(m => m.Name == "SendZombiesToClient");
        if (zombies != null)
        {
            var interval = zombies.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Ldc_R4 && (float)i.Operand == 1f
                && i.Next is { OpCode.Code: Code.Stsfld, Operand: FieldReference { Name: "sendZombieIntervalTimer" } });
            if (interval != null) { interval.Operand = 0.05f; _log("  joining: a zombie batch every other tick (was once a second)"); }
            else _log("  WARNING: SimpleZombieAI.SendZombiesToClient has changed shape; zombie download not sped up");
        }
    }

    /// <summary>Smoother remote players (ApocZ.Compat.RemoteMotion): a call where a position update is stored in a remote
    /// player's vecTargetPosition, and one each tick after the game advances that target in UpdateNetworkSession.</summary>
    void PatchRemoteMotion(ModuleDefinition module)
    {
        var net = module.GetType("EGEngine.EGENetWorkNext");
        if (net == null) return;
        var motion = _compat.GetType("ApocZ.Compat.RemoteMotion");
        var onPosition = module.ImportReference(motion.Methods.Single(m => m.Name == "OnPosition"));
        var predict = module.ImportReference(motion.Methods.Single(m => m.Name == "Predict"));
        static bool IsTarget(Instruction i, Code code) => i.OpCode.Code == code && i.Operand is FieldReference { Name: "vecTargetPosition" };

        // Received positions: "player.vecTargetPosition = <value read from the packet>" (ldloc player; ldloc value; stfld).
        int received = 0;
        foreach (var m in net.Methods.Where(m => m.HasBody && m.Name != "UpdateNetworkSession"))
            foreach (var st in m.Body.Instructions.Where(i => IsTarget(i, Code.Stfld) && i.Previous?.OpCode.Name.StartsWith("ldloc") == true
                         && i.Previous.Previous?.OpCode.Name.StartsWith("ldloc") == true).ToList())
            {
                var il = m.Body.GetILProcessor();
                var load = st.Previous.Previous;
                il.InsertAfter(st, il.Create(OpCodes.Call, onPosition));
                il.InsertAfter(st, load.Operand is VariableDefinition v ? il.Create(load.OpCode, v) : il.Create(load.OpCode));
                received++;
            }

        // The per-tick advance: "target += dir * Speed; target += right * SideStep" (the first two stores in the method).
        var update = net.Methods.SingleOrDefault(m => m.Name == "UpdateNetworkSession");
        var stores = update?.Body.Instructions.Where(i => IsTarget(i, Code.Stfld)).Take(2).ToList();
        bool advanced = false;
        if (update != null && stores is { Count: 2 })
        {
            // The player local: the ldloc before the "ldfld vecTargetPosition" feeding the second store ("ldloc; dup; ldfld").
            var read = stores[1].Previous;
            while (read != null && !IsTarget(read, Code.Ldfld)) read = read.Previous;
            var load = read?.Previous;
            if (load?.OpCode == OpCodes.Dup) load = load.Previous;
            if (load != null && load.OpCode.Name.StartsWith("ldloc"))
            {
                var il = update.Body.GetILProcessor();
                il.InsertAfter(stores[1], il.Create(OpCodes.Call, predict));
                il.InsertAfter(stores[1], load.Operand is VariableDefinition v ? il.Create(load.OpCode, v) : il.Create(load.OpCode));
                advanced = true;
            }
        }
        _log(received == 2 && advanced ? "  other players: run-ahead from their measured velocity between position updates"
                                       : $"  WARNING: remote-player smoothing not applied ({received} receive sites, advance {(advanced ? "found" : "not found")})");
    }

    /// <summary>"Add Address" in the Multiplayer menu (ApocZ.Compat.AddressPrompt), added at the end of
    /// XBoxLiveMenu.SetupMenuEntries after the game's own entries.</summary>
    void PatchAddressEntry(ModuleDefinition module)
    {
        var setup = module.GetType("EGEngine.XBoxLiveMenu")?.Methods.SingleOrDefault(m => m.Name == "SetupMenuEntries" && m.Parameters.Count == 0);
        if (setup == null) return;
        var add = module.ImportReference(_compat.GetType("ApocZ.Compat.AddressPrompt").Methods.Single(m => m.Name == "AddEntry"));
        InsertBeforeReturns(setup, il => [il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, add)]);
        _log("  Multiplayer menu: Create Private Session and Add Address entries");
    }
}
