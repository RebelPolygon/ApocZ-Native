using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace ApocZ.Installer;

/// <summary>Tents through host changes: the hooks for ApocZ.Compat.TentMigration (see there for why).</summary>
public sealed partial class Relinker
{
    void PatchTentMigration(ModuleDefinition module)
    {
        var tm = _compat.GetType("ApocZ.Compat.TentMigration");
        MethodReference Hook(string name) => module.ImportReference(tm.Methods.Single(m => m.Name == name));
        var parts = new List<string>();

        var save = module.GetType("EGEngine.ApocZSaveDataCls");
        if (save != null)
        {
            if (save.Methods.SingleOrDefault(m => m.Name == "NetworkTestTentOrContentsDropped") is { } test)
            { AtStart(test, il => [il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, Hook("Seen"))]); parts.Add("ids"); }
            if (save.Methods.SingleOrDefault(m => m.Name == "Load" && m.Parameters.Count == 0 && m.ReturnType.MetadataType == MetadataType.Boolean) is { } load)
            { InsertBeforeReturns(load, il => [il.Create(OpCodes.Call, Hook("AfterLoad"))]); parts.Add("load"); }
            if (save.Methods.SingleOrDefault(m => m.Name == "RemoveLocalPlayerTent" && m.Parameters.Count == 1) is { } remove)
            { Guard(remove, Hook("AllowRemove"), passArg0: true); parts.Add("remove"); }
            if (save.Methods.SingleOrDefault(m => m.Name == "Update" && m.Parameters.Count == 0) is { } update)
            { AtStart(update, il => [il.Create(OpCodes.Call, Hook("Tick"))]); parts.Add("re-deploy"); }
        }
        if (module.GetType("EGEngine.Storage")?.Methods.SingleOrDefault(m => m.Name == "SavePlayerWorldItems" && m.Parameters.Count == 2) is { } store)
        { Guard(store, Hook("AllowTentSave"), passArg0: false); parts.Add("save guard"); }
        var net = module.GetType("EGEngine.EGENetWorkNext");
        if (net != null)
        {
            if (net.Methods.SingleOrDefault(m => m.Name == "SessionHostChanged") is { } changed) { AtStart(changed, il => [il.Create(OpCodes.Call, Hook("HostChanged"))]); parts.Add("host change"); }
            if (net.Methods.SingleOrDefault(m => m.Name == "GamerLeftEventHandler") is { } left) { AtStart(left, il => [il.Create(OpCodes.Call, Hook("PlayerLeft"))]); parts.Add("player left"); }
            // "Reset your world": right after ApocZSaveDataCls.Reset(), the only call of it.
            foreach (var m in net.Methods.Where(m => m.HasBody))
                foreach (var reset in m.Body.Instructions.Where(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference { Name: "Reset", DeclaringType.Name: "ApocZSaveDataCls" }).ToList())
                { m.Body.GetILProcessor().InsertAfter(reset, Instruction.Create(OpCodes.Call, Hook("WorldReset"))); parts.Add("world reset"); }
        }
        if (module.GetType("GameEngine.SimpleZombieAI")?.Methods.SingleOrDefault(m => m.Name == "OwnerGamerJoinedSession" && m.Parameters.Count == 1) is { } joined)
        { AtStart(joined, il => [il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Call, Hook("BeforeDownload"))]); parts.Add("restarted downloads"); }
        if (parts.Count > 0) _log($"  tents through host changes: {string.Join(", ", parts)}");
    }

    /// <summary>Inserts code at the start of <paramref name="method"/>.</summary>
    static void AtStart(MethodDefinition method, Func<ILProcessor, Instruction[]> make)
    {
        method.Body.SimplifyMacros();
        var il = method.Body.GetILProcessor();
        var first = method.Body.Instructions[0];
        foreach (var ins in make(il)) il.InsertBefore(first, ins);
        method.Body.OptimizeMacros();
    }

    /// <summary>At the start of <paramref name="method"/>: return at once (false, for a bool method) unless
    /// <paramref name="predicate"/> (given the first argument, if asked) returns true.</summary>
    static void Guard(MethodDefinition method, MethodReference predicate, bool passArg0)
    {
        method.Body.SimplifyMacros();
        var il = method.Body.GetILProcessor();
        var first = method.Body.Instructions[0];
        var code = new List<Instruction>();
        if (passArg0) code.Add(il.Create(OpCodes.Ldarg_0));
        code.Add(il.Create(OpCodes.Call, predicate));
        code.Add(il.Create(OpCodes.Brtrue, first));
        if (method.ReturnType.MetadataType == MetadataType.Boolean) code.Add(il.Create(OpCodes.Ldc_I4_0));
        code.Add(il.Create(OpCodes.Ret));
        foreach (var ins in code) il.InsertBefore(first, ins);
        method.Body.OptimizeMacros();
    }
}
