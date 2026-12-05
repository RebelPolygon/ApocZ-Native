using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ApocZ.Installer;

/// <summary>
/// The HUD toggle (ApocZ.Compat.Hud).
///
/// The HUD is drawn by SimpleZombieAI.DrawPost, which also draws the inventory, the death screen, the scope and the
/// black fade, and runs game logic (the day clock, the fade the vehicles wait for, HUD timers). So nothing is skipped
/// as a whole: each HUD drawing call goes through a small wrapper, added to the game's own type, that makes the call
/// only while the HUD is shown. Gated: the sprite draws between the scope overlay and the black fade (help prompts,
/// stats, compass, ammo, hit indicators, the offline notice), the crosshair, centre and clan messages, world-item
/// prompts, the vehicle HUD (not its menu), and floating text over objects (PostMenuUI.Draw).
/// </summary>
public sealed partial class Relinker
{
    void PatchHud(ModuleDefinition module)
    {
        var hud = _compat.GetType("ApocZ.Compat.Hud");
        MethodReference Predicate(string name) => module.ImportReference(hud.Methods.Single(m => m.Name == name));

        var drawPost = Methods(module, "GameEngine.SimpleZombieAI", "DrawPost").SingleOrDefault(m => m.Parameters.Count == 2);
        if (drawPost != null)
        {
            var ins = drawPost.Body.Instructions;
            int scope = ins.ToList().FindLastIndex(i => i.Operand is FieldReference { Name: "DragunovScope" });
            int fade = scope < 0 ? -1 : ins.ToList().FindIndex(scope, i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference { Name: "BlackFadeTimer" });
            if (scope < 0 || fade < 0)
            {
                _log("  WARNING: SimpleZombieAI.DrawPost has changed shape; the HUD can't be hidden");
            }
            else
            {
                int sprites = 0, calls = 0;
                for (int i = 0; i < ins.Count; i++)
                {
                    if (ins[i].OpCode.Code is not (Code.Call or Code.Callvirt) || ins[i].Operand is not MethodReference target) continue;
                    bool inHud = i > scope && i < fade;
                    string type = target.DeclaringType.Name, name = target.Name;
                    // The game draws through its own sbSpriteBatch (a SpriteBatch).
                    if (inHud && type is "SpriteBatch" or "sbSpriteBatch" && name is "Draw" or "DrawString") { Gate(module, drawPost, ins[i], Predicate("Shown")); sprites++; }
                    // Vehicles and the inventory both call PropModelBase.DrawPost; the vehicles are AIBase.AllVehicles[j].
                    else if (inHud && name == "DrawPost" && type is "VehicleCls" or "PropModelBase" && LoadsNearby(ins, i, "AllVehicles"))
                    { Gate(module, drawPost, ins[i], Predicate("VehicleHudShown")); calls++; }
                    else if (inHud && (type, name) is ("WorldItemsCls", "DrawPost") or ("PlayerBase", "DrawReticle")) { Gate(module, drawPost, ins[i], Predicate("Shown")); calls++; }
                    else if ((type, name) is ("GenericMessages", "DrawPost") or ("ClanCls", "DrawPost")) { Gate(module, drawPost, ins[i], Predicate("Shown")); calls++; }
                }
                _log($"  SimpleZombieAI.DrawPost: HUD drawing can be hidden ({sprites} sprite draws, {calls} calls)");
            }
        }
        var postUi = Methods(module, "EGEngine.PostMenuUI", "Draw").SingleOrDefault(m => m.Parameters.Count == 2);
        if (postUi != null)
        {
            int n = 0;
            foreach (var call in postUi.Body.Instructions.Where(i => i.OpCode.Code is Code.Call or Code.Callvirt
                && i.Operand is MethodReference { Name: "Draw", DeclaringType.Name: "MediaEmitterClass" }).ToList())
            { Gate(module, postUi, call, Predicate("Shown")); n++; }
            if (n > 0) _log($"  PostMenuUI.Draw: floating text can be hidden with the HUD ({n})");
        }
    }

    /// <summary>A load of the field <paramref name="field"/> within the few instructions before <paramref name="at"/>.</summary>
    static bool LoadsNearby(Mono.Collections.Generic.Collection<Instruction> ins, int at, string field)
    {
        for (int k = at - 1; k >= 0 && k >= at - 8; k--)
            if (ins[k].Operand is FieldReference f && f.Name == field) return true;
        return false;
    }

    readonly Dictionary<(ModuleDefinition, string, string), MethodDefinition> _gates = [];

    /// <summary>Replaces <paramref name="call"/> with a call to a static wrapper in the same type: it makes the
    /// original call only if <paramref name="predicate"/> (a static bool method) returns true. Same stack in, nothing
    /// out (gated calls return void).</summary>
    void Gate(ModuleDefinition module, MethodDefinition method, Instruction call, MethodReference predicate)
    {
        var target = (MethodReference)call.Operand;
        if (target.ReturnType.MetadataType != MetadataType.Void) return;
        var key = (module, target.FullName + "|" + call.OpCode.Code, predicate.Name);
        if (!_gates.TryGetValue(key, out var gate))
        {
            gate = new MethodDefinition($"ApocZ_Gate{_gates.Count}", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Void);
            // A struct's instance methods take its address (the game's sbSpriteBatch is a struct, called on
            // ldsflda Menu.spriteBatch), so the wrapper takes it by reference too.
            if (target.HasThis)
                gate.Parameters.Add(new ParameterDefinition("self", ParameterAttributes.None,
                    target.DeclaringType.Resolve()?.IsValueType == true ? new ByReferenceType(target.DeclaringType) : target.DeclaringType));
            foreach (var p in target.Parameters) gate.Parameters.Add(new ParameterDefinition(p.Name, ParameterAttributes.None, p.ParameterType));
            var il = gate.Body.GetILProcessor();
            var ret = il.Create(OpCodes.Ret);
            il.Append(il.Create(OpCodes.Call, predicate));
            il.Append(il.Create(OpCodes.Brfalse, ret));
            foreach (var p in gate.Parameters) il.Append(il.Create(OpCodes.Ldarg, p));
            il.Append(il.Create(call.OpCode, target));
            il.Append(ret);
            method.DeclaringType.Methods.Add(gate);
            _gates[key] = gate;
        }
        else if (gate.DeclaringType != method.DeclaringType)
        {
            // Wrappers are private to the type they were made in; make one for this type too.
            _gates.Remove(key);
            Gate(module, method, call, predicate);
            return;
        }
        call.OpCode = OpCodes.Call;
        call.Operand = gate;
    }
}
