using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace ApocZ.Installer;

/// <summary>
/// Frame rate and resolution patches (docs/rendering.md). The runtime side is
/// ApocZ.Compat.FrameSync (pacing, interpolation, time) and ApocZ.Compat.VirtualScreen (output and 3D resolution).
/// </summary>
public sealed partial class Relinker
{
    MethodReference FrameSync(ModuleDefinition module, string name, params string[] parameterTypes) =>
        CompatMethod(module, "ApocZ.Compat.FrameSync", name, parameterTypes);

    MethodReference CompatMethod(ModuleDefinition module, string type, string name, params string[] parameterTypes) =>
        module.ImportReference(_compat.GetType(type).Methods.Single(m => m.Name == name &&
            (parameterTypes.Length == 0 && !m.Parameters.Any() || m.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(parameterTypes))));

    MethodDefinition? Method(ModuleDefinition module, string type, string name, int? parameters = null) =>
        module.GetType(type)?.Methods.SingleOrDefault(m => m.Name == name && m.HasBody && (parameters == null || m.Parameters.Count == parameters));

    void PatchFrameRate(ModuleDefinition module)
    {
        PatchDrawLevel(module);
        PatchTimePins(module);
        PatchTickViews(module);
        PatchDrawSteps(module);
    }

    void PatchResolution(ModuleDefinition module)
    {
        if (module.Assembly.Name.Name is not ("EGEngine" or "ApocZ")) return;
        PatchVirtualScreen(module);
        PatchConsoleBackBuffer(module);
        PatchSetCharacterTarget(module);
    }

    // ---- Pacing ------------------------------------------------------------------------------------------------

    /// <summary>
    /// LevelBaseMenu.DrawLevel drew the full render slot, then freed it (one simulation tick per frame). Now:
    /// `if (FrameSync.BeginLevelFrame(DataQueueStatus, ref DataQueueRender))` chooses the slot and frees the old
    /// one when its time is up; the "free and advance" code after the draw is removed; DrawGameLevel(slot) is
    /// wrapped in FrameSync.BeforeDrawGameLevel / AfterDrawGameLevel (camera interpolation).
    /// </summary>
    void PatchDrawLevel(ModuleDefinition module)
    {
        var method = Method(module, "EGEngine.LevelBaseMenu", "DrawLevel", 0);
        if (method == null) return;
        var body = method.Body;
        body.SimplifyMacros();
        var code = body.Instructions;
        bool IsField(Instruction i, OpCode op, string name) => i.OpCode == op && i.Operand is FieldReference f && f.Name == name;
        bool shape = code.Count > 5 && IsField(code[0], OpCodes.Ldsfld, "DataQueueStatus") && IsField(code[1], OpCodes.Ldsfld, "DataQueueRender")
            && code[2].OpCode == OpCodes.Ldelem_I4 && code[3].OpCode == OpCodes.Ldc_I4 && (int)code[3].Operand == 1 && code[4].OpCode == OpCodes.Bne_Un;
        var draw = code.FirstOrDefault(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference { Name: "DrawGameLevel" });
        int freeAt = code.ToList().FindIndex(5, i => IsField(i, OpCodes.Ldsfld, "DataQueueStatus"));
        int freeEnd = freeAt < 0 ? -1 : code.ToList().FindIndex(freeAt, i => IsField(i, OpCodes.Stsfld, "DataQueueRender"));
        if (!shape || draw == null || freeAt < 0 || freeEnd < 0 || code[freeAt + 3].OpCode != OpCodes.Stelem_I4)
        {
            body.OptimizeMacros();
            _log("  WARNING: LevelBaseMenu.DrawLevel has changed shape; frame rate stays tied to the simulation");
            return;
        }
        var render = (FieldReference)code[1].Operand;
        code[1].OpCode = OpCodes.Ldsflda; code[1].Operand = render;
        code[2].OpCode = OpCodes.Call; code[2].Operand = FrameSync(module, "BeginLevelFrame", "Int32[]", "Int32&");
        code[3].OpCode = OpCodes.Nop; code[3].Operand = null;
        code[4].OpCode = OpCodes.Brfalse;
        for (int i = freeAt; i <= freeEnd; i++) { code[i].OpCode = OpCodes.Nop; code[i].Operand = null; }
        var il = body.GetILProcessor();
        il.InsertBefore(draw, il.Create(OpCodes.Call, FrameSync(module, "BeforeDrawGameLevel", "Int32")));
        il.InsertAfter(draw, il.Create(OpCodes.Call, FrameSync(module, "AfterDrawGameLevel")));
        body.OptimizeMacros();
        _log("  LevelBaseMenu.DrawLevel: frames paced by FrameSync (simulation at 30 ticks/s, camera interpolated)");
    }

