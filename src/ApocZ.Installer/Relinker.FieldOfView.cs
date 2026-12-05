using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ApocZ.Installer;

/// <summary>
/// Field of View (ApocZ.Compat.FieldOfView). Every gameplay view (first person, sights and scopes, third person, the
/// vehicle camera, the in-world menus) and its sky dome is built by Matrix.CreatePerspectiveFieldOfView in
/// PlayerBase.Update, from the player's Zoom. Those calls go through FieldOfView.GameplayProjection, which widens the
/// angle; the gun in the player's hands, the menus and Set Character have projections of their own and keep them.
/// All nine sites are patched or none (logged).
/// </summary>
public sealed partial class Relinker
{
    void PatchFieldOfView(ModuleDefinition module)
    {
        var update = Methods(module, "EGEngine.PlayerBase", "Update").SingleOrDefault(m => m.Parameters.Count == 2);
        if (update == null) return;
        var sites = update.Body.Instructions.Where(i => i.OpCode.Code == Code.Call && i.Operand is MethodReference
            { Name: "CreatePerspectiveFieldOfView", DeclaringType.Name: "Matrix", Parameters.Count: 4 }).ToList();
        if (sites.Count != 9)
        {
            _log($"  WARNING: PlayerBase.Update has changed shape; field of view stays at the console's ({sites.Count} projections, expected 9)");
            return;
        }
        var hook = module.ImportReference(_compat.GetType("ApocZ.Compat.FieldOfView").Methods.Single(m => m.Name == "GameplayProjection"));
        foreach (var call in sites) call.Operand = hook;
        _log("  PlayerBase.Update: gameplay projections follow Field of View (9)");
    }
}
