using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace ApocZ.Installer;

/// <summary>
/// Draw-distance presets (ApocZ.Compat.DrawDistance). The game's visual distances are literals in method bodies
/// (C# consts are folded into the IL), so each one is pointed at a getter in compat, which follows the preset in
/// settings.json while the game runs. Arrays whose size bounds a distance are allocated for the largest preset.
/// Every site is matched by its exact shape; if a group doesn't match, that group is left as it was (logged) so a
/// half-applied preset can't happen. Simulation distances (zombie simulation and promotion, collision, pickups)
/// are not touched.
/// </summary>
public sealed partial class Relinker
{
    void PatchDrawDistance(ModuleDefinition module)
    {
        var dd = _compat.GetType("ApocZ.Compat.DrawDistance");
        MethodReference Get(string name) => module.ImportReference(dd.Methods.Single(m => m.Name == name));
        int Const(string name) => (int)dd.Fields.Single(f => f.Name == name).Constant;
        int maxTreeTiles = (2 * Const("MaxTreeCellRadius") + 1) * (2 * Const("MaxTreeCellRadius") + 1);
        int maxBillboardVertices = Const("MaxZombieBillboards") * 6;

        // Fog, set when the world loads (LevelGame.LoadContent). The far plane stays at the game's 60000 in every
        // preset: the sky dome is a sphere scaled to the far plane, so a larger one changes the sky.
        var levelGame = module.GetType("GameEngine.LevelGame");
        if (levelGame != null)
        {
            Group("fog", [
                .. Sites(levelGame, null, i => IsR4(i, 1500f) && StoresStatic(i.Next, "FogStart"), 1, Replace(Get("FogStart"))),
                .. Sites(levelGame, null, i => IsR4(i, 32000f) && StoresStatic(i.Next, "FogEnd"), 1, Replace(Get("FogEnd"))),
            ]);
        }

        // Terrain: the number of rings drawn (Terrain.Draw's loop bound, the HM_TEST_NUM field).
        var terrain = module.GetType("EGEngine.Terrain");
        if (terrain != null)
            Group("terrain rings", Sites(terrain, "Draw", i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference { Name: "HM_TEST_NUM" }, 1, Replace(Get("TerrainRings"))));

        // Tree billboards: TerrainVegetation.Update collects the 16384-unit tree cells around the player,
        // floor(pos / 16384) - 2 up to that + 5 (a 5x5 window); the lists hold 25 cells.
        var vegetation = module.GetType("EGEngine.TerrainVegetation");
        if (vegetation != null)
        {
            Group("tree billboards", [
                .. Sites(vegetation, "Update", i => I4(i) == 2 && i.Next?.OpCode == OpCodes.Sub && i.Previous?.OpCode == OpCodes.Conv_I4 &&
                    i.Previous.Previous is { OpCode.Code: Code.Call, Operand: MethodReference { Name: "Floor" } }, 2, Replace(Get("TreeCellRadius"))),
                .. Sites(vegetation, "Update", i => I4(i) == 5 && i.Next?.OpCode == OpCodes.Add, 4, Replace(Get("TreeCellSpan"))),
                .. Sites(vegetation, ".ctor", i => I4(i) == 25 && I4(i.Next) == 2 && i.Next.Next is { OpCode.Code: Code.Newobj, Operand: MethodReference { DeclaringType: ArrayType { ElementType.Name: "TreeLODTileClass" } } },
                    2, Constant(maxTreeTiles)),
            ]);
        }

        // Grass and mesh trees (TerrainVegetation). Their fades are in the shaders; the installer adds scaled copies of
        // those passes (Effects/EffectVariants.cs) and the draw code picks one per preset. The game's distances:
        // mesh-tree candidates within 6000 (36000000) into a 128-long queue, grass tiles within 6000 (36000000).
        if (vegetation != null)
        {
            bool IsPassIndex(Instruction i) => I4(i) == 5 && i.Next is { OpCode.Code: Code.Callvirt or Code.Call, Operand: MethodReference { Name: "get_Item", DeclaringType.Name: "EffectPassCollection" } };
            bool FromTerrainEffect(Instruction i) => Preceding(i, 4).Any(n => n.Operand is FieldReference { Name: "TerrainEffect" });
            Action<ILProcessor, Instruction> PickPass(string getter) => (il, i) =>
            {
                il.InsertBefore(i, il.Create(OpCodes.Dup));                       // the pass collection, for the getter
                il.InsertAfter(i, il.Create(OpCodes.Call, Get(getter)));          // (passes, 5) -> pass index
            };
            Group("grass", [
                .. Sites(vegetation, null, i => IsPassIndex(i) && FromTerrainEffect(i), 2, PickPass("GrassPass"), m => m.Name is "Draw" or "DrawGrassTiles"),
                .. Sites(vegetation, "Update", i => IsR4(i, 36000000f) && i.Next?.OpCode.Code is Code.Stloc or Code.Stloc_S or Code.Stloc_0 or Code.Stloc_1 or Code.Stloc_2 or Code.Stloc_3, 1, Then(Get("GrassDistanceSq"))),
            ]);
            Group("mesh trees", [
                .. Sites(vegetation, "Draw", i => IsPassIndex(i) && !FromTerrainEffect(i), 1, PickPass("TreePass")),
                .. Sites(vegetation, "Update", i => IsR4(i, 36000000f) && (i.Next?.OpCode.FlowControl == FlowControl.Cond_Branch || i.Next?.OpCode.Code is Code.Clt or Code.Clt_Un or Code.Cgt or Code.Cgt_Un), 1, Then(Get("TreeDistanceSq"))),
                .. Sites(vegetation, "Update", i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference { Name: "numTreeModel" }, 3, Then(Get("TreeCap"))),
                .. Sites(vegetation, ".ctor", i => I4(i) == 128 && StoresField(i.Next, "numTreeModel"), 1, Constant(Const("MaxTrees"))),
            ]);
        }

        // Full-detail distances of buildings and props.
        var level = module.GetType("EGEngine.LevelOutside");
        var propModel = module.GetType("EGEngine.PropModelBase");
        var propsManager = module.GetType("EGEngine.InstancePropsManager");
        var worldAreas = module.GetType("EGEngine.WorldAreaCls");
        if (level != null && propModel != null && propsManager != null && worldAreas != null)
        {
            Group("building and prop detail", [
                .. Sites(level, "Update", i => IsR4(i, 4000000f), 1, Then(Get("LodDistanceSq"))),               // level geometry: LOD mesh beyond 2000
                .. Sites(propModel, null, i => IsR4(i, 36000000f), 2, Then(Get("LodDistanceSq")),
                    m => m.Name.StartsWith("DrawCameraSpace")),                                                    // props: LOD mesh beyond 6000
                .. Sites(propsManager, "Update", i => IsR4(i, 1000000f), 1, Then(Get("LodDistanceSq"))),               // small props: instanced LOD model beyond 1000
                .. Sites(propsManager, "Update", i => IsR4(i, 25000000f), 1, Then(Get("LodDistanceSq"))),              // instanced prop shadows within 5000
                .. Sites(worldAreas, "DrawShadowMap", i => IsR4(i, 4000000f), 1, Then(Get("LodDistanceSq"))),        // building shadows: LOD beyond 2000
            ]);
        }

        // Zombie billboards (botLOS): drawn within 10000 units, at most 512 (in a 3072-vertex buffer). The cap is
        // checked before the distance, and only zombies that got a billboard can be promoted to full models, so
        // the cap rises with the distance.
        var bots = module.GetType("EGEngine.botLOS");
        if (bots != null)
        {
            Group("zombie billboards", [
                .. Sites(bots, "Initialize", i => I4(i) == 3072 && i.Next?.OpCode == OpCodes.Newarr, 1, Constant(maxBillboardVertices)),
                .. Sites(bots, "Add", i => I4(i) == 512, 1, Replace(Get("ZombieBillboardCap"))),
                .. Sites(bots, "Add", i => IsR4(i, 100000000f), 1, Then(Get("ZombieBillboardDistanceSq"))),
            ]);
        }

        // Towns and props: world areas and their props are drawn within 22000 units (484000000 squared). Beyond
        // 1000 units props are drawn instanced, at most 128 per model; that cap follows the distance's area.
        var props = module.GetType("EGEngine.InstancePropsManager");
        var areas = module.GetType("EGEngine.WorldAreaCls");
        var instanced = module.GetType("EGEngine.PropInstanceDrawCls");
        if (props != null && areas != null && instanced != null)
        {
            Group("towns and props", [
                .. Sites(props, "Update", i => IsR4(i, 484000000f), 1, Then(Get("PropDistanceSq"))),
                .. Sites(areas, "Update", i => IsR4(i, 484000000f), 1, Then(Get("PropDistanceSq"))),
                .. Sites(props, null, i => I4(i) == 128 && Following(i, 3).Any(n => n.Operand is MethodReference { Name: "MakeValid" }), 1, Constant(Const("MaxPropInstances"))),
                // Add/AddShadow stop at the preset's cap; Update keeps uploading the whole (allocated) buffer, so a
                // preset switch between adding and drawing never draws instances that weren't uploaded.
                .. Sites(instanced, null, i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference { Name: "MaxInstances" }, 2, Then(Get("PropInstanceCap")),
                    method => method.Name is "Add" or "AddShadow"),
            ]);
        }

        // Vehicles: hidden beyond 20000 (driving) / 15000 (parked) units.
        var vehicles = module.GetType("EGEngine.VehicleCls");
        if (vehicles != null)
        {
            bool AfterLength(Instruction i) => i.Previous is { Operand: MethodReference { Name: "LengthSquared" } };
            Group("vehicles", [
                .. Sites(vehicles, "Update", i => IsR4(i, 400000000f) && AfterLength(i), 1, Then(Get("VehicleDistanceSq"))),
                .. Sites(vehicles, "UpdateTransform", i => IsR4(i, 225000000f) && AfterLength(i), 1, Then(Get("VehicleDistanceSq"))),
            ]);
        }
    }

