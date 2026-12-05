using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ApocZ.Installer;

partial class Relinker
{
    const int MaxTentsMessageAt = 9;

    /// <summary>The tent limits and the tent save fix (see ApocZ.Compat.TentLimits). Each part is applied only if the
    /// game's code has the expected shape.</summary>
    void PatchTents(ModuleDefinition module)
    {
        var limits = _compat.GetType("ApocZ.Compat.TentLimits");
        var min = module.ImportReference(typeof(Math).GetMethod(nameof(Math.Min), [typeof(int), typeof(int)]));
        int Limit(int arg) => arg == 1 ? 8 : 192;   // Write(buff, tents, contents); Read uses the same order

        // Writer: the stored counts become min(count, limit), matching the items it writes.
        var write = module.GetType("EGEngine.PalyerWorldItems")?.Methods.SingleOrDefault(m => m.Name == "Write");
        if (write != null)
        {
            var il = write.Body.GetILProcessor();
            var counts = write.Body.Instructions.Where(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference { Name: "get_Count" }
                && i.Next?.OpCode == OpCodes.Conv_U1 && i.Previous?.OpCode.Code is Code.Ldarg_1 or Code.Ldarg_2).ToList();
            foreach (var c in counts)
            {
                int limit = Limit(c.Previous.OpCode.Code == Code.Ldarg_1 ? 1 : 2);
                il.InsertAfter(c, il.Create(OpCodes.Call, min));
                il.InsertAfter(c, il.Create(OpCodes.Ldc_I4, limit));
            }
            _log(counts.Count == 2 ? "  tents: the save stores the counts it writes (8 tents, 192 items)"
                                   : $"  WARNING: PalyerWorldItems.Write has changed shape ({counts.Count} counts); tent save not fixed");
        }

        // Reader: never read more than the limits, whatever count the save holds.
        var read = module.GetType("EGEngine.PalyerWorldItems")?.Methods.SingleOrDefault(m => m.Name == "Read");
        if (read != null)
        {
            var il = read.Body.GetILProcessor();
            var reads = read.Body.Instructions.Where(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference { Name: "ReadInt" }
                && i.Previous?.Operand is VariableDefinition).ToList();
            for (int n = 0; n < reads.Count && n < 2; n++)
            {
                var count = (VariableDefinition)reads[n].Previous.Operand;
                Instruction[] code = [il.Create(OpCodes.Ldloc, count), il.Create(OpCodes.Ldc_I4, n == 0 ? 8 : 192), il.Create(OpCodes.Call, min), il.Create(OpCodes.Stloc, count)];
                var after = reads[n];
                foreach (var ins in code) { il.InsertAfter(after, ins); after = ins; }
            }
            _log(reads.Count == 2 ? "  tents: loading never reads more than 8 tents and 192 items (repairs over-full saves)"
                                  : $"  WARNING: PalyerWorldItems.Read has changed shape ({reads.Count} counts); tent load not fixed");
        }

        // Adding an item to the tents: the original added it once for every tent within reach of it, so two tents put
        // up close together stored (and later restored) the item twice. Stop after the first tent. Also, the "max tents
        // exceeded" note appeared on the 8th tent, which is allowed; with the 9th now refused it shows only past 8.
        var add = module.GetType("EGEngine.ApocZSaveDataCls")?.Methods.SingleOrDefault(m => m.Name == "AddTentOrContents");
        if (add != null)
        {
            var il = add.Body.GetILProcessor();
            var contentsAdd = add.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference { Name: "Add" }
                && i.Previous?.OpCode == OpCodes.Ldarg_0 && i.Previous.Previous?.Operand is FieldReference { Name: "LocalTentContents" });
            var loopIndex = add.Body.Instructions.FirstOrDefault(i => i.Operand is MethodReference { Name: "get_Item" })?.Previous;
            if (contentsAdd != null && loopIndex?.OpCode == OpCodes.Ldloc_0)
            {
                il.InsertAfter(contentsAdd, il.Create(OpCodes.Stloc_0));
                il.InsertAfter(contentsAdd, il.Create(OpCodes.Ldc_I4, int.MaxValue - 1));
                _log("  tents: an item put in a tent is stored once, not once per nearby tent");
            }
            else _log("  WARNING: ApocZSaveDataCls.AddTentOrContents has changed shape; tent items may be stored twice");
            foreach (var i in add.Body.Instructions)
                if (i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference { Name: "LoadTentIndex" } && i.Next?.OpCode == OpCodes.Ldc_I4_8)
                { i.Next.OpCode = OpCodes.Ldc_I4; i.Next.Operand = MaxTentsMessageAt; }
        }

