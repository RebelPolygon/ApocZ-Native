using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace ApocZ.Installer;

/// <summary>
/// Anisotropic filtering (ApocZ.Compat.TextureFiltering): a call to TextureFiltering.BeforeDraw goes in front of each
/// of the game's GraphicsDevice draw calls, after their arguments are pushed. It takes and leaves nothing on the
/// stack, and branches or handlers that pointed at the draw call now point at it, so it runs on every path.
/// </summary>
public sealed partial class Relinker
{
    static readonly string[] DrawCalls =
        ["DrawIndexedPrimitives", "DrawPrimitives", "DrawInstancedPrimitives", "DrawUserPrimitives", "DrawUserIndexedPrimitives"];

    void PatchTextureFiltering(ModuleDefinition module)
    {
        var hook = module.ImportReference(_compat.GetType("ApocZ.Compat.TextureFiltering").Methods.Single(m => m.Name == "BeforeDraw"));
        int patched = 0;
        foreach (var method in AllMethods(module).Where(m => m.HasBody).ToList())
        {
            var body = method.Body;
            var draws = body.Instructions.Where(i => i.OpCode.Code is Code.Call or Code.Callvirt && i.Operand is MethodReference
                { DeclaringType.FullName: "Microsoft.Xna.Framework.Graphics.GraphicsDevice" } t && DrawCalls.Contains(t.Name)).ToList();
            if (draws.Count == 0) continue;
            body.SimplifyMacros();   // long branches: inserted code must not push a short branch out of range
            var il = body.GetILProcessor();
            foreach (var call in draws)
            {
                var at = call.Previous is { OpCode.OpCodeType: OpCodeType.Prefix } prefix ? prefix : call;
                var before = il.Create(OpCodes.Call, hook);
                il.InsertBefore(at, before);
                foreach (var ins in body.Instructions)
                    if (ins.Operand == at && ins != before) ins.Operand = before;
                    else if (ins.Operand is Instruction[] targets)
                        for (int k = 0; k < targets.Length; k++) if (targets[k] == at) targets[k] = before;
                foreach (var h in body.ExceptionHandlers)
                {
                    if (h.TryStart == at) h.TryStart = before;
                    if (h.HandlerStart == at) h.HandlerStart = before;
                    if (h.FilterStart == at) h.FilterStart = before;
                    if (h.TryEnd == at) h.TryEnd = before;
                    if (h.HandlerEnd == at) h.HandlerEnd = before;
                }
                patched++;
            }
            body.OptimizeMacros();
        }
        if (patched > 0) _log($"  anisotropic filtering: {patched} draw calls hooked");
    }
}