    /// <summary>GameEngine.Update copies the main loop's GameTime and frame time into EndGameEngine for the
    /// simulation thread; both stores go through FrameSync.PinGameTime / PinTimeStep (one tick while it runs).</summary>
    void PatchTimePins(ModuleDefinition module)
    {
        var update = Method(module, "GameEngine.GameEngine", "Update", 1);
        if (update == null) return;
        var code = update.Body.Instructions;
        var time = code.FirstOrDefault(i => i.OpCode == OpCodes.Stsfld && i.Operand is FieldReference { Name: "currentEleapsedTime" });
        var step = code.FirstOrDefault(i => i.OpCode == OpCodes.Stsfld && i.Operand is FieldReference { Name: "currentTimeStep" });
        if (time == null || step == null) { _log("  WARNING: GameEngine.Update has changed shape; simulation time is not pinned"); return; }
        var il = update.Body.GetILProcessor();
        il.InsertBefore(time, il.Create(OpCodes.Call, FrameSync(module, "PinGameTime", "GameTime")));
        il.InsertBefore(step, il.Create(OpCodes.Call, FrameSync(module, "PinTimeStep", "Single")));
        _log("  GameEngine.Update: simulation time pinned to one tick");
    }

    /// <summary>The first-person weapon's draw methods read the tick's view, not the interpolated one: the weapon
    /// is placed relative to the tick's camera, so it stays still on screen.</summary>
    void PatchTickViews(ModuleDefinition module)
    {
        (string Type, string Method)[] methods =
        [
            ("EGEngine.FPSWeaponBase", "Draw"), ("EGEngine.FPSWeaponBase", "DrawPostLens"), ("EGEngine.FPSWeaponBase", "DrawMuzzleFlash"),
            ("EGEngine.FPSWeaponBase", "DrawDepth"), ("EGEngine.PlayerBase", "DrawPostLens"), ("EGEngine.FPSScopeSightsBase", "PostDrawScope"),
        ];
        int total = 0;
        foreach (var (typeName, name) in methods)
        {
            var type = module.GetType(typeName);
            if (type == null) continue;
            foreach (var m in type.Methods.Where(m => m.Name == name && m.HasBody))
                foreach (var ins in m.Body.Instructions)
                {
                    if (ins.Operand is not FieldReference { Name: "view", DeclaringType.Name: "DataQueue" }) continue;
                    if (ins.OpCode == OpCodes.Ldfld) { ins.OpCode = OpCodes.Call; ins.Operand = FrameSync(module, "TickView", "Object"); total++; }
                    else if (ins.OpCode == OpCodes.Ldflda) { ins.OpCode = OpCodes.Call; ins.Operand = FrameSync(module, "TickViewRef", "Object"); total++; }
                }
        }
        if (module.GetType("EGEngine.FPSWeaponBase") != null)
            _log($"  first-person weapon draws use the tick's view ({total} reads)");
    }

    enum Step { PerDraw, PerTick }