    // --- Site matching ---------------------------------------------------------------------

    sealed record Site(MethodDefinition? Method, Instruction? At, Action<ILProcessor, Instruction>? Patch, string? Mismatch = null);

    /// <summary>The instructions in <paramref name="type"/>'s methods (named <paramref name="method"/>, or all) that
    /// match; a single mismatch marker (which makes the whole group skip) unless there are exactly <paramref name="expected"/>.</summary>
    static List<Site> Sites(TypeDefinition type, string? method, Func<Instruction, bool> match, int expected,
        Action<ILProcessor, Instruction> patch, Func<MethodDefinition, bool>? where = null)
    {
        var found = type.Methods.Where(m => m.HasBody && (method == null || m.Name == method) && (where == null || where(m)))
            .SelectMany(m => m.Body.Instructions.Where(match).Select(i => new Site(m, i, patch))).ToList();
        return found.Count == expected ? found : [new Site(null, null, null, $"{type.Name}.{method ?? "*"}: {found.Count} sites, expected {expected}")];
    }

    /// <summary>Applies a group of sites, or none of them if any part didn't match.</summary>
    void Group(string name, params List<Site>[] parts)
    {
        var sites = parts.SelectMany(p => p).ToList();
        if (sites.FirstOrDefault(s => s.Mismatch != null) is { } bad)
        {
            _log($"  WARNING: draw distance: {name} has changed shape ({bad.Mismatch}); left at the console distance");
            return;
        }
        foreach (var method in sites.Select(s => s.Method!).Distinct()) method.Body.SimplifyMacros();
        foreach (var s in sites) s.Patch!(s.Method!.Body.GetILProcessor(), s.At!);
        foreach (var method in sites.Select(s => s.Method!).Distinct()) method.Body.OptimizeMacros();
        _log($"  draw distance: {name} ({sites.Count} sites in {string.Join(", ", sites.Select(s => $"{s.Method!.DeclaringType.Name}.{s.Method.Name}").Distinct())})");
    }

