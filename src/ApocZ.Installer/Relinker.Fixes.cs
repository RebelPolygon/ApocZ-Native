using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ApocZ.Installer;

/// <summary>Fixes for bugs in the original game's own logic, found by reading its code (each applied only if the code
/// has the expected shape).</summary>
partial class Relinker
{
    /// <summary>
    /// Infinite / over-capacity ammo (reported since patch 1.1). ApocZ's reload takes the rounds out of an ammo item when
    /// it starts and sets the weapon's "total" to fill the magazine from when the animation ends. When the item can't
    /// fill the magazine, the original set total = rounds already in the magazine + the item's rounds, and the fill then
    /// added that total on top of the magazine: the rounds already loaded were counted twice (20 of 30 plus a 5-round
    /// item gave 30; the shotgun loaded the same extra shells one by one). Total is now just the item's rounds.
    ///
    /// The shotgun's shell-by-shell loop also stopped only when total was exactly 0 or the magazine exactly full, so an
    /// empty ammo item (total 0, then -1) or anything that ever pushed the magazine past its size kept it loading
    /// shells for nothing. It now stops at total &lt;= 0 or magazine &gt;= size.
    /// </summary>
    void PatchAmmo(ModuleDefinition module)
    {
        var fps = module.GetType("EGEngine.FPSWeaponBase");
        if (fps == null) return;
        static bool Field(Instruction? i, Code code, string name) => i?.OpCode.Code == code && i.Operand is FieldReference f && f.Name == name;

        // Reload: "BulletsTotal = BulletsInMag + item.reserved0" -> "BulletsTotal = item.reserved0".
        bool reload = false;
        var method = fps.Methods.SingleOrDefault(m => m.Name == "ReloadWeapon" && m.HasBody);
        if (method != null)
        {
            var store = method.Body.Instructions.FirstOrDefault(i => Field(i, Code.Stfld, "BulletsTotal") && i.Previous?.OpCode == OpCodes.Add
                && Field(i.Previous.Previous, Code.Ldfld, "reserved0") && Field(i.Previous.Previous.Previous?.Previous, Code.Ldfld, "BulletsInMag"));
            if (store != null)
            {
                var add = store.Previous;
                var inMag = add.Previous.Previous.Previous;                 // ldfld BulletsInMag
                var weapon = inMag.Previous; var self = weapon?.Previous;   // call get_CurrentWeapon; ldarg.0
                var body = method.Body;
                bool targeted(Instruction x) => body.Instructions.Any(i => i.Operand == x || i.Operand is Instruction[] t && t.Contains(x))
                    || body.ExceptionHandlers.Any(h => h.TryStart == x || h.HandlerStart == x || h.TryEnd == x || h.HandlerEnd == x);
                if (self?.OpCode == OpCodes.Ldarg_0 && weapon?.Operand is MethodReference { Name: "get_CurrentWeapon" }
                    && !targeted(self) && !targeted(weapon) && !targeted(inMag) && !targeted(add))
                {
                    var il = body.GetILProcessor();
                    il.Remove(add); il.Remove(inMag); il.Remove(weapon); il.Remove(self);
                    reload = true;
                }
            }
        }

        // Shotgun loop: "if (BulletsTotal == 0 || BulletsInMag == MaxAmmoInClip) stop" -> "<= 0 || >= MaxAmmoInClip".
        bool shotgun = false;
        var blendOut = fps.Methods.SingleOrDefault(m => m.Name == "fpsAmin_BlendOutReached" && m.HasBody);
        if (blendOut != null)
        {
            var total = blendOut.Body.Instructions.FirstOrDefault(i => Field(i, Code.Ldfld, "BulletsTotal") && i.Next?.OpCode.Code is Code.Brfalse or Code.Brfalse_S);
            var max = blendOut.Body.Instructions.FirstOrDefault(i => Field(i, Code.Ldfld, "MaxAmmoInClip") && i.Next?.OpCode.Code is Code.Bne_Un or Code.Bne_Un_S
                && Field(i.Previous?.Previous?.Previous, Code.Ldfld, "BulletsInMag"));
            if (total != null && max != null)
            {
                var il = blendOut.Body.GetILProcessor();
                var stop = total.Next;
                stop.OpCode = OpCodes.Ble;                   // total <= 0
                il.InsertAfter(total, il.Create(OpCodes.Ldc_I4_0));
                max.Next.OpCode = OpCodes.Blt;               // keep loading while magazine < size
                shotgun = true;
            }
        }
        _log(reload && shotgun ? "  ammo: reloads no longer count loaded rounds twice; the shotgun stops at a full magazine"
                               : $"  WARNING: ammo fixes not fully applied (reload {reload}, shotgun {shotgun})");
    }