    /// <summary>Draw code that steps a timer or a scroll once per frame. PerDraw: scaled to the time the frame
    /// shows (FrameSync.DrawScale). PerTick: kept to once per simulation tick (it gates gameplay or spawns things).
    /// The constants are the per-frame steps in each method.</summary>
    static readonly (string Type, string Method, Step Kind, float[] Steps)[] DrawSteps =
    [
        ("EGEngine.PropModelBase", "DrawPostAlphaBlend", Step.PerDraw, [0.0001f, 0.05f]),       // UV scroll
        ("EGEngine.TerrainStreams", "DrawAlpha", Step.PerDraw, [0.01f, 0.001f, 0.0022f]),         // stream UV scroll
        ("EGEngine.LevelOutside", "Draw", Step.PerDraw, [0.001f, 0.0015f]),                     // bath water UV scroll
        ("EGEngine.PostMenuUI", "DrawInGameUI", Step.PerDraw, [0.009f]),                        // hit indicator fade
        ("EGEngine.VehicleCls", "DrawPost", Step.PerDraw, [0.0334f, 0.05f]),                    // instructions, fuel blink
        ("EGEngine.Menu", "DrawMenuTwoTexShake", Step.PerDraw, [0.8f, 0.01f]),                  // menu background drift
        ("EGEngine.MainMenu", "Draw", Step.PerDraw, [0.2f]),                                    // busy icon
        ("EGEngine.XBoxLiveMenu", "Draw", Step.PerDraw, [0.2f]),
        ("EGEngine.OtherGamesMenu", "Draw", Step.PerDraw, [0.2f]),
        ("EGEngine.PurchaseMenu", "Draw", Step.PerDraw, [0.05f, 0.001f]),
        // HUD timers and fades, the online day clock.
        ("GameEngine.SimpleZombieAI", "DrawPost", Step.PerDraw, [0.03334f, 0.03f, 0.0334f, 0.05f, 0.005f, 0.00015f]),
        // The black fade after entering/leaving a vehicle: VehicleCls.Update waits for it to run out.
        ("GameEngine.SimpleZombieAI", "DrawPost", Step.PerTick, [0.055f]),
    ];