        // Deploying a 9th tent: UseItem returns false (no action, the kit stays in the inventory).
        var inventory = module.GetType("EGEngine.InventoryCls");
        var use = inventory?.Methods.SingleOrDefault(m => m.Name == "UseItem" && m.Parameters.Count == 2);
        if (use != null)
        {
            var il = use.Body.GetILProcessor();
            var first = use.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(OpCodes.Call, module.ImportReference(limits.Methods.Single(m => m.Name == "RefuseUse"))));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            _log("  tents: no more than 8 tents can be put up");
        }

        // Dropping into a full tent: the "syncing" test right before DropItem also refuses.
        var update = inventory?.Methods.SingleOrDefault(m => m.Name == "Update" && m.Parameters.Count == 3);
        var drop = update?.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference { Name: "DropItem" });
        var syncing = drop == null ? null : update!.Body.Instructions.TakeWhile(i => i != drop)
            .LastOrDefault(i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference { Name: "SyncingToServer" });
        if (syncing != null)
        {
            update!.Body.GetILProcessor().InsertAfter(syncing, Instruction.Create(OpCodes.Call, module.ImportReference(limits.Methods.Single(m => m.Name == "RefuseDrop"))));
            _log("  tents: no more than 192 items can be put in tents");
        }
        else if (update != null) _log("  WARNING: InventoryCls.Update has changed shape; the tent item limit isn't enforced");
    }

    /// <summary>"Deploying Tents" stuck and tent items lost when joining (see TentLimits.Deploy).</summary>
    void PatchTentDeploy(ModuleDefinition module)
    {
        var save = module.GetType("EGEngine.ApocZSaveDataCls");
        if (save == null) return;
        var deploy = module.ImportReference(_compat.GetType("ApocZ.Compat.TentLimits").Methods.Single(m => m.Name == "Deploy"));
        var update = save.Methods.SingleOrDefault(m => m.Name == "Update" && m.Parameters.Count == 0);
        var drops = update?.Body.Instructions.Where(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference { Name: "DropItemInworld" }).ToList() ?? [];
        foreach (var d in drops) { d.OpCode = OpCodes.Call; d.Operand = deploy; }

        var test = save.Methods.SingleOrDefault(m => m.Name == "NetworkTestTentOrContentsDropped");
        var bump = test?.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference { Name: "LoadContentsIndex" }
            && i.Next?.OpCode == OpCodes.Ldc_I4_1 && i.Next.Next?.OpCode == OpCodes.Add
            && i.Next.Next.Next is { OpCode.Code: Code.Stsfld, Operand: FieldReference { Name: "LoadContentsIndex" } });
        if (bump != null)
            foreach (var i in new[] { bump, bump.Next, bump.Next.Next, bump.Next.Next.Next }) { i.OpCode = OpCodes.Nop; i.Operand = null; }
        _log(drops.Count == 2 && bump != null ? "  tents: joining deploys every saved tent item once (no more stuck \"Deploying Tents\")"
                                              : $"  WARNING: tent deploy fix not fully applied ({drops.Count} deploy calls, counter {(bump != null ? "found" : "not found")})");
    }
}