    /// <summary>Replaces the instruction (in place, so branches to it still land) with a call.</summary>
    static Action<ILProcessor, Instruction> Replace(MethodReference getter) => (_, i) => { i.OpCode = OpCodes.Call; i.Operand = getter; };
    /// <summary>Keeps the instruction and passes its value through a call (value -> value).</summary>
    static Action<ILProcessor, Instruction> Then(MethodReference filter) => (il, i) => il.InsertAfter(i, il.Create(OpCodes.Call, filter));
    static Action<ILProcessor, Instruction> Constant(int value) => (_, i) => { i.OpCode = OpCodes.Ldc_I4; i.Operand = value; };

    static IEnumerable<Instruction> Following(Instruction i, int count)
    {
        for (var n = i.Next; n != null && count-- > 0; n = n.Next) yield return n;
    }

    static IEnumerable<Instruction> Preceding(Instruction i, int count)
    {
        for (var n = i.Previous; n != null && count-- > 0; n = n.Previous) yield return n;
    }

    static bool StoresField(Instruction? i, string field) => i is { OpCode.Code: Code.Stfld, Operand: FieldReference f } && f.Name == field;

    static bool IsR4(Instruction i, float value) => i.OpCode == OpCodes.Ldc_R4 && (float)i.Operand == value;
    static bool StoresStatic(Instruction? i, string field) => i is { OpCode.Code: Code.Stsfld, Operand: FieldReference f } && f.Name == field;

    static int? I4(Instruction? i) => i?.OpCode.Code switch
    {
        Code.Ldc_I4_M1 => -1, Code.Ldc_I4_0 => 0, Code.Ldc_I4_1 => 1, Code.Ldc_I4_2 => 2, Code.Ldc_I4_3 => 3, Code.Ldc_I4_4 => 4,
        Code.Ldc_I4_5 => 5, Code.Ldc_I4_6 => 6, Code.Ldc_I4_7 => 7, Code.Ldc_I4_8 => 8,
        Code.Ldc_I4_S => (sbyte)i.Operand, Code.Ldc_I4 => (int)i.Operand,
        _ => null,
    };
}