    void PatchDrawSteps(ModuleDefinition module)
    {
        foreach (var group in DrawSteps.Where(d => module.GetType(d.Type) != null).GroupBy(d => (d.Type, d.Method)))
        {
            var method = Method(module, group.Key.Type, group.Key.Method, null);
            if (method == null) { _log($"  WARNING: {group.Key.Type}.{group.Key.Method} not found; its per-frame steps are not scaled"); continue; }
            var il = method.Body.GetILProcessor();
            int n = 0;
            foreach (var ins in method.Body.Instructions.ToList())
            {
                if (ins.OpCode != OpCodes.Ldc_R4 || !FeedsAddOrSub(ins)) continue;
                var entry = group.FirstOrDefault(d => d.Steps.Any(s => Math.Abs(s - (float)ins.Operand) < 1e-7f));
                if (entry.Steps == null) continue;
                il.InsertAfter(ins, il.Create(OpCodes.Call, FrameSync(module, entry.Kind.ToString(), "Single")));
                n++;
            }
            _log($"  {group.Key.Type}.{group.Key.Method}: per-frame steps follow the shown time ({n})");
        }

        // Other per-frame steps that aren't a constant.
        ScaleLoad(module, "EGEngine.PlayerBase", "DrawMuzzleFlash", "currentTimeStep", Step.PerDraw);
        ScaleLoad(module, "EGEngine.PlayerBase", "DrawNetMuzzleFlash", "currentTimeStep", Step.PerDraw);
        ScaleLoad(module, "EGEngine.PlayerBase", "DrawPost", "fFIXED_TIME_STEP", Step.PerDraw);     // unlock message timer
        ScaleLoad(module, "GameEngine.LevelGame", "DrawGameLevel", "VecWaveFrequency", Step.PerDraw); // water scroll

        // Counters: the sniper scope's shake decay, and the muzzle-heat smoke a third-person weapon spawns every 6th draw.
        PerTickInt(module, "GameEngine.SimpleZombieAI", "DrawPost", "y");
        PerTickInt(module, "EGEngine.FPSWeaponBase", "DrawPlayerWeapon", "MuzzleHeatPartIndex");

        // The sniper rifle's recoil is applied to the player's aim in the HUD draw while ShotFired is set (one tick):
        // only on that tick's first frame.
        var post = Method(module, "GameEngine.SimpleZombieAI", "DrawPost");
        var shot = post?.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference { Name: "ShotFired" });
        if (shot != null)
        {
            post!.Body.GetILProcessor().InsertAfter(shot, Instruction.Create(OpCodes.Call, FrameSync(module, "PerTick", "Boolean")));
            _log("  SimpleZombieAI.DrawPost: sniper recoil once per tick");
        }
        else if (post != null) _log("  WARNING: SimpleZombieAI.DrawPost has changed shape; sniper recoil repeats every frame");
    }

    /// <summary>`ldc.r4 c` whose value reaches an add or sub within a few instructions (`x -= c`, `x += c * k`).</summary>
    static bool FeedsAddOrSub(Instruction ins)
    {
        var i = ins.Next;
        for (int k = 0; k < 4 && i != null; k++, i = i.Next)
        {
            if (i.OpCode == OpCodes.Add || i.OpCode == OpCodes.Sub) return true;
            if (i.OpCode != OpCodes.Mul && i.OpCode.Code is not (Code.Ldsfld or Code.Ldfld or Code.Ldarg_0 or Code.Ldloc_0 or Code.Ldloc_1 or Code.Ldloc_2 or Code.Ldloc_3 or Code.Ldloc_S))
                return false;
        }
        return false;
    }

    void ScaleLoad(ModuleDefinition module, string type, string name, string field, Step kind)
    {
        var method = Method(module, type, name);
        if (method == null) return;
        var loads = method.Body.Instructions.Where(i => (i.OpCode == OpCodes.Ldsfld || i.OpCode == OpCodes.Ldfld) && i.Operand is FieldReference f && f.Name == field).ToList();
        if (loads.Count == 0) { _log($"  WARNING: {type}.{name} has changed shape; its {field} step is not scaled"); return; }
        var il = method.Body.GetILProcessor();
        foreach (var load in loads)
        {
            var fieldType = ((FieldReference)load.Operand).FieldType.Name;
            il.InsertAfter(load, il.Create(OpCodes.Call, FrameSync(module, kind.ToString(), fieldType)));
        }
        _log($"  {type}.{name}: {field} step follows the shown time ({loads.Count})");
    }

    /// <summary>`field += c` / `field -= c` with an int constant: once per tick.</summary>
    void PerTickInt(ModuleDefinition module, string type, string name, string field)
    {
        var method = Method(module, type, name);
        if (method == null) return;
        var body = method.Body;
        body.SimplifyMacros();
        var steps = body.Instructions.Where(i => i.OpCode == OpCodes.Ldc_I4 && i.Next is { OpCode.Code: Code.Add or Code.Sub } op
            && op.Next is { OpCode.Code: Code.Stfld or Code.Stsfld, Operand: FieldReference f } && f.Name == field).ToList();
        var il = body.GetILProcessor();
        foreach (var s in steps) il.InsertAfter(s, il.Create(OpCodes.Call, FrameSync(module, "PerTick", "Int32")));
        body.OptimizeMacros();
        _log(steps.Count > 0 ? $"  {type}.{name}: {field} steps once per tick ({steps.Count})" : $"  WARNING: {type}.{name}: no {field} step found");
    }

    // ---- Resolution --------------------------------------------------------------------------------------------

    /// <summary>The game's viewport reads and writes, render-target switches and SpriteBatch.Begin calls go through
    /// VirtualScreen, which maps the game's 1280x720 layout onto a back buffer of any size.</summary>
    void PatchVirtualScreen(ModuleDefinition module)
    {
        (string Type, string Method, int Params, string Target)[] redirects =
        [
            ("Microsoft.Xna.Framework.Graphics.GraphicsDevice", "set_Viewport", 1, "SetViewport"),
            ("Microsoft.Xna.Framework.Graphics.GraphicsDevice", "get_Viewport", 0, "GetViewport"),
            ("Microsoft.Xna.Framework.Graphics.GraphicsDevice", "SetRenderTarget", 1, "SetRenderTarget"),
            ("Microsoft.Xna.Framework.Graphics.GraphicsDevice", "SetRenderTargets", 1, "SetRenderTargets"),
            ("Microsoft.Xna.Framework.Graphics.SpriteBatch", "Begin", 0, "Begin"),
            ("Microsoft.Xna.Framework.Graphics.SpriteBatch", "Begin", 5, "Begin"),
        ];
        var screen = _compat.GetType("ApocZ.Compat.VirtualScreen");
        var counts = new Dictionary<string, int>();
        foreach (var method in AllMethods(module).Where(m => m.HasBody))
            foreach (var ins in method.Body.Instructions)
            {
                if (ins.OpCode.Code is not (Code.Call or Code.Callvirt) || ins.Operand is not MethodReference target) continue;
                foreach (var r in redirects)
                {
                    if (target.DeclaringType.FullName != r.Type || target.Name != r.Method || target.Parameters.Count != r.Params) continue;
                    var types = target.Parameters.Select(p => p.ParameterType.FullName).Prepend(r.Type).ToList();
                    var replacement = screen.Methods.SingleOrDefault(m => m.Name == r.Target && m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(types));
                    if (replacement == null) continue;   // an overload VirtualScreen doesn't handle (e.g. a cube-map face)
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = module.ImportReference(replacement);
                    counts[r.Method] = counts.GetValueOrDefault(r.Method) + 1;
                }
            }
        if (counts.Count > 0)
            _log($"  back buffer drawing goes through VirtualScreen ({string.Join(", ", counts.Select(c => $"{c.Key} {c.Value}"))})");
    }

    /// <summary>The HUD's scale (PostMenuUI) and the loading screen are computed from GameSettings.BackBufferSize,
    /// which now follows the 3D resolution; they read the console's value instead.</summary>
    void PatchConsoleBackBuffer(ModuleDefinition module)
    {
        var targets = new List<MethodDefinition>();
        if (module.GetType("EGEngine.PostMenuUI") is { } hud) targets.AddRange(hud.Methods.Where(m => m.HasBody));
        if (Method(module, "EGEngine.LevelBaseMenu", "DrawLoadingMessage") is { } loading) targets.Add(loading);
        if (Method(module, "GameEngine.GameEngine", "DrawVideo") is { } video) targets.Add(video);
        int n = 0;
        foreach (var method in targets)
        {
            var il = method.Body.GetILProcessor();
            foreach (var ins in method.Body.Instructions.ToList())
            {
                if (ins.OpCode != OpCodes.Ldfld || ins.Operand is not FieldReference { DeclaringType.Name: "GameSettingClass" } f) continue;
                string? filter = f.Name switch { "BackBufferSizeX" => "ConsoleBackBufferWidth", "BackBufferSizeY" => "ConsoleBackBufferHeight", _ => null };
                if (filter == null) continue;
                il.InsertAfter(ins, il.Create(OpCodes.Call, CompatMethod(module, "ApocZ.Compat.VirtualScreen", filter, "Int32")));
                n++;
            }
        }
        if (n > 0) _log($"  HUD and loading screen keep the console's BackBufferSize ({n} reads)");
    }

    /// <summary>Set Character draws the character and its labels into the diffuse G-buffer target and scales it into
    /// the screen; with a larger 3D resolution its text would shrink. It gets a console-sized target instead.</summary>
    void PatchSetCharacterTarget(ModuleDefinition module)
    {
        var methods = new[] { Method(module, "EGEngine.SetCharacterMenu", "Draw", 0), Method(module, "EGEngine.PlayerBase", "DrawMenuPlayer", 1) };
        int n = 0;
        foreach (var method in methods.Where(m => m != null))
        {
            var il = method!.Body.GetILProcessor();
            foreach (var ins in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference { Name: "DiffuseRenderTarget" }).ToList())
            {
                il.InsertAfter(ins, il.Create(OpCodes.Call, CompatMethod(module, "ApocZ.Compat.VirtualScreen", "SetCharacterTarget", "RenderTarget2D")));
                n++;
            }
        }
        if (n > 0) _log($"  Set Character draws into a console-sized target ({n} reads)");
    }
}
