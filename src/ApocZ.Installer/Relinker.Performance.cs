using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace ApocZ.Installer;

/// <summary>Patches that make the game lighter on a PC without changing what it draws or how it plays,
/// plus the install-time measuring switch (APOCZ_PERF_COUNTERS=1).</summary>
public sealed partial class Relinker
{
    void PatchPerformance(ModuleDefinition module)
    {
        PatchDrawDistance(module);
        if (Environment.GetEnvironmentVariable("APOCZ_PERF_COUNTERS") == "1") PatchPerfCounters(module);
    }

    // --- Measuring (developer aid) -------------------------------------------------------

    static readonly string[] CountedDeviceCalls =
        ["DrawIndexedPrimitives", "DrawPrimitives", "DrawInstancedPrimitives", "DrawUserPrimitives", "DrawUserIndexedPrimitives",
         "SetRenderTarget", "SetRenderTargets", "Clear"];

    /// <summary>APOCZ_PERF_COUNTERS=1 at install: the game's GraphicsDevice draw/render-target/clear calls and
    /// EffectPass.Apply go through ApocZ.Compat.PerfStats, and every EffectParameter.SetValue, GetData and
    /// SetData call is counted (APOCZ_PERF_STATS=1 at run time prints the counts).</summary>
    void PatchPerfCounters(ModuleDefinition module)
    {
        var stats = _compat.GetType("ApocZ.Compat.PerfStats");
        MethodReference Count(string name) => module.ImportReference(stats.Methods.Single(m => m.Name == name));
        int redirected = 0, counted = 0;
        foreach (var method in AllMethods(module).Where(m => m.HasBody).ToList())
        {
            var il = method.Body.GetILProcessor();
            method.Body.SimplifyMacros();   // long branches: inserted code must not push a short branch out of range
            void CountBefore(Instruction call, string counter)
            {
                var at = call.Previous is { OpCode.OpCodeType: OpCodeType.Prefix } prefix ? prefix : call;
                il.InsertBefore(at, il.Create(OpCodes.Call, Count(counter)));
                counted++;
            }
            foreach (var ins in method.Body.Instructions.ToList())
            {
                if (ins.OpCode.Code is not (Code.Call or Code.Callvirt) || ins.Operand is not MethodReference target) continue;
                string type = target.DeclaringType.FullName;
                if ((type == "Microsoft.Xna.Framework.Graphics.GraphicsDevice" && CountedDeviceCalls.Contains(target.Name)) ||
                    (type == "Microsoft.Xna.Framework.Graphics.EffectPass" && target.Name == "Apply"))
                {
                    var replacement = FindStaticTwin(stats, target);
                    if (replacement == null) { _log($"  ! no counter for {target.FullName}"); continue; }
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = target is GenericInstanceMethod g ? Instantiate(module.ImportReference(replacement), g) : module.ImportReference(replacement);
                    redirected++;
                }
                else if (target.Name is "SetRenderTarget" or "SetRenderTargets" && type == "ApocZ.Compat.VirtualScreen")
                    CountBefore(ins, "CountRenderTarget");   // the game's render-target calls, already routed by the resolution patch
                else if (target.Name == "SetValue" && type is "Microsoft.Xna.Framework.Graphics.EffectParameter" or "ApocZ.Compat.EffectParameterHooks")
                    CountBefore(ins, "CountSetValue");
                else if (target.Name == "GetData" && type.StartsWith("Microsoft.Xna.Framework.Graphics."))
                    CountBefore(ins, "CountGetData");
                else if (target.Name == "SetData" && type.StartsWith("Microsoft.Xna.Framework.Graphics."))
                    CountBefore(ins, "CountSetData");
            }
            method.Body.OptimizeMacros();
        }
        if (redirected + counted > 0) _log($"  perf counters: {redirected} graphics calls redirected, {counted} calls counted");
    }

    /// <summary>The static in <paramref name="type"/> named like <paramref name="target"/> taking the instance first
    /// and then the same parameter types.</summary>
    static MethodDefinition? FindStaticTwin(TypeDefinition type, MethodReference target)
    {
        var element = target.GetElementMethod();
        var args = element.Parameters.Select(p => TypeKey(p.ParameterType)).ToList();
        int arity = args.Count + (target.HasThis ? 1 : 0);
        return type.Methods.SingleOrDefault(m => m.Name == target.Name && m.Parameters.Count == arity &&
            m.GenericParameters.Count == element.GenericParameters.Count &&
            m.Parameters.Skip(arity - args.Count).Select(p => TypeKey(p.ParameterType)).SequenceEqual(args));
    }

    /// <summary>A type's name for signature matching, with method generic parameters by position (a reference
    /// says "!!0" where the definition says "T").</summary>
    static string TypeKey(TypeReference t) => t switch
    {
        ArrayType a => TypeKey(a.ElementType) + "[]",
        ByReferenceType r => TypeKey(r.ElementType) + "&",
        GenericParameter { Type: GenericParameterType.Method } p => "!!" + p.Position,
        _ => t.FullName,
    };

    static MethodReference Instantiate(MethodReference method, GenericInstanceMethod like)
    {
        var g = new GenericInstanceMethod(method);
        foreach (var a in like.GenericArguments) g.GenericArguments.Add(a);
        return g;
    }
}
