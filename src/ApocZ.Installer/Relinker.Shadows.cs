using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace ApocZ.Installer;

/// <summary>
/// Shadow Quality presets (ApocZ.Compat.Shadows). The sun's two shadow maps get their extents in
/// PlayerBase.CalculateLightMatrices and their sizes in LevelBaseMenu.LoadRenderTargets, from literals and fields;
/// each is passed through (or replaced by) a getter in compat that follows the preset while the game runs. The
/// shadow-map clear in LevelGame.DrawShadowMap goes through compat too (larger maps need a larger "empty" value).
/// The lighting pass's matching literals become effect parameters at install (Effects/ShadowConstants.cs).
/// Each group is matched by its exact shape and applied whole or not at all (logged), leaving the console values.
/// </summary>
public sealed partial class Relinker
{
    void PatchShadows(ModuleDefinition module)
    {
        var shadows = _compat.GetType("ApocZ.Compat.Shadows");
        MethodReference Get(string name) => module.ImportReference(shadows.Methods.Single(m => m.Name == name));

        var player = module.GetType("EGEngine.PlayerBase");
        var light = player?.Methods.SingleOrDefault(m => m.Name == "CalculateLightMatrices" && m.HasBody);
        if (light != null)
        {
            ShadowGroup("cascade extents", light, [
                // shadowScale = 2 (the near map's half-size is 256 * shadowScale)
                .. ShadowSites(light, i => i.OpCode == OpCodes.Ldc_R4 && (float)i.Operand == 2f &&
                    i.Next is { OpCode.Code: Code.Stfld, Operand: FieldReference { Name: "shadowScale" } }, 1, ReplaceWith(Get("NearScale"))),
                // zFar = lightDistance * 1.25
                .. ShadowSites(light, i => i.OpCode == OpCodes.Ldc_R4 && (float)i.Operand == 1.25f, 1, ReplaceWith(Get("FarPlaneFactor"))),
                // the far map: centred lookAtDis2 ahead, half-size 256 * scaleX / scaleY
                .. ShadowSites(light, i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference { Name: "lookAtDis2" }, 1, Filter(Get("FarAhead"))),
                .. ShadowSites(light, i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference { Name: "scaleX" or "scaleY" }, 4, Filter(Get("FarScale"))),
            ]);
        }

        var level = module.GetType("EGEngine.LevelBaseMenu");
        var targets = level?.Methods.SingleOrDefault(m => m.Name == "LoadRenderTargets" && m.HasBody);
        if (targets != null)
        {
            ShadowGroup("shadow map sizes", targets, [
                .. ShadowSites(targets, i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference { Name: "ShadowTextureSize" }, 2, Filter(Get("NearMapSize"))),
                .. ShadowSites(targets, i => i.OpCode == OpCodes.Ldc_I4 && (int)i.Operand == 1024, 2, ReplaceWith(Get("FarMapSize"))),
            ]);
        }

        // Tree billboards' shadows (ShaderTerrain pass 8): the effect samples the billboard atlas point-filtered, so
        // their alpha-tested outlines are staircases of atlas texels however fine the shadow map is.
        var trees = module.GetType("EGEngine.TerrainVegetation")?.Methods.SingleOrDefault(m => m.Name == "DrawShadowMap" && m.HasBody);
        if (trees != null)
        {
            ShadowGroup("tree shadow filtering", trees, [
                .. ShadowSites(trees, i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference { Name: "Apply", DeclaringType.Name: "EffectPass" },
                    1, (il, i) => il.InsertAfter(i, il.Create(OpCodes.Call, Get("TreeShadowSampling")))),
            ]);
        }

        var draw = module.GetType("GameEngine.LevelGame")?.Methods.SingleOrDefault(m => m.Name == "DrawShadowMap" && m.HasBody);
        if (draw != null)
        {
            ShadowGroup("shadow map clear", draw, [
                .. ShadowSites(draw, i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference { Name: "Clear", Parameters.Count: 4 } c &&
                    c.DeclaringType.FullName == "Microsoft.Xna.Framework.Graphics.GraphicsDevice" && c.Parameters[1].ParameterType.Name == "Color",
                    1, ReplaceWith(Get("ClearShadowMap"))),
            ]);
        }
    }

    static List<(Instruction At, Action<ILProcessor, Instruction> Patch)>? ShadowSites(MethodDefinition method, Func<Instruction, bool> match,
        int expected, Action<ILProcessor, Instruction> patch)
    {
        var found = method.Body.Instructions.Where(match).Select(i => (i, patch)).ToList();
        return found.Count == expected ? found : null;
    }

    void ShadowGroup(string name, MethodDefinition method, params List<(Instruction At, Action<ILProcessor, Instruction> Patch)>?[] parts)
    {
        if (parts.Any(p => p == null))
        {
            _log($"  WARNING: shadow quality: {method.DeclaringType.Name}.{method.Name} has changed shape; {name} stay at the console values");
            return;
        }
        method.Body.SimplifyMacros();
        var il = method.Body.GetILProcessor();
        foreach (var (at, patch) in parts.SelectMany(p => p!)) patch(il, at);
        method.Body.OptimizeMacros();
        _log($"  shadow quality: {name} ({method.DeclaringType.Name}.{method.Name})");
    }

    /// <summary>The instruction (kept in place, so branches to it still land) becomes a call.</summary>
    static Action<ILProcessor, Instruction> ReplaceWith(MethodReference call) => (_, i) => { i.OpCode = OpCodes.Call; i.Operand = call; };
    /// <summary>The instruction's value is passed through a call.</summary>
    static Action<ILProcessor, Instruction> Filter(MethodReference call) => (il, i) => il.InsertAfter(i, il.Create(OpCodes.Call, call));
}