    /// <summary>Getting out of a vehicle (ApocZ.Compat.VehicleExit): after the game has placed the player, a call picks
    /// a clear spot beside, behind or in front of the vehicle, out of the path of a vehicle still rolling.</summary>
    void PatchVehicleExit(ModuleDefinition module)
    {
        var vehicle = module.GetType("EGEngine.VehicleCls");
        if (vehicle == null) return;
        var exit = vehicle.Methods.SingleOrDefault(m => m.Name == "GetOutOfTruck" && m.Parameters.Count == 2 && m.HasBody);
        if (exit == null) { _log("  WARNING: VehicleCls.GetOutOfTruck not found; vehicle exits unchanged"); return; }
        var place = module.ImportReference(_compat.GetType("ApocZ.Compat.VehicleExit").Methods.Single(m => m.Name == "Place"));
        InsertBeforeReturns(exit, il => [il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Ldarg_2), il.Create(OpCodes.Call, place)]);
        _log("  vehicles: getting out picks a clear spot, out of a rolling vehicle's path");
    }

    /// <summary>Signed packed vectors on modern .NET (see ApocZ.Compat.PackedFix): every construction of a
    /// NormalizedByte4 from four floats goes to a packer that keeps negative components.</summary>
    void PatchPackedVectors(ModuleDefinition module)
    {
        var fix = _compat.GetType("ApocZ.Compat.PackedFix");
        MethodReference? create = null, init = null;
        int n = 0;
        foreach (var type in module.GetTypes())
            foreach (var method in type.Methods.Where(m => m.HasBody))
                foreach (var i in method.Body.Instructions)
                {
                    if (i.Operand is not MethodReference { Name: ".ctor", Parameters.Count: 4 } ctor
                        || ctor.DeclaringType.FullName != "Microsoft.Xna.Framework.Graphics.PackedVector.NormalizedByte4") continue;
                    if (i.OpCode == OpCodes.Newobj) { i.OpCode = OpCodes.Call; i.Operand = create ??= module.ImportReference(fix.Methods.Single(m => m.Name == "NewNormalizedByte4")); n++; }
                    else if (i.OpCode == OpCodes.Call) { i.Operand = init ??= module.ImportReference(fix.Methods.Single(m => m.Name == "InitNormalizedByte4")); n++; }
                }
        if (n > 0) _log($"  vehicles: directions packed with their signs (NormalizedByte4 on modern .NET, {n} places)");
    }

    /// <summary>Passengers' own position follows their vehicle (ApocZ.Compat.VehicleSeats): a call at the end of
    /// PlayerBase.Update.</summary>
    void PatchPassengers(ModuleDefinition module)
    {
        var update = module.GetType("EGEngine.PlayerBase")?.Methods.SingleOrDefault(m => m.Name == "Update" && m.Parameters.Count == 2 && m.HasBody);
        if (update == null) return;
        var follow = module.ImportReference(_compat.GetType("ApocZ.Compat.VehicleSeats").Methods.Single(m => m.Name == "FollowVehicle"));
        InsertBeforeReturns(update, il => [il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, follow)]);
        _log("  vehicles: passengers move with the vehicle they're in (the v1.3 vehicle teleport)");
    }
}
