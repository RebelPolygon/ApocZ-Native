using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace ApocZ.Installer;

/// <summary>
/// Motion interpolation beyond the camera (docs/rendering.md): the draw methods' reads of per-slot
/// poses, transforms, animation frames and the flashlight go through ApocZ.Compat.Interpolation, which blends them
/// between the previous tick and the shown one. Only draw methods are patched; the simulation reads the originals.
/// </summary>
public sealed partial class Relinker
{
    MethodReference Interp(ModuleDefinition module, string name) =>
        module.ImportReference(_compat.GetType("ApocZ.Compat.Interpolation").Methods.Single(m => m.Name == name));

    IEnumerable<MethodDefinition> Methods(ModuleDefinition module, string type, params string[] names) =>
        module.GetType(type)?.Methods.Where(m => m.HasBody && names.Contains(m.Name)) ?? [];

    void PatchInterpolation(ModuleDefinition module)
    {
        if (module.Assembly.Name.Name is not ("EGEngine" or "ApocZ")) return;
        int n;

        // Zombies and the bear: world transform, GPU animation frame, crossfade weight.
        n = RedirectSlotReads(Methods(module, "GameEngine.ZombieBot", "Draw", "DrawShadow"), ["WorldTransform"], Interp(module, "World"));
        n += RedirectSlotReads(Methods(module, "GameEngine.ZombieBot", "Draw", "DrawShadow"), ["FrameIndex"], Interp(module, "AnimFrame"));
        n += RedirectCalls(Methods(module, "GameEngine.ZombieBot", "Draw"), "GetAnimationBlendTime", 0, Interp(module, "BlendTime"));
        n += RedirectSlotReads(Methods(module, "GameEngine.BlackBearBot", "Draw"), ["WorldTransform"], Interp(module, "World"));
        n += RedirectCalls(Methods(module, "GameEngine.BlackBearBot", "Draw"), "GetSkinTransforms", 1, Interp(module, "SkinTransforms"));
        if (module.GetType("GameEngine.ZombieBot") != null) _log($"  zombies and bear: transforms, animation frames and poses blended between ticks ({n} reads)");

        // Player bodies (third person, split-screen partners, other players) and the weapon in their hands.
        var bodies = Methods(module, "EGEngine.PlayerBase", "DrawPlayer", "DrawPlayerShadow", "DrawNetPlayer").ToList();
        if (bodies.Count > 0)
        {
            n = RedirectCalls(bodies, "GetSkinTransforms", 1, Interp(module, "SkinTransforms"));
            n += RedirectCalls(bodies, "GetWorldTransformBlend", 3, Interp(module, "WorldTransformBlend"));
            n += RedirectBodyPosition(bodies, Interp(module, "BodyPosition"));
            _log($"  player bodies: poses and positions blended between ticks ({n} reads)");
        }

        // First person: the arms, the weapon and its parts, the scope and sights, relative to the camera.
        (string Type, string Method, int PlayerArg)[] firstPerson =
        [
            ("EGEngine.FPSWeaponBase", "Draw", 2), ("EGEngine.FPSWeaponBase", "DrawPostLens", 2), ("EGEngine.FPSWeaponBase", "DrawMuzzleFlash", 2),
            ("EGEngine.FPSWeaponBase", "DrawDepth", 2), ("EGEngine.PlayerBase", "DrawPostLens", 0), ("EGEngine.FPSScopeSightsBase", "PostDrawScope", 2),
        ];
        var fpMethods = new List<MethodDefinition>();
        foreach (var (type, name, arg) in firstPerson)
            foreach (var m in Methods(module, type, name).Where(m => m.Parameters.Count >= arg))
            {
                var il = m.Body.GetILProcessor();
                var first = m.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Ldarg, arg == 0 ? m.Body.ThisParameter : m.Parameters[arg - 1]));
                il.InsertBefore(first, il.Create(OpCodes.Call, Interp(module, "FirstPerson")));
                fpMethods.Add(m);
            }
        fpMethods.AddRange(Methods(module, "EGEngine.FPSScopeSightsBase", "Draw"));
        if (fpMethods.Count > 0)
        {
            string[] parts = ["matWeaponTransform", "matMagTransform", "matBoltTransform", "matKnifeTransform", "matM203Transform",
                              "matScopeTransform", "matFrontSightTransform", "matRearSightTransform"];
            n = RedirectSlotReads(fpMethods, parts, Interp(module, "FirstPersonPart"));
            n += RedirectCalls(fpMethods, "GetSkinTransforms", 1, Interp(module, "FirstPersonSkinTransforms"));
            n += RedirectCalls(fpMethods, "GetWorldTransformBlend", 3, Interp(module, "FirstPersonWorldTransformBlend"));
            _log($"  first-person arms and weapon: poses blended relative to the camera ({n} reads)");
        }

        // Vehicles: chassis and body, stored relative to the slot's render origin.
        n = RedirectSlotReads(Methods(module, "EGEngine.VehicleCls", "Draw", "DrawAlpha", "DrawShadowMap"), ["matWorld", "matChasis"], Interp(module, "RenderSpace"));
        if (n > 0) _log($"  vehicles: transforms blended between ticks ({n} reads)");

        // Ragdolls (zombies, the bear): the simulation keeps a copy of each tick's pose per queue slot; the draw blends them.
        n = 0;
        foreach (var m in Methods(module, "GameEngine.ZombieBot", "SetRagdoll").Concat(Methods(module, "GameEngine.BlackBearBot", "SetRagdoll")))
        {
            var il = m.Body.GetILProcessor();
            foreach (var call in m.Body.Instructions.Where(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference { Name: "Update", DeclaringType.Name: "Ragdoll" }
                && i.Previous is { OpCode.Code: Code.Ldfld } && i.Previous.Previous is { OpCode.Code: Code.Ldarg_0 }).ToList())
            {
                var field = (FieldReference)call.Previous.Operand;
                Instruction[] publish = [il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, field), il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Call, Interp(module, "PublishRagdoll"))];
                var after = call;
                foreach (var ins in publish) { il.InsertAfter(after, ins); after = ins; }
                n++;
            }
        }
        foreach (var m in Methods(module, "GameEngine.ZombieBot", "DrawRagdoll").Concat(Methods(module, "GameEngine.BlackBearBot", "DrawRagdoll")))
        {
            var il = m.Body.GetILProcessor();
            foreach (var ld in m.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference { Name: "RagdollSkinPose" }).ToList())
            {
                ld.OpCode = OpCodes.Ldarg_1; ld.Operand = null;
                il.InsertAfter(ld, il.Create(OpCodes.Call, Interp(module, "RagdollPose")));
                n++;
            }
        }
        if (n > 0) _log($"  ragdolls: poses kept per tick and blended ({n})");

        // The first-person melee swing that didn't show when started during the walk-to-run crossfade (MeleeAnimation.cs).
        foreach (var m in Methods(module, "EGEngine.PlayerBase", "Update").Where(m => m.Parameters.Count == 2))
        {
            var calls = m.Body.Instructions.Where(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference { Name: "PlayAnimation", DeclaringType.Name: "Animation", Parameters.Count: 3 }).ToList();
            var target = module.ImportReference(_compat.GetType("ApocZ.Compat.MeleeAnimation").Methods.Single(x => x.Name == "PlayAnimation"));
            foreach (var c in calls) { c.OpCode = OpCodes.Call; c.Operand = target; }
            _log(calls.Count == 2 ? "  PlayerBase.Update: the first-person melee swing also starts during a crossfade (2)"
                                  : $"  WARNING: PlayerBase.Update: expected 2 melee PlayAnimation calls, found {calls.Count}");
        }

        // Entering a vehicle offline (VehicleCls.Update): the online paths place the chase camera behind the car with
        // PlayerAttachHardSetCamera; the offline one didn't, so the camera flew in from wherever it last was (often the
        // far side of the map) for about a second. Call it there too.
        foreach (var m in Methods(module, "EGEngine.VehicleCls", "Update").Where(m => m.Parameters.Count >= 3 && m.Parameters[2].ParameterType.Name == "PlayerBase"))
        {
            var hardSet = m.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().FirstOrDefault(r => r.Name == "PlayerAttachHardSetCamera");
            var offline = m.Body.Instructions.Where(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference { Name: "PlayDoorSound" }
                && i.Previous?.Previous?.OpCode == OpCodes.Stelem_Ref && i.Next?.OpCode.FlowControl == FlowControl.Branch).ToList();
            if (hardSet == null || offline.Count != 1) { _log($"  WARNING: VehicleCls.Update has changed shape; offline vehicle entry keeps its camera fly-in ({offline.Count})"); continue; }
            var il = m.Body.GetILProcessor();
            Instruction[] code = [il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg, m.Parameters[2]), il.Create(OpCodes.Call, hardSet)];
            var after = offline[0];
            foreach (var ins in code) { il.InsertAfter(after, ins); after = ins; }
            _log("  VehicleCls.Update: entering a vehicle offline places the camera like online (no fly-in)");
        }

        // Particles: the simulation records each quad's last step as it builds the slot's vertex buffer
        // (particles.UpdatePlayer); the world particle pass draws them moved back along it by 1 - alpha.
        foreach (var m in Methods(module, "EGEngine.particles", "UpdatePlayer").Where(m => m.Parameters.Count == 2))
        {
            var code = m.Body.Instructions;
            var counts = code.Where(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference { Name: "m_TmpBuffCount" }).ToList();
            var reset = counts.FirstOrDefault(i => i.Next?.OpCode == OpCodes.Ldarg_2 && i.Next.Next?.OpCode == OpCodes.Ldc_I4_0 && i.Next.Next.Next?.OpCode == OpCodes.Stelem_I4);
            var increment = counts.LastOrDefault(i => i.Next?.OpCode == OpCodes.Ldarg_2 && i.Next.Next?.OpCode == OpCodes.Ldelema);
            var particle = code.FirstOrDefault(i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference { Name: "m_Particles" }
                && i.Next?.OpCode.Code is Code.Ldloc_S or Code.Ldloc && i.Next.Next?.OpCode == OpCodes.Ldelem_Ref
                && i.Next.Next.Next is { OpCode.Code: Code.Ldfld, Operand: FieldReference { Name: "textureOffset" } });
            if (reset == null || increment?.Previous?.OpCode != OpCodes.Ldarg_0 || particle == null)
            {
                _log("  WARNING: particles.UpdatePlayer has changed shape; particles move at 30 Hz");
                continue;
            }
            var il = m.Body.GetILProcessor();
            var store = reset.Next.Next.Next;
            il.InsertAfter(store, il.Create(OpCodes.Call, Interp(module, "ParticlesBegin")));
            il.InsertAfter(store, il.Create(OpCodes.Ldarg_2));
            var start = increment.Previous;   // ldarg.0 of `m_TmpBuffCount[qIndex]++`
            Instruction[] quad = [il.Create(OpCodes.Ldsfld, (FieldReference)particle.Operand), il.Create(particle.Next.OpCode, (VariableDefinition)particle.Next.Operand),
                il.Create(OpCodes.Ldelem_Ref), il.Create(OpCodes.Ldarg_2), il.Create(OpCodes.Call, Interp(module, "ParticleQuad"))];
            foreach (var ins in quad) il.InsertBefore(start, ins);
            foreach (var i in code.Where(i => i.Operand == start && !quad.Contains(i))) i.Operand = quad[0];
            var draw = Methods(module, "EGEngine.particles", "Draw").SingleOrDefault(d => d.Parameters.Count == 3 && d.Parameters[0].ParameterType.Name == "PlayerBase");
            static bool FromTmpBuff(Instruction i) { for (int k = 0; k < 8 && i != null; k++, i = i.Previous) if (i.Operand is FieldReference { Name: "m_TmpBuff" }) return true; return false; }
            var call = draw?.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference { Name: "DrawUserPrimitives" } && FromTmpBuff(i));
            if (call == null) { _log("  WARNING: particles.Draw has changed shape; particles move at 30 Hz"); continue; }
            var dil = draw!.Body.GetILProcessor();
            dil.InsertBefore(call, dil.Create(OpCodes.Ldarg_3));
            call.OpCode = OpCodes.Call; call.Operand = Interp(module, "DrawParticles");
            _log("  particles: drawn moved back along their last step by the frame's alpha");
        }

        // The flashlight (a dynamic spot light the simulation adds every tick).
        foreach (var m in Methods(module, "EGEngine.ePointLights", "ProcessDefferedLights"))
        {
            var gets = m.Body.Instructions.Where(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference { Name: "get_Item" } r
                && r.DeclaringType is GenericInstanceType g && g.GenericArguments[0].Name == "eLevelLight").ToList();
            var il = m.Body.GetILProcessor();
            foreach (var get in gets)
            {
                var lightType = ((GenericInstanceType)((MethodReference)get.Operand).DeclaringType).GenericArguments[0];
                var cast = il.Create(OpCodes.Castclass, lightType);
                il.InsertAfter(get, cast);
                il.InsertAfter(get, il.Create(OpCodes.Call, Interp(module, "Light")));
                il.InsertAfter(get, il.Create(OpCodes.Ldarg_1));
            }
            _log(gets.Count > 0 ? $"  ePointLights: the flashlight's position and direction blended between ticks ({gets.Count})"
                                : "  WARNING: ePointLights.ProcessDefferedLights has changed shape; the flashlight moves at 30 Hz");
        }
    }

    /// <summary>`ldfld T[] field; ldarg/ldloc slot; ldelem(a) T` -> `call Interpolation.X(T[] slots, int slot)`. X returns
    /// T, or ref T for address loads (followed by ldobj or a field/method read). Returns the number replaced.</summary>
    int RedirectSlotReads(IEnumerable<MethodDefinition> methods, string[] fields, MethodReference target)
    {
        int n = 0;
        bool byRef = target.ReturnType.IsByReference;
        foreach (var method in methods)
        {
            var body = method.Body;
            body.SimplifyMacros();
            var il = body.GetILProcessor();
            foreach (var ld in body.Instructions.Where(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference f && fields.Contains(f.Name) && f.FieldType.IsArray).ToList())
            {
                var index = ld.Next;
                var elem = index?.Next;
                if (index == null || elem == null || index.OpCode.Code is not (Code.Ldarg or Code.Ldloc)) continue;
                if (byRef && elem.OpCode == OpCodes.Ldelema && elem.Next?.OpCode.Code is Code.Ldobj or Code.Ldfld or Code.Ldflda or Code.Call or Code.Callvirt)
                { elem.OpCode = OpCodes.Call; elem.Operand = target; n++; }
                else if (byRef && elem.OpCode == OpCodes.Ldelem_Any)
                { var t = elem.Operand; elem.OpCode = OpCodes.Call; elem.Operand = target; il.InsertAfter(elem, il.Create(OpCodes.Ldobj, (TypeReference)t)); n++; }
                else if (!byRef && elem.OpCode == OpCodes.Ldelem_R4)
                { elem.OpCode = OpCodes.Call; elem.Operand = target; n++; }
                else _log($"  WARNING: {method.DeclaringType.Name}.{method.Name}: {((FieldReference)ld.Operand).Name} read not redirected ({elem.OpCode} {elem.Next?.OpCode})");
            }
            body.OptimizeMacros();
        }
        return n;
    }

    /// <summary>Instance calls `name` (with <paramref name="parameters"/> parameters) -> static compat method taking the
    /// instance as object first.</summary>
    static int RedirectCalls(IEnumerable<MethodDefinition> methods, string name, int parameters, MethodReference target)
    {
        int n = 0;
        foreach (var method in methods)
            foreach (var ins in method.Body.Instructions)
                if (ins.OpCode.Code is Code.Call or Code.Callvirt && ins.Operand is MethodReference m && m.Name == name && m.Parameters.Count == parameters && m.HasThis)
                { ins.OpCode = OpCodes.Call; ins.Operand = target; n++; }
        return n;
    }

    /// <summary>`ldarg.0; ldfld vecPosition` in a body draw -> `ldarg.0; ldarg qIndex; call BodyPosition(player, slot)`.</summary>
    int RedirectBodyPosition(IEnumerable<MethodDefinition> methods, MethodReference target)
    {
        int n = 0;
        foreach (var method in methods)
        {
            var slot = method.Parameters.FirstOrDefault(p => p.Name == "qIndex" && p.ParameterType.MetadataType == MetadataType.Int32);
            if (slot == null) { _log($"  WARNING: {method.DeclaringType.Name}.{method.Name}: no qIndex parameter; body position not blended"); continue; }
            var il = method.Body.GetILProcessor();
            foreach (var ld in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference { Name: "vecPosition" }
                && i.Previous?.OpCode == OpCodes.Ldarg_0).ToList())
            {
                ld.OpCode = OpCodes.Ldarg; ld.Operand = slot;
                il.InsertAfter(ld, il.Create(OpCodes.Call, target));
                n++;
            }
            method.Body.OptimizeMacros();
        }
        return n;
    }
}
